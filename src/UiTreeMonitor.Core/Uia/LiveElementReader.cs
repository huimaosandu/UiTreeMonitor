// 直读路线采样器：首拍全树锚定 → 缓存子索引路径 → 每拍按路径下行直读 live 元素属性
// （uamcp watch 同款契约：元素解析一次，后续只读 live 属性不抓树；失效走重锚，不猜）
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Sampler;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>直读路线：解决"每拍全树捕获吃掉采样节拍"的路线问题——
/// 监控只需要一个控件的少量属性值，却为它付整棵树的 COM 往返（实测 Qt 窗 ~0.6s/拍）。
/// 锚定物 = 根→节点的子索引路径（首拍全树定位的产物）；每拍下行取 live 元素，
/// 叶节点身份校验（ControlType+AutomationId，watch 同款）不符即失效 → 调用方清锚重锚。
/// 必须在 STA 线程内调用（UIA COM 要求，与 TreeSampler 同纪律）。</summary>
public static class LiveElementReader
{
    // UIA Pattern Id（UIAutomationClient 常量，见 TreeSampler.ControlTypes 同源口径）
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_RangeValuePatternId = 10003;
    private const int UIA_TogglePatternId = 10004;

    /// <summary>从快照树推导 根→nodeId 的子索引路径（锚定产物，跨拍复用）。
    /// 节点不在父 Children 里（树被并发改）返回空数组——调用方按锚定失败处理。</summary>
    public static int[] IndexPathOf(TreeSnapshot tree, int nodeId)
    {
        var chain = new List<int>();
        var cur = nodeId;
        while (tree.Nodes.TryGetValue(cur, out var node))
        {
            if (node.ParentId == -1) break;
            if (!tree.Nodes.TryGetValue(node.ParentId, out var parent)) return Array.Empty<int>();
            var idx = -1;
            for (var i = 0; i < parent.Children.Count; i++)
                if (parent.Children[i] == node.Id) { idx = i; break; }
            if (idx < 0) return Array.Empty<int>();
            chain.Add(idx);
            cur = parent.Id;
        }
        chain.Reverse();
        return chain.ToArray();
    }

