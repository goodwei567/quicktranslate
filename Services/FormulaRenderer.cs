using System.Text.RegularExpressions;
using CSharpMath.Atom;
using CSharpMath.Atom.Atoms;
using CSharpMath.Display;
using CSharpMath.Display.Displays;
using CSharpMath.Rendering.BackEnd;
using SkiaSharp;

namespace QuickTranslate.Services;

internal sealed record FormulaImage(byte[] Png, double Width, double Height);

internal static class FormulaRenderer
{
    private const int MaxCacheBytes = 4 * 1024 * 1024;
    private const int MaxCacheEntries = 96;
    private const float Scale = 2;
    private static readonly object Gate = new();
    private static readonly Dictionary<CacheKey, FormulaImage?> Cache = [];
    private static readonly Queue<CacheKey> Order = [];
    private static int _cacheBytes;
    private sealed record CacheKey(MathFormula Formula, float FontSize, uint Color);

    static FormulaRenderer()
    {
        // Let the parser handle nested arguments and alignment. Color.Empty marks a
        // group for an outline, without taking a real background color away from users.
        LaTeXSettings.Commands.Add(@"\boxed", (parser, _, _) => parser.ReadArgument().Bind(inner =>
            LaTeXSettings.OkStyled(new MathList
            {
                new Space(CSharpMath.Structures.Space.MediumSpace),
                new ColorBox(System.Drawing.Color.Empty, inner),
                new Space(CSharpMath.Structures.Space.MediumSpace)
            })));

        RegisterDelimiterAliases();
        RegisterSizedDelimiters("big", 1.2f);
        RegisterSizedDelimiters("Big", 1.8f);
        RegisterSizedDelimiters("bigg", 2.4f);
        RegisterSizedDelimiters("Bigg", 3.0f);

        RegisterStyledFraction(@"\dfrac", LineStyle.Display);
        RegisterStyledFraction(@"\tfrac", LineStyle.Text);
    }

    private static void RegisterDelimiterAliases()
    {
        foreach (var (left, right, glyph) in new[]
        {
            (@"\lvert", @"\rvert", "|"),
            (@"\lVert", @"\rVert", "\u2016")
        })
        {
            LaTeXSettings.BoundaryDelimiters.Add(left, new Boundary(glyph));
            LaTeXSettings.BoundaryDelimiters.Add(right, new Boundary(glyph));
            LaTeXSettings.Commands.Add(left, (_, _, _) => LaTeXSettings.Ok(new Open(glyph)));
            LaTeXSettings.Commands.Add(right, (_, _, _) => LaTeXSettings.Ok(new Close(glyph)));
        }

        LaTeXSettings.BoundaryDelimiters.Add(@"\backslash", new Boundary("\\"));
    }

    private static void RegisterSizedDelimiters(string name, float heightInEm)
    {
        foreach (var suffix in new[] { "", "l", "r", "m" })
        {
            var command = name + suffix;
            LaTeXSettings.Commands.Add("\\" + command, (parser, _, _) =>
                parser.ReadDelimiter(command).Bind(delimiter =>
                {
                    if (delimiter == Boundary.Empty)
                    {
                        return LaTeXSettings.Ok(null);
                    }

                    // A zero-width vertical strut lets the typesetter select a taller
                    // glyph with its native delimiter sizing, even for an unpaired delimiter.
                    const float mathAxisInEm = 0.25f;
                    const float delimiterFactor = 1.802f;
                    var depth = heightInEm / delimiterFactor - mathAxisInEm;
                    var strut = new RaiseBox(-depth * CSharpMath.Structures.Space.EmWidth, new MathList());
                    var right = suffix == "r";
                    return LaTeXSettings.Ok(new Inner(right ? Boundary.Empty : delimiter,
                        new MathList(strut), right ? delimiter : Boundary.Empty));
                }));
        }
    }

    private static void RegisterStyledFraction(string command, LineStyle style)
    {
        LaTeXSettings.Commands.Add(command, (parser, _, _) =>
            parser.ReadArgument().Bind(numerator => parser.ReadArgument().Bind(denominator =>
                // Group the style change so the rest of the formula keeps its current style.
                LaTeXSettings.Ok(new Inner(Boundary.Empty,
                    new MathList(new Style(style), new Fraction(numerator, denominator)), Boundary.Empty)))));
    }

