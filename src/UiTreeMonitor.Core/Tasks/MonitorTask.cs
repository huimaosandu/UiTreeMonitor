// 监控任务运行时：单个任务的执行循环（触发→采集→过滤→记录→结束判断）
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UiTreeMonitor.Core.Filters;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Sampler;
using UiTreeMonitor.Core.Uia;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>任务运行状态。</summary>
public enum TaskRunState { Idle, Running, Paused, Completed, Stopped, Error }

/// <summary>一次采集产生的事件（供 UI/导出消费）。</summary>
public sealed record MonitorSample(
    DateTime Timestamp,
    int NodeId,
    string NodePath,
    IReadOnlyDictionary<string, string?> Values,   // 属性→值（过滤后）
    IReadOnlyList<SampleRecord> Records);           // 展开的记录行

/// <summary>监控任务运行时事件。</summary>
public sealed class MonitorTaskEventArgs : EventArgs
{
    public required MonitorSample Sample { get; init; }
}

/// <summary>监控任务运行时：在独立 STA 线程中执行。</summary>
public sealed class MonitorTask : IDisposable
{
    private readonly MonitorTaskConfig _config;
    private Thread _thread; // 非 readonly：Resume 需要重建线程
    private volatile bool _stopRequested;
    private readonly ManualResetEventSlim _stopEvent = new(); // 停止信号：InterruptibleSleep 用它精确睡到下一拍/即时唤醒
    private TaskRunState _state = TaskRunState.Idle;

    private readonly object _lock = new();
    private readonly List<MonitorSample> _samples = new();
    private readonly List<SampleRecord> _records = new();

    public Guid Id => _config.Id;
    public string Name => _config.Name;
    public MonitorTarget Target => _config.Target; // 同步组协调器按目标窗口分组用
    public TaskRunState State { get { lock (_lock) return _state; } private set { lock (_lock) _state = value; } }
    public IReadOnlyList<MonitorSample> Samples { get { lock (_lock) return _samples.ToList(); } }
    public IReadOnlyList<SampleRecord> Records { get { lock (_lock) return _records.ToList(); } }
    public int SampleCount { get { lock (_lock) return _samples.Count; } }
    public DateTime StartedAt { get; private set; }

    public event EventHandler<MonitorTaskEventArgs>? SampleTaken;
    public event EventHandler<TaskRunState>? StateChanged;

    /// <summary>跨树值提供器（由调度器注入：查询其他任务最新值）。</summary>
    public Func<Guid, string, string?>? CrossTreeValueProvider { get; set; }

    public MonitorTask(MonitorTaskConfig config)
    {
        _config = config;
        _thread = new Thread(Run) { IsBackground = true, Name = $"MonitorTask-{config.Name}" };
        _thread.SetApartmentState(ApartmentState.STA); // UIA COM 要求
    }

    public void Start()
    {
        if (ExternallyDriven) { StartExternal(); return; } // 同步组任务：不起采集线程
        if (_state != TaskRunState.Idle) return;
        StartedAt = DateTime.Now;
        State = TaskRunState.Running;
        _thread.Start();
        RaiseState();
    }

    /// <summary>从 Stopped 状态恢复采样（创建新线程）。外部驱动模式不适用（同步组需重新成组启动）。</summary>
    public void Resume()
    {
        if (ExternallyDriven) return;
        if (_state != TaskRunState.Stopped) return;
        _stopRequested = false;
        _stopEvent.Reset();
        State = TaskRunState.Running;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Monitor:{Name}" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        RaiseState();
    }

    public void RequestStop()
    {
        _stopRequested = true;
        _stopEvent.Set(); // 唤醒 InterruptibleSleep 的等待（旧 50ms 分片轮询停止延迟最多一片）
    }

    private void RaiseState()
    {
        var s = State;
        StateChanged?.Invoke(this, s);
    }

