namespace Hycl.Launcher.Core.Download;

/// <summary>
/// 下载源与镜像地址映射：逐条对应 PCL-CE GameDownload 的 DlSource* 重写表。
/// 镜像站为 BMCLAPI；Mod 社区镜像为 mcimirror。
/// </summary>
public static class DownloadSources
{
    public const string BmclapiBase = "https://bmclapi2.bangbang93.com";

    /// <summary>官方版本清单（v2 带各版本 releaseTime，用于分组排序）。</summary>
    public const string OfficialVersionManifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

    /// <summary>官方旧域名：piston-meta 握手失败时的备用官方入口。</summary>
    public const string LegacyOfficialVersionManifest = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";

    public const string BmclapiVersionManifest = BmclapiBase + "/mc/game/version_manifest_v2.json";

    public const string OfficialLibraries = "https://libraries.minecraft.net";

    public const string OfficialAssets = "https://resources.download.minecraft.net";

    private const string UnlistedOfficial = "https://zkitefly.github.io/unlisted-versions-of-minecraft";

    private const string UnlistedMirror = "https://alist.8mi.tech/d/mirror/unlisted-versions-of-minecraft/Auto";

    /// <summary>涉及加载器官方仓库的库文件，BMCLAPI 是唯一可用镜像（对应 PCL-CE SourceArray）。</summary>
    private static readonly string[] LoaderSourceArray = ["minecraftforge", "fabricmc", "neoforged"];

    /// <summary>按官方/镜像优先级排序 URL（对应 PCL-CE DlSourceOrder / DlVersionListOrder；Union 顺带去重）。</summary>
    public static IReadOnlyList<string> OrderUrls(
        IEnumerable<string> officialUrls,
        IEnumerable<string> mirrorUrls,
        bool preferMojang)
        => preferMojang
            ? officialUrls.Union(mirrorUrls).ToList()
            : mirrorUrls.Union(officialUrls).ToList();

    /// <summary>版本清单地址列表：版本列表源三档决定官方与 BMCLAPI 的先后；官方保留两个域名互为兜底。</summary>
    public static IReadOnlyList<string> GetVersionManifestUrls(int versionListSource, bool mojangFast)
    {
        var preferMojang = versionListSource == (int)DownloadSourceMode.OfficialOnly
            || (versionListSource == (int)DownloadSourceMode.OfficialAuto && mojangFast);
        return preferMojang
            ? [OfficialVersionManifest, LegacyOfficialVersionManifest, BmclapiVersionManifest]
            : [BmclapiVersionManifest, OfficialVersionManifest, LegacyOfficialVersionManifest];
    }

    /// <summary>Launcher/Meta 文件（版本 JSON、客户端 jar、资源索引等）的源顺序。</summary>
    public static IReadOnlyList<string> GetLauncherOrMetaUrls(string original, DownloadPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(original);
        return OrderUrls(
            [original],
            [
                original
                    .Replace("https://piston-data.mojang.com", BmclapiBase)
                    .Replace("https://piston-meta.mojang.com", BmclapiBase)
                    .Replace("https://launcher.mojang.com", BmclapiBase)
                    .Replace("https://launchermeta.mojang.com", BmclapiBase)
                    .Replace(UnlistedOfficial, UnlistedMirror)
            ],
            policy.PreferMojangForFiles);
    }

