// WGC 快路取帧源（2026-12-24 立项，docs/截图路线方案-20261224.md 附录 + 用户确认的实施契约）：
// 截图步热路径的取帧从同步 PrintWindow（avg 8.55ms/p95 17，10ms 档数学上不可达标）换成 WGC 窗口捕获
// （GPU→CPU 读回实测 2-3.5ms，_probe/wgc_poc Q1-Q7 实测背书）。语义契约（全部 POC 实测）：
//   1) 帧跟内容变化走：池空=画面没变 → 复用上一帧（字节相同），"最新帧=该拍时刻像素"成立；
//   2) 遮挡免疫：窗口级捕获拿窗口自身合成内容，红窗盖死实测帧内零污染（Q7）；
//   3) 帧(0,0)=DWM ExtendedFrameBounds 原点（Q7 实测 722x412 与 item.Size 精确相等，client 四边余量自洽）；
//   4) 最小化 fail-closed：最小化窗口停止渲染→帧停→复用旧帧=陈旧像素违反 live 契约
//      （调用方 MinimizedReason 预检拦截；本类对 item.Closed 同样熔断，绝不返回已死会话的旧帧）。
// 降级语义（fail-closed）：WGC 任何环节失败（设备不可用/建会话失败/无首帧/窗口尺寸剧变中）→ 返回 false，
// 调用方走 PrintWindow 现有路线（契约不变）；降级原因节流记 SHOT 日志，不许静默换路。
// 实现红线（记忆教训）：COM GUID 一律抄本机 SDK 头文件（本文件逐处注明出处）；裸 vtable 槽位调用有
// AV 前科禁用——D3D 调用走 Vortice typed API，WinRT 对象取原生指针走 QI（Marshal.QueryInterface）。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace UiTreeMonitor.Core.Uia;

