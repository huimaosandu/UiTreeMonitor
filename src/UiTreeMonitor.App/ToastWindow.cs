// Windows 弹窗通知（录制任务通知步骤）：右下角自绘 toast，自动消失、点击关闭、多条向上堆叠
// 不走 UWP toast（需 TFM 升级 + 快捷方式安装），零依赖；主线程 Dispatcher 上创建
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace UiTreeMonitor.App;

/// <summary>右下角通知气泡：深色卡片 + 左侧强调条，默认 4 秒自动消失（可自定义秒数，0=常驻直到点击），
/// 点击任意处关闭，多条纵向堆叠。</summary>
public sealed class ToastWindow : Window
{
    private const int WidthPx = 320;
    private const int Gap = 10;          // 堆叠间距
    private const int MarginFromEdge = 16;

    private static readonly List<ToastWindow> Active = new();
    private readonly DispatcherTimer? _timer;

    public ToastWindow(string title, string text, int autoCloseSec = 4, string level = UiTreeMonitor.Core.Models.NotifyLevels.Info)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = WidthPx;
        SizeToContent = SizeToContent.Height;

        // 卡片：圆角、投影、左侧强调条；20261231 用户指令——成功/失败/警告改为**背景色**区分（不再只改标题文字色），
        // 信息保持深色卡片+蓝色强调条；各背景用深色调保证白字可读。
        var (cardBg, accentColor, titleColor, bodyColor) = level switch
        {
            UiTreeMonitor.Core.Models.NotifyLevels.Success =>
                (Color.FromRgb(0x16, 0x5C, 0x3A), Color.FromRgb(0x4A, 0xDE, 0x80), Colors.White, Color.FromRgb(0xDC, 0xFC, 0xE7)),
            UiTreeMonitor.Core.Models.NotifyLevels.Fail =>
                (Color.FromRgb(0x7F, 0x1D, 0x1D), Color.FromRgb(0xF8, 0x71, 0x71), Colors.White, Color.FromRgb(0xFE, 0xE2, 0xE2)),
            UiTreeMonitor.Core.Models.NotifyLevels.Warn =>
                (Color.FromRgb(0x7A, 0x45, 0x0E), Color.FromRgb(0xFB, 0xBF, 0x24), Colors.White, Color.FromRgb(0xFE, 0xF3, 0xC7)),
            _ => (Color.FromRgb(0x22, 0x22, 0x26), Color.FromRgb(0x2E, 0xA8, 0xE8), (Color)Color.FromRgb(0x2E, 0xA8, 0xE8), Color.FromRgb(0xD8, 0xD8, 0xD8)),
        };
        var accentBrush = new SolidColorBrush(accentColor);
        var accent = new Border { Width = 4, Background = accentBrush, CornerRadius = new CornerRadius(2) };
        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrEmpty(title) ? "通知" : title,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(titleColor),
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 4),
        };
        var textBlock = new TextBlock
        {
            Text = string.IsNullOrEmpty(text) ? " " : text,
            Foreground = new SolidColorBrush(bodyColor),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 96,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var card = new Border
        {
            Background = new SolidColorBrush(cardBg),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 12),
            Margin = new Thickness(6, 0, 6, 0),
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.45 },
            Child = new Grid(),
        };
        ((Grid)card.Child).ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ((Grid)card.Child).ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var textStack = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(textBlock);
        Grid.SetColumn(accent, 0);
        Grid.SetColumn(textStack, 1);
        ((Grid)card.Child).Children.Add(accent);
        ((Grid)card.Child).Children.Add(textStack);

        Content = card;
        MouseDown += (_, _) => Close();

        if (autoCloseSec > 0)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(autoCloseSec) };
            _timer.Tick += (_, _) => Close();
            _timer.Start(); // ★ DispatcherTimer 不 Start 就永不 Tick——漏了这句 toast 会常驻不关
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        RepositionAll();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _timer?.Stop();
        Active.Remove(this);
        RepositionAll();
    }

    /// <summary>显示一条通知（autoCloseSec：自动关闭秒数，0=常驻；level=NotifyLevels 四级着色；
    /// 自动堆叠：新条出现在最下方，总宽高避让任务栏）。</summary>
    public static void Show(string title, string text, int autoCloseSec = 4, string level = UiTreeMonitor.Core.Models.NotifyLevels.Info)
    {
        var toast = new ToastWindow(title, text, autoCloseSec, level);
        Active.Add(toast);
        toast.Show();
        _ = toast.Activate(); // ShowActivated=false：不抢焦点，仅刷新 Z 序
    }

    /// <summary>重排所有活动气泡：右下角对齐、自下而上堆叠（关闭后其余整体下移）。</summary>
    private static void RepositionAll()
    {
        var work = SystemParameters.WorkArea; // 已排除任务栏
        var y = work.Bottom - MarginFromEdge;
        for (var i = Active.Count - 1; i >= 0; i--)
        {
            var t = Active[i];
            var hwnd = new System.Windows.Interop.WindowInteropHelper(t).Handle;
            if (hwnd == IntPtr.Zero) continue; // 尚未初始化的那条由 OnSourceInitialized 再排
            var h = t.ActualHeight <= 0 ? 80 : t.ActualHeight;
            y -= h + Gap;
            var x = work.Right - MarginFromEdge - WidthPx;
            // SetWindowPos 用物理像素；WorkArea 是 DIP，换算 DPI 缩放
            var dpi = VisualTreeHelper.GetDpi(t);
            Interop.SetWindowPos(hwnd, IntPtr.Zero,
                (int)(x * dpi.DpiScaleX), (int)(y * dpi.DpiScaleY),
                (int)(WidthPx * dpi.DpiScaleX), (int)(h * dpi.DpiScaleY),
                Interop.SWP_NOACTIVATE | Interop.SWP_NOZORDER | Interop.SWP_SHOWWINDOW);
        }
    }

    /// <summary>SetWindowPos P/Invoke（物理像素定位，绕过 WPF DIP 换算）。</summary>
    private static class Interop
    {
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_SHOWWINDOW = 0x0040;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int x, int y, int cx, int cy, uint uFlags);
    }
}