    internal static void ReleaseMemory()
    {
        lock (Gate)
        {
            Cache.Clear();
            Order.Clear();
            _cacheBytes = 0;
            FormulaMathPainter.ReleaseFallbackFont();
        }
    }

    public static Task<FormulaImage?> RenderAsync(MathFormula formula, double fontSize, uint color) =>
        Task.Run(() => Render(formula, (float)Math.Clamp(fontSize, 10, 32), color));

    private static FormulaImage? Render(MathFormula formula, float fontSize, uint color)
    {
        // Fonts are shared by the typesetter; serialize access and retain only a small PNG cache.
        lock (Gate)
        {
            var key = new CacheKey(formula, fontSize, color);
            if (Cache.TryGetValue(key, out var cached))
            {
                return cached;
            }
            FormulaImage? result;
            try
            {
                result = Draw(formula, fontSize, color);
            }
            catch (Exception)
            {
                // Unsupported LaTeX stays available as readable source instead of breaking the answer.
                result = null;
            }
            while (Order.Count > 0 && (Cache.Count >= MaxCacheEntries ||
                   _cacheBytes + (result?.Png.Length ?? 0) > MaxCacheBytes))
            {
                var oldest = Order.Dequeue();
                _cacheBytes -= Cache[oldest]?.Png.Length ?? 0;
                Cache.Remove(oldest);
            }
            if ((result?.Png.Length ?? 0) <= MaxCacheBytes)
            {
                Cache.Add(key, result);
                Order.Enqueue(key);
                _cacheBytes += result?.Png.Length ?? 0;
            }
            return result;
        }
    }

    private static FormulaImage? Draw(MathFormula formula, float fontSize, uint color)
    {
        var painter = new FormulaMathPainter
        {
            FontSize = fontSize,
            TextColor = new SKColor(color),
            LineStyle = formula.IsDisplay ? LineStyle.Display : LineStyle.Text,
            DisplayErrorInline = false,
            // CSharpMath 0.5.1 reads the '=' in "\mu=..." as part of the control word.
            // Only separate commands for typesetting, keeping the original answer intact.
            LaTeX = formula.LaTeX.Contains('=')
                ? Regex.Replace(formula.LaTeX, @"\\[A-Za-z]+(?==)", "$0 ")
                : formula.LaTeX
        };
        if (painter.ErrorMessage is not null)
        {
            return null;
        }
        var bounds = painter.Measure();
        if (painter.Display is null || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return null;
        }

        List<SKRect>? frames = null;
        var layout = MeasureLayout(painter.Display, 0, 0, ref frames);
        if (!float.IsFinite(layout.Width) || !float.IsFinite(layout.Height) ||
            layout.Width <= 0 || layout.Height <= 0 || layout.Width > 1800 || layout.Height > 600)
        {
            return null;
        }
        const float padding = 3;
        var width = (int)Math.Ceiling((layout.Width + padding * 2) * Scale);
        var height = (int)Math.Ceiling((layout.Height + padding * 2) * Scale);
        if ((long)width * height > 2_000_000)
        {
            return null;
        }
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return null;
        }
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale(Scale);
        surface.Canvas.Translate(padding - layout.Left, padding - layout.Top);
        painter.Draw(surface.Canvas, 0, 0);
        if (frames is not null)
        {
            using var pen = new SKPaint
            {
                Style = SKPaintStyle.Stroke, Color = painter.TextColor,
                StrokeWidth = Math.Max(0.8f, fontSize / 16), IsAntialias = true
            };
            foreach (var frame in frames)
            {
                surface.Canvas.DrawRect(frame, pen);
            }
        }
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return new(png.ToArray(), width / Scale, height / Scale);
    }

    // A continuation row in an aligned environment can start at an empty first
    // column. Its reported width then omits the indent of the second column.
    private static SKRect MeasureLayout(IDisplay<Fonts, Glyph> display, float x, float baseline,
        ref List<SKRect>? frames)
    {
        x += display.Position.X;
        baseline -= display.Position.Y;
        var rect = new SKRect(x, baseline - display.Ascent, x + display.Width, baseline + display.Descent);
        if (display is ListDisplay<Fonts, Glyph> list)
        {
            foreach (var child in list.Displays)
            {
                rect = SKRect.Union(rect, MeasureLayout(child, x, baseline, ref frames));
            }
        }
        if (display.BackColor is { IsEmpty: true })
        {
            display.BackColor = null;
            rect.Inflate(2, 2);
            (frames ??= []).Add(rect);
        }
        return rect;
    }
}
