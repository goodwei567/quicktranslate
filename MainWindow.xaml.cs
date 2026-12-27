using Microsoft.UI.Dispatching;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using QuickTranslate.Models;
using QuickTranslate.Services;
using QuickTranslate.Controls;
using System.Runtime.InteropServices;
using System.Numerics;
using Windows.Foundation;
using Windows.Graphics;
using WinRT.Interop;

namespace QuickTranslate;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly GlobalHotkeyService _globalHotkey;
    private readonly SelectionCaptureService _selectionCapture;
    private readonly ScreenshotCaptureService _screenshotCapture;
    private readonly MagpieTranslationService _translator;
    private readonly DispatcherQueueTimer _idleTimer;
    private MainPage? _mainPage;
    private string? _pendingSource;
    private string? _pendingResult;
    private (string Message, bool IsError)? _pendingStatus;
    private readonly TrayIconService _trayIcon;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private TranslationWindow? _translationWindow;
    private QuickAskWindow? _quickAskWindow;
    private bool _selectionCaptureInProgress;
    private bool _isClosed;
    private bool _exitRequested;
    private volatile bool _isIdle;
    private bool _navigationPillReady;
    private SegmentButton? _selectedNavigationItem;

    public bool IsTrayAvailable => _trayIcon.IsAvailable;

    public MainWindow()
    {
        InitializeComponent();

        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _globalHotkey = App.Current.GlobalHotkey;
        _selectionCapture = App.Current.SelectionCapture;
        _screenshotCapture = App.Current.ScreenshotCapture;
        _translator = App.Current.Translator;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        _globalHotkey.HotkeyPressed += OnHotkeyPressed;
        var startupSettings = App.Current.Settings.Load();
        _globalHotkey.Start(
            HotkeyGesture.FromSettings(startupSettings),
            HotkeyGesture.FromAskSettings(startupSettings),
            HotkeyGesture.FromScreenshotSettings(startupSettings));
        _idleTimer = _dispatcherQueue.CreateTimer();
        _idleTimer.IsRepeating = false;
        _idleTimer.Interval = TimeSpan.FromSeconds(40);
        _idleTimer.Tick += OnIdle;
        ApplyWindowMetrics();
        _trayIcon = new TrayIconService(WindowNative.GetWindowHandle(this), _dispatcherQueue);
        _trayIcon.OpenRequested += OnTrayOpenRequested;
        _trayIcon.QuickAskRequested += OnTrayQuickAskRequested;
        _trayIcon.ScreenshotRequested += OnTrayScreenshotRequested;
        _trayIcon.SettingsRequested += OnTraySettingsRequested;
        _trayIcon.ExitRequested += OnTrayExitRequested;
        _trayIcon.Unavailable += OnTrayUnavailable;
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        NavigationTrackGrid.Loaded += OnNavigationTrackLoaded;
        NavigationTrackGrid.SizeChanged += OnNavigationTrackSizeChanged;
    }

    public void ShowMainWindow(bool openSettings = false)
    {
        if (_isClosed)
        {
            return;
        }

        _isIdle = false;
        if (openSettings)
        {
            SelectSegment(SettingsNavigationItem);
            NavigateTo("settings");
        }
        else if (RootFrame.Content is null)
        {
            SelectSegment(WorkbenchNavigationItem);
            NavigateTo("workbench");
        }

        _mainPage?.SetRenderingSuspended(false);
        (RootFrame.Content as HistoryPage)?.ResumeList();
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        ForceForeground();
        Activate();
    }

    private void ForceForeground()
    {
        var window = WindowNative.GetWindowHandle(this);
        var foreground = GetForegroundWindow();
        if (foreground == window)
        {
            return;
        }

        // Activation requests arrive from a second process (single-instance redirect) or
        // from the tray; the foreground lock can otherwise leave the window behind others.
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

    private void OnTrayOpenRequested(object? sender, EventArgs e) => ShowMainWindow();

    private void OnTrayQuickAskRequested(object? sender, EventArgs e) => ShowQuickAsk(IntPtr.Zero);

    private void OnTrayScreenshotRequested(object? sender, EventArgs e) => _ = TranslateScreenshotAsync(hideMainWindow: false);

    private void OnTraySettingsRequested(object? sender, EventArgs e) => ShowMainWindow(openSettings: true);

    public Task StartScreenshotTranslationAsync(bool hideMainWindow = true) => TranslateScreenshotAsync(hideMainWindow);

    private void OnTrayExitRequested(object? sender, EventArgs e)
    {
        _exitRequested = true;
        Close();
    }

    private void OnTrayUnavailable(object? sender, EventArgs e)
    {
        ShowMainWindow();
        SetWorkbenchStatus("托盘图标暂时不可用，已恢复主窗口，避免应用隐藏后无法找回。", isError: true);
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exitRequested || _isClosed || !App.Current.Settings.Load().MinimizeToTrayOnClose)
        {
            return;
        }
        // Never hide the only way back into the app if the notification icon is unavailable.
        if (!_trayIcon.EnsureVisible())
        {
            return;
        }

        args.Cancel = true;
        sender.Hide();
        _mainPage?.SetRenderingSuspended(true);
        ScheduleIdleCleanup();
        _trayIcon.ShowBackgroundNotice();
    }

    internal void ScheduleIdleCleanup()
    {
        if (!_isClosed)
        {
            _isIdle = false;
            _idleTimer.Stop();
            _idleTimer.Start();
        }
    }

    private void OnIdle(DispatcherQueueTimer sender, object args)
    {
        if (_isClosed)
        {
            return;
        }
        if (_selectionCaptureInProgress)
        {
            ScheduleIdleCleanup();
            return;
        }

        // Short pauses reuse the popup. A long pause can release the whole native window.
        if (_translationWindow is { IsClosed: false } popup && !popup.AppWindow.IsVisible)
        {
            popup.TranslationStateChanged -= OnTranslationStateChanged;
            popup.FreeformAskRequested -= OnFreeformAskRequested;
            _translationWindow = null;
            popup.CloseForShutdown();
        }
        _quickAskWindow?.ReleaseHiddenContent();
        if (AppWindow.IsVisible || _translationWindow is { IsClosed: false } ||
            _quickAskWindow is { IsClosed: false } ask && ask.AppWindow.IsVisible)
        {
            return;
        }

        if (_mainPage?.IsTranslating == true || _quickAskWindow?.IsSending == true)
        {
            ScheduleIdleCleanup();
            return;
        }

        (RootFrame.Content as HistoryPage)?.SuspendList();
        _isIdle = true;
        var history = App.Current.History;
        var cache = App.Current.Cache;
        _ = Task.Run(() =>
        {
            if (!_isIdle) return;
            history.ReleaseMemory();
            cache.ReleaseMemory();
            FormulaRenderer.ReleaseMemory();
            if (!_isIdle) return;

            // Return free heap segments, then retain the existing tray trim for native WinUI pages.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            if (_isIdle) _ = EmptyWorkingSet(GetCurrentProcess());
        });
    }

    private void NavSegment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not SegmentButton { Tag: string tag } segment)
        {
            return;
        }

        SelectSegment(segment);
        NavigateTo(tag);
    }

    private void SelectSegment(SegmentButton selected)
    {
        _selectedNavigationItem = selected;
        foreach (var segment in new[] { WorkbenchNavigationItem, HistoryNavigationItem, SettingsNavigationItem })
        {
            segment.IsSelected = ReferenceEquals(segment, selected);
        }

        UpdateNavigationPill(selected, animate: _navigationPillReady);
    }

    private void OnNavigationTrackLoaded(object sender, RoutedEventArgs e)
    {
        _navigationPillReady = true;
        UpdateNavigationPill(_selectedNavigationItem ?? WorkbenchNavigationItem, animate: false);
    }

    private void OnNavigationTrackSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_navigationPillReady)
        {
            UpdateNavigationPill(_selectedNavigationItem ?? WorkbenchNavigationItem, animate: false);
        }
    }

    private void UpdateNavigationPill(SegmentButton selected, bool animate)
    {
        if (!_navigationPillReady || selected.ActualWidth <= 0 || NavigationTrackGrid.ActualHeight <= 0)
        {
            return;
        }

        var position = selected.TransformToVisual(NavigationTrackGrid).TransformPoint(new Point(0, 0));
        var targetOffset = new Vector3((float)position.X, 0, 0);
        var targetSize = new Vector2((float)selected.ActualWidth, (float)NavigationTrackGrid.ActualHeight);
        var visual = ElementCompositionPreview.GetElementVisual(NavigationSelectionPill);
        NavigationSelectionPill.Width = selected.ActualWidth;
        NavigationSelectionPill.Height = NavigationTrackGrid.ActualHeight;
        NavigationSelectionPill.Opacity = 1;

        if (!animate)
        {
            visual.StopAnimation("Offset");
            visual.StopAnimation("Size");
            visual.Offset = targetOffset;
            visual.Size = targetSize;
            return;
        }

        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.18f, 0.82f),
            new Vector2(0.22f, 1f));
        var offsetAnimation = compositor.CreateVector3KeyFrameAnimation();
        offsetAnimation.InsertKeyFrame(0, visual.Offset);
        offsetAnimation.InsertKeyFrame(1, targetOffset, easing);
        offsetAnimation.Duration = TimeSpan.FromMilliseconds(210);
        visual.StartAnimation("Offset", offsetAnimation);

        var sizeAnimation = compositor.CreateVector2KeyFrameAnimation();
        sizeAnimation.InsertKeyFrame(0, visual.Size);
        sizeAnimation.InsertKeyFrame(1, targetSize, easing);
        sizeAnimation.Duration = TimeSpan.FromMilliseconds(210);
        visual.StartAnimation("Size", sizeAnimation);
    }

    private void NavigateTo(string tag)
    {
        if (RootFrame is null)
        {
            return;
        }

        var destination = tag switch
        {
            "settings" => typeof(SettingsPage),
            "history" => typeof(HistoryPage),
            _ => typeof(MainPage)
        };
        if (RootFrame.CurrentSourcePageType != destination && RootFrame.Navigate(destination))
        {
            // The tabs use cached pages and have no back navigation.
            RootFrame.BackStack.Clear();
            if (RootFrame.Content is MainPage page && _mainPage is null)
            {
                _mainPage = page;
                if (_pendingSource is not null) page.SetSourceText(_pendingSource);
                if (_pendingResult is not null) page.SetResultText(_pendingResult);
                if (_pendingStatus is { } status) page.SetStatus(status.Message, status.IsError);
                _pendingSource = _pendingResult = null;
                _pendingStatus = null;
            }
        }
    }

    // Tray-only sessions can use hotkeys without loading the workbench controls and model list.
    private void SetWorkbenchSource(string source)
    {
        if (_mainPage is null)
        {
            _pendingSource = source;
            _pendingResult = null;
            return;
        }
        _mainPage.SetSourceText(source);
    }

    private void SetWorkbenchStatus(string message, bool isError = false)
    {
        if (_mainPage is null)
        {
            _pendingStatus = (message, isError);
            return;
        }
        _mainPage.SetStatus(message, isError);
    }

    private void ApplyWindowMetrics()
    {
        try
        {
            var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var scale = GetWindowScale();
            var width = Math.Min((int)Math.Round(880 * scale), workArea.Width - 64);
            var height = Math.Min((int)Math.Round(600 * scale), workArea.Height - 64);
            AppWindow.MoveAndResize(new RectInt32(
                workArea.X + ((workArea.Width - width) / 2),
                workArea.Y + ((workArea.Height - height) / 2),
                width,
                height));
            AppWindow.Changed += KeepMinimumSize;
            RoundCorners();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
        }
    }

    private void KeepMinimumSize(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidSizeChange || _isClosed)
        {
            return;
        }

        var scale = GetWindowScale();
        var minWidth = (int)Math.Round(720 * scale);
        var minHeight = (int)Math.Round(500 * scale);
        var size = sender.Size;
        var width = Math.Max(size.Width, minWidth);
        var height = Math.Max(size.Height, minHeight);
        if (width != size.Width || height != size.Height)
        {
            sender.Resize(new SizeInt32(width, height));
        }
    }

    private void RoundCorners()
    {
        const int DwmwaWindowCornerPreference = 33;
        const int DwmwcpRound = 2;
        var preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(WindowNative.GetWindowHandle(this), DwmwaWindowCornerPreference,
            ref preference, Marshal.SizeOf<int>());
    }

    private double GetWindowScale() =>
        Math.Max(96, GetDpiForWindow(WindowNative.GetWindowHandle(this))) / 96d;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool value);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);

    private async Task TranslateSelectedTextAsync(IntPtr sourceWindow, uint triggerKey)
    {
        if (_selectionCaptureInProgress || _isClosed)
        {
            return;
        }

        _isIdle = false;
        _selectionCaptureInProgress = true;
        var cancellationToken = _lifetimeCancellation.Token;
        TranslationWindow? popup = null;
        string? selectedText = null;
        CancellationToken sessionToken = default;
        try
        {
            popup = EnsureTranslationWindow();
            popup.PrepareForSelection(sourceWindow, App.Current.Settings.Load());
            sessionToken = popup.SessionToken;
            popup.ShowWithoutActivation();

            using var captureCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
            // Yield so the loading surface can render while the shortcut keys are being released.
            await Task.Delay(1, captureCancellation.Token);
            selectedText = await _selectionCapture.CaptureSelectedTextAsync(sourceWindow, captureCancellation.Token, triggerKey);
            if (string.IsNullOrWhiteSpace(selectedText))
            {
                var error = $"未能复制选中文字，不会使用剪贴板旧内容。请确认文字可以用 Ctrl+C 复制，再按 {_globalHotkey.CurrentHotkey.DisplayText}。";
                popup.ShowCaptureError(error);
                popup.Activate();
                SetWorkbenchStatus(error, isError: true);
                return;
            }

            captureCancellation.Token.ThrowIfCancellationRequested();
            popup.SetSourceText(selectedText);
            // Selection capture and clipboard restoration have finished, so focus is now safe to move.
            popup.Activate();
            SetWorkbenchSource(selectedText);
            SetWorkbenchStatus("正在请求 Magpie…");
        }
        catch (OperationCanceledException) when (!_isClosed)
        {
            SetWorkbenchStatus("读取选区已取消。");
            return;
        }
        catch (ProtectedWindowCaptureException ex) when (!_isClosed)
        {
            SetWorkbenchStatus(ex.Message, isError: true);
            if (popup is { IsClosed: false })
            {
                popup.ShowCaptureError(ex.Message, showElevationAction: true);
                popup.Activate();
            }

            if (App.Current.Settings.Load().AutoElevateForProtectedApps)
            {
                if (popup is { IsClosed: false })
                {
                    popup.ShowCaptureError($"{ex.Message}\n\n正在请求管理员权限…", showElevationAction: true);
                }

                var restart = await App.Current.RequestElevatedRestartAsync();
                if (restart.Started)
                {
                    return;
                }

                var message = $"{ex.Message}\n{restart.Error}";
                SetWorkbenchStatus(message, isError: true);
                if (popup is { IsClosed: false })
                {
                    popup.ShowCaptureError(message, showElevationAction: true);
                }
            }

            return;
        }
        catch (Exception ex) when (!_isClosed)
        {
            SetWorkbenchStatus(ex.Message, isError: true);
            if (popup is { IsClosed: false })
            {
                popup.ShowCaptureError(ex.Message);
                popup.Activate();
            }
            return;
        }
        catch (Exception) when (_isClosed)
        {
            return;
        }
        finally
        {
            _selectionCaptureInProgress = false;
        }

        if (popup is null || popup.IsClosed || _isClosed || sessionToken.IsCancellationRequested)
        {
            return;
        }

        await popup.TranslateAsync(selectedText!, sessionToken);
    }

    private async Task TranslateScreenshotAsync(bool hideMainWindow)
    {
        if (_selectionCaptureInProgress || _isClosed)
        {
            return;
        }

        _isIdle = false;
        _selectionCaptureInProgress = true;
        var cancellationToken = _lifetimeCancellation.Token;
        var hidMainWindow = false;
        var hidPopup = false;
        TranslationWindow? popup = null;
        ScreenshotCaptureResult? capture = null;
        CancellationToken sessionToken = default;
        try
        {
            if (_translationWindow is { IsClosed: false } existing && existing.AppWindow.IsVisible)
            {
                existing.HideForReuse();
                hidPopup = true;
            }
            if (hideMainWindow && AppWindow.IsVisible)
            {
                AppWindow.Hide();
                hidMainWindow = true;
            }

            if (hidPopup || hidMainWindow)
            {
                await Task.Delay(180, cancellationToken);
            }

            capture = await _screenshotCapture.CaptureRegionAsync(cancellationToken);
            if (hidMainWindow && !_isClosed)
            {
                AppWindow.Show(false);
                hidMainWindow = false;
            }

            if (capture is null)
            {
                SetWorkbenchStatus("截图已取消。");
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            popup = EnsureTranslationWindow();
            popup.PrepareForScreenshot(capture.AnchorPoint, App.Current.Settings.Load());
            sessionToken = popup.SessionToken;
            popup.SetSourceScreenshot(capture.PngBytes, capture.Width, capture.Height);
            popup.Activate();
            SetWorkbenchSource(popup.SourceText);
            SetWorkbenchStatus("正在请求 Magpie 识别截图…");
        }
        catch (OperationCanceledException) when (!_isClosed)
        {
            SetWorkbenchStatus("截图已取消。");
            return;
        }
        catch (Exception ex) when (!_isClosed)
        {
            SetWorkbenchStatus(ex.Message, isError: true);
            return;
        }
        catch (Exception) when (_isClosed)
        {
            return;
        }
        finally
        {
            if (hidMainWindow && !_isClosed)
            {
                AppWindow.Show(false);
            }
            _selectionCaptureInProgress = false;
        }

        if (popup is null || popup.IsClosed || _isClosed || capture is null || sessionToken.IsCancellationRequested)
        {
            return;
        }

        await popup.TranslateImageAsync(capture.PngBytes, capture.Width, capture.Height, sessionToken);
    }

    public void ExitForRestart()
    {
        if (_isClosed)
        {
            return;
        }

        _exitRequested = true;
        Close();
    }

    public void ShowElevatedRestartNotice() =>
        _trayIcon.ShowNotice("已切换到管理员模式",
            "现在可以读取管理员窗口中的选区。请重新选中文字并按快捷键。");

    private TranslationWindow EnsureTranslationWindow()
    {
        if (_translationWindow is { IsClosed: false } existing)
        {
            return existing;
        }

        var popup = new TranslationWindow(App.Current.Settings.Load(), _translator);
        popup.TranslationStateChanged += OnTranslationStateChanged;
        popup.FreeformAskRequested += OnFreeformAskRequested;
        _translationWindow = popup;
        return popup;
    }

    private void OnFreeformAskRequested(object? sender, EventArgs e)
    {
        if (sender is TranslationWindow popup)
        {
            popup.HideForReuse();
        }
        ShowQuickAsk(IntPtr.Zero);
    }

    private void ShowQuickAsk(IntPtr sourceWindow)
    {
        if (_isClosed)
        {
            return;
        }

        _isIdle = false;
        var window = _quickAskWindow is { IsClosed: false } existing
            ? existing
            : CreateQuickAskWindow();
        window.PrepareForOpen(App.Current.Settings.Load(), sourceWindow);
        window.ShowAndFocus();
    }

    public void ShowQuickAskForExternalRequest() => ShowQuickAsk(IntPtr.Zero);

    private QuickAskWindow CreateQuickAskWindow()
    {
        var window = new QuickAskWindow(App.Current.Settings.Load(), _translator);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_quickAskWindow, window))
            {
                _quickAskWindow = null;
            }
        };
        _quickAskWindow = window;
        return window;
    }

    private void OnTranslationStateChanged(object? sender, EventArgs e)
    {
        if (_isClosed || sender is not TranslationWindow popup || popup.IsClosed || !ReferenceEquals(_translationWindow, popup))
        {
            return;
        }

        if ((_mainPage?.SourceText ?? _pendingSource?.Trim()) != popup.SourceText)
        {
            return;
        }
        if (popup.IsTranslating)
        {
            _mainPage?.SetResultText(string.Empty);
            _pendingResult = null;
            SetWorkbenchStatus("正在请求 Magpie…");
        }
        else if (popup.LastError is not null)
        {
            SetWorkbenchStatus(popup.LastError, isError: true);
        }
        else if (!string.IsNullOrEmpty(popup.ResultText))
        {
            if (_mainPage is null)
            {
                _pendingResult = popup.ResultText;
            }
            else
            {
                _mainPage.SetResultText(popup.ResultText);
            }
            SetWorkbenchStatus($"{popup.ActionName}完成。");
        }
    }

    private void OnHotkeyPressed(object? sender, HotkeyPressedEventArgs e)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (e.Action == HotkeyAction.QuickAsk)
            {
                ShowQuickAsk(e.ForegroundWindow);
            }
            else if (e.Action == HotkeyAction.Screenshot)
            {
                _ = TranslateScreenshotAsync(hideMainWindow: false);
            }
            else
            {
                _ = TranslateSelectedTextAsync(e.ForegroundWindow, e.TriggerKey);
            }
        });
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_isClosed)
        {
            return;
        }
        _isClosed = true;
        _isIdle = false;
        _idleTimer.Stop();
        _idleTimer.Tick -= OnIdle;
        AppWindow.Closing -= OnClosing;
        _trayIcon.Dispose();
        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
        _globalHotkey.HotkeyPressed -= OnHotkeyPressed;
        _globalHotkey.Dispose();
        _selectionCapture.Dispose();
        _translationWindow?.CloseForShutdown();
        _quickAskWindow?.CloseForShutdown();
    }
}
