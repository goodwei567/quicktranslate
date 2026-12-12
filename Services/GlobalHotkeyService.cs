using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using QuickTranslate.Models;

namespace QuickTranslate.Services;

public enum HotkeyAction
{
    Selection,
    QuickAsk,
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
    private readonly HotkeySlot _selectionSlot = new(HotkeyAction.Selection, "划词快捷键", 0x514, 0x515, HotkeyGesture.Default);
    private readonly HotkeySlot _askSlot = new(HotkeyAction.QuickAsk, "自由提问快捷键", 0x516, 0x517, HotkeyGesture.DefaultAsk);
    private readonly HotkeySlot _screenshotSlot = new(HotkeyAction.Screenshot, "截图快捷键", 0x518, 0x519, HotkeyGesture.DefaultScreenshot);
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _disposed;

    public event EventHandler<HotkeyPressedEventArgs>? HotkeyPressed;

    public bool IsRegistered => _selectionSlot.RegisteredId != 0;
    public bool IsAskRegistered => _askSlot.RegisteredId != 0;
    public bool IsScreenshotRegistered => _screenshotSlot.RegisteredId != 0;
    public HotkeyGesture CurrentHotkey => _selectionSlot.CurrentHotkey;
    public HotkeyGesture CurrentAskHotkey => _askSlot.CurrentHotkey;
    public HotkeyGesture CurrentScreenshotHotkey => _screenshotSlot.CurrentHotkey;
    public int LastErrorCode => _selectionSlot.LastErrorCode;
    public int AskLastErrorCode => _askSlot.LastErrorCode;
    public int ScreenshotLastErrorCode => _screenshotSlot.LastErrorCode;

    public void Start(
        HotkeyGesture? selectionHotkey = null,
        HotkeyGesture? askHotkey = null,
        HotkeyGesture? screenshotHotkey = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_thread is not null)
        {
            return;
        }

        var selection = selectionHotkey ?? HotkeyGesture.Default;
        var ask = askHotkey ?? HotkeyGesture.DefaultAsk;
        var screenshot = screenshotHotkey ?? HotkeyGesture.DefaultScreenshot;
        if (selection.ValidationError is { } selectionError)
        {
            throw new ArgumentException(selectionError, nameof(selectionHotkey));
        }
        if (ask.ValidationError is { } askError)
        {
            throw new ArgumentException(askError, nameof(askHotkey));
        }
        if (screenshot.ValidationError is { } screenshotError)
        {
            throw new ArgumentException(screenshotError, nameof(screenshotHotkey));
        }

        _selectionSlot.CurrentHotkey = selection;
        _askSlot.CurrentHotkey = ask;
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

    public Task ChangeAsync(HotkeyGesture hotkey) =>
        ChangeAllAsync(hotkey, _askSlot.CurrentHotkey, _screenshotSlot.CurrentHotkey);

    public Task ChangeAskAsync(HotkeyGesture hotkey) =>
        ChangeAllAsync(_selectionSlot.CurrentHotkey, hotkey, _screenshotSlot.CurrentHotkey);

    public Task ChangeScreenshotAsync(HotkeyGesture hotkey) =>
        ChangeAllAsync(_selectionSlot.CurrentHotkey, _askSlot.CurrentHotkey, hotkey);

    public Task ChangeAllAsync(HotkeyGesture selectionHotkey, HotkeyGesture askHotkey, HotkeyGesture screenshotHotkey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (selectionHotkey.ValidationError is { } selectionError)
        {
            throw new ArgumentException(selectionError, nameof(selectionHotkey));
        }
        if (askHotkey.ValidationError is { } askError)
        {
            throw new ArgumentException(askError, nameof(askHotkey));
        }
        if (screenshotHotkey.ValidationError is { } screenshotError)
        {
            throw new ArgumentException(screenshotError, nameof(screenshotHotkey));
        }
        if (selectionHotkey == askHotkey || selectionHotkey == screenshotHotkey || askHotkey == screenshotHotkey)
        {
            throw new ArgumentException("划词助手、自由提问和截图翻译不能使用相同的快捷键。");
        }

        Start(selectionHotkey, askHotkey, screenshotHotkey);
        if (_thread is not { IsAlive: true })
        {
            throw new InvalidOperationException("全局快捷键服务已停止，请重启应用。");
        }

        var request = new ChangeRequest(selectionHotkey, askHotkey, screenshotHotkey);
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
            // A conflict on optional shortcuts must not disable selection capture.
            TryRegisterSlot(_askSlot, _askSlot.CurrentHotkey);
            TryRegisterSlot(_screenshotSlot, _screenshotSlot.CurrentHotkey);
            _ready.TrySetResult();

            // Keep running after a conflict so a different shortcut can be chosen in settings.
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.message == WmHotkey)
                {
                    var id = message.wParam.ToInt32();
                    var action = id == _selectionSlot.RegisteredId && id != 0
                        ? HotkeyAction.Selection
                        : id == _askSlot.RegisteredId && id != 0
                            ? HotkeyAction.QuickAsk
                            : id == _screenshotSlot.RegisteredId && id != 0
                                ? HotkeyAction.Screenshot
                                : (HotkeyAction?)null;
                    if (action is { } kind)
                    {
                        var triggerKey = (uint)((message.lParam.ToInt64() >> 16) & 0xFFFF);
                        HotkeyPressed?.Invoke(this, new HotkeyPressedEventArgs(GetForegroundWindow(), triggerKey, kind));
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

                        if (TryApplyAll(request.SelectionHotkey, request.AskHotkey, request.ScreenshotHotkey, out var errorMessage))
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
            UnregisterSlot(_askSlot);
            UnregisterSlot(_screenshotSlot);
            while (_changes.TryDequeue(out var request))
            {
                request.Completion.TrySetException(new InvalidOperationException("全局快捷键服务已停止，请重启应用。"));
            }
        }
    }

