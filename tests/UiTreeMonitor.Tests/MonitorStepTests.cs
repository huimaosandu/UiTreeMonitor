using System;
using System.Collections.Generic;
using System.Threading;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

/// <summary>监控采样步骤（单拍语义，2026-12-21 拍板）：模型契约 + Runner 执行契约。
/// 步骤=读一次属性 → 提取规则出值 → 存入变量（StepNode.VarName）；节奏归外层 循环/定时器，
/// 内部 采集间隔/监控时长 循环已废弃（旧 JSON 多余字段反序列化时忽略，见回归用例）。</summary>
public class MonitorStepTests
{
    private const string Spec = "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit";

    private static MonitorStepSpec MakeMonitor() => new()
    {
        ElementSpec = Spec,
        ElementName = "深度 Edit",
        Property = "ValuePattern.Value",
        Extractors = new List<string> { @"re:(\d+\.?\d*)" },
        WindowName = "数据采集仪", // 项1：捕获时固化的顶层窗口名
    };

    private static StepNode MakeNode() => new()
    {
        Kind = StepKinds.Monitor,
        Route = StepRoutes.FromSpec(Spec),
        Monitor = MakeMonitor(),
        VarName = "depth",
    };

    // ==== 模型契约 ====

    [Fact]
    public void Clone_Monitor_FullFieldDeepCopy()
    {
        var node = MakeNode();
        var copy = node.Clone();

        var m = copy.Monitor!;
        Assert.NotSame(node.Monitor, m);
        Assert.Equal(Spec, m.ElementSpec);
        Assert.Equal("深度 Edit", m.ElementName);
        Assert.Equal("ValuePattern.Value", m.Property);
        Assert.Equal(new List<string> { @"re:(\d+\.?\d*)" }, m.Extractors);
        Assert.Equal("数据采集仪", m.WindowName); // 项1：窗口名随 Clone（漏字段=保存即静默丢配置）
        Assert.Equal(StepKinds.Monitor, copy.Kind);
        Assert.Equal(Routes.Structure, copy.Route);
        // 深拷贝：改副本提取规则不影响原步骤（漏 Clone = 保存即静默丢配置）
        Assert.NotSame(node.Monitor!.Extractors, m.Extractors);
        m.Extractors.Add("re:(x)");
        Assert.Single(node.Monitor!.Extractors);
    }

    [Fact]
    public void JsonRoundTrip_Monitor_PreservesAllFields()
    {
        // 保存任务 = ToJson 落盘 → FromJson 加载：监控配置丢字段=用户配置静默丢失
        var task = new RecordingTask { Name = "含监控步骤的任务", Steps = new List<StepNode> { MakeNode() } };
        var loaded = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(loaded);
        var node = Assert.Single(loaded!.Steps);
        var m = node.Monitor;
        Assert.NotNull(m);
        Assert.Equal(Spec, m!.ElementSpec);
        Assert.Equal("ValuePattern.Value", m.Property);
        Assert.Single(m.Extractors);
        Assert.Equal("数据采集仪", m.WindowName); // 项1：窗口名随 JSON 往返（旧任务无此字段=null→空串）
        Assert.Equal(StepKinds.Monitor, node.Kind);
        Assert.Equal("depth", node.VarName); // 单拍语义：值落 StepNode.VarName（与读值/计算同一变量总线）
    }

    [Fact]
    public void JsonRoundTrip_OldTaskWithLoopFields_ExtraFieldsIgnored()
    {
        // 一律单拍迁移：旧任务 JSON 带 IntervalMs/DurationSec/TaskName/LiveRead/SyncScreenshot* 等多余字段
        // 必须能加载（反序列化忽略未知字段），回放按单拍语义执行——不允许因契约瘦身而打不开旧任务
        var json = """
        {
          "name": "旧内部循环任务",
          "steps": [ {
            "kind": "monitor", "route": "structure", "varName": "depth",
            "monitor": {
              "elementSpec": "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit",
              "elementName": "深度 Edit", "property": "ValuePattern.Value",
              "intervalMs": 50, "durationSec": 5, "taskName": "旧任务名", "liveRead": true,
              "syncScreenshotEveryN": 5, "syncScreenshotDir": "E:\\shots",
              "extractors": [ "re:(\\d+)" ]
            }
          } ]
        }
        """;
        var loaded = RecordingTask.FromJson(json);

        Assert.NotNull(loaded);
        var node = Assert.Single(loaded!.Steps);
        Assert.Equal(StepKinds.Monitor, node.Kind);
        Assert.NotNull(node.Monitor);
        Assert.Equal("ValuePattern.Value", node.Monitor!.Property);
        Assert.Single(node.Monitor.Extractors);
    }

