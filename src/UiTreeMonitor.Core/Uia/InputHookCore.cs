// 低级输入钩子：全局捕获鼠标左键/右键点击与键盘按键（录制"动作"用）
// 机制：WH_MOUSE_LL / WH_KEYBOARD_LL 低级钩子（SetWindowsHookEx），
//   钩子线程必须常驻并泵消息（GetMessage 循环），否则钩子被系统摘除；
//   回调内只做轻量组装+转发（低级钩子超时 ~300ms），UIA 元素解析留给订阅方在 UI 线程做。
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace UiTreeMonitor.Core.Uia;

/// <summary>捕获的输入动作类型。</summary>
public enum InputActionKind
{
    MouseLeftClick,
    MouseRightClick,
    MouseDoubleClick,   // 双击（时间窗+距离窗判定；录制=单击+双击两条，与系统真实下发顺序一致）
    MouseLeftDrag,      // 长按拖动（按下→移动→抬起，位移超过阈值）
    MouseRightDrag,
    MouseWheel,         // 滚轮滚动（Delta=±120 的倍数；Horizontal=true 为横向滚轮）
    KeyDown,
    MouseLeftDown,      // 仅"按下"瞬间的预热通知（不产生录制步骤）：弹出菜单/页内弹层在"抬起"
                        // 时就被目标关闭，等 Up 回调再去解析元素必然拿不到（Chromium 实测）
    MouseRightDown,     // 仅"按下"瞬间的预热通知（不产生录制步骤）：右键的上下文菜单在"抬起"后才弹出，
                        // pixels 锚定须取按下时刻的窗口身份（Up 时刻 WindowAtPoint 会命中瞬态浮层，项3）
}

/// <summary>一次输入动作（钩子线程产出；元素信息由订阅方另行解析）。</summary>
public sealed record InputActionRecord(
    DateTime Timestamp,
    InputActionKind Kind,
    int X, int Y,          // 鼠标动作起点（点击点 / 拖动按下点）
    int EndX, int EndY,    // 拖动终点（仅 Drag 类有效）
    uint VkCode,           // 键盘虚拟键码（VK_*）
    bool Ctrl, bool Shift, bool Alt,
    IntPtr Hwnd = default, // 鼠标动作时刻的目标顶层窗口句柄（钩子线程 WindowFromPoint 本地快照，微秒级）；
                           // 用于事后校验 FromPoint 结果是否被"点击销毁弹窗→坐标落到其后窗口"竞态污染
    int Delta = 0,         // 滚轮增量（仅 MouseWheel：±120 的倍数，正值=向上/向右）
    bool Horizontal = false); // 滚轮方向（仅 MouseWheel：true=WM_MOUSEHWHEEL 横向）

/// <summary>录制捕获选项（设置持久化，MainWindow 注入到 RecordingPanel）。
/// Mode: "uia"=UIA 语义事件模式（默认，可回放 Invoke/SetValue/Select 等）；"input"=鼠标键盘动作模式（坐标+左右键/拖动/按键）。</summary>
public sealed record CaptureOptions(
    string Mode = "uia",
    bool MouseLeft = true,
    bool MouseRight = true,
    bool Keyboard = true,
    bool MouseDouble = true,   // 双击判定（仅 input 模式生效：UIA 语义模式无"双击"语义，保持两次独立语义点击）
    bool MouseWheel = true)    // 滚轮捕获（仅 input 模式生效：UIA 语义模式无滚轮等价语义）
{
    public bool IsUiaMode => !string.Equals(Mode, "input", StringComparison.OrdinalIgnoreCase);
    public const string ModeUia = "uia";
    public const string ModeInput = "input";
}

