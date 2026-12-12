using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using QuickTranslate.Models;
using QuickTranslate.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;

namespace QuickTranslate;

public sealed partial class MainPage : Page
{
    private readonly AppSettings _settings;
    private readonly TargetLanguageService _targetLanguage;
    private CancellationTokenSource? _manualTranslationCancellation;
    private bool _isLoaded;
    private bool _isRefreshingModels;

    public MainPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        _settings = App.Current.Settings.Load();
        _targetLanguage = App.Current.TargetLanguage;
        BaseUrlBox.Text = _settings.MagpieBaseUrl;
        TargetLanguageBox.ItemsSource = _targetLanguage.Languages;
        SyncTargetLanguage();
        UpdateTaskPresentation();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _targetLanguage.Changed += TargetLanguage_Changed;
        App.Current.Settings.Saved += Settings_Saved;
        SyncTargetLanguage();
        SyncWorkflowSettings();
        SetManualBusy(_manualTranslationCancellation is not null);
        if (ModelComboBox.ItemsSource is null)
        {
            await RefreshModelsAsync(_settings.ModelId);
        }
        if (_isLoaded)
        {
            var hotkeyService = App.Current.GlobalHotkey;
            if (!hotkeyService.IsSelectionRegistered && !hotkeyService.IsScreenshotRegistered)
            {
                SetStatus(
                    $"划词快捷键 {hotkeyService.CurrentHotkey.DisplayText} 与截图快捷键 {hotkeyService.CurrentScreenshotHotkey.DisplayText} 均注册失败，请到设置页面选择其他组合。",
                    isError: true);
            }
            else if (!hotkeyService.IsSelectionRegistered)
            {
                SetStatus($"划词快捷键 {hotkeyService.CurrentHotkey.DisplayText} 注册失败，请到设置页面选择其他组合。", isError: true);
            }
            else if (!hotkeyService.IsScreenshotRegistered)
            {
                SetStatus($"截图快捷键 {hotkeyService.CurrentScreenshotHotkey.DisplayText} 注册失败，请到设置页面选择其他组合。", isError: true);
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _targetLanguage.Changed -= TargetLanguage_Changed;
        App.Current.Settings.Saved -= Settings_Saved;
        _manualTranslationCancellation?.Cancel();
    }

    private void MainPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 740;
        HotkeyChipsPanel.Visibility = e.NewSize.Width < 680 ? Visibility.Collapsed : Visibility.Visible;
        if (narrow)
        {
            ResultColumn.Width = new GridLength(0);
            Grid.SetRow(ResultPane, 1);
            Grid.SetColumn(ResultPane, 0);
        }
        else
        {
            ResultColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(ResultPane, 0);
            Grid.SetColumn(ResultPane, 1);
        }
    }

    private void OpenHotkeySettings_Click(object sender, RoutedEventArgs e)
    {
        App.Current.MainWindow?.ShowMainWindow(openSettings: true);
    }

    private void Settings_Saved(object? sender, EventArgs e)
    {
        var previousPrompt = _settings.TaskPrompt;
        SyncWorkflowSettings();
        if (previousPrompt != _settings.TaskPrompt)
        {
            _manualTranslationCancellation?.Cancel();
            SetStatus("提示词已更新，点击任务按钮即可按新要求处理原文。");
        }
    }

    private void SyncWorkflowSettings()
    {
        var saved = App.Current.Settings.Load();
        if (_settings.TaskPrompt != saved.TaskPrompt)
        {
            ResultTextBox.Text = string.Empty;
        }
        _settings.TaskPrompt = saved.TaskPrompt;
        _settings.HotkeyModifiers = saved.HotkeyModifiers;
        _settings.HotkeyVirtualKey = saved.HotkeyVirtualKey;
        _settings.ScreenshotHotkeyModifiers = saved.ScreenshotHotkeyModifiers;
        _settings.ScreenshotHotkeyVirtualKey = saved.ScreenshotHotkeyVirtualKey;
        UpdateTaskPresentation();
    }

