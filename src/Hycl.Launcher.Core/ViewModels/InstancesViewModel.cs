using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hycl.Launcher.Core.Config;
using Hycl.Launcher.Core.Download;
using Hycl.Launcher.Core.Game;
using Hycl.Launcher.Core.Game.Comp;
using Hycl.Launcher.Core.Services;
using Hycl.Launcher.Core.ViewModels.Pages;

namespace Hycl.Launcher.Core.ViewModels;

/// <summary>
/// 导入前展示的整合包文件项：required 强制安装（勾选框禁用），optional 由用户勾选。
/// 对应 PCL-CE 安装前逐个询问「下载 / 跳过」的清单。
/// </summary>
public sealed partial class ModpackFileOption : ObservableObject
{
    public required long FileId { get; init; }

    /// <summary>展示名（优先 CurseForge displayName，回退文件名）。</summary>
    public required string Name { get; init; }

    public string FileName { get; init; } = "";

    public string Info { get; init; } = "";

    public bool IsRequired { get; init; }

    public bool CanToggle => !IsRequired;

    public string BadgeText => IsRequired ? "必需" : "可选";

    public bool HasFileName => FileName.Length > 0 && !FileName.Equals(Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>勾选状态：required 恒为勾选；optional 默认勾选（与 PCL-CE 默认按钮「下载」一致）。</summary>
    [ObservableProperty]
    private bool _isSelected = true;
}

/// <summary>
/// 版本管理页「文件夹列表」中的游戏文件夹：Name 为展示名（官方 .minecraft 显示为
/// 「官方启动器文件夹」），DisplayPath 带结尾分隔符，IsActive 标记当前正在使用的文件夹。
/// </summary>
public sealed partial class InstanceFolderItem : ObservableObject
{
    public required string Path { get; init; }

    public required string Name { get; init; }

    /// <summary>右键菜单「从列表移除」绑定的命令（由 InstancesViewModel 注入）。</summary>
    public ICommand? RemoveCommand { get; init; }

    public string DisplayPath => Path.EndsWith(System.IO.Path.DirectorySeparatorChar)
        ? Path
        : Path + System.IO.Path.DirectorySeparatorChar;

    [ObservableProperty]
    private bool _isActive;
}

/// <summary>
/// 版本管理：实例列表、切换当前实例、实例设置（名称/备注/隔离/内存/JVM/窗口/Java）、
/// 复制、重命名、删除与目录入口。
/// </summary>
public sealed partial class InstancesViewModel : ObservableObject, IPageLifecycle
{
    private readonly LauncherServices _services;
    private readonly InstallTaskViewModel _installTask;
    private bool _suppressEditorReload;
    private CancellationTokenSource? _savesCts;
    private int _savesGeneration;

