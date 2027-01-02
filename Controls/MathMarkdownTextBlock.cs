using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickTranslate.Services;
using Windows.Storage.Streams;

namespace QuickTranslate.Controls;

/// <summary>
/// Native Markdown with locally rendered math and stutter-free incremental streaming.
/// During streaming, completed blocks are rendered once and frozen while only the active
/// tail updates in a lightweight TextBlock; on completion it hands off seamlessly to a
/// single unified MarkdownTextBlock for full cross-paragraph selection.
/// </summary>
public sealed class MathMarkdownTextBlock : UserControl
{
    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.Register(
        nameof(SourceText), typeof(string), typeof(MathMarkdownTextBlock),
        new PropertyMetadata(string.Empty, OnContentPropertyChanged));

    public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(
        nameof(IsStreaming), typeof(bool), typeof(MathMarkdownTextBlock),
        new PropertyMetadata(false, OnContentPropertyChanged));

    public static readonly DependencyProperty IsTextSelectionEnabledProperty = DependencyProperty.Register(
        nameof(IsTextSelectionEnabled), typeof(bool), typeof(MathMarkdownTextBlock),
        new PropertyMetadata(true, OnOptionPropertyChanged));

    public static readonly DependencyProperty UsePipeTablesProperty = DependencyProperty.Register(
        nameof(UsePipeTables), typeof(bool), typeof(MathMarkdownTextBlock),
        new PropertyMetadata(true, OnOptionPropertyChanged));

    public static readonly DependencyProperty UseTaskListsProperty = DependencyProperty.Register(
        nameof(UseTaskLists), typeof(bool), typeof(MathMarkdownTextBlock),
        new PropertyMetadata(true, OnOptionPropertyChanged));

    public static readonly DependencyProperty UseAutoLinksProperty = DependencyProperty.Register(
        nameof(UseAutoLinks), typeof(bool), typeof(MathMarkdownTextBlock),
        new PropertyMetadata(true, OnOptionPropertyChanged));

    public static readonly DependencyProperty DisableHtmlProperty = DependencyProperty.Register(
        nameof(DisableHtml), typeof(bool), typeof(MathMarkdownTextBlock),
        new PropertyMetadata(true, OnOptionPropertyChanged));

    private readonly Grid _rootGrid = new();
    private readonly MarkdownTextBlock _finalMarkdown;
    private readonly DynamicFormulaImageProvider _finalImageProvider;
    private readonly StackPanel _streamingHost = new() { Spacing = 4, Visibility = Visibility.Collapsed };
    private readonly StackPanel _committedBlocksPanel = new() { Spacing = 4 };
    private readonly TextBlock _streamingTailTextBlock = new()
    {
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };
    private readonly Dictionary<BitmapCacheKey, BitmapImage> _bitmapCache = [];

    private int _revision;
    private bool _loaded;
    private bool _suspended;
    private uint? _lastFinalColor;
    private string? _lastFinalSource;
    private int _committedLength;
    private string _committedSource = string.Empty;

    private readonly record struct BitmapCacheKey(string LaTeX, bool IsDisplay, float FontSize, uint Color);

