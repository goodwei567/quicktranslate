using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using QuickTranslate.Models;

namespace QuickTranslate.Services;

public enum HotkeyAction
{
    Selection,
    Screenshot
}

public sealed class GlobalHotkeyService : IDisposable
{
    private const uint ModNoRepeat = 0x4000;
    private const uint WmHotkey = 0x0312;
    private const uint WmQuit = 0x0012;
    private const uint WmChangeHotkey = 0x8051;

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<ChangeRequest> _changes = new();
    private readonly HotkeySlot _selectionSlot = new(0x514, 0x515, HotkeyGesture.Default);
    private readonly HotkeySlot _screenshotSlot = new(0x516, 0x517, HotkeyGesture.DefaultScreenshot);
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _disposed;

    public event EventHandler<HotkeyPressedEventArgs>? HotkeyPressed;

    public bool IsRegistered => _selectionSlot.IsRegistered;
    public bool IsSelectionRegistered => _selectionSlot.IsRegistered;
    public bool IsScreenshotRegistered => _screenshotSlot.IsRegistered;
    public HotkeyGesture CurrentHotkey => _selectionSlot.CurrentHotkey;
    public HotkeyGesture CurrentScreenshotHotkey => _screenshotSlot.CurrentHotkey;
    public int LastErrorCode { get; private set; }

    public void Start(HotkeyGesture? selectionHotkey = null, HotkeyGesture? screenshotHotkey = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_thread is not null)
        {
            return;
        }

        var selection = selectionHotkey ?? HotkeyGesture.Default;
        if (selection.ValidationError is { } selectionError)
        {
            throw new ArgumentException(selectionError, nameof(selectionHotkey));
        }

        var screenshot = screenshotHotkey ??
            (HotkeyGesture.DefaultScreenshot != selection
                ? HotkeyGesture.DefaultScreenshot
                : new HotkeyGesture(HotkeyGesture.Control | HotkeyGesture.Shift, 0x58));
        if (screenshot.ValidationError is { } screenshotError)
        {
            throw new ArgumentException(screenshotError, nameof(screenshotHotkey));
        }
        if (selection == screenshot)
        {
            throw new ArgumentException("划词快捷键和截图快捷键不能相同。", nameof(screenshotHotkey));
        }

        _selectionSlot.CurrentHotkey = selection;
        _screenshotSlot.CurrentHotkey = screenshot;

