using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hycl.Launcher.Core.Download;
using Hycl.Launcher.Core.Game;
using Hycl.Launcher.Core.Game.Comp;
using Hycl.Launcher.Core.Game.Loaders;
using Hycl.Launcher.Core.Game.Models;
using Hycl.Launcher.Core.Models;
using Hycl.Launcher.Core.Services;

namespace Hycl.Launcher.Core.ViewModels.Pages;

/// <summary>
/// 下载页 ViewModel：左侧分区导航 + 安装向导 + 底部安装条。
/// 界面结构来自 Hycl (2)，网络与安装动作全部调用 Core 的加载器安装门面。
/// </summary>
public partial class DownloadPageViewModel : ObservableObject, IPageLifecycle, IBackNavigable
{
    private readonly LauncherServices _services;
    private readonly Action<string>? _toast;
    private bool _skipAutoSearch;

    /// <summary>构造期选中默认分区时为 true：此时不触发版本列表拉取（改为进入页面时按需加载）。</summary>
    private bool _isInitializing;

    /// <summary>下载页底部任务条被点击：请求主窗口打开下载详情页（返回时回到下载页）。</summary>
    public event EventHandler? OpenProgressRequested;

    /// <summary>由任务条的 PointerReleased 调用（子按钮点击已在视图层排除）。</summary>
    public void RequestOpenProgress() => OpenProgressRequested?.Invoke(this, EventArgs.Empty);

