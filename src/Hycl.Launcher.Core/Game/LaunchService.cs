using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hycl.Launcher.Core.Auth;
using Hycl.Launcher.Core.Config;
using Hycl.Launcher.Core.Download;
using Hycl.Launcher.Core.Game.Models;
using Hycl.Launcher.Core.Java;
using Hycl.Launcher.Core.Platform;
using Hycl.Launcher.Core.Services;

namespace Hycl.Launcher.Core.Game;

public sealed class LaunchOptions
{
    public required string InstanceId { get; init; }

    public required string GameDirectory { get; init; }

    /// <summary>版本隔离时的实例目录；空字符串表示使用 GameDirectory。</summary>
    public string InstanceDirectory { get; init; } = "";

    /// <summary>实例对应的原版版本号；用于选择 options.txt 的旧版/新版格式。</summary>
    public string GameVersion { get; init; } = "";

    public string JavaPath { get; init; } = "";

    public int MemoryMegabytes { get; init; } = 2048;

    /// <summary>0 默认；1 全屏；2 与启动器相同；3 自定义；4 最大化。</summary>
    public int WindowType { get; init; }

    public int WindowWidth { get; init; } = 854;

    public int WindowHeight { get; init; } = 480;

    public int LauncherWindowWidth { get; init; } = 850;

    public int LauncherWindowHeight { get; init; } = 500;

    public string ExtraJvmArguments { get; init; } = "";

    public string ExtraGameArguments { get; init; } = "";

    public string PlayerName { get; init; } = "Player";

    public string PlayerUuid { get; init; } = "";

    /// <summary>进入游戏的访问令牌；离线账号为空（占位符回退 "0"）。</summary>
    public string AccessToken { get; init; } = "";

    /// <summary>user_type 占位符：msa（正版）/ Legacy（皮肤站）/ legacy（离线）。</summary>
    public string UserType { get; init; } = "legacy";

    /// <summary>clientid 占位符（正版登录填启动器自己的 ClientId）。</summary>
    public string AuthClientId { get; init; } = "";

    /// <summary>auth_xuid 占位符（正版登录的 Xbox XUID）。</summary>
    public string AuthXuid { get; init; } = "";

    /// <summary>authlib-injector 的 API 根地址：皮肤站站点根，或离线自定义皮肤的本地服务根；非空时注入 javaagent。</summary>
    public string AuthlibServer { get; init; } = "";

    /// <summary>authlib-injector.jar 的完整路径（随 AuthlibServer 一起提供）。</summary>
    public string AuthlibJarPath { get; init; } = "";

    /// <summary>皮肤站根响应的 Base64（-Dauthlibinjector.yggdrasil.prefetched）。</summary>
    public string AuthlibPrefetched { get; init; } = "";

    /// <summary>游戏窗口标题；空 = 不修改（Windows 下经 Win32 注入）。</summary>
    public string WindowTitle { get; init; } = "";

    /// <summary>自定义信息（version_type 参数，显示在游戏左下角与 F3）。</summary>
    public string TypeInfo { get; init; } = "";

    /// <summary>0 游戏启动后立即关闭 / 4 最小化 / 5 保持不变。</summary>
    public int LauncherVisibility { get; init; } = 5;

    /// <summary>0 高 / 1 中 / 2 低 / 3 极高 / 4 实时（ProcessPriorityClass 语义见 ApplyPriority）。</summary>
    public int ProcessPriority { get; init; } = 1;

    /// <summary>0 IPv4 优先 / 1 Java 默认 / 2 IPv6 优先。</summary>
    public int PreferredIpStack { get; init; } = 0;

    /// <summary>初始内存（-Xms）MB；0 = 自动。</summary>
    public int InitialMemoryMegabytes { get; init; }

    /// <summary>锁定内存分配：-Xms = -Xmx。</summary>
    public bool LockMemory { get; init; }

    /// <summary>启动前执行命令；空 = 不执行。</summary>
    public string PreLaunchCommand { get; init; } = "";

    /// <summary>等待启动前命令执行完成后再继续启动。</summary>
    public bool PreLaunchCommandWait { get; init; } = true;

    /// <summary>自动进入的服务器；空 = 不自动进服。对应 PCL-CE VersionServerEnter。</summary>
    public string ServerToEnter { get; init; } = "";

    /// <summary>首次启动要写入 options.txt 的全局游戏内设置；null 表示不修改游戏内设置。</summary>
    public GameSettingsConfig? GameSettings { get; init; }

    /// <summary>
    /// 启动器界面语言对应的 Minecraft 语言码（zh_cn / en_us）；空字符串表示不做联动。
    /// 非空时每次启动强制写入 options.txt，使游戏内语言与启动器界面语言保持一致。
    /// </summary>
    public string UiGameLanguage { get; init; } = "";
}

public sealed class GameSession : IDisposable
{
    private readonly Process _process;
    private bool _disposed;

    internal GameSession(Process process, GameLogSignal logSignal)
    {
        _process = process;
        LogSignal = logSignal;
    }

    internal Process Process => _process;

    internal GameLogSignal LogSignal { get; }

    /// <summary>启动成功后探测到的游戏主窗口句柄（非 Windows 或未探测到时为 0）。</summary>
    internal nint WindowHandle { get; set; }

    public int Id => _process.Id;

