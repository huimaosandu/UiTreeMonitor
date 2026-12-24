// 丢弃式 POC（2026-12-24，不进主干）：截图取帧路线评估——WGC vs PrintWindow
// 要回答的问题（时间盒内）：
//   Q1 PrintWindow 同窗基线：单次成本分布（30 次）
//   Q2 WGC CreateForWindow 对 Qt 面板 hwnd 是否成功；会话建立耗时
//   Q3 FrameArrived 帧距分布——帧到达跟 vsync 还是跟内容变化（面板 10Hz 更新）
//   Q4 「取最新帧 + GPU→CPU 读回」单次成本（30 次随机时刻模拟拍点），同时量帧龄（staleness）
//   Q5 IsBorderRequired=false 在本机（Win11 26300）是否生效
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

internal static class Program
{
    // ── Win32 ──
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    // GraphicsCaptureItem.CreateForWindow 走 IGraphicsCaptureItemInterop COM 互操作（CsWinRT 无直接投影）
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }
    private static Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var ptr = interop.CreateForWindow(hwnd, ref IidGraphicsCaptureItem);
        try { return GraphicsCaptureItem.FromAbi(ptr); }
        finally { Marshal.Release(ptr); }
    }

    // ── D3D/DXGI → IDirect3DDevice（官方 ScreenCapture 采样模式）──
    [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice")]
    private static extern int D3D11CreateDevice(IntPtr adapter, uint driverType, uint software, uint flags,
        IntPtr featureLevels, uint numFeatureLevels, uint sdkVersion, out IntPtr device, out IntPtr level, out IntPtr ctx);
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdaptersFn(IntPtr self, uint index, out IntPtr adapter);
    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private static IDirect3DDevice CreateDevice()
    {
        // 诊断路径：CreateDXGIFactory1 → EnumAdapters(0) → 显式 adapter 创建（adapterless QI 异常时对照）
        // 2026-12-24 销案修正：GUID 改为 SDK 头文件权威值（shared/dxgi.h:3117-3118）——
        // 旧值尾部错（e25e7c26d3bf / 4426-b659...）导致全部 E_NOINTERFACE，"机器级拦截"即此探针 bug
        var iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IID_IDXGIFactory1
        var iidDxgiDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IID_IDXGIDevice
        int hr = CreateDXGIFactory1(ref iidFactory1, out var factory);
        Console.WriteLine($"CreateDXGIFactory1 hr=0x{hr:X8} factory={factory}");
        if (hr >= 0 && factory != IntPtr.Zero)
        {
            // 注：EnumAdapters 裸 vtable 诊断已删（AV 不可 catch 会杀整个 POC；工厂 QI 已在 dxgiprobe 销案探针证明）
            foreach (var driverType in new uint[] { 0, 1 })
            {
                int hr2 = D3D11CreateDevice(IntPtr.Zero, driverType, 0, 0x20, IntPtr.Zero, 0, 7, out var d3d, out var fl, out _);
                Console.WriteLine($"D3D11CreateDevice(type={driverType}) hr=0x{hr2:X8} dev={d3d} fl={fl}");
                if (hr2 < 0 || d3d == IntPtr.Zero) continue;
                var iidDxgi = iidDxgiDevice;
                int qhr = Marshal.QueryInterface(d3d, ref iidDxgi, out var dxgi);
                Console.WriteLine($"  QI IDXGIDevice hr=0x{qhr:X8} ptr={dxgi}");
                if (qhr < 0) continue;
                hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var devPtr);
                Marshal.Release(dxgi);
                Console.WriteLine($"  CreateDirect3D11DeviceFromDXGIDevice hr=0x{hr:X8}");
                if (hr < 0) continue;
                return WinRT.MarshalInspectable<IDirect3DDevice>.FromAbi(devPtr);
            }
        }

        // 原路径：driverType 1=HARDWARE 5=WARP（adapterless）
        foreach (var driverType in new uint[] { 1, 5 })
        {
            int hr3 = D3D11CreateDevice(IntPtr.Zero, driverType, 0, 0x20, IntPtr.Zero, 0, 7, out var d3d, out var fl, out _);
            Console.WriteLine($"D3D11CreateDevice(type={driverType}) hr=0x{hr3:X8} dev={d3d} fl={fl}");
            if (hr3 < 0 || d3d == IntPtr.Zero) continue;
            var iidDxgi = iidDxgiDevice;
            int qhr = Marshal.QueryInterface(d3d, ref iidDxgi, out var dxgi);
            Console.WriteLine($"  QI IDXGIDevice hr=0x{qhr:X8} ptr={dxgi}");
            if (qhr < 0) { Marshal.Release(d3d); continue; }
            int hr4 = CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var devPtr);
            Marshal.Release(dxgi);
            Console.WriteLine($"  CreateDirect3D11DeviceFromDXGIDevice hr=0x{hr4:X8}");
            if (hr4 < 0) continue;
            return WinRT.MarshalInspectable<IDirect3DDevice>.FromAbi(devPtr);
        }
        throw new InvalidOperationException("无可用 D3D 设备（硬件与 WARP 均失败，见上方诊断）");
    }

    private static double Stats(string name, List<double> xs)
    {
        xs.Sort();
        double avg = 0; foreach (var x in xs) avg += x; avg /= xs.Count;
        double p95 = xs[(int)Math.Min(xs.Count - 1, Math.Round(xs.Count * 0.95))];
        Console.WriteLine($"{name}: n={xs.Count} avg={avg:F2}ms min={xs[0]:F2} p95={p95:F2} max={xs[^1]:F2}");
        return avg;
    }

    // ── Q7 辅助：SoftwareBitmap → System.Drawing.Bitmap；中心区域平均 RGB ──
    private static async Task<Bitmap> SbToBitmapAsync(SoftwareBitmap sbIn)
    {
        using var sb = sbIn.BitmapPixelFormat == BitmapPixelFormat.Bgra8
            ? sbIn : SoftwareBitmap.Convert(sbIn, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        // SoftwareBitmap 无直接像素缓冲投影 → 经 BitmapEncoder 落 PNG 字节再解码（POC 单发，不计成本）
        var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetSoftwareBitmap(sb);
        await encoder.FlushAsync();
        var size = (int)stream.Size;
        var bytes = new byte[size];
        using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)size);
            reader.ReadBytes(bytes);
        }
        return new Bitmap(new MemoryStream(bytes));
    }

    private static (int r, int g, int b) MeanColor(Bitmap bmp, Rectangle rc)
    {
        var bd = bmp.LockBits(rc, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        long r = 0, g = 0, b = 0;
        var buf = new byte[bd.Stride];
        for (int y = 0; y < rc.Height; y++)
        {
            Marshal.Copy(bd.Scan0 + y * bd.Stride, buf, 0, bd.Stride);
            for (int x = 0; x < rc.Width; x++)
            {
                int i = x * 4;
                b += buf[i]; g += buf[i + 1]; r += buf[i + 2];
            }
        }
        bmp.UnlockBits(bd);
        int cnt = Math.Max(1, rc.Width * rc.Height);
        return ((int)(r / cnt), (int)(g / cnt), (int)(b / cnt));
    }

    private static async Task Main()
    {
        var hwnd = FindWindow(null, "检测数据展示");
        if (hwnd == IntPtr.Zero) { Console.WriteLine("FAIL: 未找到 检测数据展示 窗口"); return; }
        GetClientRect(hwnd, out var cr);
        int w = cr.R - cr.L, h = cr.B - cr.T;
        Console.WriteLine($"目标 hwnd={hwnd} client={w}x{h}");

        // ── Q1: PrintWindow 基线 ──
        var pw = new List<double>();
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            // 暖机 2 次
            for (int i = 0; i < 2; i++) { var hdc = g.GetHdc(); PrintWindow(hwnd, hdc, 2); g.ReleaseHdc(hdc); }
            for (int i = 0; i < 30; i++)
            {
                var sw = Stopwatch.StartNew();
                var hdc2 = g.GetHdc();
                bool ok = PrintWindow(hwnd, hdc2, 2);
                g.ReleaseHdc(hdc2);
                sw.Stop();
                if (!ok) { Console.WriteLine("PrintWindow FAILED"); return; }
                pw.Add(sw.Elapsed.TotalMilliseconds);
                await Task.Delay(20);
            }
        }
        Stats("Q1 PrintWindow(整窗)", pw);

        // ── Q2+Q3+Q5: WGC 会话（本机 DXGI 拦截下预期抛错——不挡后续 Q6）──
        Direct3D11CaptureFramePool? pool = null;
        GraphicsCaptureSession? session = null;
        try
        {
            var item = CreateItemForWindow(hwnd);
            Console.WriteLine($"Q2 CreateForWindow OK: {item.Size.Width}x{item.Size.Height}");
            var dev = CreateDevice();
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(dev, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            session = pool.CreateCaptureSession(item);

            try
            {
                session.IsBorderRequired = false;
                Console.WriteLine("Q5 IsBorderRequired=false: OK（无黄框）");
            }
            catch (Exception ex) { Console.WriteLine($"Q5 IsBorderRequired=false 失败: {ex.Message}（屏幕可能有黄框）"); }
            try { session.IsCursorCaptureEnabled = false; } catch { }

            var arrivals = new List<long>(); // Environment.TickCount64 每帧到达（只记时间，不取帧——取帧留给 Q4）
            pool.FrameArrived += (s, o) => arrivals.Add(Environment.TickCount64);
            var swStart = Stopwatch.StartNew();
            session.StartCapture();
            await Task.Delay(3000); // 采 3 秒帧距
            swStart.Stop();

            var deltas = new List<double>();
            for (int i = 1; i < arrivals.Count; i++) deltas.Add(arrivals[i] - arrivals[i - 1]);
            Console.WriteLine($"Q3 帧到达: {arrivals.Count} 帧/3s（avg {arrivals.Count / 3.0:F1} fps）");
            if (deltas.Count > 0) Stats("Q3 帧距", deltas);

            // ── Q4: 取最新帧+CPU 读回，30 次随机时刻模拟拍点 ──
            var pickCost = new List<double>();
            var staleness = new List<double>();
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(30 + Random.Shared.Next(80));
                var t0 = Environment.TickCount64;
                Direct3D11CaptureFrame? last = null;
                while (pool.TryGetNextFrame() is { } f) { last?.Dispose(); last = f; }
                if (last == null)
                {
                    // 池空：没有新帧到达（内容没变）——这正是"帧龄"语义的一部分，记 pool 为空
                    Console.WriteLine($"  pick#{i}: 池空（自上次取帧无新帧，帧龄=未知但画面未变）");
                    continue;
                }
                long arrivedAt = t0; // 近似：池内帧到达时刻未逐帧记录，drain 前的最后 arrival
                if (arrivals.Count > 0) arrivedAt = arrivals[^1];
                var swR = Stopwatch.StartNew();
                var swb = await SoftwareBitmap.CreateCopyFromSurfaceAsync(last.Surface);
                swR.Stop();
                swb.Dispose();
                last.Dispose();
                pickCost.Add(swR.Elapsed.TotalMilliseconds);
                staleness.Add(Environment.TickCount64 - arrivedAt);
                Console.WriteLine($"  pick#{i}: 读回 {swR.Elapsed.TotalMilliseconds:F2}ms 帧龄~{Environment.TickCount64 - arrivedAt}ms");
            }
            if (pickCost.Count > 0) Stats("Q4 GPU→CPU 读回(SoftwareBitmap 全帧)", pickCost);
            if (staleness.Count > 0) Stats("Q4 拍点时刻最新帧龄", staleness);

            // ── Q7: 遮挡免疫对照 —— 红窗盖死面板，三方取证：
            //    屏幕像素（应=红，证明遮挡者确实在面板之上）/ WGC 帧（应=面板内容）/ PrintWindow（应=面板内容）──
            Console.WriteLine("=== Q7 遮挡免疫 ===");
            if (!GetWindowRect(hwnd, out var wr7)) { Console.WriteLine("Q7 GetWindowRect FAILED"); }
            else
            {
                var cpt = new POINT();
                ClientToScreen(hwnd, ref cpt);
                Console.WriteLine($"Q7 坐标: winRect=({wr7.L},{wr7.T})-({wr7.R},{wr7.B}) {wr7.R - wr7.L}x{wr7.B - wr7.T}  clientOrigin=({cpt.X},{cpt.Y}) client={w}x{h}  itemSize={item.Size.Width}x{item.Size.Height}");

                // 红色遮挡窗盖住整窗（外扩 8px，含阴影带）
                System.Windows.Forms.Form? cover = null;
                var coverThread = new Thread(() =>
                {
                    cover = new System.Windows.Forms.Form
                    {
                        BackColor = Color.Red,
                        FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
                        TopMost = true,
                        StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                        ShowInTaskbar = false,
                    };
                    cover.SetBounds(wr7.L - 8, wr7.T - 8, wr7.R - wr7.L + 16, wr7.B - wr7.T + 16);
                    cover.Show();
                    System.Windows.Forms.Application.Run(cover);
                });
                coverThread.SetApartmentState(ApartmentState.STA);
                coverThread.Start();
                while (cover == null || !cover.IsHandleCreated) await Task.Delay(50);
                await Task.Delay(600); // 等红窗完成合成

                try
                {
                    // 取证1：屏幕中心 100x100（应≈纯红）
                    var cs7 = new Rectangle(wr7.L + (wr7.R - wr7.L) / 2 - 50, wr7.T + (wr7.B - wr7.T) / 2 - 50, 100, 100);
                    using var scrBmp = new Bitmap(100, 100);
                    using (var gg = Graphics.FromImage(scrBmp))
                        gg.CopyFromScreen(cs7.Left, cs7.Top, 0, 0, cs7.Size);
                    var sm = MeanColor(scrBmp, new Rectangle(0, 0, 100, 100));
                    Console.WriteLine($"Q7 [1] 屏幕中心 平均RGB=({sm.r},{sm.g},{sm.b})  ← 遮挡在位则≈(255,0,0)");

                    // 取证2：WGC 最新帧（遮挡下取——帧内容应=面板，非红）
                    while (pool!.TryGetNextFrame() is { } f) f.Dispose();
                    await Task.Delay(800); // 遮挡状态下等新帧到达（面板 10Hz 更新）
                    Direct3D11CaptureFrame? last7 = null;
                    while (pool.TryGetNextFrame() is { } f7) { last7?.Dispose(); last7 = f7; }
                    if (last7 == null)
                    {
                        Console.WriteLine("Q7 [2] WGC 池空：遮挡下无新帧到达（本身即证据）");
                    }
                    else
                    {
                        Console.WriteLine($"Q7 [2] frame ContentSize={last7.ContentSize.Width}x{last7.ContentSize.Height} SystemRelativeTime={last7.SystemRelativeTime.Ticks}");
                        using var swb7 = await SoftwareBitmap.CreateCopyFromSurfaceAsync(last7.Surface);
                        last7.Dispose();
                        var wgcBmp = await SbToBitmapAsync(swb7);
                        var wc = new Rectangle(Math.Max(0, wgcBmp.Width / 2 - 50), Math.Max(0, wgcBmp.Height / 2 - 50), 100, 100);
                        var wm = MeanColor(wgcBmp, wc);
                        wgcBmp.Save(@"E:\个人项目\ui-tree-monitor\_probe\wgc_poc\q7_wgc.png", ImageFormat.Png);
                        Console.WriteLine($"Q7 [2] WGC 帧中心 平均RGB=({wm.r},{wm.g},{wm.b})  ← 遮挡免疫则=面板内容(非红)；帧已存 q7_wgc.png");
                        wgcBmp.Dispose();
                    }

                    // 取证3：PrintWindow 对照（应=面板内容）
                    using var pwBmp = new Bitmap(w, h);
                    using (var gg = Graphics.FromImage(pwBmp))
                    {
                        var hdc = gg.GetHdc();
                        bool ok = PrintWindow(hwnd, hdc, 2);
                        gg.ReleaseHdc(hdc);
                        if (!ok) Console.WriteLine("Q7 [3] PrintWindow FAILED");
                    }
                    var pc = new Rectangle(Math.Max(0, pwBmp.Width / 2 - 50), Math.Max(0, pwBmp.Height / 2 - 50), 100, 100);
                    var pm = MeanColor(pwBmp, pc);
                    pwBmp.Save(@"E:\个人项目\ui-tree-monitor\_probe\wgc_poc\q7_pw.png", ImageFormat.Png);
                    Console.WriteLine($"Q7 [3] PrintWindow 中心 平均RGB=({pm.r},{pm.g},{pm.b})  已存 q7_pw.png");
                }
                finally
                {
                    cover!.BeginInvoke((Action)(() => cover.Close()));
                    await Task.Delay(200);
                }
                Console.WriteLine("=== Q7 完 ===");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Q2-Q5 WGC 路线不可用: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            session?.Dispose();
            pool?.Dispose();
        }
        // ── Q6: CopyFromScreen 快路成本（元素区域 vs 整窗区域，前台无遮挡语义）──
        // 面板 rect：屏幕物理像素（GetWindowRect → 元素区域取右上数值框近似 170x30）
        if (!GetWindowRect(hwnd, out var wr)) { Console.WriteLine("GetWindowRect FAILED"); return; }
        var elemRect = new Rectangle(wr.R - 200, wr.T + 60, 170, 30);
        var fullRect = new Rectangle(wr.L, wr.T, wr.R - wr.L, wr.B - wr.T);
        var cfElem = new List<double>(); var cfFull = new List<double>();
        for (int i = 0; i < 2; i++) using (var b = new Bitmap(elemRect.Width, elemRect.Height)) using (var g = Graphics.FromImage(b)) g.CopyFromScreen(elemRect.Left, elemRect.Top, 0, 0, elemRect.Size);
        for (int i = 0; i < 30; i++)
        {
            var sw2 = Stopwatch.StartNew();
            using (var b = new Bitmap(elemRect.Width, elemRect.Height)) // 含分配（=生产旧口径）；池化后只剩拷贝
            using (var g = Graphics.FromImage(b))
                g.CopyFromScreen(elemRect.Left, elemRect.Top, 0, 0, elemRect.Size);
            sw2.Stop();
            cfElem.Add(sw2.Elapsed.TotalMilliseconds);
            await Task.Delay(20);
        }
        Stats("Q6 CopyFromScreen 元素170x30(含分配)", cfElem);
        for (int i = 0; i < 30; i++)
        {
            var sw2 = Stopwatch.StartNew();
            using (var b = new Bitmap(fullRect.Width, fullRect.Height))
            using (var g = Graphics.FromImage(b))
                g.CopyFromScreen(fullRect.Left, fullRect.Top, 0, 0, fullRect.Size);
            sw2.Stop();
            cfFull.Add(sw2.Elapsed.TotalMilliseconds);
            await Task.Delay(20);
        }
        Stats($"Q6 CopyFromScreen 整窗{fullRect.Width}x{fullRect.Height}(含分配)", cfFull);

        // Q6b: 拆账——纯分配 vs 池化拷贝
        var allocOnly = new List<double>();
        for (int i = 0; i < 30; i++)
        {
            var sw3 = Stopwatch.StartNew();
            using (var b = new Bitmap(elemRect.Width, elemRect.Height))
            using (var g = Graphics.FromImage(b)) { } // 只分配+建 Graphics，不拷
            sw3.Stop();
            allocOnly.Add(sw3.Elapsed.TotalMilliseconds);
            await Task.Delay(20);
        }
        Stats("Q6b 纯分配 Bitmap+Graphics(170x30)", allocOnly);

        var pooled = new List<double>();
        using (var pb = new Bitmap(elemRect.Width, elemRect.Height))
        using (var pg = Graphics.FromImage(pb))
        {
            for (int i = 0; i < 2; i++) pg.CopyFromScreen(elemRect.Left, elemRect.Top, 0, 0, elemRect.Size);
            for (int i = 0; i < 30; i++)
            {
                var sw4 = Stopwatch.StartNew();
                pg.CopyFromScreen(elemRect.Left, elemRect.Top, 0, 0, elemRect.Size);
                sw4.Stop();
                pooled.Add(sw4.Elapsed.TotalMilliseconds);
                await Task.Delay(20);
            }
        }
        Stats("Q6b CopyFromScreen 池化(170x30)", pooled);

        var pooledFull = new List<double>();
        using (var pb2 = new Bitmap(fullRect.Width, fullRect.Height))
        using (var pg2 = Graphics.FromImage(pb2))
        {
            for (int i = 0; i < 2; i++) pg2.CopyFromScreen(fullRect.Left, fullRect.Top, 0, 0, fullRect.Size);
            for (int i = 0; i < 30; i++)
            {
                var sw5 = Stopwatch.StartNew();
                pg2.CopyFromScreen(fullRect.Left, fullRect.Top, 0, 0, fullRect.Size);
                sw5.Stop();
                pooledFull.Add(sw5.Elapsed.TotalMilliseconds);
                await Task.Delay(20);
            }
        }
        Stats($"Q6b CopyFromScreen 池化(整窗{fullRect.Width}x{fullRect.Height})", pooledFull);

        Console.WriteLine("POC 完成");
    }
}
