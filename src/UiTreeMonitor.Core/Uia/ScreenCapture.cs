// 元素截图（录制截图步骤与捕获插入"试截一张"共用）：
// 两条捕获路线（2026-12-19 借鉴 uamcp screenshot 的生产验证设计）：
//   1) CaptureWindow  — 窗口内容离屏捕获（PrintWindow+PW_RENDERFULLCONTENT）：遮挡/非前台也能拍到目标本身，
//     元素矩形换算客户区坐标裁剪；全黑帧判失败（GPU 渲染窗口会"成功"返回黑图，比失败更坏）。
//   2) CaptureRegion — 屏幕区域拷贝（CopyFromScreen）：拿不到窗口句柄时的唯一路线，拍到的是屏幕真像素。
// 坐标统一使用屏幕物理像素（与 UIA BoundingRectangle 同源）。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace UiTreeMonitor.Core.Uia;

/// <summary>
/// 截图保存：窗口内容捕获（PrintWindow）或屏幕区域拷贝，统一 PNG 落盘。
/// </summary>
public static class ScreenCapture
{
    // ── 建目录单槽缓存（2026-12-24 尖峰解剖定案后的修复）：
    // 每拍 Directory.CreateDirectory 在 E: SMR 盘上实测元数据停顿 20-119ms 直接吃节拍
    // （尖峰行段级账实锤：周期 121.7=建目录 119.3）；目录存在性是任务级不变式，
    // 热路径只在换目录的第一拍真建，其余拍零 syscall。单槽 string（引用赋值原子）+
    // 采集线程串行模型即够；任务交替多目录时退化为每拍建（语义不变）。失败不缓存（可重试）。
    private static string? _ensuredDir;

