// 录制任务执行引擎：树形步骤遍历（action/loop/delay/timer/trigger/screenshot/notify/prompt/parallel），STA 后台线程，可取消
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Filters;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Uia;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>任务运行状态。</summary>
public enum RecTaskRunState
{
    Pending,      // 待启动
    Running,      // 运行中
    WaitingTimer, // 等待定时时刻
    WaitingTrigger, // 等待元素触发条件
    Completed,    // 全部步骤完成
    Failed,       // 某步骤失败中止
    Cancelled,    // 用户停止
}

/// <summary>运行状态快照（UI 线程轮询/事件刷新用）。</summary>
public sealed class TaskRunSnapshot
{
    public RecTaskRunState State { get; init; }
    public string CurrentStep { get; init; } = "";
    public int CurrentIndex { get; init; }      // 扁平序号（进度显示）
    public int TotalSteps { get; init; }        // 启用的扁平步骤数
    public int LoopRound { get; init; }         // 当前循环轮次（无循环=0）
    /// <summary>正在执行的步骤节点 Id：UI 用它在步骤树里标"当前行"（扁平序号在循环里会回绕，Id 不会）。</summary>
    public Guid? CurrentNodeId { get; init; }
    public string? LastError { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime? EndedAt { get; init; }
}

/// <summary>
/// 录制任务执行器：在 STA 线程上按树遍历执行步骤。
/// - action：经 elementResolver 重定位后 PatternActionRunner 执行（Input/coord 记录无需元素）
/// - loop：子步骤重复 N 次（轮间隔可配）
/// - delay：可取消等待
/// - timer：等待到指定时刻（已过则立即继续）
/// - trigger：轮询元素属性，条件满足后执行子步骤（无子步骤=纯等待点）；超时失败
/// - screenshot：按 spec 重定位目标元素 → 置前 + 高亮框感知 → 截图保存
/// - notify：弹 Windows 弹窗通知（发后即忘）；prompt：模态等待用户确认/输入（取消=失败）
/// - readvalue/calc：读元素属性 / 算术表达式 → 存任务变量；condition：满足条件才执行子步骤
/// - parallel：子步骤各自 STA 线程并发执行，全部结束才继续（任一失败=组失败）；任务变量经 _varsGate 串行
/// - 变量经 {名} 在动作参数、条件两侧、表达式里引用（任务运行内共享）
/// </summary>
public sealed class RecordingTaskRunner : IDisposable
{
    private readonly Func<string, A11yElement?> _elementResolver;
    /// <summary>带徽章的读路径定位器（定位缓存 B 方案）：命中元素 + rid 活性徽章；徽章缺省=不可快校验。</summary>
    private readonly Func<string, Uia.LocatedElement?> _locatedResolver;
    /// <summary>UI 交互通道（截图高亮 / 弹窗通知 / 模态用户应答），App 注入、主线程 Dispatcher 上执行。
    /// null 或通道为 null = 对应交互不可用（通知静默跳过；弹窗步骤按失败处理）。</summary>
    private readonly PlaybackUi? _ui;
    private readonly CancellationTokenSource _cts = new();
    private ParallelBranchPool? _parallelPool; // 并行分支槽位线程池（一次 Run 一套，随任务终止回收）
    private readonly HashSet<Guid> _chainSkipped = new(); // 链内已由链头代理求值且未命中的成员（容器轮询到时短路跳过）
    private readonly HashSet<Guid> _chainHit = new();     // 链内命中的成员（子步骤已由链头代理执行完；轮询到时静默跳过且不覆盖其命中记账）
    private int _failedSteps;          // 失败继续运行模式的失败计数（收尾定最终态：>0=失败）
    private string _lastFailure = "";  // 最后一次失败原因（收尾 error 文本）
    private Thread? _thread;
    private volatile TaskRunSnapshot _snapshot = new() { State = RecTaskRunState.Pending };
    private readonly ActionReplayer _replayer = new();
    /// <summary>最近一次元素解析的附注（weak 定位原因）；空串=正常定位。</summary>
    private string _resolveNote = "";
    // ★ 读路径定位缓存（B 方案：rid 快校验，2026-12-23）：首拍全量定位（取窗根+树遍历+身份读值+包装），
    //   后续拍对缓存元素活查 RuntimeId（~1ms）证明"还活着且还是那个实例"→ 直接复用，四段成本全免。
    //   · 带徽章：信任到徽章死为止（死/抛错 → 当拍全量重定位）；位置漂移由周期全校验独立线程兜底
    //     （LocateRefresh 梯度间隔；drifted → 缓存失效，下一拍全量重定位，fail-closed 语义不变）。
    //   · 无徽章（元素没 rid / 解析器不带徽章）：退回 150ms TTL 短缓存（原"同拍两源一致"语义）。
    //   只用于读类（监控/截图/触发器读值）；动作路径不走缓存——写后回读重定位要拿动作后的
    //   新 COM 引用，缓存会喂回旧引用使 unverified/mismatch 判定失真。解析失败不缓存（fail-closed）。
    private static readonly TimeSpan ReadResolveTtl = TimeSpan.FromMilliseconds(150);
    private readonly Dictionary<string, (A11yElement Elem, Uia.LocatedElement? Located, DateTime Tick)> _readResolveCache = new();
    /// <summary>周期全校验线程（独立于采集线程——全校验的跨进程遍历不占采集节奏；梯度间隔见 LocateRefresh）。</summary>
    private Thread? _locateVerifier;

    /// <summary>读类步骤的元素解析（定位缓存：rid 快校验优先，无徽章退回 150ms TTL）。线程安全——并行组子线程并发读。
    /// 返回 LocatedElement（含 raw 活读通道）；值/矩形一律经它 LiveRead/LiveRect 每拍活读（新鲜度契约）。</summary>
    private Uia.LocatedElement? ResolveForReadLocated(string spec)
    {
        var now = DateTime.Now;
        lock (_readResolveCache)
        {
            if (_readResolveCache.TryGetValue(spec, out var hit))
            {
                if (hit.Located is { HasBadge: true } badge)
                {
                    if (Uia.ProfileProbe.Measure("定位.rid快校验", badge.BadgeAlive))
                        return hit.Located;
                    _readResolveCache.Remove(spec); // 徽章已死：废条目出缓存，全量重定位说话
                }
                else if (now - hit.Tick < ReadResolveTtl)
                {
                    return hit.Located;
                }
            }
        }
        var located = _locatedResolver(spec);
        if (located is not null)
            lock (_readResolveCache) { _readResolveCache[spec] = (located.Elem, located, now); }
        return located;
    }

    /// <summary>循环首拍 dry-run 预拍（2026-12-25，取代 2026-12-24 的定位/WGC 定向预热）：对循环子树里的
    /// 读类步骤（监控/截图/读值）真实执行一遍、产物全丢弃——把首拍一次性成本整体挪到计时墙钟外。
    /// 并行组整组下沉到槽位线程池上预拍（2026-12-25 补：池线程创建+STA/COM 初始化+池线程 JIT 也是
    /// 首拍一次性成本，实测 10ms 档首跑 周期 max 20.4ms vs 热跑 13-14ms、丢 ~5 拍）。动作/触发器/弹窗
    /// 绝不重放（会对目标多点一次）；常规（非快速）截图只热定位不捕获（高亮闪屏是用户可见副作用）。
    /// best-effort：单步失败静默跳过（真拍按原语义 fail-closed 报错），取消立即穿透。</summary>
    private void DryRunLoopBeat(StepNode node)
    {
        Uia.WgcFrameSource.WarmupDevice(); // 进程级设备熔断预热保留；窗口会话由 dry 截图自然建（miss 也在墙钟外）
        DryRunSteps(node.Children);
    }

    /// <summary>预拍递归：读类叶就地拍；并行组下沉池线程整组拍；其余容器（循环/条件等）递归找读类叶。</summary>
    private void DryRunSteps(List<StepNode> steps)
    {
        foreach (var child in steps)
        {
            if (!child.IsEnabled) continue;
            _cts.Token.ThrowIfCancellationRequested();
            try
            {
                switch (child.Kind)
                {
                    case StepKinds.Parallel:
                        DryRunParallelGroup(child);
                        break;
                    case StepKinds.Monitor:
                    case StepKinds.Screenshot:
                    case StepKinds.ReadValue:
                        DryRunReadLeaf(child);
                        break;
                    default:
                        DryRunSteps(child.Children); // 容器不下拍：下沉找读类叶（动作/延时/弹窗绝不重放）
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLog.Write("TASK", $"首拍 dry-run 跳过（{child.DisplayText}）: {ex.Message}");
            }
        }
    }

    /// <summary>并行组预拍：真建槽位线程池 + 分支经 RunAll 派发到各自槽位 STA 线程上 dry（产物全丢弃）——
    /// 池创建/线程自旋/COM 初始化与真拍同通道完成，beat 1 只剩真实工作。失败静默（真拍 fail-closed 不变）。</summary>
    private void DryRunParallelGroup(StepNode node)
    {
        var branches = node.Children.Where(c => c.IsEnabled).ToList();
        if (branches.Count == 0) return;
        _parallelPool ??= new ParallelBranchPool(_cts.Token, Task.Name);
        var actions = branches.Select(b => (Action)(() => DryRunSteps(new List<StepNode> { b }))).ToList();
        Uia.ProfileProbe.Measure("并行.RunAll", () => _parallelPool.RunAll(actions));
    }

    /// <summary>单个读类叶的预拍分派（与真拍同一执行方法，dryRun 截断产物）。</summary>
    private void DryRunReadLeaf(StepNode leaf)
    {
        switch (leaf.Kind)
        {
            case StepKinds.Monitor: ExecuteMonitorStep(leaf, dryRun: true); break;
            case StepKinds.Screenshot: ExecuteScreenshot(leaf, dryRun: true); break;
            case StepKinds.ReadValue: ExecuteReadValue(leaf, dryRun: true); break;
        }
    }

    /// <summary>旧签名兼容：只要包装元素（无活读需求的调用点：存在性检查等）。</summary>
    private A11yElement? ResolveForRead(string spec)
        => ResolveForReadLocated(spec)?.Elem;

    /// <summary>按梯度间隔启动周期全校验线程（仅当任务含读类步骤且预期时长 ≥5min；短任务只靠快校验）。</summary>
    private void StartLocateVerifierIfWarranted(List<StepNode> flat)
    {
        var hasRead = flat.Exists(n => n.Kind is StepKinds.Monitor or StepKinds.Screenshot or StepKinds.ReadValue);
        if (!hasRead) return;
        var interval = LocateRefresh.IntervalFor(ExpectedRunDuration());
        if (interval is not { } iv) return;
        _locateVerifier = new Thread(() => LocateVerifierLoop(iv))
        {
            IsBackground = true,
            Name = $"LocateVerify:{Task.Name}",
        };
        _locateVerifier.SetApartmentState(ApartmentState.STA); // UIA COM 与采集线程同口径
        _locateVerifier.Start();
        AppLog.Write("TASK", $"定位缓存：rid 快校验已启用；周期全校验每 {iv.TotalSeconds:F0}s 一次（独立线程，不占采集节奏）");
    }

    private void StopLocateVerifier()
    {
        if (_locateVerifier is null) return;
        try { _cts.Cancel(); } catch { /* 已取消 */ }
        _locateVerifier.Join(2000);
        _locateVerifier = null;
    }

    /// <summary>任务预期时长（梯度全校验周期的依据）：启用 loop 步骤的时长贡献求和
    /// （duration=LoopDurationMs；deadline=自此刻起的挂钟跨度）。无 loop → TimeSpan.Zero（未知，按 1h 档）。</summary>
    private TimeSpan ExpectedRunDuration()
    {
        var startedAt = DateTime.Now;
        var total = TimeSpan.Zero;
        foreach (var node in FlattenEnabled(Task.Steps))
        {
            if (node.Kind != StepKinds.Loop) continue;
            switch (node.LoopEndMode)
            {
                case LoopEndModes.Duration: total += TimeSpan.FromMilliseconds(node.LoopDurationMs); break;
                case LoopEndModes.Deadline:
                    if (node.LoopDeadline > startedAt) total += node.LoopDeadline - startedAt;
                    break;
            }
        }
        return total;
    }

    /// <summary>周期全校验循环（独立线程）：对带徽章的缓存条目按梯度间隔全量重定位——
    /// 命中 → 换新元素与徽章（缓存保鲜）；drifted → 缓存失效并记日志（下一拍全量重定位，
    /// 该拍按 drifted fail-closed 失败，与无缓存时的每拍校验同语义）。
    /// 全校验的跨进程遍历只发生在此线程，采集线程只做 ~1ms 的 rid 快校验。</summary>
    private void LocateVerifierLoop(TimeSpan interval)
    {
        while (!_cts.IsCancellationRequested)
        {
            try { if (_cts.Token.WaitHandle.WaitOne(interval)) break; }
            catch (ObjectDisposedException) { break; }
            string[] specs;
            lock (_readResolveCache)
                specs = _readResolveCache.Where(kv => kv.Value.Located is { HasBadge: true }).Select(kv => kv.Key).ToArray();
            foreach (var spec in specs)
            {
                if (_cts.IsCancellationRequested) break;
                Uia.LocatedElement? fresh = null;
                try { fresh = Uia.ProfileProbe.Measure("定位.周期全校验", () => _locatedResolver(spec)); }
                catch { /* 单条失败按 drifted 处理 */ }
                if (fresh is not null)
                {
                    lock (_readResolveCache)
                    {
                        if (_readResolveCache.ContainsKey(spec)) // 已被采集线程移除/清空的条目不复活
                            _readResolveCache[spec] = (fresh.Elem, fresh, DateTime.Now);
                    }
                }
                else
                {
                    lock (_readResolveCache) _readResolveCache.Remove(spec);
                    AppLog.Write("TASK", $"定位周期全校验：spec 漂移 → 缓存失效，下一拍全量重定位: {TruncSpec(spec)}");
                }
            }
        }
    }

    private static string TruncSpec(string spec) => spec.Length <= 60 ? spec : spec[..60] + "…";

    /// <summary>任务变量（readvalue/calc/prompt-input 步骤写入；动作参数与条件两侧经 {名} 引用）。
    /// 名不区分大小写；一次任务运行内共享，启动时清空。
    /// ★ 内置默认变量（每步自动维护，用户直接 {名} 引用）：lastResult=最近一步结果（旧名 last 别名兼容）/ lastOk=最近一步是否成功
    /// index=当前步骤序号(1起) / round=当前循环轮次(0=循环外) / total=启用步骤总数。
    /// ★ 并行组子线程并发读写此字典——一切访问必须持 _varsGate（读侧用 VarsSnapshot() 取快照再替换）。</summary>
    private readonly Dictionary<string, string> _vars = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>任务变量并发锁（并行组子线程与主回放线程共用）。</summary>
    private readonly object _varsGate = new();
    /// <summary>监控采样收集（项3 自动保存）：ExecuteMonitorStep 按步勾选 AutoSaveData 收集，
    /// Run() 收尾统一落盘 CSV/HTML（MonitorDataExport）。并行组子线程并发收集 → 持 _varsGate 追加。</summary>
    private readonly List<MonitorStepSample> _monitorSamples = new();
    /// <summary>任一监控步勾选了自动生成 HTML 报告（随采样一并落盘）。</summary>
    private volatile bool _monitorWantsReport;
    /// <summary>项3 加固：增量落盘写线程（任一启用监控步勾选自动保存时创建——采样线程只入队不碰磁盘，
    /// 写线程 定时1s/定量64条 双条件刷盘；中断/停止/失败 出口 FlushSync 收余量）。null=未启用或创建失败（走全量回退）。</summary>
    private MonitorDataWriter? _dataWriter;

    // ==== 步骤寻址结果表（项10，2026-12-23 批3）====
    /// <summary>节点引用 → 步骤树序号（IndexText 同款编号：根级 1、2…；子级 1.1、1.1.1…，与步骤树显示一致）。
    /// Run() 启动时对全树（含禁用步骤，编号口径与 UI 显示一致）一次性构建。</summary>
    private readonly Dictionary<StepNode, string> _nodeIndexText = new();
    /// <summary>稳定引用号 RefId → 本次运行步骤序号：{@id.Field} 取数源（20261231 C 方案）。
    /// 序号表仍以树位置为内部记账键；稳定引用在求值时经此表定位到原节点，插入/删除/移动不改变引用目标。</summary>
    private readonly Dictionary<string, string> _refIdToIndex = new(StringComparer.Ordinal);
    /// <summary>已执行步骤的结果（序号 → RunResult 文本）：{N.Result} 的取数源。
    /// 序号不在表里=该步尚未执行（条件跳过/在引用点之后）→ 替换处 fail-closed 报错，绝不静默空串。</summary>
    private readonly Dictionary<string, string> _stepResults = new(StringComparer.Ordinal);
    /// <summary>已执行步骤的基础字段记账（序号 → 开始/结束时刻与成败）：{N.Ok}/{N.StartTime}/{N.EndTime} 的取数源
    /// （20261225 触发变量重构，20261228 字段英文化）。整步执行完才落账（执行中自引用=fail-closed，与 {N.Result} 同口径）。</summary>
    private readonly Dictionary<string, (DateTime Start, DateTime End, bool Ok)> _stepRuns = new(StringComparer.Ordinal);
    /// <summary>本次运行经 ShotPersister 后台落盘的截图文件（快速路径入队时记，持 _varsGate 写）：
    /// 聚合 {ok} 引用侧的"保存完成"等待清单（20261228——慢速同步路线不走此清单，保存已随步骤完成）。</summary>
    private readonly List<string> _persisterShotFiles = new();

    /// <summary>任务变量只读视图（测试/UI 展示用）。每次取快照副本——并行组运行期间后台线程仍在写入，
    /// 直接暴露活字典会与 _varsGate 的加锁纪律打架。</summary>
    public IReadOnlyDictionary<string, string> Variables
    {
        get { lock (_varsGate) return new Dictionary<string, string>(_vars, _vars.Comparer); }
    }

    /// <summary>变量替换用的快照：{名} 替换读一批一致值，不在锁内做正则/求值（缩短临界区）。</summary>
    private Dictionary<string, string> VarsSnapshot()
    {
        lock (_varsGate)
        {
            var snap = new Dictionary<string, string>(_vars, _vars.Comparer);
            return snap;
        }
    }

    /// <summary>替换用快照：在普通变量快照基础上，把时间类型变量填成“此刻”按各自 TimeFormat 格式化的时间
    /// （20261231 用户需求：引用时间变量的步骤取运行时当前时间；同一替换调用内同一时点，下一次替换取新时刻）。</summary>
    private Dictionary<string, string> VarsSnapshotForSubstitution()
    {
        var snap = VarsSnapshot();
        if (Task.Variables.Count == 0) return snap;
        var now = DateTime.Now;
        foreach (var v in Task.Variables)
            if (v.Type == VarTypes.Time)
                snap[v.Name] = VarTypes.FormatTime(now, v.TimeFormat);
        return snap;
    }

    /// <summary>构建步骤序号表（项10）：树形递归编号——根级 1..n，子级父号.j，与步骤树 IndexText 显示同款。
    /// 全树含禁用步骤都编号（编号是"位置"，与 UI 显示一致，禁用与否不影响后面步骤的序号）。</summary>
    private void BuildStepNumbering()
    {
        _nodeIndexText.Clear();
        _refIdToIndex.Clear();
        StepRefs.EnsureRefIds(Task.Steps); // 旧任务缺 RefId 时补齐（稳定引用前提；数值引用兼容路径不受影响）
        void Walk(List<StepNode> list, string prefix)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var idx = prefix.Length == 0 ? $"{i + 1}" : $"{prefix}{i + 1}";
                _nodeIndexText[list[i]] = idx;
                if (list[i].RefId > 0) _refIdToIndex[list[i].RefId.ToString()] = idx;
                Walk(list[i].Children, idx + ".");
            }
        }
        Walk(Task.Steps, "");
    }

