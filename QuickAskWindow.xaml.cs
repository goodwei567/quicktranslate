using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickTranslate.Models;
using QuickTranslate.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.UI.Core;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;

namespace QuickTranslate;

/// <summary>
/// Free-form assistant that never reads the selection. Opened by its own global shortcut
/// so it can be typed into immediately, and reused between invocations.
/// </summary>
public sealed partial class QuickAskWindow : Window
{
    private const int MaxHistoryTurns = 10;

    private readonly MagpieTranslationService _translator;
    private readonly TargetLanguageService _targetLanguage;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly ObservableCollection<ConversationTurn> _conversation = [];
    private readonly ThemeSettings _themeSettings;
    private AppSettings _settings;
    private CancellationTokenSource? _activeCancellation;
    private CancellationTokenSource? _pasteCancellation;
    private byte[]? _pendingPng;
    private bool _isSending;
    private bool _syncingModel;
    private bool _isRefreshingModels;
    private bool _modelsLoaded;
    private bool _isComposing;
    private int _compositionLength;
    private bool _hadNonEmptyComposition;
    private bool _suppressCurrentEnterKey;
    private long _suppressEnterUntilTick;
    private bool _autoFollowBottom = true;
    private double _lastScrollOffset;
    private double _lastScrollableHeight;
    private bool _allowClose;

    public bool IsClosed { get; private set; }
    internal bool IsSending => _isSending;
    public CancellationToken LifetimeToken { get; }

    public QuickAskWindow(AppSettings settings, MagpieTranslationService translator)
    {
        _translator = translator;
        _targetLanguage = App.Current.TargetLanguage;
        _settings = CloneSettings(settings);
        LifetimeToken = _lifetimeCancellation.Token;

        InitializeComponent();
        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
        ConversationItems.ItemsSource = _conversation;
        BodyScroller.AddHandler(UIElement.PointerWheelChangedEvent,
            new PointerEventHandler(BodyScroller_PointerWheelChanged), handledEventsToo: true);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(PopupTitleBar);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        ApplyCaptionColors();
        RoundCorners();
        SyncModelSelection();
        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        Activated += OnWindowActivated;
        _themeSettings.Changed += ThemeSettings_Changed;
        App.Current.Settings.Saved += Settings_Saved;
        Closed += OnClosed;
    }

    public void PrepareForOpen(AppSettings settings, IntPtr sourceWindow)
    {
        if (IsClosed)
        {
            return;
        }

        _settings = CloneSettings(settings);
        _settings.TargetLanguage = _targetLanguage.CurrentLanguage;
        if (ConversationItems.ItemsSource is null)
        {
            ConversationItems.ItemsSource = _conversation;
            ScrollToLatest();
        }
        SyncModelSelection();
        if (!_modelsLoaded)
        {
            _ = RefreshModelsAsync(_settings.ModelId);
        }
        AskErrorBar.IsOpen = string.IsNullOrWhiteSpace(_settings.ModelId);
        AskErrorBar.Message = "还没有选择模型。请先到设置页连接 Magpie 并选择一个模型。";
        EmptyStatePanel.Visibility = _conversation.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResetImeState();
        PlaceAtTopRight(sourceWindow);
    }

    public void ShowAndFocus()
    {
        if (IsClosed)
        {
            return;
        }

        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        ForceForeground();
        Activate();
        _ = FocusComposerAsync();
    }

    private void ForceForeground()
    {
        var window = WindowNative.GetWindowHandle(this);
        var foreground = GetForegroundWindow();
        if (foreground == window)
        {
            return;
        }

        var foregroundThread = foreground == IntPtr.Zero ? 0u : GetWindowThreadProcessId(foreground, out _);
        var currentThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != currentThread &&
                       AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            BringWindowToTop(window);
            _ = SetForegroundWindow(window);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }

