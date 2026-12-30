// pixels 路线执行（spec-v3-双路线契约方案 §3.3；窗口身份 2026-12-22 二次拍板：sig[0] 认窗）：
//   sig[0] 窗口身份 + 录制时 rect 尺寸校验（±5%）+ 前台化 + 落点遮挡预检 + 相对坐标换算物理点击。
// 认窗 = list_windows 全量枚举（机械动作拿句柄）→ UIA 读窗口元素 → WindowIdentityPassed(sig[0]) 把关
// ——与 structure 路线同一套窗口层判据（path[0] 的普通一层 + 方案A标题豁免），标题/pid/proc
// 一概不参与身份，标题只留展示与日志与排序线索。其余链路仍纯 Win32：GetWindowRect 校尺寸、SendInput 真点击
// ——UIA 贫瘠窗口的顶层窗仍有默认 HWND 代理（Name=窗口文字、ControlType=Window），能录能跑。
// fail-closed 与 structure 完全一致：任一层不过=显式失败+原因+错误码，绝不静默点下去。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UiTreeMonitor.Core.Models;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>pixels 路线的纯逻辑判定（无 Win32/COM 依赖，可单测）。</summary>
public static class PixelRouteChecks
{
    /// <summary>窗口尺寸偏差容差（±5%，2026-12-22 拍板从 10% 收紧）：窗口正常微调放行，DPI/分辨率变化显式失败。</summary>
    public const double SizeTolerance = 0.05;

    /// <summary>pixels spec 结构校验（回放前置门）：null=合法；否则错误说明（提示重录）。</summary>
    public static string? ValidateSpec(SpecFields f)
    {
        if (f.Version != "v3") return $"spec 格式过期（{f.Version}，仅支持 spec:v3），请重新录制该任务";
        if (f.Route != Routes.Pixels) return $"route={f.Route} 不是 pixels 路线（路线错置），请重新录制该步";
        if (f.Sig is not { Length: > 0 } || string.IsNullOrEmpty(f.Sig[0]))
            return "pixels spec 缺 sig（窗口身份 sig[0]；2026-12-22 拍板：认窗 = sig[0]，标题不参与身份），请重新录制该步";
        if (!f.HasWinRect) return "pixels spec 缺 winrect（录制时窗口矩形），请重新录制该步";
        if (!f.HasAt) return "pixels spec 缺 at（窗口相对动作点），请重新录制该步";
        return null;
    }

    /// <summary>尺寸偏差校验（位置不校验——窗口挪动合法，动作点按相对坐标换算）。</summary>
    public static (bool Ok, string Message) CheckWindowSize(
        int recW, int recH, int curW, int curH, double tol = SizeTolerance)
    {
        if (recW <= 0 || recH <= 0 || curW <= 0 || curH <= 0)
            return (false, $"窗口尺寸非法（录制 {recW}x{recH}，当前 {curW}x{curH}）");
        var dw = Math.Abs(curW - recW) / (double)recW;
        var dh = Math.Abs(curH - recH) / (double)recH;
        if (dw > tol || dh > tol)
            return (false, $"窗口尺寸偏差超 {tol:P0}（录制 {recW}x{recH}，当前 {curW}x{curH}；宽 {dw:P1}、高 {dh:P1}）——分辨率/DPI 变化请重新录制该步");
        return (true, $"尺寸相符（录制 {recW}x{recH}，当前 {curW}x{curH}）");
    }

    /// <summary>候选窗判定（20261230 二次拍板：定位失败不再拒跑——找不到/多候选由回放端
    /// 降级为录制时绝对坐标盲点，见 ShouldDegradeToBlind；这里只产出错误码供降级决策）。
    /// label = sig[0] 身份串（报错展示用）。返回错误码（null=唯一命中）+ 给用户的说明。</summary>
    public static (string? ErrorCode, string Message) CheckCandidates(int count, string label)
    {
        if (count <= 0)
            return ("window_not_found", $"[window_not_found] 找不到身份相符的窗口（sig[0]={label}）");
        if (count > 1)
            return ("window_ambiguous", $"[window_ambiguous] 身份相符的窗口有 {count} 个（sig[0]={label}，多开或同款窗）——按录制时坐标盲点降级");
        return (null, "唯一窗口命中");
    }

