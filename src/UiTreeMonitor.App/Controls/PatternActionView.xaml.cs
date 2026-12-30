// PatternActionView：单个 Pattern Action 的执行视图（参数编辑 + Delay + Run + 结果显示）
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Uia;

namespace UiTreeMonitor.App.Controls;

/// <summary>参数 VM 基类</summary>
public class ParamVM
{
    public string Name { get; init; } = "";
    public object? Value { get; set; }
}

/// <summary>枚举参数 VM</summary>
public class EnumParamVM : ParamVM
{
    public Array EnumValues { get; init; } = Array.Empty<object>();
}

public partial class PatternActionView : UserControl
{
    private readonly A11yElement _element;
    private readonly A11yPattern _pattern;
    private readonly MethodInfo _method;
    private readonly DispatcherTimer _timer;
    private int _countdown;
    private readonly List<ParamVM> _paramVMs = new();

    /// <summary>执行完成回调。</summary>
    public event Action<ActionResult>? ActionExecuted;

    /// <summary>当前 Action 的方法名（如 "Invoke"、"Toggle"）。</summary>
    public string MethodName => _method.Name;

    public PatternActionView(A11yElement element, A11yPattern pattern, MethodInfo method)
    {
        InitializeComponent();
        _element = element ?? throw new ArgumentNullException(nameof(element));
        _pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        _method = method ?? throw new ArgumentNullException(nameof(method));

        TxtMethodName.Text = $"{method.Name}()";

        // 构建参数 UI（代码构建，避免 XAML local: 类型解析问题）
        var paramInfos = method.GetParameters();
        if (paramInfos.Length > 0)
        {
            foreach (var pi in paramInfos)
            {
                object? defaultVal = GetDefaultForType(pi.ParameterType);
                if (pi.ParameterType.IsEnum)
                    _paramVMs.Add(new EnumParamVM { Name = $"{pi.Name} ({pi.ParameterType.Name})", Value = defaultVal, EnumValues = Enum.GetValues(pi.ParameterType) });
                else
                    _paramVMs.Add(new ParamVM { Name = $"{pi.Name} ({pi.ParameterType.Name})", Value = defaultVal });
            }

            // 构建 StackPanel：每行 Label + 输入控件
            // ★ 输入控件必须与 ParamVM.Value 双向绑定：曾只做属性赋值（SelectedItem=vm.Value / Text=初值），
            //   用户键入的值永远写不回 vm.Value，ExecuteNow 收到的永远是构造初值——表现为
            //   "SetValue 传了空串/Scroll 传了 NoAmount 仍报 Succeeded 但界面无任何变化"（20261229 实锤）。
            for (int i = 0; i < _paramVMs.Count; i++)
            {
                var vm = _paramVMs[i];
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                row.Children.Add(new TextBlock { Text = vm.Name, Width = 140, VerticalAlignment = VerticalAlignment.Center });
                if (vm is EnumParamVM evm)
                {
                    var cb = new ComboBox { ItemsSource = evm.EnumValues, Width = 200, VerticalAlignment = VerticalAlignment.Center };
                    cb.SetBinding(ComboBox.SelectedItemProperty, new System.Windows.Data.Binding(nameof(ParamVM.Value))
                    { Source = evm, Mode = System.Windows.Data.BindingMode.TwoWay });
                    row.Children.Add(cb);
                }
                else
                {
                    var tb = new TextBox { Width = 200, VerticalAlignment = VerticalAlignment.Center };
                    tb.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding(nameof(ParamVM.Value))
                    { Source = vm, Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged });
                    row.Children.Add(tb);
                }
                PanelParams.Children.Add(row);
            }
            PanelParams.Visibility = Visibility.Visible;
        }

        // 倒计时 DispatcherTimer（WPF UI 线程 Timer，Tick 事件自动在 UI 线程触发）
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTimerTick;
    }

    private void BtnRun_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TbDelay.Text, out var delay) || delay < 0)
        { TxtResult.Text = "Delay must be a non-negative integer."; return; }

        BtnRun.IsEnabled = false;

        if (delay >= 1)
        {
            _countdown = delay;
            TxtResult.Text = $"Executing in {_countdown}s...";
            _timer.Start();
        }
        else
        {
            ExecuteNow();
            BtnRun.IsEnabled = true; // 可连续点击：执行完立即恢复按钮（倒计时路径在 Tick 里恢复）
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        _countdown--;
        if (_countdown <= 0)
        {
            _timer.Stop();
            ExecuteNow();
            BtnRun.IsEnabled = true;
        }
        else
        {
            TxtResult.Text = $"Executing in {_countdown}s...";
        }
    }

    private void ExecuteNow()
    {
        // 可连续点击：不再做一次性 _executed 门（曾导致 Run action 点一次就置灰无法重跑）
        // 收集参数值
        object?[]? paramsArray = null;
        if (_paramVMs.Count > 0)
            paramsArray = _paramVMs.Select(vm => vm.Value).ToArray();

        // 执行 Action
        var result = PatternActionRunner.Run(_element, _pattern, _method.Name, paramsArray);

        // 显示结果
        TxtResult.Text = result.Success
            ? $"\u2713 {result.DisplayText}"
            : $"\u2717 {result.DisplayText}";
        TxtResult.Foreground = result.Success
            ? System.Windows.Media.Brushes.Green
            : System.Windows.Media.Brushes.Red;

        ActionExecuted?.Invoke(result);
    }

    private static object? GetDefaultForType(Type t)
    {
        if (t == typeof(int)) return 0;
        if (t == typeof(double)) return 0.0;
        if (t == typeof(string)) return string.Empty;
        if (t == typeof(bool)) return false;
        if (t.IsEnum) return Enum.ToObject(t, 0);
        return null;
    }

    private void TbDelay_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e)
    {
        e.Handled = !Regex.IsMatch(e.Text, @"[0-9]");
    }
}
