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

public sealed partial class TranslationWindow : Window
{
    private readonly MagpieTranslationService _translator;
    private readonly AppSettings _settings;
    private readonly TargetLanguageService _targetLanguage;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private CancellationTokenSource _languageCancellation = new();
    private readonly ThemeSettings _themeSettings;
    private readonly ObservableCollection<ConversationTurn> _conversation = [];
    private Task _pendingRequest;
    private Task<string?>? _translationTask;
    private CancellationTokenSource? _activeRequestCancellation;
    private string _original = string.Empty;
    private string _translation = string.Empty;
    private byte[]? _sourceImagePng;
    private CancellationToken _previewToken;
    private int _sourceImageWidth;
    private int _sourceImageHeight;
    private bool _isScreenshotMode;
    private string? _historyEntryId;
    private bool _initialized;
    private bool _isTranslating = true;
    private bool _isAnswering;
    private bool _isComposing;
    private int _compositionLength;
    private bool _hadNonEmptyComposition;
    private bool _suppressCurrentEnterKey;
    private long _suppressEnterUntilTick;
    private bool _autoFollowBottom;
    private double _lastScrollOffset;
    private double _lastScrollableHeight;
    private bool _originalExpanded;
    private bool _allowClose;
    private int _languageRevision;
    private bool _syncingPreset;

    private bool HasSourceContent => _isScreenshotMode
        ? _sourceImagePng is { Length: > 0 }
        : !string.IsNullOrEmpty(_original);

    public CancellationToken LifetimeToken { get; }
    public CancellationToken SessionToken => _languageCancellation.Token;
    public Task PendingRequest => _pendingRequest;
    public bool IsClosed { get; private set; }
    public string? LastError { get; private set; }
    public string SourceText => _original;
    public string ResultText => _translation;
    public string ActionName => TaskPrompts.GetActionName(_settings.TaskPrompt);
    private string ResultLabel => TaskPrompts.GetResultLabel(_settings.TaskPrompt);
    public bool IsTranslating => _isTranslating;
    public event EventHandler? TranslationStateChanged;
    public event EventHandler? FreeformAskRequested;

    public TranslationWindow(AppSettings settings, MagpieTranslationService translator)
    {
        _translator = translator;
        _targetLanguage = App.Current.TargetLanguage;
        _settings = CloneSettings(settings);
        _settings.TargetLanguage = _targetLanguage.CurrentLanguage;
        _pendingRequest = Task.CompletedTask;
        LifetimeToken = _lifetimeCancellation.Token;
        InitializeComponent();
        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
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

        TargetLanguageComboBox.ItemsSource = _targetLanguage.Languages;
        TargetLanguageComboBox.SelectedItem = _targetLanguage.CurrentLanguage;
        TaskPresetComboBox.ItemsSource = TaskPrompts.Presets;
        ConversationItems.ItemsSource = _conversation;
        _initialized = true;
        UpdateTaskPresentation();
        ApplyCaptionColors();
        RoundCorners();
        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        _themeSettings.Changed += ThemeSettings_Changed;
        _targetLanguage.Changed += TargetLanguage_Changed;
        App.Current.Settings.Saved += Settings_Saved;
        App.Current.History.Changed += History_Changed;
        Closed += OnClosed;
    }

