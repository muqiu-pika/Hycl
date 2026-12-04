using System.Text.Json;
using Hycl.Launcher.Core.Game.Models;
using Hycl.Launcher.Core.Platform;
using Hycl.Launcher.Core.Serialization;
using Hycl.Launcher.Core.Services;

namespace Hycl.Launcher.Core.Game;

/// <summary>合并 inheritsFrom 后的完整版本信息。</summary>
public sealed class ResolvedVersion
{
    public string InstanceId { get; init; } = "";

    public string RootId { get; init; } = "";

    public string VersionDirectory { get; init; } = "";

    public VersionInfo Info { get; init; } = new();

    public string ClientJarPath { get; init; } = "";

    public string NativesDirectory => Path.Combine(VersionDirectory, "natives");

    public bool IsModded => !InstanceId.Equals(RootId, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 版本 JSON 加载与 inheritsFrom 链合并（对应 PCL-CE 的版本继承处理）。
/// </summary>
public sealed class VersionResolver
{
    private readonly LauncherLogger _logger;

    public VersionResolver(LauncherLogger logger)
    {
        _logger = logger;
    }

    public async Task<ResolvedVersion?> ResolveAsync(
        string gameDirectory,
        string instanceId,
        CancellationToken cancellationToken = default)
    {
        var versionsDirectory = Path.Combine(gameDirectory, "versions");
        var chain = new List<VersionInfo>();
        var currentId = instanceId;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var depth = 0; depth < 6 && !string.IsNullOrWhiteSpace(currentId); depth++)
        {
            if (!visited.Add(currentId))
            {
                _logger.Warn($"版本继承出现循环：{instanceId}");
                break;
            }

            var info = await LoadAsync(versionsDirectory, currentId, cancellationToken).ConfigureAwait(false);
            if (info is null)
            {
                return null;
            }

            chain.Add(info);
            currentId = info.InheritsFrom ?? "";
        }

        if (chain.Count == 0)
        {
            return null;
        }

        var merged = Merge(chain, instanceId);
        var rootId = chain[^1].Id;
        var clientJar = Path.Combine(versionsDirectory, rootId, rootId + ".jar");
        if (!File.Exists(clientJar))
        {
            var childJar = Path.Combine(versionsDirectory, instanceId, instanceId + ".jar");
            clientJar = File.Exists(childJar) ? childJar : clientJar;
        }

        return new ResolvedVersion
        {
            InstanceId = instanceId,
            RootId = rootId,
            VersionDirectory = Path.Combine(versionsDirectory, instanceId),
            Info = merged,
            ClientJarPath = clientJar
        };
    }

    public async Task<VersionInfo?> LoadAsync(
        string versionsDirectory,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        var jsonPath = Path.Combine(versionsDirectory, versionId, versionId + ".json");
        if (!File.Exists(jsonPath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(jsonPath, cancellationToken).ConfigureAwait(false);
            var info = JsonSerializer.Deserialize(json, NetJsonContext.Default.VersionInfo);
            if (info is null)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(info.Id))
            {
                info.Id = versionId;
            }

            return info;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.Error($"读取版本 JSON 失败：{jsonPath}", ex);
            return null;
        }
    }

    private static VersionInfo Merge(IReadOnlyList<VersionInfo> chain, string instanceId)
    {
        var merged = new VersionInfo
        {
            Id = instanceId,
            Arguments = new VersionArguments()
        };

        // 父版本先合并，子版本覆盖标量、追加数组
        for (var index = chain.Count - 1; index >= 0; index--)
        {
            var current = chain[index];
            merged.MainClass = current.MainClass ?? merged.MainClass;
            merged.MinecraftArguments = current.MinecraftArguments ?? merged.MinecraftArguments;
            merged.AssetIndex = current.AssetIndex ?? merged.AssetIndex;
            merged.Assets = current.Assets ?? merged.Assets;
            merged.Downloads = current.Downloads ?? merged.Downloads;
            merged.Logging = current.Logging ?? merged.Logging;
            merged.JavaVersion = current.JavaVersion ?? merged.JavaVersion;
            merged.Type = current.Type ?? merged.Type;
            merged.ComplianceLevel = current.ComplianceLevel ?? merged.ComplianceLevel;

            // ReleaseTime 例外：原版层（链尾）的发布时间才是判断语言格式的依据。
            // 加载器层常缺这个字段（Forge 安装器 versionInfo），或带着安装当日的时间
            // （OptiFine 写安装日期），会让「1.1~1.10 用 zh_CN 大写」的版本判定失效。
            // 这里反转优先级：原版层的时间优先，加载器层只兜底。
            if (current.ReleaseTime is not null
                && (merged.ReleaseTime is null || index == chain.Count - 1))
            {
                merged.ReleaseTime = current.ReleaseTime;
            }

            if (current.Arguments is not null)
            {
                merged.Arguments.Game.AddRange(current.Arguments.Game);
                merged.Arguments.Jvm.AddRange(current.Arguments.Jvm);
            }

            merged.Libraries.AddRange(current.Libraries);
        }

        merged.MainClass ??= "net.minecraft.client.main.Main";
        merged.Type ??= "release";

        // ReleaseTime 兜底：合并自包含 JSON（Hycl 自装的 Fabric/Forge 变体）后继承链已断，
        // 若加载器 JSON 没带 releaseTime（Forge 安装器的 versionInfo 通常就没有），
        // 合并结果会缺这个字段——语言修正按发布时间判断 zh_CN/zh_cn 大小写格式，
        // 拿不到时间会按「新版小写」处理，老版本（1.1~1.10）就会被写成会 NPE 崩溃的 zh_cn。
        // 这里从继承链最深处（原版层）重新取一次；原版层也没有时按实例 id 从已知版本表猜。
        if (string.IsNullOrWhiteSpace(merged.ReleaseTime))
        {
            merged.ReleaseTime = chain
                .FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.ReleaseTime))
                ?.ReleaseTime;
        }