    /// <summary>
    /// 依赖库文件的源顺序。
    /// 自定义 maven 仓库域名（maven.minecraftforge.net / maven.fabricmc.net / maven.neoforged.net 等）
    /// 对应 PCL-CE Library\Net.cs _GetLibraryUrls：原始 URL + BMCLAPI maven 变体；
    /// 官方 libraries/piston 域名对应 PCL-CE GameDownload.DlSourceLibraryGet 重写表（加载器库仅用镜像）。
    /// </summary>
    public static IReadOnlyList<string> GetLibraryUrls(string original, DownloadPolicy policy)
    {
        if (original.Contains("maven", StringComparison.Ordinal))
        {
            var mirrors = new List<string>();
            const string neoForgeRelease = "https://maven.neoforged.net/releases";
            const string neoForgeRoot = "https://maven.neoforged.net/";

            if (original.StartsWith(neoForgeRelease, StringComparison.Ordinal))
            {
                mirrors.Add(original.Replace(neoForgeRelease, BmclapiBase + "/maven"));
            }
            else if (!original.Contains("maven.neoforged.net", StringComparison.Ordinal))
            {
                mirrors.Add(original
                    .Replace(original[..original.IndexOf("maven", StringComparison.Ordinal)], BmclapiBase + "/")
                    .Replace("maven.fabricmc.net", "maven")
                    .Replace("maven.minecraftforge.net", "maven"));
            }

            // 对应 HMCL HMCLDownloadProvider 的额外镜像：NeoForge 官方 ForgeCDN、Maven Central 腾讯镜像
            if (original.StartsWith(neoForgeRoot, StringComparison.Ordinal))
            {
                mirrors.Add(original.Replace(neoForgeRoot, "https://neoforged.forgecdn.net/"));
            }

            if (original.StartsWith("https://repo1.maven.org/maven2", StringComparison.Ordinal)
                || original.StartsWith("https://repo.maven.apache.org/maven2", StringComparison.Ordinal))
            {
                mirrors.Add(original
                    .Replace("https://repo1.maven.org/maven2", "https://mirrors.cloud.tencent.com/nexus/repository/maven-public")
                    .Replace("https://repo.maven.apache.org/maven2", "https://mirrors.cloud.tencent.com/nexus/repository/maven-public"));
            }

            var urls = policy.PreferMojangForFiles
                ? new List<string> { original }.Concat(mirrors).ToList()
                : mirrors.Append(original).ToList();

            if (original.Contains("launcher.mojang.com/v1/objects", StringComparison.Ordinal)
                || original.Contains("client.txt", StringComparison.Ordinal)
                || original.Contains(".tsrg", StringComparison.Ordinal))
            {
                urls.AddRange(GetLauncherOrMetaUrls(original, policy));
            }

            return urls.Distinct(StringComparer.Ordinal).ToList();
        }

        // Forge/Fabric/NeoForge 相关库只有 BMCLAPI 有镜像，官方源不参与（对应 PCL-CE 特判分支）
        if (LoaderSourceArray.Any(original.Contains))
        {
            return
            [
                original
                    .Replace("https://piston-data.mojang.com", BmclapiBase + "/maven")
                    .Replace("https://piston-meta.mojang.com", BmclapiBase + "/maven")
                    .Replace(OfficialLibraries, BmclapiBase + "/maven")
                    .Replace(UnlistedOfficial, UnlistedMirror),
                original
                    .Replace("https://piston-data.mojang.com", BmclapiBase + "/libraries")
                    .Replace("https://piston-meta.mojang.com", BmclapiBase + "/libraries")
                    .Replace(OfficialLibraries, BmclapiBase + "/libraries")
                    .Replace(UnlistedOfficial, UnlistedMirror)
            ];
        }

        return OrderUrls(
            [original],
            [
                original
                    .Replace("https://piston-data.mojang.com", BmclapiBase + "/maven")
                    .Replace("https://piston-meta.mojang.com", BmclapiBase + "/maven")
                    .Replace(OfficialLibraries, BmclapiBase + "/maven")
                    .Replace(UnlistedOfficial, UnlistedMirror),
                original
                    .Replace("https://piston-data.mojang.com", BmclapiBase + "/libraries")
                    .Replace("https://piston-meta.mojang.com", BmclapiBase + "/libraries")
                    .Replace(OfficialLibraries, BmclapiBase + "/libraries")
                    .Replace(UnlistedOfficial, UnlistedMirror),
                original
            ],
            policy.PreferMojangForFiles);
    }

    /// <summary>资源（assets）文件的源顺序（对应 PCL-CE DlSourceAssetsGet）。</summary>
    public static IReadOnlyList<string> GetAssetUrls(string original, DownloadPolicy policy)
    {
        original = original.Replace(
            "http://resources.download.minecraft.net",
            "https://resources.download.minecraft.net");
        return OrderUrls(
            [original],
            [
                original
                    .Replace("https://piston-data.mojang.com", BmclapiBase + "/assets")
                    .Replace("https://piston-meta.mojang.com", BmclapiBase + "/assets")
                    .Replace(OfficialAssets, BmclapiBase + "/assets")
            ],
            policy.PreferMojangForFiles);
    }