/// <summary>
/// 全局低级输入钩子：捕获鼠标左键/右键点击与键盘按键。
/// 回调在专用钩子线程触发（非 UI 线程），订阅方需自行 Dispatcher 切换。
/// </summary>
public sealed class InputHookCore : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MOUSEWHEEL = 0x020A;      // 垂直滚轮（mouseData 高 16 位=delta）
    private const uint WM_MOUSEHWHEEL = 0x020E;     // 横向滚轮
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const int SM_CXDOUBLECLK = 36;          // 系统双击判定矩形宽（第二击须落在第一击为中心的该矩形内）
    private const int SM_CYDOUBLECLK = 37;          // 系统双击判定矩形高
    private const uint VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;      // 修饰键
    private const uint VK_LWIN = 0x5B, VK_RWIN = 0x5C;                          // Win 键
    private const int RepeatSuppressMs = 300;                                   // 自动重复去重窗口
    private const int DragThresholdPx = 5;                                      // 按下→抬起位移超过该值判定为拖动

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public POINT pt;
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);

    // ★ 委托必须以字段持有：SetWindowsHookEx 后委托被 GC 回收 → 回调失效/崩溃
    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook, _keyboardHook;
    private volatile bool _running;
    private int _captured;                       // 诊断计数（Stop 时输出）
    private uint _lastVk;                        // 键盘自动重复去重（钩子线程单线程访问）
    private long _lastVkTick;
    private bool _downValid;                     // 鼠标按下暂存（钩子线程单线程访问）：抬起时判定点击/拖动
    private int _downX, _downY;
    private bool _downRight;
    private long _lastLeftTick;                  // 上一次左键按下时刻（双击判定用；TickCount64 毫秒）
    private int _lastLeftX, _lastLeftY;
    private bool _suppressClick;                 // 双击的第二次按下：抬起时不再产出单击记录（系统语义=第二次 down 才是 DBLCLK）
    private readonly int _doubleClickMs;         // 系统双击时间窗（GetDoubleClickTime，默认 500）
    private readonly int _dblHalfWidthPx;        // 双击距离窗半宽（SM_CXDOUBLECLK/2）
    private readonly int _dblHalfHeightPx;       // 双击距离窗半高（SM_CYDOUBLECLK/2）

    /// <summary>捕获开关（按设置生效；钩子常驻期间修改即时生效）。
    /// 双击/滚轮仅输入（坐标）模式有意义——UIA 语义模式无对应可回放语义（RecordingPanel 按模式关闭）。</summary>
    public bool CaptureMouseLeft { get; set; } = true;
    public bool CaptureMouseRight { get; set; } = true;
    public bool CaptureKeyboard { get; set; } = true;
    public bool CaptureMouseDouble { get; set; } = true;
    public bool CaptureWheel { get; set; } = true;

    /// <summary>捕获到输入动作（钩子线程回调，订阅方自行切线程）。</summary>
    public event Action<InputActionRecord>? ActionCaptured;

    public InputHookCore()
    {
        _mouseProc = MouseProc;
        _keyboardProc = KeyboardProc;
        // 双击判定阈值启动时读一次系统值（用户改系统双击设置需重启钩子才生效——够用）
        _doubleClickMs = (int)GetDoubleClickTime();
        _dblHalfWidthPx = Math.Max(1, GetSystemMetrics(SM_CXDOUBLECLK) / 2);
        _dblHalfHeightPx = Math.Max(1, GetSystemMetrics(SM_CYDOUBLECLK) / 2);
    }

    public void Start()
    {
        if (_thread is not null) return;
        _running = true;
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, GetModuleHandle(null), 0);
            ready.Set();
            AppLog.Write("RECORD", $"InputHook started (mouse={_mouseHook != IntPtr.Zero}, keyboard={_keyboardHook != IntPtr.Zero}, tid={_threadId}, left={CaptureMouseLeft}, right={CaptureMouseRight}, keys={CaptureKeyboard}, dbl={CaptureMouseDouble}, wheel={CaptureWheel}, dblWindow={_doubleClickMs}ms/{_dblHalfWidthPx}x{_dblHalfHeightPx}px)");
            // 消息泵：低级钩子要求安装线程持续取消息，退出靠 PostThreadMessage(WM_QUIT)
            while (_running && GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
        })
        { IsBackground = true, Name = "InputHook" };
        _thread.Start();
        ready.Wait(2000);
    }

    public void Stop()
    {
        if (_thread is null) return;
        _running = false;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
        _thread = null;
        AppLog.Write("RECORD", $"InputHook stopped (captured={_captured})");
    }

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (uint)wParam.ToInt64();
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            // 按下暂存、抬起判定：位移 ≤ 阈值 = 点击；> 阈值 = 长按拖动（起点+终点）
            switch (msg)
            {
                case WM_LBUTTONDOWN when CaptureMouseLeft:
                    // ★ 双击判定（系统同款规则）：与上一次左键按下在时间窗+距离窗内 → 本次按下即 DBLCLK。
                    //   WH_MOUSE_LL 只见原始 down/up 对（WM_LBUTTONDBLCLK 由目标窗口合成，钩子不可见），必须自判。
                    //   录制语义=第一次单击 + 双击两条记录（与系统真实下发顺序一致）；双击的第二次抬起不再产出单击。
                    var nowTick = Environment.TickCount64;
                    if (CaptureMouseDouble && IsDoubleClick(nowTick, m.pt.X, m.pt.Y, _lastLeftTick, _lastLeftX, _lastLeftY,
                            _doubleClickMs, _dblHalfWidthPx, _dblHalfHeightPx))
                    {
                        _suppressClick = true;
                        _lastLeftTick = 0; // 第三击重新起算（两次快速的双击=4 次按下，不串窗）
                        IntPtr dblHwnd = IntPtr.Zero;
                        try { dblHwnd = WindowFromPoint(new POINT { X = m.pt.X, Y = m.pt.Y }); } catch { /* 极端情况无句柄照常记录 */ }
                        Raise(new InputActionRecord(
                            DateTime.Now, InputActionKind.MouseDoubleClick, m.pt.X, m.pt.Y, m.pt.X, m.pt.Y,
                            0, false, false, false, dblHwnd));
                    }
                    else
                    {
                        _suppressClick = false;
                    }
                    _lastLeftTick = nowTick; _lastLeftX = m.pt.X; _lastLeftY = m.pt.Y;
                    _downValid = true; _downRight = false; _downX = m.pt.X; _downY = m.pt.Y;
                    // ★ 同时发一条"按下"预热通知：屏幕上此刻的元素（弹出菜单项、弹层按钮）一定还在，
                    //   订阅方可以趁这一刻先抓元素/定位 spec。抬起时目标往往已经把菜单关掉了。
                    try
                    {
                        Raise(new InputActionRecord(
                            DateTime.Now, InputActionKind.MouseLeftDown, m.pt.X, m.pt.Y, m.pt.X, m.pt.Y,
                            0, false, false, false, WindowFromPoint(new POINT { X = m.pt.X, Y = m.pt.Y })));
                    }
                    catch { /* 预热失败不影响正式录制 */ }
                    break;
                case WM_RBUTTONDOWN when CaptureMouseRight:
                    _downValid = true; _downRight = true; _downX = m.pt.X; _downY = m.pt.Y;
                    // ★ 右键同款"按下"预热：上下文菜单由目标在 Up 处理后才创建，按下时刻屏幕上
                    //   还是原样——订阅方此刻抓窗口身份，锚到的必然是持久窗（项3）
                    try
                    {
                        Raise(new InputActionRecord(
                            DateTime.Now, InputActionKind.MouseRightDown, m.pt.X, m.pt.Y, m.pt.X, m.pt.Y,
                            0, false, false, false, WindowFromPoint(new POINT { X = m.pt.X, Y = m.pt.Y })));
                    }
                    catch { /* 预热失败不影响正式录制 */ }
                    break;
                case WM_LBUTTONUP when _downValid && !_downRight:
                case WM_RBUTTONUP when _downValid && _downRight:
                    RaiseMouseAction(m.pt.X, m.pt.Y);
                    break;
                case WM_MOUSEWHEEL when CaptureWheel:
                case WM_MOUSEHWHEEL when CaptureWheel:
                {
                    // delta = mouseData 高 16 位（有符号，±120 的倍数）；正值=向上/向右
                    var delta = (short)(m.mouseData >> 16);
                    IntPtr wheelHwnd = IntPtr.Zero;
                    try { wheelHwnd = WindowFromPoint(new POINT { X = m.pt.X, Y = m.pt.Y }); } catch { /* 极端情况无句柄照常记录 */ }
                    Raise(new InputActionRecord(
                        DateTime.Now, InputActionKind.MouseWheel, m.pt.X, m.pt.Y, m.pt.X, m.pt.Y,
                        0, false, false, false, wheelHwnd, delta, msg == WM_MOUSEHWHEEL));
                    break;
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <summary>按下→抬起完成：按位移判定点击或拖动并产出记录。
    /// ★ WM_LBUTTONUP 时刻（目标进程尚未处理点击）立即 WindowFromPoint 快照顶层窗口句柄：
    ///   本地 user32 调用微秒级不违反钩子时限；此后目标处理点击（如 accept() 销毁弹窗），
    ///   订阅方晚到的 FromPoint 可能落到其后窗口——以该快照为准校验。</summary>
    private void RaiseMouseAction(int upX, int upY)
    {
        _downValid = false;
        // ★ 双击的第二次抬起：不产出单击记录（双击已在第二次按下时产出一条 MouseDoubleClick——
        //   与系统下发顺序一致：WM_LBUTTON_UP → WM_LBUTTONDBLCLK）
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }
        var dx = upX - _downX;
        var dy = upY - _downY;
        var isDrag = dx * dx + dy * dy >= DragThresholdPx * DragThresholdPx;
        var kind = (_downRight, isDrag) switch
        {
            (false, false) => InputActionKind.MouseLeftClick,
            (false, true) => InputActionKind.MouseLeftDrag,
            (true, false) => InputActionKind.MouseRightClick,
            (true, true) => InputActionKind.MouseRightDrag,
        };
        IntPtr hwnd = IntPtr.Zero;
        try { hwnd = WindowFromPoint(new POINT { X = _downX, Y = _downY }); } catch { /* 极端情况无句柄照常记录 */ }
        Raise(new InputActionRecord(
            DateTime.Now, kind, _downX, _downY, upX, upY, 0, false, false, false, hwnd));
    }

    /// <summary>双击判定（纯函数，便于单测）：lastTick=0（无上一次按下）不判双击；
    /// 时间窗=系统双击时间（毫秒）；距离窗=以第一击为中心的 SM_CXDOUBLECLK/SM_CYDOUBLECLK 矩形（半宽/半高）。
    /// ★ WH_MOUSE_LL 只见原始 down/up 对，WM_LBUTTONDBLCLK 由目标窗口合成、钩子不可见——必须自判。</summary>
    public static bool IsDoubleClick(long nowTick, int x, int y, long lastTick, int lastX, int lastY,
        int maxIntervalMs, int maxHalfWidthPx, int maxHalfHeightPx)
        => lastTick > 0
           && nowTick >= lastTick
           && nowTick - lastTick <= maxIntervalMs
           && Math.Abs(x - lastX) <= maxHalfWidthPx
           && Math.Abs(y - lastY) <= maxHalfHeightPx;

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && CaptureKeyboard)
        {
            var msg = (uint)wParam.ToInt64();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                var vk = k.vkCode;

                // 修饰键不单独记录（仅作为组合前缀出现在下一个键），Win 键同理过滤
                if (vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN)
                    return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);

                // 自动重复去重：按住不放时系统连发 KeyDown（~30ms 间隔）
                var now = Environment.TickCount64;
                if (vk == _lastVk && now - _lastVkTick < RepeatSuppressMs)
                    return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                _lastVk = vk;
                _lastVkTick = now;

                Raise(new InputActionRecord(
                    DateTime.Now, InputActionKind.KeyDown, 0, 0, 0, 0, vk,
                    GetAsyncKeyState((int)VK_CONTROL) < 0,
                    GetAsyncKeyState((int)VK_SHIFT) < 0,
                    GetAsyncKeyState((int)VK_MENU) < 0));
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void Raise(InputActionRecord r)
    {
        _captured++;
        try { ActionCaptured?.Invoke(r); }
        catch { /* 订阅方异常绝不影响钩子链 */ }
    }

    public void Dispose() => Stop();
}