    private void History_Changed(object? sender, EventArgs e)
    {
        if (_historyEntryId is null || IsClosed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(UpdateFavoriteButton);
    }

    public void PrepareForSelection(IntPtr sourceWindow, AppSettings settings)
    {
        if (IsClosed)
        {
            return;
        }

        BeginNewSession();
        CopySettings(settings);
        _settings.TargetLanguage = _targetLanguage.CurrentLanguage;

        _conversation.Clear();
        ConversationHeading.Visibility = Visibility.Collapsed;
        _isScreenshotMode = false;
        _sourceImagePng = null;
        _sourceImageWidth = 0;
        _sourceImageHeight = 0;
        _original = string.Empty;
        _translation = string.Empty;
        LastError = null;
        _isTranslating = true;
        _isAnswering = false;
        _originalExpanded = false;
        OriginalTextBlock.MaxLines = 3;
        OriginalTextBlock.Visibility = Visibility.Visible;
        OriginalTextBlock.Text = "正在读取选中文字…";
        ScreenshotPreviewBorder.Visibility = Visibility.Collapsed;
        ScreenshotPreviewImage.Source = null;
        ExpandOriginalButton.Content = "展开";
        ExpandOriginalButton.Visibility = Visibility.Collapsed;
        CharacterCountTextBlock.Text = string.Empty;
        TranslationTextBlock.IsStreaming = false;
        TranslationTextBlock.SourceText = string.Empty;
        TranslationTextBlock.Visibility = Visibility.Collapsed;
        TranslationErrorBar.IsOpen = false;
        AskFreeformButton.Visibility = Visibility.Collapsed;
        CancelTranslationButton.Visibility = Visibility.Collapsed;
        CancelTranslationButton.IsEnabled = true;
        RetryTranslationButton.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        _historyEntryId = null;
        UpdateFavoriteButton();
        LoadingTextBlock.Text = "正在读取选中文字…";
        LoadingHintTextBlock.Text = $"正在从当前应用读取选区，随后会通过 Magpie {ActionName}。";
        LoadingPanel.Visibility = Visibility.Visible;
        TranslationProgressRing.IsActive = true;
        QuestionTextBox.Text = string.Empty;
        ResetImeState();
        QuestionTextBox.IsEnabled = false;
        AskButton.IsEnabled = false;
        ComposerStatusTextBlock.Text = "读取选区中";
        LatestButton.Visibility = Visibility.Collapsed;
        _autoFollowBottom = false;
        _lastScrollOffset = 0;
        _lastScrollableHeight = 0;

        TargetLanguageComboBox.SelectedItem = _targetLanguage.CurrentLanguage;
        UpdateTaskPresentation();
        BodyScroller.ChangeView(null, 0, null, true);
        PlaceAtTopRight(sourceWindow, anchorPoint: null);
    }

    public void PrepareForScreenshot(PointInt32 anchorPoint, AppSettings settings)
    {
        if (IsClosed)
        {
            return;
        }

        BeginNewSession();
        CopySettings(settings);
        _settings.TargetLanguage = _targetLanguage.CurrentLanguage;

        _conversation.Clear();
        ConversationHeading.Visibility = Visibility.Collapsed;
        _isScreenshotMode = true;
        _sourceImagePng = null;
        _sourceImageWidth = 0;
        _sourceImageHeight = 0;
        _original = string.Empty;
        _translation = string.Empty;
        LastError = null;
        _isTranslating = true;
        _isAnswering = false;
        _originalExpanded = false;
        OriginalTextBlock.Visibility = Visibility.Collapsed;
        ScreenshotPreviewBorder.Visibility = Visibility.Visible;
        ScreenshotPreviewImage.Source = null;
        ScreenshotPreviewImage.MaxHeight = 140;
        ExpandOriginalButton.Content = "放大";
        ExpandOriginalButton.Visibility = Visibility.Collapsed;
        CharacterCountTextBlock.Text = string.Empty;
        TranslationTextBlock.IsStreaming = false;
        TranslationTextBlock.SourceText = string.Empty;
        TranslationTextBlock.Visibility = Visibility.Collapsed;
        TranslationErrorBar.IsOpen = false;
        AskFreeformButton.Visibility = Visibility.Collapsed;
        CancelTranslationButton.Visibility = Visibility.Collapsed;
        CancelTranslationButton.IsEnabled = true;
        RetryTranslationButton.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        _historyEntryId = null;
        UpdateFavoriteButton();
        LoadingTextBlock.Text = $"识别并{ActionName}中…";
        LoadingHintTextBlock.Text = $"正在通过 Magpie 识别截图内容并{ActionName}，你也可以先写下想问的问题。";
        LoadingPanel.Visibility = Visibility.Visible;
        TranslationProgressRing.IsActive = true;
        QuestionTextBox.Text = string.Empty;
        ResetImeState();
        QuestionTextBox.IsEnabled = false;
        AskButton.IsEnabled = false;
        ComposerStatusTextBlock.Text = "识别截图中";
        LatestButton.Visibility = Visibility.Collapsed;
        _autoFollowBottom = false;
        _lastScrollOffset = 0;
        _lastScrollableHeight = 0;

        TargetLanguageComboBox.SelectedItem = _targetLanguage.CurrentLanguage;
        UpdateTaskPresentation();
        BodyScroller.ChangeView(null, 0, null, true);
        PlaceAtTopRight(IntPtr.Zero, anchorPoint);
    }

    public void HideForReuse()
    {
        if (IsClosed)
        {
            return;
        }

        BeginNewSession();
        ResetImeState();
        AppWindow.Hide();
        _sourceImagePng = null;
        ScreenshotPreviewImage.Source = null;
        _original = _translation = string.Empty;
        _historyEntryId = null;
        _isTranslating = false;
        LastError = null;
        _conversation.Clear();
        OriginalTextBlock.Text = QuestionTextBox.Text = string.Empty;
        TranslationTextBlock.SourceText = string.Empty;
        TranslationTextBlock.IsStreaming = false;
        TranslationProgressRing.IsActive = false;
        TranslationErrorBar.Message = string.Empty;
        App.Current.MainWindow?.ScheduleIdleCleanup();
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

    private void BeginNewSession()
    {
        _languageRevision++;
        _translationTask = null;
        _pendingRequest = Task.CompletedTask;
        _isAnswering = false;
        var previousCancellation = _languageCancellation;
        _languageCancellation = new CancellationTokenSource();
        previousCancellation.Cancel();
        previousCancellation.Dispose();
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
        ScreenshotHotkeyModifiers = settings.ScreenshotHotkeyModifiers,
        ScreenshotHotkeyVirtualKey = settings.ScreenshotHotkeyVirtualKey,
        StartWithWindows = settings.StartWithWindows,
        MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose,
        EnableStreaming = settings.EnableStreaming,
        EnableTranslationCache = settings.EnableTranslationCache,
        EnableTranslationHistory = settings.EnableTranslationHistory,
        HistoryLimit = settings.HistoryLimit,
        ReasoningEffortByModel = CloneReasoningEfforts(settings.ReasoningEffortByModel)
    };

    private void CopySettings(AppSettings settings)
    {
        _settings.MagpieBaseUrl = settings.MagpieBaseUrl;
        _settings.ModelId = settings.ModelId;
        _settings.TaskPrompt = settings.TaskPrompt;
        _settings.HotkeyModifiers = settings.HotkeyModifiers;
        _settings.HotkeyVirtualKey = settings.HotkeyVirtualKey;
        _settings.AskHotkeyModifiers = settings.AskHotkeyModifiers;
        _settings.AskHotkeyVirtualKey = settings.AskHotkeyVirtualKey;
        _settings.ScreenshotHotkeyModifiers = settings.ScreenshotHotkeyModifiers;
        _settings.ScreenshotHotkeyVirtualKey = settings.ScreenshotHotkeyVirtualKey;
        _settings.StartWithWindows = settings.StartWithWindows;
        _settings.MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
        _settings.EnableStreaming = settings.EnableStreaming;
        _settings.EnableTranslationCache = settings.EnableTranslationCache;
        _settings.EnableTranslationHistory = settings.EnableTranslationHistory;
        _settings.HistoryLimit = settings.HistoryLimit;
        _settings.ReasoningEffortByModel = CloneReasoningEfforts(settings.ReasoningEffortByModel);
    }

    private static string GetReasoningEffort(AppSettings settings, string modelId) =>
        settings.ReasoningEffortByModel is { } efforts && efforts.TryGetValue(modelId, out var effort)
            ? effort
            : string.Empty;

    private static Dictionary<string, string> CloneReasoningEfforts(Dictionary<string, string>? values) =>
        values is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);

    private void UpdateTaskPresentation()
    {
        var prefix = _isScreenshotMode ? "截图" : "划词";
        var title = ActionName == "处理" ? $"{prefix}助手" : $"{prefix}{ActionName}";
        Title = $"{title} - QuickTranslate";
        PopupTitleBar.Title = title;
        PopupTitleIcon.Glyph = _isScreenshotMode ? "\uE7A8" : "\uE8C1";
        SourceHeadingTextBlock.Text = _isScreenshotMode ? "截图" : "原文";
        SyncTaskPreset();
        ResultHeadingTextBlock.Text = ResultLabel;
        CopyButton.Label = $"复制{ResultLabel}";
        ToolTipService.SetToolTip(CopyButton, $"复制{ResultLabel}");
        RetryTranslationButton.Label = $"重新{ActionName}";
        ToolTipService.SetToolTip(RetryTranslationButton, $"重新{ActionName}");
        ModelTextBlock.Text = _settings.ModelId.Split('/').LastOrDefault() ?? _settings.ModelId;
        ToolTipService.SetToolTip(ModelTextBlock, _settings.ModelId);
        UpdateComposerState();
    }

    private void Settings_Saved(object? sender, EventArgs e)
    {
        if (IsClosed)
        {
            return;
        }

        var updated = App.Current.Settings.Load();
        var previousReasoning = GetReasoningEffort(_settings, _settings.ModelId);
        var updatedReasoning = GetReasoningEffort(updated, updated.ModelId);
        var requiresReprocess = updated.TaskPrompt != _settings.TaskPrompt ||
            updated.ModelId != _settings.ModelId ||
            updated.MagpieBaseUrl != _settings.MagpieBaseUrl ||
            updatedReasoning != previousReasoning;
        CopySettings(updated);
        UpdateTaskPresentation();
        if (requiresReprocess)
        {
            RestartProcessing("任务、模型或思考强度已更新，请在新结果显示后重新发送。");
        }
    }

    private void SyncTaskPreset()
    {
        var current = TaskPrompts.Normalize(_settings.TaskPrompt);
        var preset = TaskPrompts.Presets.FirstOrDefault(item =>
                         item.Prompt is { } prompt && string.Equals(prompt, current, StringComparison.Ordinal))
                     ?? TaskPrompts.Presets[^1];

        _syncingPreset = true;
        try
        {
            TaskPresetComboBox.SelectedItem = preset;
        }
        finally
        {
            _syncingPreset = false;
        }

        ToolTipService.SetToolTip(TaskPresetComboBox, preset.Prompt is null
            ? "当前使用设置页里的自定义提示词，要修改请到设置"
            : $"{preset.Label}：与设置页同步，切换后按新任务重新处理原文");
    }

    private void TaskPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _syncingPreset || TaskPresetComboBox.SelectedItem is not TaskPreset preset)
        {
            return;
        }

