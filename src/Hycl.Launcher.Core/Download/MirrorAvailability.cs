using System.Collections.Concurrent;

namespace Hycl.Launcher.Core.Download;

/// <summary>
/// 镜像源可用性登记表：只把**实测能用**的镜像留在候选列表里。
///
/// 为什么需要它：社区里流传的镜像（MCLot、MCBBS 下载站、各种 Steam++ 反代等）失效得非常快，
/// 直接把它们写进候选列表的代价是——下载时先连一个死域名、等 DNS/连接超时，
/// 白白拖慢每一次下载。因此这里采取「先探测、再采用」：
/// <list type="number">
/// <item>镜像首次被用到时，用一个极小的轻量请求探测可达性（有超时上限）；</item>
/// <item>可达 → 记为可用，进入候选列表，并在 <see cref="SuccessTtl"/> 内不再重复探测；</item>
/// <item>不可达 → 记为不可用，在 <see cref="FailureTtl"/> 内直接跳过（短期内有失败缓存，
///       也不会被反复探测拖慢）；</item>
/// <item>下载过程中真的从这个镜像拿到数据/失败时，会回调 <see cref="Notify"/> 修正状态。</item>
/// </list>
/// 探测结果全部为进程内缓存，不落盘：换网络环境（比如切到手机热点）重启启动器即可重测。
/// </summary>
public static class MirrorAvailability
{
    private sealed record Entry(bool Available, DateTimeOffset CheckedAt, double LatencyMilliseconds);

    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>探测结果的有效期：可用状态保持久一些，避免频繁探测。</summary>
    public static TimeSpan SuccessTtl { get; set; } = TimeSpan.FromHours(6);

    /// <summary>不可用状态的缓存时长：短一些，网络恢复后很快能重新用上。</summary>
    public static TimeSpan FailureTtl { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>探测超时：超时即判不可用，绝不为了探测把下载卡住。</summary>
    public static TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>该镜像当前是否可用（未探测过返回 null，由调用方决定是否探测）。</summary>
    public static bool? Query(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || !Cache.TryGetValue(host, out var entry))
        {
            return null;
        }

        var ttl = entry.Available ? SuccessTtl : FailureTtl;
        return DateTimeOffset.UtcNow - entry.CheckedAt <= ttl ? entry.Available : null;
    }

    /// <summary>记录一次实测结果（探测结果或下载过程中的真实成功/失败）。</summary>
    public static void Notify(string host, bool available, double latencyMilliseconds = 0)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        Cache[host] = new Entry(available, DateTimeOffset.UtcNow, latencyMilliseconds);
    }

    /// <summary>已知可用的镜像延迟（毫秒）；未知返回 <see cref="double.MaxValue"/>。</summary>
    public static double LatencyOf(string host)
        => Cache.TryGetValue(host, out var entry) && entry.Available
            ? entry.LatencyMilliseconds
            : double.MaxValue;

    /// <summary>清空登记（设置页「重新检测镜像」与测试用）。</summary>
    public static void Reset() => Cache.Clear();
}
