using System.Globalization;
using System.Text;
using Novolis.Pdf.Abstractions;
using Novolis.Pdf.Parsing;

namespace Novolis.Pdf.Rendering;

/// <summary>Interprets the first portable PDF graphics and text operators.</summary>
public static class PdfContentStreamInterpreter
{
    /// <summary>Builds a render plan for a resolved page.</summary>
    public static PdfPageRenderPlan BuildPlan(
        PdfParsedDocument document,
        PdfResolvedPage page,
        PdfLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(page);
        limits ??= PdfLimits.Default;
        limits.Validate();

        var commands = new List<PdfDrawCommand>();
        var diagnostics = new List<PdfDiagnosticEntry>();
        var content = new List<byte>();
        foreach (var stream in page.Contents)
        {
            try
            {
                var bytes = PdfStreamDecoder.Decode(stream, limits);
                content.AddRange(bytes);
                content.Add((byte)'\n');
            }
            catch (PdfReaderException exception)
            {
                diagnostics.Add(exception.Diagnostic with { PageIndex = page.Info.Index });
            }
            catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
            {
                diagnostics.Add(new PdfDiagnosticEntry(
                    PdfDiagnosticSeverity.Warning,
                    "PDF030",
                    $"Content stream could not be interpreted: {exception.Message}",
                    PageIndex: page.Info.Index,
                    Exception: exception));
            }
        }

        if (content.Count > 0)
        {
            Interpret(
                content.ToArray(),
                page.Info.Index,
                commands,
                diagnostics,
                limits,
                document,
                page.Resources,
                PdfMatrix.Identity,
                formDepth: 0);
        }

        return new PdfPageRenderPlan(page.Info, commands, diagnostics);
    }

    private static void Interpret(
        byte[] bytes,
        int pageIndex,
        ICollection<PdfDrawCommand> commands,
        ICollection<PdfDiagnosticEntry> diagnostics,
        PdfLimits limits,
        PdfParsedDocument document,
        PdfDictionaryObject? resources,
        PdfMatrix initialCtm,
        int formDepth)
    {
        var reader = new ContentReader(bytes, limits.MaximumNestingDepth);
        var session = new InterpretSession
        {
            Reader = reader,
            PageIndex = pageIndex,
            Commands = commands,
            Diagnostics = diagnostics,
            Limits = limits,
            Document = document,
            Resources = resources,
            FormDepth = formDepth,
            Ctm = initialCtm,
            TextMatrix = PdfMatrix.Identity,
            TextLineMatrix = PdfMatrix.Identity,
        };

        while (reader.TryRead(out var value, out var operation))
        {
            if (value is not null)
            {
                session.Operands.Add(value);
                continue;
            }

            TryApplyOperator(session, operation);
            session.Operands.Clear();
        }
    }

    private static void EmitText(
        ICollection<PdfDrawCommand> commands,
        PdfMatrix ctm,
        PdfMatrix textMatrix,
        PdfStringObject value,
        double fontSize,
        PdfColor color,
        string? fontName)
    {
        if (value.Bytes.Length == 0)
            return;
        var text = value.GetText();
        commands.Add(new PdfTextCommand(
            text,
            ctm.Transform(textMatrix.Transform(new PdfPoint(0, 0))),
            fontSize,
            color.Clamp(),
            fontName,
            value.Bytes.ToArray(),
            ctm,
            textMatrix));
    }

    private static PdfFontResource? ResolveFont(
        PdfParsedDocument document,
        PdfDictionaryObject? resources,
        string? fontName) =>
        resources is null
            ? null
            : new PdfResourceDictionary(document, resources).ResolveFont(fontName);

    private static PdfMatrix AdvanceEncoded(
        PdfMatrix textMatrix,
        byte[] bytes,
        double fontSize,
        PdfFontResource? font)
    {
        var advance = font?.AdvanceForBytes(bytes, fontSize)
            ?? System.Math.Max(0, (bytes.Length >= 2 ? bytes.Length / 2d : bytes.Length) * fontSize * 0.5);
        return textMatrix.Multiply(new PdfMatrix(1, 0, 0, 1, advance, 0));
    }

    private static bool InvokeXObject(
        string name,
        PdfParsedDocument document,
        PdfDictionaryObject? resources,
        PdfMatrix ctm,
        int pageIndex,
        ICollection<PdfDrawCommand> commands,
        ICollection<PdfDiagnosticEntry> diagnostics,
        PdfLimits limits,
        int formDepth)
    {
        if (formDepth >= 8 || resources is null)
            return false;

        var stream = new PdfResourceDictionary(document, resources).ResolveXObject(name);
        if (stream is null)
            return false;

        var subtype = stream.Dictionary.GetName(PdfNames.Subtype);
        if (subtype?.Value == PdfNames.Image.Value)
        {
            if (TryCreateImage(
                    document,
                    stream,
                    ctm,
                    pageIndex,
                    limits,
                    out var image,
                    out var diagnostic))
            {
                commands.Add(image!);
            }

            if (diagnostic is not null)
                diagnostics.Add(diagnostic);
            return true;
        }

        if (subtype?.Value != PdfNames.Form.Value)
            return false;

        var formResources = document.ResolveDictionary(stream.Dictionary.Get(PdfNames.Resources))
            ?? resources;
        var formCtm = ctm.Multiply(ReadMatrix(stream.Dictionary.GetArray(PdfNames.Matrix)));
        var bytes = PdfStreamDecoder.Decode(stream, limits);
        Interpret(
            bytes,
            pageIndex,
            commands,
            diagnostics,
            limits,
            document,
            formResources,
            formCtm,
            formDepth + 1);
        return true;
    }