    /// <summary>窗口定位失败（找不到/多候选）→ 降级为录制时绝对坐标盲点（20261230 拍板
    /// "宁盲点不拒跑"延伸到回放端：像素步本质是"点这个位置"，窗口锚只为让位置跟随窗口；
    /// 锚失效时退回录制位置并记账）。尺寸偏差/最小化/遮挡不降级——那些说明环境根本变了
    /// 或目标已锁定但被盖住，盲点大概率点错对象，仍 fail-closed。</summary>
    public static bool ShouldDegradeToBlind(string? errorCode) =>
        errorCode is "window_not_found" or "window_ambiguous";

    /// <summary>降级盲点坐标 = 录制时窗口左上角 + 录制时相对偏移（屏幕绝对坐标）。</summary>
    public static (int X, int Y) RecordedAbsPoint(SpecFields f) => (f.WinLeft + f.AtX, f.WinTop + f.AtY);

    /// <summary>动作点 → 当前屏幕物理坐标（相对偏移 = 录制时动作点距窗口左上角的像素距离；
    /// 窗口挪动合法因此左上角取**当前**值；尺寸偏差已由 CheckWindowSize 挡住大面积布局漂移）。</summary>
    public static int PhysicalX(SpecFields f, int curLeft) => curLeft + f.AtX;
    public static int PhysicalY(SpecFields f, int curTop) => curTop + f.AtY;
}

/// <summary>pixels 触发器纯逻辑（spec-v3-双路线契约方案 §3.5 阶段④）：
/// 帧差基线比较 + 去抖状态机 + 邻域矩形换算。无 Win32/COM 依赖，可单测。
/// 拍板（2026-12-19）：帧差指纹判断不通过/不可判一律只降 warning 记账，不判 fail——
/// 漏报=少触发一次采集、误报=多触发一次，都只是触发时机问题，绝不产生失败状态。</summary>
public static class PixelTriggerChecks
{
    /// <summary>单通道容差：每通道差 ≤ 此值视为未变（压缩噪点/轻微渲染抖动）。</summary>
    public const int ChannelTolerance = 8;

    /// <summary>光标噪音地板（像素数）：变化像素数低于它按"未变化"记——
    /// 鼠标光标划过邻域约 20-40 像素，低于地板的变化视为光标噪音（uamcp 同款思路）。</summary>
    public const int NoiseFloorPixels = 48;

    /// <summary>动作点邻域半径（像素）：默认监控 64x64 区域（动作点 ±32）。</summary>
    public const int NeighborhoodRadius = 32;

    /// <summary>两帧 BGRA 像素比较（同尺寸）：返回 (可判, 变化像素占比, 不可判原因/噪音地板说明)。
    /// 不可判（基线缺失/长度不一致）→ Ok=false，调用方按拍板只记 warning 不判 fail。</summary>
    public static (bool Ok, double Ratio, string? Note) ChangedRatio(byte[]? baseline, byte[]? current)
    {
        if (baseline is null || current is null || baseline.Length == 0)
            return (false, 0, "基线帧缺失（尚未采到可用的基线画面）");
        if (baseline.Length != current.Length)
            return (false, 0, $"两帧长度不一致（基线 {baseline.Length}B，当前 {current.Length}B），窗口尺寸在等待期间变了？");
        var total = baseline.Length / 4;
        if (total == 0) return (false, 0, "空帧");
        int changed = 0;
        for (var i = 0; i < baseline.Length; i += 4)
        {
            if (Math.Abs(baseline[i] - current[i]) > ChannelTolerance
                || Math.Abs(baseline[i + 1] - current[i + 1]) > ChannelTolerance
                || Math.Abs(baseline[i + 2] - current[i + 2]) > ChannelTolerance)
                changed++;
        }
        if (changed < NoiseFloorPixels)
            return (true, 0, $"变化 {changed} 像素 < 噪音地板 {NoiseFloorPixels}（光标划过级噪声，按未变化记）");
        return (true, changed / (double)total, null);
    }