    [Fact]
    public void DisplayText_Monitor_DescribesTargetAndVar()
    {
        Assert.Contains("📡 监控采样", MakeNode().DisplayText);
        Assert.Contains("ValuePattern.Value", MakeNode().DisplayText);
        Assert.Contains("{depth}", MakeNode().DisplayText);

        var unconfigured = new StepNode { Kind = StepKinds.Monitor };
        Assert.Contains("未配置", unconfigured.DisplayText);
    }

    // ==== Runner 执行契约（fail-closed + 单拍端到端） ====

    /// <summary>同步等待回放到终态（Runner 跑在后台 STA 线程）。</summary>
    private static TaskRunSnapshot RunToTerminal(RecordingTaskRunner runner)
    {
        var deadline = DateTime.Now.AddSeconds(10);
        runner.Start();
        while (runner.Snapshot.State is RecTaskRunState.Pending or RecTaskRunState.Running
               or RecTaskRunState.WaitingTrigger or RecTaskRunState.WaitingTimer)
        {
            if (DateTime.Now > deadline) throw new TimeoutException("回放 10 秒未到终态");
            Thread.Sleep(20);
        }
        return runner.Snapshot;
    }

    [Fact]
    public void Runner_Monitor_Unconfigured_FailsClosed()
    {
        var node = new StepNode { Kind = StepKinds.Monitor }; // Monitor 为 null
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "未配置", Steps = new List<StepNode> { node } },
            _ => null);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("未配置目标元素", snap.LastError);
    }

    [Fact]
    public void Runner_Monitor_InvalidVarName_FailsClosed()
    {
        var node = MakeNode();
        node.VarName = "1bad"; // 变量名须字母/下划线开头
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "变量名不合法", Steps = new List<StepNode> { node } },
            _ => null);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("变量名不合法", snap.LastError);
    }

    [Fact]
    public void Runner_Monitor_ElementNotFound_FailsClosed()
    {
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "目标丢失", Steps = new List<StepNode> { MakeNode() } },
            _ => null); // 解析器返回 null = 元素未找到
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("目标元素未找到", snap.LastError);
    }

    [Fact]
    public void Runner_Monitor_SingleShot_ReadsExtractsStoresVar()
    {
        // fake 元素：A11yElement 无参构造即可直读的确定性属性是 IsEnabled（默认 false → "False"）
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)", @"re:(\w+)\." }; // 两条规则=值1..值2，值1 存变量
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "单拍", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["depth"]); // 值1 存变量
        Assert.Equal("False", runner.Variables["lastResult"]);
        Assert.Equal("True", runner.Variables["lastOk"]); // lastOk 以 bool.ToString() 落变量（既有惯例）
        Assert.Contains("{depth} = False", node.RunResult); // 项7：结果统一 {变量} 形态
        Assert.Contains("值1..值2", node.RunResult); // 多规则：其余值仅进步骤结果
    }

    [Fact]
    public void Runner_Monitor_NoExtractors_StoresRawValue()
    {
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors.Clear(); // 无规则=存原始值
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "原始值", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["depth"]);
        Assert.Equal("{depth} = False", node.RunResult); // 项7：结果统一 {变量} 形态
    }

    [Fact]
    public void Runner_Monitor_PropertyUnreadable_FailsClosed()
    {
        // ★ 2026-12-21 拍板："属性不可读"必须显式失败，与空串区分——绝不折算空串冒充数据
        //   （"监控 value=" 空值根因：Axe Patterns 缓存读不到时 `raw ?? ""` 静默报 OK）。
        //   fake 元素 Patterns=null → Axe 读不到；spec rid=42 无 hwnd 段 → raw path+sig 兜底不可用
        //   （两层都拿不到值 → TryReadProperty 返回 true + value=null → 步骤失败带"不可读"）。
        var node = MakeNode();
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "属性不可读", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("属性不可读", snap.LastError);
        // 变量不得被空串污染：失败路径不写 VarName
        Assert.False(runner.Variables.ContainsKey("depth"));
    }

    [Fact]
    public void Runner_Monitor_QuotedAnchor_CompatChannelHits()
    {
        // 项1 存量兼容：旧版录制端示例带展示引号 → 锚点正则要求字面引号，运行时裸值永不匹配。
        // 裸值 "False" 对带字面引号的锚点正则无命中 → 兼容通道对引号包裹形态重试 → 命中并注记。
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { "\"(.+?)\"" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "引号锚点兼容", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["depth"]); // 兼容通道取出的裸值（不带引号）
        Assert.Contains("旧版引号锚点经兼容通道命中", node.RunResult);
    }

    [Fact]
    public void Runner_Monitor_ExtractNoMatch_RecordsEmptyValueWithExplicitNote()
    {
        // 项1 fail-closed 记账：提取无匹配不得静默空串冒充数据——值1 落空串（列对齐契约不变），
        // 但步骤结果与变量显式注记"提取不匹配"，任务不判失败（记账而非中断）。
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled"; // 原始值 "False" 不含数字
        node.Monitor.Extractors = new List<string> { @"re:(\d+)" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "提取不匹配", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("", runner.Variables["depth"]); // 空串显式落变量（保持列对齐）
        Assert.Contains("提取不匹配", node.RunResult);
    }

    [Fact]
    public void Runner_Monitor_SubValues_StoredAsDotVars()
    {
        // 项5a：值2..N 以 {名.2}..{名.N} 落变量（点号子引用；值1 兼容 {名}）
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)", @"re:(a)" }; // "False" → 值1=False, 值2=a
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "点号子值", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["depth"]);
        Assert.Equal("a", runner.Variables["depth.2"]); // {depth.2} 子引用可取
    }

    // ==== 多变量（2026-12-25）：每条提取规则可显式命名存入变量；空/缺回落旧 {名}/{名.N} 约定 ====

    [Fact]
    public void Clone_Monitor_VarNames_DeepCopied()
    {
        var node = MakeNode();
        node.Monitor!.VarNames = new List<string> { "width", "" }; // 第2条留空=派生回落
        var copy = node.Clone();

        var m = copy.Monitor!;
        Assert.Equal(new List<string> { "width", "" }, m.VarNames); // 漏 Clone=保存即静默丢配置
        Assert.NotSame(node.Monitor!.VarNames, m.VarNames); // 深拷贝
        m.VarNames.Add("x");
        Assert.Equal(2, node.Monitor!.VarNames.Count);
    }

    [Fact]
    public void JsonRoundTrip_Monitor_VarNames_Preserved()
    {
        var node = MakeNode();
        node.Monitor!.VarNames = new List<string> { "width", "" };
        var task = new RecordingTask { Name = "多变量", Steps = new List<StepNode> { node } };
        var loaded = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(loaded);
        var m = Assert.Single(loaded!.Steps).Monitor;
        Assert.NotNull(m);
        Assert.Equal(new List<string> { "width", "" }, m!.VarNames);
    }

    [Fact]
    public void JsonRoundTrip_OldTaskWithoutVarNames_LoadsEmpty()
    {
        // 旧任务 JSON 无 varNames 字段：必须照常加载（空列表=全部走旧 {名}/{名.N} 回落，行为零变化）
        var json = """
        {
          "name": "旧单变量任务",
          "steps": [ {
            "kind": "monitor", "route": "structure", "varName": "depth",
            "monitor": {
              "elementSpec": "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit",
              "elementName": "深度 Edit", "property": "ValuePattern.Value",
              "extractors": [ "re:(\\d+)", "re:(\\w)" ]
            }
          } ]
        }
        """;
        var loaded = RecordingTask.FromJson(json);

        Assert.NotNull(loaded);
        var m = Assert.Single(loaded!.Steps).Monitor;
        Assert.NotNull(m);
        Assert.Empty(m!.VarNames);
        Assert.Equal(2, m.Extractors.Count);
    }

    [Fact]
    public void Runner_Monitor_ExplicitVarNames_EachRuleToOwnVar()
    {
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)", @"re:(a)" }; // "False" → False, a
        node.Monitor.VarNames = new List<string> { "alpha", "beta" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "多变量", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["alpha"]); // 值1 存显式名（不再写 VarName）
        Assert.Equal("a", runner.Variables["beta"]);      // 值2 存自己的名（不再 {depth.2} 派生）
        Assert.False(runner.Variables.ContainsKey("depth")); // 显式名接管后基础名不写
        Assert.False(runner.Variables.ContainsKey("depth.2"));
        Assert.Contains("{alpha} = False", node.RunResult);
        Assert.Contains("{beta} = a", node.RunResult);
    }

    [Fact]
    public void Runner_Monitor_PartialExplicitNames_EmptyMeansNotStored()
    {
        // 二改语义（2026-12-25 用户拍板：默认不存变量）：显式模式下空名=该值不存变量；
        // 值1 空 → {depth} 不落；值2 "beta" → {beta} 落
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)", @"re:(a)" };
        node.Monitor.VarNames = new List<string> { "", "beta" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "混合空名", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.False(runner.Variables.ContainsKey("depth"));   // 空名=不存（基础名也不落）
        Assert.False(runner.Variables.ContainsKey("depth.2")); // 派生名也不落
        Assert.Equal("a", runner.Variables["beta"]);           // 填了名的照存
        Assert.Contains("{beta} = a", node.RunResult);
        Assert.DoesNotContain("{depth}", node.RunResult);      // 结果串只报存了的
    }

    [Fact]
    public void Runner_Monitor_AllExplicitNamesEmpty_StoresNothing()
    {
        // 全空=整步不产出变量（默认态）：任务照常 Completed，无任何变量落名
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)" };
        node.Monitor.VarNames = new List<string> { "" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "全空不存", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.False(runner.Variables.ContainsKey("depth"));
        Assert.Contains("未存变量", node.RunResult);
    }

    [Fact]
    public void Runner_Monitor_LegacyTaskNoVarNames_StillFallsBack()
    {
        // 旧任务（VarNames 空列表）行为零变化：值1→{VarName}、值2→{VarName.2}
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)", @"re:(a)" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "旧任务回落", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["depth"]);
        Assert.Equal("a", runner.Variables["depth.2"]);
    }

    [Fact]
    public void Runner_Monitor_InvalidExplicitVarName_FailsClosed()
    {
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)", @"re:(a)" };
        node.Monitor.VarNames = new List<string> { "alpha", "1bad" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "显式名非法", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("变量名不合法", snap.LastError);
        Assert.Contains("1bad", snap.LastError); // 错误可读：指名是哪个变量
    }

    [Fact]
    public void Runner_Monitor_DuplicateExplicitVarNames_FailClosed()
    {
        var node = MakeNode();
        node.Monitor!.Property = "IsEnabled";
        node.Monitor.Extractors = new List<string> { @"re:(\w+)", @"re:(a)" };
        node.Monitor.VarNames = new List<string> { "dup", "dup" };
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "显式名重复", Steps = new List<StepNode> { node } },
            _ => new A11yElement());
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("重名", snap.LastError);
    }

    [Fact]
    public void JsonRoundTrip_Monitor_AutoSaveFlags_Preserved()
    {
        // 项3 勾选是用户配置：保存/加载往返不得丢（漏字段=静默关闭自动保存）
        var node = MakeNode();
        node.Monitor!.AutoSaveData = true;
        node.Monitor.AutoReport = true;
        var task = new RecordingTask { Name = "自动保存", Steps = new List<StepNode> { node } };
        var loaded = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(loaded);
        var m = Assert.Single(loaded!.Steps).Monitor;
        Assert.NotNull(m);
        Assert.True(m!.AutoSaveData);
        Assert.True(m.AutoReport);
    }
}
