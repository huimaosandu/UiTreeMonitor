// 屏幕高亮框：截图步骤回放时圈出截图区域（用户交互感知，见 Core\Tasks\ScreenFlash.cs）。
// 代码建窗（不用 XAML）：无 chrome、透明背景、空心边框、置顶、不抢焦点、不进任务栏。
// 摆位用 SetWindowPos 直接给物理像素——WPF Left/Top 是 DIP，跨 DPI 会错位，这里绕开换算。
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Runtime.InteropServices;

namespace UiTreeMonitor.App;

public sealed class ScreenHighlightWindow : Window
{
    public ScreenHighlightWindow(System.Drawing.Rectangle r)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0x4C, 0x2E)), // 橙红：截图区域一眼可辨
            BorderThickness = new Thickness(4),
            Background = new SolidColorBrush(Color.FromArgb(36, 0xE8, 0x4C, 0x2E)), // 极淡填充，不遮内容
        };
        Width = 10;
        Height = 10;
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowPos(hwnd, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