    /// <summary>动作点邻域矩形（窗内坐标，动作点 ± 半径裁到窗内；微型窗=整个窗口）。</summary>
    public static (int X, int Y, int Width, int Height) NeighborhoodRect(
        int winWidth, int winHeight, int atX, int atY, int radius = NeighborhoodRadius)
    {
        var x = Math.Max(0, atX - radius);
        var y = Math.Max(0, atY - radius);
        var w = Math.Min(winWidth, atX + radius) - x;
        var h = Math.Min(winHeight, atY + radius) - y;
        return (x, y, Math.Max(1, w), Math.Max(1, h));
    }

    /// <summary>去抖状态机（§3.5：连续 N 次采样均超阈才算触发；默认 N=2）。
    /// 阈下采样清零计数；触发后清零（同一基线上再次触发需重新连续超阈）。</summary>
    public sealed class DebounceCounter
    {
        private readonly int _required;
        private int _streak;

        public DebounceCounter(int required) => _required = Math.Max(1, required);

        /// <summary>当前连续超阈计数（日志展示"去抖 N/M"用；触发后清零）。</summary>
        public int Streak => _streak;

        /// <summary>喂入一次采样结果（是否超阈）；返回 true=去抖命中（该触发了）。</summary>
        public bool Feed(bool overThreshold)
        {
            _streak = overThreshold ? _streak + 1 : 0;
            if (_streak >= _required)
            {
                _streak = 0;
                return true;
            }
            return false;
        }
    }
}

