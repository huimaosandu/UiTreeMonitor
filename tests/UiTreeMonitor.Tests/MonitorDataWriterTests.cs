// 监控数据增量写线程（项3 加固）契约测试：
//   · FlushSync 收尾写全量（表头一次 + 行按定列补齐）
//   · 刷盘失败（文件被占用）退回缓冲不丢，释放后补写成功
//   · 后台线程定时刷盘：入队后 ≤1s+轮询余量，文件在任务未收尾时就已出现（"随时落盘"主诉）
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class MonitorDataWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "uitm_writer_" + Guid.NewGuid().ToString("N"));

    private string NewPath(string name)
    {
        Directory.CreateDirectory(_dir); // 写线程之外的自备文件（如模拟 Excel 锁）也要目录先行
        return Path.Combine(_dir, name);
    }

    private static MonitorStepSample S(string var, params string[] vals)
        => new(DateTime.Now, var, vals);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch { /* 临时目录清理失败不判失败 */ }
    }

    [Fact]
    public void FlushSync_WritesHeaderOnce_AndPadsColumns()
    {
        // 值列数=2 建文件时定死：单值样本补空列，多批不重复表头（追加写契约）
        var path = NewPath("cols.csv");
        using var w = new MonitorDataWriter(path, valueColumns: 2);
        w.Enqueue(S("depth", "1.5", "2.5"));
        w.Enqueue(S("depth", "9")); // 缺值2 → 补空
        Assert.True(w.FlushSync(), "FlushSync 应全部落盘");
        Assert.Equal(0, w.Pending);

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        Assert.Equal(3, lines.Length);
        Assert.Equal("时间戳,变量,值1,值2", lines[0]);
        Assert.Contains(",depth,1.5,2.5", lines[1]);
        Assert.Contains(",depth,9,", lines[2]); // 值2 空列补齐（行尾多一个逗号）
        Assert.DoesNotContain("时间戳,变量,值1,值2,时间戳", File.ReadAllText(path, Encoding.UTF8)); // 表头只有一行
    }

    [Fact]
    public void FlushFailure_Requeues_ThenSucceedsAfterFileReleased()
    {
        // Excel 占用场景：FileStream 独占锁 → 刷盘失败批次退回缓冲（Pending>0、任务不丢数据）；
        // 释放文件后 FlushSync 补写成功。失败路径不得静默：Pending 必须如实反映。
        var path = NewPath("locked.csv");
        File.WriteAllText(path, "", Encoding.UTF8);
        using var w = new MonitorDataWriter(path, valueColumns: 1);
        w.Enqueue(S("depth", "42"));

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) // 模拟 Excel 独占
        {
            Assert.False(w.FlushSync(maxWaitMs: 1500), "文件被独占时 FlushSync 应如实报告未全落盘");
            Assert.Equal(1, w.Pending); // 批次退回缓冲，未丢
        }
        Assert.True(w.FlushSync(), "释放文件后补写应成功");
        Assert.Equal(0, w.Pending);
        Assert.Contains(",depth,42", File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void BackgroundFlush_AppearBeforeFinalize()
    {
        // "随时落盘"主诉：任务未收尾（不调 FlushSync），入队后写线程按定时条件（≤1s+轮询余量）自动刷盘，
        // 文件在回放期间即可打开查看——这正是"中断不丢"的机制本体。
        var path = NewPath("live.csv");
        var w = new MonitorDataWriter(path, valueColumns: 1);
        w.Start();
        w.Enqueue(S("depth", "7"));
        try
        {
            var deadline = DateTime.Now.AddSeconds(4);
            while (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                if (DateTime.Now > deadline) throw new TimeoutException("4 秒内后台线程未落盘（定时刷盘未生效）");
                Thread.Sleep(50);
            }
            Assert.Contains("时间戳,变量,值1", File.ReadAllText(path, Encoding.UTF8));
        }
        finally
        {
            w.Dispose(); // Dispose 不做 FlushSync（与收尾路径独立），不干扰上面的断言
        }
    }
}