    /// <summary>步骤结果记账（项10）：每步执行完（成功或失败）把 RunResult 写进序号表，供 {N.Result} 取用。</summary>
    private void RecordStepResult(StepNode node, string result)
    {
        if (!_nodeIndexText.TryGetValue(node, out var idx)) return;
        lock (_varsGate) _stepResults[idx] = result ?? "";
    }

    /// <summary>步骤基础字段记账（20261225 触发变量重构）：每步执行完（成功或失败）落 开始/结束时刻与成败，
    /// 供 {N.Ok}/{N.StartTime}/{N.EndTime} 取用。开始时刻由 ExecuteNode 捕获传入（执行时长含子步骤）。</summary>
    private void RecordStepRun(StepNode node, DateTime start, DateTime end, bool ok)
    {
        if (!_nodeIndexText.TryGetValue(node, out var idx)) return;
        lock (_varsGate) _stepRuns[idx] = (start, end, ok);
    }

    /// <summary>变量替换（全任务统一入口）：聚合 {ok}/{startTime}/{endTime}（20261228，须先于普通 {变量}——
    /// 保留名不在 _vars 里，后替换会被通用通道当未定义变量抛错）+ {变量} + 项10 {N.字段} 步骤寻址
    /// （Result/Ok/StartTime/EndTime，20261228 英文化，不留旧中文名别名）。
    /// {N.字段} fail-closed——序号不存在 / 序号存在但该步尚未执行完（被禁用、条件跳过、正在执行或排在引用点之后）
    /// 都抛出并说明原因，绝不静默替换为空串（引用错步比报错更坏）。</summary>
    private string SubstituteText(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || !raw.Contains('{')) return raw ?? "";
        var text = TaskExpression.AggregateVarPattern.Replace(raw, m =>
        {
            var name = m.Groups[1].Value.ToLowerInvariant();
            return name == "ok" ? EvalAggregateOk() : EvalAggregateTime(name == "starttime");
        });
        text = TaskExpression.Substitute(text, VarsSnapshotForSubstitution());
        return TaskExpression.StepResultPattern.Replace(text, m =>
        {
            var idText = m.Groups[1].Value;
            var field = m.Groups[2].Value;
            lock (_varsGate)
            {
                string idx;
                if (idText.StartsWith("@", StringComparison.Ordinal))
                {
                    // 稳定引用 {@RefId.Field}：按 RefId 查当前步骤序号（步骤位置变化不影响目标）
                    var key = idText[1..];
                    if (!_refIdToIndex.TryGetValue(key, out idx!))
                        throw new InvalidOperationException(
                            $"引用的步骤 {idText} 不存在（稳定 Id 未找到——该步骤可能已被删除，请重新选择变量）");
                }
                else
                {
                    idx = idText; // 旧位置型引用 {N.Field}：兼容未迁移任务，按当前树序号解析
                }
                // 错误文案按当前步骤序号显示（与 UI 一致；内部仍用稳定 RefId 定位）
                var displayId = idText.StartsWith("@", StringComparison.Ordinal) ? "@" + idx : idText;
                var displayToken = $"{{{displayId}.{field}}}";

                if (field == "Result") // {N.Result}/{@id.Result}（RunResult 文本，执行完即落账）
                {
                    if (!_stepResults.TryGetValue(idx, out var r))
                        throw new InvalidOperationException(_nodeIndexText.ContainsValue(idx)
                            ? $"步骤 {displayId} 尚未执行（被条件跳过，或排在引用它的步骤之后），{displayToken} 不可用"
                            : $"引用的步骤 {displayToken} 不存在（步骤树没有该步骤——请重新核对引用）");
                    return r ?? "";
                }
                // {N.Ok}/{N.StartTime}/{N.EndTime}：整步执行完才落账
                if (!_nodeIndexText.ContainsValue(idx))
                    throw new InvalidOperationException($"引用的步骤 {displayToken} 不存在（步骤树没有该步骤——请重新核对引用）");
                if (!_stepRuns.TryGetValue(idx, out var run))
                    throw new InvalidOperationException($"步骤 {displayId} 尚未执行完（被禁用/条件跳过/正在执行/排在引用点之后），{displayToken} 不可用");
                return field == "Ok" ? (run.Ok ? "True" : "False")
                    : field == "StartTime" ? run.Start.ToString("HH:mm:ss")
                    : run.End.ToString("HH:mm:ss");
            }
        });
    }

    /// <summary>聚合 {ok}（20261228 用户定口径）：前面已执行步骤全部成功才 True；截图步骤以**保存完成**为准——
    /// 等待本运行全部后台落盘帧出结果（上限 10s：编码 30-45ms/帧，串行清队列的正常余量），超时/失败都按 False。
    /// 等待在 _varsGate 外做（最长秒级，不能锁着并发读侧干等）；尚无已执行完步骤=fail-closed。</summary>
    private string EvalAggregateOk()
    {
        List<string> files;
        lock (_varsGate) files = new List<string>(_persisterShotFiles);
        if (files.Count > 0)
        {
            var (persisted, saved) = Uia.ShotPersister.WaitForFiles(files, TimeSpan.FromSeconds(10));
            if (!persisted)
                throw new InvalidOperationException("{ok} 不可用：有截图在 10 秒内未确认保存完成（聚合 Ok 以落盘完成为准）");
            if (!saved) return "False"; // 有帧落盘失败 → 聚合=False（保存没完成就不算成功）
        }
        lock (_varsGate)
        {
            if (_stepRuns.Count == 0)
                throw new InvalidOperationException("{ok} 不可用：尚无已执行完的步骤（第一步骤执行前没有聚合结果）");
            return _stepRuns.Values.All(r => r.Ok) ? "True" : "False";
        }
    }

    /// <summary>聚合 {startTime}=第一步骤开始时刻 / {endTime}=上一步骤（最近完成步骤）结束时刻。
    /// min/max 对已执行集取——并行组下取"最早开工/最晚收工"，与"整体跨度"口径一致。尚无已执行完步骤=fail-closed。</summary>
    private string EvalAggregateTime(bool first)
    {
        lock (_varsGate)
        {
            if (_stepRuns.Count == 0)
                throw new InvalidOperationException(first
                    ? "{startTime} 不可用：尚无已执行完的步骤（第一步骤执行前没有开始时刻）"
                    : "{endTime} 不可用：尚无已执行完的步骤（上一步骤收工前没有结束时刻）");
            return first
                ? _stepRuns.Values.Min(r => r.Start).ToString("HH:mm:ss")
                : _stepRuns.Values.Max(r => r.End).ToString("HH:mm:ss");
        }
    }

    public RecordingTask Task { get; }
    public Guid TaskId => Task.Id;
    public TaskRunSnapshot Snapshot => _snapshot;
    /// <summary>状态变化回调（后台 STA 线程触发，UI 需自行调度）。</summary>
    public event Action<TaskRunSnapshot>? StateChanged;

    public RecordingTaskRunner(RecordingTask task, Func<string, A11yElement?> elementResolver,
        PlaybackUi? ui = null, Func<string, Uia.LocatedElement?>? locatedResolver = null)
    {
        Task = task;
        _elementResolver = elementResolver;
        // 定位缓存 B 方案：未注入带徽章解析器时用旧解析器包一层（无徽章 → 快校验禁用，行为=原 150ms 短缓存）
        _locatedResolver = locatedResolver ?? (spec => _elementResolver(spec) is { } e ? new Uia.LocatedElement(e, null) : null);
        _ui = ui;
    }

    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = $"RecTask:{Task.Name}",
        };
        _thread.SetApartmentState(ApartmentState.STA); // UIA COM + PatternActionRunner 要求 STA
        _thread.Start();
    }

    public void Stop() => _cts.Cancel();

    public void Dispose()
    {
        // ★ 只取消、不 Dispose 凭据：后台线程可能还在 ThrowIfCancellationRequested() / Sleep 里
        //   访问 token，立刻 Dispose 会让它抛 ObjectDisposedException，被外层当成 Failed 记日志
        //   （表现为"点了停止却报失败"）。CancellationTokenSource 很轻，一次回放一个，随 GC 回收。
        try { _cts.Cancel(); } catch { /* 已释放 */ }
        _parallelPool?.Dispose(); // 兜底：任务线程已死时的保险丝（Join 2s 超时，不阻断关闭）
        _parallelPool = null;
        _replayer.Dispose();
    }

    // ==== 内部执行 ====

    private void Run()
    {
        Set(RecTaskRunState.Running, "启动");
        lock (_varsGate) { _vars.Clear(); _stepResults.Clear(); _stepRuns.Clear(); _persisterShotFiles.Clear(); }
        _failedSteps = 0;
        _lastFailure = "";
        Uia.ProfileProbe.Reset(); // E5 埋点：每个任务独立样本窗口
        BuildStepNumbering(); // 项10：步骤序号表（{N.Result} 取数与 fail-closed 校验的依据）
        var index = 0;
        var endedByStop = false;
        try
        {
            // 任务级变量声明 → 初值注入（fail-closed：名不合法/重名=任务失败）；
            // ★ 必须在 try 内抛——本方法跑在后台 STA 线程，逃出 try = 进程崩溃
            SeedDeclaredVariables();
            var flat = FlattenEnabled(Task.Steps).ToList();
            // 内置变量 total 已退场（20261228）：只有循环步骤才有 index/total——循环体每轮写入
            StartMonitorDataWriter(flat); // 项3 加固：首拍前建 CSV 文件，增量写线程就位
            StartLocateVerifierIfWarranted(flat); // 定位缓存：梯度周期全校验（独立线程，不占采集节奏）
            for (var i = 0; i < Task.Steps.Count; i++)
            {
                if (_cts.IsCancellationRequested) break;
                var step = Task.Steps[i];
                if (!step.IsEnabled) continue;
                try
                {
                    ExecuteNode(step, flat, ref index, round: 0, siblings: Task.Steps);
                }
                catch (StepSignalException sig)
                {
                    // 项5 任务级兜底：stop=全任务终止（按正常完成记账，不判失败）；
                    // break/continue 到根级=无外层容器，按跳过处理并记账（不静默、也不失败）；
                    // goto=根级认领（目标必在根列表且在本步之后——ExecuteGoto 已校验，这里兜运行期手改的口子）
                    if (sig.SignalKind == StepKinds.StopTask)
                    {
                        AppLog.Write("TASK", "StopTask step: 任务被「停止任务」步骤终止（按正常完成记账）");
                        Set(RecTaskRunState.Completed, "已由停止任务步骤终止");
                        endedByStop = true;
                        break;
                    }
                    if (sig.SignalKind == StepKinds.Goto)
                    {
                        var targetIdx = Task.Steps.FindIndex(s => s.Id == sig.TargetId);
                        if (targetIdx < 0)
                            throw new InvalidOperationException("跳转目标不存在或不与跳转步骤同层——只支持同一父列表内的向后跳转");
                        if (targetIdx <= i)
                            throw new InvalidOperationException($"只允许向后跳转——目标「{Brief(Task.Steps[targetIdx].DisplayText)}」在本步骤之前，向前跳有死循环风险，重复执行请用循环步骤");
                        if (!Task.Steps[targetIdx].IsEnabled)
                            throw new InvalidOperationException($"跳转目标「{Brief(Task.Steps[targetIdx].DisplayText)}」已禁用——请先启用目标步骤或改选其他目标");
                        AppLog.Write("TASK", $"Goto: 根级认领跳转 → [{targetIdx}] {Brief(Task.Steps[targetIdx].DisplayText)}（跳过 {targetIdx - i - 1} 步）");
                        i = targetIdx - 1; // for 自增后落在目标
                        continue;
                    }
                    AppLog.Write("TASK", $"Signal step: {sig.SignalKind} 无外层 循环/触发器 容器，按跳过处理（后续步骤继续）");
                }
            }
            if (!endedByStop)
            {
                if (_cts.IsCancellationRequested)
                    Set(RecTaskRunState.Cancelled, "已停止");
                else if (_failedSteps > 0)
                    // 失败继续运行：跑完了但仍有失败——最终态如实记失败（不把"继续跑完"洗成"完成"）
                    Set(RecTaskRunState.Failed, "失败",
                        error: $"{_failedSteps} 个步骤失败（失败继续运行模式：已跳过并跑完剩余步骤）——最后失败: {_lastFailure}");
                else
                    Set(RecTaskRunState.Completed, "完成");
            }
        }
        catch (OperationCanceledException)
        {
            Set(RecTaskRunState.Cancelled, "已停止");
        }
        catch (Exception ex)
        {
            AppLog.Write("TASK", $"RecordingTask '{Task.Name}' FAILED: {ex.Message}");
            Set(RecTaskRunState.Failed, "失败", error: ex.Message);
        }
        StopLocateVerifier(); // 全校验线程随任务终止（自然完成也停——过期条目不跨任务解析）
        _parallelPool?.Dispose(); // 槽位工作线程随任务终止（跨 run 不复用：新 run 新池，WGC 会话每 run 重建一次=与串行同代价）
        _parallelPool = null;
        // 项C：快速截图后台编码队列冲刷——完成/失败/停止三条出口都等余量落盘（帧已取到的不丢）
        if (!Uia.ShotPersister.FlushAll(TimeSpan.FromSeconds(10)))
            AppLog.Write("TASK", "截图后台落盘 10s 未清空队列，剩余帧由后台线程继续处理（不丢，详见 SHOT 日志）");
        // E5 埋点（2026-12-23 拍距塌方实验）：完成/失败/停止三条出口都出分段汇总（定案后移除）
        var prof = Uia.ProfileProbe.Summary();
        if (prof.Length > 0)
            AppLog.Write("TASK", $"埋点汇总: {prof}");
        // 项3：监控采样自动落盘——完成/失败/停止三条出口都生成（已采到的数据不随任务失败丢掉）
        FinalizeMonitorData();
    }

    /// <summary>任务收尾（项3 加固增量版）：FlushSync 收增量余量 → Dispose 写线程 → HTML 报告从内存留底
    /// 生成 → 产物路径回填到勾选保存的监控步（LastArtifacts → 查看结果弹窗"打开所在文件夹"）。
    /// · 写线程缺席/创建失败 → 回退全量 Generate（内存留底一次性补写，旧行为兜底）。
    /// · 余量未全落盘 → ⚠ 记日志（如文件仍被 Excel 占用），不判任务失败；内存留底不丢，重跑可补。
    /// 无采样/落盘失败不产生文件，不抛。</summary>
    private void FinalizeMonitorData()
    {
        List<MonitorStepSample> samples;
        bool report;
        lock (_varsGate) { samples = new List<MonitorStepSample>(_monitorSamples); report = _monitorWantsReport; }
        if (samples.Count == 0) return;

        string? csvPath;
        if (_dataWriter is { } writer)
        {
            var drained = writer.FlushSync(); // 停线程+余量兜底直写（超时/失败如实报告）
            writer.Dispose();
            csvPath = writer.Path;
            if (!drained)
                AppLog.Write("TASK", $"⚠ 监控 CSV 尚有 {writer.Pending} 条未落盘（文件可能仍被占用；已采数据内存留底不丢）: {csvPath}");
        }
        else
        {
            csvPath = null; // 写线程缺席（未启用保存的监控步已被 samples.Count==0 拦住 / 建文件失败）→ 走回退
        }
        if (csvPath is null)
        {
            // 回退通道：写线程创建失败（磁盘/权限问题）——内存留底一次性补写
            var fallback = MonitorDataExport.Generate(Task.Name, withReport: false, samples);
            csvPath = fallback.Count > 0 ? fallback[0] : null;
        }

        var paths = new List<string>();
        if (csvPath is not null) paths.Add(csvPath);
        if (report)
        {
            var html = MonitorDataExport.GenerateHtml(Task.Name, samples); // 报告始终任务结束生成（用户拍板）
            if (html is not null) paths.Add(html);
        }
        if (paths.Count == 0) return;
        foreach (var n in FlattenEnabled(Task.Steps))
            if (n.Monitor is { AutoSaveData: true })
                n.LastArtifacts.AddRange(paths);
    }

    /// <summary>项3 加固：任一启用监控步勾选自动保存 → 运行起始建 CSV 文件（文件名=起始时刻，
    /// 回放期间随时可打开看已落盘数据）并启动增量写线程。值列数取各步提取规则数最大值（追加写定死列）。
    /// 创建失败 ⚠ 记日志、任务继续（收尾走内存留底全量回退）——保存手段故障不该拦住监控本身。</summary>
    private void StartMonitorDataWriter(List<StepNode> flat)
    {
        var saving = flat.Where(n => n.Monitor is { AutoSaveData: true }).ToList();
        if (saving.Count == 0) return;
        try
        {
            var columns = saving.Max(n => Math.Max(1, n.Monitor!.Extractors.Count));
            var writer = new MonitorDataWriter(MonitorDataExport.NewCsvPath(Task.Name), columns);
            writer.Start();
            _dataWriter = writer;
            AppLog.Write("TASK", $"监控增量落盘已启动: {writer.Path}（值{columns} 列，定时{MonitorDataWriter.FlushIntervalMs}ms/定量{MonitorDataWriter.FlushSize}条 自适应刷盘）");
        }
        catch (Exception ex)
        {
            AppLog.Write("TASK", $"⚠ 监控 CSV 建文件失败（收尾将用内存留底一次性补写）: {ex.Message}");
        }
    }

    /// <summary>任务变量声明注入：变量是步骤间的通用数据总线，声明表给总线预置初值（步骤运行期可覆盖）。
    /// fail-closed：变量名不合法或重名直接抛（任务失败并显示原因），不做静默改名/跳过。</summary>
    private void SeedDeclaredVariables()
    {
        foreach (var v in Task.Variables)
        {
            if (!TaskExpression.IsValidVarName(v.Name))
                throw new InvalidOperationException($"任务变量名不合法：'{v.Name}'（须字母/下划线开头，仅字母数字下划线）");
            if (_vars.ContainsKey(v.Name))
                throw new InvalidOperationException($"任务变量重名：'{v.Name}'（变量列表中声明了两次）");
            var typeErr = VarTypes.Validate(v.Type, v.DefaultValue);
            if (typeErr is not null)
                throw new InvalidOperationException($"任务变量 {v.Name} 的初值 '{v.DefaultValue}' 不符合声明类型{VarTypes.DisplayName(v.Type)}（{typeErr}）");
            string seeded;
            if (v.Type == VarTypes.Time)
            {
                var fmtErr = VarTypes.ValidateTimeFormat(v.TimeFormat);
                if (fmtErr is not null)
                    throw new InvalidOperationException($"任务变量 {v.Name} 的时间戳格式无效：{fmtErr}");
                seeded = VarTypes.FormatTime(DateTime.Now, v.TimeFormat); // 运行期每次引用仍按此刻时钟重取
            }
            else
            {
                // 布尔初值规范化（true→True），与运行期 SetTaskVar 的布尔写入口径一致
                seeded = v.Type == VarTypes.Bool && bool.TryParse(v.DefaultValue, out var b0) ? b0.ToString() : v.DefaultValue;
            }
            lock (_varsGate) _vars[v.Name] = seeded;
        }
        if (Task.Variables.Count > 0)
            AppLog.Write("TASK", $"Seeded {Task.Variables.Count} declared variables: {string.Join(", ", Task.Variables.Select(v => v.Name))}");
    }

    /// <summary>执行单节点。siblings=node 所在的父列表（根级=根列表，循环/触发器/并行组子级=各自 Children）——
    /// 仅条件步骤的 if/elseif/else 链扫描用（沿同一列表向后找分支）；其余步骤忽略。</summary>
    private void ExecuteNode(StepNode node, List<StepNode> flat, ref int index, int round, List<StepNode>? siblings = null)
    {
        _cts.Token.ThrowIfCancellationRequested();
        if (!node.IsEnabled) return;
        index = Math.Max(index, 0);
        var myIndex = flat.IndexOf(node);
        if (myIndex >= 0) index = myIndex;
        // 内置变量 index/round/total 已退场（20261228：不再全局维护——index/total 收进循环语境按轮写入，
        // 旧任务循环内 {round} 由循环体每轮写别名兼容；全局步骤序号场景请用 {N.Result} 步骤寻址）

        var varsBefore = VarsSnapshot(); // 项2：步骤级变量 diff 的"执行前"一侧
        var runStart = DateTime.Now; // {N.StartTime}（执行完随成败一起落账）
        try
        {
            ExecuteKind(node, flat, ref index, round, siblings);
            node.LastVarChanges = ComputeVarChanges(node, varsBefore, VarsSnapshot());
            RecordStepRun(node, runStart, DateTime.Now, ok: true); // {N.Ok}=True/{N.StartTime}/{N.EndTime}
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not StepSignalException)
        {
            node.RunResult = $"失败: {ex.Message}"; // ★ 统一记账（失败分支）：各 ExecuteXxx 不再自行写结果
            RecordStepResult(node, node.RunResult); // 失败结果同样入序号表（{N.Result} 可引用失败原因）
            RecordStepRun(node, runStart, DateTime.Now, ok: false); // {N.Ok}=False（失败也是"执行完"）
            SetLastVars(false, ex.Message); // 失败记账：lastOk=False、错误文本进 lastResult（任务随即中止）
            node.LastVarChanges = ComputeVarChanges(node, varsBefore, VarsSnapshot()); // 失败步也记账（引用/改写一并呈现）
            // 失败继续运行模式（20261230 拍板）：失败记账已完成（RunResult/{N.Ok}/lastOk），吞掉异常=
            // 序列循环自然走到下一步——根层/循环体/容器子步骤/并行组全通道同一语义（单点吸收，不逐层 catch）。
            // 取消与控制信号不在此通道（上面的 when 已排除）。
            if (Task.FailureContinue)
            {
                _failedSteps++;
                _lastFailure = ex.Message;
                AppLog.Write("TASK", $"步骤 [{node.DisplayText}] 失败（失败继续运行模式，跳过继续）: {ex.Message}");
                return;
            }
            if (ex is StepFailureException) throw; // 子步骤失败已带上下文，原样上抛（防逐层包成"步骤[循环]失败: 步骤[子]失败: …"）
            throw new StepFailureException($"步骤 [{node.DisplayText}] 失败: {ex.Message}", ex);
        }
    }

    /// <summary>步骤级变量 diff（项2 查看结果弹窗）：
    /// 改写/新增 = 执行后值与执行前不同（自动维护的 lastResult/lastOk 与循环的 index/total 除外——每轮自动写，列出来全是噪音）；
    /// 引用 = 步骤配置文本里 {引用} 到且执行前存在的变量（Before==After 呈现为"传入"）。
    /// 并行组内多分支并发写入时 diff 为最后写入者胜的合并结果（弹窗注明"并行期间仅供参考"）。</summary>
    private static List<VarChange> ComputeVarChanges(
        StepNode node, IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var changes = new List<VarChange>();
        foreach (var (name, val) in after)
        {
            if (name is "lastResult" or "lastOk" or "index" or "total") continue;
            if (!before.TryGetValue(name, out var old) || old != val)
                changes.Add(new VarChange(name, old ?? VarChangeTracker.MissingSentinel, val));
        }
        foreach (var name in ReferencedVarNames(node).Distinct(StringComparer.OrdinalIgnoreCase))
            if (before.TryGetValue(name, out var v)
                && !changes.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                changes.Add(new VarChange(name, v, v)); // 只读引用：前后一致，弹窗按"传入"呈现
        return changes;
    }

    /// <summary>步骤配置文本里 {变量} 引用到的名字（按 Kind 取相关字段；项2"传入"区）。</summary>
    private static IEnumerable<string> ReferencedVarNames(StepNode node)
    {
        IEnumerable<string> texts = node.Kind switch
        {
            StepKinds.Action => node.Action?.Parameters?.Select(p => p?.ToString() ?? "") ?? Enumerable.Empty<string>(),
            StepKinds.Screenshot => new[] { node.ScreenshotDir, node.ScreenshotFile },
            StepKinds.Notification => new[] { node.NotifyTitle, node.NotifyText },
            StepKinds.Prompt => new[] { node.PromptTitle, node.PromptText, node.PromptDefault },
            StepKinds.Calc => new[] { node.CalcExpression },
            StepKinds.SetVar => new[] { node.VarValue },
            StepKinds.Condition => new[] { node.ConditionLeft, node.ConditionRight },
            StepKinds.Trigger when node.GeneralTrigger is not null => node.GeneralTrigger.Conditions
                .SelectMany(c => new[] { c.Expression, c.Threshold }), // 项4：变量条件的 {引用} 进"传入"区
            _ => Enumerable.Empty<string>(),
        };
        return texts.SelectMany(t => TaskExpression.VarPattern.Matches(t ?? ""))
            .Select(mm => mm.Groups[1].Value);
    }

    /// <summary>步骤失败（已带"步骤 [显示名] 失败"上下文并完成 RunResult 记账）。
    /// 独立类型仅供 ExecuteNode 防嵌套重复包装；对外仍是 InvalidOperationException（Run 的捕获不受影响）。</summary>
    private sealed class StepFailureException(string message, Exception inner)
        : InvalidOperationException(message, inner);

    /// <summary>控制信号异常（项5 响应动作，2026-12-23 批2）：break/continue 由最近的 循环/触发器 容器捕获
    /// （break 只退一层——嵌套循环的内层先捕获）；stop 穿透容器由任务级捕获；并行组内只终止所在分支。
    /// goto（20261230）由目标步骤所在层的序列执行器捕获重定位游标（只许向后跳）。
    /// SignalKind=StepKinds 值（Break/Continue/StopTask/Goto）；TargetId 仅 Goto 用。</summary>
    private sealed class StepSignalException(string signalKind, Guid targetId = default) : Exception(signalKind)
    {
        public string SignalKind => signalKind;
        public Guid TargetId => targetId;
    }

    /// <summary>按 Kind 分派执行。★ 运行结果记账的唯一收口：各 ExecuteXxx 只返回结果文本，
    /// 由本方法写入 node.RunResult（成功）——"结果只进日志不回节点"曾三度复发（d325d26/520d3b0/0892f8a），
    /// 根因是记账下放给各方法"记得写"；现在新增步骤类型只要走本分派，结果必然落节点。
    /// 失败分支在 ExecuteNode 的 catch 统一写"失败: 原因"。</summary>
    private void ExecuteKind(StepNode node, List<StepNode> flat, ref int index, int round, List<StepNode>? siblings = null)
    {
        string result;
        switch (node.Kind)
        {
            case StepKinds.Action:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                result = ExecuteAction(node);
                break;

            case StepKinds.Delay:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                Sleep(node.DelayMs);
                result = "延时完成";
                break;

            case StepKinds.Timer:
            {
                Set(RecTaskRunState.WaitingTimer, node.DisplayText, index: index, round: round, nodeId: node.Id);
                var wait = node.TriggerAt - DateTime.Now;
                if (wait > TimeSpan.Zero)
                {
                    AppLog.Write("TASK", $"Timer step: waiting {wait.TotalSeconds:F0}s until {node.TriggerAt:HH:mm:ss}");
                    Sleep((int)Math.Min(wait.TotalMilliseconds, int.MaxValue));
                    result = $"已等待到 {node.TriggerAt:HH:mm:ss}";
                }
                else result = "定时时刻已过，立即继续";
                break;
            }

            case StepKinds.Loop:
            {
                // 三种结束条件（StepNode.LoopEndMode）：count=次数 / duration=运行时长 / deadline=截至时刻。
                // ★ 每轮开始前判定（含第 1 轮）——截至时刻已过=跳过循环体（与定时步骤"已过立即继续"同语义）。
                // ★ 项A 节拍制（2026-12-23 拍板）：间隔语义=采样周期（轮首对齐），不再是"干完活再睡满 N ms"——
                //   只补睡 周期−本轮工作时长（用户实测 100ms 间隔跑出 200ms 周期的根因=旧语义把工作量整段叠加）；
                //   工作已超周期则不补睡（实际周期=工作时长，警告一次，绝不静默降级）。
                // ★ 项11（批2）：{loopTarget}=目标（count=轮数/duration=毫秒/deadline=截至时刻），{loopRounds}=结束后实际轮次
                //   （break 提前退出=提前值；嵌套/先后多个循环=后写者胜，嵌套时外层最后收尾——要内层值先存自定义变量）。
                // ★ 项5（批2）：子步骤 break=退出本循环（只退一层）；continue=跳过本轮剩余直接到下一轮判定（节拍照常）。
                var target = LoopTargetText(node);
                var drySw = System.Diagnostics.Stopwatch.StartNew();
                DryRunLoopBeat(node); // 计时时钟前完整 dry-run 预拍（2026-12-25）：首拍一次性成本（元素包装/WGC建会话/JIT）挪出墙钟
                Uia.ProfileProbe.AddMs("循环.预拍", drySw.Elapsed.TotalMilliseconds);
                var start = DateTime.Now;
                int i = 0;
                var slowWarned = false;
                var broken = false;
                SetTaskVar("loopTarget", target);
                // 缝探针（2026-12-24）：10ms 档 CSV 拍距偶发 +2~3ms（max 13）但补睡/子步骤段 max 全干净——
                // 主人落在盲区（子步骤内小尖峰被 round1 大值掩盖 / 补睡测量后→下一轮 roundSw 重启前的环间隙）。
                // 循环.周期=轮首到轮首（roundSw 每轮重启量不出轮距），尖峰行当场拆账：周期=子步骤+补睡+残差。
                var loopSw = System.Diagnostics.Stopwatch.StartNew();
                double prevRoundStartMs = -1, prevChildMs = -1, prevSleptMs = 0;
                var prevGc0 = 0; var prevGc1 = 0; var prevGc2 = 0;
                var rulerBaselineMs = MeasureSpikeRulerMs(); // 尖峰标尺基线：热身后本机单核计算量（ warm 后 ~0.5-1ms）
                Uia.ProfileProbe.CaptureStart(); // 按拍捕获武装：每轮段级账留档，尖峰行取上一拍的
                while (node.LoopHasMoreRounds(i, start))
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    var roundSw = System.Diagnostics.Stopwatch.StartNew(); // 节拍基准：Stopwatch（DateTime.Now ±1ms 抖动出局）
                    var gc0 = GC.CollectionCount(0); var gc1 = GC.CollectionCount(1); var gc2 = GC.CollectionCount(2); // 3号埋伏：轮内 GC 差分基线
                    i++;
                    // 循环语境内置变量（20261228：index/total 只在循环里存在）：
                    // index=当前轮次（1 起）；total=目标轮数（次数模式=设定次数，时长/截至模式=目标描述文本）。
                    // 并行组子步骤并发引用 → 持锁写（与 ExecuteNode 旧 index/round 写入口径一致）
                    lock (_varsGate)
                    {
                        _vars["index"] = i.ToString();
                        _vars["total"] = node.LoopEndMode == LoopEndModes.Count ? node.LoopCount.ToString() : target;
                    }
                    var roundStartMs = loopSw.Elapsed.TotalMilliseconds;
                    var prevBeatSegs = Uia.ProfileProbe.CaptureStopAndDump(); // 上一拍的段级明细（尖峰行解剖用）
                    if (prevRoundStartMs >= 0)
                    {
                        var period = roundStartMs - prevRoundStartMs;
                        Uia.ProfileProbe.AddMs("循环.周期", period);
                        var spike = LoopPeriodSpikeText(period, node.LoopIntervalMs, prevChildMs, prevSleptMs);
                        if (spike is not null)
                        {
                            // 尖峰标尺（2026-12-24）：当场再跑一次固定计算量对照基线——
                            // 标尺≈基线 → 慢在跨进程调用/合成器（目标侧排队）；标尺远超基线 → 本进程/机器 CPU 被抢。
                            var rulerMs = MeasureSpikeRulerMs();
                            AppLog.Write("PROF", $"轮周期尖峰 {i}: {spike} GCΔ[0/1/2]={GC.CollectionCount(0) - prevGc0}/{GC.CollectionCount(1) - prevGc1}/{GC.CollectionCount(2) - prevGc2}（GCΔ>0=残差有 GC 载体） | 段[{prevBeatSegs ?? "无"}] | 标尺 {rulerMs:F1}ms/基线 {rulerBaselineMs:F1}ms");
                        }
                    }
                    prevRoundStartMs = roundStartMs;
                    prevGc0 = gc0; prevGc1 = gc1; prevGc2 = gc2;
                    prevChildMs = -1; prevSleptMs = 0; // 子步骤/补睡测量后覆写；continue/break/不睡路径留默认值
                    Uia.ProfileProbe.CaptureStart();
                    Set(RecTaskRunState.Running, $"{node.DisplayText} 第 {i} 轮", index: index, round: i, nodeId: node.Id);
                    try
                    {
                        var childSw = System.Diagnostics.Stopwatch.StartNew(); // E5 埋点：子步骤全程（读值/记账在段内自报）
                        RunChildrenSequence(node.Children, flat, ref index, round: i);
                        Uia.ProfileProbe.AddMs("循环.子步骤", childSw.Elapsed.TotalMilliseconds);
                        prevChildMs = childSw.Elapsed.TotalMilliseconds; // 供下一轮的 循环.周期 尖峰拆账
                    }
                    catch (StepSignalException sig) when (sig.SignalKind == StepKinds.Continue)
                    {
                        AppLog.Write("TASK", $"Loop round {i}: 子步骤 continue → 跳过本轮剩余，进入下一轮判定");
                    }
                    catch (StepSignalException sig) when (sig.SignalKind == StepKinds.Break)
                    {
                        broken = true; // break 只退一层：本循环即最近容器
                        AppLog.Write("TASK", $"Loop round {i}: 子步骤 break → 提前退出循环");
                    }
                    if (broken) break;
                    // 3号埋伏（补证 1.1~1.25s 整进程停顿）：慢轮墙钟 + 轮内 GC 差分——
                    // 段位全干净但轮墙钟塌 → 停顿在段外；GCΔ 跳变=GC 嫌疑坐实，GCΔ=0=磁盘/调度嫌疑。
                    var roundMs = roundSw.Elapsed.TotalMilliseconds;
                    // 阈值 60（2026-12-23 从 100 降档）：18:29 纯采样轮出现 94ms 拍洞但三套埋点全隐身
                    // （轮墙钟>100/埋点尖峰>50/补睡拉长+100 正好都不触发）——50-100ms 轮曾是观测盲区。
                    if (roundMs > 60)
                        AppLog.Write("PROF", $"轮墙钟 {i}: {roundMs:F0}ms GCΔ[0/1/2]={GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2} 线程{Environment.CurrentManagedThreadId}");
                    if (node.LoopIntervalMs > 0 && node.LoopHasMoreRounds(i, start))
                    {
                        var remain = LoopRemainMs(node.LoopIntervalMs, roundSw.Elapsed.TotalMilliseconds);
                        if (remain > 0)
                        {
                            var sleepStartMs = roundSw.Elapsed.TotalMilliseconds;
                            LoopPacedWait(remain, ms => Sleep(ms), () => roundSw.Elapsed.TotalMilliseconds, LoopSpinTailMs);
                            // 补睡拉长检测：实睡超应睡 40ms 以上=停顿发生在"两轮之间"（无任何段位覆盖的空窗）
                            // （自旋尾窗后补睡贴 remain，此检测只剩"段外停顿"一个含义，阈值不变）
                            var slept = roundSw.Elapsed.TotalMilliseconds - sleepStartMs;
                            Uia.ProfileProbe.AddMs("循环.补睡", slept); // E5 埋点：真实补睡时长（周期=工作+补睡）
                            prevSleptMs = slept; // 供下一轮的 循环.周期 尖峰拆账
                            if (slept > remain + 40)
                                AppLog.Write("PROF", $"补睡拉长 {i}: 应睡 {remain:F1}ms 实睡 {slept:F0}ms（停顿在两轮之间空窗）GCΔ[0/1/2]={GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2}");
                        }
                        else if (!slowWarned)
                        {
                            slowWarned = true;
                            AppLog.Write("TASK", $"Loop pacing: 单轮工作 {roundSw.Elapsed.TotalMilliseconds:F0}ms 已超间隔 {node.LoopIntervalMs}ms → 不补睡，实际周期=工作时长");
                        }
                    }
                }
                SetTaskVar("loopRounds", i.ToString());
                AppLog.Write("TASK", $"Loop finished: {i}/{target} rounds (mode={node.LoopEndMode}, 平均周期 {(DateTime.Now - start).TotalMilliseconds / Math.Max(1, i):F0}ms{(broken ? ", break 退出" : "")})");
                result = broken ? $"第 {i} 轮 break 退出（实际 {i}/{target} 轮）" : $"完成 {i}/{target} 轮";
                break;
            }

            case StepKinds.Trigger:
                result = node.GeneralTrigger is not null
                    ? ExecuteGeneralTrigger(node, flat, ref index, round)
                    : ExecuteTrigger(node, flat, ref index, round);
                break;

            case StepKinds.Break:
            case StepKinds.Continue:
            case StepKinds.StopTask:
                // 项5 响应动作：无配置，执行即发控制信号（RunResult 直接记账——抛信号绕过统一收口）
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                AppLog.Write("TASK", $"Signal step: {node.Kind}（{node.DisplayText}）");
                node.RunResult = node.Kind switch
                {
                    StepKinds.Break => "已发出退出循环（break）",
                    StepKinds.Continue => "已发出进入下一轮（continue）",
                    _ => "已发出停止任务",
                };
                throw new StepSignalException(node.Kind);

            case StepKinds.Goto:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                ExecuteGoto(node, siblings);
                result = ""; // 不可达：ExecuteGoto 校验通过必抛跳转信号，校验失败抛失败异常（赋值仅为编译器赋值分析）
                break;

            case StepKinds.Screenshot:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                if (!ScreenshotDueThisBeat(round, node.ScreenshotBeatEveryN))
                {
                    // 方案A2（2026-12-24）：截图频率与采样频率解耦——非截图拍只记账不取帧
                    //（取帧地板 ~7ms=144Hz 一帧合成周期，每拍都拍会把 5-10ms 采样节拍整体拉长）。
                    result = $"第 {round} 拍跳过（每 {node.ScreenshotBeatEveryN} 拍一张）";
                    break;
                }
                result = ExecuteScreenshot(node);
                break;

            case StepKinds.Monitor:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                result = ExecuteMonitorStep(node);
                break;

            case StepKinds.Notification:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                result = ExecuteNotification(node, flat, index);
                break;

            case StepKinds.Prompt:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                result = ExecutePrompt(node);
                break;

            case StepKinds.ReadValue:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                result = ExecuteReadValue(node);
                break;

            case StepKinds.Calc:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                result = ExecuteCalc(node);
                break;

            case StepKinds.Condition:
                result = ConditionChain.IsContainer(node)
                    ? ExecuteConditionContainer(node, flat, ref index, round)
                    : ExecuteCondition(node, siblings, flat, ref index, round);
                break;

            case StepKinds.ConditionBranch:
                throw new InvalidOperationException(
                    $"「{node.DisplayText}」是条件结构内部的分支行，不能脱离条件结构单独执行——请在条件结构容器的编辑弹窗里维护分支");

            case StepKinds.Parallel:
                result = ExecuteParallel(node, flat, ref index, round);
                break;

            case StepKinds.SetVar:
                Set(RecTaskRunState.Running, node.DisplayText, index: index, round: round, nodeId: node.Id);
                result = ExecuteSetVar(node);
                break;

            default:
                result = "";
                break;
        }

        if (result.Length > 0)
        {
            node.RunResult = result; // ★ 统一记账（成功分支）：唯一写点
            RecordStepResult(node, result); // 项10：结果入序号表，后续步骤 {N.Result} 可寻址引用
        }
    }

    /// <summary>通知步骤：弹 Windows 弹窗通知（发后即忘，不阻塞任务）。
    /// 文案默认=任务名 + 执行进度；自定义文案支持 {变量} 传参（未定义变量=该步失败，fail-closed）。</summary>
    private string ExecuteNotification(StepNode node, List<StepNode> flat, int index)
    {
        var title = string.IsNullOrEmpty(node.NotifyTitle) ? Task.Name : SubstituteText(node.NotifyTitle);
        // 默认文案带树形步骤号（20261230 用户拍板：如 3.1.1——与步骤树/查看结果同款编号），全局拍数括注保留
        var stepNo = _nodeIndexText.TryGetValue(node, out var no) ? no : $"{index + 1}";
        var text = string.IsNullOrEmpty(node.NotifyText)
            ? $"执行到 {stepNo} 步（第 {index + 1}/{flat.Count} 步，通知步骤）"
            : SubstituteText(node.NotifyText);
        if (_ui?.Notify is null)
        {
            // 无 UI 通道（如未来无界面宿主）：如实记账，不阻塞
            AppLog.Write("TASK", $"Notify step (no UI channel): {title} / {text}");
            return "（无通知通道，已跳过弹窗）";
        }
        try
        {
            _ui.Notify(title, text, node.NotifyDurationSec, node.NotifyLevel);
            SetLastVars(true, text);
            AppLog.Write("TASK", $"Notify step OK: [{node.NotifyLevel}] {title} / {text} (auto-close {node.NotifyDurationSec}s, 0=sticky)");
            return $"已通知：{Brief(text)}";
        }
        catch (Exception ex)
        {
            AppLog.Write("TASK", $"Notify step FAIL: {ex.Message}");
            return $"通知失败: {ex.Message}"; // 通知失败不中止任务（发后即忘），失败也如实记为结果
        }
    }

    /// <summary>弹窗步骤：模态等待用户应答（阻塞回放线程直至用户操作）。
    /// · ok：确定后继续；yesno：应答（是/否）记录进步骤结果后继续；
    /// · text/number：输入记录进步骤结果（number 校验数值，非法=失败）；