    /// <summary>Mod API（Modrinth / CurseForge）镜像地址（对应 PCL-CE DlSourceModGet）。</summary>
    public static string GetModApiMirror(string original)
        => original
            .Replace("https://api.modrinth.com", "https://mod.mcimirror.top/modrinth")
            .Replace("https://api.curseforge.com", "https://mod.mcimirror.top/curseforge");

    /// <summary>Mod 文件镜像地址列表（对应 PCL-CE DlSourceModDownloadGet；compSourceSolution：0 镜像 / 1 官方+镜像 / 2 仅官方）。</summary>
    public static IReadOnlyList<string> GetModDownloadUrls(string original, int compSourceSolution)
    {
        var mirror = original
            .Replace("https://cdn.modrinth.com", "https://mod.mcimirror.top")
            .Replace("https://edge.forgecdn.net", "https://mod.mcimirror.top");
        List<string> result = compSourceSolution switch
        {
            0 => [mirror, mirror],
            1 => [original, mirror],
            2 => [original, original],
            _ => [original]
        };
        result.Add(original);
        return result.Distinct().ToList();
    }

    /// <summary>
    /// 候选地址的多样本展开（参考 HMCL DownloadCandidates 的多候选思路）：
    /// 同一文件的候选源按优先级排好后补上镜像变体——
    /// 这样「速度过慢自动换源」才有第二个源可换，而不是反复重试同一个主机。
    /// 只对已知可镜像的 Mojang / maven / 社区 CDN 域名生效，其余地址原样返回。
    /// </summary>
    public static IReadOnlyList<string> ExpandMirrorCandidates(
        IReadOnlyList<string> urls,
        DownloadPolicy policy)
    {
        var expanded = new List<string>();
        foreach (var url in urls)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            AddUnique(expanded, url);

            // 已经在镜像上的地址不再展开，避免「镜像的镜像」
            if (url.Contains("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase)
                || url.Contains("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var candidate in MirrorVariants(url, policy))
            {
                AddUnique(expanded, candidate);
            }
        }

        return expanded;
    }

    private static void AddUnique(List<string> list, string url)
    {
        if (!list.Contains(url, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(url);
        }
    }

    /// <summary>单个地址的镜像变体（库 / meta / 资产 / 社区 CDN 各自的映射见对应 Get*Urls）。</summary>
    private static IEnumerable<string> MirrorVariants(string url, DownloadPolicy policy)
    {
        // 按域名只取对应的那一套映射：否则会把 piston 地址同时套成
        // bmclapi/maven、bmclapi/libraries、bmclapi/assets 三个根本不存在的路径。
        if (url.Contains("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase)
            || url.Contains("edge.forgecdn.net", StringComparison.OrdinalIgnoreCase))
        {
            var mirror = GetModDownloadUrls(url, policy.CompSourceSolution)
                .FirstOrDefault(candidate => candidate.Contains("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase));
            if (mirror is not null && !mirror.Equals(url, StringComparison.OrdinalIgnoreCase))
            {
                yield return mirror;
            }

            yield break;
        }

        if (url.Contains("resources.download.minecraft.net", StringComparison.OrdinalIgnoreCase)
            || url.Contains("/assets/objects/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var candidate in GetAssetUrls(url, policy))
            {
                if (!candidate.Equals(url, StringComparison.OrdinalIgnoreCase))
                {
                    yield return candidate;
                }
            }

            yield break;
        }

        if (url.Contains("maven", StringComparison.OrdinalIgnoreCase)
            || url.Contains("libraries.minecraft.net", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var candidate in GetLibraryUrls(url, policy))
            {
                if (!candidate.Equals(url, StringComparison.OrdinalIgnoreCase))
                {
                    yield return candidate;
                }
            }

            yield break;
        }

        // 其余（版本 JSON / 客户端 jar / 日志配置等 piston 与 launcher 域名）
        foreach (var metaCandidate in GetLauncherOrMetaUrls(url, policy))
        {
            if (!metaCandidate.Equals(url, StringComparison.OrdinalIgnoreCase))
            {
                yield return metaCandidate;
            }
        }
    }
}