    /// <summary>确保截图目录存在（热路径版）：同目录复用上次结果，异常照抛（fail-closed 不变）。</summary>
    private static void EnsureShotDir(string dir)
    {
        if (_ensuredDir == dir) return;
        Directory.CreateDirectory(dir);
        _ensuredDir = dir;
    }
    // ── 验黑阈值（与 uamcp screenshot 同值：黑图判定生产实测口径）──
    /// <summary>采样平均亮度低于此值（0-255）视为可疑黑图。</summary>
    public const double BlackMeanThreshold = 12;
    /// <summary>纯黑采样占比不低于此值（平均亮度同时低于阈值）才判黑图。</summary>
    public const double BlackRatioThreshold = 0.92;
    /// <summary>
    /// 截取矩形区域并保存于 dir（目录不存在则创建）。fileName 空 = {prefix}-yyyyMMdd_HHmmssfff.png；
    /// 自定义文件名可含相对子目录（无 .png 扩展名自动补；非法文件名字符替换为 _）。
    /// 返回 (true, 完整文件路径) 或 (false, 失败原因)。
    /// </summary>
    public static (bool Ok, string File) CaptureRegion(Rectangle rect, string dir, string prefix = "img", string fileName = "")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir))
                return (false, "保存目录未配置");
            if (rect.Width <= 0 || rect.Height <= 0)
                return (false, $"截图区域无效（{rect.Width}x{rect.Height}）");

            // 裁剪到虚拟屏幕范围（越界区域截图会取到空白/抛异常）
            var vs = SystemInformation.VirtualScreen;
            var clip = Rectangle.Intersect(rect, new Rectangle(vs.X, vs.Y, vs.Width, vs.Height));
            if (clip.Width <= 0 || clip.Height <= 0)
                return (false, $"截图区域在屏幕外（{rect.Left},{rect.Top} {rect.Width}x{rect.Height}）");

            var name = BuildFileName(prefix, fileName);
            EnsureShotDir(dir);
            using var bmp = new Bitmap(clip.Width, clip.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(clip.Left, clip.Top, 0, 0, new Size(clip.Width, clip.Height));
            }
            var file = Path.Combine(dir, name);
            bmp.Save(file, ImageFormat.Png);
            return (true, file);
        }
        catch (Exception ex)
        {
            AppLog.Write("SHOT", $"CaptureRegion FAILED ({rect.Left},{rect.Top} {rect.Width}x{rect.Height} → {dir}): {ex.Message}");
            return (false, ex.Message);
        }
    }

    // ── 整窗画布池（20261223 项1）：PrintWindow 离屏画布不每帧重建 ──
    // 每帧 new Bitmap(整窗尺寸)+Graphics.FromImage 的分配+清零随整窗大小涨（实测约 2-5ms）；
    // 单槽静态画布复用（PrintWindow 每帧整窗重画，无旧帧残留问题），尺寸变了才重建。
    // 并行组多截图线程由 _canvasGate 整段串行——PrintWindow 本体（跨进程整窗渲染 8-15ms）
    // 才是耗时大头，池化不改变它的下限；画布常驻进程存活（几 MB，换取热路径零分配）。
    private static readonly object _canvasGate = new();
    private static Bitmap? _canvasBmp;
    private static Graphics? _canvasGfx;

    /// <summary>借出整窗画布（必须在 _canvasGate 锁内调用）：尺寸不匹配才重建。</summary>
    private static void EnsureCanvas(int width, int height)
    {
        if (_canvasBmp is { Width: var w, Height: var h } && w == width && h == height) return;
        _canvasGfx?.Dispose();
        _canvasBmp?.Dispose();
        _canvasBmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        _canvasGfx = Graphics.FromImage(_canvasBmp);
    }

    /// <summary>
    /// 窗口内容捕获：向 hwnd 所在窗口离屏要内容（PrintWindow+PW_RENDERFULLCONTENT，Win8.1+ 覆盖 GPU 渲染窗口），
    /// 按元素矩形（屏幕物理像素）换算客户区坐标裁剪保存。遮挡/非前台均可拍到目标本身。
    /// 失败一律报错返回 (false, 原因)，不退回屏幕拷贝——遮挡下 CopyFromScreen 拍到的是盖在上面的窗口，
    /// 那种"看着正常的错图"比失败更坏。
    /// </summary>
    public static (bool Ok, string File) CaptureWindow(IntPtr hwnd, Rectangle elementRect, string dir, string prefix = "img", string fileName = "")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir))
                return (false, "保存目录未配置");
            if (elementRect.Width <= 0 || elementRect.Height <= 0)
                return (false, $"截图区域无效（{elementRect.Width}x{elementRect.Height}）");
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var win))
                return (false, "目标窗口句柄无效（GetWindowRect 失败）");
            var iconicMsg = MinimizedReason(hwnd);
            if (iconicMsg != null)
                return (false, iconicMsg);

            var winRect = Rectangle.FromLTRB(win.Left, win.Top, win.Right, win.Bottom);
            var crop = new Rectangle(elementRect.X - winRect.X, elementRect.Y - winRect.Y, elementRect.Width, elementRect.Height);
            if (!winRect.Contains(elementRect))
                return (false, $"元素矩形超出目标窗口范围（元素 {elementRect.Left},{elementRect.Top} {elementRect.Width}x{elementRect.Height} / 窗口 {winRect.Left},{winRect.Top} {winRect.Width}x{winRect.Height}），句柄可能与元素不匹配");

            var name = BuildFileName(prefix, fileName);
            EnsureShotDir(dir);

            lock (_canvasGate)
            {
                EnsureCanvas(winRect.Width, winRect.Height);
                var hdc = _canvasGfx!.GetHdc();
                try
                {
                    if (!PrintWindow(hwnd, hdc, PwRenderFullContent))
                        return (false, "PrintWindow 调用失败（目标窗口拒绝离屏渲染）");
                }
                finally
                {
                    _canvasGfx.ReleaseHdc(hdc);
                }

                using var shot = _canvasBmp!.Clone(crop, PixelFormat.Format32bppArgb);
                var (mean, darkRatio) = SampleBrightness(shot);
                if (mean < BlackMeanThreshold && darkRatio >= BlackRatioThreshold)
                    return (false, $"窗口内容渲染为全黑（亮度均值 {mean:F1}、黑占比 {darkRatio:P0}），GPU 渲染窗口离屏捕获不可用");

                var file = Path.Combine(dir, name);
                shot.Save(file, ImageFormat.Png);
                return (true, file);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("SHOT", $"CaptureWindow FAILED (hwnd {hwnd}, {elementRect.Left},{elementRect.Top} {elementRect.Width}x{elementRect.Height} → {dir}): {ex.Message}");
            return (false, ex.Message);
        }
    }

    /// <summary>已取好像素的捕获帧（内联段产物）：像素归帧所有，由 PersistFrame（后台段）或 Dispose 释放。
    /// 文件名在取帧时生成（=捕获起点时刻，与同步版 CaptureWindow 同口径）；
    /// CapturedAt=像素到手时刻（PrintWindow+裁剪完成，零相位差链路的"取数→截图"终点戳）。</summary>
    public sealed class CaptureFrame : IDisposable
    {
        public Bitmap Shot { get; }
        public string File { get; }
        public DateTime CapturedAt { get; }
        public CaptureFrame(Bitmap shot, string file, DateTime capturedAt) { Shot = shot; File = file; CapturedAt = capturedAt; }
        public void Dispose() => Shot.Dispose();
    }

    /// <summary>内联取帧段：预检（句柄/最小化/矩形越界）+建文件名+取帧+按元素矩形裁剪。
    /// 零相位差契约段——同步截图槽必须在监控线程内、值读出后立即调用，像素才是"该拍时刻"的；
    /// 验黑判定与 PNG 编码/写盘不在此段（无时序契约），交 PersistFrame 在后台执行。
    /// 失败返回 (null, 原因)，语义与 CaptureWindow 的失败分支一致。
    /// 取帧路线（2026-12-24 WGC 快路立项）：WGC 优先（读回实测 2-3.5ms，遮挡免疫/最新帧语义见
    /// WgcFrameSource 头注），任何失败降级 PrintWindow（契约不变，降级原因 WgcFrameSource 节流记日志）。</summary>
    public static (CaptureFrame? Frame, string Reason) CaptureWindowFrame(IntPtr hwnd, Rectangle elementRect, string dir, string prefix = "img", string fileName = "")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir))
                return (null, "保存目录未配置");
            if (elementRect.Width <= 0 || elementRect.Height <= 0)
                return (null, $"截图区域无效（{elementRect.Width}x{elementRect.Height}）");
            // 前置段逐 syscall 计时（2026-12-24 尖峰解剖）：取帧墙钟 max 44-54ms 但 WGC 段 max 1ms——
            // 慢量藏在本段三个 syscall（窗口对象锁/最小化检查/建目录元数据），拆开才能归因到点。
            var swRect = System.Diagnostics.Stopwatch.StartNew();
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var win))
                return (null, "目标窗口句柄无效（GetWindowRect 失败）");
            ProfileProbe.AddMs("截图.取窗矩形", swRect.Elapsed.TotalMilliseconds);
            var swIconic = System.Diagnostics.Stopwatch.StartNew();
            var iconicMsg = MinimizedReason(hwnd);
            ProfileProbe.AddMs("截图.最小化检查", swIconic.Elapsed.TotalMilliseconds);
            if (iconicMsg != null)
                return (null, iconicMsg);

            var winRect = Rectangle.FromLTRB(win.Left, win.Top, win.Right, win.Bottom);
            if (!winRect.Contains(elementRect))
                return (null, $"元素矩形超出目标窗口范围（元素 {elementRect.Left},{elementRect.Top} {elementRect.Width}x{elementRect.Height} / 窗口 {winRect.Left},{winRect.Top} {winRect.Width}x{winRect.Height}），句柄可能与元素不匹配");

            var name = BuildFileName(prefix, fileName);
            var swDir = System.Diagnostics.Stopwatch.StartNew();
            EnsureShotDir(dir);
            ProfileProbe.AddMs("截图.建目录", swDir.Elapsed.TotalMilliseconds); // 每拍唯一盘 syscall：SMR 忙时元数据停顿直接吃节拍
            var file = Path.Combine(dir, name);

            // WGC 快路：帧(0,0)=ExtendedFrameBounds 原点，元素矩形直接减原点裁剪（无 GetWindowRect 阴影带）
            var wgcSw = System.Diagnostics.Stopwatch.StartNew();
            if (WgcFrameSource.TryGetElementBitmap(hwnd, elementRect, out var wgcShot, out var wgcReason))
            {
                ProfileProbe.Add("截图.WGC段", wgcSw.ElapsedMilliseconds);
                return (new CaptureFrame(wgcShot, file, DateTime.Now), "");
            }

            // 降级：PrintWindow 现有路线（逐字段不变）
            lock (_canvasGate)
            {
                EnsureCanvas(winRect.Width, winRect.Height);
                var hdc = _canvasGfx!.GetHdc();
                try
                {
                    var pw = System.Diagnostics.Stopwatch.StartNew();
                    if (!PrintWindow(hwnd, hdc, PwRenderFullContent))
                        return (null, "PrintWindow 调用失败（目标窗口拒绝离屏渲染）");
                    ProfileProbe.Add("截图.PrintWindow", pw.ElapsedMilliseconds);
                }
                finally
                {
                    _canvasGfx.ReleaseHdc(hdc);
                }

                var cl = System.Diagnostics.Stopwatch.StartNew();
                var crop = new Rectangle(elementRect.X - winRect.X, elementRect.Y - winRect.Y, elementRect.Width, elementRect.Height);
                var shot = _canvasBmp!.Clone(crop, PixelFormat.Format32bppArgb);
                ProfileProbe.Add("截图.Clone", cl.ElapsedMilliseconds);
                return (new CaptureFrame(shot, file, DateTime.Now), "");
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("SHOT", $"CaptureWindowFrame FAILED (hwnd {hwnd}, {elementRect.Left},{elementRect.Top} {elementRect.Width}x{elementRect.Height} → {dir}): {ex.Message}");
            return (null, ex.Message);
        }
    }

    /// <summary>后台落盘段：验黑+PNG 编码+写盘（无时序契约段）。帧归此方法处置（成功失败都释放）。
    /// 返回语义与 CaptureWindow 完全一致：(true, 文件路径) / (false, 失败原因)。</summary>
    public static (bool Ok, string File) PersistFrame(CaptureFrame frame)
    {
        using (frame)
        {
            try
            {
                var persist = System.Diagnostics.Stopwatch.StartNew();
                var (mean, darkRatio) = SampleBrightness(frame.Shot);
                if (mean < BlackMeanThreshold && darkRatio >= BlackRatioThreshold)
                    return (false, $"窗口内容渲染为全黑（亮度均值 {mean:F1}、黑占比 {darkRatio:P0}），GPU 渲染窗口离屏捕获不可用");

                frame.Shot.Save(frame.File, ImageFormat.Png);
                ProfileProbe.Add("截图.Persist编码写盘", persist.ElapsedMilliseconds); // 3号埋伏：磁盘停顿嫌疑直证段
                return (true, frame.File);
            }
            catch (Exception ex)
            {
                AppLog.Write("SHOT", $"PersistFrame FAILED ({frame.File}): {ex.Message}");
                return (false, ex.Message);
            }
        }
    }

    private const uint PwRenderFullContent = 0x2; // PW_RENDERFULLCONTENT：含 DX/GPU 直出内容（Win8.1+）

    /// <summary>窗口指定区域离屏取帧（pixels 触发器采样用，不出文件）：PrintWindow 离屏渲染整窗后
    /// 裁剪区域，返回 BGRA 字节（Format32bppArgb LockBits 直出，供帧差基线比较）。
    /// 黑帧（亮度均值/黑占比双阈）按失败返回原因——GPU 窗口离屏黑帧是采样环境问题，不是画面没变。
    /// 遮挡/非前台均可拍到目标本身（离屏渲染不经过屏幕合成），帧差触发器天然免疫遮挡误刺激（验收负例6）。</summary>
    public static (bool Ok, byte[]? Bgra, string Reason) CaptureWindowPixels(IntPtr hwnd, Rectangle rect)
    {
        try
        {
            if (rect.Width <= 0 || rect.Height <= 0)
                return (false, null, $"采样区域无效（{rect.Width}x{rect.Height}）");
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var win))
                return (false, null, "目标窗口句柄无效（GetWindowRect 失败）");
            var iconicMsg = MinimizedReason(hwnd);
            if (iconicMsg != null)
                return (false, null, iconicMsg);

            var winRect = Rectangle.FromLTRB(win.Left, win.Top, win.Right, win.Bottom);
            var crop = new Rectangle(rect.X - winRect.X, rect.Y - winRect.Y, rect.Width, rect.Height);
            if (!winRect.Contains(crop))
                return (false, null, $"采样区域超出窗口范围（区域 {crop.X},{crop.Y} {crop.Width}x{crop.Height} / 窗口 {winRect.Width}x{winRect.Height}）");

            // 画布池复用（2026-12-24 项D）：与 CaptureWindowFrame 共用 _canvasGate 单槽整窗画布——
            // pixels 触发器每拍整窗 new Bitmap 分配+清零虽小（Q6b 实测 ~0.1-0.5ms）但属热路径无谓开销；
            // 字节拷贝在锁内完成，与截图内联段天然互斥。
            lock (_canvasGate)
            {
                EnsureCanvas(winRect.Width, winRect.Height);
                var hdc = _canvasGfx!.GetHdc();
                try
                {
                    if (!PrintWindow(hwnd, hdc, PwRenderFullContent))
                        return (false, null, "PrintWindow 调用失败（目标窗口拒绝离屏渲染）");
                }
                finally
                {
                    _canvasGfx.ReleaseHdc(hdc);
                }

                using var shot = _canvasBmp!.Clone(crop, PixelFormat.Format32bppArgb);
                var (mean, darkRatio) = SampleBrightness(shot);
                if (mean < BlackMeanThreshold && darkRatio >= BlackRatioThreshold)
                    return (false, null, $"窗口内容渲染为全黑（亮度均值 {mean:F1}、黑占比 {darkRatio:P0}）");

                var bounds = new Rectangle(0, 0, shot.Width, shot.Height);
                var data = shot.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var bytes = new byte[data.Stride * shot.Height];
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                    return (true, bytes, "");
                }
                finally
                {
                    shot.UnlockBits(data);
                }
            }
        }
        catch (Exception ex)
        {
            return (false, null, $"离屏取帧失败: {ex.Message}");
        }
    }

    /// <summary>目标元素所在顶层窗已最小化时返回原因文案（null=未最小化）。
    /// 传入句柄常是子窗口句柄（UIA NativeWindowHandle 多为元素自身/子窗）：子窗的 IsIconic 恒为 false
    /// （只有顶层窗会"iconic"），必须上溯 GA_ROOT 检查——漏检时 PrintWindow 对最小化窗口必然失败
    /// （窗口无渲染表面，与离屏渲染能力无关），报错还误写成"拒绝离屏渲染"（2026-12-19 复盘）。</summary>
    public static string? MinimizedReason(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        var root = GetAncestor(hwnd, GaRoot);
        if (root == IntPtr.Zero) root = hwnd;
        return IsIconic(root) ? "目标元素所在窗口已最小化（最小化窗口没有可渲染内容），请恢复该窗口后重跑" : null;
    }

    private const uint GaRoot = 2; // GA_ROOT

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    /// <summary>采样亮度统计：平均亮度（0-255）与纯黑（RGB 之和 &lt; 24）占比。隔行隔列抽样控制开销。</summary>
    public static (double Mean, double DarkRatio) SampleBrightness(Bitmap bmp)
    {
        var bounds = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride, height = bmp.Height, width = bmp.Width;
            var bytes = new byte[stride * height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            long sum = 0;
            int dark = 0, count = 0;
            for (int y = 0; y < height; y += 4)
            {
                int row = y * stride;
                for (int x = 0; x < width; x += 4)
                {
                    int i = row + x * 4; // BGRA
                    int b = bytes[i], g = bytes[i + 1], r = bytes[i + 2];
                    sum += r + g + b;
                    if (r + g + b < 24) dark++;
                    count++;
                }
            }
            if (count == 0) return (255, 0);
            return (sum / (double)(count * 3), dark / (double)count);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>文件名追加时间后缀（20261230 勾选框"名称添加时间后缀"）：
    /// 后缀插在扩展名前、保留相对子目录部分；无扩展名只加词干后缀（.png 由 BuildFileName 补）；
    /// 空名原样返回（空=默认 img-时间戳 命名，不走本 helper）。后缀与 BuildFileName 空名格式同源：yyyyMMdd_HHmmssfff。</summary>
    public static string WithTimestampSuffix(string fileName)
    {
        var name = (fileName ?? "").Trim();
        if (name.Length == 0) return "";
        var ext = Path.GetExtension(name);
        var stem = name.Substring(0, name.Length - ext.Length);
        return $"{stem}_{DateTime.Now:yyyyMMdd_HHmmssfff}{ext}";
    }

    /// <summary>统一文件名构造：空 = {prefix}-时间戳；自定义名补 .png 扩展、替换非法字符、允许相对子目录。</summary>
    private static string BuildFileName(string prefix, string fileName)
    {
        var name = (fileName ?? "").Trim();
        if (name.Length == 0)
            return $"{prefix}-{DateTime.Now:yyyyMMdd_HHmmssfff}.png";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (!Path.GetExtension(name).Equals(".png", StringComparison.OrdinalIgnoreCase))
            name += ".png";
        return name;
    }
}