    private bool TryApplyAll(
        HotkeyGesture selectionHotkey,
        HotkeyGesture askHotkey,
        HotkeyGesture screenshotHotkey,
        out string errorMessage)
    {
        HotkeySlot[] slots = [_selectionSlot, _askSlot, _screenshotSlot];
        HotkeyGesture[] targets = [selectionHotkey, askHotkey, screenshotHotkey];
        var previousHotkeys = slots.Select(slot => slot.CurrentHotkey).ToArray();
        var previousRegistered = slots.Select(slot => slot.RegisteredId != 0).ToArray();

        // Temporarily release any slot whose old key is now requested by a different slot (supports swapping shortcuts).
        for (var i = 0; i < slots.Length; i++)
        {
            if (previousRegistered[i] && targets.Where((_, idx) => idx != i).Any(target => target == previousHotkeys[i]))
            {
                UnregisterSlot(slots[i]);
            }
        }

        for (var i = 0; i < slots.Length; i++)
        {
            if (!TryRegisterSlot(slots[i], targets[i]))
            {
                var failedLabel = slots[i].Label;
                var failedCode = slots[i].LastErrorCode;
                RestoreSlots(slots, previousHotkeys, previousRegistered);
                errorMessage = $"无法注册{failedLabel} {targets[i].DisplayText}，该组合可能被其他程序占用或由系统保留（Win32 错误：{failedCode}）。原快捷键保持不变。";
                return false;
            }
        }

        errorMessage = string.Empty;
        return true;
    }

    private static void RestoreSlots(HotkeySlot[] slots, HotkeyGesture[] previousHotkeys, bool[] previousRegistered)
    {
        foreach (var slot in slots)
        {
            UnregisterSlot(slot);
        }

        for (var i = 0; i < slots.Length; i++)
        {
            slots[i].CurrentHotkey = previousHotkeys[i];
            if (previousRegistered[i])
            {
                TryRegisterSlot(slots[i], previousHotkeys[i]);
            }
        }
    }

    private static bool TryRegisterSlot(HotkeySlot slot, HotkeyGesture hotkey)
    {
        if (slot.RegisteredId != 0 && hotkey == slot.CurrentHotkey)
        {
            slot.LastErrorCode = 0;
            return true;
        }

        // Register the replacement first; a conflict must not disable the working shortcut.
        var candidateId = slot.RegisteredId == slot.PrimaryId ? slot.SecondaryId : slot.PrimaryId;
        if (!RegisterHotKey(IntPtr.Zero, candidateId, hotkey.Modifiers | ModNoRepeat, hotkey.VirtualKey))
        {
            slot.LastErrorCode = Marshal.GetLastWin32Error();
            return false;
        }

        if (slot.RegisteredId != 0)
        {
            UnregisterHotKey(IntPtr.Zero, slot.RegisteredId);
        }

        slot.RegisteredId = candidateId;
        slot.CurrentHotkey = hotkey;
        slot.LastErrorCode = 0;
        return true;
    }

    private static void UnregisterSlot(HotkeySlot slot)
    {
        if (slot.RegisteredId != 0)
        {
            UnregisterHotKey(IntPtr.Zero, slot.RegisteredId);
            slot.RegisteredId = 0;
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

    private sealed class HotkeySlot(HotkeyAction action, string label, int primaryId, int secondaryId, HotkeyGesture initialHotkey)
    {
        public HotkeyAction Action { get; } = action;
        public string Label { get; } = label;
        public int PrimaryId { get; } = primaryId;
        public int SecondaryId { get; } = secondaryId;
        public volatile int RegisteredId;
        public int LastErrorCode { get; set; }
        public HotkeyGesture CurrentHotkey { get; set; } = initialHotkey;
    }

    private sealed record ChangeRequest(HotkeyGesture SelectionHotkey, HotkeyGesture AskHotkey, HotkeyGesture ScreenshotHotkey)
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

public sealed class HotkeyPressedEventArgs(IntPtr foregroundWindow, uint triggerKey, HotkeyAction action) : EventArgs
{
    public IntPtr ForegroundWindow { get; } = foregroundWindow;
    public uint TriggerKey { get; } = triggerKey;
    public HotkeyAction Action { get; } = action;
}
