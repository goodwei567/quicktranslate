using CSharpMath.Atom;
using CSharpMath.SkiaSharp;
using System.Globalization;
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
const string recurrence = """
    \begin{aligned}
    E_{k-2}&=1+pE_{k-1}+(1-p)E_0\\
    &=1+p\bigl[1+(1-p)E_0\bigr]+(1-p)E_0\\
    &=1+p+(1-p)(1+p)E_0.
    \end{aligned}
    """;
const string fixedPoint = @"E_0\bigl[1-(1-p)S\bigr]=S.";
const string boxed = @"\boxed{\operatorname{Var}(X)=E[X^2]-(E[X])^2}.";
const string chineseLabel = "第一个月支出为";
const string probability = @"\Pr(A)=\sum_{i=1}^{4}P_i\Pr(A\mid\text{" + chineseLabel + " }i).";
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
var sized = MathMarkdownProcessor.Process("$$\n" + recurrence + "\n$$\n\n\\(" + fixedPoint + "\\)");
Check(sized.Formulas.Values.SequenceEqual(new MathFormula[] { new(recurrence, true), new(fixedPoint, false) }),
    "Sized delimiters preserve the original inline and display source");
foreach (var formula in sized.Formulas.Values)
{
    using var image = SKBitmap.Decode((await Render(formula)).Png);
    Check(InkWidth(image) > 0 && InkWidth(image) < image.Width - 4,
        $"Reported {(formula.IsDisplay ? "aligned" : "inline")} formula renders within its bounds");
}

var lastHeight = 0;
foreach (var delimiter in new[] { @"[x]", @"\bigl[x\bigr]", @"\Bigl[x\Bigr]", @"\biggl[x\biggr]", @"\Biggl[x\Biggr]" })
{
    using var image = SKBitmap.Decode((await Render(new MathFormula(delimiter, true))).Png);
    var inkHeight = Enumerable.Range(0, image.Height)
        .Count(y => Enumerable.Range(0, image.Width).Any(x => image.GetPixel(x, y).Alpha > 0));
    Check(inkHeight > lastHeight, $"The delimiter size grows for {delimiter}");
    lastHeight = inkHeight;
}

await Render(new MathFormula(@"\big[\Big\{\biggl\langle x\biggr\rangle\Big\}\big]", true));
await Render(new MathFormula(@"\Biggl\|x\Biggm|y\Biggr\rVert+\lVert y\rVert", true));
await Render(new MathFormula(@"\left\lvert\frac{1}{2}\right\rvert+\left\backslash x\right/", true));
await Render(new MathFormula(@"\begin{aligned}\bigl\{a&=b\\c&=d\bigr\}\end{aligned}+\bigcup_n A_n", true));
Check(await FormulaRenderer.RenderAsync(new MathFormula(@"\bigl x", true), 14, 0xff000000) is null &&
    await FormulaRenderer.RenderAsync(new MathFormula(@"\bigr", true), 14, 0xff000000) is null,
    "Invalid and incomplete sized delimiters fall back to source");

var inlineFraction = await Render(new MathFormula(@"\frac{1}{2}", false));
var displayFraction = await Render(new MathFormula(@"\frac{1}{2}", true));
Check((await Render(new MathFormula(@"\dfrac{1}{2}", false))).Png.SequenceEqual(displayFraction.Png) &&
    (await Render(new MathFormula(@"\tfrac{1}{2}", true))).Png.SequenceEqual(inlineFraction.Png),
    "Explicit fraction styles match the corresponding native styles");
Check((await Render(new MathFormula(@"\dfrac{1}{2}+\frac{3}{4}", false))).Png.SequenceEqual(
        (await Render(new MathFormula(@"\left.\displaystyle\frac{1}{2}\right.+\frac{3}{4}", false))).Png),
    "The fraction style change stays inside the fraction group");

var probabilityParts = MathMarkdownProcessor.Process("\\(" + probability + "\\)\n\n$$" + probability + "$$").Formulas.Values.ToArray();
Check(probabilityParts.SequenceEqual(new MathFormula[] { new(probability, false), new(probability, true) }),
    "The Chinese probability formula preserves its original source");
if (chineseLabel.All(HasSystemGlyph))
{
    foreach (var formula in probabilityParts)
    {
        var rendered = await Render(formula);
        var boxes = await Render(formula with { LaTeX = probability.Replace(chineseLabel, new string('□', chineseLabel.Length)) });
        Check(!rendered.Png.SequenceEqual(boxes.Png),
            $"The {(formula.IsDisplay ? "display" : "inline")} probability formula renders Chinese glyphs");
    }
    var first = await Render(new MathFormula(@"\text{第}", false));
    var one = await Render(new MathFormula(@"\text{一}", false));
    Check(!first.Png.SequenceEqual(one.Png), "Distinct Chinese characters render distinct shapes");

    var nested = await Render(new MathFormula(@"\frac{P_{\text{第一个月}}}{\sqrt{\text{支出}}}", true));
    using var nestedBitmap = SKBitmap.Decode(nested.Png);
    Check(InkWidth(nestedBitmap) > 0 && InkWidth(nestedBitmap) < nestedBitmap.Width - 4,
        "Chinese text fits the bounds of scripts, fractions and roots");
    FormulaRenderer.ReleaseMemory();
    Check((await Render(new MathFormula(@"\text{第}", false))).Png.SequenceEqual(first.Png),
        "The system font can be loaded again after idle cleanup");
}
else
{
    Check(await FormulaRenderer.RenderAsync(probabilityParts[1], 14, 0xff000000) is null,
        "When Chinese fonts are unavailable, keep the formula source");
}
Check(await FormulaRenderer.RenderAsync(new MathFormula("\\text{\U0010FFFF}", true), 14, 0xff000000) is null,
    "A missing glyph falls back to source without drawing a tofu box");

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

static bool HasSystemGlyph(char character)
{
    using var face = SKFontManager.Default.MatchCharacter(null, SKFontStyle.Normal,
        [CultureInfo.CurrentUICulture.Name], character);
    return face is not null && face.GetGlyph(character) != 0;
}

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
