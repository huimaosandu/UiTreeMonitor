using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using UiTreeMonitor.Core.Filters;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using UiTreeMonitor.Export;
using Xunit;

/// <summary>导出时间窗契约：startedAt/endedAt 由采样记录首尾时间戳自派生（2026-12-19 修复）。
/// 修复前调用方可传伪造窗口（实测三处 DateTime.Now.AddSeconds(-60) 调用点导致 metadata 失真）。</summary>
public class ReportExporterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "uitm-export-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static MonitorTaskConfig MakeConfig() => new()
    {
        Name = "时间窗测试",
        Target = new MonitorTarget { Kind = TargetKind.WindowHandle, Value = "0x1", ElementName = "677.941", ElementControlType = "Text" },
        Properties = new[] { "Name" },
        Filter = new FilterSet(),
        Timer = new TimerSpec { IntervalMs = 500 },
    };

    [Fact]
    public void ExportAll_TimeWindow_DerivedFromRecords()
    {
        // 有记录：metadata 的 startedAt/endedAt 必须等于首/末采样时间戳（不接受调用方传入的窗口）
        var exporter = new ReportExporter(_dir);
        var t0 = new DateTime(2026, 12, 19, 17, 48, 47, 410);
        var records = new List<SampleRecord>
        {
            new(t0, 4, "1/0", "ValuePattern.Value", "607.1"),
            new(t0.AddMilliseconds(500), 4, "1/0", "ValuePattern.Value", "650.2"),
            new(t0.AddMilliseconds(1300), 4, "1/0", "ValuePattern.Value", "693.3"), // 干活漂移后的真实末拍
        };

        var files = exporter.ExportAll("时间窗测试", Guid.NewGuid(), MakeConfig(), records, targetDir: _dir);

        var json = File.ReadAllText(files.First(f => Path.GetFileName(f) == "metadata.json"));
        using var doc = JsonDocument.Parse(json);
        var task = doc.RootElement.GetProperty("task");
        Assert.Equal(t0, task.GetProperty("startedAt").GetDateTime());
        Assert.Equal(t0.AddMilliseconds(1300), task.GetProperty("endedAt").GetDateTime());
        Assert.Equal(3, task.GetProperty("recordCount").GetInt32());
    }

    [Fact]
    public void ExportAll_EmptyRecords_StillProducesFiles()
    {
        // 空记录（任务未启动就导出）：不抛异常、三件套齐全，窗口回退当前时刻（仅元数据口径）
        var exporter = new ReportExporter(_dir);
        var files = exporter.ExportAll("空任务", Guid.NewGuid(), MakeConfig(), Array.Empty<SampleRecord>(), targetDir: _dir);

        Assert.Equal(3, files.Count);
        Assert.All(files, f => Assert.True(File.Exists(f)));
        var csv = File.ReadAllText(files.First(f => Path.GetFileName(f) == "data.csv"));
        Assert.Contains("监控对象", csv); // 只有表头
    }
}
