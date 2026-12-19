// 全局设置：持久化到 ~/.ui-tree-monitor/settings.json
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace UiTreeMonitor.Persistence;

/// <summary>应用全局设置。</summary>
public sealed class AppSettings
{
    /// <summary>值提取默认截取标记（起止同串，如 @@）。非法/为空时回落 @@。</summary>
    public string ExtractMarker { get; set; } = "@@";

    // ==== 自动录制模式（设置弹窗选择） ====
    /// <summary>录制模式："uia"=UIA 语义事件（默认，可回放 Invoke/SetValue/Select 等）；"input"=鼠标键盘动作（坐标回放）。非法值回落 uia。</summary>
    public string RecordMode { get; set; } = "uia";
    // input 模式细项（左右键捕获已含长按拖动；双击判定/滚轮仅 input 模式生效）
    public bool RecordMouseLeft { get; set; } = true;
    public bool RecordMouseRight { get; set; } = true;
    public bool RecordKeyboard { get; set; } = true;
    public bool RecordMouseDouble { get; set; } = true;
    public bool RecordMouseWheel { get; set; } = true;

    /// <summary>录制任务全局热键（key=任务 Id 的 "D" 格式字符串，value=组合键文本如 "Ctrl+Shift+F9"；
    /// 按任务 Id 而非名字存——任务 JSON 重存/编辑后热键不丢）。</summary>
    public Dictionary<string, string> TaskHotkeys { get; set; } = new();

    /// <summary>固定到托盘的录制任务（存任务 JSON 文件的绝对路径——启动时自动加载恢复；
    /// 固定即常驻：进托盘右键菜单，重启自动回到列表；未固定的任务仍为会话内有效）。</summary>
    public List<string> PinnedTasks { get; set; } = new();

    /// <summary>规范录制模式：非 "input" 一律回落 "uia"。</summary>
    public static string NormalizeRecordMode(string? mode)
        => string.Equals(mode, "input", StringComparison.OrdinalIgnoreCase) ? "input" : "uia";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>规范截取标记：去空白；为空或含正则风险无法转义时回落默认 @@。</summary>
    public static string NormalizeMarker(string? marker)
    {
        var m = (marker ?? "").Trim();
        return m.Length == 0 ? "@@" : m;
    }

    /// <summary>从 settings.json 读取；不存在或损坏时返回默认值。</summary>
    public static AppSettings Load(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(filePath), Options);
                if (s is not null)
                {
                    s.ExtractMarker = NormalizeMarker(s.ExtractMarker);
                    s.RecordMode = NormalizeRecordMode(s.RecordMode);
                    return s;
                }
            }
        }
        catch { /* 损坏则用默认 */ }
        return new AppSettings();
    }

    /// <summary>保存到 settings.json。</summary>
    public void Save(string filePath)
    {
        ExtractMarker = NormalizeMarker(ExtractMarker);
        RecordMode = NormalizeRecordMode(RecordMode);
        File.WriteAllText(filePath, JsonSerializer.Serialize(this, Options));
    }
}
