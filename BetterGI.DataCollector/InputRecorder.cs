using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BetterGI.DataCollector;

public enum HotkeyAction
{
    Toggle,
    Discard,
}

/// <summary>
/// 键鼠采集，全部跑在一个带消息循环的 STA 线程上：
/// - 键盘、鼠标按键和滚轮走低级钩子（WH_KEYBOARD_LL / WH_MOUSE_LL），能拿到"是否为程序注入"的标记；
/// - 视角转动走 RawInput 相对位移（与 BetterGI 的 RawInputMonitor 相同，注册到 HWND_MESSAGE 窗口并带 RIDEV_INPUTSINK），
///   按 MouseBucketMs 累加后入队。
/// 只有游戏窗口处于前台时才记录按下事件；抬起事件只补记已经记过按下的键，其他窗口里的输入一律不碰。
/// 会话绑定和解绑通过 SendMessage 在本线程内完成，所有状态只在本线程读写。
/// </summary>
public sealed class InputRecorder : IDisposable
{
    private const int WmAttach = NativeMethods.WM_APP + 1;
    private const int WmDetach = NativeMethods.WM_APP + 2;
    private const int WmQuit = NativeMethods.WM_APP + 3;
    private const int FlushTimerId = 1;
    private const int RawBufferSize = 256;

    private readonly CollectorConfig _config;
    private readonly long _bucketTicks;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _initialized = new();
    private readonly NativeMethods.LowLevelHookProc _keyboardProc;
    private readonly NativeMethods.LowLevelHookProc _mouseProc;
    private readonly bool[] _keyDown = new bool[256];
    private readonly bool[] _buttonDown = new bool[5];
    private readonly bool[] _hotkeyDown = new bool[256];

    private MessageWindow? _window;
    private nint _rawBuffer;
    private Exception? _initializationError;
    private nint _keyboardHook;
    private nint _mouseHook;

    // 以下字段只在输入线程访问
    private RecordingSession? _session;
    private nint _gameHandle;
    private (RecordingSession Session, nint GameHandle)? _pendingAttach;
    private long _bucketStart;
    private int _bucketDx;
    private int _bucketDy;
    private int _bucketCount;
    private bool _bucketInjected;

    public event Action<HotkeyAction>? HotkeyPressed;

    /// <summary>当前绑定的游戏窗口，只用于热键判断前台；没有会话时也要能响应开关热键</summary>
    public nint HotkeyWindow { get; set; }

    public InputRecorder(CollectorConfig config)
    {
        _config = config;
        _bucketTicks = Stopwatch.Frequency * config.MouseBucketMs / 1000;
        _keyboardProc = KeyboardHook;
        _mouseProc = MouseHook;
        _thread = new Thread(Run) { IsBackground = true, Name = "DataCollector Input" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start()
    {
        _thread.Start();
        if (!_initialized.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("键鼠采集线程初始化超时");
        }

        if (_initializationError != null)
        {
            throw new InvalidOperationException("键鼠采集初始化失败", _initializationError);
        }
    }

    public void Attach(RecordingSession session)
    {
        _pendingAttach = (session, session.Game.Handle);
        NativeMethods.SendMessage(_window!.Handle, WmAttach, 0, 0);
    }

    /// <summary>
    /// 解绑并把还没写出的鼠标位移入队，返回后再停止会话
    /// </summary>
    public void Detach()
    {
        NativeMethods.SendMessage(_window!.Handle, WmDetach, 0, 0);
    }

    public void Dispose()
    {
        if (_window != null && _thread.IsAlive)
        {
            NativeMethods.PostMessage(_window.Handle, WmQuit, 0, 0);
            _thread.Join(TimeSpan.FromSeconds(3));
        }

        _initialized.Dispose();
    }

    private void Run()
    {
        try
        {
            // 鼠标 RawInput 每秒可达上千条，复用同一块缓冲区
            _rawBuffer = Marshal.AllocHGlobal(RawBufferSize);
            _window = new MessageWindow(this);
            RegisterRawMouse(_window.Handle, NativeMethods.RIDEV_INPUTSINK);

            var module = NativeMethods.GetModuleHandle(null);
            _keyboardHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _keyboardProc, module, 0);
            if (_keyboardHook == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "安装键盘钩子失败");
            }

            _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, module, 0);
            if (_mouseHook == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "安装鼠标钩子失败");
            }

