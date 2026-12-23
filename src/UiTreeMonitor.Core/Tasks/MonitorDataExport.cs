// 监控采样数据自动落盘 + 离线 HTML 报告（项3）：任务回放结束时按各监控步勾选统一生成。
//   CSV = 带时间戳文件名的长表（时间戳, 变量, 值1..值N），Excel 直接可开。
//   HTML = 自包含离线报告（内联样式 + 内联 SVG 折线，不引外部 CDN——离线机器/无网环境可开）。
// 数值判定：整列 double.TryParse（InvariantCulture）通过才画折线（抽取规则可能产出文本）。
// 万级点保护：单序列 > 10000 点等步长抽稀（保首尾点），画图不拖浏览器；CSV 保全量。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>一次监控采样的记录（ExecuteMonitorStep 收集，任务结束统一落盘）。
/// Values = 该步全部提取规则的产出（值1..值N；空=存原始值）。</summary>
public sealed record MonitorStepSample(DateTime Timestamp, string VarName, IReadOnlyList<string> Values);

/// <summary>监控采样数据导出（CSV / HTML 报告），纯落盘逻辑，UI 与 Runner 解耦。</summary>
public static class MonitorDataExport
{
    /// <summary>产物目录：exe 同级 RecordingData\（打包版=dist\RecordingData\）。</summary>
    public static string SaveDirectory => Path.Combine(AppContext.BaseDirectory, "RecordingData");

    private const int MaxChartPoints = 10_000;