    private static bool TryCreateImage(
        PdfParsedDocument document,
        PdfStreamObject stream,
        PdfMatrix ctm,
        int pageIndex,
        PdfLimits limits,
        out PdfImageCommand? image,
        out PdfDiagnosticEntry? diagnostic)
    {
        image = null;
        diagnostic = null;
        try
        {
            if (!stream.Dictionary.TryGetInteger(PdfNames.Width, out var width)
                || !stream.Dictionary.TryGetInteger(PdfNames.Height, out var height)
                || width <= 0
                || height <= 0)
            {
                diagnostic = ImageDiagnostic(
                    pageIndex,
                    "PDF033",
                    "Image XObject has no valid dimensions.");
                return false;
            }

            var bits = stream.Dictionary.TryGetInteger(PdfNames.BitsPerComponent, out var bitsValue)
                ? bitsValue
                : 8;
            if (bits is not (1 or 2 or 4 or 8))
            {
                diagnostic = ImageDiagnostic(
                    pageIndex,
                    "PDF034",
                    $"Image XObject uses unsupported bits-per-component value {bits}.");
                return false;
            }

            var imageMask = stream.Dictionary.Get<PdfBooleanObject>(PdfNames.ImageMask)?.Value == true;
            var palette = imageMask
                ? null
                : ResolveIndexedPalette(
                    document,
                    stream.Dictionary.Get(PdfNames.ColorSpace),
                    limits);
            var format = imageMask
                ? PdfImagePixelFormat.Gray
                : palette is not null
                    ? PdfImagePixelFormat.Gray
                : ResolveImageFormat(document, stream.Dictionary.Get(PdfNames.ColorSpace));
            if (format is null)
            {
                diagnostic = ImageDiagnostic(
                    pageIndex,
                    "PDF035",
                    "Image XObject uses an unsupported color space.");
                return false;
            }

            var components = palette is not null
                ? 1
                : format switch
            {
                PdfImagePixelFormat.Gray => 1,
                PdfImagePixelFormat.Rgb => 3,
                PdfImagePixelFormat.Cmyk => 4,
                _ => 0,
            };
            var invertSamples = IsReversedDecode(
                stream.Dictionary.Get(PdfNames.Decode),
                components);
            var sampleBits = checked((long)width * height * components * bits);
            var sampleBytes = checked((sampleBits + 7) / 8);
            var pixelLimit = checked((long)width * height);
            if (pixelLimit > limits.MaximumImagePixels)
            {
                diagnostic = ImageDiagnostic(
                    pageIndex,
                    "PDF036",
                    $"Image XObject exceeds the configured {limits.MaximumImagePixels:N0}-pixel limit.");
                return false;
            }

            var softMask = imageMask
                ? null
                : TryDecodeSoftMask(document, stream.Dictionary.Get(PdfNames.SMask), width, height, limits);

            if (HasFilter(stream.Dictionary.Get(PdfNames.Filter), PdfStreamFilter.DctDecode))
            {
                image = new PdfImageCommand(
                    [],
                    width,
                    height,
                    bits,
                    PdfImagePixelFormat.Rgb,
                    ctm,
                    stream.EncodedBytes.ToArray(),
                    IsImageMask: imageMask,
                    SoftMaskSamples: softMask);
                return true;
            }

            var samples = PdfStreamDecoder.Decode(stream, limits);
            if (samples.LongLength < sampleBytes)
            {
                diagnostic = ImageDiagnostic(
                    pageIndex,
                    "PDF037",
                    "Image XObject ended before all pixel samples were available.");
                return false;
            }

            image = new PdfImageCommand(
                samples,
                width,
                height,
                bits,
                format.Value,
                ctm,
                InvertSamples: invertSamples,
                Palette: palette,
                IsImageMask: imageMask,
                SoftMaskSamples: softMask);
            return true;
        }
        catch (PdfReaderException exception)
        {
            diagnostic = exception.Diagnostic with { PageIndex = pageIndex };
            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or OverflowException)
        {
            diagnostic = ImageDiagnostic(pageIndex, "PDF038", exception.Message, exception);
            return false;
        }
    }

    /// <summary>
    /// Decodes a companion soft-mask Image XObject to grayscale alphas (0 = transparent).
    /// Nested soft masks are ignored.
    /// </summary>
    private static byte[]? TryDecodeSoftMask(
        PdfParsedDocument document,
        PdfObject? value,
        int width,
        int height,
        PdfLimits limits)
    {
        if (document.Resolve(value) is not PdfStreamObject maskStream)
            return null;
        if (maskStream.Dictionary.GetName(PdfNames.Subtype)?.Value != PdfNames.Image.Value)
            return null;
        if (!maskStream.Dictionary.TryGetInteger(PdfNames.Width, out var maskWidth)
            || !maskStream.Dictionary.TryGetInteger(PdfNames.Height, out var maskHeight)
            || maskWidth != width
            || maskHeight != height)
        {
            return null;
        }

        var bits = maskStream.Dictionary.TryGetInteger(PdfNames.BitsPerComponent, out var bitsValue)
            ? bitsValue
            : 8;
        if (bits is not (1 or 8))
            return null;

        // Soft masks are DeviceGray (or ImageMask); never follow nested /SMask.
        byte[] samples;
        try
        {
            if (HasFilter(maskStream.Dictionary.Get(PdfNames.Filter), PdfStreamFilter.DctDecode))
                return null;
            samples = PdfStreamDecoder.Decode(maskStream, limits);
        }
        catch (PdfReaderException)
        {
            return null;
        }

        var expected = bits == 8
            ? checked((long)width * height)
            : checked((width * height * bits + 7L) / 8);
        if (samples.LongLength < expected)
            return null;

        if (bits == 8)
            return samples.AsSpan(0, width * height).ToArray();

        // 1-bit → 8-bit alpha
        var expanded = new byte[width * height];
        for (var i = 0; i < expanded.Length; i++)
        {
            var byteIndex = i / 8;
            var shift = 7 - (i % 8);
            expanded[i] = (byte)(((samples[byteIndex] >> shift) & 1) * 255);
        }

        return expanded;
    }