/// <summary>Win32 窗口查询（pixels 锚点专用：标题找窗 / 点所在窗 / 矩形 / 前台化 / 落点遮挡）。</summary>
public static class PixelRouteWin32
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private const uint GaRoot = 2;
    private const int SwRestore = 9;

    /// <summary>枚举可见顶层窗口并按 sig[0] 过滤（2026-12-22 拍板：pixels 认窗与 structure 同规则）。
    /// ★ 匹配分两级（20261230 修复 pixels 唯一性回归）：①精确匹配（type+autoId+name 哈希全等）——
    ///   pixels 步只有窗口层一层身份、没有下层元素提供唯一性，标题哈希是唯一区分段，必须先走全等；
    ///   ②精确无命中（标题真变了）才走方案A降级（仅 type/autoId 锚放行+记账），降级命中再用
    ///   titleClue（spec 录制标题字符串）收窄。20261229 曾把本函数判据整体切到 WindowIdentityPassed——
    ///   所有顶层窗口 type/autoId 全一样（Window/空），标题一降级 N 个窗全"相符"→ pixels 步必
    ///   window_ambiguous（实测 53 候选）。降级命中仍交给调用方（20261230 二次拍板：定位失败
    ///   不拒跑，按录制坐标盲点降级，见 PixelRouteChecks.ShouldDegradeToBlind）。</summary>
    public static List<IntPtr> FindTopWindowsBySig(string sig0, string? titleClue = null, Action<string>? log = null)
    {
        if (string.IsNullOrEmpty(sig0) || sig0 == "-") return new List<IntPtr>();
        var uia = SpecResolver.CreateUia();
        if (uia is null) return new List<IntPtr>();

        var strict = new List<IntPtr>();                 // 全等命中（含标题哈希）
        var degraded = new List<(IntPtr H, string? Note)>(); // 方案A降级命中（标题已变）
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            try
            {
                var layer = SpecResolver.ReadWindowLayer(uia, h);
                if (PathIdentity.IdentityPassed(sig0, layer)) strict.Add(h);
                else if (PathIdentity.WindowIdentityPassed(sig0, layer) is { Passed: true } r)
                    degraded.Add((h, r.Note));
            }
            catch { /* 单窗失败继续枚举 */ }
            return true;
        }, IntPtr.Zero);

        if (strict.Count > 0) return strict;

        if (degraded.Count > 0)
        {
            // 方案A记账：标题失配被放行（放行≠可用，多命中仍会被调用方拒）
            log?.Invoke($"PixelRoute: sig[0] 无标题哈希全等窗口，方案A降级放行——{degraded[0].Note}");
            if (degraded.Count > 1 && !string.IsNullOrEmpty(titleClue))
            {
                var byTitle = degraded.Where(d => GetTitle(d.H) == titleClue).Select(d => d.H).ToList();
                if (byTitle.Count > 0)
                {
                    log?.Invoke($"PixelRoute: 降级命中 {degraded.Count} 个 → 按录制标题「{titleClue}」收窄到 {byTitle.Count} 个");
                    return byTitle;
                }
            }
        }
        return degraded.Select(d => d.H).ToList();
    }

    /// <summary>窗口标题（读不到=空串）。</summary>
    public static string GetTitle(IntPtr hwnd)
    {
        var sb = new StringBuilder(512);
        return GetWindowText(hwnd, sb, 512) > 0 ? sb.ToString() : "";
    }

    /// <summary>窗口矩形（left, top, width, height）。</summary>
    public static (bool Ok, int Left, int Top, int Width, int Height) GetRect(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return (false, 0, 0, 0, 0);
        return (true, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    /// <summary>屏幕坐标所在的根窗口（遮挡校验用：命中根 ≠ 目标根 = 落点被别的窗口盖住）。</summary>
    public static IntPtr RootWindowAtPoint(int x, int y)
    {
        var hit = WindowFromPoint(new POINT { X = x, Y = y });
        return hit == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hit, GaRoot);
    }

    /// <summary>某屏幕坐标所属的顶层窗口信息（录制端构建 pixels spec 用）。</summary>
    public static (IntPtr Hwnd, string Title, int Left, int Top, int Width, int Height) WindowAtPoint(int x, int y)
    {
        var root = RootWindowAtPoint(x, y);
        if (root == IntPtr.Zero) return default;
        var (ok, l, t, w, h) = GetRect(root);
        return ok ? (root, GetTitle(root), l, t, w, h) : default;
    }

    /// <summary>当前鼠标屏幕坐标（pixels 触发器"取鼠标落点"用）。</summary>
    public static (int X, int Y) CursorPosition()
    {
        if (GetCursorPos(out var p)) return (p.X, p.Y);
        return (0, 0);
    }

    /// <summary>把目标窗提到前台（拍板采纳的动作前置步骤）：最小化先恢复 → SetForegroundWindow →
    /// 被系统前台锁定时走 AttachThreadInput 绕行。返回最终是否真拿到前台。</summary>
    public static bool TryBringToFront(IntPtr hwnd)
    {
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            if (GetForegroundWindow() == hwnd) return true;
            SetForegroundWindow(hwnd);
            if (GetForegroundWindow() == hwnd) return true;

            // 前台锁定绕行（Windows 限制后台进程抢前台）：把前台窗口的线程输入队列
            // 短暂挂到当前线程，使当前线程"有资格"设置前台。
            var fg = GetForegroundWindow();
            var fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
            var myThread = GetCurrentThreadId();
            var targetThread = GetWindowThreadProcessId(hwnd, out _);
            var attached = false;
            if (fgThread != 0 && fgThread != myThread && AttachThreadInput(fgThread, myThread, true))
                attached = true;
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached) AttachThreadInput(fgThread, myThread, false);
            }
            if (GetForegroundWindow() == hwnd) return true;

            // 仍失败：目标窗口自身的线程也可能要挂进来再试一次
            if (targetThread != 0 && targetThread != myThread && AttachThreadInput(targetThread, myThread, true))
            {
                try { BringWindowToTop(hwnd); SetForegroundWindow(hwnd); }
                finally { AttachThreadInput(targetThread, myThread, false); }
            }
            return GetForegroundWindow() == hwnd;
        }
        catch { return false; }
    }
}

/// <summary>pixels 步骤回放执行（ActionReplayer 的 pixels 通道）。</summary>
public static class PixelRoute
{
    /// <summary>pixels 动作记录的 PatternName 标记（录制端写、回放端按它分流——不进 UIA 定位通道）。</summary>
    public const string ClickPattern = "(pixels:click)";

    /// <summary>绝对坐标像素步的路由标记与编解码（20261230 拍板：窗口锚读不出→完全退化为纯位置点击）。
    /// 无窗口锚=回放不做认窗/前台化/遮挡预检，直接 SendInput 屏幕绝对坐标盲点——落点下方现状只记日志不拦截。</summary>
    public const string AbsRouteTag = "route=pixels-abs";