    private void UpdateTaskPresentation()
    {
        var action = TaskPrompts.GetActionName(_settings.TaskPrompt);
        var selectionKey = HotkeyGesture.FromSettings(_settings).DisplayText;
        var screenshotKey = HotkeyGesture.ScreenshotFromSettings(_settings).DisplayText;

        ActiveTaskBadgeTextBlock.Text = action == "处理" ? "自定义任务" : $"{action}模式";
        ShortcutHintTextBlock.Text = $"选中文字或框选屏幕区域，通过 Magpie 即时{action}并支持多轮追问。";
        SelectionHotkeyChipText.Text = selectionKey;
        ScreenshotHotkeyChipText.Text = screenshotKey;

        ManualTaskTitleTextBlock.Text = $"手动{action}";
        TaskHintTextBlock.Text = "使用设置页面中的提示词；手动处理结果保留在右侧，截图则在右上角弹窗显示。";
        LanguageCaptionTextBlock.Text = action == "翻译" ? "译为" : "回答语言";
        TranslateButtonTextBlock.Text = action;
        ScreenshotButtonTextBlock.Text = $"截图{action}";
        ResultHeadingTextBlock.Text = TaskPrompts.GetResultLabel(_settings.TaskPrompt);
    }

    private void SyncTargetLanguage()
    {
        _settings.TargetLanguage = _targetLanguage.CurrentLanguage;
        TargetLanguageBox.SelectedItem = _targetLanguage.CurrentLanguage;
    }

    private void TargetLanguage_Changed(object? sender, EventArgs e)
    {
        SyncTargetLanguage();
        _manualTranslationCancellation?.Cancel();
        SaveStatusText.Text = "目标语言已同步";
        SetStatus($"目标语言已切换为{_targetLanguage.CurrentLanguage}。");
    }

