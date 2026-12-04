using Hycl.Launcher.Core.Auth;
using Hycl.Launcher.Core.Config;
using Hycl.Launcher.Core.Download;
using Hycl.Launcher.Core.Game;
using Hycl.Launcher.Core.Java;
using Hycl.Launcher.Core.Services;

namespace Hycl.Launcher.Core;

/// <summary>
/// 应用服务容器（组合根）。所有业务对象都停留在 Core，UI 只读取。
/// </summary>
public sealed class LauncherServices
{
    private LauncherServices(
        LauncherPaths paths,
        LauncherLogger logger,
        ConfigStore configStore,
        AccountStore accounts,
        JavaDetector javaDetector,
        DownloadClient downloadClient,
        VersionResolver versionResolver,
        VersionInstaller installer,
        Game.Loaders.LoaderProviderRegistry loaderProviders,
        Game.LoaderInstallService loaderInstall,
        Game.Comp.CompRequester compRequester,
        Game.Comp.CompInstallService compInstall,
        Game.Comp.CompDependencyResolver compDependencies,
        Game.Comp.ModpackExportService modpackExport,
        InstanceManager instances,
        LaunchService launch,
        SystemService system,
        Auth.MicrosoftAuthService microsoftAuth,
        Auth.AuthlibAuthService authlibAuth,
        Plugins.PluginManager plugins,
        IAppDispatcher dispatcher)
    {
        Paths = paths;
        Logger = logger;
        ConfigStore = configStore;
        Accounts = accounts;
        JavaDetector = javaDetector;
        DownloadClient = downloadClient;
        VersionResolver = versionResolver;
        Installer = installer;
        LoaderProviders = loaderProviders;
        LoaderInstall = loaderInstall;
        CompRequester = compRequester;
        CompInstall = compInstall;
        CompDependencies = compDependencies;
        ModpackExport = modpackExport;
        Instances = instances;
        Launch = launch;
        System = system;
        MicrosoftAuth = microsoftAuth;
        AuthlibAuth = authlibAuth;
        Plugins = plugins;
        Dispatcher = dispatcher;
    }

    public LauncherPaths Paths { get; }

    public LauncherLogger Logger { get; }

    public ConfigStore ConfigStore { get; }

    public LauncherConfig Config => ConfigStore.Config;

    public AccountStore Accounts { get; }

    public JavaDetector JavaDetector { get; }

    public DownloadClient DownloadClient { get; }

    public VersionResolver VersionResolver { get; }

    public VersionInstaller Installer { get; }

    public Game.Loaders.LoaderProviderRegistry LoaderProviders { get; }

    public Game.LoaderInstallService LoaderInstall { get; }

    public Game.Comp.CompRequester CompRequester { get; }

    public Game.Comp.CompInstallService CompInstall { get; }

    public Game.Comp.CompDependencyResolver CompDependencies { get; }

    public Game.Comp.ModpackExportService ModpackExport { get; }

    public InstanceManager Instances { get; }

    public LaunchService Launch { get; }

    public SystemService System { get; }

    public Auth.MicrosoftAuthService MicrosoftAuth { get; }

    public Auth.AuthlibAuthService AuthlibAuth { get; }

    public Plugins.PluginManager Plugins { get; }

    public IAppDispatcher Dispatcher { get; }