    /// <summary>新 CSV 文件路径（运行起始时刻命名；增量写线程用它在首拍建文件，回放期间随时可看）。</summary>
    public static string NewCsvPath(string taskName)
    {
        Directory.CreateDirectory(SaveDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var baseName = SafeFileName(string.IsNullOrWhiteSpace(taskName) ? "监控数据" : taskName) + "_" + stamp;
        return Path.Combine(SaveDirectory, $"数据_{baseName}.csv");
    }

    /// <summary>生成 CSV 与（可选）HTML 报告，返回产物路径（csv 在前）。无样本不产生文件返回空表。
    /// 落盘失败不抛（记日志返回已生成部分）——数据保存失败不该把已跑完的任务判成失败。
    /// ★ 回退通道：增量写线程（MonitorDataWriter）缺席/创建失败时，收尾用内存留底一次性补写。</summary>
    public static List<string> Generate(string taskName, bool withReport, IReadOnlyList<MonitorStepSample> samples)
    {
        var paths = new List<string>();
        if (samples.Count == 0) return paths;
        var csvPath = WriteCsvFull(taskName, samples);
        if (csvPath is null) return paths;
        paths.Add(csvPath);
        if (withReport)
        {
            var html = GenerateHtml(taskName, samples);
            if (html is not null) paths.Add(html);
        }
        return paths;
    }

    /// <summary>一次性全量写 CSV（回退通道）。失败记日志返回 null，不抛。</summary>
    private static string? WriteCsvFull(string taskName, IReadOnlyList<MonitorStepSample> samples)
    {
        try
        {
            var csvPath = NewCsvPath(taskName);
            WriteCsv(csvPath, samples);
            AppLog.Write("TASK", $"监控数据已保存: {csvPath}（{samples.Count} 个采样）");
            return csvPath;
        }
        catch (Exception ex)
        {
            AppLog.Write("TASK", $"⚠ 监控数据落盘失败: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>生成 HTML 绘图报告（仅报告；数据 CSV 由 WriteCsv/增量写线程负责）。失败记日志返回 null，不抛。</summary>
    public static string? GenerateHtml(string taskName, IReadOnlyList<MonitorStepSample> samples)
    {
        if (samples.Count == 0) return null;
        try
        {
            Directory.CreateDirectory(SaveDirectory);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var baseName = SafeFileName(string.IsNullOrWhiteSpace(taskName) ? "监控数据" : taskName) + "_" + stamp;
            var htmlPath = Path.Combine(SaveDirectory, $"数据_{baseName}.html");
            File.WriteAllText(htmlPath, BuildHtml(taskName, samples), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            AppLog.Write("TASK", $"监控报告已生成: {htmlPath}");
            return htmlPath;
        }
        catch (Exception ex)
        {
            AppLog.Write("TASK", $"⚠ 监控报告生成失败: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>文件名安全化：去路径非法字符与首尾空白。</summary>
    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(invalid.Contains(c) ? '_' : c);
        return sb.ToString().Trim();
    }

    // ==== CSV（全量回退与增量写线程共用同一行格式——一个契约两种调用方） ====

    /// <summary>CSV 表头行（值列数建文件时定死：追加写不可变列，后续批次不足补空、超出截断）。</summary>
    internal static string CsvHeaderLine(int valueColumns)
    {
        var sb = new StringBuilder();
        sb.Append("时间戳,变量");
        for (var i = 0; i < valueColumns; i++) sb.Append($",值{i + 1}");
        sb.AppendLine();
        return sb.ToString();
    }

    /// <summary>单样本 CSV 行（列数固定；缺列补空串——提取器"保持列对齐"契约同款）。</summary>
    internal static string CsvLine(MonitorStepSample s, int valueColumns)
    {
        var sb = new StringBuilder();
        sb.Append(s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(',')
          .Append(CsvEscape(s.VarName));
        for (var i = 0; i < valueColumns; i++)
            sb.Append(',').Append(CsvEscape(i < s.Values.Count ? s.Values[i] : ""));
        sb.AppendLine();
        return sb.ToString();
    }

    private static void WriteCsv(string path, IReadOnlyList<MonitorStepSample> samples)
    {
        var columns = samples.Count > 0 ? samples.Max(s => s.Values.Count) : 1;
        var sb = new StringBuilder();
        sb.Append(CsvHeaderLine(columns));
        foreach (var s in samples) sb.Append(CsvLine(s, columns));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)); // BOM：Excel 识别 UTF-8
    }

    private static string CsvEscape(string v)
    {
        if (v.Contains('"') || v.Contains(',') || v.Contains('\n') || v.Contains('\r'))
            return "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }

    // ==== 采样周期统计（20261223 项2） ====

    /// <summary>采样周期统计：同一序列相邻时间戳差分（毫秒）的最小/最大/平均。</summary>
    public sealed record PeriodStats(int Gaps, double MinMs, double MaxMs, double AvgMs);

    /// <summary>计算周期统计（先按时间排序，乱序输入稳健）；不足 2 拍无周期可算返回 null。</summary>
    public static PeriodStats? PeriodStatsOf(IReadOnlyList<MonitorStepSample> list)
    {
        if (list.Count < 2) return null;
        var ts = list.Select(s => s.Timestamp).OrderBy(t => t).ToList();
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        for (var i = 1; i < ts.Count; i++)
        {
            var g = (ts[i] - ts[i - 1]).TotalMilliseconds;
            if (g < min) min = g;
            if (g > max) max = g;
            sum += g;
        }
        var gaps = ts.Count - 1;
        return new PeriodStats(gaps, min, max, sum / gaps);
    }

    /// <summary>周期统计文案；不足 2 拍返回空串（卡片行不显示该项）。</summary>
    public static string PeriodStatsText(IReadOnlyList<MonitorStepSample> list)
    {
        var st = PeriodStatsOf(list);
        return st is null ? "" : $"周期 最小 {st.MinMs:0.#} / 平均 {st.AvgMs:0.#} / 最大 {st.MaxMs:0.#} ms";
    }

    // ==== HTML ====

    private static string BuildHtml(string taskName, IReadOnlyList<MonitorStepSample> samples)
    {
        // 按变量分组（保持首现顺序；同一变量可能被多个监控步写——按时间顺序合并画一条线）
        var order = new List<string>();
        var groups = new Dictionary<string, List<MonitorStepSample>>();
        foreach (var s in samples)
        {
            if (!groups.TryGetValue(s.VarName, out var list))
            {
                list = new List<MonitorStepSample>();
                groups[s.VarName] = list;
                order.Add(s.VarName);
            }
            list.Add(s);
        }

        var sb = new StringBuilder(64 * 1024);
        sb.Append("""
<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><title>监控报告</title>
<style>
body{font-family:"Microsoft YaHei",system-ui,sans-serif;margin:24px;color:#222;background:#fafafa}
h1{font-size:20px} .meta{color:#666;font-size:13px;margin-bottom:24px}
.card{background:#fff;border:1px solid #ddd;border-radius:8px;padding:16px;margin-bottom:24px;max-width:900px}
.card h2{font-size:15px;margin:0 0 8px} .card .sub{color:#666;font-size:12px;margin-bottom:12px}
table{border-collapse:collapse;font-size:12px;width:100%}
th,td{border:1px solid #e0e0e0;padding:4px 8px;text-align:left}
th{background:#f2f2f2}
svg{display:block}
</style></head><body>
""");
        sb.Append($"<h1>监控数据报告 — {HtmlEscape(taskName)}</h1>\n");
        sb.Append($"<div class='meta'>生成时间 {DateTime.Now:yyyy-MM-dd HH:mm:ss} ｜ {samples.Count} 个采样 ｜ {order.Count} 个变量</div>\n");

        foreach (var name in order)
        {
            var list = groups[name];
            sb.Append("<div class='card'><h2>").Append(HtmlEscape(name)).Append("</h2>\n");
            var numeric = list.Count > 0 && list.All(s => s.Values.Count > 0 && double.TryParse(s.Values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _));
            var periodText = PeriodStatsText(list);
            sb.Append($"<div class='sub'>{list.Count} 个采样 ｜ ");
            if (periodText.Length > 0) sb.Append(periodText).Append(" ｜ ");
            sb.Append(numeric ? "数值（已绘图）" : "文本（仅列表）").Append("</div>\n");
            if (numeric)
                sb.Append(BuildChartSvg(list));
            sb.Append(BuildTable(list));
            sb.Append("</div>\n");
        }
        sb.Append("</body></html>\n");
        return sb.ToString();
    }

    /// <summary>内联 SVG 折线：>10000 点等步长抽稀（保首尾）。X=采样序号，Y=值域自适应。</summary>
    private static string BuildChartSvg(List<MonitorStepSample> list)
    {
        var pts = list.Select(s => double.Parse(s.Values[0], CultureInfo.InvariantCulture)).ToList();
        if (pts.Count > MaxChartPoints)
        {
            var stride = (int)Math.Ceiling(pts.Count / (double)(MaxChartPoints - 1));
            var thinned = new List<double>();
            for (var i = 0; i < pts.Count; i += stride) thinned.Add(pts[i]);
            if (thinned[^1] != pts[^1]) thinned[^1] = pts[^1];
            pts = thinned;
        }
        const int w = 840, h = 260, pad = 42;
        var min = pts.Min(); var max = pts.Max();
        if (min == max) { min -= 1; max += 1; }
        double X(int i) => pad + i * (w - 2 * pad) / Math.Max(1, pts.Count - 1);
        double Y(double v) => h - pad - (v - min) / (max - min) * (h - 2 * pad);
        var poly = string.Join(' ', pts.Select((v, i) => $"{X(i):0.##},{Y(v):0.##}"));
        var sb = new StringBuilder();
        sb.Append($"<svg width='{w}' height='{h}' viewBox='0 0 {w} {h}' xmlns='http://www.w3.org/2000/svg'>\n");
        sb.Append($"<rect x='{pad}' y='{pad}' width='{w - 2 * pad}' height='{h - 2 * pad}' fill='#fcfcfc' stroke='#ccc'/>\n");
        // 3 条横网格线 + 值域标注
        for (var g = 0; g <= 2; g++)
        {
            var v = min + (max - min) * g / 2;
            var y = Y(v);
            sb.Append($"<line x1='{pad}' y1='{y:0.##}' x2='{w - pad}' y2='{y:0.##}' stroke='#eee'/>\n");
            sb.Append($"<text x='{pad - 6}' y='{y + 4:0.##}' text-anchor='end' font-size='11' fill='#888'>{v:0.###}</text>\n");
        }
        sb.Append($"<polyline points='{poly}' fill='none' stroke='#3b82f6' stroke-width='1.6'/>\n");
        sb.Append($"<text x='{pad}' y='{h - 12}' font-size='11' fill='#888'>{HtmlEscape(list[0].Timestamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))}</text>\n");
        sb.Append($"<text x='{w - pad}' y='{h - 12}' text-anchor='end' font-size='11' fill='#888'>{HtmlEscape(list[^1].Timestamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))}</text>\n");
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    private static string BuildTable(List<MonitorStepSample> list)
    {
        var maxVals = list.Max(s => s.Values.Count);
        var sb = new StringBuilder();
        sb.Append("<table><tr><th>时间戳</th>");
        for (var i = 0; i < maxVals; i++) sb.Append($"<th>值{i + 1}</th>");
        sb.Append("</tr>\n");
        foreach (var s in list)
        {
            sb.Append("<tr><td>").Append(s.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("</td>");
            for (var i = 0; i < maxVals; i++)
                sb.Append("<td>").Append(HtmlEscape(i < s.Values.Count ? s.Values[i] : "")).Append("</td>");
            sb.Append("</tr>\n");
        }
        sb.Append("</table>\n");
        return sb.ToString();
    }

    private static string HtmlEscape(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&#39;");
}