    private void TargetLanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_targetLanguage is null || TargetLanguageBox.SelectedItem is not string language || language == _targetLanguage.CurrentLanguage)
        {
            return;
        }

        try
        {
            _targetLanguage.SetLanguage(language);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SyncTargetLanguage();
            SetStatus($"目标语言未能保存：{ex.Message}", isError: true);
        }
    }

    public void SetSourceText(string text) => SourceTextBox.Text = text;

    public string SourceText => SourceTextBox.Text.Trim();

    public void SetResultText(string text) => ResultTextBox.Text = text;

    public void SetStatus(string message, bool isError = false)
    {
        StatusBar.Title = isError ? "处理失败" : "状态";
        StatusBar.Message = message;
        StatusBar.Severity = isError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
        StatusBar.IsOpen = true;
    }

    private void SetManualBusy(bool isBusy)
    {
        TranslateButton.IsEnabled = !isBusy;
        ManualLoadingRing.IsActive = isBusy;
        ManualLoadingRing.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        TranslateButtonIcon.Visibility = isBusy ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SourceTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var length = SourceTextBox.Text.Length;
        SourceCharCountTextBlock.Text = $"{length:N0} 字符";
        ClearSourceButton.Visibility = length > 0 || ResultTextBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResultTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var hasResult = !string.IsNullOrWhiteSpace(ResultTextBox.Text);
        CopyResultButton.IsEnabled = hasResult;
        ClearSourceButton.Visibility = SourceTextBox.Text.Length > 0 || hasResult ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearSourceButton_Click(object sender, RoutedEventArgs e)
    {
        _manualTranslationCancellation?.Cancel();
        SourceTextBox.Text = string.Empty;
        ResultTextBox.Text = string.Empty;
        SourceTextBox.Focus(FocusState.Programmatic);
    }

    private async void CopyResultButton_Click(object sender, RoutedEventArgs e)
    {
        var result = ResultTextBox.Text;
        if (string.IsNullOrWhiteSpace(result))
        {
            return;
        }

        try
        {
            var package = new DataPackage();
            package.SetText(result);
            Clipboard.SetContent(package);
            CopyResultIcon.Glyph = "\uE73E";
            CopyResultText.Text = "已复制";
            await Task.Delay(1500);
            if (_isLoaded)
            {
                CopyResultIcon.Glyph = "\uE8C8";
                CopyResultText.Text = "复制";
            }
        }
        catch (COMException)
        {
            SetStatus("剪贴板正忙，请重试复制。", isError: true);
        }
    }

    private void SourceTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter &&
            (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0 &&
            TranslateButton.IsEnabled)
        {
            e.Handled = true;
            TranslateButton_Click(TranslateButton, new RoutedEventArgs());
        }
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var settings = App.Current.Settings.Load();
        settings.MagpieBaseUrl = BaseUrlBox.Text.Trim();
        settings.ModelId = ModelComboBox.SelectedValue as string ?? string.Empty;
        settings.TargetLanguage = _targetLanguage.CurrentLanguage;

        if (string.IsNullOrWhiteSpace(settings.ModelId))
        {
            SetStatus("请先从模型列表中选择模型。", isError: true);
            return;
        }

        try
        {
            App.Current.Settings.Save(settings);
            _settings.MagpieBaseUrl = settings.MagpieBaseUrl;
            _settings.ModelId = settings.ModelId;
            SaveStatusText.Text = "已保存";
            SetStatus("Magpie 连接设置已保存。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"设置未能保存：{ex.Message}", isError: true);
        }
    }

    private async void RefreshModels_Click(object sender, RoutedEventArgs e) => await RefreshModelsAsync(ModelComboBox.SelectedValue as string ?? _settings.ModelId);

    private async Task RefreshModelsAsync(string? preferredModel)
    {
        if (_isRefreshingModels)
        {
            return;
        }
        _isRefreshingModels = true;
        RefreshModelsButton.IsEnabled = false;

        try
        {
            var models = await App.Current.Translator.GetModelsAsync(BaseUrlBox.Text, CancellationToken.None);
            ModelComboBox.ItemsSource = models;
            var selected = models.FirstOrDefault(model => model.Id.Equals(preferredModel, StringComparison.OrdinalIgnoreCase))
                ?? models.FirstOrDefault(model => model.Id.Equals("auto/gemini-3.8-flash", StringComparison.OrdinalIgnoreCase))
                ?? models.FirstOrDefault();

            ModelComboBox.SelectedItem = selected;
            if (models.Count == 0)
            {
                SetStatus("Magpie 未返回可用模型。", isError: true);
            }
            else
            {
                SetStatus($"已加载 {models.Count} 个 Magpie 模型。");
            }
        }
        catch (Exception ex)
        {
            ModelComboBox.ItemsSource = Array.Empty<MagpieModel>();
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            _isRefreshingModels = false;
            RefreshModelsButton.IsEnabled = true;
        }
    }

    private async void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.Current.MainWindow is { } mainWindow)
        {
            await mainWindow.StartScreenshotTranslationAsync(hideMainWindow: true);
        }
    }

    private async void TranslateButton_Click(object sender, RoutedEventArgs e)
    {
        var sourceText = SourceTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            SetStatus("请输入要处理的文字。", isError: true);
            return;
        }

        SetManualBusy(true);
        SetStatus("正在请求 Magpie…");
        using var requestCancellation = new CancellationTokenSource();
        _manualTranslationCancellation = requestCancellation;
        var targetLanguage = _targetLanguage.CurrentLanguage;
        var settings = App.Current.Settings.Load();
        settings.MagpieBaseUrl = BaseUrlBox.Text;
        settings.ModelId = ModelComboBox.SelectedValue as string ?? string.Empty;
        settings.TargetLanguage = targetLanguage;
        var taskPrompt = settings.TaskPrompt;
        var action = TaskPrompts.GetActionName(taskPrompt);
        try
        {
            var translation = await App.Current.Translator.TranslateAsync(sourceText, settings, requestCancellation.Token);
            requestCancellation.Token.ThrowIfCancellationRequested();
            ResultTextBox.Text = translation;
            SetStatus($"{action}完成。");
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
        {
            if (_isLoaded && targetLanguage == _targetLanguage.CurrentLanguage && taskPrompt == _settings.TaskPrompt)
            {
                SetStatus($"{action}已取消。");
            }
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
        }
        finally
        {
            if (ReferenceEquals(_manualTranslationCancellation, requestCancellation))
            {
                _manualTranslationCancellation = null;
            }
            if (_isLoaded)
            {
                SetManualBusy(_manualTranslationCancellation is not null);
            }
        }
    }
}
