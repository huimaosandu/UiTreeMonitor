// 实时日志栏节流缓冲（2026-12-25 卡顿归因产物）：5ms 档任务 ≈2 行/拍 ≈400 行/秒（并行分支翻倍），
// 逐行 Dispatcher.BeginInvoke+AppendText+ScrollToEnd 会打满 UI 线程——实测回放中 UIA 读树
// 159→561ms、步骤状态标注排队饿死，表现为「界面卡住但任务能跑完」；隐藏日志（退订）即恢复。
// 改为：写入方任意线程只 Push（零调度零 UI），UI 侧定时器批量 Drain 后一次 Append+一次滚动——
// 调度项从每行一个降到每刷新窗期一个，TextBox 全量重排（>64KB 砍半重建）也从逐行降到逐批。
namespace UiTreeMonitor.Core.Tasks;

public sealed class RunLogBuffer
{
    private readonly object _gate = new();
    private readonly List<string> _pending = new();

    /// <summary>写入一条日志（AppLog 事件线程直调，非阻塞）。</summary>
    public void Push(string line) { lock (_gate) _pending.Add(line); }

    /// <summary>取走并清空待刷日志（按到达顺序拼接；无待刷返回空串）。</summary>
    public string Drain()
    {
        lock (_gate)
        {
            if (_pending.Count == 0) return string.Empty;
            var batch = string.Concat(_pending);
            _pending.Clear();
            return batch;
        }
    }
}