public static class WgcFrameSource
{
    // ── 权威 GUID（禁止凭记忆，逐处注明出处）──
    /// <summary>GraphicsCaptureItem 投影 IID：_probe/wgc_poc 实证有效（CreateForWindow OK 逐字段比对 SDK winrt idl）。</summary>
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    /// <summary>IDirect3DDxgiInterfaceAccess：SDK um/windows.graphics.directx.direct3d11.interop.h:28。</summary>
    private static readonly Guid IidDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    /// <summary>ID3D11Texture2D：SDK um/d3d11.idl:1235。</summary>
    private static readonly Guid IidId3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }

    /// <summary>SDK um/windows.graphics.directx.direct3d11.interop.h:28-32：GetInterface(REFIID, void**)。</summary>
    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig] int GetInterface(ref Guid iid, out IntPtr ppv);
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int cb);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private const int DwmwaExtendedFrameBounds = 9; // DWMWA_EXTENDED_FRAME_BOUNDS（物理像素，去阴影）

    // ── 进程级单例设备（预热进程冷启动；失败一次即全局熔断，永久降级 PrintWindow）──
    private static readonly object Gate = new();
    private static readonly Dictionary<IntPtr, WgcSession> Sessions = new();
    private static ID3D11Device? _device;
    private static IDirect3DDevice? _winrtDevice;
    private static bool _deviceFailed;
    private const int MaxSessions = 4; // 会话缓存上限：溢出淘汰最早创建（多目标任务同时监控远低于此）

    /// <summary>WGC 快路总开关（默认关）。关=所有入口直接返回失败走 PrintWindow（零副作用）——
    /// 单元测试不得建真 D3D 设备/捕获会话（实测：xunit 并行下 flaky）；只有真 App 宿主在启动时打开
    /// （App.xaml.cs 静态构造）。这也让单测天然覆盖"WGC 关闭→PrintWindow 降级"分支。</summary>
    public static bool WarmupEnabled { get; set; }

    /// <summary>预热 D3D 设备+WinRT 桥（进程冷启动 20-40ms 移出热路径）。失败=本机 WGC 不可用（远端会话/无 GPU），
    /// 置全局熔断后所有调用方永久走 PrintWindow。best-effort：供循环启动前调用。</summary>
    public static bool WarmupDevice()
    {
        if (!WarmupEnabled) return false;
        lock (Gate) { try { return EnsureDeviceLocked(); } catch { return false; } }
    }

    /// <summary>预热指定窗口的捕获会话（建会话+等首帧 ~50-100ms 移出热路径）。best-effort：失败静默，
    /// 真拍时按降级路径处理。</summary>
    public static void WarmupSession(IntPtr hwnd)
    {
        if (!WarmupEnabled) return;
        try
        {
            lock (Gate)
            {
                if (_deviceFailed || Sessions.ContainsKey(hwnd)) return;
                if (!EnsureDeviceLocked()) return;
                if (WgcSession.TryCreate(hwnd, _device!, _winrtDevice!, out var s, out _))
                {
                    Sessions[hwnd] = s;
                    TrimSessionsLocked();
                }
            }
        }
        catch { /* best-effort：真拍时降级 */ }
    }

    /// <summary>取"最新整帧"裁出元素矩形（屏幕物理像素）。成功返回裁剪 Bitmap（调用方处置）；
    /// 失败返回 false+原因（调用方降级 PrintWindow）。线程模型：Gate 全局串行（与旧 _canvasGate 同语义）。</summary>
    public static bool TryGetElementBitmap(IntPtr hwnd, Rectangle elementRect, out Bitmap shot, out string reason)
    {
        shot = null!; reason = "";
        if (hwnd == IntPtr.Zero) { reason = "hwnd 为空"; return false; }
        if (!WarmupEnabled) { reason = "WGC 未启用（WarmupEnabled=false）"; return false; }
        lock (Gate)
        {
            try
            {
                if (!EnsureDeviceLocked()) { reason = "WGC 设备不可用"; return false; }
                if (!Sessions.TryGetValue(hwnd, out var s) || s.Closed)
                {
                    s?.Dispose();
                    Sessions.Remove(hwnd);
                    if (!WgcSession.TryCreate(hwnd, _device!, _winrtDevice!, out s, out reason))
                        return LogFallback(hwnd, reason);
                    Sessions[hwnd] = s!; // 20261224 修复：miss 路径新建的会话必须写回缓存——此前只建不存，
                    TrimSessionsLocked(); // 每拍 miss→重建 ~24ms，5ms 档崩到 184/5000（串行靠 WarmupSession 预写缓存掩盖）
                }
                return s!.TryGetElementBitmap(elementRect, out shot, out reason) || LogFallback(hwnd, reason);
            }
            catch (Exception ex)
            {
                // WinRT/D3D 异常一律降级，不外抛污染采集循环（异常穿透=拍距塌方，比失败更坏）
                return LogFallback(hwnd, $"WGC 异常: {ex.Message}");
            }
        }
    }

    /// <summary>目标窗口更换后释放旧会话（外部已知 hwnd 失效时调用；不调用也由 MaxSessions 淘汰兜底）。</summary>
    public static void DisposeSession(IntPtr hwnd)
    {
        lock (Gate)
        {
            if (Sessions.Remove(hwnd, out var s)) s.Dispose();
        }
    }

    private static bool EnsureDeviceLocked()
    {
        if (_device != null) return true;
        if (_deviceFailed) return false;
        try
        {
            // 硬件优先，WARP 兜底（远端会话/无独显机器：读回慢但功能可用）
            foreach (var type in new[] { DriverType.Hardware, DriverType.Warp })
            {
                IDXGIAdapter? adapter = null; // 显式类型化解 null（重载二义性）
                var hr = D3D11.D3D11CreateDevice(adapter, type, DeviceCreationFlags.BgraSupport,
                    (FeatureLevel[]?)null, out ID3D11Device? dev, out FeatureLevel _);
                if (hr.Failure || dev == null) continue;
                _device = dev;
                break;
            }
            if (_device == null)
                throw new InvalidOperationException("D3D11CreateDevice 硬件与 WARP 均失败");
            using var dxgi = _device.QueryInterface<IDXGIDevice>();
            var bridgeHr = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var devPtr);
            if (bridgeHr < 0)
                throw new InvalidOperationException($"CreateDirect3D11DeviceFromDXGIDevice hr=0x{bridgeHr:X8}");
            _winrtDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(devPtr);
            return true;
        }
        catch (Exception ex)
        {
            _deviceFailed = true;
            AppLog.Write("SHOT", $"WGC 设备初始化失败→本机永久降级 PrintWindow: {ex.Message}");
            return false;
        }
    }

    // 降级日志节流：同一 hwnd 同一原因每 5s 至多一行（10ms 档持续降级时 1 行/拍会淹日志）
    private static readonly Dictionary<IntPtr, (string Reason, DateTime Last)> _fallbackLog = new();

    /// <summary>会话缓存溢出淘汰最早创建（Gate 锁内调用）。</summary>
    private static void TrimSessionsLocked()
    {
        while (Sessions.Count > MaxSessions)
        {
            IntPtr oldest = default;
            long oldestTick = long.MaxValue;
            foreach (var (hwnd, s) in Sessions)
            {
                if (s.CreatedTick < oldestTick) { oldestTick = s.CreatedTick; oldest = hwnd; }
            }
            if (Sessions.Remove(oldest, out var s0)) s0.Dispose();
        }
    }

    private static bool LogFallback(IntPtr hwnd, string reason)
    {
        var now = DateTime.Now;
        if (_fallbackLog.TryGetValue(hwnd, out var prev) && prev.Reason == reason && (now - prev.Last).TotalSeconds < 5)
            return false;
        _fallbackLog[hwnd] = (reason, now);
        AppLog.Write("SHOT", $"WGC→PrintWindow 降级 (hwnd {hwnd}): {reason}");
        return false;
    }

    // ══════════════════ 单窗口会话 ══════════════════
    private sealed class WgcSession : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly GraphicsCaptureItem _item;
        private readonly Direct3D11CaptureFramePool _pool;
        private readonly GraphicsCaptureSession _session;
        private readonly ID3D11Device _device;          // 共享（进程级单例），不 Dispose
        private readonly IDirect3DDevice _winrtDevice;  // 共享，不 Dispose
        private readonly ID3D11DeviceContext _ctx;      // device.ImmediateContext 共享，不 Dispose
        private ID3D11Texture2D _staging;               // 本会话所有
        private Bitmap? _lastFull;                      // 最近一次读回的整帧（池空复用=画面没变）
        private byte[] _rowBuf = Array.Empty<byte>();
        private Rectangle _frameBounds;                 // ExtendedFrameBounds（帧(0,0) 屏幕物理坐标，逐拍刷新）
        internal readonly long CreatedTick = Environment.TickCount64; // MaxSessions 淘汰序
        public bool Closed { get; private set; }

        private WgcSession(IntPtr hwnd, GraphicsCaptureItem item, Direct3D11CaptureFramePool pool,
            GraphicsCaptureSession session, ID3D11Device device, IDirect3DDevice winrtDevice,
            ID3D11Texture2D staging, Rectangle frameBounds)
        {
            _hwnd = hwnd; _item = item; _pool = pool; _session = session;
            _device = device; _winrtDevice = winrtDevice; _staging = staging; _frameBounds = frameBounds;
            _ctx = device.ImmediateContext;
            item.Closed += OnItemClosed;
        }

        private void OnItemClosed(GraphicsCaptureItem sender, object args)
        {
            Closed = true;
            // 20261224 并行丢帧归因埋点：Closed 触发时刻/线程/会话年龄（池化后槽位线程建的会话仍逐轮判死，机制未定位）
            AppLog.Write("SHOT", $"[归因] item.Closed 触发: hwnd={_hwnd} 会话年龄={Environment.TickCount64 - CreatedTick}ms 线程={Environment.CurrentManagedThreadId}");
        }

        /// <summary>建会话+等首帧（首帧读回后才算成功——绝不返回"还没画过一帧"的会话）。</summary>
        public static bool TryCreate(IntPtr hwnd, ID3D11Device device, IDirect3DDevice winrtDevice, out WgcSession? session, out string reason)
        {
            session = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!TryGetExtendedFrameBounds(hwnd, out var bounds, out reason)) return false;

            GraphicsCaptureItem? item = null;
            Direct3D11CaptureFramePool? pool = null;
            GraphicsCaptureSession? cap = null;
            ID3D11Texture2D? staging = null;
            try
            {
                item = CreateItemForWindow(hwnd);
                pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                    winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
                cap = pool.CreateCaptureSession(item);
                try { cap.IsBorderRequired = false; } catch { } // Win11 生效；不支持的系统黄框（不影响像素正确性）
                try { cap.IsCursorCaptureEnabled = false; } catch { }
                cap.StartCapture();
                staging = CreateStaging(device, bounds.Width, bounds.Height);

                session = new WgcSession(hwnd, item, pool, cap, device, winrtDevice, staging, bounds);
                item = null; pool = null; cap = null; staging = null; // 所有权移交 session

                // 等首帧（会话启动立即产首帧；等不到=目标无渲染内容，失败收场）
                Direct3D11CaptureFrame? first = null;
                var t0 = Environment.TickCount64;
                while (Environment.TickCount64 - t0 < 300)
                {
                    while (session._pool.TryGetNextFrame() is { } f) { first?.Dispose(); first = f; }
                    if (first != null) break;
                    Thread.Sleep(10);
                }
                if (first == null)
                {
                    session.Dispose();
                    session = null;
                    reason = "会话建立后 300ms 无首帧（目标无渲染内容？）";
                    return false;
                }
                using (first)
                {
                    if (first.ContentSize.Width != bounds.Width || first.ContentSize.Height != bounds.Height)
                    {
                        session.Dispose();
                        session = null;
                        reason = $"首帧尺寸 {first.ContentSize.Width}x{first.ContentSize.Height} ≠ ExtendedFrameBounds {bounds.Width}x{bounds.Height}（帧原点契约失效）";
                        return false;
                    }
                    session.ReadbackIntoCache(first);
                }
                ProfileProbe.Add("截图.WGC建会话", sw.ElapsedMilliseconds);
                AppLog.Write("SHOT", $"WGC 会话建立: hwnd={hwnd} 帧 {bounds.Width}x{bounds.Height}（{sw.ElapsedMilliseconds:F0}ms 含首帧读回）[归因] 建于线程={Environment.CurrentManagedThreadId}");
                return true;
            }
            catch (Exception ex)
            {
                session?.Dispose();
                // 投影类 GraphicsCaptureItem 无 Dispose——COM 生命周期由 RCW/GC 管理
                pool?.Dispose();
                cap?.Dispose();
                staging?.Dispose();
                reason = $"建会话失败: {ex.Message}";
                return false;
            }
        }

        public bool TryGetElementBitmap(Rectangle elementRect, out Bitmap shot, out string reason)
        {
            shot = null!; reason = "";
            if (Closed) { reason = "目标窗口已关闭"; return false; }
            if (!RefreshBoundsIfNeeded(out reason)) return false;

            // 元素矩形→帧内坐标（帧(0,0)=ExtendedFrameBounds 原点，Q7 实测契约）
            var crop = new Rectangle(elementRect.X - _frameBounds.X, elementRect.Y - _frameBounds.Y, elementRect.Width, elementRect.Height);
            if (crop.X < 0 || crop.Y < 0 || crop.Right > _frameBounds.Width || crop.Bottom > _frameBounds.Height)
            {
                reason = $"元素矩形超出帧范围（元素 {elementRect.Left},{elementRect.Top} {elementRect.Width}x{elementRect.Height} / 帧 {_frameBounds.Left},{_frameBounds.Top} {_frameBounds.Width}x{_frameBounds.Height}）";
                return false;
            }

            // drain 取最新帧；池空=画面没变→复用 _lastFull（POC Q4 实测语义）
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Direct3D11CaptureFrame? last = null;
            while (_pool.TryGetNextFrame() is { } f) { last?.Dispose(); last = f; }
            using (last)
            {
                if (last != null)
                {
                    if (last.ContentSize.Width != _frameBounds.Width || last.ContentSize.Height != _frameBounds.Height)
                    {
                        // 边界刷新已按新尺寸重建，但帧流水线还在旧尺寸（窗口缩放进行中）：本拍降级，下一拍恢复
                        reason = "窗口尺寸变化中";
                        return false;
                    }
                    ReadbackIntoCache(last);
                }
                if (_lastFull == null)
                {
                    reason = "尚无可用帧（尺寸变化后未产新帧）";
                    return false;
                }
                shot = _lastFull.Clone(crop, PixelFormat.Format32bppArgb);
                ProfileProbe.Add("截图.WGC取帧", sw.ElapsedMilliseconds);
                return true;
            }
        }

        /// <summary>逐拍刷新 ExtendedFrameBounds：窗口移动改原点（crop 需跟手）；尺寸变了重建 staging+pool。</summary>
        private bool RefreshBoundsIfNeeded(out string reason)
        {
            if (!TryGetExtendedFrameBounds(_hwnd, out var now, out reason)) return false;
            var sizeChanged = now.Width != _frameBounds.Width || now.Height != _frameBounds.Height;
            _frameBounds = now;
            if (!sizeChanged) return true;
            return RecreateForSize(out reason);
        }

        private bool RecreateForSize(out string reason)
        {
            reason = "";
            try
            {
                _pool.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    2, new SizeInt32(_frameBounds.Width, _frameBounds.Height));
                _staging.Dispose();
                _staging = CreateStaging(_device, _frameBounds.Width, _frameBounds.Height);
                _lastFull?.Dispose();
                _lastFull = null;
                AppLog.Write("SHOT", $"WGC 会话重建（窗口尺寸变化）: hwnd={_hwnd} → {_frameBounds.Width}x{_frameBounds.Height}");
                return true;
            }
            catch (Exception ex)
            {
                reason = $"尺寸变化重建失败: {ex.Message}";
                return false;
            }
        }

        // 读回：frame.Surface → QI IDirect3DDxgiInterfaceAccess → ID3D11Texture2D → CopyResource(staging) → Map 逐行拷入缓存
        private void ReadbackIntoCache(Direct3D11CaptureFrame frame)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var inspectable = ((IWinRTObject)frame.Surface).NativeObject.ThisPtr;
            var iidAccess = IidDirect3DDxgiInterfaceAccess;
            var qiHr = Marshal.QueryInterface(inspectable, ref iidAccess, out var accessPtr);
            if (qiHr < 0) throw new InvalidOperationException($"Surface QI IDirect3DDxgiInterfaceAccess hr=0x{qiHr:X8}");
            try
            {
                // GetObjectForIUnknown 增引（RCW 持有）；配对：ReleaseComObject(access) + Marshal.Release(accessPtr)
                var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(accessPtr);
                try
                {
                    IntPtr texPtr;
                    var iidTex = IidId3D11Texture2D;
                    var giHr = access.GetInterface(ref iidTex, out texPtr);
                    if (giHr < 0) throw new InvalidOperationException($"GetInterface(ID3D11Texture2D) hr=0x{giHr:X8}");
                    ReadTextureIntoCache(texPtr);
                }
                finally { Marshal.ReleaseComObject(access); }
            }
            finally
            {
                Marshal.Release(accessPtr);
            }
            ProfileProbe.Add("截图.WGC读回", sw.ElapsedMilliseconds);
        }

        /// <summary>texPtr 引用归本方法处置：CopyResource→Map→逐行拷入 _lastFull 缓存。</summary>
        private void ReadTextureIntoCache(IntPtr texPtr)
        {
            using var tex = new ID3D11Texture2D(texPtr); // 拥有 GetInterface 返回的引用
            _ctx.CopyResource(_staging, tex);
            var mapped = _ctx.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                _lastFull ??= new Bitmap(_frameBounds.Width, _frameBounds.Height, PixelFormat.Format32bppArgb);
                var bounds = new Rectangle(0, 0, _frameBounds.Width, _frameBounds.Height);
                var data = _lastFull.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = Math.Min((int)mapped.RowPitch, data.Stride);
                    if (_rowBuf.Length < rowBytes) _rowBuf = new byte[rowBytes];
                    for (int y = 0; y < bounds.Height; y++)
                    {
                        Marshal.Copy(mapped.DataPointer + y * (int)mapped.RowPitch, _rowBuf, 0, rowBytes);
                        Marshal.Copy(_rowBuf, 0, (IntPtr)((long)data.Scan0 + y * data.Stride), data.Stride);
                    }
                }
                finally { _lastFull.UnlockBits(data); }
            }
            finally { _ctx.Unmap(_staging, 0); }
        }

        public void Dispose()
        {
            _item.Closed -= OnItemClosed;
            _session.Dispose();
            _pool.Dispose();
            // GraphicsCaptureItem 投影类无 Dispose——RCW/GC 管理
            _staging.Dispose();
            _lastFull?.Dispose();
            // 共享对象不 Dispose：_device / _winrtDevice / _ctx（ImmediateContext 归属 device，进程级复用）
        }

        private static ID3D11Texture2D CreateStaging(ID3D11Device device, int width, int height)
            => device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None,
            });

        private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
        {
            var interop = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            var iid = IidGraphicsCaptureItem;
            var ptr = interop.CreateForWindow(hwnd, ref iid);
            try { return GraphicsCaptureItem.FromAbi(ptr); }
            finally { Marshal.Release(ptr); }
        }
    }

    private static bool TryGetExtendedFrameBounds(IntPtr hwnd, out Rectangle bounds, out string reason)
    {
        reason = "";
        bounds = default;
        var hr = DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out var r, Marshal.SizeOf<RECT>());
        if (hr != 0 || r.Right <= r.Left || r.Bottom <= r.Top)
        {
            reason = $"DwmGetWindowAttribute(ExtendedFrameBounds) hr=0x{hr:X8}（窗口无效？）";
            return false;
        }
        bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        return true;
    }
}
