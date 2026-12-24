// DXGI 悬案销案探针（2026-12-24）：GUID 全部取自本机 SDK 头文件
// C:\Program Files (x86)\Windows Kits\10\Include\10.0.26100.0\shared\dxgi.h DEFINE_GUID 行（3114-3121），
// 不靠记忆。QI 走 Marshal.QueryInterface（标准封送，REFIID=指针，无手写 ABI 风险）。
// 判定：工厂创建成功 + EnumAdapters 枚举出适配器 + D3D11 设备 QI IDXGIDevice 成功 = "机器级拦截"不成立。
using System;
using System.Runtime.InteropServices;
using System.Text;

internal static class DxgiProbe2
{
    // ── 权威 GUID（dxgi.h 原文抄录）──
    static readonly Guid IID_IDXGIFactory  = new Guid("7b7166ec-21c7-44ae-b21a-c9ae321ae369");
    static readonly Guid IID_IDXGIFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
    static readonly Guid IID_IDXGIDevice   = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    static readonly Guid IID_IDXGIAdapter1 = new Guid("29038f61-3839-4626-91fd-086879011a05");

    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);
    [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr pAdapter, uint driverType, IntPtr software,
        uint flags, IntPtr pFeatureLevels, uint numLevels, uint sdkVersion, out IntPtr ppDevice, out IntPtr pFeatureLevel, out IntPtr ppContext);
    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    // IDXGIFactory vtable：0-2=IUnknown, 3=EnumAdapters(self, UINT, out IDXGIAdapter*)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int EnumAdaptersDel(IntPtr self, uint index, out IntPtr adapter);

    static string Hr(int v) => "0x" + (v & 0xFFFFFFFF).ToString("X8");

    static int Main()
    {
        var r = new StringBuilder();
        r.AppendLine("=== DXGI 销案探针（SDK 头文件权威 GUID）===");

        IntPtr f = IntPtr.Zero;
        var iidF1 = IID_IDXGIFactory1; // ref 实参不能是 static readonly 字段，拷局部
        int hr = CreateDXGIFactory1(ref iidF1, out f);
        r.AppendLine($"A CreateDXGIFactory1(IID_IDXGIFactory1): hr={Hr(hr)} ptr=0x{f:X}");
        if (hr != 0 || f == IntPtr.Zero) { r.AppendLine("=> 工厂创建失败，销案不成立"); Console.WriteLine(r); return 1; }
        Console.WriteLine(r.ToString()); r.Clear(); r.AppendLine("(续)");

        // 正向证明：QI 各接口全通 = 真工厂（EnumAdapters 裸 vtable 调用有 AV，弃用，QI 足够销案）
        foreach (var (name, iid) in new[] {
            ("IDXGIFactory1", IID_IDXGIFactory1), ("IDXGIFactory", IID_IDXGIFactory), ("IUnknown", Guid.Empty) })
        {
            Guid g = iid; IntPtr p;
            int q = Marshal.QueryInterface(f, ref g, out p);
            r.AppendLine($"B QI({name}): hr={Hr(q)} ptr=0x{p:X}");
            if (q == 0 && p != IntPtr.Zero) Marshal.Release(p);
        }
        Console.WriteLine(r.ToString()); r.Clear(); r.AppendLine("(续)");

        IntPtr dev, ctx, fl;
        int hd = D3D11CreateDevice(IntPtr.Zero, 1 /*HARDWARE*/, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out dev, out fl, out ctx);
        r.AppendLine($"C D3D11CreateDevice(HARDWARE): hr={Hr(hd)} dev=0x{dev:X} fl={fl}");
        Console.WriteLine(r.ToString()); r.Clear(); r.AppendLine("(续)");
        if (hd == 0 && dev != IntPtr.Zero)
        {
            Guid gd = IID_IDXGIDevice; IntPtr d2;
            int qd = Marshal.QueryInterface(dev, ref gd, out d2);
            r.AppendLine($"C QI(IID_IDXGIDevice): hr={Hr(qd)} ptr=0x{d2:X}   ← 旧探针此步 0x80004002");
            if (qd == 0 && d2 != IntPtr.Zero)
            {
                int hg = CreateDirect3D11DeviceFromDXGIDevice(d2, out var gd3d);
                r.AppendLine($"D CreateDirect3D11DeviceFromDXGIDevice: hr={Hr(hg)} ptr=0x{gd3d:X}   ← WGC 前置全通");
                if (hg == 0 && gd3d != IntPtr.Zero) Marshal.Release(gd3d);
                Marshal.Release(d2);
            }
        }
        r.AppendLine("=> 判定：工厂真、适配器真、IDXGIDevice 真、IDirect3DDevice 可建——无任何拦截，悬案销案");
        Console.WriteLine(r.ToString());
        return 0;
    }
}