    public DownloadPageViewModel(LauncherServices services, Action<string>? toast)
    {
        _services = services;
        _toast = toast;
        Favorites = new FavoritesStore(
            Path.Combine(services.Paths.DataDirectory, "favorites.json"),
            services.Logger);
        Install = new InstallTaskViewModel(services, toast);
        Wizard = new InstallWizardViewModel(services, Install, toast);
        Install.Completed += OnInstallCompleted;
        Wizard.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(InstallWizardViewModel.IsStep2) or nameof(InstallWizardViewModel.Step))
            {
                OnPropertyChanged(nameof(IsStartButtonVisible));
            }
        };
        Install.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(InstallTaskViewModel.IsInstalling))
            {
                OnPropertyChanged(nameof(IsStartButtonVisible));
            }
        };

        var minecraft = new NavItemViewModel("安装新版本", "grass-block");
        CompSections = new List<CompSectionViewModel>
        {
            new(services, Install, CompResourceType.ModPack, "整合包", "package", "搜索并安装 Modrinth / CurseForge 整合包，自动安装所需原版与加载器", toast),
            new(services, Install, CompResourceType.Mod, "模组", "forge", "搜索 Modrinth / CurseForge 模组，安装到实例 mods 目录", toast),
            new(services, Install, CompResourceType.ResourcePack, "资源包", "cobblestone", "搜索并安装资源包（原版可用，无需加载器）", toast),
            new(services, Install, CompResourceType.Shader, "光影", "gold-block", "搜索 Iris / OptiFine 光影包，安装到 shaderpacks 目录", toast),
            new(services, Install, CompResourceType.DataPack, "数据包", "bookmark", "搜索并安装数据包，隔离时存入实例 datapacks，否则存入游戏目录 datapacks（对该范围全部存档生效）", toast),
            new(services, Install, CompResourceType.World, "世界", "grass-block", "搜索并安装世界存档，自动解压到 saves 目录", toast)
        };
        foreach (var section in CompSections)
        {
            section.Favorites = Favorites;
        }

        FavoritesSection = new FavoritesSectionViewModel(Favorites, OpenFavorite, toast);
        Groups = new ObservableCollection<NavGroupViewModel>
        {
            new("", [minecraft]),
            new("社区资源",
            [
                new NavItemViewModel("收藏夹", "star", FavoritesSection),
                new NavItemViewModel("整合包", "package", CompSections[0]),
                new NavItemViewModel("模组", "forge", CompSections[1]),
                new NavItemViewModel("资源包", "cobblestone", CompSections[2]),
                new NavItemViewModel("光影", "gold-block", CompSections[3]),
                new NavItemViewModel("数据包", "bookmark", CompSections[4]),
                new NavItemViewModel("世界", "grass-block", CompSections[5])
            ]),
            new("安装包",
            [
                new NavItemViewModel("Vanilla", "vanilla", CreateClientSection()),
                new NavItemViewModel("Forge", "forge", CreateLoaderSection("forge", "Forge", "forge")),
                new NavItemViewModel("NeoForge", "neoforge", CreateLoaderSection("neoforge", "NeoForge", "neoforge")),
                new NavItemViewModel("Cleanroom", "cleanroom", CreateLoaderSection("cleanroom", "Cleanroom", "cleanroom")),
                new NavItemViewModel("Fabric", "fabric", CreateLoaderSection("fabric", "Fabric", "fabric")),
                new NavItemViewModel("Quilt", "quilt", CreateLoaderSection("quilt", "Quilt", "quilt")),
                new NavItemViewModel("Legacy Fabric", "legacyfabric", CreateLoaderSection("legacyfabric", "Legacy Fabric", "fabric")),
                new NavItemViewModel("OptiFine", "optifine", CreateLoaderSection("optifine", "OptiFine", "optifine")),
                new NavItemViewModel("LiteLoader", "liteloader", CreateLoaderSection("liteloader", "LiteLoader", "liteloader")),
                new NavItemViewModel("LabyMod", "labymod", CreateLoaderSection("labymod", "LabyMod", "labymod"))
            ])
        };

        // 构造期只做选中，不拉取版本列表：PCL-CE 同款懒加载，进入下载页（Activate）时才请求，
        // 避免启动期后台跑一次 1116 条版本的网络请求与分组构建。
        _isInitializing = true;
        SelectedSection = minecraft;
        _isInitializing = false;

        // 保存位置弹窗的可见性需要跨分区转达：ActiveCompSection 为空时一律隐藏
        foreach (var section in CompSections)
        {
            section.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(CompSectionViewModel.IsSaveDialogVisible))
                {
                    OnPropertyChanged(nameof(IsSaveDialogVisible));
                }
                else if (e.PropertyName == nameof(CompSectionViewModel.IsDependencyDialogVisible))
                {
                    OnPropertyChanged(nameof(IsDependencyDialogVisible));
                }
            };
        }
    }

    /// <summary>社区资源分区（与左侧导航一一对应）。</summary>
    public IReadOnlyList<CompSectionViewModel> CompSections { get; }

    /// <summary>本地收藏夹。</summary>
    public FavoritesStore Favorites { get; }

    public FavoritesSectionViewModel FavoritesSection { get; }

    /// <summary>当前选中的社区资源分区（非 null 时显示社区资源界面）。</summary>
    public CompSectionViewModel? ActiveCompSection =>
        SelectedSection?.Section as CompSectionViewModel;

    /// <summary>
    /// 社区资源分区变化（切分区 / 从实例列表进入 / 收藏夹打开）时向外通报，
    /// 让版本管理分区跟随下载页当前选中的资源类别。
    /// </summary>
    public event EventHandler<CompResourceType>? ResourceCategoryChanged;

    public FavoritesSectionViewModel? ActiveFavoritesSection =>
        SelectedSection?.Section as FavoritesSectionViewModel;

    /// <summary>收藏夹分区可见性。</summary>
    public bool IsFavoritesSection => ActiveFavoritesSection is not null;

    public ObservableCollection<NavGroupViewModel> Groups { get; }

    public InstallWizardViewModel Wizard { get; }

    public InstallTaskViewModel Install { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInstallSection))]
    [NotifyPropertyChangedFor(nameof(IsCompSection))]
    [NotifyPropertyChangedFor(nameof(ActiveCompSection))]
    private NavItemViewModel? _selectedSection;

    [ObservableProperty]
    private LoaderSectionViewModel? _activeSection;

    /// <summary>安装向导入口（首项）显示向导，其余分区显示加载器版本列表。</summary>
    public bool IsInstallSection => SelectedSection?.Section is null;

    /// <summary>社区资源分区可见性。</summary>
    public bool IsCompSection => ActiveCompSection is not null;

    /// <summary>下载前保存位置弹窗（仅社区资源分区有效）。</summary>
    public bool IsSaveDialogVisible => ActiveCompSection?.IsSaveDialogVisible == true;

    /// <summary>模组前置确认弹窗（仅社区资源分区有效）。</summary>
    public bool IsDependencyDialogVisible => ActiveCompSection?.IsDependencyDialogVisible == true;

    public bool IsStartButtonVisible => IsInstallSection && Wizard.IsStep2 && !Install.IsInstalling;

    public event EventHandler<string>? Installed;

    private LoaderSectionViewModel CreateClientSection() => new(
        "Client",
        "Vanilla",
        "点击版本可直接安装原版客户端；安装进度显示在底部。",
        LoadClientGroupsAsync);

    private LoaderSectionViewModel CreateLoaderSection(string kind, string title, string iconKey) => new(
        kind,
        title,
        $"点击 Minecraft 版本可为该版本安装 {title} 的最新稳定版；具体加载器版本请在向导中选择。",
        token => LoadLoaderGroupsAsync(kind, iconKey, token));

    private async Task<IReadOnlyList<VersionGroupViewModel>> LoadClientGroupsAsync(CancellationToken token)
    {
        var versions = await _services.Installer
            .GetVersionListAsync(DownloadPolicy.FromConfig(_services.Config), token)
            .ConfigureAwait(true);
        return InstallWizardViewModel.BuildGroups(versions);
    }

    private async Task<IReadOnlyList<VersionGroupViewModel>> LoadLoaderGroupsAsync(
        string kind,
        string iconKey,
        CancellationToken token)
    {
        var policy = DownloadPolicy.FromConfig(_services.Config);
        var provider = _services.LoaderProviders.Get(Enum.Parse<LoaderKind>(kind, true));
        var mcVersions = await provider.GetSupportedMcVersionsAsync(policy, token).ConfigureAwait(true);
        return InstallWizardViewModel.BuildMcVersionGroups(mcVersions, iconKey);
    }

    /// <summary>
    /// 离开下载页：只取消页面级的列表/搜索请求并退订进度监听。
    /// 安装与下载任务刻意不取消——与 PCL-CE 一致，下载只在关闭启动器时停止；
    /// 期间由主窗口右下角的悬浮下载按钮展示进度（见 MainWindow）。
    /// </summary>
    public void Deactivate()
    {
        Wizard.CancelPending();
        ActiveSection?.CancelPending();
        foreach (var section in CompSections)
        {
            section.Detach();
        }
    }

    /// <summary>
    /// 窗口关闭：取消所有在途任务（含安装/解压阶段），并等待下载临时文件与半成品目录回滚完成。
    /// </summary>
    public void Shutdown()
    {
        Wizard.CancelPending();
        Install.CancelForShutdown();
        ActiveSection?.CancelPending();
        foreach (var section in CompSections)
        {
            section.Detach();
        }
    }

    /// <summary>
    /// 重新进入下载页：恢复社区分区的安装进度监听。
    /// 版本列表在此首次拉取（对齐 PCL-CE 的按需加载：PCL-CE 也是进入下载页才经 LoaderTask
    /// 链请求版本清单）；<see cref="InstallWizardViewModel.LoadVersionListAsync"/> 自带缓存与下载源守卫，
    /// 重复进入不会重复请求。
    /// </summary>
    public void Activate()
    {
        if (!IsCompSection)
        {
            _ = Wizard.LoadVersionListAsync();
        }

        foreach (var section in CompSections)
        {
            section.Attach();
        }
    }

    partial void OnSelectedSectionChanged(NavItemViewModel? value)
    {
        foreach (var item in Groups.SelectMany(group => group.Items))
        {
            item.IsActive = ReferenceEquals(item, value);
        }

        // 切换分区时取消上一个分区仍在进行的版本列表请求，并收起其保存/前置弹窗
        ActiveSection?.CancelPending();
        foreach (var navCompSection in CompSections)
        {
            if (!ReferenceEquals(navCompSection, value?.Section))
            {
                navCompSection.DismissDialogs();
            }
        }
        if (value?.Section is LoaderSectionViewModel section)
        {
            ActiveSection = section;
            _ = section.RefreshAsync();
        }
        else
        {
            ActiveSection = null;
            if (!_isInitializing && !IsCompSection)
            {
                _ = Wizard.LoadVersionListAsync();
            }
        }

        if (ActiveCompSection is { Results.Count: 0 } compSection && !compSection.IsSearching && !_skipAutoSearch)
        {
            _ = compSection.SearchFromStartCommand.ExecuteAsync(null);
        }

        OnPropertyChanged(nameof(IsStartButtonVisible));
        OnPropertyChanged(nameof(IsSaveDialogVisible));
        OnPropertyChanged(nameof(IsDependencyDialogVisible));
        OnPropertyChanged(nameof(IsFavoritesSection));
        OnPropertyChanged(nameof(ActiveFavoritesSection));

        if (IsFavoritesSection)
        {
            FavoritesSection.Refresh();
        }

        // 通报当前资源类别：版本管理分区据此跟随（下载完资源回来仍停在同一分区）
        if (ActiveCompSection is { } active)
        {
            ResourceCategoryChanged?.Invoke(this, active.Type);
        }
    }

    /// <summary>从收藏夹打开项目：切到对应社区分区并直接加载详情（不触发列表重搜）。</summary>
    private void OpenFavorite(CompProject project, CompResourceType type)
    {
        var section = CompSections.FirstOrDefault(item => item.Type == type);
        var nav = Groups.SelectMany(group => group.Items)
            .FirstOrDefault(item => ReferenceEquals(item.Section, section));
        if (section is null || nav is null)
        {
            return;
        }

        _skipAutoSearch = true;
        SelectedSection = nav;
        _skipAutoSearch = false;
        _ = section.OpenProjectAsync(project);
    }

    /// <summary>
    /// 从实例资源列表进入下载页：选中对应社区分区，套用实例的游戏版本/加载器筛选，
    /// 并把该实例作为保存位置的优先目标。调用前主窗口已切到下载页（分区处于 Attach 状态）。
    /// </summary>
    public void OpenCompSection(
        CompResourceType type,
        string? gameVersion,
        string? loaderLabel,
        string? preferredInstanceId)
    {
        var section = CompSections.FirstOrDefault(item => item.Type == type);
        var nav = Groups.SelectMany(group => group.Items)
            .FirstOrDefault(item => ReferenceEquals(item.Section, section));
        if (section is null || nav is null)
        {
            return;
        }

        _skipAutoSearch = true;
        SelectedSection = nav;
        _skipAutoSearch = false;

        // 世界存档本质与 MC 版本无关（存档能被多个版本读取），带版本筛选会把结果砍到接近空，
        // 因此世界分区不套用实例版本，只保留实例作为保存位置的优先目标。
        var effectiveVersion = type == CompResourceType.World ? null : gameVersion;
        section.PrepareTarget(effectiveVersion, MapLoaderLabel(loaderLabel), preferredInstanceId);
        // 目标分区可能已经是当前分区（SelectedSection 未变，不会触发 OnSelectedSectionChanged）：
        // 这里显式通报一次，保证版本管理分区一定跟着切过去。
        ResourceCategoryChanged?.Invoke(this, section.Type);
        if (!section.IsSearching)
        {
            _ = section.SearchFromStartCommand.ExecuteAsync(null);
        }
    }

    private static string? MapLoaderLabel(string? loaderLabel) => loaderLabel switch
    {
        "Forge" or "Cleanroom" => "Forge",
        "NeoForge" => "NeoForge",
        "Fabric" or "Legacy Fabric" or "Quilt" => loaderLabel == "Quilt" ? "Quilt" : "Fabric",
        _ => null
    };

    [RelayCommand]
    private void SelectSection(NavItemViewModel? item) => SelectedSection = item;

    /// <summary>
    /// 下载页内部存在上一层（从深到浅）：社区资源分区的保存/前置弹窗 → 资源详情页 →
    /// 任意分区（社区资源 / 收藏夹 / 安装包加载器）→ 安装向导的加载器子页 / 加载器卡片步。
    /// </summary>
    public bool CanGoBack =>
        (ActiveCompSection is { IsSaveDialogVisible: true } or { IsDependencyDialogVisible: true })
        || ActiveCompSection?.SelectedProject is not null
        || SelectedSection?.Section is not null
        || Wizard.IsLoaderPage
        || Wizard.IsStep2;

    /// <summary>全局 Esc「上一步」：按上面 CanGoBack 的层级从深到浅逐层返回，一次退一层。</summary>
    public void GoBack()
    {
        if (ActiveCompSection is { } section)
        {
            if (section.IsSaveDialogVisible || section.IsDependencyDialogVisible)
            {
                section.DismissDialogs();
                return;
            }

            if (section.SelectedProject is not null)
            {
                section.SelectedProject = null;
                return;
            }
        }

        if (SelectedSection?.Section is not null)
        {
            GoToInstallSection();
            return;
        }

        if (Wizard.IsLoaderPage)
        {
            Wizard.BackToLoaderCardsCommand.Execute(null);
            return;
        }

        if (Wizard.IsStep2)
        {
            Wizard.BackToMcListCommand.Execute(null);
        }
    }

    private void GoToInstallSection()
    {
        var installNav = Groups.SelectMany(group => group.Items)
            .FirstOrDefault(item => item.Section is null);
        SelectedSection = installNav;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsFavoritesSection)
        {
            // 收藏夹只读本地文件，刷新不发网络请求
            FavoritesSection.Refresh();
            return;
        }

        if (IsInstallSection)
        {
            Wizard.Invalidate();
            await Wizard.LoadVersionListAsync(force: true).ConfigureAwait(true);
            return;
        }

        if (ActiveCompSection is not null)
        {
            await ActiveCompSection.SearchFromStartCommand.ExecuteAsync(null).ConfigureAwait(true);
            return;
        }

        if (ActiveSection is not null)
        {
            _services.LoaderProviders.Cache.Clear();
            await ActiveSection.RefreshAsync(force: true).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task ActivateSectionItemAsync(VersionItemViewModel? item)
    {
        if (item?.Payload is not VersionSummary summary || ActiveSection is null)
        {
            return;
        }

        // 安装任务串行：正在装的时候点别的版本要给出反馈，而不是静默无响应
        //（之前在装 Forge 时点 OptiFine 完全没反应，看着就像"选不了其他加载器"）
        if (Install.IsInstalling)
        {
            _toast?.Invoke($"正在安装 {Install.InstallingName}，完成后再选择其它加载器");
            return;
        }

        // 版本行单选：点谁只高亮谁，避免整组条目共享同一个选中状态
        ActiveSection.SelectItem(item);
        var kind = ActiveSection.Kind.ToLowerInvariant();
        if (kind is "client")
        {
            await Install.RunVanillaAsync(summary, summary.Id).ConfigureAwait(true);
            return;
        }

        // 加载器分区：安装该加载器在所选 MC 版本下的最新稳定版
        var targetName = kind switch
        {
            "optifine" => $"{summary.Id}-optifine",
            "liteloader" => $"{summary.Id}-liteloader",
            _ => $"{summary.Id}-{kind}"
        };
        // 同名实例已存在时自动追加序号（26.3-fabric → 26.3-fabric-1 …）
        targetName = InstanceNameValidator.GetAvailableName(
            _services.Config.EffectiveGameDirectory, targetName);
        var companionModSlugs = kind switch
        {
            "fabric" => new[] { "fabric-api" },
            "legacyfabric" => new[] { "legacy-fabric-api" },
            _ => []
        };
        var plan = new LoaderInstallPlan
        {
            Kind = kind,
            GameDirectory = _services.Config.EffectiveGameDirectory,
            GameVersion = summary.Id,
            TargetName = targetName,
            CompanionModSlugs = companionModSlugs,
            Policy = DownloadPolicy.FromConfig(_services.Config),
            VersionIsolation = _services.Config.IsInstanceIsolated(targetName),
            Threads = _services.Config.DownloadThreads,
            JavaPath = _services.Config.JavaPath
        };
        await Install.RunPlanAsync(plan, $"{summary.Id} · {ActiveSection.Title}").ConfigureAwait(true);
    }

    [RelayCommand]
    private void CancelInstall() => Install.Cancel();

    private void OnInstallCompleted(object? sender, string installedId)
    {
        Installed?.Invoke(this, installedId);
    }
}
