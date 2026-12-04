namespace Hycl.Launcher.Core.Download;

/// <summary>
/// 下载源与镜像地址映射：逐条对应 PCL-CE GameDownload 的 DlSource* 重写表。
/// 镜像站为 BMCLAPI；Mod 社区镜像为 mcimirror；Maven 公共库另有腾讯云 / 阿里云镜像。
/// 只保留**实测可用**的镜像（MCLot、MCBBS 下载站等已停止解析的域名不在此列）。
/// </summary>
public static class DownloadSources
{
    public const string BmclapiBase = "https://bmclapi2.bangbang93.com";

    /// <summary>Mod 社区镜像（Modrinth / CurseForge API 与文件 CDN）。</summary>
    public const string McimirrorBase = "https://mod.mcimirror.top";

    /// <summary>Maven 公共库镜像：腾讯云（实测最快，可作为 Maven Central 的等价替换）。</summary>
    public const string TencentMaven = "https://mirrors.cloud.tencent.com/nexus/repository/maven-public";

    /// <summary>Maven 公共库镜像：阿里云（腾讯云不可用时的第二选择）。</summary>
    public const string AliyunMaven = "https://maven.aliyun.com/repository/public";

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

    /// <summary>Maven Central 的常见官方域名（可以被公共 Maven 镜像等价替换）。</summary>
    private static readonly string[] MavenCentralRoots =
    [
        "https://repo1.maven.org/maven2",
        "https://repo.maven.apache.org/maven2"
    ];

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
        var urls = preferMojang
            ? new List<string> { OfficialVersionManifest, LegacyOfficialVersionManifest, BmclapiVersionManifest }
            : [BmclapiVersionManifest, OfficialVersionManifest, LegacyOfficialVersionManifest];

        // 已知不可用的镜像直接剔除：BMCLAPI 偶发整段不可达，
        // 留在首位会让每次「进入下载页」都先等一次连接超时。
        var available = urls.Where(url => !IsKnownUnavailable(url)).ToList();
        return available.Count > 0 ? available : urls;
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

            // Maven Central：只有腾讯云 / 阿里云能等价替换，不走下面的「截断域名拼 bmclapi」逻辑。
            // 那段逻辑用 IndexOf("maven") 定位域名，遇到 repo1.maven.org 会命中主机的 "maven"
            // 子串，拼出 bmclapi2.bangbang93.com/maven.org/maven2/... 这种不存在的地址。
            var isMavenCentral = MavenCentralRoots.Any(root =>
                original.StartsWith(root, StringComparison.Ordinal));
            if (isMavenCentral)
            {
                foreach (var root in MavenCentralRoots.Where(root =>
                             original.StartsWith(root, StringComparison.Ordinal)))
                {
                    mirrors.Add(original.Replace(root, TencentMaven));
                    mirrors.Add(original.Replace(root, AliyunMaven));
                }

                var centralUrls = policy.PreferMojangForFiles
                    ? new List<string> { original }.Concat(mirrors).ToList()
                    : [.. mirrors, original];
                return centralUrls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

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

            // 对应 HMCL HMCLDownloadProvider 的额外镜像：NeoForge 官方 ForgeCDN
            if (original.StartsWith(neoForgeRoot, StringComparison.Ordinal))
            {
                mirrors.Add(original.Replace(neoForgeRoot, "https://neoforged.forgecdn.net/"));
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
        => GetModDownloadUrls(original, compSourceSolution, isModrinth: null);

    /// <summary>
    /// Mod 文件镜像地址列表。
    /// <paramref name="isModrinth"/> 为 null 时按 URL 域名自动判断来源；
    /// Modrinth 官方提供 <c>cdn.modrinth.com</c> 与 <c>cdn-raw.modrinth.com</c> 两个等价 CDN，
    /// 二者互为兜底——实测其中一个偶发 5xx 时另一个通常仍可用。
    /// </summary>
    public static IReadOnlyList<string> GetModDownloadUrls(
        string original,
        int compSourceSolution,
        bool? isModrinth)
    {
        var fromModrinth = isModrinth
                           ?? original.Contains("modrinth.com", StringComparison.OrdinalIgnoreCase);

        var mirrors = new List<string>();
        var mirror = original
            .Replace("https://cdn.modrinth.com", McimirrorBase)
            .Replace("https://cdn-raw.modrinth.com", McimirrorBase)
            .Replace("https://edge.forgecdn.net", McimirrorBase);
        mirrors.Add(mirror);

        // Modrinth 的另一条官方 CDN：与主 CDN 内容一致，作为换源候选补充
        if (fromModrinth)
        {
            if (original.Contains("cdn-raw.modrinth.com", StringComparison.OrdinalIgnoreCase))
            {
                mirrors.Add(original.Replace("cdn-raw.modrinth.com", "cdn.modrinth.com"));
            }
            else if (original.Contains("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase))
            {
                mirrors.Add(original.Replace("cdn.modrinth.com", "cdn-raw.modrinth.com"));
            }
        }

        List<string> result = compSourceSolution switch
        {
            0 => [.. mirrors, original],
            1 => [original, .. mirrors],
            2 => [original],
            _ => [original, .. mirrors]
        };
        result.Add(original);
        return result
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 候选地址的多样本展开（参考 HMCL DownloadCandidates 的多候选思路）：
    /// 同一文件的候选源按优先级排好后补上镜像变体——
    /// 这样「速度过慢自动换源」才有第二个源可换，而不是反复重试同一个主机。
    /// 只对已知可镜像的 Mojang / maven / 社区 CDN 域名生效，其余地址原样返回。
    ///
    /// 已确认**不可用**的镜像会被剔除（见 <see cref="MirrorAvailability"/>）：
    /// 把死域名留在候选里只会让每次下载都先等一次连接超时。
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
            if (IsMirrorHost(url))
            {
                continue;
            }

            foreach (var candidate in MirrorVariants(url, policy))
            {
                // 只跳过「明确探测失败」的镜像；未探测过的仍然纳入候选
                // （下载器本身有超时与换源，不用为了保守而丢掉可能很快的源）
                if (IsKnownUnavailable(candidate))
                {
                    continue;
                }

                AddUnique(expanded, candidate);
            }
        }

        return expanded;
    }

    /// <summary>该地址是否已经指向某个镜像站。</summary>
    public static bool IsMirrorHost(string url)
        => url.Contains("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase)
           || url.Contains("mod.mcimirror.top", StringComparison.OrdinalIgnoreCase)
           || url.Contains("mirrors.cloud.tencent.com", StringComparison.OrdinalIgnoreCase)
           || url.Contains("maven.aliyun.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>镜像是否已被探测为不可用（未探测过返回 false，保持纳入）。</summary>
    private static bool IsKnownUnavailable(string url)
    {
        var host = HostOf(url);
        return host.Length > 0 && MirrorAvailability.Query(host) == false;
    }

    /// <summary>取 URL 的主机名（失败返回空串）。</summary>
    public static string HostOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";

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
