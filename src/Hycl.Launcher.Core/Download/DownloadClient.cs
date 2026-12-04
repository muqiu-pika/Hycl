using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Hycl.Launcher.Core.Services;

namespace Hycl.Launcher.Core.Download;

/// <summary>
/// HTTP 下载封装：多源 URL 按序尝试、并发安全、HTTP Range 断点续传（.hycl-dl 临时文件）、
/// 重试与 SHA-1 校验。URL 列表顺序由 <see cref="DownloadSources"/> 按下载源策略生成。
/// </summary>
public sealed class DownloadClient : IDisposable
{
    /// <summary>断点续传临时文件后缀（参考 HMCL 的 .part 方案）。</summary>
    public const string TempSuffix = ".hycl-dl";

    private readonly HttpClient _httpClient;
    private readonly LauncherLogger _logger;
    private bool _disposed;

    /// <summary>下载调优参数（连接数/慢速换源/阈值）：由 <see cref="DownloadTuning"/> 提供，可随时更新。</summary>
    private volatile DownloadTuning _tuning = DownloadTuning.Default;

    public DownloadClient(LauncherLogger logger, int retryCount = 3)
    {
        _logger = logger;
        RetryCount = Math.Clamp(retryCount, 0, 10);
        _tuning = _tuning with { RetryCount = RetryCount };
        _httpClient = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // 单文件最多 16 连接（DownloadTuning.ConnectionsPerFileMax），并发的多文件任务会再叠加
            MaxConnectionsPerServer = 256
        })
        {
            // 头部超时单独控制；流式读取用每次读取超时，避免大文件被整体超时掐断
            Timeout = Timeout.InfiniteTimeSpan,
            // 统一 HTTP/1.1：部分镜像源（如 meta.legacyfabric.net）对 HTTP/2 握手异常
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            DefaultRequestVersion = HttpVersion.Version11
        };
        // Mozilla 前缀：meta.legacyfabric.net 等源会拒绝非浏览器 UA
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) HYCL/1.0 (Hyplay Craft Launcher)");
    }

    public int RetryCount
    {
        get => _tuning.RetryCount;
        set => _tuning = _tuning with { RetryCount = Math.Clamp(value, 0, 10) };
    }

    /// <summary>当前生效的下载调优参数。</summary>
    public DownloadTuning Tuning => _tuning;

    /// <summary>应用新的调优参数（设置页保存后调用，立刻对下一次下载生效）。</summary>
    public void ApplyTuning(DownloadTuning tuning) => _tuning = tuning;

    public async Task<string> GetStringAsync(string url, CancellationToken cancellationToken = default)
        => await GetStringAsync([url], cancellationToken).ConfigureAwait(false);

    /// <summary>单次请求（不重试），用于列表竞速等需要自行控制超时的场景。</summary>
    public async Task<string> GetStringOnceAsync(
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
            .ConfigureAwait(false);
        await ThrowIfForbiddenAsync(response, url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>POST JSON 并返回文本（社区资源的 CurseForge 批量文件接口需要）。</summary>
    public async Task<string> PostJsonOnceAsync(
        string url,
        string jsonBody,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json")
        };
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
            .ConfigureAwait(false);
        await ThrowIfForbiddenAsync(response, url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 403 分类：空响应体 = 密钥无效（不可重试），非空响应体 = 边缘节点临时拒绝（可退避重试）。
    /// 必须在 EnsureSuccessStatusCode 之前调用，否则拿不到响应体长度。
    /// </summary>
    private static async Task ThrowIfForbiddenAsync(
        HttpResponseMessage response,
        string url,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.Forbidden)
        {
            return;
        }

        var bodyLength = 0;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            bodyLength = body.Length;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            bodyLength = -1;
        }

        throw new ForbiddenResponseException(url, bodyLength);
    }

    /// <summary>按顺序尝试多个 URL 获取文本（整体超时 90 秒，防止响应体停摆挂起）。</summary>
    public async Task<string> GetStringAsync(IReadOnlyList<string> urls, CancellationToken cancellationToken = default)
    {
        Exception? lastError = null;
        var retryCount = Math.Clamp(RetryCount, 0, 10);
        for (var attempt = 0; attempt <= retryCount; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var url in DedupeUrls(urls))
            {
                try
                {
                    using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    overall.CancelAfter(TimeSpan.FromSeconds(90));
                    using var response = await SendWithRedirectAsync(url, overall.Token).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync(overall.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                {
                    lastError = ex;
                }
            }

            await DelayBeforeRetryAsync(attempt, retryCount, cancellationToken).ConfigureAwait(false);
        }

        throw new DownloadException(
            $"请求失败：{urls.FirstOrDefault()}（{DescribeLastError(lastError)}）",
            lastError);
    }

    public async Task<T> GetJsonAsync<T>(string url, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
        => await GetJsonAsync([url], typeInfo, cancellationToken).ConfigureAwait(false);

    /// <summary>单次请求并解析 JSON（不重试、单源超时），用于镜像/官方串行竞速的加载器列表。</summary>
    public async Task<T> GetJsonOnceAsync<T>(
        string url,
        JsonTypeInfo<T> typeInfo,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var json = await GetStringOnceAsync(url, timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            var value = JsonSerializer.Deserialize(json, typeInfo);
            if (value is null)
            {
                throw new DownloadException($"接口返回空内容：{url}");
            }

            return value;
        }
        catch (JsonException ex)
        {
            throw new DownloadException($"解析接口数据失败：{url}", ex);
        }
    }

    public async Task<T> GetJsonAsync<T>(IReadOnlyList<string> urls, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        var json = await GetStringAsync(urls, cancellationToken).ConfigureAwait(false);
        try
        {
            var value = JsonSerializer.Deserialize(json, typeInfo);
            if (value is null)
            {
                throw new DownloadException($"接口返回空内容：{urls.FirstOrDefault()}");
            }

            return value;
        }
        catch (JsonException ex)
        {
            throw new DownloadException($"解析接口数据失败：{urls.FirstOrDefault()}", ex);
        }
    }

    /// <summary>
    /// 下载文件；若目标已存在且大小匹配则跳过。返回是否真正下载。
    /// 多个 URL 按优先级依次尝试；网络中断或用户取消后保留 .hycl-dl 临时文件，
    /// 短时间内再次下载同一目标时从断点续传（Range 请求 + 结尾哈希校验兜底）。
    /// </summary>
    public async Task<bool> DownloadFileAsync(
        string url,
        string destinationPath,
        long? expectedSize = null,
        string? expectedSha1 = null,
        IProgress<DownloadByteProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => await DownloadFileAsync([url], destinationPath, expectedSize, expectedSha1, progress, cancellationToken)
            .ConfigureAwait(false);

    public async Task<bool> DownloadFileAsync(
        IReadOnlyList<string> urls,
        string destinationPath,
        long? expectedSize = null,
        string? expectedSha1 = null,
        IProgress<DownloadByteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (File.Exists(destinationPath))
        {
            var length = new FileInfo(destinationPath).Length;
            if (expectedSize is null || length == expectedSize)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedSha1) && ValidateHash(destinationPath, expectedSha1))
            {
                return false;
            }
        }

        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var candidateUrls = DedupeUrls(urls);
        var tempFile = destinationPath + TempSuffix;
        var tuning = _tuning;
        Exception? lastError = null;
        var slowSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retryCount = Math.Clamp(tuning.RetryCount, 0, 10);
        try
        {
            for (var attempt = 0; attempt <= retryCount; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resumeFrom = GetResumeLength(tempFile);

                // 大文件且没有断点数据：先尝试多线程分段下载（多连接并行，参考 PCL-CE
                // AdaptiveRangeDownloader / HMCL 的大文件策略），每段都带速度看门狗
                if (resumeFrom == 0 && expectedSize is >= SegmentedThreshold)
                {
                    var segmented = await TryDownloadSegmentedAsync(
                            candidateUrls,
                            tempFile,
                            expectedSize.Value,
                            expectedSha1,
                            progress,
                            tuning,
                            slowSources,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (segmented)
                    {
                        File.Move(tempFile, destinationPath, true);
                        return true;
                    }
                }

                foreach (var url in candidateUrls)
                {
                    // 上一次尝试可能在流中断前已把数据追加进临时文件（超过 resumeFrom）：
                    // 先截断回当前续传偏移，否则 Range 续传 + Append 会拼出带空洞的坏文件
                    TruncateTo(tempFile, resumeFrom);
                    try
                    {
                        var state = new ResumeState(resumeFrom);
                        var completed = await DownloadWithResumeAsync(
                                url,
                                tempFile,
                                state,
                                expectedSize,
                                expectedSha1,
                                progress,
                                tuning,
                                cancellationToken)
                            .ConfigureAwait(false);
                        resumeFrom = state.Offset;
                        if (completed)
                        {
                            // 成功取到数据：登记该镜像可用，后续优先使用（也修正此前的误判）
                            if (DownloadSources.IsMirrorHost(url))
                            {
                                MirrorAvailability.Notify(DownloadSources.HostOf(url), available: true);
                            }

                            File.Move(tempFile, destinationPath, true);
                            return true;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (SlowSourceException slow)
                    {
                        // 速度过慢/无速度：不占用重试次数，直接换下一个源重下
                        slowSources.Add(slow.Url);
                        lastError = slow;
                        _logger.Warn($"[换源] {slow.Message}；已记录为慢速源，改用下一个候选地址");
                    }
                    catch (ValidationFailure)
                    {
                        // 校验失败时丢弃临时文件重新下载（续传坏数据没有意义）
                        TryDelete(tempFile);
                        resumeFrom = 0;
                        lastError = new IOException($"校验失败：{url}");
                        _logger.Warn(lastError.Message);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
                    {
                        lastError = ex;
                        // 镜像主机连不上/超时：登记为不可用，后续候选展开会跳过它，
                        // 避免每次下载都先在一个死域名上等一次超时（官方源不参与该登记）
                        if (DownloadSources.IsMirrorHost(url))
                        {
                            MirrorAvailability.Notify(DownloadSources.HostOf(url), available: false);
                        }

                        _logger.Warn($"下载失败（第 {attempt + 1} 次）：{url} · {ex.Message}");
                    }
                }

                await DelayBeforeRetryAsync(attempt, retryCount, cancellationToken).ConfigureAwait(false);

                // 自动换源：慢速源排到队尾，其余保持原有优先级顺序
                candidateUrls = ReorderBySlowSources(candidateUrls, slowSources);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 用户取消：保留 .hycl-dl 断点临时文件，短时间内再次下载直接续传（Range 续传 +
            // 结尾哈希校验兜底）。残件由「下载开始时按目标清理」与调用方的过期清理兜底。
            throw;
        }

        throw new DownloadException(
            $"下载失败：{candidateUrls.FirstOrDefault()}（{DescribeLastError(lastError)}）",
            lastError);
    }

    /// <summary>把续传临时文件截断到指定长度（更长说明上次中断前多写了数据）。</summary>
    private static void TruncateTo(string tempFile, long length)
    {
        try
        {
            if (length >= 0 && File.Exists(tempFile) && new FileInfo(tempFile).Length > length)
            {
                using var stream = new FileStream(tempFile, FileMode.Open, FileAccess.Write, FileShare.None);
                stream.SetLength(length);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 截断失败不致命：下一个 URL 会以 416/大小校验兜底
        }
    }

    private static string DescribeLastError(Exception? lastError)
        => lastError is null
            ? "无可用下载源"
            : lastError.GetType() == typeof(IOException) || lastError.GetType() == typeof(UnauthorizedAccessException)
                ? lastError.Message
                : $"{lastError.GetType().Name}: {lastError.Message}";

    /// <summary>断点续传状态（async 方法无法使用 ref 参数，用可变对象承载）。</summary>
    private sealed class ResumeState(long offset)
    {
        public long Offset { get; set; } = offset;
    }

    // ---------- 多线程分段下载（大文件；参考 PCL-CE AdaptiveRangeDownloader / HMCL） ----------

    /// <summary>分段下载阈值：≥ 8MB 且已知大小才启用多连接（小文件建连开销反而更慢）。</summary>
    private const long SegmentedThreshold = 8 * 1024 * 1024;

    /// <summary>单段最小字节数：段太小会把建连开销摊到收益之上。</summary>
    private const long SegmentMinSize = 1 * 1024 * 1024;

    /// <summary>分段数上限（对应 PCL-CE MaxSegmentCount 的保守取值；连接数由设置决定）。</summary>
    private const int SegmentMaxCount = 64;

    /// <summary>单段读取超时：这么久一个字节都没读到时判定该段假死，重连或换源。</summary>
    private static readonly TimeSpan SegmentReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>单段重试次数（对应 PCL-CE MaxSegmentRetries = 2）。</summary>
    private const int SegmentMaxRetries = 2;

    /// <summary>
    /// 对支持 Range 的大文件做多连接并行下载：按候选源顺序找第一个支持分段的服务器，
    /// 把文件切成若干段并发写独立临时文件，全部完成后拼接并整体校验。
    ///
    /// 慢速处理（参考 PCL-CE）：整个文件共享一个速度看门狗，窗口内均速低于阈值或完全没数据时，
    /// 通过 <paramref name="slowSources"/> 记下该源并放弃本轮，由调用方换下一个候选源重下。
    /// 返回 true 表示已写好 tempFile 且校验通过。
    /// </summary>
    private async Task<bool> TryDownloadSegmentedAsync(
        IReadOnlyList<string> urls,
        string tempFile,
        long expectedSize,
        string? expectedSha1,
        IProgress<DownloadByteProgress>? progress,
        DownloadTuning tuning,
        HashSet<string> slowSources,
        CancellationToken cancellationToken)
    {
        foreach (var url in urls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long total;
            try
            {
                var probe = await ProbeRangeSupportAsync(url, cancellationToken).ConfigureAwait(false);
                if (probe is null)
                {
                    _logger.Info($"[多线程] 服务器不支持分段，跳过：{url}");
                    continue;
                }

                total = probe.Value;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                _logger.Warn($"[多线程] 探测分段支持失败：{url} · {ex.Message}");
                continue;
            }

            if (total != expectedSize)
            {
                _logger.Warn($"[多线程] 分段长度与预期不符（{total} ≠ {expectedSize}），跳过：{url}");
                continue;
            }

            try
            {
                await DownloadSegmentedAsync(url, tempFile, total, expectedSha1, progress, tuning, cancellationToken)
                    .ConfigureAwait(false);
                if (DownloadSources.IsMirrorHost(url))
                {
                    MirrorAvailability.Notify(DownloadSources.HostOf(url), available: true);
                }

                _logger.Info($"[多线程] 分段下载完成：{url}（{total / 1024.0 / 1024.0:0.#} MB）");
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CleanupSegments(tempFile);
                throw;
            }
            catch (SlowSourceException slow)
            {
                CleanupSegments(tempFile);
                slowSources.Add(slow.Url);
                _logger.Warn($"[换源] {slow.Message}；改用下一个候选地址重下");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
            {
                _logger.Warn($"[多线程] 分段下载失败，回退单流续传：{url} · {ex.Message}");
                CleanupSegments(tempFile);
            }
        }

        return false;
    }

    /// <summary>探测服务器是否支持 Range：GET bytes=0-0 期望 206；返回文件总长度，不支持返回 null。</summary>
    private async Task<long?> ProbeRangeSupportAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await GetResponseAsync(request, cancellationToken, 20).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return null;
        }

        // Content-Range: bytes 0-0/123456789
        var contentRange = response.Content.Headers.ContentRange;
        return contentRange?.Length is { } length && length > 0 ? length : response.Content.Headers.ContentLength;
    }

    /// <summary>
    /// 多连接并行分段下载（参考 PCL-CE AdaptiveRangeDownloader 的段队列 + HMCL 的候选源重试）：
    /// 按连接数并发拉取独立分段，任一连接假死/读超时只重连该段；
    /// 整个文件共享一个速度看门狗，均速过低时抛 <see cref="SlowSourceException"/> 由上层换源。
    /// </summary>
    private async Task DownloadSegmentedAsync(
        string url,
        string tempFile,
        long total,
        string? expectedSha1,
        IProgress<DownloadByteProgress>? progress,
        DownloadTuning tuning,
        CancellationToken cancellationToken)
    {
        var segmentCount = (int)Math.Clamp(total / SegmentMinSize, 2, SegmentMaxCount);
        var segmentLength = (total + segmentCount - 1) / segmentCount;
        var boundaries = new (long Start, long End)[segmentCount];
        for (var index = 0; index < segmentCount; index++)
        {
            var start = index * segmentLength;
            var end = Math.Min(total - 1, start + segmentLength - 1);
            boundaries[index] = (start, end);
        }

        var received = 0L;
        var progressGate = new object();
        void ReportSegment(int read)
        {
            long snapshot;
            lock (progressGate)
            {
                received += read;
                snapshot = received;
            }

            progress?.Report(new DownloadByteProgress(snapshot, total));
        }

        // 速度看门狗：没数据（≈0）或均速低于阈值 → 判定该源不可用，终止本轮并交由上层换源
        var watchdog = new SpeedWatchdog(tuning.SlowSpeedMinBytesPerSecond, tuning.SlowWindow);
        using var slowCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var watchdogTimer = new Timer(
            _ =>
            {
                try
                {
                    if (watchdog.ShouldSwitch())
                    {
                        slowCts.Cancel();
                    }
                }
                catch (ObjectDisposedException)
                {
                    // 下载已结束，看门狗已释放
                }
            },
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        var queue = new ConcurrentQueue<int>(Enumerable.Range(0, segmentCount));
        var workerCount = Math.Clamp(tuning.ConnectionsPerFile, 1, Math.Min(segmentCount, DownloadTuning.ConnectionsPerFileMax));
        var workers = Enumerable.Range(0, workerCount).Select(async _ =>
        {
            // 每轮一个分段：段失败只重连该段，不影响其它连接
            while (!slowCts.IsCancellationRequested && queue.TryDequeue(out var index))
            {
                await DownloadSegmentAsync(url, tempFile, index, boundaries[index], watchdog, ReportSegment, slowCts.Token, cancellationToken)
                    .ConfigureAwait(false);
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (slowCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // 看门狗判定慢速：抛出可换源的异常，由调用方换下一个候选地址
            throw new SlowSourceException(url, watchdog.BytesPerSecond);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (queue.Count > 0)
        {
            throw new IOException($"分段未全部完成（剩余 {queue.Count} 段）：{url}");
        }

        // 全部分段完成：拼接成最终临时文件
        await using (var target = new FileStream(
                         tempFile,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         81920,
                         true))
        {
            for (var index = 0; index < segmentCount; index++)
            {
                var segmentFile = tempFile + $".seg{index}";
                await using (var source = new FileStream(segmentFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                {
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        CleanupSegments(tempFile);

        if (new FileInfo(tempFile).Length != total)
        {
            throw new IOException($"拼接后长度不符（期望 {total}）");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha1) && !ValidateHash(tempFile, expectedSha1))
        {
            throw new IOException("拼接后校验失败");
        }
    }

    /// <summary>
    /// 拉取单个分段：失败/读超时按 <see cref="SegmentMaxRetries"/> 重连同一段；
    /// 每次成功读取都回报给速度看门狗。
    /// </summary>
    private async Task DownloadSegmentAsync(
        string url,
        string tempFile,
        int index,
        (long Start, long End) range,
        SpeedWatchdog watchdog,
        Action<int> reportSegment,
        CancellationToken slowToken,
        CancellationToken cancellationToken)
    {
        var (start, end) = range;
        var segmentFile = tempFile + $".seg{index}";
        var expectedSegmentLength = end - start + 1;
        var retry = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (slowToken.IsCancellationRequested)
            {
                return;
            }

            TryDelete(segmentFile);
            try
            {
                var downloaded = 0L;
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(start, end);
                using var response = await GetResponseAsync(request, cancellationToken, 45).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new IOException($"服务器未返回分段内容（{(int)response.StatusCode}）");
                }

                await using (var source = await response.Content
                                 .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var target = new FileStream(
                                 segmentFile,
                                 FileMode.Create,
                                 FileAccess.Write,
                                 FileShare.None,
                                 81920,
                                 true))
                {
                    var buffer = new byte[131072];
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, slowToken);
                    while (true)
                    {
                        int read;
                        readTimeout.CancelAfter(SegmentReadTimeout);
                        try
                        {
                            read = await source.ReadAsync(buffer, readTimeout.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (slowToken.IsCancellationRequested
                                                                 && !cancellationToken.IsCancellationRequested)
                        {
                            // 慢速换源：直接放弃该段，不再重试
                            return;
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // 段内读超时（假死连接）：重连同一段
                            throw new IOException($"分段读取超时（seg{index}）");
                        }
                        finally
                        {
                            readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                        }

                        if (read <= 0)
                        {
                            break;
                        }

                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        downloaded += read;
                        watchdog.Report(read);
                        reportSegment(read);
                    }
                }

                if (downloaded != expectedSegmentLength)
                {
                    throw new IOException($"分段长度不符（seg{index} 期望 {expectedSegmentLength}，实际 {downloaded}）");
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                if (slowToken.IsCancellationRequested)
                {
                    return;
                }

                if (++retry > SegmentMaxRetries)
                {
                    throw;
                }

                _logger.Warn($"[多线程] 分段 seg{index} 第 {retry} 次重试：{ex.Message}");
                await DelayBeforeRetryAsync(retry, SegmentMaxRetries, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void CleanupSegments(string tempFile)
    {
        for (var index = 0; index < SegmentMaxCount; index++)
        {
            TryDelete(tempFile + $".seg{index}");
        }
    }

    /// <summary>单次下载；返回 true 表示完成并校验通过，false 表示应换下一个 URL。</summary>
    private async Task<bool> DownloadWithResumeAsync(
        string url,
        string tempFile,
        ResumeState state,
        long? expectedSize,
        string? expectedSha1,
        IProgress<DownloadByteProgress>? progress,
        DownloadTuning tuning,
        CancellationToken cancellationToken)
    {
        var resumeFrom = state.Offset;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (resumeFrom > 0)
        {
            request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
        }

        using var response = await GetResponseAsync(request, cancellationToken, 45).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // 临时文件已超出真实大小：丢弃重下
            TryDelete(tempFile);
            state.Offset = 0;
            return false;
        }

        response.EnsureSuccessStatusCode();
        var appending = response.StatusCode == HttpStatusCode.PartialContent && resumeFrom > 0;
        if (!appending)
        {
            state.Offset = 0;
        }

        var total = expectedSize
                    ?? (response.Content.Headers.ContentLength is { } contentLength
                        ? contentLength + (appending ? resumeFrom : 0)
                        : 0);
        // 服务器不支持 Range 时返回 200 全量：文件已用 FileMode.Create 截断重写，必须从 0 计数
        var received = appending ? resumeFrom : 0;

        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var target = new FileStream(
                         tempFile,
                         appending ? FileMode.Append : FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         81920,
                         true))
        {
            var buffer = new byte[81920];
            using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var readLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readTimeout.Token);

            // 速度看门狗：均速低于阈值（含完全没数据）时判定该源不可用，抛慢速异常交由上层换源
            var watchdog = new SpeedWatchdog(tuning.SlowSpeedMinBytesPerSecond, tuning.SlowWindow);
            using var slowGate = new CancellationTokenSource();
            using var watchdogTimer = new Timer(
                _ =>
                {
                    try
                    {
                        if (watchdog.ShouldSwitch())
                        {
                            slowGate.Cancel();
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // 下载已结束
                    }
                },
                null,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1));

            using var readGate = CancellationTokenSource.CreateLinkedTokenSource(readLinked.Token, slowGate.Token);
            while (true)
            {
                int read;
                try
                {
                    read = await source.ReadAsync(buffer, readGate.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (slowGate.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // 慢速换源：保留已写数据作为续传起点，由上层换下一个候选地址继续
                    state.Offset = received;
                    throw new SlowSourceException(url, watchdog.BytesPerSecond);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // 60 秒没有读到任何数据：视为连接假死，交给上层换源/重试
                    state.Offset = received;
                    throw new IOException($"读取超时：{url}");
                }

                if (read <= 0)
                {
                    break;
                }

                readTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                watchdog.Report(read);
                progress?.Report(new DownloadByteProgress(received, total));
            }
        }

        if (expectedSize is not null && received != expectedSize)
        {
            TryDelete(tempFile);
            throw new ValidationFailure($"文件大小不符（期望 {expectedSize}，实际 {received}）：{url}");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha1) && !ValidateHash(tempFile, expectedSha1))
        {
            TryDelete(tempFile);
            throw new ValidationFailure($"文件校验失败：{url}");
        }

        return true;
    }

    /// <summary>按哈希长度自动识别算法校验（32=MD5、40=SHA-1、64=SHA-256；对应 PCL-CE FileChecker）。</summary>
    private static bool ValidateHash(string filePath, string expectedHash)
    {
        using HashAlgorithm? algorithm = expectedHash.Length switch
        {
            32 => MD5.Create(),
            64 => SHA256.Create(),
            _ => null
        };
        using var stream = File.OpenRead(filePath);
        var actual = algorithm is null
            ? Convert.ToHexString(SHA1.HashData(stream))
            : Convert.ToHexString(algorithm.ComputeHash(stream));
        return actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>发送请求；headers 超时后取消（内容流由每次读取超时保护）。</summary>
    private async Task<HttpResponseMessage> GetResponseAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        int headerTimeoutSeconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(headerTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        return await SendWithRedirectAsync(request, linked.Token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// GET 请求并手动跟随重定向。HttpClient 默认拒绝 HTTPS→HTTP 降级跳转
    /// （dl.liteloader.com / 部分 BMCLAPI 路径会 302 到 http://redirector...），这里统一兜底。
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRedirectAsync(string url, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendWithRedirectAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendWithRedirectAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        for (var hops = 0;
             (int)response.StatusCode is 301 or 302 or 307 or 308
             && response.Headers.Location is { } location
             && hops < 5;
             hops++)
        {
            var currentUri = request.RequestUri
                             ?? throw new DownloadException("请求缺少地址");
            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            _logger.Warn($"跟随重定向：{currentUri} → {nextUri}");
            response.Dispose();
            var rangeHeader = request.Headers.Range;
            request.Dispose();
            request = new HttpRequestMessage(HttpMethod.Get, nextUri);
            if (rangeHeader is not null)
            {
                request.Headers.Range = rangeHeader;
            }

            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }

        return response;
    }

    private static long GetResumeLength(string tempFile)
    {
        try
        {
            return File.Exists(tempFile) ? Math.Max(0, new FileInfo(tempFile).Length) : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static IReadOnlyList<string> DedupeUrls(IReadOnlyList<string> urls)
        => urls.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// 按慢速记录重排候选源：没被判慢的保持原有优先级（官方/镜像策略已经排好序），
    /// 被判慢的挪到队尾——下次重试优先换源，同时保留它们作为最后的兜底。
    /// </summary>
    private static IReadOnlyList<string> ReorderBySlowSources(
        IReadOnlyList<string> urls,
        HashSet<string> slowSources)
    {
        if (slowSources.Count == 0 || urls.Count < 2)
        {
            return urls;
        }

        return urls
            .Where(url => !slowSources.Contains(url))
            .Concat(urls.Where(slowSources.Contains))
            .ToList();
    }

    public static string ComputeSha1(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA1.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task DelayBeforeRetryAsync(int attempt, int retryCount, CancellationToken cancellationToken)
    {
        if (attempt >= retryCount)
        {
            return;
        }

        // 随机抖动退避（对齐 PCL-CE FileDownloader）：避免并发任务同步重试打爆同一镜像
        var delay = TimeSpan.FromMilliseconds(Math.Min(4000, Random.Shared.Next(300, 500 + (attempt + 1) * 300)));
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 忽略临时文件清理失败
        }
        catch (UnauthorizedAccessException)
        {
            // 忽略占用导致的清理失败
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
    }

    /// <summary>内容校验失败（大小/哈希），需要丢弃临时文件重下。</summary>
    private sealed class ValidationFailure : Exception
    {
        public ValidationFailure(string message)
            : base(message)
        {
        }
    }
}

public sealed class DownloadException : Exception
{
    public DownloadException(string message)
        : base(message)
    {
    }

    public DownloadException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// HTTP 403 响应（保留响应体长度）：CurseForge 的“密钥无效”返回空体，
/// 边缘节点临时拒绝返回非空体文本，调用方据此区分“直接回退镜像”与“退避重试”。
/// </summary>
public sealed class ForbiddenResponseException(string url, int bodyLength)
    : HttpRequestException($"403（响应体 {bodyLength} 字符）：{url}")
{
    public string Url { get; } = url;

    public int BodyLength { get; } = bodyLength;

    /// <summary>空响应体（或读取失败）判定为密钥无效。</summary>
    public bool IsEmptyBody => BodyLength <= 0;
}