    private static PdfImagePixelFormat? ResolveImageFormat(
        PdfParsedDocument document,
        PdfObject? value)
    {
        var resolved = document.Resolve(value);
        var name = resolved switch
        {
            PdfNameObject directName => directName.Value,
            PdfArrayObject array when array.Items.FirstOrDefault() is PdfNameObject first => first.Value,
            _ => null,
        };
        return name switch
        {
            "DeviceGray" or "G" => PdfImagePixelFormat.Gray,
            "DeviceRGB" or "RGB" => PdfImagePixelFormat.Rgb,
            "DeviceCMYK" or "CMYK" => PdfImagePixelFormat.Cmyk,
            // Norgeskart print PDFs tile the map as LZW + CalRGB (treated as RGB samples).
            "CalRGB" => PdfImagePixelFormat.Rgb,
            _ => null,
        };
    }

    private static byte[]? ResolveIndexedPalette(
        PdfParsedDocument document,
        PdfObject? value,
        PdfLimits limits)
    {
        if (document.Resolve(value) is not PdfArrayObject array
            || array.Items.Count < 4
            || array.Items[0] is not PdfNameObject indexed
            || indexed.Value != "Indexed"
            || document.Resolve(array.Items[1]) is not PdfNameObject baseName
            || baseName.Value is not ("DeviceRGB" or "RGB"))
        {
            return null;
        }

        var highValue = document.Resolve(array.Items[2]) as PdfNumberObject;
        if (highValue is null
            || highValue.Value is < 0 or > 255
            || highValue.Value != System.Math.Truncate(highValue.Value))
        {
            return null;
        }

        var lookup = document.Resolve(array.Items[3]) switch
        {
            PdfStringObject text => text.Bytes,
            PdfStreamObject stream => PdfStreamDecoder.Decode(stream, limits),
            _ => null,
        };
        var required = checked(((int)highValue.Value + 1) * 3);
        return lookup is { Length: >= 1 }
            && lookup.Length >= required
            ? lookup[..required]
            : null;
    }

    private static bool HasFilter(PdfObject? value, PdfStreamFilter expected) =>
        value switch
        {
            PdfNameObject name
                => PdfStreamFilters.TryParse(name.AsName(), out var filter)
                    && filter == expected,
            PdfArrayObject array
                => array.Items
                    .OfType<PdfNameObject>()
                    .Any(item =>
                        PdfStreamFilters.TryParse(item.AsName(), out var filter)
                        && filter == expected),
            _ => false,
        };

    private static bool IsReversedDecode(PdfObject? value, int components)
    {
        var values = value switch
        {
            PdfArrayObject array => array.Items.OfType<PdfNumberObject>()
                .Select(static item => item.Value)
                .ToArray(),
            _ => [],
        };
        if (values.Length < components * 2)
            return false;
        for (var index = 0; index < components; index++)
        {
            if (values[index * 2] > values[(index * 2) + 1])
                return true;
        }

        return false;
    }

    private static PdfDictionaryObject NormalizeInlineImageDictionary(
        PdfDictionaryObject dictionary)
    {
        var values = new Dictionary<string, PdfObject>(dictionary.Values, StringComparer.Ordinal);
        CopyAbbreviation("W", PdfNames.Width.Value);
        CopyAbbreviation("H", PdfNames.Height.Value);
        CopyAbbreviation("BPC", PdfNames.BitsPerComponent.Value);
        CopyAbbreviation("CS", PdfNames.ColorSpace.Value);
        CopyAbbreviation("F", PdfNames.Filter.Value);
        CopyAbbreviation("D", PdfNames.DecodeParms.Value);
        return new PdfDictionaryObject(values);

        void CopyAbbreviation(string abbreviation, string fullName)
        {
            if (!values.ContainsKey(fullName)
                && values.TryGetValue(abbreviation, out var value))
            {
                values[fullName] = value;
            }
        }
    }

    private static PdfDiagnosticEntry ImageDiagnostic(
        int pageIndex,
        string code,
        string message,
        Exception? exception = null) =>
        new(
            PdfDiagnosticSeverity.Warning,
            code,
            message,
            PageIndex: pageIndex,
            Exception: exception);

    private static PdfColor Cmyk(IReadOnlyList<double> values)
    {
        var cyan = System.Math.Clamp(values[0], 0, 1);
        var magenta = System.Math.Clamp(values[1], 0, 1);
        var yellow = System.Math.Clamp(values[2], 0, 1);
        var black = System.Math.Clamp(values[3], 0, 1);
        return new PdfColor(
            1 - System.Math.Min(1, cyan + black),
            1 - System.Math.Min(1, magenta + black),
            1 - System.Math.Min(1, yellow + black));
    }