        if (preset.Prompt is not { } prompt)
        {
            // "自定义" only mirrors the prompt defined in settings, it cannot be chosen here.
            SyncTaskPreset();
            return;
        }

        if (string.Equals(prompt, TaskPrompts.Normalize(_settings.TaskPrompt), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var updated = App.Current.Settings.Load();
            updated.TaskPrompt = prompt;
            App.Current.Settings.Save(updated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SyncTaskPreset();
            TranslationErrorBar.Title = "未能保存任务设置";
            TranslationErrorBar.Message = ex.Message;
            TranslationErrorBar.IsOpen = true;
        }
    }

    private void TargetLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || TargetLanguageComboBox.SelectedItem is not string language || language == _targetLanguage.CurrentLanguage)
        {
            return;
        }

        try
        {
            _targetLanguage.SetLanguage(language);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TargetLanguageComboBox.SelectedItem = _targetLanguage.CurrentLanguage;
            TranslationErrorBar.Title = "未能保存目标语言";
            TranslationErrorBar.Message = ex.Message;
            TranslationErrorBar.IsOpen = true;
        }
    }

    private void TargetLanguage_Changed(object? sender, EventArgs e)
    {
        if (IsClosed)
        {
            return;
        }

        _settings.TargetLanguage = _targetLanguage.CurrentLanguage;
        TargetLanguageComboBox.SelectedItem = _targetLanguage.CurrentLanguage;
        RestartProcessing("目标语言已切换，请在新结果显示后重新发送。");
    }

    private void RestartProcessing(string cancellationMessage)
    {
        _languageRevision++;
        var previousCancellation = _languageCancellation;
        _languageCancellation = new CancellationTokenSource();
        previousCancellation.Cancel();
        previousCancellation.Dispose();
        _translationTask = null;
        _isAnswering = false;

        var pendingQuestion = _conversation.LastOrDefault(turn => turn.IsPending)?.Question;
        _conversation.Clear();
        ConversationHeading.Visibility = Visibility.Collapsed;
        LatestButton.Visibility = Visibility.Collapsed;
        _autoFollowBottom = false;
        _lastScrollOffset = 0;
        _lastScrollableHeight = 0;
        if (!string.IsNullOrWhiteSpace(pendingQuestion) && string.IsNullOrWhiteSpace(QuestionTextBox.Text))
        {
            QuestionTextBox.Text = pendingQuestion;
        }

        if (_isScreenshotMode && _sourceImagePng is { Length: > 0 })
        {
            _ = TranslateImageAsync(_sourceImagePng, _sourceImageWidth, _sourceImageHeight);
            BodyScroller.ChangeView(null, 0, null, true);
        }
        else if (!string.IsNullOrEmpty(_original))
        {
            _ = TranslateAsync(_original);
            BodyScroller.ChangeView(null, 0, null, true);
        }
        else
        {
            UpdateComposerState();
        }
    }

    private AppSettings SnapshotSettings() => CloneSettings(_settings);

    public void ShowWithoutActivation()
    {
        // Activating here would move focus away from the selection before Ctrl+C is sent.
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
        }
        AppWindow.Show(false);
        // Raise within the topmost group without moving keyboard focus away from the source.
        AppWindow.MoveInZOrderAtTop();
    }

    public void SetSourceText(string original)
    {
        if (IsClosed)
        {
            return;
        }

        _isScreenshotMode = false;
        _sourceImagePng = null;
        _sourceImageWidth = 0;
        _sourceImageHeight = 0;
        _original = original;
        _translation = string.Empty;
        _originalExpanded = false;
        OriginalTextBlock.MaxLines = 3;
        OriginalTextBlock.Visibility = Visibility.Visible;
        ScreenshotPreviewBorder.Visibility = Visibility.Collapsed;
        ScreenshotPreviewImage.Source = null;
        TranslationTextBlock.SourceText = string.Empty;
        OriginalTextBlock.Text = original;
        CharacterCountTextBlock.Text = $"{original.Length:N0} 字符";
        LoadingTextBlock.Text = $"{ActionName}中…";
        LoadingHintTextBlock.Text = $"正在通过 Magpie {ActionName}选中文字，你也可以先写下想问的问题。";
        LoadingPanel.Visibility = Visibility.Visible;
        TranslationProgressRing.IsActive = true;
        TranslationTextBlock.Visibility = Visibility.Collapsed;
        TranslationErrorBar.IsOpen = false;
        AskFreeformButton.Visibility = Visibility.Collapsed;
        RetryTranslationButton.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        _historyEntryId = null;
        UpdateFavoriteButton();
        LastError = null;
        _isTranslating = true;
        UpdateTaskPresentation();
        TranslationStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetSourceScreenshot(byte[] pngBytes, int width, int height)
    {
        if (IsClosed)
        {
            return;
        }

        var isNewImage = !ReferenceEquals(_sourceImagePng, pngBytes);
        // Preparing the popup and starting translation may both target the same pending preview.
        var shouldReloadPreview = isNewImage || (ScreenshotPreviewImage.Source is null && _previewToken != SessionToken);
        _isScreenshotMode = true;
        _sourceImagePng = pngBytes;
        _sourceImageWidth = width;
        _sourceImageHeight = height;
        if (isNewImage || string.IsNullOrEmpty(_original))
        {
            _original = $"[截图 {width} × {height} · {DateTime.Now:HH:mm:ss}]";
        }
        _translation = string.Empty;
        _originalExpanded = false;
        OriginalTextBlock.Visibility = Visibility.Collapsed;
        ScreenshotPreviewBorder.Visibility = Visibility.Visible;
        ScreenshotPreviewImage.MaxHeight = 140;
        ExpandOriginalButton.Content = "放大";
        ExpandOriginalButton.Visibility = width > 240 || height > 140 ? Visibility.Visible : Visibility.Collapsed;
        CharacterCountTextBlock.Text = $"{width} × {height} px";
        TranslationTextBlock.SourceText = string.Empty;
        LoadingTextBlock.Text = $"识别并{ActionName}中…";
        LoadingHintTextBlock.Text = $"正在通过 Magpie 识别截图内容并{ActionName}，你也可以先写下想问的问题。";
        LoadingPanel.Visibility = Visibility.Visible;
        TranslationProgressRing.IsActive = true;
        TranslationTextBlock.Visibility = Visibility.Collapsed;
        TranslationErrorBar.IsOpen = false;
        AskFreeformButton.Visibility = Visibility.Collapsed;
        RetryTranslationButton.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = false;
        _historyEntryId = null;
        UpdateFavoriteButton();
        LastError = null;
        _isTranslating = true;
        UpdateTaskPresentation();
        if (shouldReloadPreview)
        {
            _previewToken = SessionToken;
            _ = LoadScreenshotPreviewAsync(pngBytes, width, height, _previewToken);
        }
        TranslationStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadScreenshotPreviewAsync(byte[] pngBytes, int width, int height, CancellationToken token)
    {
        try
        {
            // Limit the preview surface only. The model still receives the original PNG.
            using var stream = new MemoryStream(pngBytes, writable: false).AsRandomAccessStream();
            var bitmap = new BitmapImage();
            const int maxEdge = 1024;
            if (width >= height && width > maxEdge)
            {
                bitmap.DecodePixelWidth = maxEdge;
            }
            else if (height > maxEdge)
            {
                bitmap.DecodePixelHeight = maxEdge;
            }
            await bitmap.SetSourceAsync(stream).AsTask(token);
            if (!token.IsCancellationRequested && !IsClosed && ReferenceEquals(_sourceImagePng, pngBytes))
            {
                ScreenshotPreviewImage.Source = bitmap;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            // Preview failure should not block screenshot processing.
        }
        finally
        {
            if (_previewToken == token) _previewToken = default;
        }
    }

    public void ShowCaptureError(string error, bool showElevationAction = false)
    {
        if (IsClosed)
        {
            return;
        }

        OriginalTextBlock.Text = "没有读取到选中文字";
        ShowTranslationError("未能读取选区", error);
        AskFreeformButton.Visibility = Visibility.Visible;
        CaptureErrorActionButton.Visibility =
            showElevationAction && !ElevationService.IsCurrentProcessElevated()
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private void AskFreeformButton_Click(object sender, RoutedEventArgs e)
    {
        AskFreeformButton.Visibility = Visibility.Collapsed;
        FreeformAskRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void CaptureErrorActionButton_Click(object sender, RoutedEventArgs e)
    {
        CaptureErrorActionButton.IsEnabled = false;
        var restart = await App.Current.RequestElevatedRestartAsync();
        if (restart.Started || IsClosed)
        {
            return;
        }

        TranslationErrorBar.Message =
            $"{TranslationErrorBar.Message}\n{restart.Error}";
        CaptureErrorActionButton.IsEnabled = true;
    }

    public Task<string?> TranslateAsync(string original, CancellationToken cancellationToken = default)
    {
        if (IsClosed)
        {
            return Task.FromResult<string?>(null);
        }
        if (_translationTask is { IsCompleted: false })
        {
            return _translationTask;
        }

        SetSourceText(original);
        CancelTranslationButton.IsEnabled = true;
        CancelTranslationButton.Visibility = Visibility.Visible;
        var previousRequest = _pendingRequest;
        var settings = SnapshotSettings();
        _translationTask = TranslateCoreAsync(
            original,
            settings,
            token => _translator.StreamTranslateAsync(original, settings, token),
            token => _translator.TranslateAsync(original, settings, token),
            previousRequest, _languageRevision, _languageCancellation.Token, cancellationToken);
        // Preserve the inherited request even if this window closes while waiting for it.
        _pendingRequest = previousRequest.IsCompleted ? _translationTask : Task.WhenAll(previousRequest, _translationTask);
        return _translationTask;
    }

    public Task<string?> TranslateImageAsync(byte[] pngBytes, int width, int height, CancellationToken cancellationToken = default)
    {
        if (IsClosed)
        {
            return Task.FromResult<string?>(null);
        }
        if (_translationTask is { IsCompleted: false })
        {
            return _translationTask;
        }

        SetSourceScreenshot(pngBytes, width, height);
        CancelTranslationButton.IsEnabled = true;
        CancelTranslationButton.Visibility = Visibility.Visible;
        var previousRequest = _pendingRequest;
        var settings = SnapshotSettings();
        var sourceLabel = _original;
        _translationTask = TranslateCoreAsync(
            sourceLabel,
            settings,
            token => _translator.StreamTranslateImageAsync(pngBytes, sourceLabel, settings, token),
            token => _translator.TranslateImageAsync(pngBytes, sourceLabel, settings, token),
            previousRequest, _languageRevision, _languageCancellation.Token, cancellationToken);
        _pendingRequest = previousRequest.IsCompleted ? _translationTask : Task.WhenAll(previousRequest, _translationTask);
        return _translationTask;
    }

    private async Task<string?> TranslateCoreAsync(
        string historyKeyText,
        AppSettings settings,
        Func<CancellationToken, IAsyncEnumerable<string>> streamRequest,
        Func<CancellationToken, Task<string>> singleRequest,
        Task previousRequest,
        int revision,
        CancellationToken languageToken,
        CancellationToken cancellationToken)
    {
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, languageToken, cancellationToken);
        var token = requestCancellation.Token;
        _activeRequestCancellation = requestCancellation;
        try
        {
            // A replacement popup cancels the old one, then waits for the shared service gate to release.
            try
            {
                await previousRequest.WaitAsync(token);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // The previous window owns and displays its own request failure.
            }

            token.ThrowIfCancellationRequested();
            string result;
            if (settings.EnableStreaming)
            {
                TranslationTextBlock.IsStreaming = true;
                using var buffer = new StreamingTextBuffer(DispatcherQueue, text =>
                {
                    if (!IsClosed && revision == _languageRevision)
                    {
                        UpdateStreamingPreview(text);
                    }
                });
                result = (await buffer.ConsumeAsync(streamRequest(token), token)).Trim();
            }
            else
            {
                result = (await singleRequest(token)).Trim();
            }

            token.ThrowIfCancellationRequested();
            if (result.Length == 0)
            {
                throw new InvalidOperationException("Magpie 返回了空结果。");
            }

            _translation = result;
            TranslationTextBlock.IsStreaming = false;
            TranslationTextBlock.SourceText = result;
            TranslationTextBlock.Visibility = Visibility.Visible;
            LoadingPanel.Visibility = Visibility.Collapsed;
            TranslationProgressRing.IsActive = false;
            CopyButton.IsEnabled = true;
            _historyEntryId = App.Current.History.FindEntryId(settings, historyKeyText);
            UpdateFavoriteButton();
            return result;
        }
        catch (OperationCanceledException) when (IsClosed || revision != _languageRevision)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            ShowTranslationError($"{ActionName}已取消", _isScreenshotMode
                ? "可以点击重试，或重新按截图快捷键框选区域。"
                : "可以点击重试，或重新选择文字后按快捷键。");
            return null;
        }
        catch (Exception ex)
        {
            if (!IsClosed && revision == _languageRevision)
            {
                ShowTranslationError($"暂时无法{ActionName}", ex.Message);
            }
            return null;
        }
        finally
        {
            if (ReferenceEquals(_activeRequestCancellation, requestCancellation))
            {
                _activeRequestCancellation = null;
            }
            if (!IsClosed && revision == _languageRevision)
            {
                _isTranslating = false;
                TranslationTextBlock.IsStreaming = false;
                LoadingPanel.Visibility = Visibility.Collapsed;
                TranslationProgressRing.IsActive = false;
                CancelTranslationButton.Visibility = Visibility.Collapsed;
                UpdateComposerState();
                TranslationStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void UpdateStreamingPreview(string text)
    {
        if (IsClosed || string.IsNullOrEmpty(text))
        {
            return;
        }

        TranslationTextBlock.SourceText = text;
        TranslationTextBlock.Visibility = Visibility.Visible;
        LoadingPanel.Visibility = Visibility.Collapsed;
        TranslationProgressRing.IsActive = false;
    }

    private void ShowTranslationError(string title, string error)
    {
        LastError = error;
        _isTranslating = false;
        LoadingPanel.Visibility = Visibility.Collapsed;
        TranslationProgressRing.IsActive = false;
        CancelTranslationButton.Visibility = Visibility.Collapsed;
        TranslationErrorBar.Title = title;
        TranslationErrorBar.Message = error;
        TranslationErrorBar.IsOpen = true;
        CaptureErrorActionButton.Visibility = Visibility.Collapsed;
        _historyEntryId = null;
        UpdateFavoriteButton();
        RetryTranslationButton.Visibility = HasSourceContent ? Visibility.Visible : Visibility.Collapsed;
        UpdateComposerState();
        TranslationStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CancelTranslationButton_Click(object sender, RoutedEventArgs e)
    {
        CancelTranslationButton.IsEnabled = false;
        _activeRequestCancellation?.Cancel();
    }

    private async void RetryTranslationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScreenshotMode && _sourceImagePng is { Length: > 0 })
        {
            await TranslateImageAsync(_sourceImagePng, _sourceImageWidth, _sourceImageHeight);
        }
        else
        {
            await TranslateAsync(_original);
        }
    }

    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_historyEntryId is not { } id)
        {
            return;
        }

        var entry = App.Current.History.GetEntry(id);
        if (entry is null)
        {
            _historyEntryId = null;
            UpdateFavoriteButton();
            return;
        }

        App.Current.History.SetFavorite(id, !entry.IsFavorite);
        UpdateFavoriteButton();
    }

    private void UpdateFavoriteButton()
    {
        if (_historyEntryId is not { } id || App.Current.History.GetEntry(id) is not { } entry)
        {
            FavoriteButton.Visibility = Visibility.Collapsed;
            return;
        }

        FavoriteButton.Icon = new FontIcon { Glyph = entry.IsFavorite ? "\uE735" : "\uE734", FontSize = 16 };
        FavoriteButton.Label = entry.IsFavorite ? "已收藏" : "收藏";
        ToolTipService.SetToolTip(FavoriteButton, entry.IsFavorite ? "取消收藏" : "收藏这条记录");
        FavoriteButton.Visibility = Visibility.Visible;
    }

    private async void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(_translation);
            Clipboard.SetContent(package);
            ComposerStatusTextBlock.Text = $"已复制{ResultLabel}";
            await Task.Delay(1600, LifetimeToken);
            UpdateComposerState();
        }
        catch (OperationCanceledException) when (IsClosed)
        {
        }
        catch (COMException)
        {
            if (!IsClosed)
            {
                ComposerStatusTextBlock.Text = "剪贴板正忙，请重试";
            }
        }
    }

    private async void AskButton_Click(object sender, RoutedEventArgs e) => await AskAsync();

    private Task AskAsync()
    {
        var question = QuestionTextBox.Text.Trim();
        if (_isTranslating || _isAnswering || string.IsNullOrEmpty(_translation) || string.IsNullOrWhiteSpace(question) || IsClosed)
        {
            return Task.CompletedTask;
        }

        _autoFollowBottom = true;
        var turn = new ConversationTurn(question);
        _conversation.Add(turn);
        ConversationHeading.Visibility = Visibility.Visible;
        QuestionTextBox.Text = string.Empty;
        ResetImeState();
        _pendingRequest = AnswerAsync(turn);
        ScrollToLatest(animated: false);
        return _pendingRequest;
    }

    private async Task AnswerAsync(ConversationTurn turn)
    {
        var revision = _languageRevision;
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken, _languageCancellation.Token);
        var token = requestCancellation.Token;
        _activeRequestCancellation = requestCancellation;
        _isAnswering = true;
        turn.Start();
        CancelTranslationButton.IsEnabled = true;
        CancelTranslationButton.Visibility = Visibility.Visible;
        UpdateComposerState();
        try
        {
            var history = string.Join("\n\n", ConversationTurn.CompletedBefore(_conversation, turn)
                .Select(entry => $"你：{entry.Question}\n\n助手：{entry.Answer}"));
            var settings = SnapshotSettings();
            var isScreenshot = _isScreenshotMode && _sourceImagePng is { Length: > 0 };
            string answer;
            if (settings.EnableStreaming)
            {
                var stream = isScreenshot
                    ? _translator.StreamAskAboutImageAsync(_sourceImagePng!, _translation, history, turn.Question, settings, token)
                    : _translator.StreamAskAsync(_original, _translation, history, turn.Question, settings, token);
                using var buffer = new StreamingTextBuffer(DispatcherQueue, text =>
                {
                    if (!IsClosed && revision == _languageRevision)
                    {
                        turn.UpdateAnswer(text);
                    }
                });
                answer = (await buffer.ConsumeAsync(stream, token)).Trim();
            }
            else
            {
                answer = (isScreenshot
                    ? await _translator.AskAboutImageAsync(_sourceImagePng!, _translation, history, turn.Question, settings, token)
                    : await _translator.AskAsync(_original, _translation, history, turn.Question, settings, token)).Trim();
            }

            token.ThrowIfCancellationRequested();
            if (answer.Length == 0)
            {
                throw new InvalidOperationException("Magpie 返回了空回答。");
            }

            var wasFollowing = _autoFollowBottom;
            var readingOffset = BodyScroller.VerticalOffset;
            turn.Complete(answer);
            if (!wasFollowing)
            {
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (!IsClosed && !_autoFollowBottom)
                    {
                        BodyScroller.ChangeView(null, readingOffset, null, true);
                        UpdateLatestButtonVisibility();
                    }
                });
            }
        }
        catch (OperationCanceledException) when (IsClosed || revision != _languageRevision)
        {
        }
        catch (Exception ex)
        {
            if (!IsClosed && revision == _languageRevision)
            {
                turn.Fail(ex is OperationCanceledException ? "请求已取消，可以重新发送。" : ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_activeRequestCancellation, requestCancellation))
            {
                _activeRequestCancellation = null;
            }
            if (!IsClosed && revision == _languageRevision)
            {
                _isAnswering = false;
                CancelTranslationButton.Visibility = Visibility.Collapsed;
                UpdateComposerState();
            }
        }
    }

    private async void RetryQuestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isTranslating && !_isAnswering && !IsClosed && sender is FrameworkElement { DataContext: ConversationTurn turn })
        {
            _autoFollowBottom = true;
            _pendingRequest = AnswerAsync(turn);
            await _pendingRequest;
        }
    }

    private void UpdateComposerState()
    {
        if (!_initialized || IsClosed)
        {
            return;
        }

        QuestionTextBox.IsEnabled = HasSourceContent;
        AskButton.IsEnabled = !_isTranslating && !_isAnswering && !string.IsNullOrEmpty(_translation) &&
            !string.IsNullOrWhiteSpace(QuestionTextBox.Text);
        ComposerStatusTextBlock.Text = !HasSourceContent
            ? LastError is null ? (_isScreenshotMode ? "识别截图中" : "读取选区中") : (_isScreenshotMode ? "请重新按截图快捷键" : "请重新划词后按快捷键")
            : _isTranslating ? $"{ActionName}中，可先输入问题"
            : _isAnswering ? "回答中，可继续输入"
            : string.IsNullOrEmpty(_translation) ? $"请先重试{ActionName}"
            : _isScreenshotMode ? "结合截图与结果回答" : "结合原文与结果回答";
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
            await AskAsync();
        }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && !(_isComposing && _compositionLength > 0))
        {
            e.Handled = true;
            if (TargetLanguageComboBox.IsDropDownOpen)
            {
                TargetLanguageComboBox.IsDropDownOpen = false;
                return;
            }
            HideForReuse();
        }
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || IsClosed)
        {
            return;
        }

        // The title bar X only dismisses the current result. Reusing the same
        // window keeps the next shortcut response fast and avoids churn.
        args.Cancel = true;
        HideForReuse();
    }

    private void ExpandOriginalButton_Click(object sender, RoutedEventArgs e)
    {
        _originalExpanded = !_originalExpanded;
        if (_isScreenshotMode)
        {
            ScreenshotPreviewImage.MaxHeight = _originalExpanded ? 380 : 140;
            ExpandOriginalButton.Content = _originalExpanded ? "收起" : "放大";
            return;
        }

        OriginalTextBlock.MaxLines = _originalExpanded ? 0 : 3;
        ExpandOriginalButton.Content = _originalExpanded ? "收起" : "展开";
    }

    private void OriginalTextBlock_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args)
    {
        if (!_isScreenshotMode)
        {
            ExpandOriginalButton.Visibility = _originalExpanded || sender.IsTextTrimmed ? Visibility.Visible : Visibility.Collapsed;
        }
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
        UpdateLatestButtonVisibility();
    }

    private void UpdateLatestButtonVisibility()
    {
        var desiredVisibility = _conversation.Count > 0 && BodyScroller.ScrollableHeight - BodyScroller.VerticalOffset > 80
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (LatestButton.Visibility != desiredVisibility)
        {
            LatestButton.Visibility = desiredVisibility;
        }
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized)
        {
            return;
        }

        var padding = e.NewSize.Width < 420 ? 16 : 22;
        MetadataRow.Margin = new Thickness(padding, 6, padding, 14);
        BodyScroller.Padding = new Thickness(padding, 0, padding, 20);
        ComposerBorder.Padding = new Thickness(padding, 14, padding, 16);
        LatestButton.Margin = new Thickness(0, 0, padding, 12);
        KeyboardHintRow.Visibility = e.NewSize.Height < 480 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_initialized)
        {
            ApplyCaptionColors();
        }
    }

    private void ApplyCaptionColors()
    {
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonForegroundColor = _themeSettings.HighContrast
            ? null : RootGrid.ActualTheme == ElementTheme.Dark ? Colors.White : Colors.Black;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = null;
    }

    private void ThemeSettings_Changed(ThemeSettings sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsClosed)
            {
                ApplyCaptionColors();
            }
        });
    }

    private void PlaceAtTopRight(IntPtr sourceWindow, PointInt32? anchorPoint = null)
    {
        _ = GetCursorPos(out var cursor);
        var display = anchorPoint is PointInt32 point
            ? DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest)
            : sourceWindow != IntPtr.Zero
                ? DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(sourceWindow), DisplayAreaFallback.Nearest)
                : DisplayArea.GetFromPoint(cursor, DisplayAreaFallback.Nearest);
        var workArea = display.WorkArea;
        // Moving first gives GetDpiForWindow the target monitor's scale, including secondary monitors.
        AppWindow.Move(new PointInt32(workArea.X, workArea.Y));
        var scale = GetWindowScale();
        var margin = (int)Math.Round(14 * scale);
        var width = Math.Max(1, Math.Min((int)Math.Round(400 * scale), workArea.Width - margin * 2));
        var height = Math.Max(1, Math.Min((int)Math.Round(520 * scale), workArea.Height - margin * 2));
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
        var width = Math.Max(sender.Size.Width, Math.Min((int)Math.Round(340 * scale), workArea.Width));
        var height = Math.Max(sender.Size.Height, Math.Min((int)Math.Round(420 * scale), workArea.Height));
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
        _themeSettings.Changed -= ThemeSettings_Changed;
        _targetLanguage.Changed -= TargetLanguage_Changed;
        App.Current.Settings.Saved -= Settings_Saved;
        App.Current.History.Changed -= History_Changed;
        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
        _languageCancellation.Cancel();
        _languageCancellation.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointInt32 point);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