    /// <summary>绝对坐标像素 spec（录制端写、回放端 TryParseAbsSpec 解）。</summary>
    public static string BuildAbsSpec(int x, int y) => $"spec:v3|{AbsRouteTag}|at_abs={x},{y}";

    /// <summary>解析绝对坐标像素 spec 的 at_abs 段；格式坏/缺段返回 null。</summary>
    public static (int X, int Y)? TryParseAbsSpec(string spec)
    {
        foreach (var seg in spec.Split('|'))
        {
            if (!seg.StartsWith("at_abs=", StringComparison.Ordinal)) continue;
            var parts = seg["at_abs=".Length..].Split(',');
            if (parts.Length == 2 && int.TryParse(parts[0], out var x) && int.TryParse(parts[1], out var y))
                return (x, y);
            return null;
        }
        return null;
    }

    /// <summary>盲点点击核心（abs 步与锚失败降级共用）：落点下方现状只记日志不拦截
    /// （20261230 拍板：宁盲点不拒跑）。</summary>
    private static ActionResult BlindClick(int x, int y, string methodName, Action<string> Say, string why)
    {
        var hitRoot = PixelRouteWin32.RootWindowAtPoint(x, y);
        var under = hitRoot == IntPtr.Zero ? "该位置没有窗口" : $"根窗「{PixelRouteWin32.GetTitle(hitRoot)}」";
        Say($"PixelRoute: 盲点 ({x},{y})（{why}），落点下方 {under}（只记录不拦截）");
        try
        {
            InputSimulator.MouseClick(x, y, methodName == InputSimulator.RightClickMethod);
            Say($"PixelRoute: 点击 ({x},{y}) OK（盲点：{why}）");
            return new ActionResult { Success = true, ReturnValue = $"pixels 盲点点击 ({x},{y})（{why}）" };
        }
        catch (Exception ex)
        {
            return new ActionResult { Success = false, Error = $"[send_failed] SendInput 失败: {ex.Message}" };
        }
    }

    /// <summary>绝对坐标像素点击（盲点通道）：无锚可认，直接按屏幕绝对坐标 SendInput。</summary>
    private static ActionResult ReplayAbsClick(string spec, string methodName, Action<string> Say)
    {
        var pt = TryParseAbsSpec(spec);
        if (pt is null)
            return new ActionResult { Success = false, Error = "[capture_invalid] 绝对坐标像素步 spec 缺 at_abs 或格式坏——请重录该步" };
        return BlindClick(pt.Value.X, pt.Value.Y, methodName, Say, "绝对坐标，无窗口锚");
    }