    private static PdfMatrix ReadMatrix(PdfArrayObject? array)
    {
        if (array is null || array.Items.Count < 6)
            return PdfMatrix.Identity;
        var values = array.Items.OfType<PdfNumberObject>().Select(static item => item.Value).Take(6).ToArray();
        return values.Length == 6
            ? new PdfMatrix(values[0], values[1], values[2], values[3], values[4], values[5])
            : PdfMatrix.Identity;
    }

    private static void EmitPath(
        ICollection<PdfDrawCommand> commands,
        IReadOnlyList<PdfPoint> path,
        bool closed,
        bool fill,
        bool stroke,
        double strokeWidth,
        PdfColor fillColor,
        PdfColor strokeColor)
    {
        if (path.Count < 2)
            return;
        commands.Add(new PdfPathCommand(
            path.ToArray(),
            closed,
            fill,
            stroke,
            strokeWidth,
            fillColor.Clamp(),
            strokeColor.Clamp()));
    }

    private static void AddRectangle(ICollection<PdfPoint> path, PdfMatrix matrix, IReadOnlyList<double> values)
    {
        var x = values[0];
        var y = values[1];
        var width = values[2];
        var height = values[3];
        path.Add(matrix.Transform(new PdfPoint(x, y)));
        path.Add(matrix.Transform(new PdfPoint(x + width, y)));
        path.Add(matrix.Transform(new PdfPoint(x + width, y + height)));
        path.Add(matrix.Transform(new PdfPoint(x, y + height)));
    }

    private static void AddCubicBezier(
        ICollection<PdfPoint> path,
        PdfMatrix matrix,
        double control1X,
        double control1Y,
        double control2X,
        double control2Y,
        double endX,
        double endY)
    {
        if (path.Count == 0)
            return;
        var start = path.Last();

        AddCubicBezier(
            path,
            start,
            matrix.Transform(new PdfPoint(control1X, control1Y)),
            matrix.Transform(new PdfPoint(control2X, control2Y)),
            matrix.Transform(new PdfPoint(endX, endY)));
    }

    private static void AddCubicBezier(
        ICollection<PdfPoint> path,
        PdfPoint start,
        PdfPoint control1,
        PdfPoint control2,
        PdfPoint end)
    {
        const int segments = 12;
        for (var index = 1; index <= segments; index++)
        {
            var t = index / (double)segments;
            var inverse = 1 - t;
            path.Add(new PdfPoint(
                (inverse * inverse * inverse * start.X)
                + (3 * inverse * inverse * t * control1.X)
                + (3 * inverse * t * t * control2.X)
                + (t * t * t * end.X),
                (inverse * inverse * inverse * start.Y)
                + (3 * inverse * inverse * t * control1.Y)
                + (3 * inverse * t * t * control2.Y)
                + (t * t * t * end.Y)));
        }
    }

    private static PdfPoint CurrentPoint(IReadOnlyList<PdfPoint> path) =>
        path.Count == 0 ? new PdfPoint(0, 0) : path[^1];

    private static bool TryNumbers(
        IReadOnlyList<PdfObject> operands,
        int count,
        out double[] numbers)
    {
        numbers = [];
        if (operands.Count < count)
            return false;
        var values = operands.Skip(operands.Count - count).OfType<PdfNumberObject>().ToArray();
        if (values.Length != count)
            return false;
        numbers = values.Select(static value => value.Value).ToArray();
        return true;
    }


        private sealed class InterpretSession
    {
        public required ContentReader Reader { get; init; }
        public required int PageIndex { get; init; }
        public required ICollection<PdfDrawCommand> Commands { get; init; }
        public required ICollection<PdfDiagnosticEntry> Diagnostics { get; init; }
        public required PdfLimits Limits { get; init; }
        public required PdfParsedDocument Document { get; init; }
        public required PdfDictionaryObject? Resources { get; init; }
        public required int FormDepth { get; init; }

        public List<PdfObject> Operands { get; } = [];
        public List<PdfPoint> Path { get; } = [];
        public bool PathClosed { get; set; }
        public PdfMatrix Ctm { get; set; }
        public PdfMatrix TextMatrix { get; set; }
        public PdfMatrix TextLineMatrix { get; set; }
        public double FontSize { get; set; } = 12d;
        public string? FontName { get; set; }
        public PdfColor FillColor { get; set; } = PdfColor.Black;
        public PdfColor StrokeColor { get; set; } = PdfColor.Black;
        public double StrokeWidth { get; set; } = 1d;
        public double Leading { get; set; }
        public Stack<GraphicsState> GraphicsStack { get; } = new();
    }

    private static bool TryApplyOperator(InterpretSession session, string? operation)
    {
        if (TryApplyStackOperator(session, operation))
            return true;
        if (TryApplyMatrixOperator(session, operation))
            return true;
        if (TryApplyPathConstructionOperator(session, operation))
            return true;
        if (TryApplyPathClipOperator(session, operation))
            return true;
        if (TryApplyPathPaintOperator(session, operation))
            return true;
        if (TryApplyStrokeAndColorOperator(session, operation))
            return true;
        if (TryApplyMarkedContentOperator(session, operation))
            return true;
        if (TryApplyTextOperator(session, operation))
            return true;
        if (TryApplyImageOperator(session, operation))
            return true;
        return TryApplyUnsupportedOperator(session, operation);
    }

