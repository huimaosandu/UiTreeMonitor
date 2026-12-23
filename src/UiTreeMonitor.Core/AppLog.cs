// 统一日志：UI 层 / 采集任务 / 同步组协调器写同一份日志文件
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace UiTreeMonitor.Core;

/// <summary>
/// 应用日志（UI / TASK-xxx / SYNC-xxxxxx 统一写入）。
/// 目录解析：exe 在工程源码树内（dotnet run，bin/Debug/... 或 bin/Release/...）→ 工程根\logs
/// （源码调试时日志集中在工程里，方便锁定问题）；发布版 exe 独立目录 → exe目录\logs（便携）。
/// 向上查找 UiTreeMonitor.sln 作为工程根标记；进程生命周期内目录只解析一次（Lazy）。
/// 文件命名：本次启动时刻（yyyyMMdd_HHmmss.log）——每次打开软件都新建一份日志，
/// 进程生命周期内固定写这一份（源码运行与打包版行为一致；worker 独立进程另起自己的文件）。
/// ★ 后台写线程（2026-12-23，与 ShotPersister/MonitorDataWriter 同一模式）：
///   Write 只做 事件投递+入队+唤醒（微秒级，调用线程不碰磁盘、不碰全局锁）——
///   此前逐行同步 AppendAllText 让采集线程与磁盘强耦合：E: SMR 机械盘把一条日志写冻
///   350~425ms 时全局 WriteGate 被持住，采集/截图/循环线程的下一条日志排队等锁 → 整拍冻住
///   （实测 1.1~1.25s 整进程停顿洞的直接通道）。磁盘抖动现在只延迟写线程自己，采集周期不受影响。
///   代价：进程被强杀时队尾若干行可能丢——优雅退出（窗口关闭→ProcessExit）走 FlushSync 收尾兜底。
/// </summary>
public static class AppLog
{
    private static readonly Lazy<string> LogDirLazy = new(ResolveLogDir);

    private static readonly Lazy<string> LogFileLazy = new(
        () => Path.Combine(LogDir, DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log"));

    // 写入串行门闩：只剩写线程自己与 FlushSync 之后的兜底写用（AppendAllText 以 FileShare.Read
    // 打开，并发写同一路径会 sharing violation；单写线程串行化后降级目标才是确定的）。
    private static readonly object WriteGate = new();

    /// <summary>待写队列（Write 入队，写线程独占消费——顺序即入队顺序，文件行序不乱）。</summary>
    private static readonly ConcurrentQueue<string> Pending = new();
    /// <summary>队列上限：磁盘长期卡死时丢最旧保最新，防内存无界。</summary>
    private const int PendingCap = 10000;
    private static readonly SemaphoreSlim Signal = new(0, int.MaxValue);
    /// <summary>写线程空闲事件：每轮清完队列置位——FlushSync 的"收尾完成"判据
    /// （队列空≠最后一行已落盘：行可能刚被取走还没写完，必须由写线程亲口确认）。</summary>
    private static readonly ManualResetEventSlim DrainDone = new(false);

    public static string LogDir => LogDirLazy.Value;

    /// <summary>本次运行的日志文件路径（启动时刻命名，每次启动新建一份）。</summary>
    public static string LogFilePath => LogFileLazy.Value;

    /// <summary>内存订阅点：每条日志（写文件失败也投递）发给进程内订阅者——录制回放页的实时日志栏用。
    /// 在写日志的线程上触发（回放 STA/后台线程都会来），订阅方自行调度回 UI 线程；
    /// 订阅方异常静默吞掉（日志栏故障不能反过来拖垮采集）。</summary>
    public static event Action<string>? EntryWritten;

    static AppLog()
    {
        // 优雅退出兜底：窗口关闭触发 ProcessExit → 收尾把队尾冲进文件（强杀场景不保证，如实接受）
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushSync(2000);
    }

    /// <summary>
    /// 写一行日志（tag 如 UI / TASK-任务名 / SYNC-组号）；任何失败静默（不影响采集）。
    /// 调用方成本=一行字符串拼接 + 入队（微秒级），磁盘时序问题全部由写线程承担。
    /// 日志文件被删除/被占用时的降级逻辑（备用文件 _1.log 起）在写线程的 WriteToDisk 里，语义不变。
    /// </summary>
    public static void Write(string tag, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{tag}] {message}{Environment.NewLine}";
        try { EntryWritten?.Invoke(line); } catch { } // 订阅方异常不影响落盘
        if (Pending.Count >= PendingCap) Pending.TryDequeue(out _); // 丢最旧保最新
        Pending.Enqueue(line);
        try { Signal.Release(); } catch { /* 计数溢出即丢弃唤醒，写线程自轮询兜底 */ }
    }

    /// <summary>收尾冲刷：唤醒写线程并等它亲口确认队列清空（空闲事件）。进程退出前调用。</summary>
    public static void FlushSync(int maxWaitMs = 2000)
    {
        DrainDone.Reset();
        try { Signal.Release(); } catch { }
        DrainDone.Wait(Math.Max(0, maxWaitMs)); // 写线程清完队列置位；磁盘卡死时按超时放弃（尽力而为）
    }

    private static readonly Thread Writer = StartWriter();

    private static Thread StartWriter()
    {
        var t = new Thread(WriterLoop) { IsBackground = true, Name = "AppLog:Writer" };
        t.Start();
        return t;
    }

    private static void WriterLoop()
    {
        while (true)
        {
            try { Signal.Wait(); } catch { /* 句柄释放等异常：下一轮自旋兜底 */ }
            while (Pending.TryDequeue(out var line))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                WriteToDisk(line);
                Probe(sw.ElapsedMilliseconds);
            }
            DrainDone.Set(); // 清完一轮：收尾冲刷的判据（空闲事件，不是队列计数）
        }
    }