            NativeMethods.SetTimer(_window.Handle, FlushTimerId, 50, 0);
        }
        catch (Exception ex)
        {
            _initializationError = ex;
            Cleanup();
            _initialized.Set();
            return;
        }

        _initialized.Set();
        Application.Run();
        Cleanup();
    }

    private void Cleanup()
    {
        if (_keyboardHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }

        if (_mouseHook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }

        if (_window != null && _window.Handle != 0)
        {
            NativeMethods.KillTimer(_window.Handle, FlushTimerId);
            RegisterRawMouse(0, NativeMethods.RIDEV_REMOVE);
            _window.DestroyHandle();
        }

        if (_rawBuffer != 0)
        {
            Marshal.FreeHGlobal(_rawBuffer);
            _rawBuffer = 0;
        }
    }

    private static void RegisterRawMouse(nint target, uint flags)
    {
        var devices = new[]
        {
            new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = 0x01, // Generic Desktop
                usUsage = 0x02, // Mouse
                dwFlags = flags,
                hwndTarget = target,
            },
        };
        if (!NativeMethods.RegisterRawInputDevices(devices, 1, (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>())
            && flags != NativeMethods.RIDEV_REMOVE)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "注册 RawInput 鼠标失败");
        }
    }

    private bool GameIsForeground(nint gameHandle) => gameHandle != 0 && NativeMethods.GetForegroundWindow() == gameHandle;

    private double Ms(long ticks) => _session!.ElapsedMs(ticks);

    private static string F(double value) => RecordingSession.F(value);

    private nint KeyboardHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode < 0)
        {
            return NativeMethods.CallNextHookEx(0, nCode, wParam, lParam);
        }

        var now = Stopwatch.GetTimestamp();
        var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
        var message = (int)wParam;
        var isDown = message is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
        var vk = (int)(info.vkCode & 0xFF);
        var injected = (info.flags & NativeMethods.LLKHF_INJECTED) != 0;

        // 热键：只在游戏前台时响应，按下和抬起都不传给游戏，也不写进数据
        if (!injected && (vk == _config.ToggleVirtualKey || vk == _config.DiscardVirtualKey)
                      && (GameIsForeground(HotkeyWindow) || _hotkeyDown[vk]))
        {
            if (isDown && !_hotkeyDown[vk])
            {
                var action = vk == _config.ToggleVirtualKey ? HotkeyAction.Toggle : HotkeyAction.Discard;
                // 没在录制时丢弃键不起作用，也不提示
                var handled = action == HotkeyAction.Toggle || _session != null;
                if (action == HotkeyAction.Discard)
                {
                    _session?.MarkDiscard(now);
                }

                var handler = HotkeyPressed;
                if (handled && handler != null)
                {
                    Task.Run(() => handler(action));
                }
            }

            _hotkeyDown[vk] = isDown;
            return 1;
        }

        if (_session != null)
        {
            if (isDown)
            {
                // 长按产生的自动重复不记录
                if (!_keyDown[vk] && GameIsForeground(_gameHandle))
                {
                    _keyDown[vk] = true;
                    _session.PostInput($"{{\"t\":{F(Ms(now))},\"e\":\"kd\",\"vk\":{vk},\"sc\":{info.scanCode},\"inj\":{(injected ? 1 : 0)}}}");
                    NoteHuman(now, injected);
                }
            }
            else if (_keyDown[vk])
            {
                _keyDown[vk] = false;
                _session.PostInput($"{{\"t\":{F(Ms(now))},\"e\":\"ku\",\"vk\":{vk},\"sc\":{info.scanCode},\"inj\":{(injected ? 1 : 0)}}}");
                NoteHuman(now, injected);
            }
        }

        return NativeMethods.CallNextHookEx(0, nCode, wParam, lParam);
    }

    private nint MouseHook(int nCode, nint wParam, nint lParam)
    {
        if (nCode < 0 || _session == null)
        {
            return NativeMethods.CallNextHookEx(0, nCode, wParam, lParam);
        }

        var now = Stopwatch.GetTimestamp();
        var message = (int)wParam;
        var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
        var injected = (info.flags & NativeMethods.LLMHF_INJECTED) != 0 ? 1 : 0;

        switch (message)
        {
            case NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_MOUSEHWHEEL:
                if (GameIsForeground(_gameHandle))
                {
                    var delta = (short)(info.mouseData >> 16);
                    var horizontal = message == NativeMethods.WM_MOUSEHWHEEL ? 1 : 0;
                    _session.PostInput($"{{\"t\":{F(Ms(now))},\"e\":\"wh\",\"d\":{delta},\"h\":{horizontal},\"inj\":{injected}}}");
                    NoteHuman(now, injected != 0);
                }

                break;

            default:
                var (button, isDown) = message switch
                {
                    NativeMethods.WM_LBUTTONDOWN => (0, true),
                    NativeMethods.WM_LBUTTONUP => (0, false),
                    NativeMethods.WM_RBUTTONDOWN => (1, true),
                    NativeMethods.WM_RBUTTONUP => (1, false),
                    NativeMethods.WM_MBUTTONDOWN => (2, true),
                    NativeMethods.WM_MBUTTONUP => (2, false),
                    NativeMethods.WM_XBUTTONDOWN => ((info.mouseData >> 16) == 1 ? 3 : 4, true),
                    NativeMethods.WM_XBUTTONUP => ((info.mouseData >> 16) == 1 ? 3 : 4, false),
                    _ => (-1, false),
                };
                if (button < 0)
                {
                    // WM_MOUSEMOVE：绝对坐标在游戏主界面里会被回中，视角转动以 RawInput 为准
                    break;
                }

                if (isDown ? !_buttonDown[button] && GameIsForeground(_gameHandle) : _buttonDown[button])
                {
                    _buttonDown[button] = isDown;
                    var name = ButtonNames[button];
                    _session.PostInput($"{{\"t\":{F(Ms(now))},\"e\":\"{(isDown ? "md" : "mu")}\",\"b\":\"{name}\",\"x\":{info.pt.X},\"y\":{info.pt.Y},\"inj\":{injected}}}");
                    NoteHuman(now, injected != 0);
                }

                break;
        }

        return NativeMethods.CallNextHookEx(0, nCode, wParam, lParam);
    }

    private static readonly string[] ButtonNames = ["L", "R", "M", "X1", "X2"];

    private void OnRawInput(nint lParam)
    {
        if (_session == null)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
        uint size = 0;
        if (NativeMethods.GetRawInputData(lParam, NativeMethods.RID_INPUT, 0, ref size, headerSize) == uint.MaxValue
            || size == 0 || size > RawBufferSize)
        {
            return;
        }

        if (NativeMethods.GetRawInputData(lParam, NativeMethods.RID_INPUT, _rawBuffer, ref size, headerSize) == uint.MaxValue)
        {
            return;
        }

        var header = Marshal.PtrToStructure<NativeMethods.RAWINPUTHEADER>(_rawBuffer);
        if (header.dwType != NativeMethods.RIM_TYPEMOUSE)
        {
            return;
        }

        var mouse = Marshal.PtrToStructure<NativeMethods.RAWMOUSE>(_rawBuffer + (int)headerSize);
        if ((mouse.usFlags & NativeMethods.MOUSE_MOVE_ABSOLUTE) != 0 || (mouse.lLastX == 0 && mouse.lLastY == 0))
        {
            // 绝对坐标设备（远程桌面、数位板）和只有按键的报告不计入视角位移
            return;
        }

        // SendInput 注入的鼠标移动没有设备句柄
        var injected = header.hDevice == 0;
        if (!GameIsForeground(_gameHandle))
        {
            FlushBucket();
            return;
        }

        if (_bucketCount > 0 && (now - _bucketStart >= _bucketTicks || injected != _bucketInjected))
        {
            FlushBucket();
        }

        if (_bucketCount == 0)
        {
            _bucketStart = now;
            _bucketInjected = injected;
        }

        _bucketDx += mouse.lLastX;
        _bucketDy += mouse.lLastY;
        _bucketCount++;
        NoteHuman(now, injected);
    }

    /// <summary>
    /// 真人（非注入）输入时更新会话的"最近输入"时刻，空闲暂停据此恢复
    /// </summary>
    /// <param name="now">输入时刻（Stopwatch 计数）</param>
    /// <param name="injected">是否为程序注入</param>
    private void NoteHuman(long now, bool injected)
    {
        if (!injected)
        {
            _session?.NoteHumanInput(now);
        }
    }

    /// <summary>
    /// 写出当前累加的鼠标位移，时间记为这一组第一次移动的时刻
    /// </summary>
    private void FlushBucket()
    {
        if (_bucketCount == 0 || _session == null)
        {
            _bucketCount = 0;
            return;
        }

        _session.PostInput($"{{\"t\":{F(Ms(_bucketStart))},\"e\":\"mv\",\"dx\":{_bucketDx},\"dy\":{_bucketDy},\"n\":{_bucketCount},\"inj\":{(_bucketInjected ? 1 : 0)}}}");
        _bucketDx = 0;
        _bucketDy = 0;
        _bucketCount = 0;
    }

    private void OnTimer()
    {
        if (_bucketCount > 0 && Stopwatch.GetTimestamp() - _bucketStart >= _bucketTicks)
        {
            FlushBucket();
        }
    }

    private void OnAttach()
    {
        if (_pendingAttach is not { } pending)
        {
            return;
        }

        _pendingAttach = null;
        FlushBucket();
        _session = pending.Session;
        _gameHandle = pending.GameHandle;
        Array.Clear(_keyDown);
        Array.Clear(_buttonDown);
    }

    private void OnDetach()
    {
        FlushBucket();
        _session = null;
        _gameHandle = 0;
    }

    /// <summary>
    /// 只收消息的隐藏窗口：接收 WM_INPUT、定时器和线程内命令
    /// </summary>
    private sealed class MessageWindow : NativeWindow
    {
        private readonly InputRecorder _owner;

        public MessageWindow(InputRecorder owner)
        {
            _owner = owner;
            CreateHandle(new CreateParams
            {
                Caption = "BetterGI.DataCollector.Input",
                Parent = new nint(-3), // HWND_MESSAGE
            });
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case NativeMethods.WM_INPUT:
                    _owner.OnRawInput(m.LParam);
                    break;
                case NativeMethods.WM_TIMER when m.WParam == FlushTimerId:
                    _owner.OnTimer();
                    return;
                case WmAttach:
                    _owner.OnAttach();
                    return;
                case WmDetach:
                    _owner.OnDetach();
                    return;
                case WmQuit:
                    Application.ExitThread();
                    return;
            }

            // WM_INPUT 也要交给默认窗口过程做清理
            base.WndProc(ref m);
        }
    }
}