        if (string.IsNullOrWhiteSpace(merged.ReleaseTime))
        {
            var guessed = MinecraftVersionGuesser.Normalize(instanceId);
            if (guessed is not null)
            {
                // 按版本号粗猜发布时间：语言处理只需要区分远古版本与新版格式
                var guessedTime = GuessLegacyReleaseTime(guessed);
                if (guessedTime is not null)
                {
                    merged.ReleaseTime = guessedTime.Value.ToString("O");
                }
            }
        }

        // 旧版（≤1.12.2）用 minecraftArguments 字符串，新版用 arguments.game 数组。
        // 一旦继承链里有一层带上了 arguments.game（例如 LiteLoader / OptiFine 追加 --tweakClass），
        // 启动器只会读 arguments.game，父链的 minecraftArguments 会被整体丢掉，
        // 表现为「加载器装好了但游戏起不来（缺 --username/--gameDir 等）」。
        // 这里把旧式参数按顺序前置进 arguments.game，保证两套参数共存。
        if (!string.IsNullOrWhiteSpace(merged.MinecraftArguments) && merged.Arguments.Game.Count > 0)
        {
            var legacy = ArgumentTokenizer.Split(merged.MinecraftArguments)
                .Select(token => new ArgumentEntry { Values = [token] })
                .ToList();
            merged.Arguments.Game.InsertRange(0, legacy);
            merged.MinecraftArguments = null;
        }

        return merged;
    }

    /// <summary>
    /// 从版本号粗猜发布时间：只需要区分「远古版本」（语言码大小写与 1.0 以下 none 的分界），
    /// 不追求精确日期。无法识别时返回 null（按新版格式处理，与旧行为一致）。
    /// </summary>
    private static DateTime? GuessLegacyReleaseTime(string gameVersion)
    {
        // rd- / a1.x / b1.x / c0.x / inf-：Beta 及更早，全部落在「无语言概念」区间（≤ 2011-11-18）
        var id = gameVersion.ToLowerInvariant();
        if (id.StartsWith("rd-") || id.StartsWith("inf-")
            || (id.Length > 2 && "abc".Contains(id[0]) && char.IsDigit(id[1]))
            || id.StartsWith("0."))
        {
            return new DateTime(2011, 1, 1);
        }

        // 1.0 ~ 1.10.2：按大版本给出的近似发布日期（覆盖语言处理的两条分界线：2011-11-18 / 2012-01-12 / 2016-06-08）
        if (!gameVersion.StartsWith('1') || !gameVersion.Contains('.'))
        {
            return null;
        }

        var parts = gameVersion.Split('.');
        if (!int.TryParse(parts[1].Split('-')[0], out var minor))
        {
            return null;
        }

        return minor switch
        {
            0 => new DateTime(2011, 11, 18),   // 1.0：无语言概念的上界
            1 => new DateTime(2012, 1, 12),    // 1.1：legacy 大写区域码起点
            2 => new DateTime(2012, 7, 1),
            3 => new DateTime(2012, 8, 1),
            4 => new DateTime(2012, 9, 1),
            5 => new DateTime(2013, 3, 1),
            6 => new DateTime(2013, 7, 1),
            7 => new DateTime(2013, 10, 1),
            8 => new DateTime(2014, 4, 1),
            9 => new DateTime(2014, 7, 1),
            10 => new DateTime(2015, 12, 1),   // 1.10：legacy 大写区域码终点内
            11 => new DateTime(2016, 6, 8),    // 1.11：小写区域码起点
            _ => null
        };
    }

    public static string GetDefaultGameDirectory() => PlatformInfo.DefaultMinecraftDirectory;
}