    private static bool TryApplyStackOperator(InterpretSession session, string? operation)
    {
        switch (operation)
        {
            case "q":
                session.GraphicsStack.Push(
                    new GraphicsState(session.Ctm, session.FillColor, session.StrokeColor, session.StrokeWidth));
                session.Commands.Add(new PdfSaveStateCommand());
                return true;
            case "Q" when session.GraphicsStack.TryPop(out var savedState):
                session.Ctm = savedState.Ctm;
                session.FillColor = savedState.FillColor;
                session.StrokeColor = savedState.StrokeColor;
                session.StrokeWidth = savedState.StrokeWidth;
                session.Commands.Add(new PdfRestoreStateCommand());
                return true;
            default:
                return false;
        }
    }

    private static bool TryApplyMatrixOperator(InterpretSession session, string? operation)
    {
        if (operation != "cm" || !TryNumbers(session.Operands, 6, out var matrixValues))
            return false;

        session.Ctm = session.Ctm.Multiply(new PdfMatrix(
            matrixValues[0],
            matrixValues[1],
            matrixValues[2],
            matrixValues[3],
            matrixValues[4],
            matrixValues[5]));
        return true;
    }

    private static bool TryApplyPathConstructionOperator(InterpretSession session, string? operation) =>
        operation switch
        {
            "m" => TryApplyPathMove(session),
            "l" => TryApplyPathLine(session),
            "c" => TryApplyPathCubic(session),
            "v" => TryApplyPathVCurve(session),
            "y" => TryApplyPathYCurve(session),
            "re" => TryApplyPathRectangle(session),
            "h" => ApplyPathClose(session),
            _ => false,
        };