    private void Run()
    {
        try
        {
            MLog("=== Run() 开始 ===");
            using var session = UiaSession.Create();
            var sampler = new TreeSampler();
            var trigger = TriggerRuntimeFactory.Create(_config.Trigger);
            var stopCond = StopConditionRuntimeFactory.Create(_config.StopCondition);
            var timeBox = new TimeBoxRuntime(_config.TimeBox);

            var lastValues = new Dictionary<string, string?>();
            string? prevPrimaryValue = null;
            int samplesTaken = 0;
            int loopCount = 0;
            var lastFire = DateTime.MinValue;
            int[]? liveIndexPath = null;   // 直读锚：首拍全树定位产物（根→节点子索引路径，方案三）
            UIAutomationClient.IUIAutomationElement? liveEl = null; // 缓存的 live 元素（watch 式：每拍直读它，~1-5ms/拍）
            UIAutomationClient.IUIAutomationValuePattern? liveValuePattern = null; // 随 liveEl 一并缓存的 ValuePattern 指针（省每拍 GetCurrentPattern 往返）
            int anchorNodeId = -1;         // 锚定节点的记录契约字段（NodeId/NodePath 不随直读改变）
            string anchorPath = "";
            long liveBeat = 0;
            int[]? shotIndexPath = null;   // 同步截图目标锚（可与监控元素不同；首拍全树一并锚定）
            bool shotAnchorLogged = false;

            var stopCtx = new StopContext { TaskStartedAt = StartedAt };
            MLog($"Target: Kind={_config.Target.Kind}, Value={_config.Target.Value}, ElemPath={_config.Target.ElementPath ?? "(无)"}, ElemName={_config.Target.ElementName}, ElemAutoId={_config.Target.ElementAutomationId ?? "(无)"}, ElemType={_config.Target.ElementControlType}");
            MLog($"Properties: [{string.Join(",", _config.Properties)}], Interval={_config.Timer.IntervalMs}ms");

            while (!_stopRequested)
            {
                loopCount++; // 放在循环开头：continue 分支也要推进，否则节流日志（loopCount % N）恒命中刷屏
                var now = DateTime.Now;

                // 时间器推进（Loop 模式）
                timeBox.AdvanceLoop(now);
                if (timeBox.IsExpired(now))
                {
                    Complete();
                    return;
                }
                if (timeBox.IsInPause)
                {
                    Thread.Sleep(Math.Min(200, _config.Timer.IntervalMs));
                    continue;
                }

                // 目标解析（每次采集前重新解析，窗口关闭后自动重试）
                var target = TargetResolver.Resolve(_config.Target);
                if (target is null)
                {
                    if (loopCount % 10 == 0) MLog($"TargetResolver.Resolve 返回 null (loop={loopCount})");
                    Thread.Sleep(Math.Min(500, _config.Timer.IntervalMs));
                    continue;
                }

                // 触发判断
                var ctx = new TriggerContext
                {
                    Now = now,
                    TaskStartedAt = StartedAt,
                    LastFireAt = lastFire == DateTime.MinValue ? null : lastFire,
                    LastValues = lastValues,
                    CrossTreeValue = CrossTreeValueProvider,
                };
                if (!trigger.ShouldFire(ctx))
                {
                    if (loopCount % 50 == 0) MLog($"ShouldFire=false 未触发采集 (loop={loopCount}, trigger={_config.Trigger.Kind})");
                    Thread.Sleep(Math.Min(100, _config.Timer.IntervalMs));
                    continue;
                }
                lastFire = now;
                var nextFireAt = now.AddMilliseconds(_config.Timer.IntervalMs); // 理论下一拍（采集耗时计入周期）

                // ==== 直读路线（LiveRead 且已锚定）：优先直读缓存元素（watch 式，~1-5ms/拍）；
                // 每 10 拍按缓存路径下行重取元素并校验叶身份（吸收方案三：堵"死元素假活"盲区，
                // 兄弟增删导致路径漂移由身份校验兜住）——失效一律清锚，下一拍全树重定位，不猜 ====
                if (_config.LiveRead && liveIndexPath is not null)
                {
                    if (liveEl is null || liveBeat % 10 == 0)
                    {
                        var (fresh, reason) = Uia.LiveElementReader.FindByIndexPath(target.Handle, liveIndexPath);
                        var ok = fresh is not null && Uia.LiveElementReader.IdentityMatches(
                            fresh, _config.Target.ElementControlType, _config.Target.ElementAutomationId);
                        if (!ok)
                        {
                            if (loopCount % 10 == 0)
                                MLog($"直读校验失败: {(fresh is not null ? "叶身份不符" : reason)} → 清锚重锚");
                            liveEl = null;
                            liveValuePattern = null; // 指针随元素同生命周期
                            liveIndexPath = null;
                            // 结构漂移到需要全树重锚 = 同一棵树的截图目标锚定物同源失效，一并作废下次重锚
                            shotIndexPath = null;
                            _shotLiveEl = null;
                            Thread.Sleep(Math.Min(200, _config.Timer.IntervalMs));
                            continue;
                        }
                        liveEl = fresh;
                        var (vp, vpReason) = Uia.LiveElementReader.ResolveValuePattern(fresh);
                        if (vp is null) MLog($"ValuePattern 解析失败: {vpReason} → Value 类属性改走每次现取");
                        liveValuePattern = vp;
                    }

                    var liveValues = new Dictionary<string, string?>();
                    string? liveError = null;
                    foreach (var p in _config.Properties)
                    {
                        var (v, err) = Uia.LiveElementReader.ReadLive(liveEl, p, liveValuePattern);
                        if (err.Length > 0) { liveError = err; break; }
                        liveValues[p] = v;
                    }
                    if (liveError is not null)
                    {
                        // 读失败≠结构漂移：只弃缓存元素（可能已销毁/重建），保路径下拍重取；重取再失败才全树重锚
                        if (loopCount % 10 == 0) MLog($"直读属性失败: {liveError} → 弃缓存元素，下拍按路径重取");
                        liveEl = null;
                        liveValuePattern = null; // 指针随元素同生命周期
                        Thread.Sleep(Math.Min(200, _config.Timer.IntervalMs));
                        continue;
                    }

                    // 记录（时间戳=值读出完成时刻，与截图对齐契约同源）
                    var liveReadAt = DateTime.Now;
                    var liveRecords = BuildRecords(liveReadAt, anchorNodeId, anchorPath, liveValues, _config);
                    var liveSample = new MonitorSample(liveReadAt, anchorNodeId, anchorPath, liveValues, liveRecords);
                    lock (_lock)
                    {
                        _samples.Add(liveSample);
                        _records.AddRange(liveRecords);
                        samplesTaken = _samples.Count;
                    }
                    SampleTaken?.Invoke(this, new MonitorTaskEventArgs { Sample = liveSample });
                    if (samplesTaken % 50 == 1) MLog($"直读采样 #{samplesTaken}: 值=[{string.Join(",", liveValues.Values)}]");

                    // 同步截图槽：同拍（值读出后立刻截），图与该拍数据零相位差；
                    // 目标=独立锚定的截图元素（可与监控元素不同），未配置时回退监控元素自身矩形
                    liveBeat++;
                    SyncScreenshot(target, liveBeat, liveReadAt, Uia.LiveElementReader.ReadRect(liveEl!), shotIndexPath);

                    stopCtx.Now = now;
                    stopCtx.SampleCount = samplesTaken;
                    stopCtx.LastValues = lastValues;
                    stopCtx.PreviousValue = prevPrimaryValue;
                    prevPrimaryValue = liveValues.Values.FirstOrDefault();
                    if (stopCond.ShouldStop(stopCtx))
                    {
                        Complete();
                        return;
                    }

                    var remainLive = (int)Math.Round((nextFireAt - DateTime.Now).TotalMilliseconds);
                    InterruptibleSleep(Math.Max(0, remainLive));
                    continue;
                }

                // 采集树（全树路线：LiveRead 首拍也走这里做锚定；非 LiveRead 每拍都走）
                var tree = sampler.CaptureWindow(session, target);
                if (tree.NodeCount == 0)
                {
                    if (loopCount % 10 == 0) MLog($"CaptureWindow 返回空树 (loop={loopCount})");
                    Thread.Sleep(Math.Min(200, _config.Timer.IntervalMs));
                    continue;
                }
                if (loopCount % 10 == 0) MLog($"CaptureWindow 成功: {tree.NodeCount}个节点");

                // 定位监控节点：结构路径优先（唯一锁定，Name 变化不影响）+ 精确属性兜底；
                // 不做放宽兜底（取错节点比漏采更糟），未命中跳过本轮并留诊断日志
                var (nodeId, nodePath, values, matchLevel) = SelectMonitoredValues(tree, _config);
                if (nodeId < 0)
                {
                    if (loopCount % 5 == 0)
                    {
                        MLog($"SelectMonitoredValues 未匹配节点! ElemPath=[{_config.Target.ElementPath ?? "(无)"}] ElemName=[{_config.Target.ElementName}] ElemType=[{_config.Target.ElementControlType}]" +
                             (string.IsNullOrEmpty(_config.Target.ElementPath) && _config.Target.ElementName is not null
                                 ? "（任务无结构路径且 Name 已变化：重建任务可自动记录路径）" : ""));
                        // 打印同 ControlType 的节点供诊断（比固定前3个根节点更有用）
                        foreach (var n in tree.Order.Select(id => tree.Nodes[id])
                                     .Where(n => _config.Target.ElementControlType is null || n.ControlType == _config.Target.ElementControlType)
                                     .Take(3))
                        {
                            MLog($"  节点[{n.Id}]: Name=[{n.Name}] Type=[{n.ControlType}] AutoId=[{n.AutomationId}]");
                        }
                    }
                    Thread.Sleep(Math.Min(200, _config.Timer.IntervalMs));
                    continue;
                }
                // 定位诊断（首次成功 + 首次降级各记一次）：打印 AutomationId 与候选重复计数
                LogMatchDiagnostics(tree, nodeId, matchLevel);

                // 直读路线首拍锚定：全树定位成功 → 推导子索引路径缓存（后续拍不再全树抓取）
                if (_config.LiveRead && liveIndexPath is null)
                {
                    var ip = Uia.LiveElementReader.IndexPathOf(tree, nodeId);
                    if (ip.Length > 0)
                    {
                        liveIndexPath = ip;
                        anchorNodeId = nodeId;
                        anchorPath = nodePath;
                        MLog($"直读锚定完成: 子索引路径 [{string.Join("/", ip)}]，后续拍按路径直读（不全树抓取）");
                    }
                    else
                        MLog("直读锚定失败: 无法推导子索引路径（保留全树路线继续）");
                }

                // 同步截图目标锚定（首拍全树顺带做；可与监控元素不是同一个，按独立身份定位）
                var shotEnabled = _config.SyncScreenshotEveryN > 0 && !string.IsNullOrWhiteSpace(_config.SyncScreenshotDir);
                if (shotEnabled && shotIndexPath is null)
                {
                    var (sn, _) = ElementMatcher.FindNode(tree,
                        _config.SyncScreenshotElementPath, _config.SyncScreenshotElementName,
                        _config.SyncScreenshotElementAutomationId, _config.SyncScreenshotElementControlType);
                    if (sn is not null)
                    {
                        var sip = Uia.LiveElementReader.IndexPathOf(tree, sn.Id);
                        if (sip.Length > 0)
                        {
                            shotIndexPath = sip;
                            MLog($"同步截图目标锚定完成: 子索引路径 [{string.Join("/", sip)}]");
                        }
                    }
                    if (shotIndexPath is null && !shotAnchorLogged)
                    {
                        shotAnchorLogged = true; // 只记一次：截图目标没定位到，监控继续、同拍截图停用
                        MLog("同步截图目标未在树中定位到 → 同拍截图停用（监控元素矩形也不可用，直至重锚成功）");
                    }
                }

                // 更新触发上下文（值变化/阈值用）
                foreach (var (k, v) in values)
                    lastValues[k] = v;

                // 记录：应用值提取规则（@@标记对 / re:正则），有规则时展开为 值1..值N；
                // lastValues（触发器上下文）保持原始值不受提取影响
                // ★ 采样时间戳取"值读出完成"时刻（而非循环起点）：全树捕获耗时数百 ms，
                //   用起点盖戳会把时间戳前倾整个捕获耗时（实测 ~0.6s），与截图等旁证产物比对错位
                var readAt = DateTime.Now;
                var records = BuildRecords(readAt, nodeId, nodePath, values, _config);
                var sample = new MonitorSample(readAt, nodeId, nodePath, values, records);
                lock (_lock)
                {
                    _samples.Add(sample);
                    _records.AddRange(records);
                    samplesTaken = _samples.Count;
                }
                SampleTaken?.Invoke(this, new MonitorTaskEventArgs { Sample = sample });
                if (samplesTaken % 10 == 0) MLog($"采样成功! 总计={samplesTaken}, 值=[{string.Join(",", values.Values)}]");

                // 结束条件判断
                stopCtx.Now = now;
                stopCtx.SampleCount = samplesTaken;
                stopCtx.LastValues = lastValues;
                stopCtx.PreviousValue = prevPrimaryValue;
                prevPrimaryValue = values.Values.FirstOrDefault();
                if (stopCond.ShouldStop(stopCtx))
                {
                    Complete();
                    return;
                }

                // 等待到理论下一拍（而非固定间隔）：实际采样周期 = IntervalMs，不随干活耗时漂移；
                // 分片睡眠：移除/停止请求时立即中断；超期（干活慢于间隔）则剩 0ms 立即开拍，不爆发补采
                var remainMs = (int)Math.Round((nextFireAt - DateTime.Now).TotalMilliseconds);
                InterruptibleSleep(Math.Max(0, remainMs));
            }
            FlushShotPersist(); // 最后一张截图先落盘再打停止日志
            MLog($"任务停止: 共采样 {SampleCount} 点");
            State = TaskRunState.Stopped;
            RaiseState();
        }
        catch (Exception ex)
        {
            FlushShotPersist();
            MLog($"Run 异常退出: {ex.GetType().Name}: {ex.Message}");
            State = TaskRunState.Error;
            RaiseState();
            System.Diagnostics.Debug.WriteLine($"[MonitorTask:{Name}] {ex}");
        }
    }

