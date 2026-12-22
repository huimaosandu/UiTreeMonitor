// UIA 底层封装：直接基于 UIAutomationClient COM + Axe.Windows DesktopElement 遍历树
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Axe.Windows.Core.Bases;
using Axe.Windows.Desktop.UIAutomation;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>
/// Axe.Windows 桌面 UIA 封装。
/// 用法：必须在 STA 线程内调用（每个监控任务/捕获线程各自 new 一个实例）。
/// 采用 UIAutomationClient COM（与 Axe.Windows 同款 interop 程序集）遍历，
/// 元素用 Axe.Windows DesktopElement 包装为 A11yElement 读取属性。
/// </summary>
public sealed class UiaSession : IDisposable
{
    private readonly CUIAutomation _comRoot;
    private readonly IUIAutomation _uia;
    private readonly IUIAutomationTreeWalker _walker;
    private readonly DesktopDataContext? _context;

    private UiaSession(CUIAutomation comRoot, IUIAutomation uia, DesktopDataContext? context)
    {
        _comRoot = comRoot;
        _uia = uia;
        _walker = uia.ControlViewWalker;
        _context = context;
    }

    /// <summary>当前线程必须是 STA（UIA COM 要求）。</summary>
    public static UiaSession Create()
    {
        var thread = Thread.CurrentThread;
        if (thread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("UiaSession 必须在 STA 线程创建（UIA COM 要求）");

        var comRoot = UiaGateway.CreateCom(); // 20261222 收口：全仓唯一工厂（UiaGateway）
        IUIAutomation uia = (IUIAutomation)comRoot;
        return new UiaSession(comRoot, uia, context: null);
    }

    /// <summary>
    /// 原生 COM 预热 UIA（进程内第一次 UIA 调用走这里，只允许走原生通道）。
    /// ★ 20261222 RCA：绝不能用旧托管桥 System.Windows.Automation 预热——它把旧 shim
    ///   UIAutomationClient.dll 加载进进程后，此后所有原生 COM 通道（含 axe）对 hwnd 元素的
    ///   Name 一律降级为窗口标题（Shell_TrayWnd 无标题 → 任务栏树根显示成 class 名，
    ///   provider 给的 Name='任务栏' 丢失；E5 单变量实锤：摸一次托管桥后三通道全灭）。
    /// </summary>
    public static void WarmUpNative()
    {
        var comRoot = UiaGateway.CreateCom(); // 20261222 收口：全仓唯一工厂（UiaGateway）
        try
        {
            var uia = (IUIAutomation)comRoot;
            var _ = uia.GetRootElement();
        }
        finally
        {
            try { Marshal.FinalReleaseComObject(comRoot); } catch { }
        }
    }

    /// <summary>从窗口句柄获取根元素（包装为 A11yElement）。</summary>
    public A11yElement? GetRootFromHandle(IntPtr hwnd)
    {
        try
        {
            var uiaElement = _uia.ElementFromHandle(hwnd);
            if (uiaElement == null) return null;
            return new DesktopElement(uiaElement, keepElement: true, setMembers: true);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>获取指定元素在 ControlView 中的第一个子元素。</summary>
    public A11yElement? GetFirstChild(A11yElement parent)
    {
        var uiaParent = parent.PlatformObject as IUIAutomationElement;
        if (uiaParent == null) return null;
        try
        {
            var child = _walker.GetFirstChildElement(uiaParent);
            return child == null ? null : new DesktopElement(child, keepElement: true, setMembers: true);
        }
        catch { return null; }
    }

    /// <summary>获取指定元素的下一个兄弟元素。</summary>
    public A11yElement? GetNextSibling(A11yElement element)
    {
        var uiaEl = element.PlatformObject as IUIAutomationElement;
        if (uiaEl == null) return null;
        try
        {
            var next = _walker.GetNextSiblingElement(uiaEl);
            return next == null ? null : new DesktopElement(next, keepElement: true, setMembers: true);
        }
        catch { return null; }
    }

    /// <summary>获取指定元素的父元素。</summary>
    public A11yElement? GetParent(A11yElement element)
    {
        var uiaEl = element.PlatformObject as IUIAutomationElement;
        if (uiaEl == null) return null;
        try
        {
            var parent = _walker.GetParentElement(uiaEl);
            return parent == null ? null : new DesktopElement(parent, keepElement: true, setMembers: true);
        }
        catch { return null; }
    }

    /// <summary>XAML 岛下钻：从起点向下找"点在矩形内"的最深 ControlView 后代（深度≤maxDepth）。
    /// ElementFromPoint 在 Win11 任务栏/开始菜单等 XAML 岛上穿不透（实测 WPF/raw 双通道都只回
    /// 岛外壳，如 Shell_TrayWnd Pane，supported=[]），真按钮只有树遍历可见——观察捕获与录制端
    /// 语义探测（②½）同一根因同一修法。起点即最深命中（无更深后代）返回 null，调用方沿用原捕获。</summary>
    public A11yElement? FindDeepestAtPoint(A11yElement start, int x, int y, int maxDepth = 6)
    {
        A11yElement? deepest = null;
        var cur = start;
        for (var depth = 0; depth < maxDepth && cur is not null; depth++)
        {
            A11yElement? next = null;
            var child = GetFirstChild(cur);
            while (child is not null && next is null)
            {
                try
                {
                    var r = child.BoundingRectangle;
                    if (x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom) next = child;
                }
                catch { /* 单个孩子矩形读不到按不含点算 */ }
                if (next is null) child = GetNextSibling(child);
            }
            if (next is null) break;
            deepest = next;
            cur = next;
        }
        return deepest;
    }

    /// <summary>从屏幕坐标获取该点处的元素（鼠标捕获用）。</summary>
    public A11yElement? GetElementFromPoint(int x, int y)
    {
        try
        {
            var pt = new tagPOINT { x = x, y = y };
            var uiaElement = _uia.ElementFromPoint(pt);
            if (uiaElement == null) return null;
            return new DesktopElement(uiaElement, keepElement: true, setMembers: true);
        }
        catch (COMException)
        {
            // 该点无 UIA 元素（如桌面/遮挡），返回 null
            return null;
        }
    }

    public void Dispose()
    {
        try { Marshal.ReleaseComObject(_comRoot); } catch { /* 已释放 */ }
        GC.SuppressFinalize(this);
    }
}