    private static bool TryApplyPathMove(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 2, out var move))
            return false;
        session.Path.Add(session.Ctm.Transform(new PdfPoint(move[0], move[1])));
        session.PathClosed = false;
        return true;
    }

    private static bool TryApplyPathLine(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 2, out var line))
            return false;
        session.Path.Add(session.Ctm.Transform(new PdfPoint(line[0], line[1])));
        return true;
    }

    private static bool TryApplyPathCubic(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 6, out var curve))
            return false;
        AddCubicBezier(session.Path, session.Ctm, curve[0], curve[1], curve[2], curve[3], curve[4], curve[5]);
        return true;
    }

    private static bool TryApplyPathVCurve(InterpretSession session)
    {
        if (session.Path.Count == 0 || !TryNumbers(session.Operands, 4, out var firstCurve))
            return false;
        AddCubicBezier(
            session.Path,
            CurrentPoint(session.Path),
            CurrentPoint(session.Path),
            session.Ctm.Transform(new PdfPoint(firstCurve[0], firstCurve[1])),
            session.Ctm.Transform(new PdfPoint(firstCurve[2], firstCurve[3])));
        return true;
    }

    private static bool TryApplyPathYCurve(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 4, out var secondCurve))
            return false;
        AddCubicBezier(
            session.Path,
            session.Ctm,
            secondCurve[0],
            secondCurve[1],
            secondCurve[2],
            secondCurve[3],
            secondCurve[2],
            secondCurve[3]);
        return true;
    }

    private static bool TryApplyPathRectangle(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 4, out var rectangle))
            return false;
        AddRectangle(session.Path, session.Ctm, rectangle);
        session.PathClosed = true;
        return true;
    }

    private static bool ApplyPathClose(InterpretSession session)
    {
        session.PathClosed = true;
        return true;
    }

    private static bool TryApplyPathClipOperator(InterpretSession session, string? operation)
    {
        switch (operation)
        {
            case "W":
            case "W*":
                if (session.Path.Count >= 3)
                    session.Commands.Add(new PdfClipCommand(session.Path.ToArray(), operation == "W*"));
                session.Path.Clear();
                session.PathClosed = false;
                return true;
            case "n":
                session.Path.Clear();
                session.PathClosed = false;
                return true;
            default:
                return false;
        }
    }

    private static bool TryApplyPathPaintOperator(InterpretSession session, string? operation)
    {
        switch (operation)
        {
            case "S":
            case "s":
                EmitPath(
                    session.Commands, session.Path, session.PathClosed,
                    fill: false, stroke: true, session.StrokeWidth, session.FillColor, session.StrokeColor);
                session.Path.Clear();
                session.PathClosed = false;
                return true;
            case "f":
            case "F":
            case "f*":
                EmitPath(
                    session.Commands, session.Path, session.PathClosed,
                    fill: true, stroke: false, session.StrokeWidth, session.FillColor, session.StrokeColor);
                session.Path.Clear();
                session.PathClosed = false;
                return true;
            case "B":
            case "b":
            case "B*":
            case "b*":
                EmitPath(
                    session.Commands, session.Path, session.PathClosed,
                    fill: true, stroke: true, session.StrokeWidth, session.FillColor, session.StrokeColor);
                session.Path.Clear();
                session.PathClosed = false;
                return true;
            default:
                return false;
        }
    }

    private static bool TryApplyStrokeAndColorOperator(InterpretSession session, string? operation) =>
        operation switch
        {
            "w" => TryApplyStrokeWidth(session),
            "rg" => TryApplyRgbFill(session),
            "RG" => TryApplyRgbStroke(session),
            "g" => TryApplyGrayFill(session),
            "G" => TryApplyGrayStroke(session),
            "k" => TryApplyCmykFill(session),
            "K" => TryApplyCmykStroke(session),
            "gs" => true,
            _ => false,
        };

    private static bool TryApplyStrokeWidth(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 1, out var width))
            return false;
        session.StrokeWidth = System.Math.Max(0.1, width[0]);
        return true;
    }

    private static bool TryApplyRgbFill(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 3, out var fill))
            return false;
        session.FillColor = new PdfColor(fill[0], fill[1], fill[2]);
        return true;
    }

    private static bool TryApplyRgbStroke(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 3, out var stroke))
            return false;
        session.StrokeColor = new PdfColor(stroke[0], stroke[1], stroke[2]);
        return true;
    }

    private static bool TryApplyGrayFill(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 1, out var gray))
            return false;
        session.FillColor = new PdfColor(gray[0], gray[0], gray[0]);
        return true;
    }

    private static bool TryApplyGrayStroke(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 1, out var grayStroke))
            return false;
        session.StrokeColor = new PdfColor(grayStroke[0], grayStroke[0], grayStroke[0]);
        return true;
    }

    private static bool TryApplyCmykFill(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 4, out var fillCmyk))
            return false;
        session.FillColor = Cmyk(fillCmyk);
        return true;
    }

    private static bool TryApplyCmykStroke(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 4, out var strokeCmyk))
            return false;
        session.StrokeColor = Cmyk(strokeCmyk);
        return true;
    }

    private static bool TryApplyMarkedContentOperator(InterpretSession session, string? operation) =>
        operation is "BMC" or "BDC" or "EMC" or "DP";

    private static bool TryApplyTextOperator(InterpretSession session, string? operation)
    {
        switch (operation)
        {
            case "BT":
                return ApplyTextBegin(session);
            case "ET":
                return true;
            case "Tf":
                return TryApplyTextFont(session);
            case "Tm":
                return TryApplyTextMatrix(session);
            case "Td" or "TD":
                return TryApplyTextMove(session, operation == "TD");
            case "T*":
                return ApplyTextLeadingReturn(session);
            case "Tj" or "'":
                ApplyShowText(session, operation == "'");
                return true;
            case "TJ":
                ApplyShowTextArray(session);
                return true;
            default:
                return false;
        }
    }

    private static bool ApplyTextBegin(InterpretSession session)
    {
        session.TextMatrix = PdfMatrix.Identity;
        session.TextLineMatrix = PdfMatrix.Identity;
        session.Leading = 0;
        return true;
    }

    private static bool TryApplyTextFont(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 1, out var typeSize))
            return false;
        session.FontSize = System.Math.Max(1, typeSize[0]);
        if (session.Operands.FirstOrDefault() is PdfNameObject name)
            session.FontName = name.Value;
        return true;
    }

    private static bool TryApplyTextMatrix(InterpretSession session)
    {
        if (!TryNumbers(session.Operands, 6, out var textTransform))
            return false;
        session.TextMatrix = new PdfMatrix(
            textTransform[0],
            textTransform[1],
            textTransform[2],
            textTransform[3],
            textTransform[4],
            textTransform[5]);
        session.TextLineMatrix = session.TextMatrix;
        return true;
    }

    private static bool TryApplyTextMove(InterpretSession session, bool setLeading)
    {
        if (!TryNumbers(session.Operands, 2, out var textDelta))
            return false;
        if (setLeading)
            session.Leading = -textDelta[1];
        session.TextLineMatrix = session.TextLineMatrix.Multiply(
            new PdfMatrix(1, 0, 0, 1, textDelta[0], textDelta[1]));
        session.TextMatrix = session.TextLineMatrix;
        return true;
    }

    private static bool ApplyTextLeadingReturn(InterpretSession session)
    {
        session.TextLineMatrix = session.TextLineMatrix.Multiply(
            new PdfMatrix(1, 0, 0, 1, 0, -session.Leading));
        session.TextMatrix = session.TextLineMatrix;
        return true;
    }

    private static void ApplyShowText(InterpretSession session, bool newlineFirst)
    {
        if (newlineFirst)
        {
            session.TextLineMatrix = session.TextLineMatrix.Multiply(
                new PdfMatrix(1, 0, 0, 1, 0, -session.Leading));
            session.TextMatrix = session.TextLineMatrix;
        }

        if (session.Operands.LastOrDefault() is not PdfStringObject text)
            return;

        var font = ResolveFont(session.Document, session.Resources, session.FontName);
        EmitText(
            session.Commands, session.Ctm, session.TextMatrix, text,
            session.FontSize, session.FillColor, session.FontName);
        session.TextMatrix = AdvanceEncoded(session.TextMatrix, text.Bytes, session.FontSize, font);
    }

    private static bool ApplyShowTextArray(InterpretSession session)
    {
        if (session.Operands.LastOrDefault() is not PdfArrayObject textArray)
            return false;

        var font = ResolveFont(session.Document, session.Resources, session.FontName);
        foreach (var item in textArray.Items)
        {
            if (item is PdfStringObject fragment)
            {
                EmitText(
                    session.Commands, session.Ctm, session.TextMatrix, fragment,
                    session.FontSize, session.FillColor, session.FontName);
                session.TextMatrix = AdvanceEncoded(
                    session.TextMatrix, fragment.Bytes, session.FontSize, font);
            }
            else if (item is PdfNumberObject adjust)
            {
                session.TextMatrix = session.TextMatrix.Multiply(
                    new PdfMatrix(1, 0, 0, 1, -adjust.Value / 1000d * session.FontSize, 0));
            }
        }

        return true;
    }

    private static bool TryApplyImageOperator(InterpretSession session, string? operation)
    {
        if (operation == "Do")
        {
            if (session.Operands.LastOrDefault() is PdfNameObject xobjectName
                && InvokeXObject(
                    xobjectName.Value,
                    session.Document,
                    session.Resources,
                    session.Ctm,
                    session.PageIndex,
                    session.Commands,
                    session.Diagnostics,
                    session.Limits,
                    session.FormDepth))
            {
                return true;
            }

            session.Diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Information,
                "PDF031",
                "An image/form XObject was skipped by the first raster backend.",
                PageIndex: session.PageIndex));
            return true;
        }

        if (operation != "BI")
            return false;

        if (session.Reader.TryReadInlineImage(out var inlineDictionary, out var inlineBytes))
        {
            var inlineStream = new PdfStreamObject(
                NormalizeInlineImageDictionary(inlineDictionary),
                inlineBytes);
            if (TryCreateImage(
                    session.Document,
                    inlineStream,
                    session.Ctm,
                    session.PageIndex,
                    session.Limits,
                    out var inlineImage,
                    out var inlineDiagnostic))
            {
                session.Commands.Add(inlineImage!);
            }

            if (inlineDiagnostic is not null)
                session.Diagnostics.Add(inlineDiagnostic);
        }

        return true;
    }

    private static bool TryApplyUnsupportedOperator(InterpretSession session, string? operation)
    {
        if (operation is not null && operation is not "Do")
        {
            session.Diagnostics.Add(new PdfDiagnosticEntry(
                PdfDiagnosticSeverity.Information,
                "PDF032",
                $"Unsupported content operator '{operation}'.",
                PageIndex: session.PageIndex));
        }

        return true;
    }

    private readonly record struct GraphicsState(
        PdfMatrix Ctm,
        PdfColor FillColor,
        PdfColor StrokeColor,
        double StrokeWidth);

    private sealed class ContentReader(byte[] data, int maximumDepth)
    {
        private readonly byte[] _data = data;
        private readonly int _maximumDepth = maximumDepth;
        private int _position;

        public bool TryReadInlineImage(
            out PdfDictionaryObject dictionary,
            out byte[] bytes)
        {
            var values = new Dictionary<string, PdfObject>(StringComparer.Ordinal);
            while (true)
            {
                SkipWhitespaceAndComments();
                if (TryReadKeyword("ID"))
                    break;
                if (_position >= _data.Length || _data[_position] != (byte)'/')
                    throw new InvalidDataException("Inline image dictionary is malformed.");
                var name = ReadName();
                values[name] = ReadObject(0);
            }

            if (_position < _data.Length && IsWhitespace(_data[_position]))
                _position++;
            var start = _position;
            var end = -1;
            for (var index = start + 1; index + 2 < _data.Length; index++)
            {
                if (_data[index] != (byte)'E' || _data[index + 1] != (byte)'I')
                    continue;
                if (!IsWhitespace(_data[index - 1]) || !IsWhitespace(_data[index + 2]))
                    continue;
                end = index;
                break;
            }

            if (end < start)
                throw new EndOfStreamException("Inline image has no EI marker.");
            while (end > start && IsWhitespace(_data[end - 1]))
                end--;
            bytes = _data.AsSpan(start, end - start).ToArray();
            _position = end + 2;
            dictionary = new PdfDictionaryObject(values);
            return true;
        }

        public bool TryRead(out PdfObject? value, out string? operation)
        {
            SkipWhitespaceAndComments();
            value = null;
            operation = null;
            if (_position >= _data.Length)
                return false;

            var current = _data[_position];
            if (current is (byte)'(' or (byte)'<' or (byte)'[' or (byte)'/')
            {
                value = ReadObject(0);
                return true;
            }
            if (current is (byte)'+' or (byte)'-' or (byte)'.'
                || current is >= (byte)'0' and <= (byte)'9')
            {
                value = ReadNumber();
                return true;
            }

            var start = _position;
            while (_position < _data.Length && !IsDelimiter(_data[_position]))
                _position++;
            operation = Encoding.ASCII.GetString(_data, start, _position - start);
            return operation.Length > 0;
        }

        private bool TryReadKeyword(string keyword)
        {
            if (_position + keyword.Length > _data.Length)
                return false;
            if (!Encoding.ASCII.GetBytes(keyword)
                    .AsSpan()
                    .SequenceEqual(_data.AsSpan(_position, keyword.Length)))
            {
                return false;
            }

            var after = _position + keyword.Length;
            if (after < _data.Length && !IsDelimiter(_data[after]))
                return false;
            _position = after;
            return true;
        }

        private PdfObject ReadObject(int depth)
        {
            if (depth > _maximumDepth)
                throw new InvalidDataException("Content object nesting limit exceeded.");
            SkipWhitespaceAndComments();
            if (_position >= _data.Length)
                throw new EndOfStreamException();

            return _data[_position] switch
            {
                (byte)'(' => new PdfStringObject(ReadLiteral()),
                (byte)'<' when IsDictionaryStart() => ReadDictionary(depth + 1),
                (byte)'<' => new PdfStringObject(ReadHex(), true),
                (byte)'[' => ReadArray(depth + 1),
                (byte)'/' => new PdfNameObject(ReadName()),
                _ => ReadNumber(),
            };
        }

        private PdfDictionaryObject ReadDictionary(int depth)
        {
            _position += 2;
            var values = new Dictionary<string, PdfObject>(StringComparer.Ordinal);
            while (true)
            {
                SkipWhitespaceAndComments();
                if (IsDictionaryEnd())
                {
                    _position += 2;
                    return new PdfDictionaryObject(values);
                }

                if (_position >= _data.Length || _data[_position] != (byte)'/')
                    throw new InvalidDataException(
                        $"Expected content dictionary name at byte {_position}.");

                var name = ReadName();
                values[name] = ReadObject(depth);
            }
        }

        private PdfArrayObject ReadArray(int depth)
        {
            _position++;
            var items = new List<PdfObject>();
            while (true)
            {
                SkipWhitespaceAndComments();
                if (_position >= _data.Length)
                    throw new EndOfStreamException();
                if (_data[_position] == (byte)']')
                {
                    _position++;
                    return new PdfArrayObject(items);
                }
                items.Add(ReadObject(depth));
            }
        }

        private PdfNumberObject ReadNumber()
        {
            var start = _position;
            if (_data[_position] is (byte)'+' or (byte)'-')
                _position++;
            while (_position < _data.Length
                   && (_data[_position] == (byte)'.'
                       || _data[_position] is >= (byte)'0' and <= (byte)'9'))
                _position++;
            var raw = Encoding.ASCII.GetString(_data, start, _position - start);
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new InvalidDataException($"Invalid content number '{raw}'.");
            return new PdfNumberObject(value, raw);
        }

        private byte[] ReadLiteral()
        {
            _position++;
            var bytes = new List<byte>();
            var depth = 1;
            while (_position < _data.Length)
            {
                var current = _data[_position++];
                if (current == (byte)'\\' && _position < _data.Length)
                {
                    var escaped = _data[_position++];
                    if (escaped is >= (byte)'0' and <= (byte)'7')
                    {
                        bytes.Add(ReadOctalEscape(escaped));
                        continue;
                    }

                    bytes.Add(escaped switch
                    {
                        (byte)'n' => (byte)'\n',
                        (byte)'r' => (byte)'\r',
                        (byte)'t' => (byte)'\t',
                        (byte)'b' => (byte)'\b',
                        (byte)'f' => (byte)'\f',
                        (byte)'(' => (byte)'(',
                        (byte)')' => (byte)')',
                        (byte)'\\' => (byte)'\\',
                        _ => escaped,
                    });
                    continue;
                }
                if (current == (byte)'(')
                    depth++;
                else if (current == (byte)')' && --depth == 0)
                    break;
                else
                    bytes.Add(current);
            }
            return bytes.ToArray();
        }

        private byte ReadOctalEscape(byte firstDigit)
        {
            var value = firstDigit - (byte)'0';
            for (var digits = 1; digits < 3 && _position < _data.Length; digits++)
            {
                var next = _data[_position];
                if (next is < (byte)'0' or > (byte)'7')
                    break;
                _position++;
                value = (value << 3) + (next - (byte)'0');
            }

            return (byte)value;
        }

        private byte[] ReadHex()
        {
            _position++;
            var bytes = new List<byte>();
            var high = -1;
            var closed = false;
            while (_position < _data.Length)
            {
                var current = _data[_position++];
                if (current == (byte)'>')
                {
                    closed = true;
                    break;
                }
                if (IsWhitespace(current))
                    continue;
                var nibble = HexValue(current);
                if (nibble < 0)
                    throw new InvalidDataException("Invalid content hexadecimal string.");
                if (high < 0)
                    high = nibble;
                else
                {
                    bytes.Add((byte)((high << 4) | nibble));
                    high = -1;
                }
            }
            if (!closed)
                throw new EndOfStreamException("Unterminated content hexadecimal string.");
            if (high >= 0)
                bytes.Add((byte)(high << 4));
            return bytes.ToArray();
        }

        private string ReadName()
        {
            _position++;
            var start = _position;
            while (_position < _data.Length && !IsDelimiter(_data[_position]))
                _position++;
            return Encoding.ASCII.GetString(_data, start, _position - start);
        }

        private void SkipWhitespaceAndComments()
        {
            while (_position < _data.Length)
            {
                if (IsWhitespace(_data[_position]))
                {
                    _position++;
                    continue;
                }
                if (_data[_position] == (byte)'%')
                {
                    while (_position < _data.Length && _data[_position] is not (byte)'\r' and not (byte)'\n')
                        _position++;
                    continue;
                }
                break;
            }
        }

        private static bool IsWhitespace(byte value) =>
            value is 0 or 9 or 10 or 12 or 13 or 32;

        private static bool IsDelimiter(byte value) =>
            IsWhitespace(value)
            || value is (byte)'/' or (byte)'[' or (byte)']' or (byte)'<' or (byte)'>'
                or (byte)'(' or (byte)')' or (byte)'%';

        private static int HexValue(byte value) => value switch
        {
            >= (byte)'0' and <= (byte)'9' => value - '0',
            >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
            >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
            _ => -1,
        };

        private bool IsDictionaryStart() =>
            _position + 1 < _data.Length
            && _data[_position] == (byte)'<'
            && _data[_position + 1] == (byte)'<';

        private bool IsDictionaryEnd() =>
            _position + 1 < _data.Length
            && _data[_position] == (byte)'>'
            && _data[_position + 1] == (byte)'>';
    }
}
