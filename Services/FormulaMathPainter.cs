using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CSharpMath.Display;
using CSharpMath.Display.FrontEnd;
using CSharpMath.Rendering.BackEnd;
using CSharpMath.SkiaSharp;
using SkiaSharp;
using Typography.OpenFont;
using Glyph = CSharpMath.Rendering.BackEnd.Glyph;

namespace QuickTranslate.Services;

internal sealed class FormulaMathPainter : MathPainter
{
    protected override void UpdateDisplayCore(float unused)
    {
        if (!_displayChanged)
        {
            return;
        }

        var native = TypesettingContext.Instance;
        var context = new TypesettingContext<Fonts, Glyph>(native.MathFontCloner,
            native.GlyphBoundsProvider, new SystemGlyphFinder(), native.MathTable);
        Display = Content is null ? null : Typesetter.CreateLine(Content, Fonts, context, LineStyle);
        _displayChanged = false;
    }

    internal static void ReleaseFallbackFont() => SystemGlyphFinder.ReleaseFont();

    private sealed class SystemGlyphFinder : IGlyphFinder<Fonts, Glyph>
    {
        private static readonly string[] PreferredLanguages = [CultureInfo.CurrentUICulture.Name];

        // Reuse the usual fallback across formulas without keeping a large font alive.
        // FormulaRenderer serializes access and resets the cache when idle.
        private static (FontKey Key, WeakReference<Typeface> Typeface)? _lastFont;
        private readonly Dictionary<FontKey, Typeface> _fonts = [];
        private readonly Dictionary<int, Glyph> _glyphs = [];
        private readonly record struct FontKey(string Family, int Weight, int Width, SKFontStyleSlant Slant);

        internal static void ReleaseFont() => _lastFont = null;

        public Glyph EmptyGlyph => Glyph.Empty;
        public bool GlyphIsEmpty(Glyph glyph) => glyph.IsEmpty;

        public Glyph FindGlyphForCharacterAtIndex(Fonts fonts, int index, string text) =>
            FindGlyph(fonts, GlyphFinder.Instance.GetCodepoint(text, index));

        public IEnumerable<Glyph> FindGlyphs(Fonts fonts, string text)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                yield return FindGlyph(fonts, rune.Value);
            }
        }

        private Glyph FindGlyph(Fonts fonts, int codePoint)
        {
            foreach (var font in fonts)
            {
                var index = font.GetGlyphIndex(codePoint);
                if (index != 0)
                {
                    return new Glyph(font, font.GetGlyph(index));
                }
            }

            if (_glyphs.TryGetValue(codePoint, out var glyph))
            {
                return glyph;
            }

            using var systemFont = SKFontManager.Default.MatchCharacter(null, SKFontStyle.Normal,
                PreferredLanguages, codePoint);
            var fallback = systemFont is null ? null : GetTypeface(systemFont);
            var fallbackIndex = fallback?.GetGlyphIndex(codePoint) ?? 0;
            if (fallback is null || fallbackIndex == 0)
            {
                throw new InvalidOperationException($"No outline for U+{codePoint:X} in the available formula fonts.");
            }

            glyph = new Glyph(fallback, fallback.GetGlyph(fallbackIndex));
            _glyphs.Add(codePoint, glyph);
            return glyph;
        }

        private Typeface? GetTypeface(SKTypeface systemFont)
        {
            var key = new FontKey(systemFont.FamilyName, systemFont.FontWeight, systemFont.FontWidth, systemFont.FontSlant);
            if (_fonts.TryGetValue(key, out var typeface))
            {
                return typeface;
            }

            // A system font can be tens of megabytes. Limit how many one formula can load.
            if (_fonts.Count >= 3)
            {
                return null;
            }

            if (_lastFont is not { } cached || cached.Key != key || !cached.Typeface.TryGetTarget(out typeface))
            {
                typeface = ReadTypeface(systemFont);
            }
            if (typeface is not null)
            {
                if (_fonts.Count == 0)
                {
                    _lastFont = (key, new WeakReference<Typeface>(typeface));
                }
                _fonts.Add(key, typeface);
            }
            return typeface;
        }

        private static Typeface? ReadTypeface(SKTypeface systemFont)
        {
            using var asset = systemFont.OpenStream(out var faceIndex);
            if (asset is null)
            {
                return null;
            }
            using var data = SKData.Create(asset);
            if (data is null || data.Size < 12)
            {
                return null;
            }
            using var stream = data.AsStream();

            // Skia returns a face index while Typography expects its byte offset in a collection.
            using var header = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            var offset = 0;
            if (header.ReadUInt32() == 0x66637474) // "ttcf"
            {
                stream.Position = 8;
                var faceCount = BinaryPrimitives.ReverseEndianness(header.ReadUInt32());
                if (faceIndex < 0 || faceIndex >= faceCount || 16L + faceIndex * 4L > stream.Length)
                {
                    return null;
                }
                stream.Position = 12L + faceIndex * 4L;
                offset = BinaryPrimitives.ReverseEndianness(header.ReadInt32());
                if (offset <= 0 || offset > stream.Length - 12)
                {
                    return null;
                }
            }
            stream.Position = 0;

            var typeface = new OpenFontReader().Read(stream, offset);
            if (typeface is null || typeface.IsBitmapFont)
            {
                return null;
            }
            if (typeface.IsCffFont)
            {
                typeface.UpdateAllCffGlyphBounds();
            }
            return typeface;
        }
    }
}