    public string SourceText
    {
        get => (string)GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public bool IsStreaming
    {
        get => (bool)GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    public bool IsTextSelectionEnabled
    {
        get => (bool)GetValue(IsTextSelectionEnabledProperty);
        set => SetValue(IsTextSelectionEnabledProperty, value);
    }

    public bool UsePipeTables
    {
        get => (bool)GetValue(UsePipeTablesProperty);
        set => SetValue(UsePipeTablesProperty, value);
    }

    public bool UseTaskLists
    {
        get => (bool)GetValue(UseTaskListsProperty);
        set => SetValue(UseTaskListsProperty, value);
    }

    public bool UseAutoLinks
    {
        get => (bool)GetValue(UseAutoLinksProperty);
        set => SetValue(UseAutoLinksProperty, value);
    }

    public bool DisableHtml
    {
        get => (bool)GetValue(DisableHtmlProperty);
        set => SetValue(DisableHtmlProperty, value);
    }

    public MathMarkdownTextBlock()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Top;

        _finalImageProvider = new DynamicFormulaImageProvider(this);
        _finalMarkdown = CreateMarkdownBlock(_finalImageProvider);
        _finalMarkdown.Visibility = Visibility.Collapsed;

        _streamingHost.Children.Add(_committedBlocksPanel);
        _streamingHost.Children.Add(_streamingTailTextBlock);

        _rootGrid.Children.Add(_finalMarkdown);
        _rootGrid.Children.Add(_streamingHost);
        Content = _rootGrid;

        RegisterPropertyChangedCallback(FontSizeProperty, (_, _) => SyncTypographyAndRefresh());
        RegisterPropertyChangedCallback(ForegroundProperty, (_, _) => SyncTypographyAndRefresh());

        Loaded += (_, _) =>
        {
            _loaded = true;
            SyncTypography();
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            ReleaseRenderedContent();
        };
        ActualThemeChanged += (_, _) =>
        {
            _bitmapCache.Clear();
            SyncTypographyAndRefresh();
        };
    }

    private static void OnContentPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((MathMarkdownTextBlock)sender).Refresh();

    private static void OnOptionPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((MathMarkdownTextBlock)sender).SyncOptions();

    private MarkdownTextBlock CreateMarkdownBlock(DynamicFormulaImageProvider imageProvider) => new()
    {
        FontSize = FontSize,
        Foreground = Foreground,
        IsTextSelectionEnabled = IsTextSelectionEnabled,
        UsePipeTables = UsePipeTables,
        UseTaskLists = UseTaskLists,
        UseAutoLinks = UseAutoLinks,
        DisableHtml = DisableHtml,
        Config = new MarkdownConfig { ImageProvider = imageProvider }
    };

    private void SyncOptions()
    {
        ApplyOptions(_finalMarkdown);
        _streamingTailTextBlock.IsTextSelectionEnabled = IsTextSelectionEnabled;
        foreach (var child in _committedBlocksPanel.Children)
        {
            if (child is MarkdownTextBlock block)
            {
                ApplyOptions(block);
            }
        }
    }

    private void ApplyOptions(MarkdownTextBlock block)
    {
        block.IsTextSelectionEnabled = IsTextSelectionEnabled;
        block.UsePipeTables = UsePipeTables;
        block.UseTaskLists = UseTaskLists;
        block.UseAutoLinks = UseAutoLinks;
        block.DisableHtml = DisableHtml;
    }

    private void SyncTypography()
    {
        _finalMarkdown.FontSize = FontSize;
        _finalMarkdown.Foreground = Foreground;
        _streamingTailTextBlock.FontSize = FontSize;
        _streamingTailTextBlock.LineHeight = Math.Round(FontSize * 1.48);
        _streamingTailTextBlock.Foreground = Foreground;
        foreach (var child in _committedBlocksPanel.Children)
        {
            if (child is MarkdownTextBlock block)
            {
                block.FontSize = FontSize;
                block.Foreground = Foreground;
            }
        }
    }

    private void SyncTypographyAndRefresh()
    {
        SyncTypography();
        if (_loaded)
        {
            Refresh();
        }
    }

    private uint GetForegroundArgb()
    {
        var brush = Foreground as SolidColorBrush;
        var color = brush?.Color ?? (ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
        return ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
    }

    internal void SetRenderingSuspended(bool suspended)
    {
        if (_suspended == suspended) return;
        _suspended = suspended;
        if (suspended)
        {
            ReleaseRenderedContent();
        }
        else
        {
            Refresh();
        }
    }

    private void ReleaseRenderedContent()
    {
        _revision++;
        _lastFinalSource = null;
        _lastFinalColor = null;
        if (!string.IsNullOrEmpty(_finalMarkdown.Text))
        {
            _finalMarkdown.Text = string.Empty;
        }
        _finalMarkdown.Visibility = Visibility.Collapsed;
        _streamingHost.Visibility = Visibility.Collapsed;
        _finalImageProvider.Clear();
        _bitmapCache.Clear();
        ClearStreamingState();
    }

    private void Refresh()
    {
        if (!_loaded || _suspended)
        {
            return;
        }

        var source = SourceText ?? string.Empty;
        if (source.Length == 0)
        {
            ReleaseRenderedContent();
            return;
        }

        if (IsStreaming)
        {
            UpdateStreamingView(source);
            return;
        }

        _ = RenderFinalAsync(source);
    }

    private void UpdateStreamingView(string source)
    {
        if (_finalMarkdown.Visibility != Visibility.Collapsed)
        {
            _finalMarkdown.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrEmpty(_finalMarkdown.Text))
            {
                _finalMarkdown.Text = string.Empty;
            }
            _lastFinalSource = null;
        }

        if (_streamingHost.Visibility != Visibility.Visible)
        {
            _streamingHost.Visibility = Visibility.Visible;
        }

        // If the stream restarted or text was replaced instead of appended, reset committed blocks.
        if (_committedLength > 0 &&
            !source.AsSpan().StartsWith(_committedSource.AsSpan(0, _committedLength)))
        {
            ClearStreamingState();
        }

        var safeCommitEnd = FindSafeCommitEnd(source, _committedLength);
        if (safeCommitEnd > _committedLength)
        {
            var completedChunk = source[_committedLength..safeCommitEnd].Trim();
            _committedLength = safeCommitEnd;
            _committedSource = source;

            if (completedChunk.Length > 0)
            {
                var argb = GetForegroundArgb();
                var revision = _revision;
                var provider = new DynamicFormulaImageProvider(this);
                var block = CreateMarkdownBlock(provider);
                if (completedChunk.IndexOfAny(['$', '\\']) < 0)
                {
                    block.Text = completedChunk;
                    _committedBlocksPanel.Children.Add(block);
                }
                else
                {
                    // Show a zero-latency text placeholder while math formulas render off-thread
                    // so the committed paragraph never vanishes for a frame and jolts the ScrollViewer.
                    var placeholder = new TextBlock
                    {
                        Text = completedChunk,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = FontSize,
                        LineHeight = Math.Round(FontSize * 1.48),
                        Foreground = Foreground,
                        IsTextSelectionEnabled = IsTextSelectionEnabled
                    };
                    _committedBlocksPanel.Children.Add(placeholder);
                    _ = RenderBlockAsync(block, provider, placeholder, completedChunk, argb, revision);
                }
            }
        }

        var tail = _committedLength == 0
            ? source
            : source[_committedLength..].TrimStart('\r', '\n');
        _streamingTailTextBlock.Text = tail;
        _streamingTailTextBlock.Visibility = tail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RenderBlockAsync(
        MarkdownTextBlock block,
        DynamicFormulaImageProvider provider,
        UIElement placeholder,
        string chunk,
        uint argb,
        int revision)
    {
        try
        {
            var prepared = await PrepareMarkdownWithMathAsync(chunk, argb, revision);
            if (!_loaded || revision != _revision || prepared is null)
            {
                return;
            }

            if (prepared.Formulas.Count > 0)
            {
                provider.Update(prepared.Formulas, prepared.Images, argb);
            }
            block.Text = prepared.Markdown;
            ReplaceCommittedPlaceholder(placeholder, block);
        }
        catch (Exception)
        {
            if (_loaded && revision == _revision)
            {
                block.Text = chunk;
                ReplaceCommittedPlaceholder(placeholder, block);
            }
        }
    }

    private void ReplaceCommittedPlaceholder(UIElement placeholder, MarkdownTextBlock block)
    {
        var index = _committedBlocksPanel.Children.IndexOf(placeholder);
        if (index >= 0)
        {
            _committedBlocksPanel.Children[index] = block;
        }
    }

    private async Task RenderFinalAsync(string source)
    {
        var revision = ++_revision;
        var argb = GetForegroundArgb();
        if (string.Equals(source, _lastFinalSource, StringComparison.Ordinal) &&
            _lastFinalColor == argb &&
            _finalMarkdown.Visibility == Visibility.Visible)
        {
            if (_streamingHost.Visibility != Visibility.Collapsed)
            {
                _streamingHost.Visibility = Visibility.Collapsed;
                ClearStreamingState();
            }
            return;
        }

        if (source.IndexOfAny(['$', '\\']) < 0)
        {
            _finalImageProvider.Clear();
            _lastFinalColor = argb;
            _lastFinalSource = source;
            _finalMarkdown.Text = source;
            _finalMarkdown.Visibility = Visibility.Visible;
            if (_streamingHost.Visibility != Visibility.Collapsed)
            {
                _streamingHost.Visibility = Visibility.Collapsed;
                ClearStreamingState();
            }
            return;
        }

        try
        {
            var prepared = await PrepareMarkdownWithMathAsync(source, argb, revision);
            if (!_loaded || revision != _revision || prepared is null)
            {
                return;
            }

            if (_lastFinalColor != argb && !string.IsNullOrEmpty(_finalMarkdown.Text))
            {
                _finalMarkdown.Text = string.Empty;
            }

            _lastFinalColor = argb;
            _lastFinalSource = source;
            if (prepared.Formulas.Count > 0)
            {
                _finalImageProvider.Update(prepared.Formulas, prepared.Images, argb);
            }
            else
            {
                _finalImageProvider.Clear();
            }

            _finalMarkdown.Text = prepared.Markdown;
            _finalMarkdown.Visibility = Visibility.Visible;
            if (_streamingHost.Visibility != Visibility.Collapsed)
            {
                _streamingHost.Visibility = Visibility.Collapsed;
                ClearStreamingState();
            }
        }
        catch (Exception)
        {
            if (_loaded && revision == _revision)
            {
                _lastFinalSource = source;
                _finalMarkdown.Text = source;
                _finalMarkdown.Visibility = Visibility.Visible;
                if (_streamingHost.Visibility != Visibility.Collapsed)
                {
                    _streamingHost.Visibility = Visibility.Collapsed;
                    ClearStreamingState();
                }
            }
        }
    }

    private sealed record PreparedMathMarkdown(
        string Markdown,
        IReadOnlyDictionary<string, MathFormula> Formulas,
        IReadOnlyDictionary<string, FormulaImage> Images);

    private async Task<PreparedMathMarkdown?> PrepareMarkdownWithMathAsync(string source, uint argb, int revision)
    {
        var fontSize = FontSize;
        var parsed = await Task.Run(() => MathMarkdownProcessor.Process(source));
        if (!_loaded || revision != _revision)
        {
            return null;
        }

        if (parsed.Formulas.Count == 0)
        {
            return new PreparedMathMarkdown(source, parsed.Formulas, new Dictionary<string, FormulaImage>());
        }

        var images = new Dictionary<string, FormulaImage>(parsed.Formulas.Count);
        var markdown = parsed.Markdown;
        var pixels = 0d;
        foreach (var (url, formula) in parsed.Formulas)
        {
            var rendered = pixels >= 2_000_000 ? null : await FormulaRenderer.RenderAsync(formula, fontSize, argb);
            if (!_loaded || revision != _revision)
            {
                return null;
            }

            // Bound decoded bitmap memory as well as the shared compressed cache.
            var imagePixels = rendered is null ? 0 : rendered.Width * rendered.Height * 4;
            if (rendered is null || pixels + imagePixels > 2_000_000)
            {
                markdown = markdown.Replace(MathMarkdownProcessor.ImageMarkdown(url, formula),
                    MathMarkdownProcessor.LiteralMarkdown(formula));
                continue;
            }

            pixels += imagePixels;
            images.Add(url, rendered);
        }

        return new PreparedMathMarkdown(markdown, parsed.Formulas, images);
    }

    private void ClearStreamingState()
    {
        _committedBlocksPanel.Children.Clear();
        _streamingTailTextBlock.Text = string.Empty;
        _streamingTailTextBlock.Visibility = Visibility.Collapsed;
        _committedLength = 0;
        _committedSource = string.Empty;
    }

    private async Task<BitmapImage> GetOrCreateBitmapAsync(MathFormula formula, FormulaImage rendered, uint argb)
    {
        var key = new BitmapCacheKey(formula.LaTeX, formula.IsDisplay, (float)Math.Clamp(FontSize, 10, 32), argb);
        if (_bitmapCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var revision = _revision;
        var bitmap = new BitmapImage();
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(rendered.Png);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);

        if (_loaded && !_suspended && revision == _revision && _bitmapCache.Count < 96)
        {
            _bitmapCache[key] = bitmap;
        }
        return bitmap;
    }

    /// <summary>
    /// Finds the furthest paragraph break (\n\n) after <paramref name="startIndex"/> that is
    /// outside fenced code blocks, display math blocks, pipe tables, blockquotes, and ordered list
    /// continuations so committed streaming blocks never split an incomplete Markdown construct.
    /// </summary>
    private static int FindSafeCommitEnd(string source, int startIndex)
    {
        var inCodeFence = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        var inDollarMath = false;
        var inBracketMath = false;
        var nonWhitespaceInChunk = 0;
        var lastSafeEnd = startIndex;

        var i = startIndex;
        var length = source.Length;
        while (i < length)
        {
            var lineStart = i;
            var newlineIndex = source.IndexOf('\n', i);
            if (newlineIndex < 0)
            {
                break;
            }

            var lineEnd = newlineIndex + 1;
            var contentEnd = newlineIndex > lineStart && source[newlineIndex - 1] == '\r'
                ? newlineIndex - 1
                : newlineIndex;
            var lineSpan = source.AsSpan(lineStart, contentEnd - lineStart);
            var trimmedStart = lineSpan.TrimStart(' ');
            var leadingSpaces = lineSpan.Length - trimmedStart.Length;

            if (trimmedStart.Length == 0 || trimmedStart.Trim().Length == 0)
            {
                if (!inCodeFence && !inDollarMath && !inBracketMath && nonWhitespaceInChunk >= 24)
                {
                    var nextContentPos = SkipBlankLines(source, lineEnd);
                    if (nextContentPos < length && !IsUnsafeSplitContinuation(source, nextContentPos))
                    {
                        lastSafeEnd = lineEnd;
                        nonWhitespaceInChunk = 0;
                    }
                }

                i = lineEnd;
                continue;
            }

            nonWhitespaceInChunk += trimmedStart.Length;

            if (leadingSpaces <= 3 && (trimmedStart[0] == '`' || trimmedStart[0] == '~'))
            {
                var marker = trimmedStart[0];
                var count = 0;
                while (count < trimmedStart.Length && trimmedStart[count] == marker)
                {
                    count++;
                }

                if (count >= 3)
                {
                    if (!inCodeFence)
                    {
                        inCodeFence = true;
                        fenceChar = marker;
                        fenceLength = count;
                    }
                    else if (marker == fenceChar && count >= fenceLength && trimmedStart[count..].Trim().Length == 0)
                    {
                        inCodeFence = false;
                        fenceChar = '\0';
                        fenceLength = 0;
                    }

                    i = lineEnd;
                    continue;
                }
            }

            if (!inCodeFence)
            {
                UpdateDisplayMathState(lineSpan, ref inDollarMath, ref inBracketMath);
            }

            i = lineEnd;
        }

        return lastSafeEnd;
    }

    private static int SkipBlankLines(string source, int index)
    {
        var i = index;
        var length = source.Length;
        while (i < length)
        {
            var c = source[i];
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                i++;
                continue;
            }
            break;
        }
        return i;
    }

    private static bool IsUnsafeSplitContinuation(string source, int nextLineNonSpaceIndex)
    {
        var ch = source[nextLineNonSpaceIndex];
        // Don't split pipe tables, blockquotes, or reference link definitions mid-construct.
        if (ch is '|' or '>' or '[')
        {
            return true;
        }

        // Don't split loose ordered lists (e.g. "2. ...") so numbering stays continuous.
        if (char.IsAsciiDigit(ch))
        {
            var j = nextLineNonSpaceIndex;
            while (j < source.Length && char.IsAsciiDigit(source[j]))
            {
                j++;
            }
            if (j < source.Length && (source[j] == '.' || source[j] == ')'))
            {
                return true;
            }
        }

        return false;
    }

    private static void UpdateDisplayMathState(ReadOnlySpan<char> line, ref bool inDollarMath, ref bool inBracketMath)
    {
        for (var i = 0; i < line.Length - 1; i++)
        {
            if (line[i] == '\\')
            {
                if (line[i + 1] == '[')
                {
                    inBracketMath = true;
                    i++;
                }
                else if (line[i + 1] == ']')
                {
                    inBracketMath = false;
                    i++;
                }
                else
                {
                    i++; // Skip escaped character.
                }
                continue;
            }

            if (line[i] == '$' && line[i + 1] == '$')
            {
                inDollarMath = !inDollarMath;
                i++;
            }
        }
    }

    private sealed class DynamicFormulaImageProvider(MathMarkdownTextBlock owner) : IImageProvider
    {
        private IReadOnlyDictionary<string, MathFormula>? _formulas;
        private IReadOnlyDictionary<string, FormulaImage>? _images;
        private uint _argb;

        public void Update(
            IReadOnlyDictionary<string, MathFormula> formulas,
            IReadOnlyDictionary<string, FormulaImage> images,
            uint argb)
        {
            _formulas = formulas;
            _images = images;
            _argb = argb;
        }

        public void Clear()
        {
            _formulas = null;
            _images = null;
        }

        public bool ShouldUseThisProvider(string url) =>
            url.StartsWith(MathMarkdownProcessor.ImagePrefix, StringComparison.Ordinal);

        public async Task<Image> GetImage(string url)
        {
            var image = new Image { Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
            if (_formulas is null || _images is null ||
                !_formulas.TryGetValue(url, out var formula) ||
                !_images.TryGetValue(url, out var rendered))
            {
                return image;
            }

            var bitmap = await owner.GetOrCreateBitmapAsync(formula, rendered, _argb);
            image.Source = bitmap;
            FitToAnswerWidth(image, rendered.Width, rendered.Height);
            if (!formula.IsDisplay)
            {
                image.Transform3D = new Microsoft.UI.Xaml.Media.Media3D.CompositeTransform3D { TranslateY = 3 };
            }
            AutomationProperties.SetName(image, formula.LaTeX);
            ToolTipService.SetToolTip(image, formula.LaTeX);
            return image;
        }

        private void FitToAnswerWidth(Image image, double width, double height)
        {
            void Resize(double answerWidth)
            {
                var available = answerWidth > 0 ? Math.Max(1, answerWidth - 32) : 420;
                var ratio = Math.Min(1, available / width);
                image.Width = width * ratio;
                image.Height = height * ratio;
            }

            void OnAnswerSizeChanged(object sender, SizeChangedEventArgs args)
            {
                if (args.PreviousSize.Width != args.NewSize.Width)
                {
                    Resize(args.NewSize.Width);
                }
            }

            Resize(owner.ActualWidth);
            image.Loaded += (_, _) =>
            {
                owner.SizeChanged += OnAnswerSizeChanged;
                Resize(owner.ActualWidth);
            };
            image.Unloaded += (_, _) => owner.SizeChanged -= OnAnswerSizeChanged;
        }
    }
}
