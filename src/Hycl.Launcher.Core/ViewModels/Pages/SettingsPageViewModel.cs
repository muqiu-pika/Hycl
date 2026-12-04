using CommunityToolkit.Mvvm.ComponentModel;
using Hycl.Launcher.Core.Download;
using CommunityToolkit.Mvvm.Input;
using Hycl.Launcher.Core.Config;
using Hycl.Launcher.Core.Game;
using Hycl.Launcher.Core.Models;
using Hycl.Launcher.Core.Plugins;
using Hycl.Launcher.Core.Services;

namespace Hycl.Launcher.Core.ViewModels.Pages;

/// <summary>
/// 设置页 ViewModel：侧边导航 + 数据驱动的设置卡片。
/// 页面结构与分组沿用 Hycl (2)，设置项改接现有 Core 的 <see cref="LauncherConfig"/>。
/// </summary>
public partial class SettingsPageViewModel : ObservableObject
{
    private readonly LauncherServices _services;
    private readonly Action<string>? _toast;
    private readonly Dictionary<string, SettingsSectionViewModel> _sections = new();
    private readonly object _loadLock = new();
    private Task? _loadTask;
    private int _saveVersion;
    private readonly PluginWorkshopViewModel _workshop;
    private string? _pendingSectionTitle;

    /// <summary>插件工坊分区标题（首页联机入口跳转时使用）。</summary>
    public const string PluginWorkshopSectionTitle = "插件工坊";

    private static readonly string[] MemoryOptions =
    [
        "自动分配", "1024 MB", "2048 MB", "4096 MB", "8192 MB", "16384 MB"
    ];

    private static readonly string[] WindowOptions =
    [
        "默认", "全屏", "与启动器相同", "自定义", "最大化"
    ];

    private static readonly string[] ThreadOptions = ["4", "8", "16", "32"];

    private static readonly string[] RetryOptions = ["0", "1", "2", "3", "5"];

    /// <summary>单个文件的并发连接数（对应 PCL-CE NetTaskSingleFileConnectionLimit，上限 16）。</summary>
    private static readonly string[] ConnectionOptions = ["1", "2", "4", "8", "12", "16"];

    /// <summary>慢速判定阈值（KB/s）：低于它持续观察窗口即换源。</summary>
    private static readonly string[] SlowSpeedOptions = ["16", "32", "64", "128", "256", "512"];

    /// <summary>慢速观察窗口（秒）。</summary>
    private static readonly string[] SlowWindowOptions = ["5", "8", "10", "15", "20", "30"];

    /// <summary>游戏内设置（options.txt）的取值档位。</summary>
    private static readonly string[] GuiScaleOptions = ["自动", "1 小", "2 标准", "3 大", "4 最大"];

    private static readonly string[] MaxFpsOptions = ["60", "90", "120", "144", "165", "240", "不限"];

    private static readonly string[] GraphicsOptions = ["流畅", "精致", "绚丽"];

    private static readonly string[] ParticleOptions = ["全部", "减少", "最少"];

    private static readonly string[] MainHandOptions = ["右手", "左手"];

    private static readonly string[] NarratorOptions = ["关闭", "全部", "仅聊天", "仅系统"];

    private static readonly string[] ChatVisibilityOptions = ["完整显示", "仅命令", "隐藏"];

    /// <summary>游戏语言：显示名与 options.txt 中的语言代码。</summary>
    private static readonly (string Label, string Code)[] GameLanguageOptions =
    [
        ("简体中文", "zh_cn"),
        ("繁體中文", "zh_tw"),
        ("English (US)", "en_us"),
        ("日本語", "ja_jp"),
        ("한국어", "ko_kr"),
        ("Русский", "ru_ru"),
        ("Deutsch", "de_de"),
        ("Français", "fr_fr"),
        ("Español", "es_es"),
    ];

    private static readonly string[] GameLanguageLabels =
        GameLanguageOptions.Select(pair => pair.Label).ToArray();

    private static string ParticleLabel(string value) => value switch
    {
        "decreased" => "减少",
        "minimal" => "最少",
        _ => "全部"
    };

    private static string GraphicsLabel(string value) => value switch
    {
        "fast" => "流畅",
        "fabulous" => "绚丽",
        _ => "精致"
    };