        _thread = new Thread(HotkeyLoop)
        {
            IsBackground = true,
            Name = "QuickTranslate.GlobalHotkey"
        };
        _thread.Start();
        if (!_ready.Task.Wait(TimeSpan.FromSeconds(3)))
        {
            throw new InvalidOperationException("全局快捷键服务未能及时启动。");
        }
    }

    public Task ChangeAsync(HotkeyGesture selectionHotkey, HotkeyGesture? screenshotHotkey = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var screenshot = screenshotHotkey ?? _screenshotSlot.CurrentHotkey;
        if (selectionHotkey.ValidationError is { } selectionError)
        {
            throw new ArgumentException(selectionError, nameof(selectionHotkey));
        }
        if (screenshot.ValidationError is { } screenshotError)
        {
            throw new ArgumentException(screenshotError, nameof(screenshotHotkey));
        }
        if (selectionHotkey == screenshot)
        {
            throw new ArgumentException("划词快捷键和截图快捷键不能相同。", nameof(screenshotHotkey));
        }

        Start(selectionHotkey, screenshot);
        if (_thread is not { IsAlive: true })
        {
            throw new InvalidOperationException("全局快捷键服务已停止，请重启应用。");
        }

        var request = new ChangeRequest(selectionHotkey, screenshot);
        _changes.Enqueue(request);
        if (!PostThreadMessage(_threadId, WmChangeHotkey, IntPtr.Zero, IntPtr.Zero))
        {
            request.Completion.TrySetException(new InvalidOperationException("无法更新快捷键，请重启 QuickTranslate 后重试。"));
        }
        return request.Completion.Task;
    }

    private void HotkeyLoop()
    {
        try
        {
            _threadId = GetCurrentThreadId();
            // Create the message queue before accepting update or shutdown messages.
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            TryRegisterSlot(_selectionSlot, _selectionSlot.CurrentHotkey);
            TryRegisterSlot(_screenshotSlot, _screenshotSlot.CurrentHotkey);
            _ready.TrySetResult();

            // Keep running after a conflict so a different shortcut can be chosen in settings.
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.message == WmHotkey)
                {
                    var hotkeyId = message.wParam.ToInt32();
                    var triggerKey = (uint)((message.lParam.ToInt64() >> 16) & 0xFFFF);
                    if (_selectionSlot.IsRegistered && hotkeyId == _selectionSlot.RegisteredId)
                    {
                        HotkeyPressed?.Invoke(this, new HotkeyPressedEventArgs(HotkeyAction.Selection, GetForegroundWindow(), triggerKey));
                    }
                    else if (_screenshotSlot.IsRegistered && hotkeyId == _screenshotSlot.RegisteredId)
                    {
                        HotkeyPressed?.Invoke(this, new HotkeyPressedEventArgs(HotkeyAction.Screenshot, GetForegroundWindow(), triggerKey));
                    }
                }
                else if (message.message == WmChangeHotkey)
                {
                    while (_changes.TryDequeue(out var request))
                    {
                        if (request.Completion.Task.IsCompleted)
                        {
                            continue;
                        }

                        if (TryApplyChange(request.SelectionHotkey, request.ScreenshotHotkey, out var errorMessage))
                        {
                            request.Completion.TrySetResult();
                        }
                        else
                        {
                            request.Completion.TrySetException(new InvalidOperationException(errorMessage));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _ready.TrySetException(ex);
        }
        finally
        {
            UnregisterSlot(_selectionSlot);
            UnregisterSlot(_screenshotSlot);
            while (_changes.TryDequeue(out var request))
            {
                request.Completion.TrySetException(new InvalidOperationException("全局快捷键服务已停止，请重启应用。"));
            }
        }
    }

    private bool TryApplyChange(HotkeyGesture selectionHotkey, HotkeyGesture screenshotHotkey, out string errorMessage)
    {
        var previousSelection = _selectionSlot.CurrentHotkey;
        var previousSelectionRegistered = _selectionSlot.IsRegistered;
        var previousScreenshot = _screenshotSlot.CurrentHotkey;
        var previousScreenshotRegistered = _screenshotSlot.IsRegistered;

        // Release a slot temporarily when swapping shortcuts so our own old registration does not block the new one.
        var selectionCollidesWithOldScreenshot = previousScreenshotRegistered && selectionHotkey == previousScreenshot;
        var screenshotCollidesWithOldSelection = previousSelectionRegistered && screenshotHotkey == previousSelection;

        if (selectionCollidesWithOldScreenshot)
        {
            UnregisterSlot(_screenshotSlot);
        }
        if (screenshotCollidesWithOldSelection)
        {
            UnregisterSlot(_selectionSlot);
        }

        if (!TryRegisterSlot(_selectionSlot, selectionHotkey))
        {
            var code = LastErrorCode;
            RestorePreviousSlots(previousSelection, previousSelectionRegistered, previousScreenshot, previousScreenshotRegistered);
            errorMessage = $"无法注册划词快捷键 {selectionHotkey.DisplayText}，该组合可能被其他程序占用或由系统保留（Win32 错误：{code}）。原快捷键保持不变。";
            return false;
        }

        if (!TryRegisterSlot(_screenshotSlot, screenshotHotkey))
        {
            var code = LastErrorCode;
            RestorePreviousSlots(previousSelection, previousSelectionRegistered, previousScreenshot, previousScreenshotRegistered);
            errorMessage = $"无法注册截图快捷键 {screenshotHotkey.DisplayText}，该组合可能被其他程序占用或由系统保留（Win32 错误：{code}）。原快捷键保持不变。";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    private void RestorePreviousSlots(
        HotkeyGesture previousSelection,
        bool previousSelectionRegistered,
        HotkeyGesture previousScreenshot,
        bool previousScreenshotRegistered)
    {
        UnregisterSlot(_selectionSlot);
        UnregisterSlot(_screenshotSlot);
        _selectionSlot.CurrentHotkey = previousSelection;
        _screenshotSlot.CurrentHotkey = previousScreenshot;
        if (previousSelectionRegistered)
        {
            TryRegisterSlot(_selectionSlot, previousSelection);
        }
        if (previousScreenshotRegistered)
        {
            TryRegisterSlot(_screenshotSlot, previousScreenshot);
        }
    }

    private bool TryRegisterSlot(HotkeySlot slot, HotkeyGesture hotkey)
    {
        if (slot.IsRegistered && hotkey == slot.CurrentHotkey)
        {
            LastErrorCode = 0;
            return true;
        }

        // Register the replacement first; a conflict must not disable the working shortcut.
        var candidateId = slot.RegisteredId == slot.FirstId ? slot.SecondId : slot.FirstId;
        if (!RegisterHotKey(IntPtr.Zero, candidateId, hotkey.Modifiers | ModNoRepeat, hotkey.VirtualKey))
        {
            LastErrorCode = Marshal.GetLastWin32Error();
            return false;
        }

        if (slot.IsRegistered)
        {
            UnregisterHotKey(IntPtr.Zero, slot.RegisteredId);
        }
        slot.RegisteredId = candidateId;
        slot.CurrentHotkey = hotkey;
        slot.IsRegistered = true;
        LastErrorCode = 0;
        return true;
    }

    private static void UnregisterSlot(HotkeySlot slot)
    {
        if (slot.IsRegistered)
        {
            UnregisterHotKey(IntPtr.Zero, slot.RegisteredId);
            slot.IsRegistered = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_threadId != 0)
        {
            PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(3));
        }
    }

    private sealed class HotkeySlot(int firstId, int secondId, HotkeyGesture initialHotkey)
    {
        public int FirstId { get; } = firstId;
        public int SecondId { get; } = secondId;
        public int RegisteredId { get; set; }
        public volatile bool IsRegistered;
        public HotkeyGesture CurrentHotkey { get; set; } = initialHotkey;
    }

    private sealed record ChangeRequest(HotkeyGesture SelectionHotkey, HotkeyGesture ScreenshotHotkey)
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out NativeMessage lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMessage message, IntPtr hWnd, uint filterMin, uint filterMax, uint removeMessage);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr hWnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pointX;
        public int pointY;
    }
}

public sealed class HotkeyPressedEventArgs(HotkeyAction action, IntPtr foregroundWindow, uint triggerKey = 0x54) : EventArgs
{
    public HotkeyAction Action { get; } = action;
    public IntPtr ForegroundWindow { get; } = foregroundWindow;
    public uint TriggerKey { get; } = triggerKey;
}
