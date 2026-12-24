$src = @'
using System;
using System.Runtime.InteropServices;
public static class DxgiProbeWmi {
    [DllImport("dxgi.dll")]
    public static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr f);
    [DllImport("d3d11.dll", EntryPoint="D3D11CreateDevice")]
    public static extern int D3D11CreateDevice(IntPtr a, uint t, uint s, uint f, IntPtr fl, uint n, uint v, out IntPtr dev, out IntPtr lv, out IntPtr ctx);
    public static string Probe(string name, string guidStr) {
        Guid g = new Guid(guidStr); IntPtr f;
        int hr = CreateDXGIFactory1(ref g, out f);
        return name + " hr=0x" + hr.ToString("X8") + " ptr=0x" + f.ToString("X");
    }
    public static string Dev() {
        IntPtr d, lv, ctx;
        int h2 = D3D11CreateDevice(IntPtr.Zero, 1, 0, 0x20, IntPtr.Zero, 0, 7, out d, out lv, out ctx);
        string r = "Dev hr=0x" + h2.ToString("X8") + " fl=" + lv.ToString();
        if (h2 >= 0 && d != IntPtr.Zero) {
            Guid gi = new Guid("54ec77fa-1377-4426-b659-1f1240085a71");
            IntPtr g2;
            int q = Marshal.QueryInterface(d, ref gi, out g2);
            r += " QI_IDXGIDevice hr=0x" + q.ToString("X8");
        }
        return r;
    }
}
'@
Add-Type -TypeDefinition $src
$pid2 = $PID
$log = Join-Path $PSScriptRoot 'dxgi_probe_wmi.out'
"[$pid2] $([DateTime.Now].ToString('HH:mm:ss'))" | Out-File $log -Encoding utf8
[DxgiProbeWmi]::Probe("Factory", "b0f5a861-35cb-4cdf-9c1d-89f6de079bd0") | Out-File $log -Append -Encoding utf8
[DxgiProbeWmi]::Probe("Factory1", "770aae78-f26f-4dba-a829-e25e7c26d3bf") | Out-File $log -Append -Encoding utf8
[DxgiProbeWmi]::Probe("IUnknown", "00000000-0000-0000-C000-000000000046") | Out-File $log -Append -Encoding utf8
[DxgiProbeWmi]::Dev() | Out-File $log -Append -Encoding utf8