    /// <summary>按结构路径下行取 live 元素（ControlView）：每层一次 COM 往返，深度通常 ≤7
    /// （对比全树数百节点）。窗口句柄失效/路径失效返回 null+原因——调用方清锚重锚，不静默换元素。</summary>
    public static (IUIAutomationElement? Element, string Reason) FindByIndexPath(IntPtr hwnd, int[] indexPath)
    {
        if (hwnd == IntPtr.Zero) return (null, "窗口句柄无效");
        var com = UiaGateway.CreateCom(); // 20261222 收口：全仓唯一工厂（UiaGateway）
        try
        {
            var uia = (IUIAutomation)com;
            var el = uia.ElementFromHandle(hwnd);
            if (el is null) return (null, "ElementFromHandle 返回空（窗口已关？）");
            var walker = uia.ControlViewWalker;
            for (var depth = 0; depth < indexPath.Length; depth++)
            {
                el = walker.GetFirstChildElement(el);
                for (var i = 0; i < indexPath[depth] && el is not null; i++)
                    el = walker.GetNextSiblingElement(el);
                if (el is null)
                    return (null, $"结构路径失效（第 {depth + 1} 层子索引 {indexPath[depth]} 不存在）");
            }
            return (el, "");
        }
        catch (Exception ex)
        {
            return (null, $"COM 读取失败: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { System.Runtime.InteropServices.Marshal.ReleaseComObject(com); } catch { }
        }
    }

    /// <summary>叶节点身份校验（watch 同款：ControlType+AutomationId；期望为空跳过该维度）。
    /// 结构路径命中了别的控件（兄弟增删后错位）时返回 false——不拿陌生元素的变化当监控证据。</summary>
    public static bool IdentityMatches(IUIAutomationElement el, string? controlType, string? automationId)
    {
        if (!string.IsNullOrEmpty(controlType))
        {
            try
            {
                if (TreeSampler.ControlTypeName((int)el.CurrentControlType) != controlType) return false;
            }
            catch { return false; }
        }
        if (!string.IsNullOrEmpty(automationId))
        {
            try
            {
                if (el.CurrentAutomationId != automationId) return false;
            }
            catch { return false; }
        }
        return true;
    }

    /// <summary>解析并返回 ValuePattern 指针（供调用方跨拍缓存：锚定元素不变时复用同一指针，
    /// 省掉每拍 GetCurrentPattern 的一次跨进程往返——50ms 配置下它是拍距的主要成分之一）。
    /// 元素失效时调用方随元素一并弃用缓存指针。</summary>
    public static (IUIAutomationValuePattern? Pattern, string Reason) ResolveValuePattern(IUIAutomationElement el)
    {
        try
        {
            return (el.GetCurrentPattern(UIA_ValuePatternId) as IUIAutomationValuePattern, "");
        }
        catch (Exception ex)
        {
            return (null, $"GetCurrentPattern 失败: {ex.GetType().Name}（元素可能已销毁）");
        }
    }

    /// <summary>直读一个属性。读失败/不支持时 error 带原因（fail-closed：不静默落空值——
    /// 空值会被当成真数据写进 CSV 污染序列）。兼容两种写法：短名（Value）与 Pattern 路径（ValuePattern.Value）。
    /// valuePattern=调用方缓存的 ValuePattern 指针（ResolveValuePattern 产物），非空时 Value 类属性直接用它读。</summary>
    public static (string? Value, string Error) ReadLive(IUIAutomationElement el, string property)
        => ReadLive(el, property, valuePattern: null);

    public static (string? Value, string Error) ReadLive(IUIAutomationElement el, string property, IUIAutomationValuePattern? valuePattern)
    {
        try
        {
            switch (property)
            {
                case UiProperties.Value or "ValuePattern.Value":
                    if (valuePattern is not null)
                        return (valuePattern.CurrentValue, "");
                    if (el.GetCurrentPattern(UIA_ValuePatternId) is IUIAutomationValuePattern p)
                        return (p.CurrentValue, "");
                    return (null, "目标元素不支持 ValuePattern");
                case UiProperties.RangeValue or "RangeValuePattern.Value":
                    if (el.GetCurrentPattern(UIA_RangeValuePatternId) is IUIAutomationRangeValuePattern rv)
                        return (rv.CurrentValue.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
                    return (null, "目标元素不支持 RangeValuePattern");
                case UiProperties.ToggleState or "TogglePattern.ToggleState":
                    if (el.GetCurrentPattern(UIA_TogglePatternId) is IUIAutomationTogglePattern tg)
                        return (((int)tg.CurrentToggleState) switch
                        {
                            1 => "On",
                            2 => "Indeterminate",
                            _ => "Off",
                        }, "");
                    return (null, "目标元素不支持 TogglePattern");
                case UiProperties.Name:
                    return (el.CurrentName, "");
                case UiProperties.IsEnabled:
                    return (el.CurrentIsEnabled != 0 ? "True" : "False", "");
                case UiProperties.ItemStatus:
                    return (el.CurrentItemStatus, "");
                case UiProperties.HelpText:
                    return (el.CurrentHelpText, "");
                default:
                    return (null, $"直读路线不支持属性 {property}（支持的：Value/RangeValue/ToggleState/Name/IsEnabled/ItemStatus/HelpText 或对应 Pattern 全名）");
            }
        }
        catch (Exception ex)
        {
            return (null, $"读取失败: {ex.GetType().Name}（元素可能已销毁）");
        }
    }

    /// <summary>读 live 包围矩形（同步截图用），"l,t,r,b"；读不到返回 null。</summary>
    public static string? ReadRect(IUIAutomationElement el)
    {
        try
        {
            var r = el.CurrentBoundingRectangle;
            return $"{r.left},{r.top},{r.right},{r.bottom}";
        }
        catch { return null; }
    }
}
