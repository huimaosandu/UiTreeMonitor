// 录制任务热键设置弹窗：PreviewKeyDown 捕获组合键（Ctrl/Shift/Alt + 主键，或单独 F1~F12）
// ShowDialog 后读 HotkeyText：null=取消、""=清除、其余=组合键文本（InputSimulator.ComboText 规范格式）
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace UiTreeMonitor.App;

/// <summary>全局热键捕获窗：焦点落在只读 TextBox 上，按键即被捕获为组合键。</summary>
public sealed class HotkeyDialog : Window
{
    /// <summary>确认后的组合键文本（""=清除热键；null=取消）。</summary>
    public string? HotkeyText { get; private set; }

    private uint _vk; // 主键虚拟键码（0=尚未捕获）
    private bool _ctrl, _shift, _alt;
    private readonly TextBox _combo;
    private readonly TextBlock _hint;

    public HotkeyDialog(string? current)
    {
        Title = "快捷键设置";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        _combo = new TextBox
        {
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            Margin = new Thickness(0, 8, 0, 4),
            FontSize = 14,
            TextAlignment = TextAlignment.Center,
            Padding = new Thickness(6),
        };
        _combo.PreviewKeyDown += Combo_PreviewKeyDown;

        _hint = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Gray,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 8),
            Text = "规则：至少一个修饰键（Ctrl/Shift/Alt），或单独按 F1~F12；纯字母/数字不允许（会抢占全局输入）。点击输入框后按下组合键。",
        };

        var ok = new Button { Content = "确定", IsDefault = true, MinWidth = 64, Margin = new Thickness(4) };
        var clear = new Button { Content = "清除热键", MinWidth = 64, Margin = new Thickness(4) };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 64, Margin = new Thickness(4) };
        ok.Click += (_, _) => TryConfirm();
        clear.Click += (_, _) => { HotkeyText = ""; DialogResult = true; };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(clear);
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        Content = new StackPanel { Margin = new Thickness(16) };
        ((StackPanel)Content).Children.Add(new TextBlock { Text = "启动热键：", FontWeight = FontWeights.SemiBold });
        ((StackPanel)Content).Children.Add(_combo);
        ((StackPanel)Content).Children.Add(_hint);
        ((StackPanel)Content).Children.Add(buttons);

        // 预填当前热键（能解析则记住主键，改按修饰键也保留）
        if (!string.IsNullOrWhiteSpace(current)
            && Core.Uia.InputSimulator.TryParseCombo(current, out var vk, out _ctrl, out _shift, out _alt))
        {
            _vk = vk;
            _combo.Text = current;
        }
        Loaded += (_, _) => _combo.Focus();
    }

    private void Combo_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        // Alt 按下时真实键在 SystemKey（e.Key 变成 Key.System）
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // 纯修饰键按下：只更新修饰键状态与显示，不算选完
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            UpdateMods();
            _combo.Text = Prefix();
            return;
        }

        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;
        UpdateMods();
        _vk = (uint)vk;
        _combo.Text = Core.Uia.InputSimulator.ComboText(_ctrl, _shift, _alt, _vk);
        _hint.Foreground = System.Windows.Media.Brushes.Gray;
    }

    private void UpdateMods()
    {
        var m = Keyboard.Modifiers;
        _ctrl = (m & ModifierKeys.Control) != 0;
        _shift = (m & ModifierKeys.Shift) != 0;
        _alt = (m & ModifierKeys.Alt) != 0;
    }

    private string Prefix() =>
        (_ctrl ? "Ctrl+" : "") + (_shift ? "Shift+" : "") + (_alt ? "Alt+" : "");

    private void TryConfirm()
    {
        if (_vk == 0)
        {
            _hint.Text = "尚未捕获任何按键：点击输入框后按下组合键。";
            _hint.Foreground = System.Windows.Media.Brushes.OrangeRed;
            return;
        }
        // 校验：至少一个修饰键，或单独 F1~F24（0x70~0x87）——防止注册裸字母/数字键系统级劫持输入
        var isFunctionKey = _vk is >= 0x70 and <= 0x87;
        if (!(_ctrl || _shift || _alt) && !isFunctionKey)
        {
            _hint.Text = "不允许：需要至少一个 Ctrl/Shift/Alt，或单独使用 F1~F12。";
            _hint.Foreground = System.Windows.Media.Brushes.OrangeRed;
            return;
        }
        HotkeyText = Core.Uia.InputSimulator.ComboText(_ctrl, _shift, _alt, _vk);
        DialogResult = true;
    }
}