    /// <summary>单行落盘（仅写线程调用）。主文件 → 短重试（delete-pending 毫秒窗口）→ 备用文件 _1.._9，语义与旧同步版一致。</summary>
    private static void WriteToDisk(string line)
    {
        lock (WriteGate)
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                try { File.AppendAllText(LogFilePath, line); return; }
                catch
                {
                    // 主文件刚被删除且并发写入句柄尚未释放（delete-pending，毫秒级窗口）时，
                    // 立即降级会把本行误写进备用文件——先短重试主文件，仍不可写再降级。
                    for (int r = 0; r < 3; r++)
                    {
                        Thread.Sleep(5);
                        try { File.AppendAllText(LogFilePath, line); return; }
                        catch { }
                    }
                }
                var baseName = Path.GetFileNameWithoutExtension(LogFilePath);
                for (int i = 1; i <= 9; i++)
                {
                    try { File.AppendAllText(Path.Combine(LogDir, $"{baseName}_{i}.log"), line); return; }
                    catch { }
                }
            }
            catch { }
        }
    }

    // 3号埋伏：每行写盘耗时入埋点段，尖峰即时行。★ 语义变化（2026-12-23 后台化）：
    // 现在测的是写线程上纯粹的磁盘耗时（不再含全局锁等待——同步版秒表起点在 lock 前，
    // 测到的是"锁等待+写盘"，磁盘抖动时会把别的线程的等待也算进来）。
    // 线程静态护栏：ProfileProbe 尖峰即时行也走 AppLog.Write——不拦会无限递归。
    [ThreadStatic] private static bool _tlInProbe;
    private static void Probe(long ms)
    {
        if (_tlInProbe) return;
        _tlInProbe = true;
        try { Uia.ProfileProbe.Add("日志.写盘", ms); }
        finally { _tlInProbe = false; }
    }

    private static string ResolveLogDir()
    {
        try
        {
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent!)
            {
                if (File.Exists(Path.Combine(dir.FullName, "UiTreeMonitor.sln")))
                    return Path.Combine(dir.FullName, "logs");
            }
        }
        catch { /* 解析异常退回 exe 目录 */ }
        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
    }
}