/// · 用户取消弹窗 = 步骤失败、任务中止（fail-closed：无法假设用户想继续）。</summary>
    private string ExecutePrompt(StepNode node)
    {
        if (_ui?.Prompt is null)
            throw new InvalidOperationException("弹窗步骤需要 UI 通道（应用内运行才可用）");
        // 展示层变量替换：弹窗标题/说明/默认值允许 {变量} 引用（与通知文案同语义）；
        // 用 Clone 快照传展示副本，避免改写编辑中的任务树（应答仍以原 node 的 VarName 落变量）
        var displayNode = node.Clone();
        displayNode.PromptTitle = SubstituteText(node.PromptTitle);
        displayNode.PromptText = SubstituteText(node.PromptText);
        displayNode.PromptDefault = SubstituteText(node.PromptDefault);
        var answer = _ui.Prompt(displayNode);
        if (answer.Cancelled)
            throw new InvalidOperationException("用户取消了弹窗，任务中止");
        var result = node.PromptMode switch
        {
            PromptModes.YesNo => answer.Confirmed ? "用户选择：是" : "用户选择：否",
            PromptModes.Text => $"用户输入：{answer.Input ?? ""}",
            PromptModes.Number => $"用户输入：{answer.Input ?? ""}",
            _ => "用户已确认",
        };
        SetLastVars(true, node.PromptMode is PromptModes.Text or PromptModes.Number ? answer.Input ?? "" : result);
        // 输入类弹窗可指定变量名：把用户输入存入任务变量（传参/条件判断引用）
        if (node.PromptMode is PromptModes.Text or PromptModes.Number
            && TaskExpression.IsValidVarName(node.VarName) && answer.Input is not null)
            SetTaskVar(node.VarName, answer.Input);
        AppLog.Write("TASK", $"Prompt step answered: mode={node.PromptMode} confirmed={answer.Confirmed} input={answer.Input}");
        if (node.PromptMode == PromptModes.Number
            && !double.TryParse(answer.Input, out _))
            throw new InvalidOperationException($"弹窗输入不是合法数值：'{answer.Input}'");
        return result;
    }

    /// <summary>任务变量写入唯一通道：内置变量（lastResult/lastOk/index/round/total）与未声明变量直接放行；
    /// 声明了类型的变量按类型 fail-closed 校验——不合法即抛（该步失败并进节点灰字），禁止静默存错值传给后续步骤。</summary>
    private void SetTaskVar(string name, string value)
    {
        var decl = Task.Variables.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (decl is not null)
        {
            if (decl.Type == VarTypes.Time)
                throw new InvalidOperationException(
                    $"变量 {{{name}}} 声明为时间类型（引用时自动取运行时当前时间），不能被步骤写入");
            var err = VarTypes.Validate(decl.Type, value);
            if (err is not null)
                throw new InvalidOperationException($"变量 {{{name}}} 声明为{VarTypes.DisplayName(decl.Type)}，但被写入 '{value}'（{err}）");
            if (decl.Type == VarTypes.Bool && bool.TryParse(value, out var b))
                value = b.ToString(); // 规范为 True/False，条件判断比较口径稳定
        }
        lock (_varsGate) _vars[name] = value;
    }

    /// <summary>内置默认变量记账：lastResult=最近一步结果文本、lastOk=是否成功（True/False）。
    /// 20261228 last→lastResult 改名（语义更明确）；旧任务 {last} 由 VarsSnapshot 别名兼容，读取不受影响。
    /// 产出结果的步骤（动作/读值/计算/条件/弹窗/通知/截图）在成功路径调用；失败由 ExecuteNode catch 统一记。</summary>
    private void SetLastVars(bool ok, string resultText)
    {
        lock (_varsGate)
        {
            _vars["lastResult"] = resultText ?? "";
            _vars["lastOk"] = ok ? "True" : "False";
        }
    }

    /// <summary>读值步骤：按 spec 定位元素读属性值 → 存入任务变量 {VarName}（后续步骤以 {名} 引用）。</summary>
    private string ExecuteReadValue(StepNode node, bool dryRun = false)
    {
        if (!TaskExpression.IsValidVarName(node.VarName))
            throw new InvalidOperationException($"变量名不合法：'{node.VarName}'（须字母/下划线开头，仅字母数字下划线）");
        var t = node.ReadValueTarget;
        if (t is null || string.IsNullOrEmpty(t.ElementSpec))
            throw new InvalidOperationException("读值步骤未配置目标元素");

        if (!TryReadProperty(ResolveForReadLocated, t.ElementSpec, t.Property, out var value))
        {
            var note = Uia.PlaybackResolve.Detail;
            throw new InvalidOperationException($"读值目标元素未找到: {t.ElementName}" + (note.Length > 0 ? $"（{note}）" : ""));
        }
        if (value is null)
            // ★ 与空值区分（2026-12-21 拍板）：读值步骤同监控采样——不可读显式失败，不折算空串
            throw new InvalidOperationException(
                $"读值目标属性不可读: {t.ElementName}.{t.Property}（元素已定位但该属性读不出值——请重新捕获并确认所选属性）");
        if (dryRun) return "dry-run 预拍完成（不落变量）"; // 预拍止于定位+读值（JIT 已热），记账以下全跳过
        SetTaskVar(node.VarName, value ?? "");
        SetLastVars(true, value ?? "");
        AppLog.Write("TASK", $"ReadValue step OK: '{t.ElementName}'.{t.Property} → {{{node.VarName}}} = {value}");
        return $"{{{node.VarName}}} = {value ?? "(空)"}";
    }

    /// <summary>计算步骤：{变量} 替换后求值（项6 批3 类型化）——+ - * / % 算术（数值）、&amp; 文本拼接、
    /// abs/round/len 函数、true/false 布尔字面量；结果类型随表达式（数值/文本/布尔），类型与值一并存入变量并进 RunResult。</summary>
    private string ExecuteCalc(StepNode node)
    {
        if (!TaskExpression.IsValidVarName(node.VarName))
            throw new InvalidOperationException($"变量名不合法：'{node.VarName}'（须字母/下划线开头，仅字母数字下划线）");
        if (string.IsNullOrWhiteSpace(node.CalcExpression))
            throw new InvalidOperationException("计算步骤未配置表达式");
        var value = TaskExpression.EvalAny(SubstituteText(node.CalcExpression));
        var text = TaskExpression.TextOf(value);
        var kind = value switch
        {
            double => "数值", bool => "布尔", _ => "文本",
        };
        SetTaskVar(node.VarName, text);
        SetLastVars(true, text);
        AppLog.Write("TASK", $"Calc step OK: {node.CalcExpression} → {{{node.VarName}}} = {text}（{kind}）");
        return $"{{{node.VarName}}} = {text}（{kind}）";
    }

    /// <summary>设置变量步骤：值按字面文本存入任务变量（先做 {变量} 替换，未定义变量=该步失败 fail-closed）；
    /// 算术求值用计算步骤（calc）——此处不自动识别算式，避免 "2026-12-18" 这类含 - 的文本被误当表达式。</summary>
    private string ExecuteSetVar(StepNode node)
    {
        if (!TaskExpression.IsValidVarName(node.VarName))
            throw new InvalidOperationException($"变量名不合法：'{node.VarName}'（须字母/下划线开头，仅字母数字下划线）");
        var value = SubstituteText(node.VarValue);
        SetTaskVar(node.VarName, value);
        SetLastVars(true, value);
        AppLog.Write("TASK", $"SetVar step OK: {{{node.VarName}}} = {value}");
        return $"{{{node.VarName}}} = {value}";
    }

    /// <summary>嵌套条件结构容器（20261231）：容器子级=分支行（ConditionBranch），每行子级=该分支动作步骤。
    /// 语义与旧平铺链一致：执行到链头逐行判断，命中第一个满足的分支执行其子步骤，全不满足且无 else=整段跳过；
    /// 分支行逐行记账（命中=满意结果，未命中=已随 if 链跳过），容器整体结果=链摘要。</summary>
    private string ExecuteConditionContainer(StepNode container, List<StepNode> flat, ref int index, int round)
    {
        var branches = container.Children.Where(c => c.IsEnabled).ToList();
        if (branches.Count == 0)
        {
            SetLastVars(true, "不满足");
            return "条件结构无启用的分支，跳过";
        }
        // 角色归一（未知值 fail-closed，不静默当 if）
        var roles = branches.Select(b => b.CondRole switch
        {
            null or "" or CondRoles.If => CondRoles.If,
            CondRoles.ElseIf => CondRoles.ElseIf,
            CondRoles.Else => CondRoles.Else,
            var other => throw new InvalidOperationException($"条件分支角色未知: '{other}'（只支持 if / elseif / else）"),
        }).ToList();
        if (roles[0] != CondRoles.If)
            throw new InvalidOperationException(
                "「否则若/否则」分支必须跟在条件判断（if）之后使用——条件结构的首行必须是 if" +
                "（请编辑条件结构，把首行角色设为 if，或补上 if 分支）");

        var evalLog = "";
        StepNode? matched = null;
        var matchedRole = "";
        for (var i = 0; i < branches.Count; i++)
        {
            var m = branches[i];
            var role = roles[i];
            if (role == CondRoles.Else) { matched = m; matchedRole = role; break; }
            bool met;
            string logSeg;
            if (m.ConditionExpr.Length > 0)
            {
                met = EvalConditionExpr(m.ConditionExpr);
                logSeg = m.ConditionExpr;
            }
            else
            {
                var left = ResolveOperand(m.ConditionLeft);
                var right = ResolveOperand(m.ConditionRight);
                met = TriggerCondEval.Compare(m.ConditionOp, left, right, m.ConditionMode);
                logSeg = $"{left} {m.ConditionOp} {right}";
            }
            AppLog.Write("TASK", $"Condition step [{m.CondRole}]: '{logSeg}' → {(met ? "MET" : "NOT met")}");
            evalLog += (evalLog.Length > 0 ? "；" : "") + logSeg;
            if (met) { matched = m; matchedRole = role; break; }
            evalLog += " → 不满足";
        }

        // 未命中分支记账（可定位：用户看得到它们为什么没跑）；命中分支执行完再写结果
        var now = DateTime.Now;
        foreach (var b in branches)
        {
            if (ReferenceEquals(b, matched)) continue;
            b.RunResult = "条件不成立，已随 if 链跳过";
            RecordStepResult(b, b.RunResult);
            RecordStepRun(b, now, now, ok: true);
        }

        if (matched is null)
        {
            SetLastVars(true, "不满足");
            return branches.Count > 1 ? $"{evalLog}；无「else」分支 → 整段跳过" : $"{evalLog} → 不满足，跳过子步骤";
        }
        SetLastVars(true, "满足");
        var bStart = DateTime.Now;
        try
        {
            RunChildrenSequence(matched.Children, flat, ref index, round);
        }
        catch (Exception ex) when (ex is not StepSignalException)
        {
            matched.RunResult = $"失败: {ex.Message}";
            RecordStepResult(matched, matched.RunResult);
            RecordStepRun(matched, bStart, DateTime.Now, ok: false);
            throw;
        }
        var chainResult = matchedRole == CondRoles.Else
            ? $"{evalLog}；否则（兜底）命中，子步骤 {matched.Children.Count} 个已执行"
            : $"{evalLog} → 满足，子步骤 {matched.Children.Count} 个已执行";
        matched.RunResult = chainResult;
        RecordStepResult(matched, chainResult);
        RecordStepRun(matched, bStart, DateTime.Now, ok: true);
        return chainResult;
    }

    /// <summary>条件判断步骤（20261230 if/elseif/else 链）：
    /// · if（链头，旧任务缺省）：求值不满足→沿同一父列表向后扫连续的 否则若/否则 逐个求值；
    ///   命中第一个满足的分支=执行其子步骤；全不满足且无 否则=整段跳过（不是失败）。
    /// · elseif/else 脱链到达（无前导 if，如被单独运行/移动排序破坏）=fail-closed 任务失败——分支语义依赖链头。
    /// 链成员=同一列表内连续的启用条件节点（禁用成员视同不存在；遇非条件节点或下一个 if 链即止）。</summary>
    private string ExecuteCondition(StepNode node, List<StepNode>? siblings, List<StepNode> flat, ref int index, int round)
    {
        // 角色归一：JSON 手改成未知值=该步失败（fail-closed），不静默当 if
        var role = node.CondRole switch
        {
            null or "" or CondRoles.If => CondRoles.If,
            CondRoles.ElseIf => CondRoles.ElseIf,
            CondRoles.Else => CondRoles.Else,
            var other => throw new InvalidOperationException($"条件分支角色未知: '{other}'（只支持 if / elseif / else）"),
        };
        if (role != CondRoles.If)
        {
            if (_chainHit.Remove(node.Id)) // 命中成员：子步骤已由链头代理执行完——返回空串让唯一写点不覆盖其命中记账
                return "";
            if (!_chainSkipped.Remove(node.Id)) // 在账=链头已代理求值并判本分支不命中
                throw new InvalidOperationException(
                    "「否则若/否则」分支必须跟在条件判断（if/否则若）之后使用——不能脱离分支链单独执行" +
                    "（请把它移到所属 if 之后，或删除该分支）");
            SetLastVars(true, "不满足"); // 与链头不命中记账同口径
            return "条件不成立，已随 if 链跳过";
        }

        // 收集链：从链头向后扫同一列表（siblings=父容器子列表；根级=根列表），连续的启用条件节点
        var members = new List<StepNode> { node };
        if (siblings is not null)
        {
            for (var i = siblings.IndexOf(node) + 1; i < siblings.Count; i++)
            {
                var s = siblings[i];
                if (s.Kind != StepKinds.Condition) break;
                if (!s.IsEnabled) continue; // 禁用成员视同不存在（ExecuteNode 也会跳过它）
                if (s.CondRole == CondRoles.ElseIf) members.Add(s);
                else if (s.CondRole == CondRoles.Else) { members.Add(s); break; } // else=链尾
                else break; // 下一个 if=另一条链
            }
        }
        foreach (var m in members) { _chainSkipped.Remove(m.Id); _chainHit.Remove(m.Id); } // 重置本链两本账（循环每轮重评，上一轮的账不得残留）

        // 依序求值：第一个满足即命中；else 无条件式=兜底命中
        var evalLog = "";
        StepNode? matched = null;
        foreach (var m in members)
        {
            if (m.CondRole == CondRoles.Else) { matched = m; break; }
            bool met;
            string logSeg;
            if (m.ConditionExpr.Length > 0)
            {
                // 20261230 表达式版：与触发器同引擎（TriggerExpression），语义不同=执行到才判断一次（if 结构）
                met = EvalConditionExpr(m.ConditionExpr);
                logSeg = m.ConditionExpr;
            }
            else
            {
                var left = ResolveOperand(m.ConditionLeft);
                var right = ResolveOperand(m.ConditionRight);
                met = TriggerCondEval.Compare(m.ConditionOp, left, right, m.ConditionMode);
                logSeg = $"{left} {m.ConditionOp} {right}";
            }
            AppLog.Write("TASK", $"Condition step [{m.CondRole}]: '{logSeg}' → {(met ? "MET" : "NOT met")}");
            evalLog += (evalLog.Length > 0 ? "；" : "") + logSeg;
            if (met) { matched = m; break; }
            evalLog += " → 不满足";
        }

        // 未命中成员进跳过账（容器轮询到时短路"已随链跳过"）；命中成员进命中账（轮询到时静默跳过）
        foreach (var m in members)
            if (!ReferenceEquals(m, matched)) _chainSkipped.Add(m.Id);

        if (matched is null)
        {
            SetLastVars(true, "不满足");
            return members.Count > 1 ? $"{evalLog}；无「否则」分支 → 整段跳过" : $"{evalLog} → 不满足，跳过子步骤";
        }
        _chainHit.Add(matched.Id);
        SetLastVars(true, "满足");
        RunChildrenSequence(matched.Children, flat, ref index, round);
        // 命中分支节点也记同一份结果：链头代理求值不经过它自己的 ExecuteNode 写点，
        // 不写的话树上命中行没有记账（用户看不出哪个分支 fired）
        var chainResult = matched.CondRole == CondRoles.Else
            ? $"{evalLog}；否则（兜底）命中，子步骤 {matched.Children.Count} 个已执行"
            : $"{evalLog} → 满足，子步骤 {matched.Children.Count} 个已执行";
        matched.RunResult = chainResult;
        return chainResult;
    }

    /// <summary>步骤跳转（20261230）：抛 Goto 信号，由目标步骤所在层的序列执行器认领并重定位游标。
    /// 目标只认 Id（改名/插步不断链）；只许向后跳（防死循环）、目标须启用、须存在可认领层——
    /// 三项校验在认领点（RunChildrenSequence / 根级）做：只有认领层知道自己的列表，
    /// 跨层跳转（容器内跳到根层目标=跳出容器继续后面步骤）在最内层校验必然误拒。
    /// 校验失败 fail-closed=任务失败。</summary>
    private void ExecuteGoto(StepNode node, List<StepNode>? siblings)
    {
        if (node.TargetStepId == Guid.Empty)
            throw new InvalidOperationException("跳转未配置目标");
        AppLog.Write("TASK", $"Goto step: 跳转 → {Brief(node.TargetName)}（Id={node.TargetStepId}）");
        node.RunResult = $"已发出跳转 → 「{Brief(node.TargetName)}」"; // 信号步不走统一收口（同 break/continue 口径）
        throw new StepSignalException(StepKinds.Goto, node.TargetStepId);
    }

    /// <summary>按顺序执行一组同层兄弟步骤（根级除外——根级在 Run 里自带同款认领逻辑），
    /// 并捕获本层可认领的跳转信号：目标在本列表内=校验向后+启用后重定位游标继续；
    /// 不在本列表=原样上抛给外层容器认领。</summary>
    private void RunChildrenSequence(List<StepNode> children, List<StepNode> flat, ref int index, int round)
    {
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (!child.IsEnabled) continue;
            try
            {
                ExecuteNode(child, flat, ref index, round, siblings: children);
            }
            catch (StepSignalException sig) when (sig.SignalKind == StepKinds.Goto)
            {
                var targetIdx = children.FindIndex(s => s.Id == sig.TargetId);
                if (targetIdx < 0) throw; // 非本层目标：向上传播给外层容器认领
                if (targetIdx <= i)
                    throw new InvalidOperationException($"只允许向后跳转——「{Brief(children[targetIdx].DisplayText)}」在本步骤之前，向前跳有死循环风险，重复执行请用循环步骤");
                if (!children[targetIdx].IsEnabled)
                    throw new InvalidOperationException($"跳转目标「{Brief(children[targetIdx].DisplayText)}」已禁用——请先启用目标步骤或改选其他目标");
                AppLog.Write("TASK", $"Goto: 本层认领跳转 → [{targetIdx}] {Brief(children[targetIdx].DisplayText)}（跳过 {targetIdx - i - 1} 步）");
                i = targetIdx - 1; // for 自增后落在目标
            }
        }
    }

    /// <summary>子树内是否含指定 Kind 的步骤（并行组禁入检查用：跳转嵌在更深的容器里也拦）。</summary>
    private static bool SubtreeContainsKind(StepNode n, string kind)
        => n.Kind == kind || n.Children.Any(c => SubtreeContainsKind(c, kind));

    /// <summary>条件操作数求值：{变量}/{N.Result} 替换；替换后含算术符号再按表达式求值（如 "{limit} * 2"），
    /// 否则原样返回（纯数值或文本）。</summary>
    private string ResolveOperand(string raw)
    {
        var text = SubstituteText(raw).Trim();
        if (text.IndexOfAny(['+', '*', '/', '%']) >= 0
            || (text.IndexOf('-') > 0)) // 负号开头是数值字面量，不作表达式处理
            return TaskExpression.Eval(text).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        return text;
    }

    /// <summary>元素名压成单行并截断（步骤结果记账用，同 StepNode.Brief）。</summary>
    private static string Brief(string? text, int max = 60)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = System.Text.RegularExpressions.Regex.Replace(text, @"[\r\n\t]+", " ").Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    private string ExecuteAction(StepNode node)
    {
        var record = node.Action;
        if (record is null) return "";
        try
        {
            _cts.Token.ThrowIfCancellationRequested(); // 停止后不再发起新的动作
            // pixels 物理点击不经 UIA 元素定位（spec v3 阶段③）：按窗口标题锚定 + 相对坐标 SendInput，
            // 由 ActionReplayer.ExecuteOne 的 pixels 分支处理；coord:v1 旧格式同样不解析（回放端显式过期失败）
            var needsElement = record.PatternName is not InputSimulator.MousePattern
                and not InputSimulator.KeyboardPattern
                && record.PatternName != Uia.PixelRoute.ClickPattern
                && !(record.ElementPath?.StartsWith("coord:v1|", StringComparison.Ordinal) ?? false)
                && !record.PatternName.StartsWith("UIA_Event_", StringComparison.OrdinalIgnoreCase);
            A11yElement? element = null;
            if (needsElement)
            {
                element = _elementResolver(record.ElementPath ?? "");
                // 解析诊断（drifted 逐层差异/weak 弱相符原因）由 resolver 写在本线程的 PlaybackResolve 里
                var resolveNote = Uia.PlaybackResolve.Detail;
                if (element is null)
                {
                    var notFound = $"元素未找到: {record.ElementPath}" +
                                   (resolveNote.Length > 0 ? $"（{resolveNote}）" : "");
                    AppLog.Write("TASK", $"Action step FAILED: {notFound}");
                    throw new InvalidOperationException(notFound);
                }
                if (resolveNote.Length > 0)
                    AppLog.Write("TASK", $"Action step resolve note: {resolveNote}");
                _resolveNote = resolveNote;
            }
            // ★ 传参：字符串参数里的 {变量}/{N.Result} 引用（读值/计算/弹窗输入产生的任务变量）在执行前替换，
            //   写类动作的写后回读期望值同样取替换后的参数，语义一致。
            //   并行组子线程可能同时在写 _vars——SubstituteText 内部先取快照再替换，不在锁内做替换
            if (record.Parameters is { Length: > 0 } && record.Parameters.Any(p => p is string s && s.Contains('{', StringComparison.Ordinal)))
            {
                var substituted = new object?[record.Parameters.Length];
                for (var i = 0; i < record.Parameters.Length; i++)
                    substituted[i] = record.Parameters[i] is string s && s.Contains('{', StringComparison.Ordinal)
                        ? SubstituteText(s)
                        : record.Parameters[i];
                record = record with { Parameters = substituted };
            }
            // ★ 写类动作（Value/RangeValue/Toggle/ExpandCollapse）回读需要"动作前基线"，
            //   必须在执行前采样（Toggle 状态切没切换要和动作前比）
            var writeProp = needsElement ? Uia.EffectProbe.WriteBackProperty(record.PatternName, record.MethodName) : null;
            var preWriteValue = writeProp is not null ? Uia.EffectProbe.ReadPatternValue(element!, writeProp) : null;
            // 效果探测基线：点击/Invoke 类动作执行前采元素指纹 + 目标进程顶层窗集合
            var probeBaseline = needsElement && writeProp is null
                ? Uia.EffectProbe.Snapshot(element, PidOfSpec(record.ElementPath))
                : null;

            var (ok, result) = _replayer.ExecuteOne(record, element);
            // ★ 把本次执行结果写回节点：步骤详情列显示它，右键"复制结果"也取这里
            //   （原来只写日志，列表里显示的永远是录制时的旧 Result）
            // ★ weak 定位（sig 弱相符）在这里如实记账——执行了，但不是"完全确认就是它"
            if (ok && _resolveNote.Length > 0)
                result = $"[弱定位] {_resolveNote}；{result}";
            _resolveNote = "";
            // ★ 阶段②：动作发出去 ≠ 动作生效。写类走写后回读（unverified→失败/mismatch→记账），
            //   点击类走效果探测（无变化如实记 note，幂等不是错）；二者只取其一。
            if (ok && needsElement)
                result = VerifyAfterAction(record, writeProp, preWriteValue, probeBaseline, result ?? "");
            if (ok && string.IsNullOrWhiteSpace(result))
                result = "成功"; // 效果探测确认变化时无注记=空串——详情列要有内容（每步都有运行结果）
            node.Action = record with { Success = ok, Result = result };
            SetLastVars(ok, result ?? ""); // 内置变量：动作结果进 lastResult
            AppLog.Write("TASK", $"Action step {(ok ? "OK" : "FAIL")}: {record.PatternName}.{record.MethodName} → {result}");
            if (!ok) throw new InvalidOperationException(result ?? "执行失败");
            return result ?? "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 元素未找到等异常也要写回失败原因，否则详情列还是录制时的旧结果；RunResult 失败记账由 ExecuteNode 统一写
            node.Action = record with { Success = false, Result = ex.Message };
            throw;
        }
    }

    /// <summary>动作后的效果证实（回放契约重构方案 §6.3）：
    /// · 写类：按写入属性轮询回读（800ms/60ms）。读不到 → write_unverified 失败（fail-closed）；
    ///   读到但不符/未切换 → write_mismatch 记账（成功保留，注记说明）。
    /// · 点击类：效果探测短轮询（4×80ms）比对元素指纹 + 顶层窗集合；无变化 → [效果未确认] note。</summary>
    /// <returns>追加到步骤 result 的注记（空串=无注记）。</returns>
    private string VerifyAfterAction(ActionRecord record, string? writeProp, string? preWriteValue,
        Uia.ProbeSnapshot? probeBaseline, string result)
    {
        if (writeProp is not null)
        {
            // 写后回读：重定位 fresh 元素（动作可能触发了重渲染/弹窗，原 COM 引用的缓存值是旧的）
            string? actual = null;
            var deadline = DateTime.UtcNow.AddMilliseconds(Uia.EffectProbe.WriteBackTimeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                _cts.Token.ThrowIfCancellationRequested();
                var fresh = _elementResolver(record.ElementPath ?? "");
                actual = fresh is null ? null : Uia.EffectProbe.ReadPatternValue(fresh, writeProp);
                if (actual is not null) break;
                Thread.Sleep(Uia.EffectProbe.WriteBackPollMs);
            }
            // 期望：值类=写入的参数；状态切换类（Toggle/ExpandCollapse）传 null，
            //   由 DecideWriteVerdict 与动作前基线（preWriteValue）比对
            var expected = writeProp is "Value" or "RangeValue"
                ? record.Parameters is { Length: > 0 } ? record.Parameters[0]?.ToString() : null
                : null;
            var (verdict, message) = Uia.EffectProbe.DecideWriteVerdict(writeProp, expected, actual, preWriteValue);
            AppLog.Write("TASK", $"Write-back check [{record.PatternName}.{record.MethodName}]: {message}");
            switch (verdict)
            {
                case Uia.WriteVerdict.Unverified:
                    throw new InvalidOperationException($"{message}；原结果: {result}");
                case Uia.WriteVerdict.Mismatch:
                    return $"[写后回读] {message}；{result}";
            }
            return "";
        }

        // 效果探测（点击/Invoke 类）：动作后短轮询，无任何变化如实记 note
        if (probeBaseline is null) return "";
        var (changed, _, signals) = Uia.EffectProbe.PollForChange(
            () => Uia.EffectProbe.Snapshot(TryResolveQuiet(record.ElementPath ?? ""), PidOfSpec(record.ElementPath)),
            probeBaseline, Uia.EffectProbe.ProbePollMs, Uia.EffectProbe.ProbeMaxAttempts, _cts.Token);
        if (!changed)
        {
            AppLog.Write("TASK", $"Effect probe: 动作后 {Uia.EffectProbe.ProbeMaxAttempts * Uia.EffectProbe.ProbePollMs}ms 内界面无变化（可能幂等操作）: {record.PatternName}.{record.MethodName}");
            return $"[效果未确认] 动作后 {Uia.EffectProbe.ProbeMaxAttempts * Uia.EffectProbe.ProbePollMs}ms 界面无变化（幂等动作属正常，详见日志）";
        }
        AppLog.Write("TASK", $"Effect probe: 界面已变化（{string.Join(", ", signals)}）→ {record.PatternName}.{record.MethodName}");
        return "";
    }

    /// <summary>探测用的静默重定位（失败返回 null，不抛——效果探测本来就是"尽力取证"）。</summary>
    private A11yElement? TryResolveQuiet(string path)
    {
        try { return _elementResolver(path); }
        catch { return null; }
    }

    /// <summary>元素所属 native 窗口句柄（窗口内容截图用；Qt alien widget 等子控件恒 0，
    /// 宿主窗由 located.HostHwnd 接管——path+sig 已验证的窗，2026-12-24 拍板 pid 不进截图链路）。</summary>
    private static IntPtr TryNativeWindow(A11yElement el)
    {
        try { return (IntPtr)el.NativeWindowHandle; }
        catch { return IntPtr.Zero; }
    }

    /// <summary>从定位串取目标进程 id（效果探测的顶层窗枚举线索；非 spec/解析失败按 0=不枚举窗口）。</summary>
    private static uint PidOfSpec(string? path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith("spec:", StringComparison.Ordinal)) return 0;
        try { return Uia.SpecV2.Parse(path).Pid; }
        catch { return 0; }
    }

    /// <summary>截图步骤：按 spec 重定位目标元素 → 对其包围矩形（屏幕物理像素）截图保存。
    /// 目录与文件名支持 {变量}（运行期替换后创建目录；文件名无 .png 扩展名自动补；空=默认 img-时间戳.png）。
    /// ★ {变量} 替换先于元素定位：未定义变量立即失败（fail-closed），不浪费时间重定位。</summary>
    private string ExecuteScreenshot(StepNode node, bool dryRun = false)
    {
        // 失败记账（RunResult）与"步骤 […] 失败"包装由 ExecuteNode 统一处理，此处只管定位与捕获
        if (string.IsNullOrEmpty(node.ScreenshotSpec))
            throw new InvalidOperationException("截图步骤未配置目标元素");
        if (string.IsNullOrEmpty(node.ScreenshotDir))
            throw new InvalidOperationException("截图步骤未配置保存目录");
        var dir = SubstituteText(node.ScreenshotDir);
        var file = string.IsNullOrWhiteSpace(node.ScreenshotFile) ? "" : SubstituteText(node.ScreenshotFile).Trim();
        // 勾选"名称添加时间后缀"（默认勾选）：自定义名每次运行追加 _时间戳=不覆盖；不勾=固定名覆盖（旧行为）；空名本就按时间命名
        if (file.Length > 0 && node.ScreenshotAppendTime)
            file = Uia.ScreenCapture.WithTimestampSuffix(file);

        var located = Uia.ProfileProbe.Measure("截图.定位", () => ResolveForReadLocated(node.ScreenshotSpec));
        var el = located?.Elem;
        // ★ 矩形活读（新鲜度契约）：缓存续命后 Axe 快照矩形是冻结的（窗口移动后裁旧位置），
        //   带 raw 一律 CurrentBoundingRectangle 直读此刻；raw 死/读不到才退快照（该拍徽章也会死，下拍即重定位）。
        // 缝探针（2026-12-23 慢轮定位）：此前 定位↔取帧 之间这段没计量，165ms 慢轮的账对不上——
        //   跨进程 LiveRect 与 hwnd 解析链都是嫌疑段，全链埋点后残差才收敛到真缝隙。
        var rectSw = System.Diagnostics.Stopwatch.StartNew();
        var lr = located?.LiveRect();
        Uia.ProfileProbe.Add("截图.矩形活读", rectSw.ElapsedMilliseconds);
        var rect = lr is { } lrv
            ? System.Drawing.Rectangle.FromLTRB(lrv.Left, lrv.Top, lrv.Right, lrv.Bottom)
            : el?.BoundingRectangle ?? System.Drawing.Rectangle.Empty;
        if (el is null || rect.IsEmpty)
        {
            var note = Uia.PlaybackResolve.Detail;
            throw new InvalidOperationException(
                $"截图目标元素未找到: {node.ScreenshotName}" + (note.Length > 0 ? $"（{note}）" : ""));
        }

        // ★ 最小化预检放在高亮前：白等 1.5s 再失败毫无价值；检查必须上溯顶层窗
        //   （NativeWindowHandle 常为子窗句柄，子窗 IsIconic 恒 false，见 ScreenCapture.MinimizedReason）
        // ★ 宿主窗 = path+sig 已验证命中的那扇窗（2026-12-24 拍板：定位唯一通道 path+sig，pid 不进
        //   截图链路——旧实现按 spec pid 枚举宿主窗并拿 pid 当 fail-closed 门，被测软件重启换 pid
        //   必炸，而定位器明明已验证出宿主窗却弃用；窗口大小检验由 CaptureWindowFrame 的
        //   元素矩形⊂窗口矩形判定承担）。Qt alien widget 子控件 NativeWindowHandle=0 → 直接用
        //   定位条目带的 HostHwnd。宿主窗未确定 → 拒绝执行：屏幕拷贝路线拍到的会是遮挡者的像素
        //   （实测拍到回放端自己的界面），污染比失败更糟（fail-closed，与回放定位零兜底同一纪律）。
        var hwndSw = System.Diagnostics.Stopwatch.StartNew();
        var hwnd = TryNativeWindow(el);
        if (hwnd == IntPtr.Zero)
            hwnd = located?.HostHwnd ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException(
                $"截图宿主窗口未确定: {node.ScreenshotName}（元素矩形 {rect.Left},{rect.Top} {rect.Width}x{rect.Height} 无法归属到 path+sig 已验证的窗口）——拒绝屏幕拷贝，避免拍到遮挡/陈旧像素");
        var iconic = ScreenCapture.MinimizedReason(hwnd);
        Uia.ProfileProbe.Add("截图.hwnd解析", hwndSw.ElapsedMilliseconds);
        if (iconic != null)
            throw new InvalidOperationException(iconic);
        if (dryRun && !node.ScreenshotFastMode)
            return "dry-run 预拍完成（常规模式不捕获，仅热定位/矩形/宿主窗判定）"; // 高亮闪屏是用户可见副作用，预拍绝不触发

        // ★ 用户交互感知（仅常规模式）：高亮框圈出截图区域 → 默认延时（让人看见要拍哪里）→ 关框再拍。
        //   高亮不能留在画面里：它盖在目标上面，留在图里就污染截图了。
        // ★ 快速模式（2026-12-23 用户拍板：红框彻底删除）：零高亮 + 零内联编码——
        //   hwnd 路线 CaptureWindowFrame 内联取帧（像素=此刻，零相位差链路的内联段），
        //   验黑+PNG 编码+写盘（实测 30-45ms）交 ShotPersister 后台段，采集周期只承担 定位+取帧；
        //   region 路线（拿不到句柄的稀有回退）无分段版，仍同步捕获落盘。
        if (!node.ScreenshotFastMode)
        {
            // try/finally 保证关框无条件执行：1500ms 停留期间停止/失败会经 Sleep 抛取消异常，
            // 关框被跳过 = 高亮框永久留屏（2026-12-23 用户实踩）。
            try
            {
                _ui?.ScreenHighlight?.Invoke(rect, true);
                AppLog.Write("TASK", $"Screenshot flash: 高亮区域 {rect}，停留 {ScreenFlash.FlashMs}ms");
                Sleep(ScreenFlash.FlashMs);
            }
            finally
            {
                _ui?.ScreenHighlight?.Invoke(rect, false);
            }
        }
        else if (hwnd != IntPtr.Zero)
        {
            var frameSw = System.Diagnostics.Stopwatch.StartNew();
            var (frame, reason) = ScreenCapture.CaptureWindowFrame(hwnd, rect, dir, fileName: file);
            Uia.ProfileProbe.Add("截图.取帧墙钟", frameSw.ElapsedMilliseconds); // 与段内 PrintWindow+Clone 之差=画布准备残差
            if (frame is null)
                throw new InvalidOperationException($"截图失败: {reason}");
            if (dryRun) return "dry-run 预拍完成（捕获不落盘）"; // 帧丢弃：WGC 会话/取帧链已热，产物不入队
            Uia.ShotPersister.Enqueue(frame);
            lock (_varsGate) _persisterShotFiles.Add(frame.File); // 聚合 {ok} 的"保存完成"等待清单
            SetLastVars(true, frame.File); // 内置变量：截图文件路径进 lastResult
            node.LastArtifacts.Add(frame.File); // 项2：产物路径供查看结果弹窗"打开所在文件夹"
            AppLog.Write("TASK", $"Screenshot step OK (fast): '{node.ScreenshotName}' → {frame.File}（编码落盘后台进行）");
            return $"已捕获 {frame.File}（后台落盘中）";
        }

        // 捕获路线：有窗口句柄走窗口内容离屏捕获（遮挡/非前台都能拍到目标本身，置前不再必要，
        // 全黑帧判失败不退回屏幕拷贝）；拿不到句柄才用屏幕区域拷贝（拍到的是屏幕真像素）。
        // 注意"非前台可拍"只对遮挡成立——窗口最小化时无内容可拍（MinimizedReason 已在高亮前拦下）。
        var (shotOk, shotFile) = hwnd != IntPtr.Zero
            ? ScreenCapture.CaptureWindow(hwnd, rect, dir, fileName: file)
            : ScreenCapture.CaptureRegion(rect, dir, fileName: file);
        if (!shotOk)
            throw new InvalidOperationException($"截图失败: {shotFile}");
        SetLastVars(true, shotFile); // 内置变量：截图文件路径进 lastResult
        node.LastArtifacts.Add(shotFile); // 项2：产物路径供查看结果弹窗"打开所在文件夹"
        AppLog.Write("TASK", $"Screenshot step OK: '{node.ScreenshotName}' → {shotFile}");
        return $"已保存 {shotFile}";
    }

    /// <summary>监控采样步骤（单拍，2026-12-21 拍板）：解析目标 → 读一次属性 → 按提取规则出值 → 存入变量。
    /// 节奏不归本步骤：重复采样/同拍截图由外层 循环/并行组 编排（内部 采集间隔/监控时长 循环已废弃）。
    /// fail-closed：未配置 / 变量名不合法（含各规则显式名）/ 目标未找到立即失败且错误可读。
    /// 多变量（2026-12-25 二改，用户拍板"默认不存变量"）：VarNames 非空列表=显式模式——逐条非空名才存
    /// （值 i 存 {VarNames[i]}，空名=该值只提取展示、不存变量）；空列表=旧任务回落旧约定
    /// （值1→{VarName}，值N→{VarName.N}），旧任务行为零变化。</summary>
    private string ExecuteMonitorStep(StepNode node, bool dryRun = false)
    {
        var m = node.Monitor;
        if (m is null || string.IsNullOrEmpty(m.ElementSpec))
            throw new InvalidOperationException("监控采样步骤未配置目标元素（重新插入或编辑该步骤）");

        // 各值的落名（配置级，读值前先校验——fail-closed 不浪费一次跨进程读）：显式名非法/重复立即失败。
        // 校验只针对显式名：旧派生名 {名.N} 含点号、按 VarPattern 引用语义合法但不属 IsValidVarName 字面，
        // 系统-generated 免检（2026-12-25 实测：对派生名跑字面校验=旧多规则任务全灭）。
        var valueCount = Math.Max(1, m.Extractors.Count);
        var explicitMode = m.VarNames.Count > 0;
        if (!explicitMode && !TaskExpression.IsValidVarName(node.VarName))
            throw new InvalidOperationException($"变量名不合法：'{node.VarName}'（须字母/下划线开头，仅字母数字下划线）");
        var targetNames = new string?[valueCount]; // null=该值不存变量（显式模式空名）
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (explicitMode)
        {
            for (var i = 0; i < valueCount; i++)
            {
                var explicitName = i < m.VarNames.Count ? m.VarNames[i]?.Trim() ?? "" : "";
                if (explicitName.Length == 0)
                    continue; // 默认不存变量：该条提取值只展示，不入变量（基础名/派生名都不落）
                if (!TaskExpression.IsValidVarName(explicitName))
                    throw new InvalidOperationException(
                        $"变量名不合法：'{explicitName}'（监控步骤第 {i + 1} 条提取规则的存入变量须字母/下划线开头，仅字母数字下划线）");
                if (!seenNames.Add(explicitName))
                    throw new InvalidOperationException(
                        $"监控步骤存入变量重名：'{explicitName}'（第 {i + 1} 条提取规则与前面的变量名重复——各规则须存不同变量）");
                targetNames[i] = explicitName;
            }
        }
        else
        {
            seenNames.Add(node.VarName);
            for (var i = 0; i < valueCount; i++)
                targetNames[i] = i == 0 ? node.VarName : $"{node.VarName}.{i + 1}"; // 旧约定回落
        }

        var readSw = System.Diagnostics.Stopwatch.StartNew();
        var readOk = TryReadProperty(ResolveForReadLocated, m.ElementSpec, m.Property, out var raw);
        Uia.ProfileProbe.Add("监控.定位+读值", readSw.ElapsedMilliseconds);
        var bookSw = System.Diagnostics.Stopwatch.StartNew(); // E5 埋点：读值之后的一切（提取/存变量/入队/日志行）
        if (!readOk)
        {
            var note = Uia.PlaybackResolve.Detail;
            throw new InvalidOperationException($"监控采样目标元素未找到: {m.ElementName}" + (note.Length > 0 ? $"（{note}）" : ""));
        }
        if (raw is null)
            // ★ 与空值区分（2026-12-21 拍板）：定位成功但属性读不出 = 显式失败，绝不落空串进变量冒充数据
            throw new InvalidOperationException(
                $"监控采样属性不可读: {m.ElementName}.{m.Property}（元素已定位但该属性读不出值——请重新捕获并确认所选属性）");

        var values = m.Extractors.Count > 0
            ? m.Extractors.Select(r => ValueExtractor.ExtractOne(raw, r)).ToList()
            : new List<string> { raw ?? "" };
        var warn = "";
        var rawValue = raw!; // 非 null 本地副本：raw 被 lambda 捕获后编译器丢失非空状态（CS8602）
        // 项1 存量兼容：旧版录制端示例带 Axe 展示引号（"679.769"），编译出的锚点正则要求值带字面引号，
        // 而运行时读值已剥引号（StripNodeValueDisplay）→ 裸值永不匹配。裸值不中时对 引号包裹形态 再试一次，
        // 命中即注记（旧任务免重录；用户重新编辑提取规则圈标记后自然迁移，注记随之消失）。
        if (m.Extractors.Count > 0 && rawValue.Length > 0 && values.All(string.IsNullOrEmpty))
        {
            var retried = m.Extractors.Select(r => ValueExtractor.ExtractOne("\"" + rawValue + "\"", r)).ToList();
            if (retried.Any(v => v.Length > 0))
            {
                values = retried;
                warn = "（旧版引号锚点经兼容通道命中——建议重新编辑提取规则）";
                AppLog.Write("TASK", $"Monitor 兼容: '{m.ElementName}.{m.Property}' 裸值不中、引号包裹形态命中（旧版锚点规则，重编辑后提示消失）");
            }
        }
        var value = values[0];
        if (value.Length == 0 && rawValue.Length > 0)
        {
            // ★ 项1 fail-closed 记账：提取无匹配曾静默返回空串冒充数据（变量列全空、日志还写 OK——
            // 10/10 轮复现的根因链）。空串语义保留（提取器"保持列对齐"契约不变），但结果与日志显式注记。
            warn = $"（⚠ 提取不匹配：原始值 '{rawValue}' 对提取规则无命中，值1 落空串）";
            AppLog.Write("TASK", $"⚠ Monitor 提取不匹配: '{m.ElementName}.{m.Property}' 原始值 '{rawValue}' 规则无命中（值1 落空串——检查提取规则或重新圈标记）");
        }
        if (dryRun) return "dry-run 预拍完成（不落变量不留样）"; // 预拍止于读值+提取（JIT 已热），记账以下全跳过
        // 多变量落名：值 i 存 targetNames[i]（非空才存；null=显式模式空名，只提取不存）
        for (var i = 0; i < values.Count; i++)
            if (targetNames[i] is { } name)
                SetTaskVar(name, values[i]);
        SetLastVars(true, value);
        if (m.AutoSaveData) // 项3：内存留底（HTML 报告与回退全量通道的数据源；并行组并发 → 持锁追加）
        {
            var sample = new MonitorStepSample(DateTime.Now, node.VarName, values);
            lock (_varsGate) _monitorSamples.Add(sample);
            _dataWriter?.Enqueue(sample); // 增量通道：采样线程只入队（微秒级），磁盘交给写线程
            if (m.AutoReport) _monitorWantsReport = true;
        }
        var extra = values.Count > 1 ? $"（值1..值{values.Count}：{string.Join(" | ", values)}）" : "";
        var stored = new List<string>();
        for (var i = 0; i < values.Count; i++)
            if (targetNames[i] is { } name)
                stored.Add($"{{{name}}} = {values[i]}"); // 每值一符：{名} = 值（多变量各自成对展示；未存的不报）
        var varResults = stored.Count > 0 ? string.Join("；", stored) : "（未存变量）";
        Uia.ProfileProbe.AddMs("监控.记账", bookSw.Elapsed.TotalMilliseconds); // 记账止于日志行前（AppLog 入队单独自报：日志.写盘）
        AppLog.Write("TASK", $"Monitor step OK: '{m.ElementName}'.{m.Property} → {varResults}{extra}{warn}");
        return $"{varResults}{extra}{warn}";
    }

    /// <summary>并行组步骤：子步骤各自 STA 线程并发执行，全部结束后组步骤才继续。
    /// · 失败语义：所有子步骤都跑完（不因一个失败中断其他），任一失败=组失败（聚合各子步骤错误后抛出）。
    /// · 取消语义：回放停止 → 取消令牌贯穿所有子线程（Sleep/动作前检查协作退出），组以取消收场。
    /// · 变量：子线程写任务变量经 _varsGate 串行；lastResult/index 等内置变量按"最后写入者胜"记账（并行无先后契约）。
    /// · 快照/事件：子线程都会 Set() 更新运行快照并触发 StateChanged（引用原子换新，UI 自行调度）——
    ///   并行期间"当前步骤"显示为任一正在执行的子步骤，属预期；任一分支失败会立即 Set ⚠ 提示（不中断其余分支）。
    /// · UIA COM：每个子线程 SetApartmentState(STA)，元素解析与动作执行都在各自 apartment 内完成。</summary>
    private string ExecuteParallel(StepNode node, List<StepNode> flat, ref int index, int round)
    {
        var children = node.Children.Where(c => c.IsEnabled).ToList();
        if (children.Count == 0) return "并行组无启用的子步骤，跳过";
        // if/elseif/else 链禁入并行组（fail-closed）：链分支落在同一列表的连续成员上依赖串行顺序，
        // 并行组分支各自线程并发执行=语义不成立——配置期就该被拦，这里兜运行期手改任务文件的口子
        var strayBranch = node.Children.FirstOrDefault(c => c.IsEnabled && c.Kind == StepKinds.Condition && c.CondRole != CondRoles.If);
        if (strayBranch is not null)
            throw new InvalidOperationException("并行组内不支持「否则若/否则」分支（分支链依赖串行顺序）——请把它移出并行组，或改用独立的条件判断步骤");
        // 跳转步骤同样禁入并行组：并行分支无串行游标可重定位——子树内任何一层都不许（fail-closed）
        var strayGoto = node.Children.FirstOrDefault(c => c.IsEnabled && SubtreeContainsKind(c, StepKinds.Goto));
        if (strayGoto is not null)
            throw new InvalidOperationException("并行组内不支持步骤跳转（并行分支无先后顺序可跳）——请把跳转步骤移出并行组");

        Set(RecTaskRunState.Running, $"{node.DisplayText} 并发执行中", index: index, round: round, nodeId: node.Id);
        AppLog.Write("TASK", $"Parallel step: {children.Count} 个子步骤并发启动（全部结束才继续）");

        var failures = new string?[children.Count]; // 每子步骤一个错误槽（null=成功/取消）
        var cancelled = false;
        var stopRequested = false; // 项5：分支内「停止任务」——先记账，全部分支结束后重抛（其余分支自然跑完）
        var parallelIndex = index; // ★ ref 参数不能在 lambda 里引用——并行期间 index 不会变（子步骤用各自 localIndex），取副本供失败明示用

        // L2 改版（20261224）：槽位线程池——同槽恒同一条长寿 STA 线程跨轮复用。旧实现每轮 new Thread
        // 使子步骤 avg 0.61→3.07ms（5ms 档吃掉补睡余量丢 ~70 帧），且短命子 STA 线程建的 WGC 会话
        // ≤30ms 即被 item.Closed 判死、每轮重建 24ms（复现环境崩到 184/5000）。
        _parallelPool ??= new ParallelBranchPool(_cts.Token, Task.Name);
        // 卡点③埋点（20261224）：RunAll 总耗跑在武装主线程（进按拍捕获），分支体跑在槽位线程（只进全局汇总）——
        // 池往返 ≈ RunAll.avg − max(分支体.avg)（近似下界：max(avg) ≤ avg(max)，差值只会被低估不会高估）
        var outcomes = Uia.ProfileProbe.Measure("并行.RunAll", () =>
            _parallelPool.RunAll(
                children.Select(child => (Action)(() =>
                {
                    var localIndex = 0; // 并行子线程各自记扁平序号，不共享 index（ref 参数不能跨线程共享）
                    Uia.ProfileProbe.Measure("并行.分支体", () => ExecuteNode(child, flat, ref localIndex, round, siblings: node.Children));
                })).ToList()));

        for (var i = 0; i < children.Count; i++)
        {
            var outcome = outcomes[i];
            switch (outcome.Status)
            {
                case ParallelBranchPool.BranchStatus.Cancelled:
                    cancelled = true;
                    break;
                case ParallelBranchPool.BranchStatus.Failed when outcome.Exception is StepSignalException sig:
                    // 项5：并行分支是信号隔离边界——stop 只终止本分支（记 flag，全部分支结束后重抛给任务级）；
                    // break/continue 到这里=分支内无 循环/触发器 容器，按分支结束处理（文档负例：并行组内 break 只影响所在分支）。
                    if (sig.SignalKind == StepKinds.StopTask)
                    {
                        stopRequested = true;
                        AppLog.Write("TASK", "Parallel branch: 分支发出「停止任务」→ 本分支结束，等待其余分支结束后终止任务");
                    }
                    else
                        AppLog.Write("TASK", $"Parallel branch: 分支发出 {sig.SignalKind} → 分支内无循环容器，按分支结束处理");
                    break;
                case ParallelBranchPool.BranchStatus.Failed:
                    failures[i] = outcome.Error;
                    // ★ 状态明示（语义不变：其余分支照常跑完）：任一分支失败立即反映到状态栏，
                    //   否则失败分支已记"失败"、状态栏还显示"▶ 回放中"，无法区分"还在干活"和"失败后残留"。
                    var failedCount = failures.Count(f => f is not null);
                    Set(RecTaskRunState.Running,
                        $"⚠ {node.DisplayText}：{failedCount}/{children.Count} 个分支已失败，等待其余分支结束…",
                        index: parallelIndex, round: round, nodeId: node.Id);
                    break;
            }
        }

        if (stopRequested)
            throw new StepSignalException(StepKinds.StopTask); // 项5：分支内 stop 在全部结束后重抛（先于取消检查——stop 是主动语义，按正常完成记账）

        if (cancelled || _cts.IsCancellationRequested)
            _cts.Token.ThrowIfCancellationRequested(); // 统一走取消通道（Run 捕获 OCE → Cancelled）

        var errors = failures.Where(f => f is not null).Cast<string>().ToList();
        if (errors.Count > 0)
        {
            AppLog.Write("TASK", $"Parallel step FAILED: {errors.Count}/{children.Count} 个子步骤失败");
            throw new InvalidOperationException(
                $"并行组 {errors.Count}/{children.Count} 个子步骤失败：" + string.Join("；", errors));
        }

        var result = $"并行组完成：{children.Count} 个子步骤全部结束";
        AppLog.Write("TASK", $"Parallel step OK: {result}");
        return result;
    }

    private string ExecuteTrigger(StepNode node, List<StepNode> flat, ref int index, int round)    {
        var t = node.Trigger;
        if (t is null || string.IsNullOrEmpty(t.ElementSpec))
            throw new InvalidOperationException("触发器未配置目标元素");

        // pixels 帧差通道（spec v3 阶段④）：离屏采样动作点邻域帧差，不解析 UIA 元素
        if (t.IsPixels)
            return ExecutePixelsTrigger(node, t, flat, ref index, round);

        Set(RecTaskRunState.WaitingTrigger, node.DisplayText, index: index, round: round, nodeId: node.Id);
        AppLog.Write("TASK", $"Trigger step: waiting '{t.ElementName}' {t.Property} {t.Condition} {t.ExpectedValue} (timeout {t.TimeoutSec}s)");
        var deadline = t.TimeoutSec > 0 ? DateTime.Now.AddSeconds(t.TimeoutSec) : (DateTime?)null;
        string? lastValue = null;
        bool hasBaseline = false;

        while (true)
        {
            _cts.Token.ThrowIfCancellationRequested();

            var current = ReadElementProperty(t);
            if (current.IsAvailable)
            {
                var value = current.Value ?? "";
                bool met = t.Condition switch
                {
                    "Equals" => value == (t.ExpectedValue ?? ""),
                    "NotEquals" => value != (t.ExpectedValue ?? ""),
                    "Contains" => value.Contains(t.ExpectedValue ?? "", StringComparison.Ordinal),
                    "Changed" => hasBaseline && value != lastValue,
                    "Greater" => double.TryParse(value, out var g) && double.TryParse(t.ExpectedValue, out var ge) && g > ge,
                    "Less" => double.TryParse(value, out var l) && double.TryParse(t.ExpectedValue, out var le) && l < le,
                    _ => false,
                };
                if (t.Condition == "Changed" && !hasBaseline) { /* 首读作基线，不触发 */ }
                if (met)
                {
                    SetLastVars(true, value); // 内置变量：触发时读到值进 lastResult
                    AppLog.Write("TASK", $"Trigger MET: '{t.ElementName}' {t.Property} = '{value}' → 执行子步骤 {node.Children.Count} 个");
                    try
                    {
                        RunChildrenSequence(node.Children, flat, ref index, round: round);
                    }
                    catch (StepSignalException sig) when (sig.SignalKind is StepKinds.Break or StepKinds.Continue)
                    {
                        // 项5：触发器是信号容器的边界——触发器无"下一轮"语义，break/continue 到此为止
                        //（=结束等待按触发完成收场）；stop 不在此拦，穿透到任务级。
                        AppLog.Write("TASK", $"Trigger: 子步骤发出 {sig.SignalKind} → 触发器无下一轮语义，结束等待并继续");
                    }
                    return $"已触发：{t.Property} = '{value}'，子步骤 {node.Children.Count} 个已执行";
                }
                lastValue = value;
                hasBaseline = true;
            }

            if (deadline is not null && DateTime.Now > deadline)
                throw new InvalidOperationException($"触发器等待超时（{t.TimeoutSec}s）：'{t.ElementName}' {t.Property} {t.Condition} {t.ExpectedValue}"); // RunResult 失败记账由 ExecuteNode 统一写
            Sleep(Math.Max(100, t.PollIntervalMs));
        }
    }

    /// <summary>读取触发器目标元素的监控属性（找不到/读取失败/属性不可读 → IsAvailable=false，继续轮询）。</summary>
    private (bool IsAvailable, string? Value) ReadElementProperty(ElementTriggerSpec t)
        => TryReadProperty(ResolveForReadLocated, t.ElementSpec, t.Property, out var v) && v is not null
            ? (true, v) : (false, null);

    /// <summary>按 spec 解析元素并读取监控属性（触发器编辑弹窗"读取当前值"复用）。
    /// 返回 false=元素未找到/解析器为空；true 且 value 非 null=读到值（空串是真·空值）；
    /// true 且 value=null=属性不可读（Axe Patterns 缓存与 raw path+sig 直读都拿不到——fail-closed，
    /// 绝不折算空串冒充数据；2026-12-21 "监控 value=" 空值根因：Qt 元素 Axe Patterns 丢
    /// ValuePattern 值而 raw 直读有活值，本方法已加 raw 兜底）。</summary>
    public static bool TryReadProperty(Func<string, A11yElement?>? resolver, string spec, string property, out string? value)
    {
        value = null;
        try
        {
            var el = resolver?.Invoke(spec);
            if (el is null) return false;
            value = ReadFromAxe(el, spec, property);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Located 版（定位缓存读路径唯一入口）：带 raw 一律 live 每拍直读——
    /// ★ 新鲜度契约（2026-12-23 值冻结回归）：Axe 包装属性是包装瞬间的快照，缓存续命后读快照
    /// = 值冻结（实锤 145 样本唯一值）；读失败/属性不可读 → value=null（fail-closed，同旧语义）。
    /// 活读支持集外的属性（ControlType/ClassName 等固有描述）维持 Axe 路径——快照不会冻结出假值。</summary>
    public static bool TryReadProperty(Func<string, Uia.LocatedElement?>? resolver, string spec, string property, out string? value)
    {
        value = null;
        try
        {
            var located = resolver?.Invoke(spec);
            if (located is null) return false;
            if (located.HasRaw && Uia.LocatedElement.IsLiveSupported(property)
                && located.LiveRead(property) is { } live)
            {
                value = live.Value; // 读失败 Value=null（fail-closed），live.Error 带原因
                return true;
            }
            value = ReadFromAxe(located.Elem, spec, property);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Axe 快照读（两版 TryReadProperty 共用的兜底通道）。</summary>
    private static string? ReadFromAxe(A11yElement el, string spec, string property)
        => property switch
        {
            "Name" => el.Name,
            "IsEnabled" => el.IsEnabled ? "True" : "False",
            _ => Uia.EffectProbe.ReadPatternValue(el, property)
                 ?? Uia.SpecResolver.ReadPatternWithRawFallback(el, spec, property),
        };

    // ==== 通用触发器（项4，批2）：多源条件 AND/OR/NOT + 边沿 + 防抖 + 冷却 ====

    /// <summary>单条件的边沿判定基线（PropertyChange 任意变化模式：首读作基线不触发；
    /// 键盘条件：首拍只记键态基线不触发——等待开始前就已按住的组合不算"按下"）。</summary>
    private sealed class GenCondState
    {
        public bool HasBaseline;
        public string Baseline = "";
        public bool KeyWasDown; // 键盘条件上一拍键态（上升沿判定）
    }

    /// <summary>通用触发器等待循环：冷却检查 → 逐条件求值 → AND/OR/NOT 组合 → 防抖（组合结果持续 HoldMs 为真）
    /// → 边沿判定 → 触发子步骤 →（CooldownMs>0=重复触发模式：进冷却继续等待，超时已触发≥1 次=成功收场；
    /// =0=单次触发即完成，与旧触发器同语义）。变量类条件默认上升沿（Rise）防重复。</summary>
    private string ExecuteGeneralTrigger(StepNode node, List<StepNode> flat, ref int index, int round)
    {
        var g = node.GeneralTrigger!;
        var useExpr = g.Expression.Length > 0; // 20261229 表达式版：Expression 非空=唯一条件源（旧版结构化条件只读兼容）
        if (!useExpr && g.Conditions.Count == 0)
            throw new InvalidOperationException("通用触发器未配置任何条件（表达式为空且条件列表为空）");

        Set(RecTaskRunState.WaitingTrigger, node.DisplayText, index: index, round: round, nodeId: node.Id);
        AppLog.Write("TASK", $"General trigger: {g.Summary()}（timeout {g.TimeoutSec}s，poll {g.PollIntervalMs}ms）");
        var deadline = g.TimeoutSec > 0 ? DateTime.Now.AddSeconds(g.TimeoutSec) : (DateTime?)null;
        var waitStart = DateTime.Now;
        var states = new GenCondState[g.Conditions.Count];
        for (var i = 0; i < states.Length; i++) states[i] = new GenCondState();

        bool? prevHeld = null;      // 组合结果的上一拍（null=首拍，无沿可判——首拍为真不算上升沿）
        DateTime? trueSince = null; // 防抖计时起点（组合结果连续为真才有效，翻假清零）
        var cooldownUntil = DateTime.MinValue;
        var firedCount = 0;

        while (true)
        {
            _cts.Token.ThrowIfCancellationRequested();

            if (DateTime.Now >= cooldownUntil)
            {
                var held = useExpr ? EvalTriggerExpr(g) : EvalGenCombined(g, states, waitStart);
                if (held && trueSince is null) trueSince = DateTime.Now;
                if (!held) trueSince = null;
                var stable = held && (g.HoldMs <= 0 || (DateTime.Now - trueSince!.Value).TotalMilliseconds >= g.HoldMs);
                // 边沿：上升沿只认"假→稳定真"；下降沿在结果翻假那一刻（防抖只防假信号持续成真，不拦瞬时翻转）
                var rise = stable && prevHeld != true;
                var fall = !held && prevHeld == true;
                var fire = g.Edge switch
                {
                    TriggerEdges.Fall => fall,
                    TriggerEdges.Both => rise || fall,
                    _ => rise, // rise 默认（变量类条件防重复触发）
                };
                prevHeld = held;

                if (fire)
                {
                    firedCount++;
                    SetLastVars(true, g.Summary()); // 内置变量：触发时的条件摘要进 lastResult
                    AppLog.Write("TASK", $"General trigger MET（{(firedCount == 1 ? "首次" : $"第 {firedCount} 次")}）: {g.Summary()} → 执行子步骤 {node.Children.Count} 个");
                    try
                    {
                        RunChildrenSequence(node.Children, flat, ref index, round: round);
                    }
                    catch (StepSignalException sig) when (sig.SignalKind is StepKinds.Break or StepKinds.Continue)
                    {
                        // 项5：与旧触发器同语义——触发器是信号容器边界，break/continue=结束等待
                        AppLog.Write("TASK", $"General trigger: 子步骤发出 {sig.SignalKind} → 触发器无下一轮语义，结束等待并继续");
                    }
                    if (g.CooldownMs <= 0)
                        return $"已触发（{g.Summary()}），子步骤 {node.Children.Count} 个已执行";
                    // 重复触发模式：冷却后继续等待；冷却期内的状态不参与边沿判定（重立基线）
                    cooldownUntil = DateTime.Now.AddMilliseconds(g.CooldownMs);
                    prevHeld = null;
                    trueSince = null;
                    AppLog.Write("TASK", $"General trigger: 冷却 {g.CooldownMs}ms 后继续等待重复触发");
                }
            }

            if (deadline is not null && DateTime.Now > deadline)
            {
                if (firedCount >= 1)
                {
                    // 重复触发模式超时：期间已触发过=目的达成，成功收场（0 次=失败）
                    AppLog.Write("TASK", $"General trigger: 超时收场（期间已触发 {firedCount} 次）→ 按成功继续");
                    return $"已触发 {firedCount} 次（{g.Summary()}），超时收场";
                }
                throw new InvalidOperationException($"通用触发器等待超时（{g.TimeoutSec}s）：{g.Summary()}"); // RunResult 失败记账由 ExecuteNode 统一写
            }
            // 含键盘条件时轮询提速（300ms→50ms 档）：300ms 轮询会漏掉 <300ms 的快速点按（键态是瞬时采样非"按下过"）
            var pollMs = g.Conditions.Any(c => c.Source == TriggerSources.Key)
                ? Math.Min(g.PollIntervalMs, 50)
                : g.PollIntervalMs;
            Sleep(Math.Max(50, pollMs));
        }
    }

    /// <summary>组合求值：逐条件 → AND/OR 短路组合 → NOT 整体取反。</summary>
    private bool EvalGenCombined(GeneralTriggerSpec g, GenCondState[] states, DateTime waitStart)
    {
        var combined = g.Logic == TriggerLogic.And;
        for (var i = 0; i < g.Conditions.Count; i++)
        {
            var v = EvalGenCondition(g.Conditions[i], states[i], waitStart);
            combined = g.Logic == TriggerLogic.And ? combined && v : combined || v;
        }
        return g.Not ? !combined : combined;
    }

    /// <summary>表达式触发求值（20261229 表达式版）：TriggerExpression.Evaluate——语法已在保存时 DryRun 把关，
    /// 运行期仍会抛的是引用取数错误（变量不存在/步骤未执行/类型不符）→ fail-closed 上抛=任务失败，
    /// 与 {变量} 替换既有口径一致；裸布尔操作数解析失败=不成立继续轮询（TriggerCondEval.IsTrue 同语义，不判失败）。</summary>
    private bool EvalTriggerExpr(GeneralTriggerSpec g)
    {
        try
        {
            return TriggerExpression.Evaluate(g.Expression, SubstituteText, (op, l, r) => TriggerCondEval.Compare(op, l, r));
        }
        catch (FormatException ex) // 语法错误（保存校验被绕过/手改任务文件）：包装上下文再上抛=任务失败
        {
            throw new InvalidOperationException($"触发器表达式语法错误: {ex.Message}", ex);
        }
    }

    /// <summary>条件步骤表达式求值（20261230 表达式版）：与触发器同引擎同口径——保存时 DryRun 把关，
    /// 运行期语法错误（手改任务文件绕过校验）fail-closed 上抛=任务失败。</summary>
    private bool EvalConditionExpr(string expression)
    {
        try
        {
            return TriggerExpression.Evaluate(expression, SubstituteText, (op, l, r) => TriggerCondEval.Compare(op, l, r));
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException($"条件表达式语法错误: {ex.Message}", ex);
        }
    }

    /// <summary>单条件求值：⏰时间（绝对时刻已过=立即满足 / 间隔自等待开始计）/ 📊变量（比较符复用条件步骤）
    /// / ⚡元素事件（出现=可解析定位、消失=解析失败、属性变化=首读作基线，ExpectedValue 非空=变为期望值）。
    /// 解析失败/读值失败一律按"条件不满足"继续轮询（与旧触发器 ReadElementProperty 同口径，不判失败）。</summary>
    private bool EvalGenCondition(TriggerCondition c, GenCondState state, DateTime waitStart)
    {
        switch (c.Source)
        {
            case TriggerSources.Time:
                return c.TimeMode == TriggerTimeModes.Absolute
                    ? DateTime.Now >= c.At
                    : (DateTime.Now - waitStart).TotalMilliseconds >= c.IntervalMs;

            case TriggerSources.Var:
            {
                var left = ResolveOperand(c.Expression);
                var right = ResolveOperand(c.Threshold);
                // 为真/为假/不包含/正则（20261225 触发变量重构）先判；既有运算符回落 TriggerCondEval.Compare（契约单源）
                return TriggerCondEval.TryEvalTriggerOp(c.Op, left, right)
                    ?? TriggerCondEval.Compare(c.Op, left, right, c.CompareMode);
            }

            case TriggerSources.Element:
                switch (c.Event)
                {
                    case TriggerEvents.Appear:
                        return ElementPresent(c.ElementSpec);
                    case TriggerEvents.Disappear:
                        return !ElementPresent(c.ElementSpec);
                    default: // PropertyChange
                    {
                        var value = TryReadProperty(ResolveForReadLocated, c.ElementSpec, c.Property, out var v) ? v : null;
                        if (!string.IsNullOrEmpty(c.ExpectedValue))
                            return value is not null && value == c.ExpectedValue; // 变为期望值（与旧触发器 Equals 同口径，不做变量替换）
                        if (!state.HasBaseline)
                        {
                            state.HasBaseline = true; // 首读作基线，不触发
                            state.Baseline = value ?? "";
                            return false;
                        }
                        return value is not null && value != state.Baseline; // 任意变化
                    }
                }

            case TriggerSources.Key:
            {
                // ⌨ 键盘条件：GetAsyncKeyState 全局键态轮询 + 上升沿（按下瞬间触发一次；持续按住不重复）。
                // 首拍作基线：等待开始前就已按住不算"按下"，须先松开再按。
                if (!state.HasBaseline)
                {
                    state.HasBaseline = true;
                    state.KeyWasDown = KeyboardHotkey.IsDown(c.KeyCombo);
                    return false;
                }
                var down = KeyboardHotkey.IsDown(c.KeyCombo);
                var rise = down && !state.KeyWasDown;
                state.KeyWasDown = down;
                return rise;
            }

            default:
                throw new InvalidOperationException($"通用触发器未知触发源: {c.Source}");
        }

        bool ElementPresent(string spec)
        {
            try { return ResolveForRead(spec) is not null; }
            catch { return false; }
        }
    }

    /// <summary>pixels 帧差触发器（spec-v3-双路线契约方案 §3.5 阶段④）：sig[0] 窗口身份+尺寸校验
    /// （身份层，与 pixels 动作同一套 PixelRouteChecks，fail-closed 一致；2026-12-22 拍板：认窗 = sig[0]）→ PrintWindow 离屏采样
    /// 动作点邻域 → 与基线帧差比较，变化占比 ≥ 阈值且连续 N 次采样均超阈（去抖）→ 触发子步骤。
    /// 拍板（2026-12-19）：帧差指纹不通过/不可判（最小化/黑帧/取帧失败/两帧长度不一致）一律只降
    /// warning 记账继续轮询，不判 fail——漏报=少采集一次、误报=多采集一次，只影响触发时机；
    /// 锚点失败（找不到窗/多开/尺寸漂移）是身份问题，仍 fail-closed 立即失败。
    /// 离屏采样（PrintWindow）不经过屏幕合成：遮挡窗口盖住目标不会误刺激（验收负例6）。</summary>
    private string ExecutePixelsTrigger(StepNode node, ElementTriggerSpec t, List<StepNode> flat, ref int index, int round)
    {
        var f = Uia.SpecV2.Parse(t.ElementSpec);
        var invalid = Uia.PixelRouteChecks.ValidateSpec(f);
        if (invalid is not null)
            throw new InvalidOperationException($"pixels 触发器配置无效：{invalid}");

        Set(RecTaskRunState.WaitingTrigger, node.DisplayText, index: index, round: round, nodeId: node.Id);
        AppLog.Write("TASK", $"Pixels trigger: 「{f.Title}」 动作点邻域 {Uia.PixelTriggerChecks.NeighborhoodRadius * 2}x" +
            $"{Uia.PixelTriggerChecks.NeighborhoodRadius * 2} 变化 ≥{t.PixelsThresholdPct:0.#}% 连续 {t.PixelsDebounce} 次（timeout {t.TimeoutSec}s）");
        var deadline = t.TimeoutSec > 0 ? DateTime.Now.AddSeconds(t.TimeoutSec) : (DateTime?)null;
        var threshold = t.PixelsThresholdPct / 100.0;
        var debounce = new Uia.PixelTriggerChecks.DebounceCounter(t.PixelsDebounce);
        byte[]? baseline = null;
        var warnings = new List<string>();

        while (true)
        {
            _cts.Token.ThrowIfCancellationRequested();

            // 锚点校验（身份层）：sig[0] 唯一窗 + 尺寸偏差——失败即抛（与 pixels 动作同口径）
            var candidates = Uia.PixelRouteWin32.FindTopWindowsBySig(f.Sig![0], f.Title,
                m => AppLog.Write("TRIGGER", m));
            var (errCode, candMsg) = Uia.PixelRouteChecks.CheckCandidates(candidates.Count, f.Sig[0]);
            if (errCode is not null)
                throw new InvalidOperationException($"pixels 触发器锚点失败：{candMsg}");
            var hwnd = candidates[0];
            var (rectOk, l, top, w, h) = Uia.PixelRouteWin32.GetRect(hwnd);
            if (!rectOk)
                throw new InvalidOperationException("[anchor_drifted] GetWindowRect 失败（窗口句柄无效）");
            var (sizeOk, sizeMsg) = Uia.PixelRouteChecks.CheckWindowSize(f.WinWidth, f.WinHeight, w, h);
            if (!sizeOk)
                throw new InvalidOperationException($"[anchor_drifted] {sizeMsg}");

            // 采样动作点邻域（离屏）：取不到帧/帧不可比=指纹不可判 → warning 记账、去抖清零、继续轮询
            byte[]? frame = null;
            {
                var (nx, ny, nw, nh) = Uia.PixelTriggerChecks.NeighborhoodRect(w, h, f.AtX, f.AtY);
                var (ok, bgra, reason) = ScreenCapture.CaptureWindowPixels(
                    hwnd, new System.Drawing.Rectangle(l + nx, top + ny, nw, nh));
                if (ok && bgra is not null) frame = bgra;
                else RecordWarning(warnings, $"采样不可判：{reason}");
            }

            if (frame is not null && baseline is null)
            {
                baseline = frame; // 首个可判帧作基线，不触发
                AppLog.Write("TASK", $"Pixels trigger: 基线已采样（{frame.Length / 4} 像素邻域）");
            }
            else if (frame is not null && baseline is not null)
            {
                var (ok, ratio, note) = Uia.PixelTriggerChecks.ChangedRatio(baseline, frame);
                if (!ok)
                {
                    RecordWarning(warnings, $"帧差不可判：{note}");
                    debounce.Feed(false);
                }
                else
                {
                    if (note is not null && ratio == 0) { /* 噪音地板抹零：note 已说明，不记 warning（正常噪声） */ }
                    var over = ratio >= threshold;
                    if (over)
                        AppLog.Write("TASK", $"Pixels trigger: 变化 {ratio:P2} ≥ 阈值 {threshold:P2}（去抖 {debounce.Streak + 1}/{t.PixelsDebounce}）");
                    if (debounce.Feed(over))
                    {
                        var signal = $"邻域变化 {ratio:P2}（阈值 {threshold:P2}，连续 {t.PixelsDebounce} 次去抖命中）";
                        SetLastVars(true, signal); // 内置变量：触发时的变化信号进 lastResult
                        AppLog.Write("TASK", $"Pixels trigger MET: {signal} → 执行子步骤 {node.Children.Count} 个" +
                            (warnings.Count > 0 ? $"（等待期间 warning {warnings.Count} 条）" : ""));
                        try
                        {
                            foreach (var child in node.Children)
                                ExecuteNode(child, flat, ref index, round: round, siblings: node.Children);
                        }
                        catch (StepSignalException sig) when (sig.SignalKind is StepKinds.Break or StepKinds.Continue)
                        {
                            // 项5：与旧触发器同语义——pixels 触发器也是信号容器边界，break/continue=结束等待
                            AppLog.Write("TASK", $"Pixels trigger: 子步骤发出 {sig.SignalKind} → 触发器无下一轮语义，结束等待并继续");
                        }
                        return $"已触发：{signal}" + (warnings.Count > 0 ? $"；等待期间 warning {warnings.Count} 条（见日志）" : "");
                    }
                }
            }

            if (deadline is not null && DateTime.Now > deadline)
                throw new InvalidOperationException(
                    $"pixels 触发器等待超时（{t.TimeoutSec}s）：「{f.Title}」邻域变化未达 ≥{t.PixelsThresholdPct:0.#}%（连续 {t.PixelsDebounce} 次）" +
                    (warnings.Count > 0 ? $"；期间 warning {warnings.Count} 条（最后一条：{warnings[^1]}）" : ""));
            Sleep(Math.Max(100, t.PollIntervalMs));
        }

        void RecordWarning(List<string> list, string msg)
        {
            // 同因不重复刷屏：只记第一条与最近一次（计数在超时/触发文案里体现）
            if (list.Count == 0 || list[^1] != msg) list.Add(msg);
            AppLog.Write("TASK", $"Pixels trigger warning: {msg}");
        }
    }

    /// <summary>节拍制补睡量（纯函数，便于单测）：周期−本轮已耗时，精确亚毫秒；已超时=0（不补睡）。
    /// 2026-12-24 从整毫秒 ceil 改版：混合自旋的 deadline 判定本就亚毫秒，ceil 白送 ~+0.5ms 周期量化误差
    /// （10ms 档实跑 avg ≈10.5 的来源）——remain 亚毫秒后 周期=工作+remain 恒等于间隔。</summary>
    public static double LoopRemainMs(int intervalMs, double elapsedMs)
        => intervalMs <= 0 ? 0 : Math.Max(0, intervalMs - elapsedMs);

    /// <summary>截图本拍是否该拍（纯函数，便于单测；方案A2 2026-12-24）：循环内（round≥1）每 N 拍一张——
    /// round 1、N+1、2N+1…命中；N≤1=每拍（默认，行为不变）；round&lt;1=循环外顶层级，恒拍。</summary>
    public static bool ScreenshotDueThisBeat(int round, int everyN)
        => everyN <= 1 || round < 1 || (round - 1) % everyN == 0;

    /// <summary>循环.周期 尖峰行拆账文案（纯函数，便于单测）：周期超 间隔+1ms 时返回
    /// "周期 x = 子步骤 y + 补睡 z + 残差 wms"，残差=两段埋点都盖不到的环间隙（抢占/GC 载体所在）；
    /// 未超=null。阈值 间隔+1（2026-12-24 从 +2 降档）：周期用 Stopwatch 计量无量化噪声，
    /// +1~2ms 级单发调度超时（CSV/HTML 拍距 12-13ms 的真身）也要拆账；
    /// childMs&lt;0（continue/break 轮无正常子步骤值）显示 n/a 且不计入残差减项。</summary>
    public static string? LoopPeriodSpikeText(double periodMs, int intervalMs, double childMs, double sleptMs)
    {
        if (periodMs <= Math.Max(intervalMs, 0) + 1) return null;
        var child = childMs >= 0 ? $"{childMs:F1}" : "n/a";
        var childPart = childMs >= 0 ? childMs : 0;
        return $"周期 {periodMs:F1}ms = 子步骤 {child} + 补睡 {sleptMs:F1} + 残差 {periodMs - childPart - sleptMs:F1}ms";
    }

    /// <summary>尖峰标尺迭代数：固定计算量对照（acc 求和防 JIT 死码消除）。本机热身后实测 ~0.5-1ms。</summary>
    public const int SpikeRulerIters = 300_000;

    /// <summary>尖峰标尺：固定 sqrt 求和的墙钟毫秒——尖峰行现场测它与基线比，判"本进程 CPU 被抢 vs 跨进程排队"。</summary>
    public static double MeasureSpikeRulerMs()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var acc = 0d;
        for (var k = 0; k < SpikeRulerIters; k++) acc += Math.Sqrt(k);
        return sw.Elapsed.TotalMilliseconds + (acc > double.MaxValue ? 1 : 0); // 恒假比较，防死码消除
    }

    /// <summary>节拍补睡自旋尾窗（ms，运行时可调）：粗睡吃大头、尾窗内 Thread.Yield 自旋等齐 →
    /// 吸收 Sleep 粒度过冲（2026-12-24 实测 Sleep(9) 实睡 ~10.07ms，+1.3ms），采样周期贴间隔。
    /// 0=退回纯 Sleep 旧行为；50ms+ 档过冲无感可设 0 省自旋；remain≤尾窗时自适应为纯自旋。</summary>
    public static double LoopSpinTailMs { get; set; } = 2.0;

    /// <summary>补睡拆分（纯函数，便于单测）：尾窗=min(spinTail, remain) 自适应（小周期档全自旋，
    /// Sleep(≤2ms) 粒度过冲反比正睡还大）；粗睡量=remain−尾窗（截断毫秒，余量由自旋环兜底）。</summary>
    public static (int CoarseSleepMs, double SpinTailMs) LoopSplitSleep(double remainMs, double spinTailMs)
    {
        var tail = Math.Min(spinTailMs, remainMs);
        return (Math.Max(0, (int)(remainMs - tail)), tail);
    }

    /// <summary>节拍补睡（混合自旋，方案A）：先粗睡，再 Yield 自旋到 deadline=补睡起点+remain（轮首对齐）。
    /// 粗睡的粒度过冲由 deadline 判定吸收——自旋环见钟过线即退，实睡时长贴 remain（±调度残差微秒级）。</summary>
    public static void LoopPacedWait(double remainMs, Action<int> coarseSleep, Func<double> elapsedMs,
        double spinTailMs)
    {
        var deadline = elapsedMs() + remainMs;
        var (coarse, _) = LoopSplitSleep(remainMs, spinTailMs);
        if (coarse > 0) coarseSleep(coarse);
        while (elapsedMs() < deadline) System.Threading.Thread.Yield();
    }

    /// <summary>循环目标文案（项11 {loopTarget}）：count=轮数 / duration=毫秒 / deadline=截至时刻。</summary>
    private static string LoopTargetText(StepNode node) => node.LoopEndMode switch
    {
        LoopEndModes.Duration => node.LoopDurationMs.ToString(),
        LoopEndModes.Deadline => node.LoopDeadline.ToString("yyyy-MM-dd HH:mm:ss"),
        _ => node.LoopCount.ToString(),
    };

    /// <summary>单片补睡参数折算：契约=恒在 [0,200]。20261224 冻结事故：DateTime 粗粒度跳变
    /// 让 (end-now) 在"while 已验未过期"与"取参"两读之间变负，Math.Min 原样放行——
    /// -1 恰是 Thread.Sleep 的无限睡眠语义（Timeout.Infinite），回放线程冻死且令牌检查点永不可达。</summary>
    public static int SleepChunkMs(double remainMs) => Math.Clamp((int)remainMs, 0, 200);

    private void Sleep(int ms)
    {
        // 分片可取消等待
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            _cts.Token.ThrowIfCancellationRequested();
            Thread.Sleep(SleepChunkMs((end - DateTime.UtcNow).TotalMilliseconds));
        }
    }

    private static IEnumerable<StepNode> FlattenEnabled(IEnumerable<StepNode> nodes)
    {
        foreach (var n in nodes)
        {
            if (!n.IsEnabled) continue;
            yield return n;
            foreach (var c in FlattenEnabled(n.Children)) yield return c;
        }
    }

    private void Set(RecTaskRunState state, string step, int? index = null, int? round = null, string? error = null,
        Guid? nodeId = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); // E5 埋点：快照构造+BeginInvoke 派发的调用方成本（10ms 档每轮 ×2）
        _snapshot = new TaskRunSnapshot
        {
            State = state,
            CurrentStep = step,
            CurrentIndex = index ?? _snapshot.CurrentIndex,
            TotalSteps = _snapshot.TotalSteps == 0 ? FlattenEnabled(Task.Steps).Count() : _snapshot.TotalSteps,
            LoopRound = round ?? _snapshot.LoopRound,
            CurrentNodeId = nodeId ?? _snapshot.CurrentNodeId,
            LastError = error ?? _snapshot.LastError,
            StartedAt = _snapshot.StartedAt == default ? DateTime.Now : _snapshot.StartedAt,
            EndedAt = state is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled
                ? DateTime.Now
                : _snapshot.EndedAt,
        };
        StateChanged?.Invoke(_snapshot);
        Uia.ProfileProbe.AddMs("状态.快照与派发", sw.Elapsed.TotalMilliseconds);
    }
}