    private async Task FocusComposerAsync()
    {
        // Activation completes asynchronously, so retry briefly instead of focusing once too early.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(60);
            if (IsClosed)
            {
                return;
            }

            if (QuestionTextBox.Focus(FocusState.Programmatic))
            {
                QuestionTextBox.SelectionStart = QuestionTextBox.Text.Length;
                return;
            }
        }
    }

    private void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        // Only auto-focus when programmatically activated (hotkey/tray); clicking an answer or dropdown keeps user focus.
        if (args.WindowActivationState == WindowActivationState.CodeActivated && !IsClosed)
        {
            _ = FocusComposerAsync();
        }
    }

    private void Settings_Saved(object? sender, EventArgs e)
    {
        if (IsClosed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsClosed)
            {
                return;
            }

            _settings = CloneSettings(App.Current.Settings.Load());
            _settings.TargetLanguage = _targetLanguage.CurrentLanguage;
            SyncModelSelection();
        });
    }

    private void SyncModelSelection()
    {
        _syncingModel = true;
        try
        {
            var items = ModelComboBox.Items.OfType<MagpieModel>().ToList();
            var selected = items.FirstOrDefault(model =>
                model.Id.Equals(_settings.ModelId, StringComparison.OrdinalIgnoreCase));
            if (selected is null && !string.IsNullOrWhiteSpace(_settings.ModelId))
            {
                // Keep a saved model visible even when Magpie has not answered yet
                // or no longer lists it (for example after renaming a route).
                selected = new MagpieModel(_settings.ModelId, $"{_settings.ModelId}（当前）", "unknown");
                items.Insert(0, selected);
                ModelComboBox.ItemsSource = items;
            }
            ModelComboBox.SelectedItem = selected;
        }
        finally
        {
            _syncingModel = false;
        }
    }

    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingModel || IsClosed || ModelComboBox.SelectedItem is not MagpieModel model)
        {
            return;
        }

        _settings.ModelId = model.Id;
        try
        {
            var settings = App.Current.Settings.Load();
            settings.ModelId = model.Id;
            App.Current.Settings.Save(settings);
            AskErrorBar.IsOpen = false;
        }
        catch (Exception ex)
        {
            AskErrorBar.IsOpen = true;
            AskErrorBar.Message = $"模型已切换，但未能保存：{ex.Message}";
        }
    }

    private async void RefreshModels_Click(object sender, RoutedEventArgs e) =>
        await RefreshModelsAsync(ModelComboBox.SelectedValue as string ?? _settings.ModelId);

    private async Task RefreshModelsAsync(string? preferredModel)
    {
        if (_isRefreshingModels || IsClosed)
        {
            return;
        }

        _isRefreshingModels = true;
        RefreshModelsButton.IsEnabled = false;
        try
        {
            var models = await _translator.GetModelsAsync(_settings.MagpieBaseUrl, LifetimeToken);
            _modelsLoaded = true;
            _syncingModel = true;
            ModelComboBox.ItemsSource = models;
            var selected = models.FirstOrDefault(model =>
                model.Id.Equals(preferredModel, StringComparison.OrdinalIgnoreCase));
            ModelComboBox.SelectedItem = selected;
            _syncingModel = false;
            SyncModelSelection();
            AskErrorBar.IsOpen = models.Count == 0;
            if (models.Count == 0)
            {
                AskErrorBar.Message = "Magpie 未返回可用模型。请确认 Magpie 正在运行并已配置模型。";
            }
        }
        catch (Exception ex)
        {
            _syncingModel = false;
            AskErrorBar.IsOpen = true;
            AskErrorBar.Message = ex.Message;
        }
        finally
        {
            _isRefreshingModels = false;
            RefreshModelsButton.IsEnabled = true;
        }
    }

    private DataPackageView? GetClipboardImage(bool showMissing)
    {
        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Bitmap))
            {
                return content;
            }
            if (showMissing)
            {
                AskErrorBar.Message = "剪贴板里没有图片。请先截图或复制图片。";
                AskErrorBar.IsOpen = true;
            }
        }
        catch (Exception)
        {
            AskErrorBar.Message = "暂时无法读取剪贴板，请稍后重试。";
            AskErrorBar.IsOpen = true;
        }
        return null;
    }

    private async void PasteScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (GetClipboardImage(showMissing: true) is { } image)
        {
            await PasteScreenshotAsync(image);
        }
        if (!IsClosed) QuestionTextBox.Focus(FocusState.Programmatic);
    }

    private async Task PasteScreenshotAsync(DataPackageView image)
    {
        _pasteCancellation?.Cancel();
        using var paste = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        _pasteCancellation = paste;
        UpdateComposerState();
        try
        {
            var (png, width, height) = await ScreenshotCaptureService.ReadClipboardImageAsync(image, paste.Token);
            using var stream = new MemoryStream(png, writable: false).AsRandomAccessStream();
            var preview = new BitmapImage();
            if (width >= height && width > 320) preview.DecodePixelWidth = 320;
            else if (height > 320) preview.DecodePixelHeight = 320;
            await preview.SetSourceAsync(stream).AsTask(paste.Token);
            paste.Token.ThrowIfCancellationRequested();

            _pendingPng = png;
            AttachmentPreview.Source = preview;
            AttachmentLabel.Text = $"截图  {width} × {height}";
            AttachmentPanel.Visibility = Visibility.Visible;
            QuestionTextBox.PlaceholderText = "想问这张图什么？";
            AskErrorBar.IsOpen = false;
        }
        catch (OperationCanceledException) when (paste.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (paste.IsCancellationRequested) return;
            AskErrorBar.Message = ex is InvalidDataException ? ex.Message : "无法读取这张图片，请重新截图后粘贴。";
            AskErrorBar.IsOpen = true;
        }
        finally
        {
            if (ReferenceEquals(_pasteCancellation, paste))
            {
                _pasteCancellation = null;
                UpdateComposerState();
            }
        }
    }

    private void ClearAttachment()
    {
        _pasteCancellation?.Cancel();
        _pasteCancellation = null;
        _pendingPng = null;
        AttachmentPreview.Source = null;
        AttachmentPanel.Visibility = Visibility.Collapsed;
        QuestionTextBox.PlaceholderText = "问点什么…";
        UpdateComposerState();
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        ClearAttachment();
        QuestionTextBox.Focus(FocusState.Programmatic);
    }

    private void SendButton_Click(object sender, RoutedEventArgs e) => _ = SendAsync();

    private async Task SendAsync()
    {
        var question = QuestionTextBox.Text.Trim();
        if (_isSending || IsClosed || _pasteCancellation != null || (question.Length == 0 && _pendingPng is null))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.ModelId))
        {
            AskErrorBar.IsOpen = true;
            AskErrorBar.Message = "还没有选择模型。请先到设置页连接 Magpie 并选择一个模型。";
            return;
        }

        AskErrorBar.IsOpen = false;
        _autoFollowBottom = true;
        var turn = new ConversationTurn(question.Length == 0 ? "请解读这张截图。" : question)
        {
            ScreenshotPng = _pendingPng,
            ScreenshotPreview = AttachmentPreview.Source
        };
        _conversation.Add(turn);
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        QuestionTextBox.Text = string.Empty;
        ClearAttachment();
        ResetImeState();
        ScrollToLatest(animated: false);
        await AnswerAsync(turn);
        if (!IsClosed && !ReferenceEquals(FocusManager.GetFocusedElement(RootGrid.XamlRoot), QuestionTextBox))
        {
            _ = FocusComposerAsync();
        }
    }

    private async Task AnswerAsync(ConversationTurn turn)
    {
        _isSending = true;
        turn.Start();
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Visible;
        UpdateComposerState();

        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        _activeCancellation = requestCancellation;
        var token = requestCancellation.Token;
        try
        {
            var messages = BuildMessages(turn);
            var settings = CloneSettings(_settings);
            string answer;
            if (settings.EnableStreaming)
            {
                using var buffer = new StreamingTextBuffer(DispatcherQueue, text =>
                {
                    if (!IsClosed)
                    {
                        turn.UpdateAnswer(text);
                    }
                });
                answer = (await buffer.ConsumeAsync(_translator.StreamChatAsync(messages, settings, token), token)).Trim();
            }
            else
            {
                answer = (await _translator.ChatAsync(messages, settings, token)).Trim();
            }

            token.ThrowIfCancellationRequested();
            if (answer.Length == 0)
            {
                throw new InvalidOperationException("Magpie 返回了空回答。");
            }

            turn.Complete(answer);
            // Keep the thumbnail in the transcript, but only the most recent
            // successful screenshot is needed for subsequent questions.
            if (turn.ScreenshotPng != null)
            {
                var hasNewerImage = false;
                for (var i = _conversation.Count - 1; i >= 0; i--)
                {
                    var previous = _conversation[i];
                    if (previous.ScreenshotPng == null || previous.Error.Length != 0) continue;
                    if (hasNewerImage) previous.ScreenshotPng = null;
                    hasNewerImage = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            turn.Fail(IsClosed ? "已关闭" : "已取消，可以重新发送。");
        }
        catch (Exception ex)
        {
            turn.Fail(ex.Message);
        }
        finally
        {
            _activeCancellation = null;
            if (!IsClosed)
            {
                _isSending = false;
                if (!AppWindow.IsVisible) App.Current.MainWindow?.ScheduleIdleCleanup();
                CancelButton.Visibility = Visibility.Collapsed;
                UpdateComposerState();
            }
        }
    }

    private List<ChatMessage> BuildMessages(ConversationTurn current)
    {
        var messages = new List<ChatMessage>();
        foreach (var turn in ConversationTurn.CompletedBefore(_conversation, current).TakeLast(MaxHistoryTurns))
        {
            messages.Add(new ChatMessage("user", turn.Question, turn.ScreenshotPng));
            messages.Add(new ChatMessage("assistant", turn.Answer));
        }
        messages.Add(new ChatMessage("user", current.Question, current.ScreenshotPng));
        return messages;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _activeCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async void RetryQuestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSending || IsClosed || sender is not FrameworkElement { DataContext: ConversationTurn turn })
        {
            return;
        }

        _autoFollowBottom = true;
        await AnswerAsync(turn);
    }

    private void NewConversationButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _activeCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _conversation.Clear();
        ClearAttachment();
        EmptyStatePanel.Visibility = Visibility.Visible;
        AskErrorBar.IsOpen = false;
        UpdateComposerState();
        _ = FocusComposerAsync();
    }

    private void QuestionTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateComposerState();

    private void QuestionTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!IsClosed)
        {
            ComposerFocusRing.Opacity = 1;
        }
    }

    private void QuestionTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        ResetImeState();
        if (!IsClosed)
        {
            ComposerFocusRing.Opacity = 0;
        }
    }

    private void UpdateComposerState()
    {
        if (IsClosed)
        {
            return;
        }

        SendButton.IsEnabled = !_isSending && _pasteCancellation is null &&
            (_pendingPng != null || !string.IsNullOrWhiteSpace(QuestionTextBox.Text));
    }

    private void ResetImeState()
    {
        _isComposing = false;
        _compositionLength = 0;
        _hadNonEmptyComposition = false;
        _suppressCurrentEnterKey = false;
        _suppressEnterUntilTick = 0;
    }

    private void QuestionTextBox_TextCompositionStarted(TextBox sender, TextCompositionStartedEventArgs args)
    {
        _isComposing = true;
        _compositionLength = args.Length;
        _hadNonEmptyComposition = args.Length > 0;
    }

    private void QuestionTextBox_TextCompositionChanged(TextBox sender, TextCompositionChangedEventArgs args)
    {
        _compositionLength = args.Length;
        if (args.Length > 0)
        {
            _isComposing = true;
            _hadNonEmptyComposition = true;
        }
    }

    private void QuestionTextBox_TextCompositionEnded(TextBox sender, TextCompositionEndedEventArgs args)
    {
        var hadActiveComposition = _hadNonEmptyComposition || _compositionLength > 0 || args.Length > 0;
        var isEnterDown = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Enter) & CoreVirtualKeyStates.Down) != 0;
        _isComposing = false;
        _compositionLength = 0;
        _hadNonEmptyComposition = false;
        if (hadActiveComposition && isEnterDown)
        {
            _suppressCurrentEnterKey = true;
            _suppressEnterUntilTick = Environment.TickCount64 + 80;
        }
        else
        {
            _suppressCurrentEnterKey = false;
            _suppressEnterUntilTick = 0;
        }
    }

    private void QuestionTextBox_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            _suppressCurrentEnterKey = false;
            _suppressEnterUntilTick = 0;
        }
    }

    private async void QuestionTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // A text box may suppress its native Paste event for bitmap-only clipboard data.
        // Only take over Ctrl+V for an image. Let the editor handle all text pastes.
        if (e.Key == VirtualKey.V &&
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0 &&
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) == 0 &&
            GetClipboardImage(showMissing: false) is { } image)
        {
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) await PasteScreenshotAsync(image);
            return;
        }

        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        if ((InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0)
        {
            return;
        }

        if (_isComposing && _compositionLength > 0)
        {
            return;
        }

        // Intercept before TextBox inserts a newline.
        e.Handled = true;
        if (_suppressCurrentEnterKey && Environment.TickCount64 < _suppressEnterUntilTick)
        {
            return;
        }

        _suppressCurrentEnterKey = false;
        _suppressEnterUntilTick = 0;
        if (!e.KeyStatus.WasKeyDown)
        {
            await SendAsync();
        }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && !(_isComposing && _compositionLength > 0))
        {
            e.Handled = true;
            HideForReuse();
        }
    }

    public void HideForReuse()
    {
        if (IsClosed)
        {
            return;
        }

        ResetImeState();
        AppWindow.Hide();
        App.Current.MainWindow?.ScheduleIdleCleanup();
    }

    internal void ReleaseHiddenContent()
    {
        // Keep the draft, in-flight answer and any manually selected scroll position.
        if (!IsClosed && !AppWindow.IsVisible && !_isSending && _autoFollowBottom)
        {
            ConversationItems.ItemsSource = null;
        }
    }

    public void CloseForShutdown()
    {
        if (IsClosed)
        {
            return;
        }

        _allowClose = true;
        Close();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || IsClosed)
        {
            return;
        }

        // Keep the conversation for the next shortcut press; X only hides the panel.
        args.Cancel = true;
        HideForReuse();
    }

    private void ScrollToLatest(bool animated = false)
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!IsClosed)
            {
                var target = BodyScroller.ScrollableHeight;
                BodyScroller.ChangeView(null, target, null, disableAnimation: !animated);
                _lastScrollOffset = target;
                _lastScrollableHeight = target;
                LatestButton.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void LatestButton_Click(object sender, RoutedEventArgs e)
    {
        _autoFollowBottom = true;
        ScrollToLatest(animated: true);
    }

    private void BodyScroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(BodyScroller).Properties.MouseWheelDelta > 0)
        {
            _autoFollowBottom = false;
        }
    }

    private void BodyContentPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsClosed || !_autoFollowBottom)
        {
            return;
        }

        var target = BodyScroller.ScrollableHeight;
        if (target > 0 && Math.Abs(target - BodyScroller.VerticalOffset) > 0.5)
        {
            BodyScroller.ChangeView(null, target, null, disableAnimation: true);
            _lastScrollOffset = target;
            _lastScrollableHeight = target;
        }

        if (LatestButton.Visibility != Visibility.Collapsed)
        {
            LatestButton.Visibility = Visibility.Collapsed;
        }
    }

    private void BodyScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (IsClosed)
        {
            return;
        }

        var offset = BodyScroller.VerticalOffset;
        var scrollable = BodyScroller.ScrollableHeight;
        var remaining = scrollable - offset;

        if (offset < _lastScrollOffset - 2 && scrollable >= _lastScrollableHeight - 2 && remaining > 20)
        {
            _autoFollowBottom = false;
        }
        else if (remaining <= 16)
        {
            _autoFollowBottom = true;
        }

        _lastScrollOffset = offset;
        _lastScrollableHeight = scrollable;

        var desiredVisibility = remaining > 40 && _conversation.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (LatestButton.Visibility != desiredVisibility)
        {
            LatestButton.Visibility = desiredVisibility;
        }
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var padding = e.NewSize.Width < 380 ? 12d : 16d;
        BodyScroller.Padding = new Thickness(padding, 0, padding, 14);
        ComposerBorder.Padding = new Thickness(padding, 10, padding, 12);
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args) => ApplyCaptionColors();

    private void ApplyCaptionColors()
    {
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = _themeSettings.HighContrast
            ? null
            : RootGrid.ActualTheme == ElementTheme.Dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = null;
    }

    private void ThemeSettings_Changed(ThemeSettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsClosed)
            {
                ApplyCaptionColors();
            }
        });

    private void PlaceAtTopRight(IntPtr sourceWindow)
    {
        _ = GetCursorPos(out var cursor);
        var display = sourceWindow != IntPtr.Zero
            ? DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(sourceWindow), DisplayAreaFallback.Nearest)
            : DisplayArea.GetFromPoint(cursor, DisplayAreaFallback.Nearest);
        var workArea = display.WorkArea;
        // Move first so GetDpiForWindow reflects the target monitor's scale.
        AppWindow.Move(new PointInt32(workArea.X, workArea.Y));
        var scale = GetWindowScale();
        var margin = (int)Math.Round(14 * scale);
        var width = Math.Max(1, Math.Min((int)Math.Round(440 * scale), workArea.Width - margin * 2));
        var height = Math.Max(1, Math.Min((int)Math.Round(560 * scale), workArea.Height - margin * 2));
        AppWindow.MoveAndResize(new RectInt32(workArea.X + workArea.Width - width - margin,
            workArea.Y + margin, width, height));
    }

    private double GetWindowScale() => Math.Max(96, GetDpiForWindow(WindowNative.GetWindowHandle(this))) / 96d;

    private void RoundCorners()
    {
        const int DwmwaWindowCornerPreference = 33;
        const int DwmwcpRound = 2;
        var preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(WindowNative.GetWindowHandle(this), DwmwaWindowCornerPreference,
            ref preference, Marshal.SizeOf<int>());
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidSizeChange || IsClosed)
        {
            return;
        }

        var workArea = DisplayArea.GetFromWindowId(sender.Id, DisplayAreaFallback.Nearest).WorkArea;
        var scale = GetWindowScale();
        var width = Math.Max(sender.Size.Width, Math.Min((int)Math.Round(380 * scale), workArea.Width));
        var height = Math.Max(sender.Size.Height, Math.Min((int)Math.Round(380 * scale), workArea.Height));
        if (width != sender.Size.Width || height != sender.Size.Height)
        {
            sender.Resize(new SizeInt32(width, height));
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        IsClosed = true;
        AppWindow.Changed -= AppWindow_Changed;
        AppWindow.Closing -= AppWindow_Closing;
        Activated -= OnWindowActivated;
        _themeSettings.Changed -= ThemeSettings_Changed;
        App.Current.Settings.Saved -= Settings_Saved;
        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
    }

    private static AppSettings CloneSettings(AppSettings settings) => new()
    {
        MagpieBaseUrl = settings.MagpieBaseUrl,
        ModelId = settings.ModelId,
        TargetLanguage = settings.TargetLanguage,
        TaskPrompt = settings.TaskPrompt,
        HotkeyModifiers = settings.HotkeyModifiers,
        HotkeyVirtualKey = settings.HotkeyVirtualKey,
        AskHotkeyModifiers = settings.AskHotkeyModifiers,
        AskHotkeyVirtualKey = settings.AskHotkeyVirtualKey,
        StartWithWindows = settings.StartWithWindows,
        MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose,
        EnableStreaming = settings.EnableStreaming,
        EnableTranslationCache = settings.EnableTranslationCache,
        EnableTranslationHistory = settings.EnableTranslationHistory,
        HistoryLimit = settings.HistoryLimit,
        ReasoningEffortByModel = new Dictionary<string, string>(
            settings.ReasoningEffortByModel ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
    };

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointInt32 point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool value);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