    public InstancesViewModel(LauncherServices services, InstallTaskViewModel installTask)
    {
        _services = services;
        _installTask = installTask;
        Instances.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasInstances));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(InstanceCountText));
            RebuildVisibleInstances();
            NotifyInstancesPagerState();
        };
        Folders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFolders));
        Saves.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSaves));
            OnPropertyChanged(nameof(SavesTitleText));
            RebuildVisibleSaves();
            NotifySavesPagerState();
        };
        ModpackFileOptions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasModpackFileOptions));
            OnPropertyChanged(nameof(ModpackFileSummary));
        };
        Files = new InstanceFilesViewModel(services);
        Files.DownloadRequested = type =>
        {
            // 版本号必须规整成纯 MC 版本（实例 id 可能是 1.20.1-fabric 这类带加载器名的合并版本），
            // 加载器单独通过 loaderLabel 传给下载页的「加载器」筛选，不混进版本号。
            // 规整失败（旧导入实例的版本字段是整合包名）传空 → 下载页回退「全部版本」，
            // 绝不把包名当 MC 版本传下去污染筛选。
            var rawVersion = SelectedGameVersion;
            var cleanVersion = MinecraftVersionGuesser.Normalize(rawVersion) ?? "";
            DownloadResourceRequested?.Invoke(
                type,
                cleanVersion,
                SelectedLoaderLabel,
                SelectedInstance?.Id ?? "");
        };
        Export = new InstanceExportViewModel(services, message => StatusMessage = message);
        Servers = new InstanceServersViewModel(services, message => StatusMessage = message);
        Files.InstancePickRequested = () =>
            StatusMessage = "请在左侧版本列表中选择已安装加载器（Forge / Fabric / NeoForge 等）的实例，再从该实例进入资源管理。";
    }

    /// <summary>
    /// 从资源列表进入下载页（由主窗口接线）：携带当前实例的版本号/加载器/实例 Id，
    /// 让下载页自动选中对应类别并套用兼容筛选。
    /// </summary>
    public Action<CompResourceType, string, string, string>? DownloadResourceRequested { get; set; }

    public ObservableCollection<MinecraftInstance> Instances { get; } = new();

    /// <summary>实例列表每页渲染条数：外层 ScrollViewer&gt;StackPanel 使 ListBox 虚拟化失效，
    /// 跨文件夹搜索会聚合所有文件夹实例，全量实例化会拖慢版本页（对齐存档 50/页）。</summary>
    public const int InstancesPageSize = 50;

    /// <summary>当前页渲染的实例子集（XAML 绑定此集合；Instances 保留过滤后全集供计数与选中）。</summary>
    public ObservableCollection<MinecraftInstance> VisibleInstances { get; } = new();

    /// <summary>实例列表当前页码（1 起始）。</summary>
    private int _instancesPage = 1;

    public int InstancesTotalPages => Math.Max(1, (int)Math.Ceiling(Instances.Count / (double)InstancesPageSize));

    public bool InstancesPagerVisible => Instances.Count > InstancesPageSize;

    public bool CanGoPrevInstancesPage => _instancesPage > 1;

    public bool CanGoNextInstancesPage => _instancesPage < InstancesTotalPages;

    public string InstancesPageText => $"第 {_instancesPage} / {InstancesTotalPages} 页";

    private void RebuildVisibleInstances()
    {
        if (_instancesPage > InstancesTotalPages)
        {
            _instancesPage = InstancesTotalPages;
        }

        VisibleInstances.Clear();
        var start = (_instancesPage - 1) * InstancesPageSize;
        var count = Math.Min(InstancesPageSize, Instances.Count - start);
        for (var i = start; i < start + count; i++)
        {
            VisibleInstances.Add(Instances[i]);
        }
    }

    private void NotifyInstancesPagerState()
    {
        OnPropertyChanged(nameof(InstancesTotalPages));
        OnPropertyChanged(nameof(InstancesPageText));
        OnPropertyChanged(nameof(CanGoPrevInstancesPage));
        OnPropertyChanged(nameof(CanGoNextInstancesPage));
        OnPropertyChanged(nameof(InstancesPagerVisible));
    }

    [RelayCommand]
    private void GoPrevInstancesPage()
    {
        if (!CanGoPrevInstancesPage)
        {
            return;
        }

        _instancesPage--;
        RebuildVisibleInstances();
        NotifyInstancesPagerState();
    }

    [RelayCommand]
    private void GoNextInstancesPage()
    {
        if (!CanGoNextInstancesPage)
        {
            return;
        }

        _instancesPage++;
        RebuildVisibleInstances();
        NotifyInstancesPagerState();
    }

    /// <summary>「文件夹列表」：已添加的游戏文件夹，点击切换当前游戏目录。</summary>
    public ObservableCollection<InstanceFolderItem> Folders { get; } = new();

    public bool HasFolders => Folders.Count > 0;

    [ObservableProperty]
    private InstanceFolderItem? _selectedFolder;

    /// <summary>文件夹下拉菜单是否展开。</summary>
    [ObservableProperty]
    private bool _isFolderMenuOpen;

    /// <summary>搜索框是否展开。</summary>
    [ObservableProperty]
    private bool _isSearchOpen;

    /// <summary>实例搜索关键字（匹配名称/版本/加载器/文件夹名）。</summary>
    [ObservableProperty]
    private string _searchText = "";

    /// <summary>是否跨文件夹搜索（仅在有关键字时生效）。</summary>
    [ObservableProperty]
    private bool _isCrossFolderSearch;

    /// <summary>当前文件夹展示名/路径（文件夹下拉按钮上显示）。</summary>
    public string ActiveFolderName => Folders.FirstOrDefault(x => x.IsActive)?.Name ?? "选择文件夹";

    public string ActiveFolderPath => Folders.FirstOrDefault(x => x.IsActive)?.DisplayPath ?? "";

    /// <summary>当前文件夹扫描结果（搜索/过滤前的完整列表）。</summary>
    private List<MinecraftInstance> _activeInstances = new();

    /// <summary>跨文件夹搜索结果缓存（仅在搜索时扫描其它文件夹）。</summary>
    private List<MinecraftInstance> _crossFolderInstances = new();

    private CancellationTokenSource? _searchDebounceCts;

    private int _searchGeneration;

    /// <summary>正在按实例所属文件夹自动切换，避免选中事件递归触发。</summary>
    private bool _switchingForInstance;

    /// <summary>切换文件夹期间抑制 OnSelectedFolderChanged 的重复触发。</summary>
    private bool _suppressFolderSwitch;

    /// <summary>当前游戏文件夹发生变化（供启动页等同步重扫实例）。</summary>
    public event EventHandler? FolderChanged;

    [ObservableProperty]
    private MinecraftInstance? _selectedInstance;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private bool _isConfirmingDelete;

    [ObservableProperty]
    private string _statusMessage = "";

    /// <summary>由 UI 层注入的文件夹选择器（取消返回 null）。</summary>
    public Func<string?, Task<string?>>? FolderPicker { get; set; }

    /// <summary>由 UI 层注入的整合包文件选择器（.zip / .mrpack / .rar，取消返回 null）。</summary>
    public Func<string?, Task<string?>>? ModpackFilePicker { get; set; }

    /// <summary>导入整合包的进度（0-100）。</summary>
    [ObservableProperty]
    private double _importPercentage;

    /// <summary>导入整合包当前阶段文字。</summary>
    [ObservableProperty]
    private string _importStageText = "";

    [ObservableProperty]
    private bool _isImporting;

    private string? _pendingImportPath;

    /// <summary>待导入整合包声明的 MC 版本，用于任务图标（解析不到时为 null）。</summary>
    private string? _pendingImportGameVersion;

    private bool _isImportDialog;

    /// <summary>导入前可选项清单（CurseForge：required 禁勾，optional 默认勾选）。</summary>
    public ObservableCollection<ModpackFileOption> ModpackFileOptions { get; } = new();

    public bool HasModpackFileOptions => ModpackFileOptions.Count > 0;

    public string ModpackFileSummary => ModpackFileOptions.Count == 0
        ? ""
        : $"共 {ModpackFileOptions.Count} 个文件：必需 {ModpackFileOptions.Count(o => o.IsRequired)} 个（强制安装），可选 {ModpackFileOptions.Count(o => !o.IsRequired)} 个";

    /// <summary>正在拉取清单文件元数据（网络请求期间禁用清单区并给出提示）。</summary>
    [ObservableProperty]
    private bool _isLoadingModpackFiles;

    [ObservableProperty]
    private string _modpackFileLoadError = "";

    public bool HasModpackFileLoadError => ModpackFileLoadError.Length > 0;

    /// <summary>本次导入是否允许用户选择 optional（CurseForge 且有 optional 文件）。</summary>
    private bool _hasOptionalSelection;

    partial void OnModpackFileLoadErrorChanged(string value)
        => OnPropertyChanged(nameof(HasModpackFileLoadError));

    /// <summary>取消当前整合包导入（会清理临时文件并回滚本次新建的实例目录）。</summary>
    [RelayCommand]
    private void CancelImport()
    {
        if (!IsImporting)
        {
            return;
        }

        ImportStageText = "正在取消导入…";
        _installTask.Cancel();
    }

    /// <summary>Java 可执行文件选择器：返回 javaw.exe / java 的完整文件路径（由 UI 层注入）。</summary>
    public Func<string?, Task<string?>>? JavaFilePicker { get; set; }

    public bool HasInstances => Instances.Count > 0;

    public bool IsEmpty => Instances.Count == 0;

    public string InstanceCountText => IsSearching
        ? $"找到 {Instances.Count} 个实例"
        : Instances.Count == 0
            ? "暂无已安装版本"
            : $"共 {Instances.Count} 个版本";

    private bool IsSearching => SearchText.Trim().Length > 0;

    public string SelectedName => SelectedInstance?.Name ?? "未选择版本";

    public string SelectedDescription => SelectedInstance?.Description ?? "选择左侧版本查看设置";

    public string SelectedPath => SelectedInstance?.Directory ?? "";

    public string SelectedGameVersion => SelectedInstance?.GameVersion ?? "";

    public string SelectedLoaderLabel => SelectedInstance?.Loader ?? "";

    public string SelectedIconKey => SelectedInstance?.IconKey ?? "generic";

    public bool SelectedHasBitmapIcon => SelectedInstance?.HasBitmapIcon ?? false;

    public bool SelectedUsesFallbackIcon => SelectedInstance?.UsesFallbackIcon ?? true;

    public string SelectedTypeLabel => SelectedInstance is null ? "" : InstanceDisplay.TypeLabel(SelectedInstance);

    public string SelectedLaunchCountText => SelectedInstance?.LaunchCountText ?? "0 次";

    public string SelectedLastWrite => SelectedInstance is null ? "" : InstanceDisplay.LastWriteText(SelectedInstance);

    public bool CanManage => SelectedInstance is not null;

    public bool IsSelectedCurrent => SelectedInstance is not null &&
                                     SelectedInstance.Id.Equals(_services.Config.SelectedVersion, StringComparison.OrdinalIgnoreCase);

    public bool CanSetCurrent => !IsSelectedCurrent;

    /// <summary>实例内容根目录：隔离时是实例目录，否则是游戏根目录。</summary>
    public string ContentRoot => SelectedInstance is null
        ? ""
        : InstanceManager.GetContentRoot(
            _services.Config.EffectiveGameDirectory,
            SelectedInstance.Id,
            EditorVersionIsolation);

    public string ModsDirectory => SelectedInstance is null ? "" : Path.Combine(ContentRoot, "mods");

    public string ResourcePacksDirectory => SelectedInstance is null ? "" : Path.Combine(ContentRoot, "resourcepacks");

    public string ShaderPacksDirectory => SelectedInstance is null ? "" : Path.Combine(ContentRoot, "shaderpacks");

    public string DataPacksDirectory => SelectedInstance is null ? "" : Path.Combine(ContentRoot, "datapacks");

    public string SchematicsDirectory => SelectedInstance is null ? "" : Path.Combine(ContentRoot, "schematics");

    public string ScreenshotsDirectory => SelectedInstance is null ? "" : Path.Combine(ContentRoot, "screenshots");

    public string SavesDirectory => SelectedInstance is null
        ? ""
        : string.IsNullOrWhiteSpace(EditorSavesDirectory)
            ? Path.Combine(ContentRoot, "saves")
            : EditorSavesDirectory;

    // ------------------------- 本地存档（列表 / 复制 / 删除 / 打开目录） -------------------------

    /// <summary>当前实例存档目录下的存档（随选中实例、隔离开关与独立存档目录变化重载）。</summary>
    public ObservableCollection<LocalSaveInfo> Saves { get; } = new();

    /// <summary>存档列表每页渲染条数（对齐 PCL-CE/HMCL 分页；存档行虽轻，重度玩家数百存档仍会拖慢实例页）。</summary>
    public const int SavesPageSize = 50;

    /// <summary>当前页渲染的存档子集（XAML 绑定此集合；Saves 保留全集用于计数与批量语义）。</summary>
    public ObservableCollection<LocalSaveInfo> VisibleSaves { get; } = new();

    /// <summary>存档当前页码（1 起始）。</summary>
    private int _savesPage = 1;

    public int SavesTotalPages => Math.Max(1, (int)Math.Ceiling(Saves.Count / (double)SavesPageSize));

    public bool SavesPagerVisible => Saves.Count > SavesPageSize;

    public bool CanGoPrevSavesPage => _savesPage > 1;

    public bool CanGoNextSavesPage => _savesPage < SavesTotalPages;

    public string SavesPageText => $"第 {_savesPage} / {SavesTotalPages} 页";

    private void RebuildVisibleSaves()
    {
        if (_savesPage > SavesTotalPages)
        {
            _savesPage = SavesTotalPages;
        }

        VisibleSaves.Clear();
        var start = (_savesPage - 1) * SavesPageSize;
        var count = Math.Min(SavesPageSize, Saves.Count - start);
        for (var i = start; i < start + count; i++)
        {
            VisibleSaves.Add(Saves[i]);
        }
    }

    private void NotifySavesPagerState()
    {
        OnPropertyChanged(nameof(SavesTotalPages));
        OnPropertyChanged(nameof(SavesPageText));
        OnPropertyChanged(nameof(CanGoPrevSavesPage));
        OnPropertyChanged(nameof(CanGoNextSavesPage));
        OnPropertyChanged(nameof(SavesPagerVisible));
    }

    [RelayCommand]
    private void GoPrevSavesPage()
    {
        if (!CanGoPrevSavesPage)
        {
            return;
        }

        _savesPage--;
        RebuildVisibleSaves();
        NotifySavesPagerState();
    }

    [RelayCommand]
    private void GoNextSavesPage()
    {
        if (!CanGoNextSavesPage)
        {
            return;
        }

        _savesPage++;
        RebuildVisibleSaves();
        NotifySavesPagerState();
    }

    public bool HasSaves => Saves.Count > 0;

    public string SavesTitleText => Saves.Count == 0 ? "本地存档" : $"本地存档（{Saves.Count}）";

    public string SavesEmptyText => SelectedInstance is null
        ? "选择左侧版本后查看本地存档。"
        : string.IsNullOrWhiteSpace(SavesDirectory)
            ? "存档目录无效，请检查实例设置。"
            : "该目录下没有存档。";

    [ObservableProperty]
    private bool _isLoadingSaves;

    // ------------------------- 实例管理分区（对应 PCL-CE PageInstanceLeft） -------------------------

    /// <summary>当前分区键：overview/setup/modify/export/saves/screenshots/mods/resourcepacks/shaderpacks/schematics/servers。</summary>
    private string _sectionKey = "overview";

    /// <summary>
    /// 分区内容待重建：跟随下载页分类时版本页可能不在前台（实例列表已 Suspend），
    /// 此时只记下分区、不扫目录，等回到版本页由 Activate 统一重建。
    /// </summary>
    private bool _sectionContentPending;

    /// <summary>
    /// 下载页选中的资源类别对应的分区键，等待「有可用实例」时落位：
    /// 跟随请求到达时如果还没选实例（或该分区在当前实例上不可见），先记在这里，
    /// 等实例就绪/能力刷新后再切过去，避免用户下载完资源回来发现分区没跟上。
    /// </summary>
    private string? _pendingSectionKey;

    public string InstanceSectionKey => _sectionKey;

    public bool IsOverviewSection => _sectionKey == "overview";

    public bool IsSetupSection => _sectionKey == "setup";

    public bool IsModifySection => _sectionKey == "modify";

    public bool IsExportSection => _sectionKey == "export";

    public bool IsSavesSection => _sectionKey == "saves";

    public bool IsScreenshotsSection => _sectionKey == "screenshots";

    public bool IsModsSection => _sectionKey == "mods";

    public bool IsResourcePacksSection => _sectionKey == "resourcepacks";

    public bool IsShaderPacksSection => _sectionKey == "shaderpacks";

    public bool IsDataPacksSection => _sectionKey == "datapacks";

    public bool IsSchematicsSection => _sectionKey == "schematics";

    public bool IsFilesSection => _sectionKey is "screenshots" or "mods" or "resourcepacks" or "shaderpacks"
        or "datapacks" or "schematics";

    public bool IsServersSection => _sectionKey == "servers";

    /// <summary>
    /// 当前实例是否具备模组加载能力（对应 PCL-CE 的 McInstance.Modable）：
    /// 只有 Forge/NeoForge/Cleanroom/Fabric/Quilt/Legacy Fabric/LiteLoader 这类真正的加载器才算，
    /// 原版与「只装了 OptiFine」的实例都不显示「模组」分区。
    /// </summary>
    [ObservableProperty]
    private bool _supportsMods;

    /// <summary>
    /// 当前实例是否能加载光影：OptiFine 本体，或 mods 里装了 OptiFine / Iris（含 Fabric 的 Iris）。
    /// 都不满足时不显示「光影包」分区（光影没有渲染补丁装了也没用）。
    /// </summary>
    [ObservableProperty]
    private bool _supportsShaderPacks;

    /// <summary>数据包是 1.13 才有的功能，更早的版本不显示「数据包」分区。</summary>
    [ObservableProperty]
    private bool _supportsDataPacks;

    public InstanceFilesViewModel Files { get; }

    public InstanceExportViewModel Export { get; }

    public InstanceServersViewModel Servers { get; }

    /// <summary>由 UI 层注入的导出保存位置选择器（取消返回 null）。</summary>
    public Func<string?, Task<string?>>? ExportFilePicker
    {
        get => Export.SaveFilePicker;
        set => Export.SaveFilePicker = value;
    }

    [RelayCommand]
    private void SelectInstanceSection(string key)
    {
        // 能力不足的分区在界面上是隐藏的；这里再拦一次，避免键盘/脚本误触进入
        if ((key == "mods" && !SupportsMods)
            || (key == "shaderpacks" && !SupportsShaderPacks)
            || (key == "datapacks" && !SupportsDataPacks))
        {
            return;
        }

        if (_sectionKey == key)
        {
            return;
        }

        // 用户手动点分区：丢弃尚未落位的「跟随分类」，避免下次刷新时又把它抢回去
        _pendingSectionKey = null;
        _sectionKey = key;
        NotifySection();
        RefreshSectionContent();
    }

    /// <summary>
    /// 下载页的社区资源分区变化（含首次进入）时同步版本管理分区：
    /// 让「模组 / 资源包 / 光影 / 数据包 / 世界（存档）」这组分类在版本管理里始终跟随
    /// 下载页当前选中的那一个——下载完资源回到版本管理仍是同一分区，不会掉回概览。
    /// 版本页不在前台时只记分区，不触发目录扫描（回到版本页由 Activate 重建）。
    /// </summary>
    public void FollowResourceCategory(int category)
    {
        var key = SectionKeyForCategory(category);
        if (key is null)
        {
            return;
        }

        // 还没选中实例或该分区在当前实例上不可见：先挂起，等实例/能力就绪后再落位
        if (SelectedInstance is null || !IsSectionAvailable(key))
        {
            _pendingSectionKey = key;
            return;
        }

        _pendingSectionKey = null;
        if (_sectionKey == key)
        {
            return;
        }

        _sectionKey = key;
        NotifySection();
        if (_contentSuspended)
        {
            _sectionContentPending = true;
            return;
        }

        RefreshSectionContent();
    }

    /// <summary>把挂起的分区落位（实例就绪/能力刷新后调用）；返回是否真的切换了分区。</summary>
    private bool ApplyPendingSectionIfReady()
    {
        var key = _pendingSectionKey;
        if (key is null || SelectedInstance is null || !IsSectionAvailable(key))
        {
            return false;
        }

        _pendingSectionKey = null;
        if (_sectionKey == key)
        {
            return false;
        }

        _sectionKey = key;
        NotifySection();
        return true;
    }

    /// <summary>资源类别 → 版本管理分区键；与资源管理无关的类别（整合包/收藏夹等）返回 null。</summary>
    private static string? SectionKeyForCategory(int category) => category switch
    {
        (int)CompResourceType.Mod => "mods",
        (int)CompResourceType.ResourcePack => "resourcepacks",
        (int)CompResourceType.Shader => "shaderpacks",
        (int)CompResourceType.DataPack => "datapacks",
        // 世界存档在版本管理里叫「存档」，落点就是 saves 目录
        (int)CompResourceType.World => "saves",
        _ => null
    };

    /// <summary>该分区在当前实例上是否可见/可进入（与左侧导航的可见性判定保持一致）。</summary>
    private bool IsSectionAvailable(string key) => key switch
    {
        "mods" => SupportsMods,
        "shaderpacks" => SupportsShaderPacks,
        "datapacks" => SupportsDataPacks,
        _ => true
    };

    /// <summary>展开/收起文件夹下拉菜单。</summary>
    [RelayCommand]
    private void ToggleFolderMenu() => IsFolderMenuOpen = !IsFolderMenuOpen;

    /// <summary>版本页内部存在上一层：命名弹窗 / 文件夹菜单 / 资源关系与加载器锁定弹窗 / 展开的搜索栏。</summary>
    public bool CanGoBack =>
        IsNameDialogVisible
        || IsFolderMenuOpen
        || Files.IsRelationsDialogVisible
        || Files.IsLoaderBlockedDialogVisible
        || IsSearchOpen;

    /// <summary>全局 Esc「上一步」：先关最上层的弹窗 / 菜单，再收起搜索栏。</summary>
    public void GoBack()
    {
        if (IsNameDialogVisible)
        {
            IsNameDialogVisible = false;
            return;
        }

        if (IsFolderMenuOpen)
        {
            IsFolderMenuOpen = false;
            return;
        }

        if (Files.IsRelationsDialogVisible)
        {
            Files.IsRelationsDialogVisible = false;
            return;
        }

        if (Files.IsLoaderBlockedDialogVisible)
        {
            Files.IsLoaderBlockedDialogVisible = false;
            return;
        }

        if (IsSearchOpen)
        {
            IsSearchOpen = false;
        }
    }

    /// <summary>文件夹下拉菜单中选中一项：收起菜单并切换当前游戏目录。</summary>
    [RelayCommand]
    private void SelectFolder(InstanceFolderItem? folder)
    {
        IsFolderMenuOpen = false;
        if (folder is not null)
        {
            SelectedFolder = folder;
        }
    }

    /// <summary>右键菜单：把文件夹从列表移除（不删除磁盘文件）；移除当前文件夹时切到剩余第一个。</summary>
    [RelayCommand]
    private async Task RemoveFolderAsync(InstanceFolderItem? folder)
    {
        if (folder is null)
        {
            return;
        }

        var remaining = (_services.Config.InstanceFolders ?? [])
            .Where(path => !NormalizeFolderPath(path).Equals(folder.Path, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (remaining.Count == 0)
        {
            StatusMessage = "至少需要保留一个游戏文件夹";
            return;
        }

        _services.Config.InstanceFolders = remaining;
        var removingActive = folder.IsActive;
        if (removingActive)
        {
            _services.Config.GameDirectory = remaining[0];
            _services.Config.SelectedVersion = "";
            SelectedInstance = null;
            ClearSearch();
        }

        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
        if (removingActive)
        {
            FolderChanged?.Invoke(this, EventArgs.Empty);
        }

        StatusMessage = $"已从列表移除 {folder.Name}（不会删除磁盘文件）";
    }

    /// <summary>展开/收起搜索框；收起时清空关键字并恢复完整列表。</summary>
    [RelayCommand]
    private void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        if (!IsSearchOpen)
        {
            IsCrossFolderSearch = false;
            SearchText = "";
        }
    }

    private void NotifySection()
    {
        OnPropertyChanged(nameof(InstanceSectionKey));
        OnPropertyChanged(nameof(IsOverviewSection));
        OnPropertyChanged(nameof(IsSetupSection));
        OnPropertyChanged(nameof(IsModifySection));
        OnPropertyChanged(nameof(IsExportSection));
        OnPropertyChanged(nameof(IsSavesSection));
        OnPropertyChanged(nameof(IsScreenshotsSection));
        OnPropertyChanged(nameof(IsModsSection));
        OnPropertyChanged(nameof(IsResourcePacksSection));
        OnPropertyChanged(nameof(IsShaderPacksSection));
        OnPropertyChanged(nameof(IsDataPacksSection));
        OnPropertyChanged(nameof(IsSchematicsSection));
        OnPropertyChanged(nameof(IsFilesSection));
        OnPropertyChanged(nameof(IsServersSection));
    }

    /// <summary>
    /// 刷新当前实例的「可管理能力」：决定模组 / 光影 / 数据包分区是否出现。
    /// 与原版实例不能装的东西，分区直接不显示（PCL-CE 对非 Modable 实例隐藏「模组」页同理）。
    /// </summary>
    private void RefreshInstanceCapabilities()
    {
        var instance = SelectedInstance;
        if (instance is null)
        {
            SupportsMods = false;
            SupportsShaderPacks = false;
            SupportsDataPacks = false;
            return;
        }

        var loader = instance.Loader?.Trim() ?? "";
        SupportsMods = IsModLoader(loader);
        SupportsShaderPacks = IsOptiFineLoader(loader) || HasShaderSupportMod();
        SupportsDataPacks = LoaderCompat.IsVersionAtLeast(instance.GameVersion, "1.13");

        // 当前停留的分区被能力判定隐藏时，退回概览，避免停在一个「本不该存在」的页面上
        if ((_sectionKey == "mods" && !SupportsMods)
            || (_sectionKey == "shaderpacks" && !SupportsShaderPacks)
            || (_sectionKey == "datapacks" && !SupportsDataPacks))
        {
            _sectionKey = "overview";
            NotifySection();
        }
    }

    /// <summary>真正的模组加载器（原版 / 仅 OptiFine 不算）。</summary>
    private static bool IsModLoader(string loader) => loader switch
    {
        "Forge" or "NeoForge" or "Cleanroom" or "Fabric" or "Quilt"
            or "Legacy Fabric" or "LiteLoader" => true,
        _ => false
    };

    private static bool IsOptiFineLoader(string loader)
        => loader.Equals("OptiFine", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// mods 目录里是否存在能提供光影能力的 Mod（OptiFine / Iris）。
    /// 只看文件名（含 .disabled），避免为了判断一个分区去解压读元数据。
    /// </summary>
    private bool HasShaderSupportMod()
    {
        var modsDirectory = ModsDirectory;
        if (string.IsNullOrWhiteSpace(modsDirectory) || !Directory.Exists(modsDirectory))
        {
            return false;
        }

        try
        {
            return Directory
                .EnumerateFiles(modsDirectory, "*.jar*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Any(name => name is not null
                             && (name.Contains("optifine", StringComparison.OrdinalIgnoreCase)
                                 || name.Contains("iris", StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>按当前分区准备内容 VM：只给当前分区扫描目录，避免每次选中实例都全量扫描。</summary>
    private void RefreshSectionContent()
    {
        var instance = SelectedInstance;
        if (instance is null)
        {
            Files.Configure("", "", "选择左侧版本后查看本地内容。", [], false, false);
            Files.Items.Clear();
            Export.Configure(null, "");
            Servers.Configure("");
            return;
        }

        var contentRoot = ContentRoot;
        var gameDirectory = _services.Config.EffectiveGameDirectory;
        var gameVersion = instance.GameVersion;
        var loader = instance.Loader;
        switch (_sectionKey)
        {
            case "export":
                Export.Configure(instance, contentRoot);
                break;
            case "servers":
                Servers.Configure(contentRoot);
                break;
            case "screenshots":
                Files.Configure(
                    gameDirectory, Path.Combine(contentRoot, "screenshots"),
                    "screenshots 目录下还没有截图。",
                    [".png", ".jpg", ".jpeg"], false, false,
                    sectionTitle: "截图");
                _ = Files.RefreshAsync();
                break;
            case "mods":
                Files.Configure(
                    gameDirectory, Path.Combine(contentRoot, "mods"),
                    "mods 目录下还没有模组。",
                    [".jar", ".zip"], false, true,
                    CompResourceType.Mod, gameVersion, loader, "模组管理");
                _ = Files.RefreshAsync();
                break;
            case "resourcepacks":
                Files.Configure(
                    gameDirectory, Path.Combine(contentRoot, "resourcepacks"),
                    "resourcepacks 目录下还没有资源包。",
                    [".zip"], true, false,
                    CompResourceType.ResourcePack, gameVersion, loader, "资源包管理");
                _ = Files.RefreshAsync();
                break;
            case "shaderpacks":
                Files.Configure(
                    gameDirectory, Path.Combine(contentRoot, "shaderpacks"),
                    "shaderpacks 目录下还没有光影包。",
                    [".zip"], true, false,
                    CompResourceType.Shader, gameVersion, loader, "光影管理");
                _ = Files.RefreshAsync();
                break;
            case "datapacks":
                Files.Configure(
                    gameDirectory, Path.Combine(contentRoot, "datapacks"),
                    "datapacks 目录下还没有数据包。",
                    [".zip"], true, false,
                    CompResourceType.DataPack, gameVersion, loader, "数据包管理");
                _ = Files.RefreshAsync();
                break;
            case "schematics":
                Files.Configure(
                    gameDirectory, Path.Combine(contentRoot, "schematics"),
                    "schematics 目录下还没有投影原理图。",
                    [".schematic", ".schem", ".litematic", ".nbt"], false, false,
                    sectionTitle: "投影原理图");
                _ = Files.RefreshAsync();
                break;
            default:
                break;
        }
    }

    // ------------------------- 实例设置编辑区 -------------------------

    [ObservableProperty]
    private string _editorRemark = "";

    [ObservableProperty]
    private bool _editorVersionIsolation = true;

    [ObservableProperty]
    private string _editorSavesDirectory = "";

    [ObservableProperty]
    private string _editorJavaPath = "";

    [ObservableProperty]
    private string _editorMemoryText = "";

    [ObservableProperty]
    private string _editorInitialMemoryText = "";

    [ObservableProperty]
    private string _editorJvmArguments = "";

    [ObservableProperty]
    private string _editorGameArguments = "";

    [ObservableProperty]
    private string _editorWindowTitle = "";

    [ObservableProperty]
    private string _editorTypeInfo = "";

    [ObservableProperty]
    private string _editorServerToEnter = "";

    /// <summary>窗口模式选项（索引 0 跟随全局，其余映射到 0~4）。</summary>
    [ObservableProperty]
    private string _editorWindowTypeOption = "跟随全局";

    /// <summary>游戏内设置来源：跟随全局（首次启动写入）/ 跟随实例（写入实例独立的 options.txt）。</summary>
    [ObservableProperty]
    private string _editorGameSettingsMode = "跟随全局";

    public IReadOnlyList<string> GameSettingsModeOptions { get; } = ["跟随全局", "跟随实例"];

    /// <summary>跟随实例模式下是否展示实例级游戏内设置编辑器（对齐 KAMUCL 的实例独立设置）。</summary>
    public bool ShowInstanceGameSettings => EditorGameSettingsMode == "跟随实例";

    partial void OnEditorGameSettingsModeChanged(string value) => OnPropertyChanged(nameof(ShowInstanceGameSettings));

    // ---- 实例级游戏内设置编辑器：常用项（其余高级项沿用全局值，保存时一并写入实例配置） ----

    public IReadOnlyList<string> GameMaxFpsOptions { get; } = ["不限", "60", "90", "120", "144", "165", "240"];

    public IReadOnlyList<string> GameGraphicsOptions { get; } = ["流畅", "精致", "绚丽"];

    public IReadOnlyList<string> GameGuiScaleOptions { get; } = ["自动", "1 小", "2 标准", "3 大", "4 最大"];

    [ObservableProperty]
    private string _editorGameRenderDistance = "";

    [ObservableProperty]
    private string _editorGameSimulationDistance = "";

    [ObservableProperty]
    private string _editorGameFov = "";

    [ObservableProperty]
    private string _editorGameMaxFpsOption = "120";

    [ObservableProperty]
    private string _editorGameGraphicsOption = "精致";

    [ObservableProperty]
    private string _editorGameGuiScaleOption = "自动";

    [ObservableProperty]
    private string _editorGameGammaText = "50";

    [ObservableProperty]
    private bool _editorGameVSync = true;

    [ObservableProperty]
    private string _editorWindowWidthText = "";

    [ObservableProperty]
    private string _editorWindowHeightText = "";

    public IReadOnlyList<string> WindowTypeOptions { get; } =
        ["跟随全局", "默认", "全屏", "与启动器相同", "自定义", "最大化"];

    // ------------------------- 复制/重命名对话框 -------------------------

    [ObservableProperty]
    private bool _isNameDialogVisible;

    [ObservableProperty]
    private string _nameDialogTitle = "";

    [ObservableProperty]
    private string _nameDialogText = "";

    [ObservableProperty]
    private string _nameDialogHint = "";

    private bool _isRenameDialog;

    public event EventHandler<string>? LaunchRequested;

    /// <summary>当前实例变化（参数为实例 ID，空表示无实例）。</summary>
    public event EventHandler<string>? SelectionChanged;

    /// <summary>删除实例后列表已重置：UI 应滚动回开头，避免用户误以为还停在旧实例。</summary>
    public event EventHandler? ListResetRequested;

    /// <summary>删除/复制/重命名导致选中实例被自动切换：右侧详情应滚回顶部，避免停在危险操作区。</summary>
    public event EventHandler? DetailResetRequested;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var refreshStart = PerfTrace.Now;
        IsRefreshing = true;
        // 在第一个 await 之前就清掉挂起标记：本方法末尾会重建分区内容，
        // 若让随后的 Activate() 也重建一次，等于进一次页面扫两遍目录。
        _contentSuspended = false;
        try
        {
            if (EnsureFolders())
            {
                await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
            }

            var instances = await _services.Instances.ScanAsync(_services.Config.EffectiveGameDirectory).ConfigureAwait(true);
            var previousId = SelectedInstance?.Id ?? _services.Config.SelectedVersion;
            _activeInstances = new List<MinecraftInstance>();
            foreach (var instance in ApplyOrder(instances))
            {
                instance.LaunchCount = _services.Config.GetLaunchCount(instance.Id);
                _activeInstances.Add(instance);
            }

            ApplyInstanceFilter(previousId);
            UpdateCurrentMarkers();
            UpdateFolderActive();
            IsRefreshing = false;
            StatusMessage = HasInstances
                ? ""
                : IsSearching ? "未找到匹配实例" : "未找到已安装版本，请先在下载页安装。";

            // 搜索框已打开且启用跨文件夹搜索：刷新后重新扫描其它文件夹
            if (IsSearchOpen && IsCrossFolderSearch && IsSearching)
            {
                _ = ApplySearchAsync();
            }

            // 列表刷新后实例的加载器信息可能变了（刚装完 Forge/Iris 等）：同步分区可见性
            RefreshInstanceCapabilities();

            // 刷新前挂起的「跟随下载页分类」在这里落位（实例已就绪、能力已刷新）
            ApplyPendingSectionIfReady();

            // 刷新过程中分区可能被跟随请求改到别的分区：重新按当前分区准备内容，
            // 否则会停在旧分区的目录列表上（Configure 的是旧 key 对应的目录）
            _sectionContentPending = false;
            RefreshSectionContent();
        }
        catch (Exception ex)
        {
            IsRefreshing = false;
            StatusMessage = $"扫描失败：{ex.Message}";
            _services.Logger.Error("扫描实例失败", ex);
        }
        finally
        {
            PerfTrace.MarkSince("instances_refresh_done", refreshStart);
        }
    }

    /// <summary>按玩家手动排序（config.InstanceOrder）整理实例；未列入的保持默认顺序排在后面。</summary>
    private IReadOnlyList<MinecraftInstance> ApplyOrder(IReadOnlyList<MinecraftInstance> instances)
    {
        var order = _services.Config.InstanceOrder;
        if (order.Count == 0)
        {
            return instances;
        }

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < order.Count; i++)
        {
            rank[order[i]] = i;
        }

        return instances
            .OrderBy(x => rank.TryGetValue(x.Id, out var r) ? r : int.MaxValue)
            .ToList();
    }

    /// <summary>
    /// 同步「文件夹列表」：保证当前游戏目录始终在列表中，并把列表重建为最新的
    /// 展示项（名称/路径/当前标记）。返回是否需要写回配置。
    /// </summary>
    private bool EnsureFolders()
    {
        var active = NormalizeFolderPath(_services.Config.EffectiveGameDirectory);
        var paths = new List<string>();
        foreach (var folder in _services.Config.InstanceFolders ?? [])
        {
            var normalized = NormalizeFolderPath(folder);
            if (normalized.Length > 0 && !paths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                paths.Add(normalized);
            }
        }

        var changed = false;
        if (active.Length > 0 && !paths.Contains(active, StringComparer.OrdinalIgnoreCase))
        {
            paths.Insert(0, active);
            changed = true;
        }

        if (!paths.SequenceEqual(_services.Config.InstanceFolders ?? [], StringComparer.OrdinalIgnoreCase))
        {
            _services.Config.InstanceFolders = paths;
            changed = true;
        }

        _suppressFolderSwitch = true;
        Folders.Clear();
        foreach (var path in paths)
        {
            Folders.Add(new InstanceFolderItem
            {
                Path = path,
                Name = InstanceManager.GetFolderDisplayName(path),
                IsActive = path.Equals(active, StringComparison.OrdinalIgnoreCase),
                RemoveCommand = RemoveFolderCommand
            });
        }

        SelectedFolder = Folders.FirstOrDefault(x => x.IsActive) ?? Folders.FirstOrDefault();
        _suppressFolderSwitch = false;
        NotifyActiveFolder();
        return changed;
    }

    /// <summary>统一为去除结尾分隔符的绝对路径；无效路径返回空串。</summary>
    private static string NormalizeFolderPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }

    /// <summary>同步文件夹项的「当前」标记（不重建列表）。</summary>
    private void UpdateFolderActive()
    {
        var active = NormalizeFolderPath(_services.Config.EffectiveGameDirectory);
        foreach (var folder in Folders)
        {
            folder.IsActive = folder.Path.Equals(active, StringComparison.OrdinalIgnoreCase);
        }

        NotifyActiveFolder();
    }

    private void NotifyActiveFolder()
    {
        OnPropertyChanged(nameof(ActiveFolderName));
        OnPropertyChanged(nameof(ActiveFolderPath));
    }

    /// <summary>
    /// 按搜索关键字过滤列表：普通模式只过滤当前文件夹；勾选跨文件夹且有关键字时
    /// 使用跨文件夹扫描结果。跨文件夹结果不自动选中，避免详情页跳到别的文件夹。
    /// </summary>
    private void ApplyInstanceFilter(string? preferredId = null)
    {
        var query = SearchText.Trim();
        var crossFolder = IsCrossFolderSearch && query.Length > 0;
        // 过滤集合变化（搜索/切换文件夹/刷新）一律回第一页
        _instancesPage = 1;
        IEnumerable<MinecraftInstance> source = crossFolder ? _crossFolderInstances : _activeInstances;
        if (query.Length > 0)
        {
            source = source.Where(instance => MatchesSearch(instance, query));
        }

        var visible = source.ToList();
        foreach (var instance in visible)
        {
            instance.ShowFolderName = crossFolder;
        }

        var previous = SelectedInstance;
        var targetId = preferredId ?? previous?.Id;
        var searching = query.Length > 0;
        Instances.Clear();
        foreach (var instance in visible)
        {
            Instances.Add(instance);
        }

        // 跨文件夹结果不自动选中：避免详情页/编辑器提前跳到别的文件夹，
        // 等用户点击具体结果时再由 OnSelectedInstanceChanged 切换目录。
        if (crossFolder)
        {
            SelectedInstance = null;
            UpdateCurrentMarkers();
            return;
        }

        // 搜索时也不自动选中第一个结果，避免搜索过程悄悄改掉「当前」版本
        if (targetId is null)
        {
            SelectedInstance = searching ? null : Instances.FirstOrDefault();
            UpdateCurrentMarkers();
            return;
        }

        SelectedInstance = Instances.FirstOrDefault(
                               instance => instance.Id.Equals(targetId, StringComparison.OrdinalIgnoreCase))
                           ?? (searching ? null : Instances.FirstOrDefault());
        UpdateCurrentMarkers();
    }

    private static bool MatchesSearch(MinecraftInstance instance, string query)
    {
        return instance.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
               || instance.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
               || instance.GameVersion.Contains(query, StringComparison.OrdinalIgnoreCase)
               || instance.Loader.Contains(query, StringComparison.OrdinalIgnoreCase)
               || instance.FolderName.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(InstanceCountText));
        _ = ApplySearchAsync();
    }

    /// <summary>
    /// 搜索框回车：立即结算一次搜索（跳过 300ms 防抖，跨文件夹扫描也马上发起）。
    /// 输入过程本来就是即时过滤，回车只是把「还在等待」的那一步提前做完，
    /// 与 PCL-CE / HMCL 的搜索框回车语义一致。
    /// </summary>
    [RelayCommand]
    private void SubmitSearch()
    {
        OnPropertyChanged(nameof(InstanceCountText));
        _ = ApplySearchAsync(immediate: true);
    }

    partial void OnIsCrossFolderSearchChanged(bool value) => _ = ApplySearchAsync();

    /// <summary>先即时过滤当前文件夹，再在 300ms 防抖后扫描其它文件夹（跨文件夹搜索）。</summary>
    /// <param name="immediate">
    /// true 表示跳过防抖（搜索框回车）：立刻扫其它文件夹，不等定时器。
    /// </param>
    private async Task ApplySearchAsync(bool immediate = false)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        var generation = ++_searchGeneration;

        ApplyInstanceFilter();

        if (!IsCrossFolderSearch || !IsSearching)
        {
            _crossFolderInstances.Clear();
            ApplyInstanceFilter();
            return;
        }

        try
        {
            // 回车提交：跳过防抖等待，直接进入扫描；输入过程仍按 300ms 防抖合并击键
            if (!immediate)
            {
                await Task.Delay(300, cts.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cts.IsCancellationRequested || generation != _searchGeneration)
        {
            return;
        }

        await ReloadCrossFolderSearchAsync(cts.Token).ConfigureAwait(true);
    }

    /// <summary>扫描所有已添加文件夹并缓存结果；代次不一致或已取消时丢弃。</summary>
    private async Task ReloadCrossFolderSearchAsync(CancellationToken token)
    {
        var generation = _searchGeneration;
        var results = new List<MinecraftInstance>();
        foreach (var folder in Folders.ToList())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var instances = await _services.Instances.ScanAsync(folder.Path, token).ConfigureAwait(true);
                foreach (var instance in instances)
                {
                    instance.LaunchCount = _services.Config.GetLaunchCount(instance.Id);
                    results.Add(instance);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _services.Logger.Warn($"跨文件夹搜索扫描失败：{folder.Path} · {ex.Message}");
            }
        }

        if (token.IsCancellationRequested || generation != _searchGeneration)
        {
            return;
        }

        _crossFolderInstances = results
            .OrderByDescending(instance => instance.LastWriteTime)
            .ThenBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        ApplyInstanceFilter();
    }

    /// <summary>用户点击文件夹列表：把该文件夹设为当前游戏目录并重扫实例。</summary>
    partial void OnSelectedFolderChanged(InstanceFolderItem? value)
    {
        if (_suppressFolderSwitch || value is null)
        {
            return;
        }

        var active = NormalizeFolderPath(_services.Config.EffectiveGameDirectory);
        if (value.Path.Equals(active, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = SwitchFolderAsync(value);
    }

    private async Task SwitchFolderAsync(InstanceFolderItem folder)
    {
        _services.Config.GameDirectory = folder.Path;
        // 新文件夹的实例 ID 与旧文件夹不通用，清掉当前选择避免误选同名实例
        _services.Config.SelectedVersion = "";
        SelectedInstance = null;
        ClearSearch();
        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
        FolderChanged?.Invoke(this, EventArgs.Empty);
        StatusMessage = $"已切换到 {folder.Name}";
    }

    /// <summary>切换文件夹/实例后收起搜索并恢复完整列表。</summary>
    private void ClearSearch()
    {
        _crossFolderInstances.Clear();
        if (SearchText.Length > 0)
        {
            SearchText = "";
        }

        IsCrossFolderSearch = false;
        IsSearchOpen = false;
    }

    /// <summary>
    /// 跨文件夹搜索结果点选后：把当前游戏目录切到该实例所属文件夹，
    /// 再重扫并选中同一实例，保证详情/启动都作用在正确的目录上。
    /// </summary>
    private async Task SwitchToInstanceFolderAsync(MinecraftInstance instance)
    {
        _switchingForInstance = true;
        try
        {
            _services.Config.GameDirectory = instance.GameDirectory;
            _services.Config.SelectedVersion = instance.Id;
            SelectedInstance = null;
            ClearSearch();
            await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
            SelectedInstance = Instances.FirstOrDefault(
                                   item => item.Id.Equals(instance.Id, StringComparison.OrdinalIgnoreCase))
                               ?? Instances.FirstOrDefault();
            FolderChanged?.Invoke(this, EventArgs.Empty);
            StatusMessage = $"已切换到 {InstanceManager.GetFolderDisplayName(instance.GameDirectory)}";
        }
        finally
        {
            _switchingForInstance = false;
        }
    }

    /// <summary>把当前列表顺序写回 config 并持久化。</summary>
    private async Task PersistOrderAsync()
    {
        _services.Config.InstanceOrder = Instances.Select(x => x.Id).ToList();
        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
    }

    /// <summary>右键菜单：上移/下移实例。</summary>
    [RelayCommand]
    public async Task MoveInstanceAsync(string direction)
    {
        if (SelectedInstance is null || Instances.Count < 2)
        {
            return;
        }

        var index = Instances.IndexOf(SelectedInstance);
        var target = direction == "up" ? index - 1 : index + 1;
        if (target < 0 || target >= Instances.Count)
        {
            return;
        }

        Instances.Move(index, target);
        await PersistOrderAsync().ConfigureAwait(true);
        UpdateCurrentMarkers();
    }

    [RelayCommand]
    private async Task SetCurrentAsync()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        _services.Config.SelectedVersion = SelectedInstance.Id;
        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        UpdateCurrentMarkers();
        StatusMessage = $"已将 {SelectedInstance.Name} 设为当前版本";
        NotifySelection();
        SelectionChanged?.Invoke(this, SelectedInstance.Id);
    }

    [RelayCommand]
    private void LaunchSelected()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        LaunchRequested?.Invoke(this, SelectedInstance.Id);
    }

    [RelayCommand]
    private void RequestDelete()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        IsConfirmingDelete = true;
        StatusMessage = $"确认删除 {SelectedInstance.Name}？该操作不可撤销。";
    }

    /// <summary>右键菜单入口：先选中该实例再弹出删除确认。</summary>
    [RelayCommand]
    private void RequestDeleteFor(MinecraftInstance? instance)
    {
        if (instance is null)
        {
            return;
        }

        SelectedInstance = instance;
        RequestDelete();
    }

    [RelayCommand]
    private void CancelDelete()
    {
        IsConfirmingDelete = false;
        StatusMessage = "";
    }

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        var target = SelectedInstance;
        var deleted = _services.Instances.Delete(_services.Config.EffectiveGameDirectory, target.Id);
        IsConfirmingDelete = false;
        if (!deleted)
        {
            StatusMessage = "删除失败，请检查文件是否被占用。";
            return;
        }

        _services.Config.RemoveInstanceSettings(target.Id);
        _services.Config.RemoveLaunchCount(target.Id);
        _services.Config.InstanceOrder.Remove(target.Id);
        StatusMessage = $"已删除 {target.Name}";
        if (_services.Config.SelectedVersion.Equals(target.Id, StringComparison.OrdinalIgnoreCase))
        {
            _services.Config.SelectedVersion = "";
        }

        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
        SelectionChanged?.Invoke(this, "");
        // 选中项已回到列表第一项（RefreshAsync 兜底），通知 UI 滚回开头；
        // 右侧详情同样归位，避免滚动位置停在刚才点击确认删除的底部区域
        ListResetRequested?.Invoke(this, EventArgs.Empty);
        DetailResetRequested?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------- 设置保存 -------------------------

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        if (!TryParseNumber(EditorMemoryText, 0, 65536, out var memory, "最大内存"))
        {
            return;
        }

        if (!TryParseNumber(EditorInitialMemoryText, -1, 65536, out var initial, "初始内存"))
        {
            return;
        }

        if (!TryParseNumber(EditorWindowWidthText, 0, 7680, out var width, "窗口宽度"))
        {
            return;
        }

        if (!TryParseNumber(EditorWindowHeightText, 0, 4320, out var height, "窗口高度"))
        {
            return;
        }

        var javaPath = EditorJavaPath.Trim();
        if (javaPath.Length > 0 && !File.Exists(javaPath))
        {
            StatusMessage = "Java 路径不存在，请重新选择";
            return;
        }

        var savesDirectory = EditorSavesDirectory.Trim();
        if (savesDirectory.Length > 0 && !Path.IsPathFullyQualified(savesDirectory))
        {
            StatusMessage = "独立存档目录必须是完整路径";
            return;
        }

        var windowTypeIndex = WindowTypeOptions.ToList().IndexOf(EditorWindowTypeOption);
        if (windowTypeIndex < 0)
        {
            windowTypeIndex = 0;
        }

        var settings = _services.Config.GetOrCreateInstanceSettings(SelectedInstance.Id);
        settings.Remark = EditorRemark.Trim();
        settings.VersionIsolation = EditorVersionIsolation;
        settings.SavesDirectory = savesDirectory;
        settings.JavaPath = javaPath;
        settings.MemoryMegabytes = memory;
        settings.InitialMemoryMegabytes = initial;
        settings.ExtraJvmArguments = EditorJvmArguments.Trim();
        settings.ExtraGameArguments = EditorGameArguments.Trim();
        settings.WindowTitle = EditorWindowTitle.Trim();
        settings.TypeInfo = EditorTypeInfo.Trim();
        settings.ServerToEnter = EditorServerToEnter.Trim();
        settings.WindowType = windowTypeIndex == 0 ? -1 : windowTypeIndex - 1;
        settings.WindowWidth = width;
        settings.WindowHeight = height;
        settings.GameSettingsMode = EditorGameSettingsMode == "跟随实例" ? "instance" : "global";
        settings.GameSettings = EditorGameSettingsMode == "跟随实例" ? BuildInstanceGameSettings() : null;

        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        StatusMessage = $"已保存 {SelectedInstance.Name} 的实例设置";
        NotifySelection();
        NotifyDirectories();
        await ReloadSavesAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ResetSettingsAsync()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        _services.Config.RemoveInstanceSettings(SelectedInstance.Id);
        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        LoadEditor(SelectedInstance);
        StatusMessage = "已恢复为跟随全局设置";
        await ReloadSavesAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task BrowseSavesDirectoryAsync()
    {
        if (FolderPicker is null)
        {
            return;
        }

        var picked = await FolderPicker(SavesDirectory).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            EditorSavesDirectory = picked;
            NotifyDirectories();
        }
    }

    [RelayCommand]
    private async Task BrowseJavaPathAsync()
    {
        if (JavaFilePicker is null)
        {
            return;
        }

        var start = string.IsNullOrWhiteSpace(EditorJavaPath)
            ? _services.Config.EffectiveGameDirectory
            : Path.GetDirectoryName(EditorJavaPath);
        var picked = await JavaFilePicker(start).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            EditorJavaPath = picked;
        }
    }

    // ------------------------- 目录入口 -------------------------

    [RelayCommand]
    private void OpenInstanceFolder() => OpenDirectory(SelectedInstance?.Directory);

    [RelayCommand]
    private void OpenModsFolder() => OpenDirectory(ModsDirectory);

    [RelayCommand]
    private void OpenResourcePacksFolder() => OpenDirectory(ResourcePacksDirectory);

    [RelayCommand]
    private void OpenShaderPacksFolder() => OpenDirectory(ShaderPacksDirectory);

    [RelayCommand]
    private void OpenDataPacksFolder() => OpenDirectory(DataPacksDirectory);

    [RelayCommand]
    private void OpenSchematicsFolder() => OpenDirectory(SchematicsDirectory);

    [RelayCommand]
    private void OpenScreenshotsFolder() => OpenDirectory(ScreenshotsDirectory);

    [RelayCommand]
    private void OpenSavesFolder() => OpenDirectory(SavesDirectory);

    /// <summary>
    /// 存档分区里的「下载地图存档」：带当前实例的版本与实例 Id 跳到下载页「世界」分区，
    /// 下载完成后自动解压到该实例的 saves 目录（与社区资源其它分区同一套链路）。
    /// </summary>
    [RelayCommand]
    private void DownloadWorlds()
    {
        var cleanVersion = MinecraftVersionGuesser.Normalize(SelectedGameVersion) ?? "";
        DownloadResourceRequested?.Invoke(
            CompResourceType.World,
            cleanVersion,
            "",
            SelectedInstance?.Id ?? "");
    }

    /// <summary>投影原理图分区里的「下载新资源」：投影没有社区源，转为打开下载页数据包/世界入口说明。</summary>
    [RelayCommand]
    private void DownloadSchematics()
    {
        StatusMessage = "投影原理图没有公共下载源：可用「从文件安装」导入 .schematic / .litematic / .nbt，或先把它们放进 schematics 目录。";
        OpenDirectory(SchematicsDirectory);
    }

    [RelayCommand]
    private void OpenSave(LocalSaveInfo? save)
    {
        if (save is null)
        {
            return;
        }

        OpenDirectory(save.Directory);
    }

    [RelayCommand]
    private async Task CopySaveAsync(LocalSaveInfo? save)
    {
        if (save is null)
        {
            return;
        }

        var result = SaveManager.Duplicate(save.Directory);
        StatusMessage = result.Message;
        await ReloadSavesAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteSaveAsync(LocalSaveInfo? save)
    {
        if (save is null)
        {
            return;
        }

        var deleted = SaveManager.DeleteToRecycleBin(
            save.Directory,
            _services.Config.EffectiveGameDirectory,
            _services.Logger);
        StatusMessage = deleted
            ? $"已删除存档到回收站：{save.Name}"
            : $"删除存档失败：{save.Name}";
        if (deleted)
        {
            await ReloadSavesAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task RefreshSavesAsync() => await ReloadSavesAsync().ConfigureAwait(true);

    /// <summary>重新扫描存档目录；结果按选中实例/目录变化做代次校验，旧任务直接丢弃。</summary>
    private async Task ReloadSavesAsync()
    {
        _savesCts?.Cancel();
        _savesCts?.Dispose();
        var cts = new CancellationTokenSource();
        _savesCts = cts;
        var token = cts.Token;
        var generation = ++_savesGeneration;

        var directory = SavesDirectory;
        if (SelectedInstance is null || string.IsNullOrWhiteSpace(directory))
        {
            _savesPage = 1;
            Saves.Clear();
            IsLoadingSaves = false;
            return;
        }

        IsLoadingSaves = true;
        try
        {
            var list = await Task.Run(() => SaveManager.Scan(directory, token), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (generation != _savesGeneration)
            {
                return;
            }

            _savesPage = 1;
            Saves.Clear();
            foreach (var save in list)
            {
                Saves.Add(save);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 切页/切实例导致取消：保留已有列表，不写错误
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (generation == _savesGeneration)
            {
                _savesPage = 1;
                Saves.Clear();
                StatusMessage = $"读取存档目录失败：{ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_savesCts, cts))
            {
                _savesCts = null;
                IsLoadingSaves = false;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// 离开版本页：取消正在进行的存档扫描与资源列表加载，并释放本页的重内容。
    /// 之前只取消存档扫描，模组/资源包的完整列表仍整份驻留，切到别的页签也不释放——
    /// 这是版本页离开后内存居高不下的直接来源。
    /// </summary>
    public void Deactivate()
    {
        _savesCts?.Cancel();
        _savesCts?.Dispose();
        _savesCts = null;
        _savesGeneration++;
        IsLoadingSaves = false;
        Saves.Clear();
        VisibleSaves.Clear();
        Files.Suspend();
        _contentSuspended = true;
        GcReclaimer.RequestSettle("版本页离开", _services.Logger);
    }

    /// <summary>离开页面时是否已释放内容（用于进入时决定要不要重建）。</summary>
    private bool _contentSuspended;

    /// <summary>
    /// 重新进入版本页：存档按需重扫；资源列表按当前分区重建（文件扫描本身很轻，
    /// 元数据与洞察结果都有磁盘/进程内缓存，不会重复解压 jar 或联网）。
    /// 未经过 Deactivate 的首次进入不重建——RefreshAsync 已经把分区内容准备好，
    /// 重复 Configure 会白跑一次目录扫描。
    /// </summary>
    public void Activate()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        _ = ReloadSavesAsync();

        // 离开期间可能挂起了新的资源分区（下载页切分类）：回到版本页时先落位
        ApplyPendingSectionIfReady();

        if (!_contentSuspended && !_sectionContentPending)
        {
            return;
        }

        _contentSuspended = false;
        _sectionContentPending = false;
        RefreshSectionContent();
    }

    private void OpenDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directory);
            _services.System.OpenFolder(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"无法打开目录：{ex.Message}";
        }
    }

    // ------------------------- 导入整合包 -------------------------

    /// <summary>从本地压缩包导入整合包（对应 PCL-CE 整合包导入入口）。</summary>
    [RelayCommand]
    private async Task ImportModpackAsync()
    {
        if (ModpackFilePicker is null)
        {
            StatusMessage = "当前环境无法打开文件选择器";
            return;
        }

        string? path;
        try
        {
            _services.Logger.Info("导入整合包：打开文件选择器");
            path = await ModpackFilePicker(_services.Config.EffectiveGameDirectory).ConfigureAwait(true);
            _services.Logger.Info($"导入整合包：选择结果 {path ?? "<取消>"}");
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法打开文件选择器：{ex.Message}";
            _services.Logger.Error("导入整合包：文件选择器失败", ex);
            return;
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            await BeginImportAsync(path).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// 「从文件夹导入」：把选择的文件夹（及其子文件夹中发现的游戏目录）加入文件夹列表，
    /// 并切换到该文件夹，版本列表随即显示其中的全部实例。选中文件夹本身就是游戏目录时
    /// 直接使用它；否则向下发现多个 .minecraft 一并加入，供上方文件夹列表切换查看。
    /// </summary>
    [RelayCommand]
    private async Task AddInstanceFolderAsync()
    {
        if (FolderPicker is null)
        {
            StatusMessage = "当前环境无法打开文件夹选择器";
            return;
        }

        string? path;
        try
        {
            path = await FolderPicker(_services.Config.EffectiveGameDirectory).ConfigureAwait(true);
            _services.Logger.Info($"添加游戏文件夹：选择结果 {path ?? "<取消>"}");
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法打开文件夹选择器：{ex.Message}";
            _services.Logger.Error("添加游戏文件夹：文件夹选择器失败", ex);
            return;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var roots = InstanceManager.DiscoverGameFolders(path);
        var foundInstances = roots.Count > 0;
        if (roots.Count == 0)
        {
            // 空文件夹也允许加入：用户可能想在这个目录里新装版本
            var normalized = NormalizeFolderPath(path);
            if (normalized.Length == 0)
            {
                StatusMessage = "文件夹路径无效";
                return;
            }

            roots = [normalized];
        }

        var known = (_services.Config.InstanceFolders ?? []).ToList();
        foreach (var root in roots)
        {
            if (!known.Contains(root, StringComparer.OrdinalIgnoreCase))
            {
                known.Add(root);
            }
        }

        _services.Config.InstanceFolders = known
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 切换到本次导入的第一个文件夹，版本列表直接展示其中的实例
        _services.Config.GameDirectory = roots[0];
        _services.Config.SelectedVersion = "";
        SelectedInstance = null;
        ClearSearch();
        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
        FolderChanged?.Invoke(this, EventArgs.Empty);
        StatusMessage = !foundInstances
            ? $"已添加文件夹 {InstanceManager.GetFolderDisplayName(roots[0])}，该文件夹暂无已安装版本"
            : roots.Count == 1
                ? $"已导入文件夹 {InstanceManager.GetFolderDisplayName(roots[0])} 及其子文件夹中的实例"
                : $"已导入 {roots.Count} 个游戏文件夹，可在上方文件夹列表切换查看";
    }

    /// <summary>先识别格式，再走命名对话框；不支持的格式当场说明原因，不进入命名步骤。</summary>
    /// <summary>
    /// 进入整合包导入确认流程：识别压缩包、预填实例名并打开确认弹窗（「先询问是否安装」）。
    /// 导入按钮（经文件选择器）与窗口拖拽整合包共用此入口。
    /// </summary>
    public async Task BeginImportAsync(string path)
    {
        ModpackInspection inspection;
        try
        {
            inspection = CompInstallService.InspectModpack(path);
        }
        catch (Exception ex) when (ex is CompException or IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"无法导入：{ex.Message}";
            return;
        }

        if (!inspection.IsSupported)
        {
            StatusMessage = $"无法导入：{inspection.UnsupportedMessage}";
            return;
        }

        ModpackFileOptions.Clear();
        ModpackFileLoadError = "";
        IsLoadingModpackFiles = false;
        _hasOptionalSelection = false;

        ModpackDefinition? definition = null;
        if (inspection.Kind == "curseforge")
        {
            try
            {
                definition = ModpackReader.ParseModpack(path);
            }
            catch (Exception ex) when (ex is CompException or IOException or UnauthorizedAccessException)
            {
                ModpackFileLoadError = $"无法读取整合包清单：{ex.Message}";
            }
        }

        _pendingImportPath = path;
        _pendingImportGameVersion = inspection.GameVersion;
        _isImportDialog = true;
        _isRenameDialog = false;
        NameDialogTitle = "导入整合包";
        NameDialogText = InstanceNameValidator.GetAvailableName(
            _services.Config.EffectiveGameDirectory,
            SanitizeInstanceName(inspection.SuggestedName, Path.GetFileNameWithoutExtension(path)));
        var detail = string.IsNullOrWhiteSpace(inspection.LoaderLabel)
            ? inspection.FormatName
            : $"{inspection.FormatName}，{inspection.LoaderLabel}";
        NameDialogHint = $"格式：{detail}。确认后新建实例，并按清单下载所需文件。必需文件强制安装，可选文件可在下方取消勾选。";
        IsNameDialogVisible = true;

        // CurseForge：optional 文件需要逐个询问（PCL-CE 的「下载 / 跳过」清单），这里先拉元数据填充勾选列表
        if (definition is not null && definition.OptionalCurseForgeFileIds.Count > 0)
        {
            _hasOptionalSelection = true;
            await LoadModpackFileOptionsAsync(path, definition).ConfigureAwait(true);
        }
    }

    /// <summary>拉取 CurseForge 文件元数据并填充勾选清单；失败时保留按 Id 的占位项，仍可取消勾选。</summary>
    private async Task LoadModpackFileOptionsAsync(string path, ModpackDefinition definition)
    {
        IsLoadingModpackFiles = true;
        ModpackFileLoadError = "";
        try
        {
            var optionalSet = definition.OptionalCurseForgeFileIds.ToHashSet();
            var requiredIds = definition.CurseForgeFileIds
                .Where(id => !optionalSet.Contains(id))
                .Distinct()
                .ToList();
            var optionalIds = definition.CurseForgeFileIds
                .Where(id => optionalSet.Contains(id))
                .Distinct()
                .ToList();
            var ordered = requiredIds.Concat(optionalIds).ToList();

            IReadOnlyList<CompFile> files;
            try
            {
                files = await _services.CompInstall
                    .GetCurseForgeFileMetadataAsync(ordered, CancellationToken.None)
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                ModpackFileLoadError = $"无法读取文件清单（{ex.Message}），文件名不可用，可选文件将按默认勾选安装。";
                files = [];
            }

            // 用户可能在等待期间取消对话框或换了另一个整合包，避免回填到错误的清单
            if (!_isImportDialog || !string.Equals(_pendingImportPath, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var metadataById = files.ToDictionary(file => long.Parse(file.Id), file => file);
            ModpackFileOptions.Clear();
            foreach (var fileId in ordered)
            {
                var required = !optionalSet.Contains(fileId);
                var file = metadataById.GetValueOrDefault(fileId);
                var name = file is null
                    ? $"文件 #{fileId}"
                    : string.IsNullOrWhiteSpace(file.DisplayName) ? file.FileName : file.DisplayName;
                var info = file is not null && file.Size > 0
                    ? InstanceContentService.FormatSize(file.Size)
                    : "";
                ModpackFileOptions.Add(new ModpackFileOption
                {
                    FileId = fileId,
                    Name = name,
                    FileName = file?.FileName ?? "",
                    Info = info,
                    IsRequired = required
                });
            }

            if (files.Count < ordered.Count && !HasModpackFileLoadError)
            {
                ModpackFileLoadError = $"有 {ordered.Count - files.Count} 个文件已从 CurseForge 删除，安装时会跳过。";
            }
        }
        finally
        {
            IsLoadingModpackFiles = false;
        }
    }

    /// <summary>整合包名称可能带空格/非法字符，过滤为合法的 versions 目录名。</summary>
    private static string SanitizeInstanceName(string? suggested, string fallback)
    {
        var name = string.IsNullOrWhiteSpace(suggested) ? fallback : suggested;
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, ' ');
        }

        name = name.Trim();
        return InstanceManager.IsValidInstanceId(name) ? name : "导入整合包";
    }

    private async Task ConfirmImportAsync(string name)
    {
        var path = _pendingImportPath;
        var gameVersion = _pendingImportGameVersion;
        // required 由导入服务强制安装；这里只收集用户勾选的 optional（未提供选择时保持默认全装）
        IReadOnlyCollection<long>? optionalFileIds = _hasOptionalSelection
            ? ModpackFileOptions
                .Where(option => !option.IsRequired && option.IsSelected)
                .Select(option => option.FileId)
                .ToList()
            : null;
        _isImportDialog = false;
        _hasOptionalSelection = false;
        ModpackFileOptions.Clear();
        ModpackFileLoadError = "";
        IsLoadingModpackFiles = false;
        _pendingImportPath = null;
        _pendingImportGameVersion = null;
        if (path is null)
        {
            IsNameDialogVisible = false;
            return;
        }

        IsNameDialogVisible = false;
        NameDialogHint = "";
        IsImporting = true;
        ImportPercentage = 0;
        ImportStageText = "准备导入…";
        try
        {
            // 走全局安装任务：右下角悬浮下载按钮、下载页任务卡片、取消按钮都与普通下载一致
            var result = await _installTask.RunModpackImportAsync(
                    path,
                    name,
                    optionalFileIds,
                    value =>
                    {
                        // 与下载页同一套步骤合成模型：总进度取 OverallPercent，本步按文件数
                        ImportPercentage = value.OverallPercent;
                        var step = value.StepCount > 0
                            ? $"第 {value.StepIndex}/{value.StepCount} 步 · {value.Stage}"
                            : value.Stage;
                        ImportStageText = string.IsNullOrEmpty(value.CurrentItem)
                            ? step
                            : $"{step} · {value.CurrentItem}";
                    },
                    // 任务图标沿用整合包声明的 MC 版本图标
                    gameVersion: gameVersion)
                .ConfigureAwait(true);

            await RefreshAsync().ConfigureAwait(true);
            if (result.Busy)
            {
                StatusMessage = "已有下载或安装任务正在进行，请等它结束后再导入整合包";
            }
            else if (result.Cancelled)
            {
                StatusMessage = "已取消导入，临时文件与本次新建的实例目录已清理";
                _services.Logger.Info("用户取消整合包导入");
            }
            else if (result.Error is not null)
            {
                StatusMessage = $"导入失败：{result.Error.Message}";
                _services.Logger.Error("导入整合包失败", result.Error);
            }
            else if (result.InstalledId is not null)
            {
                SelectedInstance = Instances.FirstOrDefault(
                    x => x.Id.Equals(result.InstalledId, StringComparison.OrdinalIgnoreCase));
                StatusMessage = $"已导入整合包：{result.InstalledId}";
                DetailResetRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            IsImporting = false;
            ImportPercentage = 0;
            ImportStageText = "";
        }
    }

    // ------------------------- 复制 / 重命名 -------------------------

    [RelayCommand]
    private void StartCopy()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        _isRenameDialog = false;
        NameDialogTitle = $"复制实例 {SelectedInstance.Name}";
        // 复制建议名同样走统一的可用名规则：连续复制得到 “X - Copy-1”“X - Copy-2”，不会叠成 -Copy-1-1
        NameDialogText = InstanceNameValidator.GetAvailableName(
            _services.Config.EffectiveGameDirectory, SelectedInstance.Id + " - Copy");
        NameDialogHint = "新实例将复制当前版本目录、存档与模组";
        IsNameDialogVisible = true;
    }

    [RelayCommand]
    private void StartRename()
    {
        if (SelectedInstance is null)
        {
            return;
        }

        _isRenameDialog = true;
        NameDialogTitle = $"重命名实例 {SelectedInstance.Name}";
        NameDialogText = SelectedInstance.Id;
        NameDialogHint = "将同时重命名实例目录与版本 JSON/JAR";
        IsNameDialogVisible = true;
    }

    [RelayCommand]
    private void CancelNameDialog()
    {
        IsNameDialogVisible = false;
        NameDialogHint = "";
        _isImportDialog = false;
        _pendingImportPath = null;
        _pendingImportGameVersion = null;
        _hasOptionalSelection = false;
        ModpackFileOptions.Clear();
        ModpackFileLoadError = "";
        IsLoadingModpackFiles = false;
    }

    [RelayCommand]
    private async Task ConfirmNameDialogAsync()
    {
        var rawName = NameDialogText;
        var nameError = InstanceNameValidator.ValidateName(rawName);
        if (nameError is not null)
        {
            NameDialogHint = nameError;
            return;
        }

        var newId = rawName.Trim();

        if (_isImportDialog)
        {
            if (IsLoadingModpackFiles)
            {
                NameDialogHint = "正在读取可选文件清单，请稍候…";
                return;
            }

            // 与「下载新版本」一致：开始前先把重名实例按既有规则编号（26.3 → 26.3-1 …），
            // 让用户看到最终名称，而不是导入完成后才从状态栏得知被改名。
            var effectiveName = InstanceNameValidator.GetAvailableName(
                _services.Config.EffectiveGameDirectory, newId);
            if (!effectiveName.Equals(newId, StringComparison.Ordinal))
            {
                NameDialogText = effectiveName;
                StatusMessage = $"已存在同名实例 {newId}，将导入为 {effectiveName}";
            }

            await ConfirmImportAsync(effectiveName).ConfigureAwait(true);
            return;
        }

        if (SelectedInstance is null)
        {
            return;
        }

        var sourceId = SelectedInstance.Id;
        var result = _isRenameDialog
            ? _services.Instances.Rename(_services.Config.EffectiveGameDirectory, sourceId, newId)
            : _services.Instances.Copy(_services.Config.EffectiveGameDirectory, sourceId, newId);

        if (!result.Success)
        {
            NameDialogHint = result.Message;
            return;
        }

        if (_isRenameDialog)
        {
            var settings = _services.Config.FindInstanceSettings(sourceId);
            if (settings is not null)
            {
                _services.Config.RemoveInstanceSettings(sourceId);
                _services.Config.InstanceSettings[newId] = settings;
            }

            if (_services.Config.SelectedVersion.Equals(sourceId, StringComparison.OrdinalIgnoreCase))
            {
                _services.Config.SelectedVersion = newId;
            }

            _services.Config.MoveLaunchCount(sourceId, newId);
        }
        else
        {
            // 复制出的新实例从 0 开始计数
            _services.Config.RemoveLaunchCount(newId);
        }

        IsNameDialogVisible = false;
        NameDialogHint = "";
        StatusMessage = result.Message;
        await _services.ConfigStore.SaveAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
        SelectedInstance = Instances.FirstOrDefault(x => x.Id.Equals(newId, StringComparison.OrdinalIgnoreCase));
        // 复制/重命名后选中的是新实例，详情内容整体更换：滚回顶部
        DetailResetRequested?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------- 选中变化 -------------------------

    /// <summary>把选中的实例同步为「当前」版本：更新角标并持久化配置。</summary>
    private void CommitSelectedInstance(MinecraftInstance instance)
    {
        if (instance.GameDirectory.Length > 0)
        {
            var active = NormalizeFolderPath(_services.Config.EffectiveGameDirectory);
            if (!instance.GameDirectory.Equals(active, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        if (_services.Config.SelectedVersion.Equals(instance.Id, StringComparison.OrdinalIgnoreCase))
        {
            UpdateCurrentMarkers();
            return;
        }

        _services.Config.SelectedVersion = instance.Id;
        UpdateCurrentMarkers();
        _ = _services.ConfigStore.SaveAsync();
    }

    partial void OnSelectedInstanceChanged(MinecraftInstance? value)
    {
        IsConfirmingDelete = false;

        // 跨文件夹搜索结果：点击其它文件夹的实例时先切换游戏目录，再按正常流程加载详情
        if (!_switchingForInstance && value is not null && value.GameDirectory.Length > 0)
        {
            var active = NormalizeFolderPath(_services.Config.EffectiveGameDirectory);
            if (!value.GameDirectory.Equals(active, StringComparison.OrdinalIgnoreCase))
            {
                _ = SwitchToInstanceFolderAsync(value);
                return;
            }
        }

        // 选中实例即更新「当前」版本，避免选中别的实例后角标仍停在旧版本
        if (!_switchingForInstance && value is not null)
        {
            CommitSelectedInstance(value);
        }

        if (value is null)
        {
            _suppressEditorReload = true;
            ClearEditor();
            _suppressEditorReload = false;
        }
        else
        {
            LoadEditor(value);
        }

        NotifySelection();
        StatusMessage = "";
        _ = ReloadSavesAsync();
        RefreshInstanceCapabilities();

        // 新实例的加载器/版本可能让挂起的资源分区变得可用（例如刚装完 Fabric 才有模组页）
        if (ApplyPendingSectionIfReady())
        {
            _sectionContentPending = false;
        }

        RefreshSectionContent();
    }

    partial void OnEditorVersionIsolationChanged(bool value)
    {
        if (!_suppressEditorReload)
        {
            NotifyDirectories();
            _ = ReloadSavesAsync();
            // 版本隔离切换会改变 mods 所在目录：光影能力（OptiFine/Iris Mod）需重新判定
            RefreshInstanceCapabilities();
            RefreshSectionContent();
        }
    }

    partial void OnEditorSavesDirectoryChanged(string value)
    {
        if (!_suppressEditorReload)
        {
            NotifyDirectories();
            _ = ReloadSavesAsync();
        }
    }

    private void LoadEditor(MinecraftInstance instance)
    {
        var settings = _services.Config.FindInstanceSettings(instance.Id);
        _suppressEditorReload = true;
        EditorRemark = settings?.Remark ?? "";
        EditorVersionIsolation = settings?.VersionIsolation ?? true;
        EditorSavesDirectory = settings?.SavesDirectory ?? "";
        EditorJavaPath = settings?.JavaPath ?? "";
        EditorMemoryText = settings is null || settings.MemoryMegabytes == 0 ? "" : settings.MemoryMegabytes.ToString();
        EditorInitialMemoryText = settings is null || settings.InitialMemoryMegabytes < 0
            ? ""
            : settings.InitialMemoryMegabytes.ToString();
        EditorJvmArguments = settings?.ExtraJvmArguments ?? "";
        EditorGameArguments = settings?.ExtraGameArguments ?? "";
        EditorWindowTitle = settings?.WindowTitle ?? "";
        EditorTypeInfo = settings?.TypeInfo ?? "";
        EditorServerToEnter = settings?.ServerToEnter ?? "";
        EditorWindowTypeOption = settings is null || settings.WindowType < 0
            ? "跟随全局"
            : WindowTypeOptions[Math.Min(settings.WindowType + 1, WindowTypeOptions.Count - 1)];
        EditorWindowWidthText = settings is null || settings.WindowWidth == 0 ? "" : settings.WindowWidth.ToString();
        EditorWindowHeightText = settings is null || settings.WindowHeight == 0 ? "" : settings.WindowHeight.ToString();
        EditorGameSettingsMode = settings?.GameSettingsMode == "instance" ? "跟随实例" : "跟随全局";
        LoadGameSettingsEditor(settings?.GameSettings);
        _suppressEditorReload = false;
        NotifyDirectories();
    }

    private void ClearEditor()
    {
        EditorRemark = "";
        EditorVersionIsolation = true;
        EditorSavesDirectory = "";
        EditorJavaPath = "";
        EditorMemoryText = "";
        EditorInitialMemoryText = "";
        EditorJvmArguments = "";
        EditorGameArguments = "";
        EditorWindowTitle = "";
        EditorTypeInfo = "";
        EditorServerToEnter = "";
        EditorWindowTypeOption = "跟随全局";
        EditorWindowWidthText = "";
        EditorWindowHeightText = "";
        EditorGameSettingsMode = "跟随全局";
        LoadGameSettingsEditor(null);
        NotifyDirectories();
    }

    // ------------------------- 实例级游戏内设置 -------------------------

    /// <summary>把实例级游戏内设置填进编辑器：无实例配置时以全局值作为预填基线。</summary>
    private void LoadGameSettingsEditor(GameSettingsConfig? instanceSettings)
    {
        var baseline = instanceSettings ?? _services.Config.GameSettings;
        EditorGameRenderDistance = baseline.RenderDistance.ToString();
        EditorGameSimulationDistance = baseline.SimulationDistance.ToString();
        EditorGameFov = baseline.Fov.ToString();
        EditorGameMaxFpsOption = baseline.MaxFps >= 260 ? "不限" : Math.Clamp(baseline.MaxFps, 30, 260).ToString();
        EditorGameGraphicsOption = baseline.Graphics switch
        {
            "fast" => "流畅",
            "fabulous" => "绚丽",
            _ => "精致"
        };
        EditorGameGuiScaleOption = GameGuiScaleOptions[Math.Clamp(baseline.GuiScale, 0, GameGuiScaleOptions.Count - 1)];
        EditorGameGammaText = Math.Round(baseline.Gamma * 100).ToString();
        EditorGameVSync = baseline.VSync;
    }

    /// <summary>
    /// 从编辑器构建实例级游戏内设置：高级项（声音/聊天等）沿用全局当前值，
    /// 常用项取编辑器值。校验失败返回 null 并写 StatusMessage。
    /// </summary>
    private GameSettingsConfig? BuildInstanceGameSettings()
    {
        if (!TryParseNumber(EditorGameRenderDistance, 2, 32, out var renderDistance, "视距"))
        {
            return null;
        }

        if (!TryParseNumber(EditorGameSimulationDistance, 5, 32, out var simulationDistance, "模拟距离"))
        {
            return null;
        }

        if (!TryParseNumber(EditorGameFov, 30, 110, out var fov, "FOV"))
        {
            return null;
        }

        if (!TryParseNumber(EditorGameGammaText, 0, 100, out var gammaPercent, "亮度"))
        {
            return null;
        }

        // 深拷贝全局当前值作为基线：实例未提供编辑项的高级字段与全局保持一致
        var clone = JsonSerializer.Deserialize<GameSettingsConfig>(
            JsonSerializer.Serialize(_services.Config.GameSettings));
        if (clone is null)
        {
            return new GameSettingsConfig();
        }

        clone.RenderDistance = renderDistance;
        clone.SimulationDistance = simulationDistance;
        clone.Fov = fov;
        clone.MaxFps = EditorGameMaxFpsOption == "不限" ? 300 : Math.Clamp(int.Parse(EditorGameMaxFpsOption), 30, 260);
        clone.Graphics = EditorGameGraphicsOption switch
        {
            "流畅" => "fast",
            "绚丽" => "fabulous",
            _ => "fancy"
        };
        clone.GuiScale = Math.Max(0, GameGuiScaleOptions.ToList().IndexOf(EditorGameGuiScaleOption));
        clone.Gamma = gammaPercent / 100.0;
        clone.VSync = EditorGameVSync;
        clone.Normalize();
        return clone;
    }

    private bool TryParseNumber(string text, int minimum, int maximum, out int value, string label)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            value = minimum;
            return true;
        }

        if (!int.TryParse(trimmed, out value) || value < minimum || value > maximum)
        {
            StatusMessage = $"{label}需为 {minimum}~{maximum} 之间的整数，留空表示跟随全局";
            return false;
        }

        return true;
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedDescription));
        OnPropertyChanged(nameof(SelectedPath));
        OnPropertyChanged(nameof(SelectedGameVersion));
        OnPropertyChanged(nameof(SelectedLoaderLabel));
        OnPropertyChanged(nameof(SelectedIconKey));
        OnPropertyChanged(nameof(SelectedHasBitmapIcon));
        OnPropertyChanged(nameof(SelectedUsesFallbackIcon));
        OnPropertyChanged(nameof(SelectedTypeLabel));
        OnPropertyChanged(nameof(SelectedLaunchCountText));
        OnPropertyChanged(nameof(SelectedLastWrite));
        OnPropertyChanged(nameof(CanManage));
        OnPropertyChanged(nameof(IsSelectedCurrent));
        OnPropertyChanged(nameof(CanSetCurrent));
    }

    /// <summary>同步列表的「当前」角标（当前版本来自全局配置）。</summary>
    private void UpdateCurrentMarkers()
    {
        var currentId = _services.Config.SelectedVersion;
        foreach (var instance in Instances)
        {
            instance.IsCurrent = !string.IsNullOrEmpty(currentId) &&
                                 instance.Id.Equals(currentId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void NotifyDirectories()
    {
        OnPropertyChanged(nameof(ContentRoot));
        OnPropertyChanged(nameof(ModsDirectory));
        OnPropertyChanged(nameof(ResourcePacksDirectory));
        OnPropertyChanged(nameof(ShaderPacksDirectory));
        OnPropertyChanged(nameof(DataPacksDirectory));
        OnPropertyChanged(nameof(SchematicsDirectory));
        OnPropertyChanged(nameof(ScreenshotsDirectory));
        OnPropertyChanged(nameof(SavesDirectory));
        OnPropertyChanged(nameof(SavesEmptyText));
    }
}