    /// <summary>执行一条 pixels 点击：锚点→尺寸→最小化→前台化→遮挡→物理点击，逐层 fail-closed。</summary>
    public static ActionResult ReplayClick(string spec, string methodName, Action<string>? log = null)
    {
        void Say(string m) => log?.Invoke(m);

        // 绝对坐标步（20261230 拍板：窗口锚失败退化的产物）——无锚可认，直接盲点
        if (spec is not null && spec.Contains(AbsRouteTag, StringComparison.Ordinal))
            return ReplayAbsClick(spec, methodName, Say);

        // 空 spec = 20261230 之前旧版录制的"不可执行记录"（当时窗口锚失败=拒录，数据里没有坐标，
        // 无法事后恢复为绝对坐标步）——给可行动文案，提示重录。
        if (string.IsNullOrWhiteSpace(spec))
        {
            var emptyMsg = "[capture_invalid] 该像素步录制时窗口读不到身份且未记录坐标（旧版格式），无法回放——请重录该步（新版会自动退化为绝对坐标像素步）";
            Say($"PixelRoute: {emptyMsg}");
            return new ActionResult { Success = false, Error = emptyMsg };
        }

        var f = SpecV2.Parse(spec);
        var invalid = PixelRouteChecks.ValidateSpec(f);
        if (invalid is not null)
        {
            Say($"PixelRoute: {invalid}");
            return new ActionResult { Success = false, Error = invalid };
        }

        // ① sig[0] 窗口身份：唯一窗口才继续（多开=停止，拍板不猜）；标题线索参匹配（20261230 修复）
        var candidates = PixelRouteWin32.FindTopWindowsBySig(f.Sig![0], f.Title, m => Say(m));
        var (errCode, candMsg) = PixelRouteChecks.CheckCandidates(candidates.Count, f.Sig[0]);
        Say($"PixelRoute: sig[0]={f.Sig[0]}（「{f.Title}」）候选窗 {candidates.Count} 个 → {candMsg}");
        if (candidates.Count > 1)
            foreach (var c in candidates)
                Say($"PixelRoute:   候选 hwnd={c} title=\"{PixelRouteWin32.GetTitle(c)}\"");
        if (errCode is not null)
        {
            // 回放端降级（20261230 拍板延伸）：窗口定位失败（找不到/多候选）不拒跑，
            // 按录制时窗口位置+相对偏移盲点；其余失败码（尺寸/最小化/遮挡）仍 fail-closed
            if (!PixelRouteChecks.ShouldDegradeToBlind(errCode))
                return new ActionResult { Success = false, Error = candMsg };
            var (dx, dy) = PixelRouteChecks.RecordedAbsPoint(f);
            return BlindClick(dx, dy, methodName, Say, $"窗口锚定位失败 {errCode}，按录制时绝对坐标");
        }
        var hwnd = candidates[0];

        // ② 最小化（PrintWindow/点击都需要窗口可见）
        var mini = ScreenCapture.MinimizedReason(hwnd);
        if (mini is not null)
        {
            Say($"PixelRoute: {mini}");
            return new ActionResult { Success = false, Error = $"[frame_unreadable] {mini}——请恢复窗口后重跑" };
        }

        // ③ 录制时 rect 尺寸偏差校验（位置不校验）
        var (rectOk, l, t, w, h) = PixelRouteWin32.GetRect(hwnd);
        if (!rectOk)
            return new ActionResult { Success = false, Error = "[anchor_drifted] GetWindowRect 失败（窗口句柄无效）" };
        var (sizeOk, sizeMsg) = PixelRouteChecks.CheckWindowSize(f.WinWidth, f.WinHeight, w, h);
        Say($"PixelRoute: {sizeMsg}");
        if (!sizeOk)
            return new ActionResult { Success = false, Error = $"[anchor_drifted] {sizeMsg}" };

        // ④ 前台化（拍板：每次动作前把对象窗口放前面；失败显式报错不硬点）
        if (!PixelRouteWin32.TryBringToFront(hwnd))
            return new ActionResult { Success = false, Error = "[window_occluded] 目标窗口无法提到前台（被系统前台锁定），停止运行——请手动激活窗口后重跑" };

        // ⑤ 落点遮挡预检：物理点击命中的是屏幕最上层窗口，落点根窗 ≠ 目标根窗 = 会被盖住 → 拒跑
        var px = PixelRouteChecks.PhysicalX(f, l);
        var py = PixelRouteChecks.PhysicalY(f, t);
        var hitRoot = PixelRouteWin32.RootWindowAtPoint(px, py);
        if (hitRoot != hwnd)
        {
            var cover = hitRoot == IntPtr.Zero ? "该位置没有窗口" : $"被「{PixelRouteWin32.GetTitle(hitRoot)}」覆盖";
            Say($"PixelRoute: 落点 ({px},{py}) {cover}");
            return new ActionResult { Success = false, Error = $"[window_occluded] 动作落点 ({px},{py}) {cover}，停止运行——请移开遮挡窗口后重跑" };
        }

        // ⑥ 物理点击（沿用现有 SendInput 通道；MethodName=RightClick 走右键）
        try
        {
            InputSimulator.MouseClick(px, py, methodName == InputSimulator.RightClickMethod);
            Say($"PixelRoute: 点击 ({px},{py}) OK（窗口「{f.Title}」@({l},{t}) {w}x{h}，相对 ({f.AtX},{f.AtY})）");
            return new ActionResult
            {
                Success = true,
                ReturnValue = $"pixels 点击 ({px},{py}) @「{f.Title}」",
            };
        }
        catch (Exception ex)
        {
            return new ActionResult { Success = false, Error = $"[send_failed] SendInput 失败: {ex.Message}" };
        }
    }
}