    private void Complete()
    {
        FlushShotPersist(); // 最后一张截图先落盘再打完成日志（异步落盘队列排空）
        MLog($"任务完成: 到期停止, 共采样 {SampleCount} 点");
        State = TaskRunState.Completed;
        RaiseState();
    }

    // ==== 日志与定位诊断 ====
    // 独立/同步两种模式共用（同步模式无 Run 循环，诊断同样必须落到日志）。

    private UIAutomationClient.IUIAutomationElement? _shotLiveEl; // 同步截图目标缓存 live 元素（watch 式：截拍只读矩形，COM 下行只在缓存 miss 时一次；仅监控 STA 线程触碰）
    private ScreenshotPersistQueue? _shotPersist; // 同步截图异步落盘队列（捕获内联、验黑/编码/写盘后台；终态 Flush 排空，懒创建于首个成功取帧）

    private bool _firstMatchLogged;  // 首次定位成功诊断（每任务一次）
    private bool _degradedLogged;    // 首次定位降级诊断（每任务一次）

    /// <summary>任务日志（AppLog：源码运行写工程根\logs，发布版写 exe\logs；失败不影响采集）。</summary>
    private void MLog(string m) => AppLog.Write($"TASK-{Name}", m);

    /// <summary>同步截图槽：监控线程内、该拍值读出后立即截目标元素区域（PrintWindow 离屏，遮挡免疫）。
    /// 图与该拍监控值同一时刻（零相位差）——监控/截图数据一致性由此保证，不再靠两个线程的时间戳对表。
    /// 落盘异步：内联段只做 预检+PrintWindow+裁剪（像素=该拍时刻），验黑/编码/写盘走后台队列
    /// （ScreenshotPersistQueue），终态 Flush 排空——节拍不承担 PNG 落盘耗时。
    /// 截图目标可与监控元素不同（shotPath=独立锚定的子索引路径，live 元素同 watch 式缓存：
    /// 截拍只读矩形+PrintWindow，COM 下行只在缓存 miss 时一次），未锚定/未配置回退监控元素矩形。
    /// 失败只记日志，不判采样失败（两个产物两个结果）。</summary>
    private void SyncScreenshot(TargetWindowInfo target, long beat, DateTime readAt, string? monitorRect, int[]? shotPath)
    {
        var n = _config.SyncScreenshotEveryN;
        if (n <= 0 || string.IsNullOrWhiteSpace(_config.SyncScreenshotDir) || beat % n != 0)
            return;
        string? rectStr = monitorRect;
        if (shotPath is not null)
        {
            if (_shotLiveEl is null)
            {
                // 缓存 miss 才走一次 COM 下行（新建 CUIAutomation+逐层下行实测 ~120ms，超过数据变化
                // 周期会把截图推到下一拍——E2E 六张图全部精确=下一拍值的根因）；命中后每拍只 ReadRect
                var (el, reason) = Uia.LiveElementReader.FindByIndexPath(target.Handle, shotPath);
                if (el is null || !Uia.LiveElementReader.IdentityMatches(
                        el, _config.SyncScreenshotElementControlType, _config.SyncScreenshotElementAutomationId))
                {
                    MLog($"同步截图目标定位失败: {(el is null ? reason : "叶身份不符")} → 本拍跳过");
                    return;
                }
                _shotLiveEl = el;
            }
            rectStr = Uia.LiveElementReader.ReadRect(_shotLiveEl);
            if (rectStr is null)
            {
                // 读矩形失败≠路径失效：元素可能已销毁/重建——弃缓存保路径，下个截图拍重取（fail-closed 不猜）
                MLog("同步截图矩形读取失败 → 弃缓存元素，下个截图拍按路径重取");
                _shotLiveEl = null;
                return;
            }
        }
        if (rectStr is null) { MLog($"同步截图跳过（第 {beat} 拍）: live 矩形无效"); return; }
        try
        {
            var p = rectStr.Split(',');
            var rect = new System.Drawing.Rectangle(
                int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]) - int.Parse(p[0]), int.Parse(p[3]) - int.Parse(p[1]));
            var iconic = Uia.ScreenCapture.MinimizedReason(target.Handle);
            if (iconic is not null) { MLog($"同步截图跳过（第 {beat} 拍）: {iconic}"); return; }
            // 内联段=预检+PrintWindow+裁剪（零相位差契约：像素必须取自该拍时刻）；验黑/编码/写盘
            // 走后台队列（无时序契约，终态 Flush 排空）——节拍只承担捕获段，不再等 PNG 落盘
            var (frame, reason) = Uia.ScreenCapture.CaptureWindowFrame(target.Handle, rect, _config.SyncScreenshotDir);
            if (frame is null) { MLog($"同步截图失败: {reason}"); return; }
            // 像素到手戳：读值→PrintWindow+裁剪完成的实测间隔（零相位差链路的取数→截图段；编码/写盘已后台化不在此段）
            MLog($"同步截图 像素到手（第 {beat} 拍，读值→像素 {(frame.CapturedAt - readAt).TotalMilliseconds:F0}ms）");
            _shotPersist ??= new ScreenshotPersistQueue(MLog);
            _shotPersist.Enqueue(frame, beat);
        }
        catch (Exception ex)
        {
            MLog($"同步截图异常: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>定位诊断（首次定位 / 首次路径失效各记一次，不刷屏）：打印期望约束与实际匹配节点完整对照（含 AutomationId）。
    /// 级别语义：0=结构路径（唯一锁定，Name 变化不影响）/ 1=精确属性（Name+AutoId+Type 全条件）。
    /// 两级均未命中的场景由调用方的"未匹配"诊断覆盖（打印 ElemPath/ElemName/同 Type 候选节点）。</summary>
    private void LogMatchDiagnostics(TreeSnapshot tree, int nodeId, int matchLevel)
    {
        var t = _config.Target;
        if (!tree.Nodes.TryGetValue(nodeId, out var mn)) return;

        if (matchLevel == 0 && !_firstMatchLogged)
        {
            _firstMatchLogged = true;
            MLog($"首次定位: 级别0(结构路径 {t.ElementPath}) 唯一锁定 节点[{nodeId}] Name=[{mn.Name}] AutoId=[{mn.AutomationId}] Type=[{mn.ControlType}] Depth={mn.Depth}");
        }
        else if (matchLevel == 1)
        {
            if (!_firstMatchLogged)
            {
                _firstMatchLogged = true;
                MLog($"首次定位: 级别1(属性精确 Name+AutoId+Type) 节点[{nodeId}] Name=[{mn.Name}] AutoId=[{mn.AutomationId}] Type=[{mn.ControlType}] Depth={mn.Depth}" +
                     $"{(string.IsNullOrEmpty(t.ElementPath) ? "（任务无结构路径，Name 变化后将无法定位——重建任务可自动记录路径）" : "")}");
            }
            else if (!_degradedLogged && !string.IsNullOrEmpty(t.ElementPath))
            {
                // 路径曾命中过，本轮结构变化失效 → 降级精确属性仍能定位（Name 未变时）
                _degradedLogged = true;
                MLog($"⚠ 结构路径 [{t.ElementPath}] 失效（UI 结构变化：增删/重排兄弟节点），降级为属性精确匹配 节点[{nodeId}] Name=[{mn.Name}] AutoId=[{mn.AutomationId}] Type=[{mn.ControlType}] | " +
                     $"期望: ElemName=[{t.ElementName}] ElemAutoId=[{t.ElementAutomationId ?? "(无)"}] ElemType=[{t.ElementControlType}]");
            }
        }
    }

    /// <summary>在树中定位监控节点（结构路径优先 + 精确属性兜底，不做放宽），返回 (nodeId, path, 属性值表, 匹配级别)。</summary>
    private static (int nodeId, string path, Dictionary<string, string?> values, int matchLevel) SelectMonitoredValues(
        TreeSnapshot tree, MonitorTaskConfig config)
    {
        var t = config.Target;
        var (node, level) = ElementMatcher.FindNode(tree, t.ElementPath, t.ElementName, t.ElementAutomationId, t.ElementControlType);

        if (node is null) return (-1, "", new Dictionary<string, string?>(), -1);

        // 属性采集 + 提取性过滤
        var values = new Dictionary<string, string?>();
        foreach (var p in config.Properties)
            values[p] = node.GetProperty(p);

        foreach (var (k, v) in config.Filter.ExtractValues(node))
            values[k] = v;

        // 路径
        var path = BuildPath(tree, node.Id);
        return (node.Id, path, values, level);
    }

    private static string BuildPath(TreeSnapshot tree, int id)
    {
        var parts = new List<string>();
        int cur = id;
        while (cur != -1 && tree.Nodes.TryGetValue(cur, out var n))
        {
            parts.Add($"{n.ControlType}[{n.Name ?? n.AutomationId ?? n.Id.ToString()}]");
            cur = n.ParentId;
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    // ==== 同步组外部驱动模式 ====
    // 独立模式（默认）：任务自己的线程循环采集（触发→抓树→记录→结束判断）。
    // 同步模式：SyncGroupCoordinator 统一节拍抓树，经 RecordExternalSample 把同一时刻的
    // 快照推给组内各任务记录——时间戳统一为理论 tick 时刻，跨任务严格同刻。

    /// <summary>外部驱动标记：true 时 Start 不起采集线程，快照由同步组协调器推送。</summary>
    public bool ExternallyDriven { get; set; }

    /// <summary>是否已请求停止（同步组协调器据此跳过/剔除任务）。</summary>
    public bool IsStopRequested => _stopRequested;

    /// <summary>配置的采集间隔（毫秒）。</summary>
    public int IntervalMs => _config.Timer.IntervalMs;

    /// <summary>外部驱动模式启动：置 Running 但不起采集线程（Idle/Stopped 均可启动）。</summary>
    public void StartExternal()
    {
        if (State is TaskRunState.Running or TaskRunState.Paused) return;
        if (State is TaskRunState.Completed) return;
        _stopRequested = false;
        _stopEvent.Reset();
        StartedAt = DateTime.Now;
        State = TaskRunState.Running;
        RaiseState();
    }

    /// <summary>外部模式停止落地：由协调器在检测到停止请求后调用（Run 循环不在场，需代为置状态）。</summary>
    public void MarkStopped()
    {
        if (State is TaskRunState.Stopped or TaskRunState.Completed or TaskRunState.Error) return;
        State = TaskRunState.Stopped;
        RaiseState();
    }

    /// <summary>外部模式完成落地：由协调器在组监控时长到期时调用（全组同时完成）。</summary>
    public void MarkCompleted()
    {
        if (State is TaskRunState.Stopped or TaskRunState.Completed or TaskRunState.Error) return;
        State = TaskRunState.Completed;
        RaiseState();
    }

    /// <summary>记录一次外部快照采样（同步组协调器在抓树线程调用）：定位→提取→记录→事件→结束判断。
    /// 时间戳 = 统一 tick 时刻（严格同刻），与本任务实际处理完成时刻无关。</summary>
    public void RecordExternalSample(DateTime tickAt, TreeSnapshot snapshot)
    {
        if (_stopRequested) { MarkStopped(); return; }
        if (State != TaskRunState.Running) return;
        try
        {
            var (nodeId, nodePath, values, matchLevel) = SelectMonitoredValues(snapshot, _config);
            if (nodeId < 0) return; // 本轮未定位到节点：跳过不记空点

            LogMatchDiagnostics(snapshot, nodeId, matchLevel); // 同步模式同样记录定位诊断（一次）

            var records = BuildRecords(tickAt, nodeId, nodePath, values, _config);
            var sample = new MonitorSample(tickAt, nodeId, nodePath, values, records);
            lock (_lock)
            {
                _samples.Add(sample);
                _records.AddRange(records);
            }
            SampleTaken?.Invoke(this, new MonitorTaskEventArgs { Sample = sample });

            // 结束条件判断（与独立模式同款语义）
            var stopCond = StopConditionRuntimeFactory.Create(_config.StopCondition);
            var stopCtx = new StopContext
            {
                Now = tickAt,
                TaskStartedAt = StartedAt,
                SampleCount = SampleCount,
                LastValues = values,
                PreviousValue = null,
            };
            if (stopCond.ShouldStop(stopCtx)) Complete();
        }
        catch
        {
            // 单轮外部采样失败不终止任务
        }
    }

    /// <summary>构造采样记录行：有提取规则时展开为 值1..值N，否则逐属性记录（独立/同步模式共用）。</summary>
    private static List<SampleRecord> BuildRecords(
        DateTime now, int nodeId, string nodePath, Dictionary<string, string?> values, MonitorTaskConfig config)
    {
        var records = new List<SampleRecord>();
        if (config.Extractors is { Count: > 0 })
        {
            var raw = values.Values.FirstOrDefault();
            var extracted = ValueExtractor.ExtractAll(raw, config.Extractors);
            for (int i = 0; i < extracted.Count; i++)
                records.Add(new SampleRecord(now, nodeId, nodePath, $"值{i + 1}", extracted[i]));
        }
        else
        {
            foreach (var (k, v) in values)
                records.Add(new SampleRecord(now, nodeId, nodePath, k, v ?? ""));
        }
        return records;
    }

    /// <summary>分片睡眠：50ms 粒度检查停止请求，请求后立即返回（替代整段 Thread.Sleep）。</summary>
    private void InterruptibleSleep(int totalMs)
    {
        // 事件等待替代旧版固定 50ms 分片轮询：精确睡到理论下一拍，停止请求即时唤醒。
        // 旧实现每片固定 50ms、剩余哪怕 10ms 也睡满一片——节拍被固定 +50ms 过冲
        // （50ms 配置实测 106-130ms/拍的主要成分）。返回 true = 被停止请求唤醒。
        if (totalMs > 0)
            _stopEvent.WaitHandle.WaitOne(totalMs);
    }

    /// <summary>终态排空：后台落盘队列 Flush（完成/停止/出错三个终态 + Dispose 各调用一次），
    /// 保证"任务完成/停止"日志出现时所有截图已落盘。</summary>
    private void FlushShotPersist() => _shotPersist?.Flush();

    public void Dispose()
    {
        RequestStop();
        // 等待采集线程真正退出（抓树中的 UIA 调用可能阻塞数秒），确保移除任务后不再有采集活动
        if (_thread.IsAlive) _thread.Join(3000);
        _shotPersist?.Dispose(); // 含排空（线程已退出，不会再有入队）
        _shotPersist = null;
        _stopEvent.Dispose();
        GC.SuppressFinalize(this);
    }
}
