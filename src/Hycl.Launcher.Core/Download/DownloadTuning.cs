using Hycl.Launcher.Core.Config;

namespace Hycl.Launcher.Core.Download;

/// <summary>
/// 单次下载的调优参数（参考 PCL-CE NetFacade 的 NetTaskSingleFileConnectionLimit /
/// NetTaskSpeedLimit 与 HMCL FileDownloadTask 的候选地址策略）。
/// 全部从配置实时读取：设置页改完立刻对下一次下载生效，不需要重启启动器。
/// </summary>
public sealed record DownloadTuning(
    int RetryCount,
    int ConnectionsPerFile,
    bool AutoSwitchSlowSource,
    long SlowSpeedBytesPerSecond,
    TimeSpan SlowWindow)
{
    /// <summary>单文件连接数上限（对应 PCL-CE NetTaskSingleFileConnectionLimitMax = 8）。</summary>
    public const int ConnectionsPerFileMax = 16;

    /// <summary>慢速判定最短窗口：低于它无法区分「抖动」和「真的慢」。</summary>
    public static readonly TimeSpan SlowWindowMin = TimeSpan.FromSeconds(3);

    public static DownloadTuning Default { get; } = new(
        3,
        8,
        true,
        64 * 1024,
        TimeSpan.FromSeconds(10));

    public static DownloadTuning FromConfig(LauncherConfig config) => new(
        Math.Clamp(config.RetryCount, 0, 10),
        Math.Clamp(config.SingleFileConnections, 1, ConnectionsPerFileMax),
        config.AutoSwitchSlowSource,
        Math.Clamp(config.SlowSpeedLimitKb, 1, 4096) * 1024L,
        TimeSpan.FromSeconds(Math.Clamp(config.SlowSpeedSeconds, 3, 120)));

    /// <summary>
    /// 实际生效的慢速判定阈值（字节/秒）：关掉「自动换源」时为 0，
    /// 即看门狗永不判定——此时没有别的源可换，判慢只会白白中断原本能下完的连接。
    /// </summary>
    public long SlowSpeedMinBytesPerSecond => AutoSwitchSlowSource ? SlowSpeedBytesPerSecond : 0;

    /// <summary>是否启用「速度过慢自动换源」：关掉开关或只有单一源时都无从换起。</summary>
    public bool CanSwitchSlowSource(int candidateCount) => AutoSwitchSlowSource && candidateCount > 1;
}

/// <summary>
/// 下载速度看门狗（参考 PCL-CE AdaptiveRangeDownloader 的 SlowCheckSeconds /
/// SlowSpeedBytesPerSecond）：按固定窗口计算平均速度，低于阈值即判定为「该源不可用」，
/// 由下载器换源重下。窗口内完全没有数据（速度 ≈ 0）同样会被判定——这就是「无速度」分支。
/// </summary>
internal sealed class SpeedWatchdog
{
    private readonly long _minBytesPerSecond;
    private readonly TimeSpan _window;
    private readonly object _gate = new();
    private long _windowBytes;
    private long _windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
    private double _lastSpeed;
    private bool _tripped;

    public SpeedWatchdog(long minBytesPerSecond, TimeSpan window)
    {
        _minBytesPerSecond = minBytesPerSecond;
        _window = window <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : window;
    }

    /// <summary>最近一个完整窗口的平均速度（字节/秒），供进度文本展示。</summary>
    public double BytesPerSecond
    {
        get
        {
            lock (_gate)
            {
                return _lastSpeed;
            }
        }
    }

    /// <summary>累计收到的字节（worker 线程调用，无锁开销可接受：一次只加一个 long）。</summary>
    public void Report(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        Interlocked.Add(ref _windowBytes, bytes);
    }

    /// <summary>
    /// 窗口结束时判断是否需要换源；判定为慢返回 true 且只返回一次（避免重复触发）。
    /// 速度恢复到阈值以上时窗口重新计时，偶发抖动不会误判。
    /// </summary>
    public bool ShouldSwitch()
    {
        if (_minBytesPerSecond <= 0)
        {
            return false;
        }

        long bytes;
        double elapsed;
        lock (_gate)
        {
            if (_tripped)
            {
                return false;
            }

            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            elapsed = (now - _windowStart) / (double)System.Diagnostics.Stopwatch.Frequency;
            if (elapsed < _window.TotalSeconds)
            {
                return false;
            }

            bytes = Interlocked.Read(ref _windowBytes);
            _windowBytes = 0;
            _windowStart = now;
            _lastSpeed = bytes / elapsed;
        }

        if (_lastSpeed >= _minBytesPerSecond)
        {
            return false;
        }

        lock (_gate)
        {
            if (_tripped)
            {
                return false;
            }

            _tripped = true;
            return true;
        }
    }
}

/// <summary>
/// 「该下载源速度过慢/无速度」：与普通 IO 失败区分开——调用方据此直接换源，
/// 而不是把整轮重试次数耗在同一个慢源上。
/// </summary>
public sealed class SlowSourceException(string url, double bytesPerSecond)
    : IOException($"下载源速度过慢（{FormatSpeed(bytesPerSecond)}）：{url}")
{
    public string Url { get; } = url;

    public double BytesPerSecond { get; } = bytesPerSecond;

    internal static string FormatSpeed(double bytesPerSecond)
        => bytesPerSecond >= 1024 * 1024
            ? $"{bytesPerSecond / 1024d / 1024d:0.##} MB/s"
            : $"{Math.Max(0, bytesPerSecond / 1024d):0.#} KB/s";
}
