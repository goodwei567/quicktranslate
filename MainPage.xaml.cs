using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using QuickTranslate.Models;
using QuickTranslate.Services;

namespace QuickTranslate;

public sealed partial class MainPage : Page
{
    private readonly AppSettings _settings;
    private readonly TargetLanguageService _targetLanguage;
    private CancellationTokenSource? _manualTranslationCancellation;
    private bool _isLoaded;
    private bool _isRefreshingModels;
    private bool _syncingReasoningEffort;

    public MainPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        _settings = App.Current.Settings.Load();
        _targetLanguage = App.Current.TargetLanguage;
        BaseUrlBox.Text = _settings.MagpieBaseUrl;
        TargetLanguageBox.ItemsSource = _targetLanguage.Languages;
        ReasoningEffortComboBox.SelectedIndex = 0;
        SyncTargetLanguage();
        SyncReasoningEffort();
        UpdateTaskPresentation();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _targetLanguage.Changed += TargetLanguage_Changed;
        App.Current.Settings.Saved += Settings_Saved;
        CancelManualTranslationButton.Visibility = Visibility.Collapsed;
        TranslateButton.IsEnabled = true;
        SyncTargetLanguage();
        SyncWorkflowSettings();
        if (ModelComboBox.ItemsSource is null)
        {
            await RefreshModelsAsync(_settings.ModelId);
        }
        if (_isLoaded)
        {
            var hotkeyService = App.Current.GlobalHotkey;
            var failed = new List<string>();
            if (!hotkeyService.IsRegistered)
            {
                failed.Add($"划词 {hotkeyService.CurrentHotkey.DisplayText}");
            }
            if (!hotkeyService.IsAskRegistered)
            {
                failed.Add($"自由提问 {hotkeyService.CurrentAskHotkey.DisplayText}");
            }
            if (!hotkeyService.IsScreenshotRegistered)
            {
                failed.Add($"截图 {hotkeyService.CurrentScreenshotHotkey.DisplayText}");
            }
            if (failed.Count > 0)
            {
                SetStatus($"快捷键注册失败（{string.Join("、", failed)}），请到设置页面选择其他组合。", isError: true);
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
            ResultTextBox.SourceText = string.Empty;
        }
        _settings.TaskPrompt = saved.TaskPrompt;
        _settings.HotkeyModifiers = saved.HotkeyModifiers;
        _settings.HotkeyVirtualKey = saved.HotkeyVirtualKey;
        _settings.AskHotkeyModifiers = saved.AskHotkeyModifiers;
        _settings.AskHotkeyVirtualKey = saved.AskHotkeyVirtualKey;
        _settings.ScreenshotHotkeyModifiers = saved.ScreenshotHotkeyModifiers;
        _settings.ScreenshotHotkeyVirtualKey = saved.ScreenshotHotkeyVirtualKey;
        _settings.ReasoningEffortByModel = saved.ReasoningEffortByModel;
        SyncReasoningEffort();
        UpdateTaskPresentation();
    }

    private void UpdateTaskPresentation()
    {
        var action = TaskPrompts.GetActionName(_settings.TaskPrompt);
        ShortcutHintTextBlock.Text =
            $"划词按 {HotkeyGesture.FromSettings(_settings).DisplayText}，截图按 {HotkeyGesture.FromScreenshotSettings(_settings).DisplayText}，自由提问按 {HotkeyGesture.FromAskSettings(_settings).DisplayText}。";
        ManualTaskTitleTextBlock.Text = $"手动{action}";
        TaskHintTextBlock.Text = "使用设置页面中的提示词；手动结果留在当前页面，截图与自由提问会在置顶弹窗显示。";
        TranslateButton.Content = action;
        ScreenshotButton.Content = $"截图{action}";
        ResultHeaderTextBlock.Text = TaskPrompts.GetResultLabel(_settings.TaskPrompt);
    }

    private void SyncTargetLanguage()
    {
        _settings.TargetLanguage = _targetLanguage.CurrentLanguage;
        TargetLanguageBox.SelectedItem = _targetLanguage.CurrentLanguage;
    }