    private static string LanguageLabel(string code)
    {
        foreach (var pair in GameLanguageOptions)
        {
            if (pair.Code.Equals(code, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Label;
            }
        }

        return "简体中文";
    }

    private static string LanguageCode(string label)
    {
        foreach (var pair in GameLanguageOptions)
        {
            if (pair.Label == label)
            {
                return pair.Code;
            }
        }

        return "zh_cn";
    }

    /// <summary>下载源三档（对应 PCL-CE 的下载源设置文案）。</summary>
    public static readonly string[] DownloadSourceOptions =
    [
        "尽量使用镜像源",
        "优先使用官方源，在加载缓慢时换用镜像源",
        "尽量使用官方源"
    ];

    /// <summary>社区资源源三档（对应 PCL-CE ComboDownloadMod 文案）。</summary>
    public static readonly string[] CommunitySourceOptions =
    [
        "使用镜像源",
        "优先官方源，失败时使用镜像",
        "仅官方源"
    ];

    /// <summary>启动器可见性文案与配置值（对应 PCL-CE LaunchArgumentVisible 常用档）。</summary>
    public static readonly string[] LauncherVisibilityOptions =
    [
        "游戏启动后立即关闭",
        "启动游戏后最小化",
        "保持不变"
    ];

    public static readonly int[] LauncherVisibilityValues = [0, 4, 5];

    /// <summary>进程优先级文案与配置值（对应 PCL-CE LaunchArgumentPriority）。</summary>
    public static readonly string[] ProcessPriorityOptions = ["高", "中（推荐）", "低", "极高", "实时"];

    public static readonly int[] ProcessPriorityValues = [0, 1, 2, 3, 4];

    /// <summary>IP 协议偏好（对应 PCL-CE LaunchPreferredIpStack）。</summary>
    public static readonly string[] IpStackOptions = ["IPv4 优先（推荐）", "Java 默认", "IPv6 优先"];

    /// <summary>初始内存选项。</summary>
    public static readonly string[] InitialMemoryOptions = ["自动", "512 MB", "1024 MB", "2048 MB", "4096 MB"];

    /// <summary>快速下载行为（对应 PCL-CE ToolDownloadQuickBehavior）。</summary>
    public static readonly string[] QuickDownloadOptions = ["总是询问", "安装到当前实例", "询问安装到哪个实例", "询问保存路径"];

    /// <summary>更新通道（对应 PCL-CE SystemUpdateChannel）。</summary>
    public static readonly string[] UpdateChannelOptions = ["正式版", "测试版", "开发版"];

    /// <summary>当前主题（light/dark），供 UI 启动时应用。</summary>
    public string CurrentTheme => _services.Config.Theme;

    /// <summary>当前主题色（#RRGGBB，空 = 默认），供 UI 启动时应用。</summary>
    public string CurrentAccent => _services.Config.AccentColor;

    /// <summary>主题变更事件（UI 层订阅后落到 Avalonia ThemeVariant）。</summary>
    public event EventHandler<string>? ThemeChanged;

    /// <summary>主题色变更事件（UI 层订阅后实时重刷主色系画刷）。</summary>
    public event EventHandler<string>? AccentChanged;

    /// <summary>背景图片变化事件（主窗口订阅后刷新背景层）。</summary>
    public event EventHandler? BackgroundChanged;

    /// <summary>「页面随窗口放大」开关变化事件（主窗口订阅后立即重新应用缩放层）。</summary>
    public event EventHandler<bool>? PageScalingChanged;

    /// <summary>UI 注入的背景图片选择器。</summary>
    public Func<Task<string?>>? ImagePicker { get; set; }

    /// <summary>主题色预设（参考 OpenPCL 的个性化色板；default = 内置配色）。</summary>
    private static readonly (string Id, string Color)[] AccentSwatches =
    [
        ("default", "#3F87F5"),
        ("teal", "#2FA9A5"),
        ("blue", "#1370F3"),
        ("violet", "#8B5CF6"),
        ("green", "#22C55E"),
        ("orange", "#F97316"),
        ("rose", "#F43F5E"),
        ("amber", "#F59E0B")
    ];

    /// <summary>应用主题色并持久化（空串 = 恢复默认配色）。</summary>
    private void SetAccent(string hex)
    {
        if (_services.Config.AccentColor != hex)
        {
            _services.Config.AccentColor = hex;
            AccentChanged?.Invoke(this, hex);
            QueueSave();
        }
        else
        {
            // 颜色没变（如点了当前色板）也要确保 UI 已应用（主题切换后回到默认再点回同一色）
            AccentChanged?.Invoke(this, hex);
        }
    }

    /// <summary>选择背景图片：复制进数据目录 cache/backgrounds（用户移动/删除原图不影响），立即生效。</summary>
    private async Task PickBackgroundAsync()
    {
        if (ImagePicker is null)
        {
            return;
        }

        try
        {
            var file = await ImagePicker().ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
            {
                return;
            }

            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp"))
            {
                _backgroundHintRow?.Reload(() => "不支持的图片格式，请选择 png / jpg / webp / bmp。");
                return;
            }

            var directory = Path.Combine(_services.Paths.DataDirectory, "cache", "backgrounds");
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, "background" + extension);
            File.Copy(file, target, overwrite: true);
            SetBackground(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _backgroundHintRow?.Reload(() => $"设置背景失败：{ex.Message}");
        }
    }

    /// <summary>设置/清除背景图片（空串 = 清除），立即生效并持久化。</summary>
    private void SetBackground(string path)
    {
        if (_services.Config.BackgroundImagePath != path)
        {
            _services.Config.BackgroundImagePath = path;
            QueueSave();
        }

        _backgroundHintRow?.Reload(() => path.Length == 0 ? "未设置背景图片。" : "背景图片：" + path);
        BackgroundChanged?.Invoke(this, EventArgs.Empty);
    }

    private ComboRowViewModel? _memoryRow;
    private ComboRowViewModel? _initialMemoryRow;
    private ToggleRowViewModel? _lockMemoryRow;
    private SwatchesRowViewModel? _accentRow;
    private SliderRowViewModel? _backgroundOpacityRow;
    private MutableLogRowViewModel? _backgroundHintRow;
    private ComboRowViewModel? _windowRow;
    private ComboRowViewModel? _launcherVisibilityRow;
    private ComboRowViewModel? _processPriorityRow;
    private ComboRowViewModel? _ipStackRow;
    private TextRowViewModel? _windowTitleRow;
    private TextRowViewModel? _typeInfoRow;
    private TextRowViewModel? _jvmArgsRow;
    private TextRowViewModel? _gameArgsRow;
    private TextRowViewModel? _preLaunchRow;
    private ToggleRowViewModel? _preLaunchWaitRow;
    private TextRowViewModel? _gameDirectoryRow;
    private ToggleRowViewModel? _autoJavaRow;
    private TextRowViewModel? _javaPathRow;
    private MutableInfoRowViewModel? _javaDetectedRow;
    private MutableInfoRowViewModel? _updateStatusRow;
    private ToggleRowViewModel? _autoUpdateRow;
    private MutableLogRowViewModel? _logTailRow;
    private ComboRowViewModel? _versionListSourceRow;
    private ComboRowViewModel? _fileSourceRow;
    private ComboRowViewModel? _communitySourceRow;
    private ToggleRowViewModel? _autoDependenciesRow;
    private ToggleRowViewModel? _ignoreQuiltRow;
    private ComboRowViewModel? _quickDownloadRow;
    private ToggleRowViewModel? _fixAuthlibRow;
    private ToggleRowViewModel? _autoSelectInstanceRow;
    private ComboRowViewModel? _threadsRow;
    private ComboRowViewModel? _retryRow;
    private ComboRowViewModel? _connectionsRow;
    private ToggleRowViewModel? _autoSwitchSlowRow;
    private ComboRowViewModel? _slowSpeedRow;
    private ComboRowViewModel? _slowWindowRow;
    private ComboRowViewModel? _themeRow;

    private ToggleRowViewModel? _gameSettingsEnabledRow;
    private SliderRowViewModel? _renderDistanceRow;
    private SliderRowViewModel? _simulationDistanceRow;
    private SliderRowViewModel? _fovRow;
    private ComboRowViewModel? _guiScaleRow;
    private ComboRowViewModel? _maxFpsRow;
    private ToggleRowViewModel? _vsyncRow;
    private ComboRowViewModel? _graphicsRow;
    private ComboRowViewModel? _particlesRow;
    private ToggleRowViewModel? _cloudsRow;
    private ToggleRowViewModel? _smoothLightingRow;
    private ToggleRowViewModel? _entityShadowsRow;
    private SliderRowViewModel? _gammaRow;
    private SliderRowViewModel? _fovEffectRow;
    private SliderRowViewModel? _screenEffectRow;
    private SliderRowViewModel? _mouseSensitivityRow;
    private ToggleRowViewModel? _invertMouseRow;
    private ToggleRowViewModel? _autoJumpRow;
    private ComboRowViewModel? _mainHandRow;
    private SliderRowViewModel? _masterVolumeRow;
    private SliderRowViewModel? _musicVolumeRow;
    private SliderRowViewModel? _recordVolumeRow;
    private SliderRowViewModel? _weatherVolumeRow;
    private SliderRowViewModel? _blockVolumeRow;
    private SliderRowViewModel? _hostileVolumeRow;
    private SliderRowViewModel? _neutralVolumeRow;
    private SliderRowViewModel? _playerVolumeRow;
    private SliderRowViewModel? _ambientVolumeRow;
    private SliderRowViewModel? _voiceVolumeRow;
    private SliderRowViewModel? _chatOpacityRow;
    private SliderRowViewModel? _chatScaleRow;
    private SliderRowViewModel? _chatWidthRow;
    private SliderRowViewModel? _chatHeightFocusedRow;
    private SliderRowViewModel? _chatHeightUnfocusedRow;
    private ComboRowViewModel? _chatVisibilityRow;
    private ToggleRowViewModel? _chatColorsRow;
    private ToggleRowViewModel? _chatLinksRow;
    private ComboRowViewModel? _narratorRow;
    private ToggleRowViewModel? _reducedMotionRow;
    private ToggleRowViewModel? _forceUnicodeFontRow;
    private ToggleRowViewModel? _hideSplashTextsRow;
    private ComboRowViewModel? _languageRow;
    private ToggleRowViewModel? _closeAfterLaunchRow;
    private ToggleRowViewModel? _minimizeAfterLaunchRow;
    private ToggleRowViewModel? _showOutputRow;
    private ToggleRowViewModel? _animationsRow;

    /// <summary>「页面随窗口放大」开关（高分辨率屏幕下的整页缩放）。</summary>
    private ToggleRowViewModel? _pageScalingRow;

    public SettingsPageViewModel(LauncherServices services, Action<string>? toast = null, Action? restartApp = null)
    {
        _services = services;
        _toast = toast;
        _workshop = new PluginWorkshopViewModel(services.Plugins, services.Config, services.ConfigStore, toast, restartApp);
        Groups =
        [
            new("游戏",
            [
                new NavItemViewModel("启动设置", "rocket"),
                new NavItemViewModel("Java 设置", "coffee"),
                new NavItemViewModel("游戏管理", "bookmark"),
                new NavItemViewModel("游戏内设置", "gamepad"),
            ]),
            new("工具",
            [
                new NavItemViewModel("插件工坊", "package"),
            ]),
            new("启动器",
            [
                new NavItemViewModel("个性化", "palette"),
                new NavItemViewModel("语言", "globe"),
                new NavItemViewModel("其他设置", "monitor"),
            ]),
            new("关于",
            [
                new NavItemViewModel("关于", "info"),
                new NavItemViewModel("检查更新", "refresh"),
                new NavItemViewModel("反馈", "message"),
                new NavItemViewModel("日志", "scroll-text"),
            ]),
        ];

        SelectedSection = Groups[0].Items[0];
    }

    public IReadOnlyList<NavGroupViewModel> Groups { get; }

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isReady;

    [ObservableProperty]
    private NavItemViewModel? _selectedSection;

    [ObservableProperty]
    private SettingsSectionViewModel? _currentSection;

    public Task EnsureLoadedAsync()
    {
        lock (_loadLock)
        {
            return _loadTask ??= LoadAsyncCore();
        }
    }

    /// <summary>
    /// 请求选中某个设置分区（供首页联机入口跳转插件工坊）。
    /// 设置页尚未异步构建完成时先记下目标，<see cref="LoadAsyncCore"/> 完成后补选。
    /// </summary>
    public void RequestSection(string title)
    {
        if (_sections.ContainsKey(title))
        {
            ApplyRequestedSection(title);
            _pendingSectionTitle = null;
        }
        else
        {
            _pendingSectionTitle = title;
        }
    }

    private void ApplyRequestedSection(string title)
    {
        var item = Groups
            .SelectMany(group => group.Items)
            .FirstOrDefault(nav => string.Equals(nav.Title, title, StringComparison.Ordinal));
        if (item is not null)
        {
            SelectedSection = item;
        }
    }

    /// <summary>重新检测本机 Java 并更新结果行（对应 PCL-CE Java 管理的刷新按钮）。</summary>
    private async Task RefreshJavaListAsync()
    {
        if (_javaDetectedRow is null)
        {
            return;
        }

        _javaDetectedRow.Value = "正在检测…";
        var installations = await _services.JavaDetector.DetectAsync(_services.Config.JavaPath).ConfigureAwait(true);
        _javaDetectedRow.Value = installations.Count == 0
            ? "未检测到 Java；请安装 Java 8 及以上或在上方手动指定路径。"
            : string.Join(Environment.NewLine, installations.Take(6)
                .Select(java => $"Java {java.MajorVersion}（{java.Architecture}）· {java.ExecutablePath}"));
        _toast?.Invoke($"已检测到 {installations.Count} 个 Java");
    }

    private async Task LoadAsyncCore()
    {
        IsLoading = true;
        IsReady = false;

        await Task.Yield();
        await Task.Run(BuildSections);
        WirePersistence();
        CurrentSection = SelectedSection is null ? null : _sections.GetValueOrDefault(SelectedSection.Title);

        IsLoading = false;
        IsReady = true;
        PerfTrace.Mark("settings_loaded");

        // 首页联机入口可能在设置页尚未加载时就请求跳转，此时补选目标分区
        if (_pendingSectionTitle is not null)
        {
            ApplyRequestedSection(_pendingSectionTitle);
            _pendingSectionTitle = null;
        }
        // 进入设置页时才拉插件清单（缓存 TTL 内复用），避免启动期多余网络请求
        _ = _workshop.LoadManifestAsync();
        // 设置页就绪后异步刷新 Java 检测结果（对应 PCL-CE Java 管理的自动扫描）
        _ = RefreshJavaListAsync();
    }

    partial void OnSelectedSectionChanged(NavItemViewModel? value)
    {
        foreach (var item in Groups.SelectMany(group => group.Items))
        {
            item.IsActive = ReferenceEquals(item, value);
        }

        CurrentSection = IsReady && value is not null ? _sections.GetValueOrDefault(value.Title) : null;
    }

    private void BuildSections()
    {
        var config = _services.Config;

        _sections["启动设置"] = new SettingsSectionViewModel("启动设置",
        [
            new SettingCardViewModel("游戏选项",
            [
                _memoryRow = new ComboRowViewModel(
                    "内存分配",
                    AddCustom(MemoryOptions, config.MemoryMegabytes == 0 ? "自动分配" : $"{config.MemoryMegabytes} MB"),
                    config.MemoryMegabytes == 0 ? "自动分配" : $"{config.MemoryMegabytes} MB"),
                _initialMemoryRow = new ComboRowViewModel(
                    "初始内存（-Xms）",
                    InitialMemoryOptions,
                    config.InitialMemoryMegabytes == 0 ? "自动" : $"{config.InitialMemoryMegabytes} MB"),
                _lockMemoryRow = new ToggleRowViewModel("锁定内存分配（-Xms = -Xmx）", config.LockMemory),
                _windowRow = new ComboRowViewModel(
                    "窗口大小",
                    WindowOptions,
                    WindowOptions[Math.Clamp(config.WindowType, 0, WindowOptions.Length - 1)]),
                _launcherVisibilityRow = new ComboRowViewModel(
                    "启动器可见性",
                    LauncherVisibilityOptions,
                    LauncherVisibilityOptions[Math.Clamp(Array.IndexOf(LauncherVisibilityValues, config.LauncherVisibility), 0, LauncherVisibilityOptions.Length - 1)]),
                _processPriorityRow = new ComboRowViewModel(
                    "进程优先级",
                    ProcessPriorityOptions,
                    ProcessPriorityOptions[Math.Clamp(Array.IndexOf(ProcessPriorityValues, config.ProcessPriority), 0, ProcessPriorityOptions.Length - 1)]),
                _ipStackRow = new ComboRowViewModel(
                    "IP 协议偏好",
                    IpStackOptions,
                    IpStackOptions[Math.Clamp(config.PreferredIpStack, 0, 2)]),
                _gameDirectoryRow = new TextRowViewModel(
                    "游戏目录",
                    Core.Platform.PlatformInfo.DefaultMinecraftDirectory,
                    config.GameDirectory),
                new TextLineRowViewModel("留空游戏目录时使用平台默认的 .minecraft 目录。")
            ]),
            new SettingCardViewModel("游戏窗口与信息",
            [
                _windowTitleRow = new TextRowViewModel(
                    "游戏窗口标题",
                    "空 = 不修改；支持 {name} {user} {version} 占位符",
                    config.WindowTitle),
                _typeInfoRow = new TextRowViewModel(
                    "自定义信息",
                    "显示在游戏主界面左下角与 F3",
                    config.TypeInfo),
                new TextLineRowViewModel("窗口标题在游戏窗口创建后自动注入（仅 Windows）。")
            ]),
            new SettingCardViewModel("高级启动选项",
            [
                _jvmArgsRow = new TextRowViewModel(
                    "JVM 参数（额外）",
                    "例如 -XX:+UseG1GC",
                    config.ExtraJvmArguments),
                _gameArgsRow = new TextRowViewModel(
                    "游戏参数（额外）",
                    "追加到游戏参数尾部",
                    config.ExtraGameArguments),
                _preLaunchRow = new TextRowViewModel(
                    "启动前执行命令",
                    "支持 {path} {user} {name} {version} 占位符",
                    config.PreLaunchCommand),
                _preLaunchWaitRow = new ToggleRowViewModel("等待命令执行完成后再继续启动", config.PreLaunchCommandWait),
                new TextLineRowViewModel("启动前命令在游戏进程创建前运行；未勾选等待时命令与游戏并行执行。")
            ]),
        ]);

        _sections["Java 设置"] = new SettingsSectionViewModel("Java 设置",
        [
            new SettingCardViewModel("Java 选择",
            [
                _autoJavaRow = new ToggleRowViewModel("自动选择 Java", string.IsNullOrWhiteSpace(config.JavaPath)),
                _javaPathRow = new TextRowViewModel(
                    "手动指定 Java",
                    "例如 C:\\Program Files\\Java\\jdk-21\\bin\\javaw.exe",
                    config.JavaPath),
                new TextLineRowViewModel("填写手动路径后立即生效并优先使用；开启自动选择会清空手动路径，由启动服务按版本要求挑选 Java。")
            ]),
            new SettingCardViewModel("已检测的 Java",
            [
                _javaDetectedRow = new MutableInfoRowViewModel("检测结果", "正在检测…"),
                new ButtonsRowViewModel(
                [
                    new SettingButtonViewModel("重新检测 Java", "refresh", true, () => _ = RefreshJavaListAsync()),
                    new SettingButtonViewModel("打开 Java 目录", "package", false, () => OpenFolder(
                        Path.GetDirectoryName(config.JavaPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))),
                ]),
                new TextLineRowViewModel("自动选择依据游戏版本要求挑选最合适的 Java；检测结果每次启动时也会刷新。")
            ]),
        ]);

        _sections["游戏管理"] = new SettingsSectionViewModel("游戏管理",
        [
            new SettingCardViewModel("下载源",
            [
                _versionListSourceRow = new ComboRowViewModel(
                    "版本列表源",
                    DownloadSourceOptions,
                    DownloadSourceOptions[Math.Clamp(config.VersionListSource, 0, 2)]),
                _fileSourceRow = new ComboRowViewModel(
                    "下载文件源",
                    DownloadSourceOptions,
                    DownloadSourceOptions[Math.Clamp(config.FileSource, 0, 2)]),
                _communitySourceRow = new ComboRowViewModel(
                    "社区资源源",
                    CommunitySourceOptions,
                    CommunitySourceOptions[Math.Clamp(config.CommunitySourceSolution, 0, 2)]),
                _autoDependenciesRow = new ToggleRowViewModel(
                    "自动安装前置",
                    config.CompAutoInstallDependencies),
                _ignoreQuiltRow = new ToggleRowViewModel(
                    "忽略 Quilt",
                    config.CompIgnoreQuilt),
                _quickDownloadRow = new ComboRowViewModel(
                    "快速下载行为",
                    QuickDownloadOptions,
                    QuickDownloadOptions[Math.Clamp(config.QuickDownloadBehavior, 0, 3)]),
                _threadsRow = new ComboRowViewModel(
                    "下载线程数",
                    AddCustom(ThreadOptions, config.DownloadThreads.ToString()),
                    config.DownloadThreads.ToString()),
                _retryRow = new ComboRowViewModel(
                    "下载重试次数",
                    AddCustom(RetryOptions, config.RetryCount.ToString()),
                    config.RetryCount.ToString()),
                _connectionsRow = new ComboRowViewModel(
                    "单文件连接数",
                    AddCustom(ConnectionOptions, config.SingleFileConnections.ToString()),
                    config.SingleFileConnections.ToString()),
                _autoSwitchSlowRow = new ToggleRowViewModel(
                    "速度过慢时自动换源",
                    config.AutoSwitchSlowSource),
                _slowSpeedRow = new ComboRowViewModel(
                    "慢速判定阈值（KB/s）",
                    AddCustom(SlowSpeedOptions, config.SlowSpeedLimitKb.ToString()),
                    config.SlowSpeedLimitKb.ToString()),
                _slowWindowRow = new ComboRowViewModel(
                    "慢速观察窗口（秒）",
                    AddCustom(SlowWindowOptions, config.SlowSpeedSeconds.ToString()),
                    config.SlowSpeedSeconds.ToString()),
                _fixAuthlibRow = new ToggleRowViewModel(
                    "升级部分版本的 Authlib",
                    config.FixAuthlib),
                _autoSelectInstanceRow = new ToggleRowViewModel(
                    "安装新实例后自动选定该实例",
                    config.AutoSelectInstance),
                new TextLineRowViewModel("镜像源（BMCLAPI / mcimirror）适合国内网络；社区资源在 CurseForge API Key 未配置时依赖镜像源兜底。"),
                new TextLineRowViewModel("「下载线程数」是同时下载的文件数；「单文件连接数」是同一文件拆成几段并行拉取（仅 ≥8MB 且服务器支持 Range 时生效）。"),
                new TextLineRowViewModel("开着「速度过慢时自动换源」时：观察窗口内均速低于阈值或完全没有数据，就换下一个候选源续传，不会把重试次数耗在同一个慢源上。")
            ]),
        ]);

        var game = config.GameSettings;
        _sections["游戏内设置"] = new SettingsSectionViewModel("游戏内设置",
        [
            new SettingCardViewModel("总开关",
            [
                _gameSettingsEnabledRow = new ToggleRowViewModel("启用游戏内设置", game.Enabled),
                new TextLineRowViewModel("默认关闭。启用后只在实例首次启动且选择「跟随全局」时写入一次 options.txt；禁用则完全使用游戏与整合包自带的设置。")
            ]),
            new SettingCardViewModel("视频设置",
            [
                _renderDistanceRow = new SliderRowViewModel("视距", 2, 32, 1, game.RenderDistance, " 区块"),
                _simulationDistanceRow = new SliderRowViewModel("模拟距离", 5, 32, 1, game.SimulationDistance, " 区块"),
                _fovRow = new SliderRowViewModel("视角（FOV）", 30, 110, 1, game.Fov, "°"),
                _maxFpsRow = new ComboRowViewModel(
                    "最大帧率", MaxFpsOptions,
                    game.MaxFps >= 260 ? "不限" : Math.Clamp(game.MaxFps, 30, 260).ToString()),
                _vsyncRow = new ToggleRowViewModel("垂直同步", game.VSync),
                _graphicsRow = new ComboRowViewModel("图形质量", GraphicsOptions, GraphicsLabel(game.Graphics)),
                _particlesRow = new ComboRowViewModel("粒子效果", ParticleOptions, ParticleLabel(game.Particles)),
                _cloudsRow = new ToggleRowViewModel("云", game.Clouds),
                _smoothLightingRow = new ToggleRowViewModel("平滑光照", game.SmoothLighting),
                _entityShadowsRow = new ToggleRowViewModel("实体阴影", game.EntityShadows),
                _guiScaleRow = new ComboRowViewModel(
                    "界面尺寸", GuiScaleOptions, GuiScaleOptions[Math.Clamp(game.GuiScale, 0, 4)]),
                _gammaRow = new SliderRowViewModel("亮度", 0, 1, 0.01, game.Gamma, asPercent: true),
                _fovEffectRow = new SliderRowViewModel("视角摇晃", 0, 1, 0.01, game.FovEffectScale, asPercent: true),
                _screenEffectRow = new SliderRowViewModel("屏幕扭曲", 0, 1, 0.01, game.ScreenEffectScale, asPercent: true),
                new TextLineRowViewModel("模拟距离需要 1.18 及以上版本；旧版本会自动忽略该项。")
            ],
            collapsible: true,
            expanded: false),
            new SettingCardViewModel("控制设置",
            [
                _mouseSensitivityRow = new SliderRowViewModel("鼠标灵敏度", 0, 1, 0.01, game.MouseSensitivity, asPercent: true),
                _invertMouseRow = new ToggleRowViewModel("反转鼠标", game.InvertMouse),
                _autoJumpRow = new ToggleRowViewModel("自动跳跃", game.AutoJump),
                _mainHandRow = new ComboRowViewModel("主手", MainHandOptions, game.MainHand == "left" ? "左手" : "右手"),
                new TextLineRowViewModel("这些值只在首次启动写入一次，之后以你在游戏内修改的设置为准。")
            ],
            collapsible: true,
            expanded: false),
            new SettingCardViewModel("音乐和声音",
            [
                _masterVolumeRow = new SliderRowViewModel("主音量", 0, 1, 0.01, game.MasterVolume, asPercent: true),
                _musicVolumeRow = new SliderRowViewModel("音乐", 0, 1, 0.01, game.MusicVolume, asPercent: true),
                _recordVolumeRow = new SliderRowViewModel("音符盒 / 唱片机", 0, 1, 0.01, game.RecordVolume, asPercent: true),
                _weatherVolumeRow = new SliderRowViewModel("天气", 0, 1, 0.01, game.WeatherVolume, asPercent: true),
                _blockVolumeRow = new SliderRowViewModel("方块", 0, 1, 0.01, game.BlockVolume, asPercent: true),
                _hostileVolumeRow = new SliderRowViewModel("敌对生物", 0, 1, 0.01, game.HostileVolume, asPercent: true),
                _neutralVolumeRow = new SliderRowViewModel("中立生物", 0, 1, 0.01, game.NeutralVolume, asPercent: true),
                _playerVolumeRow = new SliderRowViewModel("玩家", 0, 1, 0.01, game.PlayerVolume, asPercent: true),
                _ambientVolumeRow = new SliderRowViewModel("环境", 0, 1, 0.01, game.AmbientVolume, asPercent: true),
                _voiceVolumeRow = new SliderRowViewModel("语音", 0, 1, 0.01, game.VoiceVolume, asPercent: true),
            ],
            collapsible: true,
            expanded: false),
            new SettingCardViewModel("聊天设置",
            [
                _chatOpacityRow = new SliderRowViewModel("聊天不透明度", 0, 1, 0.01, game.ChatOpacity, asPercent: true),
                _chatScaleRow = new SliderRowViewModel("聊天缩放", 0.5, 1, 0.01, game.ChatScale, asPercent: true),
                _chatWidthRow = new SliderRowViewModel("聊天宽度", 0.5, 1, 0.01, game.ChatWidth, asPercent: true),
                _chatHeightFocusedRow = new SliderRowViewModel("聊天高度（展开）", 0, 1, 0.01, game.ChatHeightFocused, asPercent: true),
                _chatHeightUnfocusedRow = new SliderRowViewModel("聊天高度（收起）", 0, 1, 0.01, game.ChatHeightUnfocused, asPercent: true),
                _chatVisibilityRow = new ComboRowViewModel(
                    "聊天显示", ChatVisibilityOptions, ChatVisibilityOptions[Math.Clamp(game.ChatVisibility, 0, 2)]),
                _chatColorsRow = new ToggleRowViewModel("聊天颜色", game.ChatColors),
                _chatLinksRow = new ToggleRowViewModel("聊天链接", game.ChatLinks),
            ],
            collapsible: true,
            expanded: false),
            new SettingCardViewModel("辅助功能",
            [
                _narratorRow = new ComboRowViewModel(
                    "字幕", NarratorOptions, NarratorOptions[Math.Clamp(game.Narrator, 0, 3)]),
                _reducedMotionRow = new ToggleRowViewModel("减少动态效果", game.ReducedMotion),
                _forceUnicodeFontRow = new ToggleRowViewModel("强制使用 Unicode 字体", game.ForceUnicodeFont),
                _hideSplashTextsRow = new ToggleRowViewModel("隐藏闪烁标语", game.HideSplashTexts),
            ],
            collapsible: true,
            expanded: false),
            new SettingCardViewModel("语言",
            [
                _languageRow = new ComboRowViewModel("游戏语言", GameLanguageLabels, LanguageLabel(game.Language)),
                new TextLineRowViewModel("世界难度、皮肤、资源包与按键绑定保存在世界或游戏内，不属于 options.txt，因此这里不提供修改。")
            ],
            collapsible: true,
            expanded: false),
        ]);

        _sections[PluginWorkshopSectionTitle] = BuildPluginWorkshopSection();

        _sections["个性化"] = new SettingsSectionViewModel("个性化",
        [
            new SettingCardViewModel("外观",
            [
                _themeRow = new ComboRowViewModel(
                    "界面主题",
                    ["浅色", "深色"],
                    config.Theme == "dark" ? "深色" : "浅色"),
                _accentRow = new SwatchesRowViewModel(
                    "主题色",
                    config.AccentColor.Length == 0 ? "default" : config.AccentColor,
                    AccentSwatches.Select(swatch => (swatch.Id, swatch.Color)).ToArray()),
                _animationsRow = new ToggleRowViewModel("启动动画", config.EnableAnimations),
                _pageScalingRow = new ToggleRowViewModel("页面随窗口放大", config.EnablePageScaling),
                new TextLineRowViewModel("主题色与界面主题实时生效；主题色选择「默认」恢复内置配色。"),
                new TextLineRowViewModel("「页面随窗口放大」在高分辨率屏幕上把整页按窗口尺寸等比放大，"
                    + "避免内容缩在中间、四周全是留白；关掉则保持固定的信息密度。")
            ]),
            new SettingCardViewModel("背景图片",
            [
                _backgroundOpacityRow = new SliderRowViewModel(
                    "背景不透明度", 0, 100, 1, config.BackgroundOpacity, "%"),
                new ButtonsRowViewModel(
                [
                    new SettingButtonViewModel("选择背景图片", "image", true, () => _ = PickBackgroundAsync()),
                    new SettingButtonViewModel("清除背景", "close", false, () => SetBackground("")),
                ]),
                _backgroundHintRow = new MutableLogRowViewModel(
                    config.BackgroundImagePath.Length == 0 ? "未设置背景图片。" : "背景图片：" + config.BackgroundImagePath)
            ]),
        ]);

        // 主题色选择：立即换色 + 写配置（SwatchesRow 的初始 Select 不触发 handler，只有用户点击才进来）
        _accentRow!.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SwatchesRowViewModel.SelectedSwatch)
                && _accentRow.SelectedSwatch is { } swatch)
            {
                SetAccent(swatch.Id == "default" ? "" : swatch.ColorHex);
            }
        };

        _backgroundOpacityRow!.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SliderRowViewModel.Value))
            {
                var opacity = (int)Math.Round(_backgroundOpacityRow.Value);
                if (_services.Config.BackgroundOpacity != opacity)
                {
                    _services.Config.BackgroundOpacity = opacity;
                    BackgroundChanged?.Invoke(this, EventArgs.Empty);
                    QueueSave();
                }
            }
        };

        _languageRow = new ComboRowViewModel(
            "界面语言",
            Localization.SupportedLanguages.Select(lang => lang.Label).ToArray(),
            Localization.SupportedLanguages.First(lang => lang.Code == config.UiLanguage).Label);
        _languageRow.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ComboRowViewModel.SelectedOption))
            {
                return;
            }

            var label = _languageRow.SelectedOption as string ?? "";
            var match = Localization.SupportedLanguages.FirstOrDefault(lang => lang.Label == label);
            if (match.Code is { Length: > 0 } code && config.UiLanguage != code)
            {
                config.UiLanguage = code;
                Localization.SetLanguage(code);
                QueueSave();
            }
        };

        _sections["语言"] = new SettingsSectionViewModel("语言",
        [
            new SettingCardViewModel("界面语言",
            [
                _languageRow,
                new TextLineRowViewModel("已支持主界面外壳的中英切换；页面深处的长文案正在逐步国际化。")
            ]),
        ]);

        _sections["其他设置"] = new SettingsSectionViewModel("其他设置",
        [
            new SettingCardViewModel("杂项",
            [
                _closeAfterLaunchRow = new ToggleRowViewModel("启动后关闭启动器", config.CloseLauncherAfterLaunch),
                _minimizeAfterLaunchRow = new ToggleRowViewModel("启动后最小化启动器", config.MinimizeLauncherAfterLaunch),
                _showOutputRow = new ToggleRowViewModel("显示游戏输出", config.ShowGameOutput),
                new TextLineRowViewModel("启动器进程退出后，游戏仍会继续运行。")
            ]),
        ]);

        _sections["关于"] = new SettingsSectionViewModel("关于",
        [
            new SettingCardViewModel("Hyplay Craft Launcher",
            [
                new InfoRowViewModel("当前版本", LaunchService.LauncherVersion),
                new InfoRowViewModel("作者", "@muqiu-pika · @GYT0106"),
                new InfoRowViewModel("开源协议", "Apache-2.0"),
                new TextLineRowViewModel("部分设计参考 PCL-CE，感谢 @龙腾猫跃 以及其他开发者。")
            ]),
            new SettingCardViewModel("获取帮助与源代码",
            [
                new ButtonsRowViewModel(
                [
                    new SettingButtonViewModel(
                        "GitHub 仓库",
                        "package",
                        true,
                        () => OpenUrl(AboutLinks.SourceCode)),
                    new SettingButtonViewModel(
                        "问题反馈",
                        "message",
                        false,
                        () => OpenUrl(AboutLinks.Feedback)),
                ]),
                new TextLineRowViewModel("遇到问题请先检查日志目录中的 launcher.log。")
            ]),
            new SettingCardViewModel("数据目录",
            [
                new InfoRowViewModel("数据目录", _services.Paths.DataDirectory),
                new ButtonsRowViewModel(
                [
                    new SettingButtonViewModel(
                        "打开数据目录",
                        "package",
                        true,
                        () => OpenFolder(_services.Paths.DataDirectory)),
                    new SettingButtonViewModel(
                        "打开日志目录",
                        "scroll-text",
                        false,
                        () => OpenFolder(Path.GetDirectoryName(_services.Logger.LogFilePath) ?? _services.Paths.DataDirectory)),
                ])
            ]),
        ]);

        _sections["检查更新"] = new SettingsSectionViewModel("检查更新",
        [
            new SettingCardViewModel("软件更新",
            [
                new InfoRowViewModel("当前版本", LaunchService.LauncherVersion),
                _autoUpdateRow = new ToggleRowViewModel("启动时自动检测更新", config.AutoCheckUpdates),
                new ButtonsRowViewModel(
                [
                    new SettingButtonViewModel(
                        "检查更新",
                        "refresh",
                        true,
                        () => _ = CheckForUpdateAsync()),
                    new SettingButtonViewModel(
                        "下载更新",
                        "download",
                        false,
                        () => _ = DownloadPendingUpdateAsync()),
                    new SettingButtonViewModel(
                        "安装更新并重启",
                        "rocket",
                        false,
                        () => _ = InstallPendingUpdateAsync()),
                ]),
                _updateStatusRow = new MutableInfoRowViewModel("检查结果", "尚未检查。"),
                new TextLineRowViewModel("优先经加速源检查与下载（EdgeOne / jsDelivr / ghproxy 等多源自动回退），"
                                         + "下载完成 SHA-256 校验后自动替换并重启。")
            ]),
        ]);

        _sections["反馈"] = new SettingsSectionViewModel("反馈",
        [
            new SettingCardViewModel("提交反馈",
            [
                new TextLineRowViewModel("遇到问题或有建议时，请附带日志目录中的 launcher.log 提交反馈。"),
                new ButtonsRowViewModel(
                [
                    new SettingButtonViewModel(
                        "打开日志目录",
                        "scroll-text",
                        true,
                        () => OpenFolder(Path.GetDirectoryName(_services.Logger.LogFilePath) ?? _services.Paths.DataDirectory)),
                    new SettingButtonViewModel(
                        "前往反馈",
                        "message",
                        false,
                        () => OpenUrlOrHint(AboutLinks.Feedback, "未配置反馈地址：请在 AboutLinks.Feedback 填入仓库 issues 地址")),
                ]),
            ]),
        ]);

        _sections["日志"] = new SettingsSectionViewModel("日志",
        [
            new SettingCardViewModel("运行日志",
            [
                new ButtonsRowViewModel(
                [
                    new SettingButtonViewModel(
                        "打开日志目录",
                        "package",
                        true,
                        () => OpenFolder(Path.GetDirectoryName(_services.Logger.LogFilePath) ?? _services.Paths.DataDirectory)),
                    new SettingButtonViewModel(
                        "清理历史日志",
                        "close",
                        false,
                        () => CleanOldLogs()),
                ]),
                _logTailRow = new MutableLogRowViewModel(ReadLogTail()),
            ]),
        ]);

    }

    /// <summary>
    /// 「插件工坊」分区：插件管理面板（下载源选择/启用/禁用/下载/更新/卸载）。
    /// 面板自身订阅 PluginsChanged，安装/卸载/启停后即时刷新，无需重建设置分区；
    /// 下载源（官方源/自定义源）也在面板内选择并即时落盘。
    /// </summary>
    private SettingsSectionViewModel BuildPluginWorkshopSection()
    {
        return new SettingsSectionViewModel(PluginWorkshopSectionTitle,
        [
            new SettingCardViewModel("插件管理",
            [
                new TextLineRowViewModel("联机等功能以插件形式提供：在本页安装并启用插件后，工具页会出现对应入口，点进去即可使用该插件的功能设置页。"),
                new PluginWorkshopRowViewModel(_workshop),
            ]),
        ]);
    }

    /// <summary>关于页/反馈页的外部链接（Hycl 自身仓库；Sponsor 指向上游 PCL-CE 以致谢）。</summary>
    public static class AboutLinks
    {
        public const string SourceCode = "https://github.com/muqiu-pika/Hycl";
        public const string HomePage = "https://github.com/muqiu-pika/Hycl";
        public const string Sponsor = "https://ifdian.net/a/LTCat";
        public const string Feedback = "https://github.com/muqiu-pika/Hycl/issues";
    }

    private LauncherUpdateService? _updateService;

    private LauncherUpdateService UpdateService
        => _updateService ??= new LauncherUpdateService(_services.DownloadClient, _services.Logger, _services.Paths);

    private LauncherUpdateInfo? _pendingUpdate;

    private string? _downloadedUpdatePath;

    private bool _updateBusy;

    /// <summary>发现新版本且下载完成后请求重启安装（主窗口订阅后关闭应用）。</summary>
    public event EventHandler? RestartRequested;

    /// <summary>启动期静默检查的结果回填（自动检测更新）。</summary>
    public void ApplyFoundUpdate(LauncherUpdateInfo? info)
    {
        _pendingUpdate = info;
        _downloadedUpdatePath = null;
        if (_updateStatusRow is null)
        {
            return;
        }

        _updateStatusRow.Value = info is null
            ? $"已是最新版本（{LaunchService.LauncherVersion}）"
            : $"发现新版本 {info.Version}"
              + (string.IsNullOrWhiteSpace(info.Notes) ? "" : $"\n{info.Notes}")
              + "\n点击「下载更新」开始（优先加速源）。";
    }

    private async Task CheckForUpdateAsync()
    {
        if (_updateStatusRow is null || _updateBusy)
        {
            return;
        }

        _updateBusy = true;
        _updateStatusRow.Value = "正在检查…";
        try
        {
            ApplyFoundUpdate(await UpdateService.CheckAsync().ConfigureAwait(true));
        }
        catch (Exception ex)
        {
            _updateStatusRow.Value = $"检查失败：{ex.Message}";
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private async Task DownloadPendingUpdateAsync()
    {
        if (_updateStatusRow is null || _updateBusy)
        {
            return;
        }

        if (_pendingUpdate is null)
        {
            _updateStatusRow.Value = "请先检查更新，发现新版本后再下载。";
            return;
        }

        _updateBusy = true;
        var info = _pendingUpdate;
        var lastReport = 0d;
        try
        {
            _updateStatusRow.Value = "正在下载更新（多源加速）…";
            var progress = new Progress<DownloadByteProgress>(p =>
            {
                if (p.Percentage - lastReport >= 0.01 || p.Percentage >= 1)
                {
                    lastReport = p.Percentage;
                    _updateStatusRow.Value = $"正在下载 {info.Version}… {p.Percentage:P0}（{p.ReceivedBytes / 1024d / 1024d:0.#} MB）";
                }
            });
            _downloadedUpdatePath = await UpdateService.DownloadUpdateAsync(info, progress).ConfigureAwait(true);
            _updateStatusRow.Value = $"下载完成（已通过校验）：{info.AssetFileName}。点击「安装更新并重启」。";
        }
        catch (Exception ex)
        {
            _updateStatusRow.Value = $"下载失败：{ex.Message}";
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private Task InstallPendingUpdateAsync()
    {
        if (_updateStatusRow is null)
        {
            return Task.CompletedTask;
        }

        if (_pendingUpdate is null)
        {
            _updateStatusRow.Value = "请先检查并下载更新。";
            return Task.CompletedTask;
        }

        if (_downloadedUpdatePath is null)
        {
            _updateStatusRow.Value = "请先下载更新包。";
            return Task.CompletedTask;
        }

        try
        {
            UpdateService.InstallUpdate(_downloadedUpdatePath);
            _updateStatusRow.Value = "替换脚本已启动，启动器即将退出并自动完成安装…";
            RestartRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _updateStatusRow.Value = $"安装失败：{ex.Message}";
        }

        return Task.CompletedTask;
    }

    private void CleanOldLogs()
    {
        try
        {
            var logDirectory = Path.GetDirectoryName(_services.Logger.LogFilePath);
            if (string.IsNullOrEmpty(logDirectory) || !Directory.Exists(logDirectory))
            {
                _toast?.Invoke("日志目录不存在");
                return;
            }

            var removed = 0;
            foreach (var file in Directory.EnumerateFiles(logDirectory, "*.log*"))
            {
                if (file.Equals(_services.Logger.LogFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue; // 当前日志保留
                }

                File.Delete(file);
                removed++;
            }

            _toast?.Invoke($"已清理 {removed} 个历史日志");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _toast?.Invoke($"清理日志失败：{ex.Message}");
        }
    }

    private void OpenUrlOrHint(string url, string hint)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            _toast?.Invoke(hint);
            return;
        }

        if (_services.System.OpenUrl(url))
        {
            _toast?.Invoke("已在浏览器打开");
        }
    }

    private void OpenUrl(string url)
    {
        if (_services.System.OpenUrl(url))
        {
            _toast?.Invoke("已在浏览器打开");
        }
        else
        {
            _toast?.Invoke($"无法打开链接：{url}");
        }
    }

    private string ReadLogTail()
    {
        try
        {
            var path = _services.Logger.LogFilePath;
            if (!File.Exists(path))
            {
                return "尚无日志文件。";
            }

            var lines = File.ReadAllLines(path);
            return string.Join(Environment.NewLine, lines.TakeLast(20));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"读取日志失败：{ex.Message}";
        }
    }

    private void OpenFolder(string path)
    {
        if (_services.System.OpenFolder(path))
        {
            _toast?.Invoke($"已打开目录：{path}");
        }
        else
        {
            _toast?.Invoke($"无法打开目录：{path}");
        }
    }

    private static IReadOnlyList<string> AddCustom(IReadOnlyList<string> source, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || source.Contains(value))
        {
            return source;
        }

        var list = source.ToList();
        list.Insert(Math.Min(2, list.Count), value);
        return list;
    }

    /// <summary>构建完成后统一挂接保存逻辑，避免构建期间触发写入。</summary>
    private void WirePersistence()
    {
        foreach (var row in _sections.Values.SelectMany(section => section.Cards).SelectMany(card => card.Rows))
        {
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(ComboRowViewModel.SelectedOption)
                    or nameof(TextRowViewModel.Text)
                    or nameof(ToggleRowViewModel.IsOn))
                {
                    QueueSave();
                }
            };
        }

        // 打开「自动选择 Java」时清空手动路径，否则保存时的手动路径优先规则会让开关看起来无效
        if (_autoJavaRow is not null && _javaPathRow is not null)
        {
            _autoJavaRow.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ToggleRowViewModel.IsOn) && _autoJavaRow.IsOn)
                {
                    _javaPathRow.Text = "";
                }
            };
        }
    }

    private void QueueSave()
    {
        var version = ++_saveVersion;
        _ = SaveAfterDelayAsync(version);
    }

    private async Task SaveAfterDelayAsync(int version)
    {
        await Task.Delay(400).ConfigureAwait(true);
        if (version != _saveVersion)
        {
            return;
        }

        await SaveAsync().ConfigureAwait(true);
    }

    private async Task SaveAsync()
    {
        var config = _services.Config;

        if (_memoryRow?.SelectedOption is { } memory)
        {
            config.MemoryMegabytes = memory == "自动分配" ? 0 : ParseNumber(memory);
        }

        if (_initialMemoryRow?.SelectedOption is { } initialMemory)
        {
            config.InitialMemoryMegabytes = initialMemory == "自动" ? 0 : ParseNumber(initialMemory);
        }

        if (_lockMemoryRow is not null)
        {
            config.LockMemory = _lockMemoryRow.IsOn;
        }

        if (_windowRow?.SelectedOption is { } window)
        {
            var index = Array.IndexOf(WindowOptions, window);
            if (index >= 0)
            {
                config.WindowType = index;
            }
        }

        if (_launcherVisibilityRow?.SelectedOption is { } visibility)
        {
            var index = Array.IndexOf(LauncherVisibilityOptions, visibility);
            if (index >= 0)
            {
                config.LauncherVisibility = LauncherVisibilityValues[index];
            }
        }

        if (_processPriorityRow?.SelectedOption is { } priority)
        {
            var index = Array.IndexOf(ProcessPriorityOptions, priority);
            if (index >= 0)
            {
                config.ProcessPriority = ProcessPriorityValues[index];
            }
        }

        if (_ipStackRow?.SelectedOption is { } ipStack)
        {
            var index = Array.IndexOf(IpStackOptions, ipStack);
            if (index >= 0)
            {
                config.PreferredIpStack = index;
            }
        }

        if (_windowTitleRow is not null)
        {
            config.WindowTitle = _windowTitleRow.Text.Trim();
        }

        if (_typeInfoRow is not null)
        {
            config.TypeInfo = _typeInfoRow.Text.Trim();
        }

        if (_jvmArgsRow is not null)
        {
            config.ExtraJvmArguments = _jvmArgsRow.Text.Trim();
        }

        if (_gameArgsRow is not null)
        {
            config.ExtraGameArguments = _gameArgsRow.Text.Trim();
        }

        if (_preLaunchRow is not null)
        {
            config.PreLaunchCommand = _preLaunchRow.Text.Trim();
        }

        if (_preLaunchWaitRow is not null)
        {
            config.PreLaunchCommandWait = _preLaunchWaitRow.IsOn;
        }

        if (_gameDirectoryRow is not null)
        {
            config.GameDirectory = _gameDirectoryRow.Text.Trim();
        }

        if (_javaPathRow is { } javaPathRow)
        {
            // 手动路径优先：填了就立即生效（与「自动选择 Java」默认开启无关），
            // 否则默认开启的开关会把用户刚填的路径静默清空，表现为「手动指定无效」。
            var manualPath = javaPathRow.Text.Trim();
            config.JavaPath = manualPath;
            if (manualPath.Length > 0 && _autoJavaRow is { IsOn: true })
            {
                _autoJavaRow.IsOn = false;
            }
        }
        else if (_autoJavaRow is { IsOn: true })
        {
            config.JavaPath = "";
        }

        if (_versionListSourceRow?.SelectedOption is { } versionListSource)
        {
            var index = Array.IndexOf(DownloadSourceOptions, versionListSource);
            if (index >= 0)
            {
                config.VersionListSource = index;
            }
        }

        if (_fileSourceRow?.SelectedOption is { } fileSource)
        {
            var index = Array.IndexOf(DownloadSourceOptions, fileSource);
            if (index >= 0)
            {
                config.FileSource = index;
            }
        }

        if (_communitySourceRow?.SelectedOption is { } communitySource)
        {
            var index = Array.IndexOf(CommunitySourceOptions, communitySource);
            if (index >= 0)
            {
                config.CommunitySourceSolution = index;
            }
        }

        if (_autoDependenciesRow is not null)
        {
            config.CompAutoInstallDependencies = _autoDependenciesRow.IsOn;
        }

        if (_ignoreQuiltRow is not null)
        {
            config.CompIgnoreQuilt = _ignoreQuiltRow.IsOn;
        }

        if (_quickDownloadRow?.SelectedOption is { } quickDownload)
        {
            var index = Array.IndexOf(QuickDownloadOptions, quickDownload);
            if (index >= 0)
            {
                config.QuickDownloadBehavior = index;
            }
        }

        if (_fixAuthlibRow is not null)
        {
            config.FixAuthlib = _fixAuthlibRow.IsOn;
            _services.Installer.FixAuthlibEnabled = config.FixAuthlib;
        }

        if (_autoSelectInstanceRow is not null)
        {
            config.AutoSelectInstance = _autoSelectInstanceRow.IsOn;
        }

        _logTailRow?.Reload(ReadLogTail);

        if (_threadsRow?.SelectedOption is { } threads)
        {
            config.DownloadThreads = ParseNumber(threads);
        }

        if (_retryRow?.SelectedOption is { } retry)
        {
            config.RetryCount = ParseNumber(retry);
        }

        if (_connectionsRow?.SelectedOption is { } connections)
        {
            config.SingleFileConnections = ParseNumber(connections);
        }

        if (_autoSwitchSlowRow is not null)
        {
            config.AutoSwitchSlowSource = _autoSwitchSlowRow.IsOn;
        }

        if (_slowSpeedRow?.SelectedOption is { } slowSpeed)
        {
            config.SlowSpeedLimitKb = ParseNumber(slowSpeed);
        }

        if (_slowWindowRow?.SelectedOption is { } slowWindow)
        {
            config.SlowSpeedSeconds = ParseNumber(slowWindow);
        }

        // 下载调优立即生效：下一次下载就用新参数，不需要重启启动器
        config.Normalize();
        _services.DownloadClient.ApplyTuning(Download.DownloadTuning.FromConfig(config));

        if (_autoUpdateRow is not null)
        {
            config.AutoCheckUpdates = _autoUpdateRow.IsOn;
        }

        if (_themeRow?.SelectedOption is { } theme)
        {
            var newTheme = theme == "深色" ? "dark" : "light";
            if (config.Theme != newTheme)
            {
                config.Theme = newTheme;
                ThemeChanged?.Invoke(this, newTheme);
            }
        }

        // 主题色与背景：交互时已写配置并发事件，这里只兜底同步一次
        if (_accentRow?.SelectedSwatch is { } swatch)
        {
            var accent = swatch.Id == "default" ? "" : swatch.ColorHex;
            config.AccentColor = accent;
        }

        if (_backgroundOpacityRow is not null)
        {
            config.BackgroundOpacity = (int)Math.Round(_backgroundOpacityRow.Value);
        }

        if (_closeAfterLaunchRow is not null)
        {
            config.CloseLauncherAfterLaunch = _closeAfterLaunchRow.IsOn;
        }

        if (_minimizeAfterLaunchRow is not null)
        {
            config.MinimizeLauncherAfterLaunch = _minimizeAfterLaunchRow.IsOn;
        }

        if (_showOutputRow is not null)
        {
            config.ShowGameOutput = _showOutputRow.IsOn;
        }

        if (_animationsRow is not null)
        {
            config.EnableAnimations = _animationsRow.IsOn;
        }

        if (_pageScalingRow is not null && config.EnablePageScaling != _pageScalingRow.IsOn)
        {
            config.EnablePageScaling = _pageScalingRow.IsOn;
            // 立即生效：主窗口订阅该事件后重新应用缩放层，无需重启启动器
            PageScalingChanged?.Invoke(this, config.EnablePageScaling);
        }

        // 游戏内设置：首启动写入 options.txt 的取值
        var gameSettings = config.GameSettings;
        if (_gameSettingsEnabledRow is not null)
        {
            gameSettings.Enabled = _gameSettingsEnabledRow.IsOn;
        }

        if (_renderDistanceRow is not null)
        {
            gameSettings.RenderDistance = (int)Math.Round(_renderDistanceRow.Value);
        }

        if (_simulationDistanceRow is not null)
        {
            gameSettings.SimulationDistance = (int)Math.Round(_simulationDistanceRow.Value);
        }

        if (_fovRow is not null)
        {
            gameSettings.Fov = (int)Math.Round(_fovRow.Value);
        }

        if (_guiScaleRow?.SelectedOption is { } guiScale)
        {
            gameSettings.GuiScale = ParseNumber(guiScale);
        }

        if (_maxFpsRow?.SelectedOption is { } maxFps)
        {
            gameSettings.MaxFps = maxFps == "不限" ? 260 : ParseNumber(maxFps);
        }

        if (_vsyncRow is not null)
        {
            gameSettings.VSync = _vsyncRow.IsOn;
        }

        if (_graphicsRow?.SelectedOption is { } graphics)
        {
            gameSettings.Graphics = graphics switch
            {
                "流畅" => "fast",
                "绚丽" => "fabulous",
                _ => "fancy"
            };
        }

        if (_particlesRow?.SelectedOption is { } particles)
        {
            gameSettings.Particles = particles == "全部" ? "all" : particles == "减少" ? "decreased" : "minimal";
        }

        if (_cloudsRow is not null)
        {
            gameSettings.Clouds = _cloudsRow.IsOn;
        }

        if (_smoothLightingRow is not null)
        {
            gameSettings.SmoothLighting = _smoothLightingRow.IsOn;
        }

        if (_entityShadowsRow is not null)
        {
            gameSettings.EntityShadows = _entityShadowsRow.IsOn;
        }

        if (_gammaRow is not null)
        {
            gameSettings.Gamma = _gammaRow.Value;
        }

        if (_fovEffectRow is not null)
        {
            gameSettings.FovEffectScale = _fovEffectRow.Value;
        }

        if (_screenEffectRow is not null)
        {
            gameSettings.ScreenEffectScale = _screenEffectRow.Value;
        }

        if (_mouseSensitivityRow is not null)
        {
            gameSettings.MouseSensitivity = _mouseSensitivityRow.Value;
        }

        if (_invertMouseRow is not null)
        {
            gameSettings.InvertMouse = _invertMouseRow.IsOn;
        }

        if (_autoJumpRow is not null)
        {
            gameSettings.AutoJump = _autoJumpRow.IsOn;
        }

        if (_mainHandRow?.SelectedOption is { } mainHand)
        {
            gameSettings.MainHand = mainHand == "左手" ? "left" : "right";
        }

        if (_masterVolumeRow is not null)
        {
            gameSettings.MasterVolume = _masterVolumeRow.Value;
        }

        if (_musicVolumeRow is not null)
        {
            gameSettings.MusicVolume = _musicVolumeRow.Value;
        }

        if (_recordVolumeRow is not null)
        {
            gameSettings.RecordVolume = _recordVolumeRow.Value;
        }

        if (_weatherVolumeRow is not null)
        {
            gameSettings.WeatherVolume = _weatherVolumeRow.Value;
        }

        if (_blockVolumeRow is not null)
        {
            gameSettings.BlockVolume = _blockVolumeRow.Value;
        }

        if (_hostileVolumeRow is not null)
        {
            gameSettings.HostileVolume = _hostileVolumeRow.Value;
        }

        if (_neutralVolumeRow is not null)
        {
            gameSettings.NeutralVolume = _neutralVolumeRow.Value;
        }

        if (_playerVolumeRow is not null)
        {
            gameSettings.PlayerVolume = _playerVolumeRow.Value;
        }

        if (_ambientVolumeRow is not null)
        {
            gameSettings.AmbientVolume = _ambientVolumeRow.Value;
        }

        if (_voiceVolumeRow is not null)
        {
            gameSettings.VoiceVolume = _voiceVolumeRow.Value;
        }

        if (_chatOpacityRow is not null)
        {
            gameSettings.ChatOpacity = _chatOpacityRow.Value;
        }

        if (_chatScaleRow is not null)
        {
            gameSettings.ChatScale = _chatScaleRow.Value;
        }

        if (_chatWidthRow is not null)
        {
            gameSettings.ChatWidth = _chatWidthRow.Value;
        }

        if (_chatHeightFocusedRow is not null)
        {
            gameSettings.ChatHeightFocused = _chatHeightFocusedRow.Value;
        }

        if (_chatHeightUnfocusedRow is not null)
        {
            gameSettings.ChatHeightUnfocused = _chatHeightUnfocusedRow.Value;
        }

        if (_chatVisibilityRow?.SelectedOption is { } chatVisibility)
        {
            gameSettings.ChatVisibility = chatVisibility switch
            {
                "仅命令" => 1,
                "隐藏" => 2,
                _ => 0
            };
        }

        if (_chatColorsRow is not null)
        {
            gameSettings.ChatColors = _chatColorsRow.IsOn;
        }

        if (_chatLinksRow is not null)
        {
            gameSettings.ChatLinks = _chatLinksRow.IsOn;
        }

        if (_narratorRow?.SelectedOption is { } narrator)
        {
            gameSettings.Narrator = narrator switch
            {
                "全部" => 1,
                "仅聊天" => 2,
                "仅系统" => 3,
                _ => 0
            };
        }

        if (_reducedMotionRow is not null)
        {
            gameSettings.ReducedMotion = _reducedMotionRow.IsOn;
        }

        if (_forceUnicodeFontRow is not null)
        {
            gameSettings.ForceUnicodeFont = _forceUnicodeFontRow.IsOn;
        }

        if (_hideSplashTextsRow is not null)
        {
            gameSettings.HideSplashTexts = _hideSplashTextsRow.IsOn;
        }

        if (_languageRow?.SelectedOption is { } language)
        {
            gameSettings.Language = LanguageCode(language);
        }

        gameSettings.Normalize();

        // 插件下载源已迁移到插件工坊面板内选择（官方源/自定义源），随修改即时落盘
        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
    }

    private static int ParseNumber(string text)
    {
        var digits = new string(text.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var value) ? value : 0;
    }

    [RelayCommand]
    private void SelectSection(NavItemViewModel? item) => SelectedSection = item;
}