    /// <summary>进程退出状态；即使 Process 已被释放也返回安全结果，避免 UI 线程异常。</summary>
    public bool HasExited
    {
        get
        {
            if (_disposed)
            {
                return true;
            }

            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public int ExitCode
    {
        get
        {
            try
            {
                return _process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken = default)
        => _process.WaitForExitAsync(cancellationToken);

    public void Stop()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(true);
            }
        }
        catch (InvalidOperationException)
        {
            // 进程已退出
        }
        catch (Win32Exception)
        {
            // 权限不足等，忽略
        }
    }

    /// <summary>
    /// 优雅关闭：先向游戏窗口发送正常关闭请求（Windows 为 WM_CLOSE），
    /// 超过宽限期仍未退出再强制结束进程；每一步都写入日志。
    /// </summary>
    public async Task StopGracefullyAsync(Action<string>? log = null, TimeSpan? gracePeriod = null)
    {
        if (HasExited)
        {
            return;
        }

        var grace = gracePeriod ?? TimeSpan.FromSeconds(8);
        var requested = false;
        var handle = WindowHandle;
        if (handle == 0 && PlatformInfo.IsWindows)
        {
            handle = GameWindowProbe.Probe(_process.Id).Handle;
        }

        if (PlatformInfo.IsWindows && handle != 0)
        {
            // 新版 Minecraft 使用 SDL 窗口，直接向探测到的窗口发送 WM_CLOSE
            requested = GameWindowProbe.RequestClose(handle);
            if (requested)
            {
                log?.Invoke("已向游戏窗口发送关闭请求（WM_CLOSE），等待进程退出…");
            }
        }
        else
        {
            try
            {
                requested = _process.CloseMainWindow();
                if (requested)
                {
                    log?.Invoke("已向游戏窗口发送正常关闭请求，等待进程退出…");
                }
            }
            catch (InvalidOperationException)
            {
                // 进程已退出
            }
            catch (Win32Exception ex)
            {
                log?.Invoke($"发送正常关闭请求失败：{ex.Message}");
            }
        }

        if (requested)
        {
            try
            {
                await _process.WaitForExitAsync().WaitAsync(grace).ConfigureAwait(false);
                log?.Invoke("游戏已正常退出。");
                return;
            }
            catch (TimeoutException)
            {
                log?.Invoke($"游戏在 {grace.TotalSeconds:0} 秒内未正常退出，准备强制结束…");
            }
            catch (InvalidOperationException)
            {
                return;
            }
        }
        else
        {
            log?.Invoke($"{PlatformInfo.OperatingSystemName} 未能发送窗口关闭请求，准备强制结束…");
        }

        try
        {
            if (!HasExited)
            {
                _process.Kill(true);
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                log?.Invoke("已强制结束游戏进程。");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or TimeoutException)
        {
            log?.Invoke($"强制结束游戏进程失败：{ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _process.Dispose();
    }
}

/// <summary>
/// 组装并启动 Minecraft 进程；对应 PCL-CE 的启动逻辑，跨平台实现。
/// </summary>
public sealed class LaunchService
{
    public const string LauncherVersion = "1.1.0";

    private static readonly Regex PlaceholderRegex = new(@"\$\{([^}]+)\}", RegexOptions.Compiled);

    private readonly VersionResolver _resolver;
    private readonly JavaDetector _javaDetector;
    private readonly LauncherLogger _logger;
    private readonly VersionInstaller? _installer;
    private readonly JavaRuntimeInstaller? _javaRuntimeInstaller;

    private IReadOnlyList<JavaInstallation>? _cachedJava;
    private DateTimeOffset _javaCacheTime = DateTimeOffset.MinValue;

    public LaunchService(
        VersionResolver resolver,
        JavaDetector javaDetector,
        LauncherLogger logger,
        VersionInstaller? installer = null,
        JavaRuntimeInstaller? javaRuntimeInstaller = null)
    {
        _resolver = resolver;
        _javaDetector = javaDetector;
        _logger = logger;
        _installer = installer;
        _javaRuntimeInstaller = javaRuntimeInstaller;
    }

    public async Task<IReadOnlyList<JavaInstallation>> GetJavaInstallationsAsync(
        bool refresh,
        CancellationToken cancellationToken = default,
        string? gameDirectory = null)
    {
        var installations = _cachedJava;
        if (refresh || installations is null || DateTimeOffset.Now - _javaCacheTime >= TimeSpan.FromMinutes(10))
        {
            installations = await _javaDetector.DetectAsync(null, cancellationToken).ConfigureAwait(false);
            _cachedJava = installations;
            _javaCacheTime = DateTimeOffset.Now;
        }

        // 启动时补充扫描当前游戏目录的 runtime/（其他启动器或手动解压的 JDK 常放这里），合并去重
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            var runtimeRoot = Path.Combine(gameDirectory, "runtime");
            if (Directory.Exists(runtimeRoot))
            {
                var extras = await _javaDetector
                    .DetectInRootsAsync([runtimeRoot], cancellationToken)
                    .ConfigureAwait(false);
                installations = installations
                    .Concat(extras)
                    .GroupBy(x => x.ExecutablePath, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToList();
            }
        }

        return installations;
    }

    /// <summary>
    /// 启动前检查（对应 PCL-CE 启动前的检查阶段）：版本文件 / 资源与依赖库 / Java 与内存 / 账号 / 游戏目录。
    /// 返回所有检查项；不通过时由启动过程页展示，禁止继续进入「启动进程」。
    /// </summary>
    public Task<LaunchPreflightResult> RunPreflightAsync(
        LaunchOptions options,
        PlayerAccount? account,
        Action<int>? onStep = null,
        CancellationToken cancellationToken = default,
        Action<string>? onStage = null) =>
        LaunchPreflight.RunAsync(
            options,
            account,
            _resolver,
            _javaDetector,
            onStep,
            cancellationToken,
            _installer,
            onStage,
            _javaRuntimeInstaller);

    public async Task<GameSession> LaunchAsync(
        LaunchOptions options,
        Action<string>? onOutput = null,
        Action<string>? onStage = null,
        CancellationToken cancellationToken = default)
    {
        var gameDirectory = Path.GetFullPath(options.GameDirectory);

        onStage?.Invoke("正在检查版本文件…");
        var resolved = await _resolver.ResolveAsync(gameDirectory, options.InstanceId, cancellationToken).ConfigureAwait(false)
                       ?? throw new LaunchException($"版本不完整或不存在：{options.InstanceId}");

        if (!File.Exists(resolved.ClientJarPath))
        {
            throw new LaunchException($"缺少客户端核心文件：{resolved.ClientJarPath}{Environment.NewLine}请在版本管理中重新安装该版本。");
        }

        // 首次启动写入 options.txt（需要客户端 jar 里的 data version，放在解析之后）
        if (options.GameSettings is { } gameSettings)
        {
            ApplyGameSettingsOnce(options, gameDirectory, gameSettings, resolved.ClientJarPath);
        }

        // options.txt 语言/字体按版本自动修正（对应 PCL-CE McLaunchLanguage：旧版大写区域码、
        // 1.0 以下 none、中文等非拉丁语言强制 Unicode 字体；版本隔离时修正实例目录内的 options.txt）
        // 语言来源优先取「启动器界面语言映射」UiGameLanguage，使游戏内语言与启动器保持一致；
        // 未启用联动（空串）时回退到游戏语言设置，最终兜底 zh_cn。
        var optionsPath = Path.Combine(
            string.IsNullOrWhiteSpace(options.InstanceDirectory)
                ? gameDirectory
                : Path.GetFullPath(options.InstanceDirectory),
            "options.txt");
        var desiredLanguage = string.IsNullOrWhiteSpace(options.UiGameLanguage)
            ? options.GameSettings?.Language ?? "zh_cn"
            : options.UiGameLanguage;
        OptionsLanguageFixer.Apply(
            optionsPath,
            OptionsLanguageFixer.ParseReleaseTime(resolved.Info.ReleaseTime),
            desiredLanguage,
            _logger,
            force: !string.IsNullOrWhiteSpace(options.UiGameLanguage));

        // 合并 launcher_profiles.json（对应 PCL-CE McLaunchPrerun 的 profiles 合并）：
        // 正版/离线档案写入游戏根目录，损坏时备份重建；离线账号的 uuid 与游戏参数一致
        var profileUuid = string.IsNullOrWhiteSpace(options.PlayerUuid)
            ? OfflineUuid.Create(options.PlayerName)
            : options.PlayerUuid;
        LauncherProfilesMerge.EnsureProfile(gameDirectory, profileUuid, options.PlayerName, options.AccessToken, _logger);

        var environment = RuleEnvironment.Current(options.WindowType == 3);
        var assetsDirectory = Path.Combine(gameDirectory, "assets");
        var librariesDirectory = Path.Combine(gameDirectory, "libraries");
        Directory.CreateDirectory(resolved.NativesDirectory);
        EnsureNatives(resolved, librariesDirectory);

        var libraries = LibraryResolver.CollectLibraries(resolved.Info, environment, DownloadPolicy.Default);
        var classPath = BuildClassPath(libraries, librariesDirectory, resolved.ClientJarPath);

        onStage?.Invoke("正在检测 Java 运行环境…");
        var java = await ResolveJavaAsync(options, resolved, cancellationToken).ConfigureAwait(false);
        _logger.Info($"启动 {options.InstanceId}：Java {java.VersionText}（{java.ExecutablePath}）");

        onStage?.Invoke("正在准备启动参数…");
        var placeholders = BuildPlaceholders(options, resolved, gameDirectory, assetsDirectory, librariesDirectory, classPath);

        // 启动前执行命令（对应 PCL-CE LaunchAdvanceRun）
        if (!string.IsNullOrWhiteSpace(options.PreLaunchCommand))
        {
            await RunPreLaunchCommandAsync(options, placeholders, gameDirectory, cancellationToken).ConfigureAwait(false);
        }

        var jvmArguments = BuildJvmArguments(options, resolved.Info, java.MajorVersion, java.Is64Bit, environment, placeholders, resolved.NativesDirectory, classPath);
        var gameArguments = BuildGameArguments(options, resolved.Info, environment, placeholders);

        var mainClass = resolved.Info.MainClass ?? "net.minecraft.client.main.Main";
        var startInfo = new ProcessStartInfo(java.ExecutablePath)
        {
            WorkingDirectory = gameDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in jvmArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(mainClass);
        foreach (var argument in gameArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // 命令行可能含 -Dauthlibinjector.yggdrasil.prefetched 等敏感材料，落日志前先脱敏
        _logger.Info(LogSanitizer.Sanitize($"命令：{java.ExecutablePath} {string.Join(' ', jvmArguments)} {mainClass}"));

        onStage?.Invoke("正在启动游戏…");
        // 取消启动的最后防线：参数已拼完、尚未创建进程时命中取消，直接中断而不是拉起进程再结束
        cancellationToken.ThrowIfCancellationRequested();
        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new LaunchException("无法创建游戏进程。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            throw new LaunchException($"启动 Java 进程失败：{ex.Message}", ex);
        }

        var logSignal = new GameLogSignal();
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                // 脱敏后再进入日志信号与回调：UI 日志、launcher.log、失败分析读到的都是打码后的内容
                var line = LogSanitizer.Sanitize(args.Data);
                logSignal.Feed(line);
                onOutput?.Invoke(line);
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
            {
                var line = LogSanitizer.Sanitize(args.Data);
                logSignal.Feed(line);
                onOutput?.Invoke(line);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        ApplyProcessPriority(process, options.ProcessPriority);
        _logger.Info($"游戏进程已启动，PID={process.Id}");

        if (PlatformInfo.IsWindows && !string.IsNullOrWhiteSpace(options.WindowTitle))
        {
            var windowTitle = ApplyTitlePlaceholders(options, resolved.Info);
            _ = InjectWindowTitleAsync(process, windowTitle, placeholders);
        }

        return new GameSession(process, logSignal);
    }

    /// <summary>
    /// 等待游戏窗口真正出现（启动成功的真实判定）；超时或进程提前退出时返回失败。
    /// Windows 使用窗口枚举，macOS / Linux 降级为日志特征行 + 超时兜底。
    /// </summary>
    public static Task<GameStartResult> WaitForGameWindowAsync(
        GameSession session,
        Action<string>? onStage = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        return GameStartMonitor.WaitAsync(
            session.Process,
            session.LogSignal,
            onStage,
            handle => session.WindowHandle = handle,
            timeout ?? GameStartMonitor.DefaultTimeout,
            cancellationToken);
    }

    private async Task<JavaInstallation> ResolveJavaAsync(
        LaunchOptions options,
        ResolvedVersion resolved,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.JavaPath))
        {
            var specified = await _javaDetector.InspectAsync(options.JavaPath, cancellationToken).ConfigureAwait(false);
            return specified ?? throw new LaunchException($"指定的 Java 无法使用：{options.JavaPath}");
        }

        var required = resolved.Info.JavaVersion?.MajorVersion ?? JavaDetector.RequiredMajorVersion(resolved.RootId);
        var maxMajor = JavaDetector.MaxCompatibleMajorVersion(required);
        var installations = await GetJavaInstallationsAsync(false, cancellationToken, options.GameDirectory).ConfigureAwait(false);
        var best = JavaDetector.FindBest(installations, required, maxMajor);
        if (best is null || best.MajorVersion < required)
        {
            // 缓存可能是用户安装新 Java（或预检刚自动下载 JRE）之前的结果：强制重新探测一次，
            // 避免「本机明明有合适的 Java 却提示未检测到」。
            installations = await GetJavaInstallationsAsync(true, cancellationToken, options.GameDirectory).ConfigureAwait(false);
            best = JavaDetector.FindBest(installations, required, maxMajor);
        }

        if (best is null)
        {
            throw new LaunchException(
                $"未检测到可用的 Java（该版本建议 Java {required} 或更高）。{Environment.NewLine}" +
                "请安装 Java 后重试，或在设置中手动指定 Java 路径。");
        }

        if (best.MajorVersion < required)
        {
            var message =
                $"当前 Java {best.MajorVersion} 低于该版本要求的 Java {required}。{Environment.NewLine}" +
                "请安装对应版本的 Java，或在设置中手动指定 Java 路径。";
            if (resolved.Info.JavaVersion is not null)
            {
                // 版本 JSON 明确要求的主版本不满足：继续启动必然 UnsupportedClassVersionError，
                // 与启动预检口径一致，直接阻断并给出指引
                throw new LaunchException(message);
            }

            _logger.Warn($"Java {best.MajorVersion} 低于建议版本 {required}，可能导致启动失败。");
        }

        return best;
    }

    private static string BuildClassPath(
        IReadOnlyList<LibraryFile> libraries,
        string librariesDirectory,
        string clientJarPath)
    {
        var entries = new List<string>();
        var missing = new List<string>();
        foreach (var library in libraries)
        {
            var path = Path.Combine(librariesDirectory, library.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(path))
            {
                entries.Add(path);
            }
            else
            {
                missing.Add(library.RelativePath);
            }
        }

        if (missing.Count > 0)
        {
            var preview = string.Join(Environment.NewLine, missing.Take(5));
            throw new LaunchException(
                $"缺少 {missing.Count} 个依赖库文件，无法启动。请在版本管理中重新安装该版本。{Environment.NewLine}{preview}");
        }

        entries.Add(clientJarPath);
        return string.Join(PlatformInfo.ClassPathSeparator, entries);
    }

    private static Dictionary<string, string> BuildPlaceholders(
        LaunchOptions options,
        ResolvedVersion resolved,
        string gameDirectory,
        string assetsDirectory,
        string librariesDirectory,
        string classPath)
    {
        var info = resolved.Info;
        var uuid = string.IsNullOrWhiteSpace(options.PlayerUuid)
            ? OfflineUuid.Create(options.PlayerName)
            : options.PlayerUuid;
        var assetIndex = info.AssetIndex?.Id ?? info.Assets ?? "legacy";
        var virtualAssets = Path.Combine(assetsDirectory, "virtual", assetIndex);
        // 窗口尺寸统一走 GameWindowResolution：任何一档拿到非正数都继续回退，
        // 不会把 0 写进 --width/--height（GLFW 65540 = Invalid window size 0x0 的直接成因）
        var (width, height) = GameWindowResolution.Resolve(
            options.WindowType,
            options.WindowWidth,
            options.WindowHeight,
            options.LauncherWindowWidth,
            options.LauncherWindowHeight);
        // 自定义信息覆盖 version_type（显示在游戏主界面左下角与 F3，对应 PCL-CE LaunchArgumentInfo）
        var versionType = string.IsNullOrWhiteSpace(options.TypeInfo) ? info.Type ?? "release" : options.TypeInfo;
        // 版本隔离：game_directory 指向实例目录，让 saves/mods 等落在实例内
        var instanceDirectory = string.IsNullOrWhiteSpace(options.InstanceDirectory)
            ? gameDirectory
            : Path.GetFullPath(options.InstanceDirectory);

        // NeoForge（以及部分 Forge 变体）的启动参数里带
        //   -DignoreList=client-extra,${version_name}.jar
        // 其意图是把「父版本原版 client jar」从 BootstrapLauncher 的模块层里排除，
        // 因为加载器自带的 patch/srg client 已经包含同一份游戏代码；两者都导出
        // net.minecraft.data 时 JPMS 会报
        //   Modules minecraft and _1._21._8 export package net.minecraft.data to module neoforge
        // 进而以退出码 1 崩溃。
        // 官方启动器里 ${version_name} 是版本 JSON 的 id（如 neoforge-21.8.57），
        // 而 Hycl 把它填成实例目录名（如 1.21.8-neoforge），二者都不等于实际被加进
        // classpath 的 vanilla 客户端文件名 1.21.8.jar，于是 vanilla jar 没被忽略，
        // 触发上述模块冲突。这里用解析出的真实 client jar 文件名补一条兜底忽略项，
        // 保证只排除 vanilla jar、不触碰任何真正的 mod jar。
        var ignoreListExtra = "";
        if (info.Arguments?.Jvm is { Count: > 0 } jvmEntries)
        {
            var needsClientJarIgnore = jvmEntries
                .SelectMany(entry => entry.Values)
                .Any(value => value.Contains("${version_name}.jar", StringComparison.Ordinal));
            if (needsClientJarIgnore)
            {
                var clientJarName = Path.GetFileName(resolved.ClientJarPath);
                if (!string.IsNullOrEmpty(clientJarName))
                {
                    ignoreListExtra = "," + clientJarName;
                }
            }
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["auth_player_name"] = options.PlayerName,
            ["version_name"] = options.InstanceId,
            ["game_directory"] = instanceDirectory,
            ["assets_root"] = assetsDirectory,
            ["assets_index_name"] = assetIndex,
            ["game_assets"] = virtualAssets,
            ["auth_uuid"] = uuid.Replace("-", "", StringComparison.Ordinal),
            ["auth_access_token"] = string.IsNullOrWhiteSpace(options.AccessToken) ? "0" : options.AccessToken,
            ["user_type"] = string.IsNullOrWhiteSpace(options.UserType) ? "legacy" : options.UserType,
            ["version_type"] = versionType,
            ["natives_directory"] = resolved.NativesDirectory,
            ["launcher_name"] = "Hycl",
            ["launcher_version"] = LauncherVersion,
            ["classpath"] = classPath,
            ["classpath_separator"] = PlatformInfo.ClassPathSeparator,
            ["library_directory"] = librariesDirectory,
            ["resolution_width"] = width.ToString(),
            ["resolution_height"] = height.ToString(),
            ["user_properties"] = "{}",
            ["clientid"] = options.AuthClientId,
            ["auth_xuid"] = options.AuthXuid,
            ["ignore_client_jar"] = ignoreListExtra
        };
    }

    private static List<string> BuildJvmArguments(
        LaunchOptions options,
        VersionInfo info,
        int javaMajorVersion,
        bool is64BitJvm,
        RuleEnvironment environment,
        IReadOnlyDictionary<string, string> placeholders,
        string nativesDirectory,
        string classPath)
    {
        // 内存：手动档 > 0 时按设置；否则按「可用物理内存 + 模组数量加权」自动分配
        // （对应 PCL-CE PageSetupLaunch.GetRam 的三档加权语义；参考 HMCL 默认堆策略）
        var memory = options.MemoryMegabytes > 0
            ? Math.Max(512, options.MemoryMegabytes)
            : ResolveAutoMemoryMegabytes(
                CountModFiles(placeholders["game_directory"]),
                GetAvailablePhysicalMemoryMegabytes(),
                is64BitJvm);
        var arguments = new List<string>
        {
            $"-Xmx{memory}M",
            "-Dfile.encoding=UTF-8",
            "-Djava.library.path=" + nativesDirectory,
            "-Dminecraft.launcher.brand=Hycl",
            $"-Dminecraft.launcher.version={LauncherVersion}"
        };

        // 新生代固定为堆的 15%（对应 PCL-CE ArgumentsJvm 的 -Xmn 策略；堆 ≥2G 才有意义，
        // 小堆交给默认自适应）。用户可用 ExtraJvmArguments 覆盖。
        if (memory >= 2048)
        {
            arguments.Add($"-Xmn{memory * 15 / 100}M");
        }

        // Log4Shell 加固：无条件开启 formatMsgNoLookups（对 1.12 及以下带 log4j2 的版本有实际意义），
        // 对无 log4j2 的版本是多余但无害的 JVM 属性（对应 PCL-CE ArgumentsJvm.cs:26-27 与 HMCL DefaultLauncher）
        arguments.Add("-Dlog4j2.formatMsgNoLookups=true");

        // Java 19+ 的 stdout/stderr 编码属性与 file.encoding 分离：日志泵按 UTF-8 读取，
        // 必须让游戏输出编码与之一致，否则中文 Windows 上 GBK 输出会乱码并破坏崩溃关键字匹配
        if (javaMajorVersion >= 19)
        {
            arguments.Add("-Dstdout.encoding=UTF-8");
            arguments.Add("-Dstderr.encoding=UTF-8");
        }

        // macOS 上 LWJGL 2（1.12.2 及更早）必须把 JVM 主线程交给 Cocoa，
        // 否则启动时直接报 "Please use -XstartOnFirstThread"；LWJGL 3（1.13+）用 GLFW，不需要。
        if (OperatingSystem.IsMacOS() && UsesLwjgl2(info))
        {
            arguments.Add("-XstartOnFirstThread");
        }

        // 皮肤站账号 / 离线自定义皮肤：注入 authlib-injector javaagent（对应 PCL-CE _AddAuthlibInjectorJvmArgs，插在最前）
        // 经 ArgumentList 逐个传递参数（由 .NET 负责引号转义），这里不能再手写引号，
        // 否则引号会成为 jar 路径的一部分，导致 Agent_OnLoad 打不开 jar。
        if (!string.IsNullOrWhiteSpace(options.AuthlibServer) && !string.IsNullOrWhiteSpace(options.AuthlibJarPath))
        {
            arguments.Insert(
                0,
                $"-javaagent:{options.AuthlibJarPath}={options.AuthlibServer}");
            arguments.Insert(1, "-Dauthlibinjector.side=client");
            // 关闭注入器伪造「玩家档案公钥证书」：它签发的 publicKeySignature 是空的（"AA=="），
            // 原版 ProfilePublicKey 校验（信任 Mojang 公钥）必然判为
            // 「无效的玩家档案公钥签名」并踢出——离线玩家加入局域网房间正是死在这一步。
            // 关掉后客户端不申请证书、以「无公钥」身份加入，原版接受无公钥玩家
            // （仅聊天不签名，不影响联机）。取值必须是注入器枚举 DISABLED/ENABLED/DEFAULT
            // （解析时会先 toUpperCase，写错会让注入器初始化失败、游戏进程退出码 1）。
            arguments.Insert(2, "-Dauthlibinjector.profileKey=disabled");
            if (!string.IsNullOrWhiteSpace(options.AuthlibPrefetched))
            {
                arguments.Insert(3, $"-Dauthlibinjector.yggdrasil.prefetched={options.AuthlibPrefetched}");
            }
        }

        // 兼容自签名证书 / 企业代理的 Windows 信任库（Java 8+；对应 PCL-CE WINDOWS-ROOT 注入）
        if (OperatingSystem.IsWindows() && javaMajorVersion >= 8
            && !arguments.Contains("-Djavax.net.ssl.trustStoreType=WINDOWS-ROOT", StringComparer.Ordinal))
        {
            arguments.Add("-Djavax.net.ssl.trustStoreType=WINDOWS-ROOT");
        }

        // 按 Java 大版本自动调优（对应 PCL-CE LaunchArgumentsJvm 的版本注入表，OpenPCL 同思路）；
        // 位于版本 JSON 参数之前、用户额外参数之后，用户可用 ExtraJvmArguments 覆盖
        arguments.AddRange(BuildJavaVersionTuning(javaMajorVersion));

        // 初始内存（-Xms）：锁定内存 > 手动初始内存 > 自动（对应 PCL-CE 内存策略）
        if (options.LockMemory)
        {
            arguments.Add($"-Xms{memory}M");
        }
        else if (options.InitialMemoryMegabytes > 0)
        {
            arguments.Add($"-Xms{Math.Clamp(options.InitialMemoryMegabytes, 256, memory)}M");
        }
        else
        {
            arguments.Add($"-Xms{Math.Clamp(memory / 4, 256, 1024)}M");
        }

        // IP 协议偏好（对应 PCL-CE LaunchPreferredIpStack）
        switch (options.PreferredIpStack)
        {
            case 0:
                arguments.Add("-Djava.net.preferIPv4Stack=true");
                break;
            case 2:
                arguments.Add("-Djava.net.preferIPv6Stack=true");
                break;
        }

        if (info.Logging?.Client?.File is not null)
        {
            var logFile = info.Logging.Client.File;
            var path = Path.Combine(
                placeholders["game_directory"],
                "assets",
                "log_configs",
                (logFile.Path ?? logFile.Id ?? "client") + ".xml");
            if (File.Exists(path) && info.Logging.Client.Argument is not null)
            {
                var loggingPlaceholders = placeholders.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                loggingPlaceholders["path"] = path;
                arguments.Add(Substitute(info.Logging.Client.Argument, loggingPlaceholders));
            }
        }

        arguments.AddRange(ArgumentTokenizer.Split(options.ExtraJvmArguments));

        var hasClassPath = false;
        foreach (var entry in info.Arguments?.Jvm ?? Enumerable.Empty<ArgumentEntry>())
        {
            if (!RuleEvaluator.IsAllowed(entry.Rules, environment))
            {
                continue;
            }

            foreach (var value in entry.Values)
            {
                if (value.Contains("${classpath}", StringComparison.Ordinal))
                {
                    hasClassPath = true;
                }

                var substituted = Substitute(value, placeholders);
                // 把父版本 vanilla client jar 补进 BootstrapLauncher 的 ignoreList，
                // 避免它与 NeoForge 的 srg client 同时导出 net.minecraft.data 触发 JPMS 冲突。
                if (substituted.StartsWith("-DignoreList=", StringComparison.Ordinal)
                    && placeholders.TryGetValue("ignore_client_jar", out var extra)
                    && !string.IsNullOrEmpty(extra))
                {
                    substituted += extra;
                }

                arguments.Add(substituted);
            }
        }

        if (!hasClassPath)
        {
            arguments.Add("-cp");
            arguments.Add(classPath);
        }

        DeduplicateJvmArguments(arguments);
        return arguments;
    }

    /// <summary>
    /// JVM 参数去重（对应 HMCL CommandBuilder.addDefault 与 PCL-CE _DeduplicateJvmArguments 的语义）：
    /// 同键参数保留最后一次出现（版本 JSON / 用户参数覆盖启动器默认值），其余保持原顺序。
    /// 键的提取规则：-Xmx/-Xms/-Xmn 按标志名；-Dkey=value / -XX:Key=value 按键名；
    /// -XX:+Opt / -XX:-Opt 及其它单值开关按全串。
    /// 取值与标志分开传递的选项（-cp / -p / --add-opens 等）不参与去重：它们是成对出现的，
    /// NeoForge 版本 JSON 里就有两组 --add-opens，按标志名去重会删掉前一个标志、
    /// 让它的取值（java.base/java.util.jar=...）被 JVM 当成主类，报 ClassNotFoundException。
    /// 非「-」开头的条目（极少数裸值）同样不去重。
    /// </summary>
    private static void DeduplicateJvmArguments(List<string> arguments)
    {
        var keys = new string?[arguments.Count];
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (!argument.StartsWith('-') || TakesSeparateValue(argument))
            {
                keys[index] = null;
                continue;
            }

            if (argument.StartsWith("-Xmx", StringComparison.Ordinal)
                || argument.StartsWith("-Xms", StringComparison.Ordinal)
                || argument.StartsWith("-Xmn", StringComparison.Ordinal))
            {
                keys[index] = argument[..4];
            }
            else if (argument.StartsWith("-D", StringComparison.Ordinal))
            {
                var equals = argument.IndexOf('=', StringComparison.Ordinal);
                keys[index] = equals > 2 ? argument[..(equals + 1)] : argument;
            }
            else if (argument.StartsWith("-XX:", StringComparison.Ordinal))
            {
                var equals = argument.IndexOf('=', StringComparison.Ordinal);
                keys[index] = equals > 4 ? argument[..(equals + 1)] : argument;
            }
            else
            {
                keys[index] = argument;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = arguments.Count - 1; index >= 0; index--)
        {
            var key = keys[index];
            if (key is null || seen.Add(key))
            {
                continue;
            }

            arguments.RemoveAt(index);
        }
    }

    /// <summary>JVM 选项取值是否作为下一个独立参数传递（而不是用 = 或 : 拼在同一串里）。</summary>
    private static bool TakesSeparateValue(string argument) => argument switch
    {
        "-cp" or "-classpath" or "-p" or "--module-path"
            or "--add-modules" or "--add-opens" or "--add-exports" or "--add-reads"
            or "--patch-module" or "--upgrade-module-path" or "--limit-modules" => true,
        _ => false
    };

    /// <summary>统计实例 mods 目录的文件数（用于内存自动分配的加权档位；目录不存在按 0）。</summary>
    private static int CountModFiles(string gameDirectory)
    {
        try
        {
            var modsDirectory = Path.Combine(gameDirectory, "mods");
            return Directory.Exists(modsDirectory) ? Directory.GetFiles(modsDirectory).Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>当前可用物理内存（MB）；获取失败按 4096 兜底。</summary>
    private static long GetAvailablePhysicalMemoryMegabytes()
    {
        try
        {
            return new NativeMemoryStatus().QueryAvailablePhysicalMegabytes();
        }
        catch (Exception ex) when (ex is IOException or DllNotFoundException)
        {
            return 4096;
        }
    }

    /// <summary>
    /// 内存自动分配（移植 PCL-CE PageSetupLaunch.GetRam 的三档加权语义）：
    /// 按「普通实例 / OptiFine / 可装 Mod 实例（按 mods 文件数）」给出需求曲线，
    /// 用可用物理内存按 1 / 0.7 / 0.4 / 0.15 四段加权满足，不低于保底值；
    /// 32 位 JVM 封顶 1024MB（超过必然无法分配）。
    /// </summary>
    private static int ResolveAutoMemoryMegabytes(int modFileCount, long availablePhysicalMegabytes, bool is64BitJvm)
    {
        var available = availablePhysicalMegabytes / 1024.0; // GB
        double ramMinimum;
        double ramTarget1;
        double ramTarget2;
        double ramTarget3;
        if (modFileCount > 0)
        {
            // 可安装 Mod 的实例：需求随模组数线性增长
            ramMinimum = 0.5 + modFileCount / 150.0;
            ramTarget1 = 1.5 + modFileCount / 90.0;
            ramTarget2 = 2.7 + modFileCount / 50.0;
            ramTarget3 = 4.5 + modFileCount / 25.0;
        }
        else
        {
            // 普通实例
            ramMinimum = 0.5;
            ramTarget1 = 1.5;
            ramTarget2 = 2.5;
            ramTarget3 = 4.0;
        }

        var ramGive = 0.0;
        foreach (var (delta, ratio) in new[]
                 {
                     (Target: ramTarget1, Ratio: 1.0),
                     (Target: ramTarget2 - ramTarget1, Ratio: 0.7),
                     (Target: ramTarget3 - ramTarget2, Ratio: 0.4),
                     (Target: ramTarget3, Ratio: 0.15)
                 })
        {
            ramGive += Math.Min(available * ratio, delta);
            available -= delta / ratio;
            if (available < 0.1)
            {
                break;
            }
        }

        var megabytes = (int)Math.Round(Math.Max(ramGive, ramMinimum) * 1024, MidpointRounding.AwayFromZero);
        megabytes = Math.Max(512, megabytes);
        if (!is64BitJvm)
        {
            megabytes = Math.Min(megabytes, 1024);
        }

        return megabytes;
    }

    /// <summary>GlobalMemoryStatusEx 的最小封装：只取可用物理内存。</summary>
    private sealed class NativeMemoryStatus
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        public long QueryAvailablePhysicalMegabytes()
        {
            var status = new MEMORYSTATUSEX
            {
                dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MEMORYSTATUSEX>()
            };
            if (!GlobalMemoryStatusEx(ref status))
            {
                throw new IOException("GlobalMemoryStatusEx 查询失败");
            }

            return (long)(status.ullAvailPhys / (1024 * 1024));
        }
    }

    private List<string> BuildGameArguments(
        LaunchOptions options,
        VersionInfo info,
        RuleEnvironment environment,
        IReadOnlyDictionary<string, string> placeholders)
    {
        var arguments = new List<string>();
        if (info.Arguments is not null && info.Arguments.Game.Count > 0)
        {
            foreach (var entry in info.Arguments.Game)
            {
                if (!RuleEvaluator.IsAllowed(entry.Rules, environment))
                {
                    continue;
                }

                foreach (var value in entry.Values)
                {
                    arguments.Add(Substitute(value, placeholders));
                }
            }
        }
        else
        {
            foreach (var token in ArgumentTokenizer.Split(info.MinecraftArguments))
            {
                arguments.Add(Substitute(token, placeholders));
            }
        }

        // 窗口尺寸注入：用终局校验后的合法值，而不是「参数里没有 --width 就补」——
        // 原逻辑只要发现已有 --width 就整段跳过，值是多少（哪怕是 0）完全不看，
        // 于是版本 JSON 里的 --width 0 会被原样传给 GLFW。
        var safeWidth = placeholders["resolution_width"];
        var safeHeight = placeholders["resolution_height"];
        if (options.WindowType is 2 or 3
            && !GameWindowResolution.HasExplicitResolution(arguments))
        {
            arguments.Add("--width");
            arguments.Add(safeWidth);
            arguments.Add("--height");
            arguments.Add(safeHeight);
        }

        arguments.AddRange(ArgumentTokenizer.Split(options.ExtraGameArguments));

        // 自动进服（对应 PCL-CE _AppendWorldAndServerArguments）：1.20.3+ 用 quickPlay，旧版本用 --server/--port
        // 注意：版本 JSON 中 quickPlay 系参数由 feature 规则门控（RuleEnvironment 恒 false，不参与求值），
        // 这里手动注入最终参数，因此需防重，避免个别 json 无条件携带时重复
        if (!string.IsNullOrWhiteSpace(options.ServerToEnter))
        {
            var server = options.ServerToEnter.Trim();
            if (DateTimeOffset.TryParse(info.ReleaseTime, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var releaseTime)
                && releaseTime > new DateTimeOffset(2023, 4, 4, 0, 0, 0, TimeSpan.Zero))
            {
                if (!arguments.Contains("--quickPlayMultiplayer", StringComparer.Ordinal))
                {
                    arguments.Add("--quickPlayMultiplayer");
                    arguments.Add(server);
                }
            }
            else
            {
                var parts = server.Split(':');
                arguments.Add("--server");
                arguments.Add(parts[0]);
                arguments.Add("--port");
                arguments.Add(parts.Length > 1 ? parts[1] : "25565");
            }
        }

        // 终局校验放在最后：此时版本 JSON、启动器注入、用户额外参数已全部合并，
        // 任何来源的 --width/--height 非法值（0、负数、非数字）都会在这里被修正为正数。
        // 这是 GLFW 65540（Invalid window size 0x0）的最后一道防线。
        if (GameWindowResolution.SanitizeArguments(
                arguments,
                (int)PlaceholderNumber(safeWidth),
                (int)PlaceholderNumber(safeHeight)))
        {
            _logger.Warn("[窗口] 启动参数里的 --width/--height 非法（0 或非数字），已修正；"
                         + "请检查实例的窗口设置与额外游戏参数");
        }

        return arguments;
    }

    private static double PlaceholderNumber(string value)
        => double.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    /// <summary>
    /// 按实际使用的 Java 大版本注入调优参数（对应 PCL2/PCL-CE 的 ModLaunch 调优表）：
    /// 8+ 使用 G1 推荐组；24+ 启用紧凑对象头；7 及以下补 MaxPermSize。
    /// 全部为通用安全项；用户 ExtraJvmArguments 在其之后追加，可覆盖同名开关。
    /// </summary>
    private static IEnumerable<string> BuildJavaVersionTuning(int javaMajorVersion)
    {
        if (javaMajorVersion <= 0)
        {
            yield break;
        }

        if (javaMajorVersion <= 7)
        {
            // 永久代上限：Java 7 及以下没有 Metaspace
            yield return "-XX:MaxPermSize=256m";
            yield break;
        }

        // G1NewSizePercent / G1ReservePercent 至今仍是实验参数（Java 25 实测仍要求解锁），
        // 且解锁开关必须位于其之前；PCL2 同样无条件先加该开关。JDK 24 的
        // UseCompactObjectHeaders 也是实验参数（25 转正），一并由它覆盖。
        yield return "-XX:+UnlockExperimentalVMOptions";

        // G1 推荐组（OptiFine 官方建议集合，对 MC 帧率稳定性收益明确）
        yield return "-XX:+UseG1GC";
        yield return "-XX:G1NewSizePercent=20";
        yield return "-XX:G1ReservePercent=20";
        yield return "-XX:MaxGCPauseMillis=50";
        yield return "-XX:G1HeapRegionSize=32M";

        // JDK 24 起支持紧凑对象头（默认关闭），显式开启可降内存开销
        if (javaMajorVersion >= 24)
        {
            yield return "-XX:+UseCompactObjectHeaders";
        }
    }

    private static string Substitute(string value, IReadOnlyDictionary<string, string> placeholders)
    {
        return PlaceholderRegex.Replace(value, match =>
        {
            var key = match.Groups[1].Value;
            return placeholders.TryGetValue(key, out var replacement) ? replacement : match.Value;
        });
    }

    /// <summary>首次启动写入 options.txt；失败只记日志，不阻断启动。</summary>
    private void ApplyGameSettingsOnce(
        LaunchOptions options,
        string gameDirectory,
        GameSettingsConfig settings,
        string clientJarPath)
    {
        var targetDirectory = string.IsNullOrWhiteSpace(options.InstanceDirectory)
            ? gameDirectory
            : Path.GetFullPath(options.InstanceDirectory);
        try
        {
            if (GameOptionsService.ApplyOnce(
                    targetDirectory, settings, options.GameVersion, ReadWorldVersion(clientJarPath), out var reason))
            {
                _logger.Info($"已写入全局游戏内设置：{Path.Combine(targetDirectory, "options.txt")}");
            }
            else
            {
                _logger.Info($"未写入全局游戏内设置：{reason}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn($"写入全局游戏内设置失败：{ex.Message}");
        }
    }

    /// <summary>读取客户端 jar 中 version.json 的 world_version；旧版本没有该文件时返回 0。</summary>
    private static int ReadWorldVersion(string clientJarPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(clientJarPath);
            var entry = archive.GetEntry("version.json");
            if (entry is null)
            {
                return 0;
            }

            using var stream = entry.Open();
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.TryGetProperty("world_version", out var value) && value.TryGetInt32(out var version)
                ? version
                : 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            return 0;
        }
    }

    private async Task RunPreLaunchCommandAsync(
        LaunchOptions options,
        IReadOnlyDictionary<string, string> placeholders,
        string gameDirectory,
        CancellationToken cancellationToken)
    {
        var command = options.PreLaunchCommand.Trim();
        var arguments = ArgumentTokenizer.Split(Substitute(command, placeholders)).ToList();
        if (arguments.Count == 0)
        {
            return;
        }

        var info = new ProcessStartInfo(arguments[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = gameDirectory
        };
        foreach (var argument in arguments.Skip(1))
        {
            info.ArgumentList.Add(argument);
        }

        _logger.Info($"执行启动前命令：{command}");
        using var process = Process.Start(info);
        if (process is null)
        {
            _logger.Warn("启动前命令未能创建进程，继续启动流程");
            return;
        }

        if (!options.PreLaunchCommandWait)
        {
            return;
        }

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            _logger.Info($"启动前命令已退出（code={process.ExitCode}）");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn($"等待启动前命令失败（继续启动）：{ex.Message}");
        }
    }

    /// <summary>
    /// 是否为 LWJGL 2 版本：优先按库坐标判断（org.lwjgl.lwjgl:lwjgl:2.x），
    /// 第三方版本 JSON 未列出继承库时按版本 id 兜底（1.12.2 及更早）。
    /// </summary>
    private static bool UsesLwjgl2(VersionInfo info)
    {
        if (info.Libraries.Any(library =>
                library.Name.StartsWith("org.lwjgl.lwjgl:lwjgl:", StringComparison.Ordinal)
                || library.Name.StartsWith("org.lwjgl.lwjgl:lwjgl_util:", StringComparison.Ordinal)))
        {
            return true;
        }

        var parts = info.Id.Split('.');
        return parts.Length >= 2
            && parts[0] == "1"
            && int.TryParse(parts[1], out var minor)
            && minor <= 12;
    }

    /// <summary>应用游戏进程优先级（对应 PCL-CE LaunchArgumentPriority）。</summary>
    private static void ApplyProcessPriority(Process process, int priority)
    {
        try
        {
            process.PriorityClass = priority switch
            {
                0 => ProcessPriorityClass.AboveNormal,
                2 => ProcessPriorityClass.BelowNormal,
                3 => ProcessPriorityClass.High,
                4 => ProcessPriorityClass.RealTime,
                _ => ProcessPriorityClass.Normal
            };
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException
            or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            // 优先级设置失败不影响启动：Unix 上 High/RealTime 需要提权，可能抛平台相关异常
        }
    }

    /// <summary>展开 PCL-CE 支持的大括号标题标记（{name}/{user}/{login}/{version}/{date}/{time}）。</summary>
    private static string ApplyTitlePlaceholders(LaunchOptions options, VersionInfo info)
    {
        var login = options.UserType switch
        {
            "msa" => "正版",
            "authlib" => "第三方",
            _ => "离线"
        };
        var now = DateTime.Now;
        return options.WindowTitle
            .Replace("{name}", options.InstanceId, StringComparison.Ordinal)
            .Replace("{user}", options.PlayerName, StringComparison.Ordinal)
            .Replace("{login}", login, StringComparison.Ordinal)
            .Replace("{version}", info.Id, StringComparison.Ordinal)
            .Replace("{date}", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{time}", now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// 游戏窗口标题注入（对应 PCL-CE LaunchArgumentTitle）：
    /// 游戏窗口创建后轮询主窗口句柄并用 SetWindowText 覆写（仅 Windows）。
    /// </summary>
    private async Task InjectWindowTitleAsync(
        Process process,
        string titleTemplate,
        IReadOnlyDictionary<string, string> placeholders)
    {
        var title = Substitute(titleTemplate, placeholders);
        var logged = false;
        // 与 PCL-CE Watcher 一致：游戏会自行重置标题，因此需要在进程存活期间反复设置。
        while (true)
        {
            try
            {
                process.Refresh();
                if (process.HasExited)
                {
                    return;
                }

                var handle = process.MainWindowHandle;
                if (handle == IntPtr.Zero)
                {
                    handle = GameWindowProbe.Probe(process.Id).Handle;
                }

                if (handle != IntPtr.Zero && Win32WindowTitle.SetWindowText(handle, title))
                {
                    if (!logged)
                    {
                        _logger.Info($"已设置游戏窗口标题：{title}");
                        logged = true;
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    private static class Win32WindowTitle
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        internal static extern bool SetWindowText(IntPtr hWnd, string text);
    }

    private void EnsureNatives(ResolvedVersion resolved, string librariesDirectory)
    {
        if (Directory.Exists(resolved.NativesDirectory) &&
            Directory.EnumerateFileSystemEntries(resolved.NativesDirectory).Any())
        {
            return;
        }

        var environment = RuleEnvironment.Current(false);
        foreach (var library in resolved.Info.Libraries)
        {
            if (library.Natives is null || !RuleEvaluator.IsAllowed(library.Rules, environment))
            {
                continue;
            }

            var nativeFile = LibraryResolver.ResolveNative(library, environment, DownloadPolicy.Default);
            if (nativeFile is null)
            {
                continue;
            }

            var archivePath = Path.Combine(librariesDirectory, nativeFile.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(archivePath))
            {
                continue;
            }

            ExtractArchive(archivePath, resolved.NativesDirectory, library.Extract?.Exclude);
        }
    }

    private void ExtractArchive(string archivePath, string destinationDirectory, IReadOnlyList<string>? excludes)
    {
        try
        {
            Directory.CreateDirectory(destinationDirectory);
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) ||
                    entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (excludes is not null &&
                    excludes.Any(prefix => entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var destination = Path.GetFullPath(Path.Combine(destinationDirectory, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(Path.GetFullPath(destinationDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 增量跳过（对应 HMCL DefaultLauncher 的解压策略）：目标已存在且大小与条目
                // 一致时不再解压——重复启动 / 混合版本共享 natives 目录时省去全部 IO，
                // 也避免「上次解压中断留下半成品」之外的重复写入
                var existing = new FileInfo(destination);
                if (existing.Exists && existing.Length == entry.Length)
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? destinationDirectory);
                entry.ExtractToFile(destination, true);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _logger.Warn($"解压 natives 失败：{archivePath} · {ex.Message}");
        }
    }
}

public sealed class LaunchException : Exception
{
    public LaunchException(string message)
        : base(message)
    {
    }

    public LaunchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