    private void SyncReasoningEffort()
    {
        _syncingReasoningEffort = true;
        var modelId = ModelComboBox.SelectedValue as string ?? _settings.ModelId;
        var effort = _settings.ReasoningEffortByModel.TryGetValue(modelId, out var saved)
            ? saved
            : string.Empty;
        ReasoningEffortComboBox.SelectedItem = ReasoningEffortComboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string ?? string.Empty, effort, StringComparison.OrdinalIgnoreCase))
            ?? ReasoningEffortComboBox.Items[0];
        _syncingReasoningEffort = false;
    }

    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => SyncReasoningEffort();

    private void ReasoningEffortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingReasoningEffort || ReasoningEffortComboBox.SelectedItem is not ComboBoxItem selected)
        {
            return;
        }

        var modelId = ModelComboBox.SelectedValue as string;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return;
        }

        var effort = selected.Tag as string ?? string.Empty;
        try
        {
            var settings = App.Current.Settings.Load();
            if (effort.Length == 0)
            {
                settings.ReasoningEffortByModel.Remove(modelId);
            }
            else
            {
                settings.ReasoningEffortByModel[modelId] = effort;
            }
            App.Current.Settings.Save(settings);
            _settings.ReasoningEffortByModel = settings.ReasoningEffortByModel;
            SaveStatusText.Text = "思考强度已保存";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"思考强度未能保存：{ex.Message}", isError: true);
        }
    }

    private void TargetLanguage_Changed(object? sender, EventArgs e)
    {
        SyncTargetLanguage();
        _manualTranslationCancellation?.Cancel();
        SaveStatusText.Text = "目标语言已同步并保存";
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

    internal bool IsTranslating => _manualTranslationCancellation is not null;

    internal void SetRenderingSuspended(bool suspended) => ResultTextBox.SetRenderingSuspended(suspended);

    public void SetSourceText(string text) => SourceTextBox.Text = text;

    public string SourceText => SourceTextBox.Text.Trim();

    public void SetResultText(string text)
    {
        ResultTextBox.IsStreaming = false;
        ResultTextBox.SourceText = text;
    }

    public void SetStatus(string message, bool isError = false)
    {
        StatusBar.Title = isError ? "处理失败" : "状态";
        StatusBar.Message = message;
        StatusBar.Severity = isError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
        StatusBar.IsOpen = true;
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
            SetStatus("Magpie 设置已保存。");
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

    private void QuickAskButton_Click(object sender, RoutedEventArgs e)
    {
        App.Current.MainWindow?.ShowQuickAskForExternalRequest();
    }

    private async void TranslateButton_Click(object sender, RoutedEventArgs e)
    {
        var sourceText = SourceTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(sourceText))
        {
            SetStatus("请输入要处理的文字。", isError: true);
            return;
        }

        TranslateButton.IsEnabled = false;
        CancelManualTranslationButton.IsEnabled = true;
        CancelManualTranslationButton.Visibility = Visibility.Visible;
        ResultTextBox.IsStreaming = false;
        ResultTextBox.SourceText = string.Empty;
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
            string translation;
            if (settings.EnableStreaming)
            {
                ResultTextBox.IsStreaming = true;
                using var buffer = new StreamingTextBuffer(DispatcherQueue, text =>
                {
                    if (_isLoaded && ReferenceEquals(_manualTranslationCancellation, requestCancellation))
                    {
                        ResultTextBox.SourceText = text;
                    }
                });
                translation = (await buffer.ConsumeAsync(
                    App.Current.Translator.StreamTranslateAsync(sourceText, settings, requestCancellation.Token),
                    requestCancellation.Token)).Trim();
            }
            else
            {
                translation = (await App.Current.Translator.TranslateAsync(sourceText, settings, requestCancellation.Token)).Trim();
            }

            requestCancellation.Token.ThrowIfCancellationRequested();
            if (translation.Length == 0)
            {
                throw new InvalidOperationException("Magpie 返回了空结果。");
            }
            ResultTextBox.IsStreaming = false;
            ResultTextBox.SourceText = translation;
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
            ResultTextBox.IsStreaming = false;
            if (ReferenceEquals(_manualTranslationCancellation, requestCancellation))
            {
                _manualTranslationCancellation = null;
            }
            CancelManualTranslationButton.Visibility = Visibility.Collapsed;
            if (_isLoaded)
            {
                TranslateButton.IsEnabled = _manualTranslationCancellation is null;
            }
        }
    }

    private void CancelManualTranslationButton_Click(object sender, RoutedEventArgs e)
    {
        CancelManualTranslationButton.IsEnabled = false;
        _manualTranslationCancellation?.Cancel();
    }
}
