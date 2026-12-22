// UIA 原生 COM 通道唯一入口（20261222 底层统一重构阶段 A）。
// 互操作类型来自 lib\Interop.UIAutomationClient.dll（AI UIAAssemblies 同源，嵌本程序集）。
using System;
using System.Runtime.InteropServices;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>
/// UIA 原生 COM 通道唯一工厂/出口。
/// ★ 单一入口纪律：全仓只允许本文件出现 <c>new CUIAutomation()</c>——新增 UIA 调用一律走
///   本类（UiaSession/TreeSampler/LiveElementReader/SpecResolver/EventListenerCore 内部实现
///   均经这里创建通道）；出现第二处即违规（自检：grep "new CUIAutomation" src 仅 1 处）。
/// ★ 20261222 RCA：托管桥（System.Windows.Automation）进过进程后，本通道读 hwnd 元素的
///   Name 会降级为窗口标题（Shell_TrayWnd 无标题 → Name 空）——"按点/按焦点取元素"的
///   入口只准走本类的 ElementFromPoint/FocusedElement，禁止托管桥（自检：grep
///   "using System.Windows.Automation" src 仅注释可命中）。
/// </summary>
public static class UiaGateway
{
    /// <summary>创建原生 COM 根对象。各通道使用者各自持有一个（生命周期自理，与现状一致）。</summary>
    public static CUIAutomation CreateCom() => new();

    /// <summary>取 IUIAutomation 接口（等价 (IUIAutomation)CreateCom()，糖）。</summary>
    public static IUIAutomation CreateUia() => (IUIAutomation)new CUIAutomation();

    /// <summary>按屏幕坐标取元素（原生通道版 FromPoint，托管桥 AutomationElement.FromPoint 的
    /// 唯一替代出口）。失败/无命中返回 null，调用方走自己的回退语义（与现状 catch 兜底一致）。</summary>
    public static IUIAutomationElement? ElementFromPoint(int x, int y)
    {
        try { return CreateUia().ElementFromPoint(new tagPOINT { x = x, y = y }); }
        catch { return null; }  // COM 异常/目标销毁：与各通道现有 catch 兜底同语义
    }

    /// <summary>取当前焦点元素（原生通道版，托管桥 AutomationElement.FocusedElement 的
    /// 唯一替代出口）。失败返回 null（焦点窗口销毁等）。</summary>
    public static IUIAutomationElement? FocusedElement()
    {
        try { return CreateUia().GetFocusedElement(); }
        catch { return null; }
    }
}