    public static async Task<LauncherServices> CreateAsync(
        IAppDispatcher dispatcher,
        CancellationToken cancellationToken = default)
    {
        var paths = LauncherPaths.CreateDefault();
        PerfTrace.Mark("paths_ready");
        var logger = new LauncherLogger(paths.LogDirectory);
        // 本地内容元数据的磁盘缓存：跨进程命中，冷启动不再重读全部模组 jar
        LocalContentMetadataReader.SetDiskCachePath(
            Path.Combine(paths.CacheDirectory, "local-metadata.json"));
        PerfTrace.Mark("logger_ready");
        logger.Info("Hyplay Craft Launcher 启动");
        PerfTrace.Mark("core_create_begin");

        var configStore = new ConfigStore(paths.ConfigFile, logger);
        await configStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        PerfTrace.Mark("config_loaded");

        // 内置 CurseForge 密钥解密自检（失败只降级镜像，不影响启动）
        HyclSecrets.Initialize(configStore.Config, logger);
        PerfTrace.Mark("secrets_checked");

        var accounts = new AccountStore(paths.AccountFile, logger);
        await accounts.LoadAsync(cancellationToken).ConfigureAwait(false);
        PerfTrace.Mark("accounts_loaded");
        if (accounts.SelectedAccount is { } currentAccount
            && !string.IsNullOrWhiteSpace(currentAccount.Name))
        {
            configStore.Config.UserName = currentAccount.Name;
        }

        // 临时文件清理涉及上万文件的目录遍历（实测 0.5s 以上），放到后台执行，不阻塞首帧；
        // 清理只针对较旧的 .hycl-dl，避免误删刚创建的在途下载临时文件。
        var gameDirectory = configStore.Config.EffectiveGameDirectory;
        _ = Task.Run(() =>
        {
            StaleTempCleaner.Run(gameDirectory, logger);
            CacheSweeper.Run(paths.CacheDirectory, logger);
            PerfTrace.Mark("stale_clean_done");
        });

        var javaDetector = new JavaDetector(logger);
        var downloadClient = new DownloadClient(logger, configStore.Config.RetryCount);
        // 多线程分段 + 慢速换源参数：来自设置页，运行期保存即刻生效
        downloadClient.ApplyTuning(Download.DownloadTuning.FromConfig(configStore.Config));
        var versionResolver = new VersionResolver(logger);
        var installer = new VersionInstaller(downloadClient, logger, paths.CacheDirectory, javaDetector)
        {
            FixAuthlibEnabled = configStore.Config.FixAuthlib
        };
        var loaderProviders = new Game.Loaders.LoaderProviderRegistry(downloadClient, logger, paths.CacheDirectory);
        var modrinth = new Game.Mods.ModrinthProvider(downloadClient, logger);
        var loaderInstall = new Game.LoaderInstallService(installer, loaderProviders, modrinth, logger);
        var instances = new InstanceManager(logger, versionResolver);
        var javaRuntimeInstaller = new JavaRuntimeInstaller(downloadClient, logger, paths);
        var launch = new LaunchService(versionResolver, javaDetector, logger, installer, javaRuntimeInstaller);
        var system = new SystemService(logger);
        var microsoftAuth = new Auth.MicrosoftAuthService(logger);
        var authlibAuth = new Auth.AuthlibAuthService(logger);

        // 社区资源（Modrinth / CurseForge）
        var compRequester = new Game.Comp.CompRequester(downloadClient, configStore.Config, logger);
        var curseForge = new Game.Comp.CurseForgeClient(compRequester);
        var compModrinth = new Game.Comp.ModrinthClient(compRequester);
        var compInstall = new Game.Comp.CompInstallService(
            compRequester,
            curseForge,
            instances,
            loaderInstall,
            loaderProviders,
            logger);
        var compDependencies = new Game.Comp.CompDependencyResolver(
            curseForge,
            compModrinth,
            logger);
        var modpackExport = new Game.Comp.ModpackExportService(compModrinth, curseForge, versionResolver, logger);

        // 插件系统：清单拉取 + 安装/加载（设置页插件工坊与工具页插件入口的数据源）
        var pluginManifests = new Plugins.PluginManifestClient(downloadClient, configStore.Config, logger);
        var plugins = new Plugins.PluginManager(
            logger, paths, downloadClient, accounts, configStore.Config, system, dispatcher, pluginManifests);

        PerfTrace.Mark("core_create_done");
        return new LauncherServices(
            paths,
            logger,
            configStore,
            accounts,
            javaDetector,
            downloadClient,
            versionResolver,
            installer,
            loaderProviders,
            loaderInstall,
            compRequester,
            compInstall,
            compDependencies,
            modpackExport,
            instances,
            launch,
            system,
            microsoftAuth,
            authlibAuth,
            plugins,
            dispatcher);
    }
}
