using CSharpMath.Atom;
using CSharpMath.SkiaSharp;
using QuickTranslate.Services;
using SkiaSharp;

const string mean = @"\mu=E[X]";
const string derivation = """
    \begin{aligned}
    \operatorname{Var}(X)&=E[X^2-2\mu X+\mu^2]\\
    &=E[X^2]-2\mu E[X]+\mu^2\\
    &=E[X^2]-2\mu^2+\mu^2\\
    &=E[X^2]-\mu^2.
    \end{aligned}
    """;
const string boxed = @"\boxed{\operatorname{Var}(X)=E[X^2]-(E[X])^2}.";
const string reply = "设均值为 \\(" + mean + "\\)。\n\n$$\n" + derivation + "\n$$\n\n$$" + boxed + "$$";
var parts = MathMarkdownProcessor.Process(reply).Formulas.Values.ToArray();
Check(parts.SequenceEqual(new MathFormula[] { new(mean, false), new(derivation, true), new(boxed, true) }),
    "Markdown preserves the original formula sources and display modes");

var compact = await Render(parts[0]);
var spaced = await Render(new MathFormula(@"\mu = E[X]", false));
Check(compact.Png.SequenceEqual(spaced.Png), "A control word touching '=' renders like the spaced version");

foreach (var font in new[] { 10, 14, 22, 32 })
{
    // Compare against the same typesetter on a generously sized canvas. Its
    // reported width ignores the continuation indent in the second row.
    using var actual = SKBitmap.Decode((await Render(parts[1], font)).Png);
    using var reference = new SKBitmap(actual.Width + 1024, actual.Height);
    using var canvas = new SKCanvas(reference);
    canvas.Clear(SKColors.Transparent);
    var painter = new MathPainter { FontSize = font, LineStyle = LineStyle.Display, LaTeX = derivation };
    var bounds = painter.Measure();
    canvas.Scale(2);
    painter.Draw(canvas, 3, 3 - bounds.Y);
    Check(InkWidth(actual) == InkWidth(reference) && InkWidth(actual) < actual.Width - 4,
        $"Aligned continuation keeps the last term at {font} pt");
}

using (var image = SKBitmap.Decode((await Render(parts[2])).Png))
{
    var hasFrame = Enumerable.Range(0, image.Height).Count(y =>
        Enumerable.Range(0, image.Width).Count(x => image.GetPixel(x, y).Alpha > 0) > image.Width * 0.85) >= 2;
    Check(hasFrame, "Boxed variance has both horizontal frame edges");
}

await Render(new MathFormula(@"\boxed{\frac{\alpha=1}{\sqrt{a^2+b^2}}}+\boxed{y}", true));
Check(await FormulaRenderer.RenderAsync(new MathFormula(@"\boxed{a", true), 14, 0xff000000) is null,
    "Unbalanced box falls back to source");
Check(await FormulaRenderer.RenderAsync(new MathFormula(@"\notARealCommand{x}", true), 14, 0xff000000) is null,
    "Unknown commands still fall back to source");
Check(MathMarkdownProcessor.Process("$$" + boxed).Formulas.Count == 0 &&
      MathMarkdownProcessor.Process("$$" + boxed + "$$").Formulas.Count == 1,
    "A streamed formula becomes eligible only after the closing delimiter");
Check(MathMarkdownProcessor.Process("`\\(" + mean + "\\)`").Formulas.Count == 0,
    "Inline code stays literal");
FormulaRenderer.ReleaseMemory();
Check((await Render(parts[0])).Png.SequenceEqual(compact.Png), "Cache eviction preserves rendering");

static int InkWidth(SKBitmap bitmap)
{
    int left = bitmap.Width, right = -1;
    for (var y = 0; y < bitmap.Height; y++)
    for (var x = 0; x < bitmap.Width; x++)
    {
        if (bitmap.GetPixel(x, y).Alpha == 0) continue;
        left = Math.Min(left, x);
        right = Math.Max(right, x);
    }
    return right - left + 1;
}

static async Task<FormulaImage> Render(MathFormula formula, int font = 14) =>
    await FormulaRenderer.RenderAsync(formula, font, 0xff000000) ??
        throw new InvalidOperationException($"Could not render {formula.LaTeX}");

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}
