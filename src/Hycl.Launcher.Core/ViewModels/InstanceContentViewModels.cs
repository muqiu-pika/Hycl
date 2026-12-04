using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hycl.Launcher.Core.Game;
using Hycl.Launcher.Core.Game.Comp;
using Hycl.Launcher.Core.Services;

namespace Hycl.Launcher.Core.ViewModels;

/// <summary>实例管理页左侧导航分区（对应 PCL-CE PageInstanceLeft 的条目）。</summary>
public enum InstanceSection
{
    Overview,
    Setup,
    Modify,
    Export,
    Saves,
    Screenshots,
    Mods,
    ResourcePacks,
    ShaderPacks,
    DataPacks,
    Schematics,
    Servers
}

/// <summary>内容列表里的一行（模组 / 资源包 / 光影 / 数据包 / 投影 / 截图）。</summary>
public sealed partial class LocalContentItemViewModel : ObservableObject
{
    private readonly string _searchText;

    public LocalContentItemViewModel(LocalContentFile file, LocalContentMetadata metadata)
    {
        File = file;
        Metadata = metadata;
        _searchText = string.Join('\n',
            file.Name,
            System.IO.Path.GetFileNameWithoutExtension(file.Name),
            metadata.Name,
            metadata.Version,
            metadata.Description,
            metadata.ModId,
            string.Join(' ', metadata.Tags));
    }

    public LocalContentFile File { get; }

    public LocalContentMetadata Metadata { get; }

    public string Name => Metadata.Name.Length > 0 ? Metadata.Name : File.Name;

    public string Path => File.Path;

    public string FileName => File.Name;

    public string VersionText => Metadata.Version.Length > 0 ? Metadata.Version : "—";

    public string Description => Metadata.Description;

    public string? PreviewUrl => File.IsDirectory ? null : Path;

    public bool IsDirectory => File.IsDirectory;

    public bool HasIcon => IconUrl.Length > 0 && !IsImage;

    public bool IsImage => !IsDirectory &&
                           (Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                            Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                            Name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));

    public bool IsEnabled => File.IsEnabled;

    public string StateText => IsEnabled ? "" : "已禁用";

    /// <summary>禁用/启用按钮文案随状态变化：已启用显示「禁用」，已禁用显示「启用」。</summary>
    public string ToggleText => IsEnabled ? "禁用" : "启用";

    public string Info => $"{InstanceContentService.FormatSize(File.Size)} · {File.Modified:yyyy-MM-dd HH:mm}";

    public string MetaText => $"{Info} · {VersionText} · {SourceText}";

    /// <summary>无社区图标且非图片文件时回退到通用图标。</summary>
    public bool ShowFallbackIcon => !HasIcon && !IsImage;

    /// <summary>名称/描述/标签/文件名/modid 的合并索引，供搜索框过滤。</summary>
    public string SearchText => _searchText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateText))]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateText))]
    private string _latestVersion = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MetaText))]
    private string _sourceText = "本地";

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>社区项目图标 URL（识别成功后由更新检测填充，HyclImage 自带磁盘缓存）。</summary>
    [ObservableProperty]
    private string _iconUrl = "";

    /// <summary>最近一次洞察检查的缓存数据（一键更新按此下载最新兼容版本）。</summary>
    public ContentInsightEntry? Insight { get; set; }

    public string UpdateText => IsUpdateAvailable
        ? (LatestVersion.Length > 0 ? $"可更新 {LatestVersion}" : "可更新")
        : "";

    public bool Matches(string query) => SearchText.Contains(query, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 通用本地内容列表：模组（支持启用/禁用）、资源包、光影包、数据包、投影原理图、截图。
/// 工具条（搜索/导入/下载入口/全选/导出/模组关系）+ 分类计数 + 排序都在这里统一处理。
/// </summary>
public sealed partial class InstanceFilesViewModel : ObservableObject
{
    public const string SortByName = "资源名称";
    public const string SortByFileName = "文件名";
    public const string SortBySize = "大小";

    /// <summary>
    /// 每页渲染条数（对齐 PCL-CE / HMCL 的资源列表分页 40~50 条）：
    /// 本列表在实例详情页的大 ScrollViewer 内，无法依赖 ListBox 的 UI 虚拟化，
    /// 一次渲染几百张重卡片（图标+按钮）会让 UI 线程停摆数秒、内存数倍暴涨——
    /// 用客户端分页把实例化数量限制在单页（Items 仍保留过滤后全集，
    /// 全选/已选计数/批量更新语义不受分页影响）。
    /// </summary>
    public const int PageSize = 50;

    private readonly LauncherServices _services;
    private readonly List<LocalContentItemViewModel> _allItems = [];
    private string _gameDirectory = "";
    private string _directory = "";
    private string[] _extensions = [];
    private bool _includeDirectories;
    private bool _supportsDisable;
    private CompResourceType? _resourceType;
    private string _gameVersion = "";
    private string _loader = "";
    private CancellationTokenSource? _updateCts;
    private int _loadGeneration;

    public InstanceFilesViewModel(LauncherServices services)
    {
        _services = services;
        SortOptions = [SortByName, SortByFileName, SortBySize];
    }

    /// <summary>UI 注入的文件选择器（从文件安装；返回 null 表示用户取消）。</summary>
    public Func<string?, Task<string?>>? FilePicker { get; set; }

    /// <summary>UI 注入的保存位置选择器（导出信息；返回 null 表示用户取消）。</summary>
    public Func<string?, Task<string?>>? SaveInfoPicker { get; set; }

    /// <summary>进入下载页并选中对应资源类别（由主窗口接线）。</summary>
    public Action<CompResourceType>? DownloadRequested { get; set; }

    /// <summary>提示用户去左侧版本列表切换实例（由实例页接线，用于「实例选择」按钮）。</summary>
    public Action? InstancePickRequested { get; set; }

    public ObservableCollection<LocalContentItemViewModel> Items { get; } = new();

    /// <summary>当前页渲染的子集（XAML 绑定此集合；翻页/过滤时整体替换内容）。</summary>
    public ObservableCollection<LocalContentItemViewModel> VisibleItems { get; } = new();

    /// <summary>当前页码（1 起始；过滤集合变化时钳制到合法范围）。</summary>
    private int _currentPage = 1;

    public int TotalPages => Math.Max(1, (int)Math.Ceiling(Items.Count / (double)PageSize));

    public bool PagerVisible => Items.Count > PageSize;

    public bool CanGoPrevPage => _currentPage > 1;

    public bool CanGoNextPage => _currentPage < TotalPages;

    public string CurrentPageText => $"第 {_currentPage} / {TotalPages} 页";

    public ObservableCollection<ModRelationLine> Relations { get; } = new();

    public IReadOnlyList<string> SortOptions { get; }

    [ObservableProperty]
    private string _sectionTitle = "本地内容";

    [ObservableProperty]
    private string _emptyText = "";

    [ObservableProperty]
    private string _statusMessage = "";

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _showToggle;

    [ObservableProperty]
    private bool _isShowingUpdates;

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private string _selectedSort = SortByName;

    [ObservableProperty]
    private bool _sortDescending;

    [ObservableProperty]
    private bool _isCheckingUpdates;

    /// <summary>批量更新进行中（一键更新按钮防重入）。</summary>
    [ObservableProperty]
    private bool _isUpdating;

    partial void OnIsUpdatingChanged(bool value) => OnPropertyChanged(nameof(UpdateAllText));

    [ObservableProperty]
    private string _updateCheckText = "";

    [ObservableProperty]
    private bool _isRelationsDialogVisible;

    /// <summary>「该实例不可使用模组」提示卡是否显示（对齐 PCL-CE 的加载器缺失提示）。</summary>
    [ObservableProperty]
    private bool _isLoaderBlockedDialogVisible;

    [ObservableProperty]
    private string _loaderBlockedTitle = "该实例不可使用模组";

    /// <summary>提示卡正文：说明需要先装加载器，或切换到了错误的实例。</summary>
    public string LoaderBlockedBody =>
        "你需要先安装 Forge、Fabric 等模组加载器才能使用模组，请在下载页面安装这些实例。\n"
        + "如果你已经安装过了模组加载器，那么你很可能选择了错误的实例，请点击实例选择按钮切换实例。";

    [ObservableProperty]
    private string _relationsSummary = "";

    public string Directory => _directory;

    public bool HasItems => Items.Count > 0;

    public string CountText => _allItems.Count == 0
        ? ""
        : Items.Count == _allItems.Count
            ? $"共 {_allItems.Count} 项"
            : $"当前 {Items.Count} / 共 {_allItems.Count} 项";

    public string AllCountText => $"全部({_allItems.Count})";

    public string UpdatableCountText => $"可更新({_allItems.Count(item => item.IsUpdateAvailable && item.IsEnabled)})";

    /// <summary>可更新资源数量（一键更新按钮徽标用；禁用的资源不计入，对齐 PCL-CE 的 enabled 门槛）。</summary>
    public int UpdatableCount => _allItems.Count(item => item.IsUpdateAvailable && item.IsEnabled);

    public bool HasUpdatable => UpdatableCount > 0 && CanCheckUpdates;

    /// <summary>一键更新按钮文案：显示待更新数量；批量进行中显示进度状态。</summary>
    public string UpdateAllText => IsUpdating ? "正在批量更新…" : $"一键更新 ({UpdatableCount})";

    public string EmptyTitle => _allItems.Count == 0 ? "还没有资源" : "没有匹配的资源";

    public string EmptyDescription
    {
        get
        {
            if (_allItems.Count == 0)
            {
                return EmptyText.Length > 0 ? EmptyText : "当前目录下还没有资源。";
            }

            return IsShowingUpdates && SearchText.Trim().Length == 0
                ? "没有检测到可更新的资源。"
                : "试试调整搜索关键词，或切换回「全部」。";
        }
    }

    public bool CanCheckUpdates =>
        _resourceType is CompResourceType.Mod or CompResourceType.ResourcePack
            or CompResourceType.Shader or CompResourceType.DataPack
        && _allItems.Count > 0;

    public bool ShowUpdateFilter => CanCheckUpdates;

    public bool ShowDownloadEntry => _resourceType is not null;

    public bool ShowModRelations => _resourceType == CompResourceType.Mod;

    public bool AllSelected => Items.Count > 0 && Items.All(item => item.IsSelected);

    public string AllSelectText => AllSelected ? "取消全选" : "全选";

    public string SelectionText => $"已选 {Items.Count(item => item.IsSelected)} / {Items.Count}";

    public string SortDirectionText => SortDescending ? "降序" : "升序";

    public void Configure(
        string gameDirectory,
        string directory,
        string emptyText,
        string[] extensions,
        bool includeDirectories,
        bool supportsDisable,
        CompResourceType? resourceType = null,
        string gameVersion = "",
        string loader = "",
        string sectionTitle = "本地内容")
    {
        CancelUpdateCheck();
        _loadGeneration++;
        _gameDirectory = gameDirectory;
        _directory = directory;
        EmptyText = emptyText;
        _extensions = extensions;
        _includeDirectories = includeDirectories;
        _supportsDisable = supportsDisable;
        _resourceType = resourceType;
        _gameVersion = gameVersion;
        _loader = loader;
        SectionTitle = sectionTitle;
        ShowToggle = supportsDisable;
        StatusMessage = "";
        UpdateCheckText = "";
        IsCheckingUpdates = false;
        IsShowingUpdates = false;
        _currentPage = 1;
        SearchText = "";
        SelectedSort = SortByName;
        SortDescending = false;
        IsRelationsDialogVisible = false;
        IsLoaderBlockedDialogVisible = false;
        Relations.Clear();
        DetachItems();
        _allItems.Clear();
        Items.Clear();
        VisibleItems.Clear();
        NotifyListState();
        OnPropertyChanged(nameof(Directory));
        OnPropertyChanged(nameof(ShowDownloadEntry));
        OnPropertyChanged(nameof(ShowModRelations));
        OnPropertyChanged(nameof(CanCheckUpdates));
        OnPropertyChanged(nameof(ShowUpdateFilter));
    }

    public Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    /// <summary>
    /// 离开版本页时释放本列表的重内容（模组卡片、关系行、图标位图引用）：
    /// 之前切到别的标签页只是取消请求，几百个 LocalContentItemViewModel
    /// （每个都带合并搜索串与元数据）仍整份留在内存里，构成版本页的常驻大头。
    /// 再次进入时 RefreshAsync 会重建，元数据与洞察都有缓存，代价很小。
    /// </summary>
    public void Suspend()
    {
        CancelUpdateCheck();
        _loadGeneration++;
        // 内容已清空，下次进入必须重新扫目录（让 Activate 之后的 RefreshSectionContent 生效）
        _directory = "";
        IsLoading = false;
        IsCheckingUpdates = false;
        IsUpdating = false;
        DetachItems();
        _allItems.Clear();
        Items.Clear();
        VisibleItems.Clear();
        Relations.Clear();
        IsRelationsDialogVisible = false;
        StatusMessage = "";
        UpdateCheckText = "";
        NotifyListState();
    }

    private async Task LoadAsync()
    {
        var generation = ++_loadGeneration;
        CancelUpdateCheck();
        if (string.IsNullOrWhiteSpace(_directory))
        {
            DetachItems();
            _allItems.Clear();
            Items.Clear();
            VisibleItems.Clear();
            NotifyListState();
            return;
        }

        IsLoading = true;
        try
        {
            var directory = _directory;
            var extensions = _extensions;
            var includeDirectories = _includeDirectories;
            var snapshot = await Task.Run(
                () => InstanceContentService.Scan(directory, extensions, includeDirectories)).ConfigureAwait(true);
            if (generation != _loadGeneration)
            {
                return;
            }

            var items = await Task.Run(() => snapshot
                .Select(file => new LocalContentItemViewModel(
                    file,
                    LocalContentMetadataReader.Read(file.Path, file.IsDirectory)))
                .ToList()).ConfigureAwait(true);
            if (generation != _loadGeneration)
            {
                return;
            }

            DetachItems();
            _allItems.Clear();
            _allItems.AddRange(items);
            foreach (var item in _allItems)
            {
                item.PropertyChanged += OnItemPropertyChanged;
            }

            StatusMessage = "";
            UpdateCheckText = "";
            ApplyFilter();
            if (CanCheckUpdates && generation == _loadGeneration)
            {
                var cacheKey = ContentInsightCache.MakeKey(_directory, _resourceType?.ToString() ?? "local");
                var cached = ContentInsightCache.Load(_services.Paths.CacheDirectory, cacheKey);

                // ① 先把缓存里能对上的资源立刻画出来：图标、来源、可更新标记全部先显示，
                //    不等联网、也不看 TTL——用户进入页面就能看到上次的结果。
                var shown = ApplyCachedEntriesImmediately(items, cached);
                if (shown > 0)
                {
                    UpdateListState();
                }

                // ② 再比对文件集签名（只看路径/大小/修改时间，不读文件内容）：
                //    完全一致就说明没有任何资源被动过，直接沿用上次结果收工——
                //    既不算 SHA-1、也不发请求。之前这里还要求 24 小时内检查过，
                //    于是每天第一次进模组页都必然重算全部模组的哈希并把几百个
                //    文件同时塞进 pending 联网反查，内存与磁盘 IO 都在那一刻冲顶。
                //    时效性由「重新检测」按钮与文件变更共同保证（PCL-CE / HMCL 同款语义）。
                //    只有快照明显过期（7 天）才主动重查，避免搬用一份多年不更新的数据。
                if (IsSnapshotCurrent(cached) && !ContentInsightCache.IsStale(cached))
                {
                    var missingIcons = CountMissingIcons(items);
                    UpdateCheckText = $"已加载本地缓存：{shown} 项"
                                      + (missingIcons > 0 ? "（正在补齐图标）" : "（文件未变动，未联网）");
                    if (missingIcons > 0)
                    {
                        _ = RefreshMissingIconsAsync(generation, cacheKey);
                    }

                    return;
                }

                UpdateCheckText = shown > 0 ? $"已显示缓存内容：{shown} 项，正在检查变更…" : "";
                _ = RunUpdateCheckAsync(generation);
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsLoading = false;
                PerfTrace.MarkMemory($"{SectionTitle}加载完成:{_allItems.Count}项");
                // 列表渲染与后续检测会产生大量 LOH 碎片（图标字节/JSON 缓冲），
                // 落定后延迟做一次全收集，避免任务管理器内存长期停在峰值
                GcReclaimer.RequestSettle($"{SectionTitle}加载", _services.Logger);
            }
        }
    }

    /// <summary>
    /// 用缓存立刻填充列表（不判断 TTL、不判断整体签名）：只要单个文件的路径/大小/修改时间对得上，
    /// 就把上次的图标、来源与可更新状态先显示出来。这样进入页面第一帧就有内容，
    /// 后台再慢慢核对差异（新增/改动的文件才需要联网）。
    /// </summary>
    private static int ApplyCachedEntriesImmediately(
        IReadOnlyList<LocalContentItemViewModel> items,
        ContentInsightSnapshot cached)
    {
        if (cached.IsEmpty)
        {
            return 0;
        }

        var byPath = cached.Entries
            .GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var applied = 0;
        foreach (var item in items)
        {
            if (item.IsDirectory
                || !byPath.TryGetValue(item.Path, out var entry)
                || entry.Size != item.File.Size
                || entry.MTimeTicks != item.File.Modified.Ticks)
            {
                continue;
            }

            ApplyCachedEntry(item, entry);
            applied++;
        }

        return applied;
    }

    /// <summary>
    /// 文件集是否与缓存一致（路径/大小/修改时间的有序签名相同，且每个文件都有对应条目）。
    /// 只看文件系统元数据，代价与资源数量线性相关但不读文件内容。
    /// </summary>
    private bool IsSnapshotCurrent(ContentInsightSnapshot cached)
    {
        if (cached.IsEmpty)
        {
            return false;
        }

        var files = _allItems.Where(item => !item.IsDirectory).ToList();
        var signature = ContentInsightCache.ComputeSignature(
            files.Select(item => (item.Path, item.File.Size, item.File.Modified.Ticks)));
        if (!signature.Equals(cached.Signature, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var known = cached.Entries
            .Select(entry => entry.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 缺条目 = 数据不全（例如上次检测被中途取消）：按必要刷新处理
        return files.All(item => known.Contains(item.Path));
    }

    /// <summary>已识别到社区项目但缺图标的条目数（缓存命中后需要补一次轻量图标请求）。</summary>
    private static int CountMissingIcons(IReadOnlyList<LocalContentItemViewModel> items)
        => items.Count(item => !item.IsDirectory
                               && item.Insight is { ProjectId.Length: > 0, IconUrl.Length: 0 });

    /// <summary>把一条缓存记录回填到列表项（来源/图标/可更新状态）。</summary>
    private static void ApplyCachedEntry(LocalContentItemViewModel item, ContentInsightEntry entry)
    {
        item.Insight = entry;
        item.SourceText = entry.Source;
        if (entry.IconUrl.Length > 0)
        {
            item.IconUrl = entry.IconUrl;
        }

        // 与联网路径共用同一套判据：光靠「版本 Id 不同」会把
        // 「3.8.0 → 3.8.0+forge」「6.2.3 → 5.6.3」这类假更新/降级一起当成可更新。
        var updateAvailable = DecideUpdate(
            installedVersionName: entry.InstalledVersionName,
            installedVersionId: entry.InstalledVersionId,
            installedPublished: entry.InstalledPublishedTicks > 0
                ? new DateTimeOffset(entry.InstalledPublishedTicks, TimeSpan.Zero)
                : null,
            candidateVersionName: entry.LatestVersionName,
            candidateVersionId: entry.LatestVersionId,
            candidatePublished: entry.LatestPublishedTicks > 0
                ? new DateTimeOffset(entry.LatestPublishedTicks, TimeSpan.Zero)
                : null,
            out _);
        item.IsUpdateAvailable = updateAvailable;
        item.LatestVersion = updateAvailable ? entry.LatestVersionName : "";
    }

    /// <summary>
    /// 仅补齐缺图标的项目（缓存命中但图标字段为空时的「缺少数据」场景）：
    /// 只请求图标地址，不重新做指纹反查；失败静默，下次打开再试。
    /// </summary>
    private async Task RefreshMissingIconsAsync(int generation, string cacheKey)
    {
        var pending = _allItems
            .Where(item => !item.IsDirectory && item.Insight is { ProjectId.Length: > 0, IconUrl.Length: 0 })
            .ToList();
        if (pending.Count == 0)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = cts.Token;
            var modrinthIds = pending
                .Where(item => !item.Insight!.IsFromCurseForge)
                .Select(item => item.Insight!.ProjectId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var curseForgeIds = pending
                .Where(item => item.Insight!.IsFromCurseForge)
                .Select(item => item.Insight!.ProjectId)
                .Where(id => long.TryParse(id, out var parsed) && parsed > 0)
                .Select(long.Parse)
                .Distinct()
                .ToList();
            if (modrinthIds.Count == 0 && curseForgeIds.Count == 0)
            {
                return;
            }

            var modrinthIcons = modrinthIds.Count > 0
                ? await new ModrinthClient(_services.CompRequester).GetProjectIconUrlsAsync(modrinthIds, token).ConfigureAwait(true)
                : new Dictionary<string, string>();
            var curseForgeIcons = curseForgeIds.Count > 0
                ? await new CurseForgeClient(_services.CompRequester, _services.Logger).GetModIconUrlsAsync(curseForgeIds, token).ConfigureAwait(true)
                : new Dictionary<long, string>();

            if (generation != _loadGeneration)
            {
                return;
            }

            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in pending)
            {
                var entry = item.Insight!;
                var icon = entry.IsFromCurseForge
                    ? (long.TryParse(entry.ProjectId, out var id) && curseForgeIcons.TryGetValue(id, out var cfIcon) ? cfIcon : "")
                    : (modrinthIcons.TryGetValue(entry.ProjectId, out var mrIcon) ? mrIcon : "");
                if (icon.Length == 0)
                {
                    continue;
                }

                var updated = entry with { IconUrl = icon };
                item.Insight = updated;
                item.IconUrl = icon;
                resolved[item.Path] = icon;
            }

            if (resolved.Count == 0)
            {
                return;
            }

            var snapshot = ContentInsightCache.Load(_services.Paths.CacheDirectory, cacheKey);
            if (snapshot.IsEmpty)
            {
                return;
            }

            var entries = snapshot.Entries
                .Select(entry => resolved.TryGetValue(entry.Path, out var icon) ? entry with { IconUrl = icon } : entry)
                .ToList();
            ContentInsightCache.Save(
                _services.Paths.CacheDirectory,
                cacheKey,
                snapshot with { Entries = entries, SavedAtTicks = DateTime.UtcNow.Ticks });
            UpdateCheckText = $"已加载本地缓存：{_allItems.Count(item => !item.IsDirectory)} 项（已补齐图标，未重新检测）";
            GcReclaimer.RequestSettle($"{SectionTitle}图标补齐", _services.Logger);
        }
        catch (OperationCanceledException)
        {
            // 超时不提示：图标缺失只影响观感
        }
        catch (Exception ex)
        {
            _services.Logger.Warn($"补齐资源图标失败（忽略）：{ex.Message}");
        }
    }

    /// <summary>缓存命中后刷新依赖列表状态的派生属性（可更新徽标/筛选结果）。</summary>
    private void UpdateListState()
    {
        NotifyListState();
        ApplyFilter();
    }

    private void OnItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalContentItemViewModel.IsSelected))
        {
            OnPropertyChanged(nameof(AllSelected));
            OnPropertyChanged(nameof(AllSelectText));
            OnPropertyChanged(nameof(SelectionText));
        }
        else if (e.PropertyName == nameof(LocalContentItemViewModel.IsUpdateAvailable))
        {
            OnPropertyChanged(nameof(UpdatableCountText));
            if (IsShowingUpdates)
            {
                ApplyFilter();
            }
        }
    }

    private void DetachItems()
    {
        foreach (var item in _allItems)
        {
            item.PropertyChanged -= OnItemPropertyChanged;
        }
    }

    private void ApplyFilter()
    {
        var query = SearchText.Trim();
        IEnumerable<LocalContentItemViewModel> filtered = _allItems;
        if (IsShowingUpdates)
        {
            filtered = filtered.Where(item => item.IsUpdateAvailable);
        }

        if (query.Length > 0)
        {
            filtered = filtered.Where(item => item.Matches(query));
        }

        var sorted = SortItems(filtered).ToList();

        // 内容没变就整段跳过：更新检测会逐项回填 IsUpdateAvailable，每次都给 Items 做
        // Clear + 重填的话，Avalonia 会把整页 50 个卡片模板全部销毁重建——每张卡片还带
        // 两个 HyclImage（重新解码位图）。这正是「检测期间模组页内存越刷越高」的原因。
        if (Items.SequenceEqual(sorted))
        {
            RebuildVisibleItems();
            NotifyListState();
            return;
        }

        Items.Clear();
        foreach (var item in sorted)
        {
            Items.Add(item);
        }

        // 过滤集合变小后页码可能越界：钳制而不是强制回第一页（更新检测逐项回填时
        // 会反复触发 ApplyFilter，保持用户所在页不被打断；搜索/排序变化才显式回首页）
        if (_currentPage > TotalPages)
        {
            _currentPage = TotalPages;
        }

        RebuildVisibleItems();
        NotifyListState();
    }

    /// <summary>
    /// 把当前页的条目同步进 VisibleItems（只实例化单页卡片）。
    /// 对已经是目标内容的集合不做任何增删：ObservableCollection 的 Clear 会让
    /// ItemsControl 立刻销毁全部卡片，随后再逐项重建，形成一次无谓的整页重建。
    /// </summary>
    private void RebuildVisibleItems()
    {
        var start = (_currentPage - 1) * PageSize;
        var count = Math.Max(0, Math.Min(PageSize, Items.Count - start));
        var desired = new List<LocalContentItemViewModel>(count);
        for (var i = start; i < start + count; i++)
        {
            desired.Add(Items[i]);
        }

        if (VisibleItems.SequenceEqual(desired))
        {
            return;
        }

        VisibleItems.Clear();
        foreach (var item in desired)
        {
            VisibleItems.Add(item);
        }
    }

    private void NotifyPagerState()
    {
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(CurrentPageText));
        OnPropertyChanged(nameof(CanGoPrevPage));
        OnPropertyChanged(nameof(CanGoNextPage));
        OnPropertyChanged(nameof(PagerVisible));
    }

    [RelayCommand]
    private void GoPrevPage()
    {
        if (!CanGoPrevPage)
        {
            return;
        }

        _currentPage--;
        RebuildVisibleItems();
        NotifyPagerState();
    }

    [RelayCommand]
    private void GoNextPage()
    {
        if (!CanGoNextPage)
        {
            return;
        }

        _currentPage++;
        RebuildVisibleItems();
        NotifyPagerState();
    }

    private IEnumerable<LocalContentItemViewModel> SortItems(IEnumerable<LocalContentItemViewModel> items)
    {
        // 有更新的资源始终排最前面（对齐 PCL-CE 的可更新置顶），再按所选维度排序
        var ordered = SelectedSort switch
        {
            SortByFileName => SortDescending
                ? items.OrderByDescending(item => item.FileName, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(item => item.FileName, StringComparer.OrdinalIgnoreCase),
            SortBySize => SortDescending
                ? items.OrderByDescending(item => item.File.Size)
                : items.OrderBy(item => item.File.Size),
            _ => SortDescending
                ? items.OrderByDescending(item => item.Name, StringComparer.OrdinalIgnoreCase)
                : items.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
        };
        return ordered
            .ThenByDescending(item => item.IsUpdateAvailable)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase);
    }

    private void NotifyListState()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(AllCountText));
        OnPropertyChanged(nameof(UpdatableCountText));
        OnPropertyChanged(nameof(UpdatableCount));
        OnPropertyChanged(nameof(HasUpdatable));
        OnPropertyChanged(nameof(UpdateAllText));
        OnPropertyChanged(nameof(IsUpdating));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
        OnPropertyChanged(nameof(AllSelected));
        OnPropertyChanged(nameof(AllSelectText));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(CanCheckUpdates));
        OnPropertyChanged(nameof(ShowUpdateFilter));
        OnPropertyChanged(nameof(ShowDownloadEntry));
        OnPropertyChanged(nameof(ShowModRelations));
        NotifyPagerState();
    }

    partial void OnSearchTextChanged(string value)
    {
        _currentPage = 1;
        ApplyFilter();
    }

    /// <summary>
    /// 搜索框回车：本列表是即时过滤（输入即在本地筛选，不发网络请求），
    /// 回车把分页归位到第一页并重算一次过滤/计数，行为与点击「全部」一致，
    /// 让「敲完名字按回车」得到确定的结果。
    /// </summary>
    [RelayCommand]
    private void SubmitSearch()
    {
        _currentPage = 1;
        ApplyFilter();
        StatusMessage = Items.Count == 0 && SearchText.Trim().Length > 0
            ? $"没有匹配「{SearchText.Trim()}」的资源"
            : StatusMessage;
    }

    partial void OnSelectedSortChanged(string value)
    {
        _currentPage = 1;
        ApplyFilter();
    }

    partial void OnSortDescendingChanged(bool value)
    {
        OnPropertyChanged(nameof(SortDirectionText));
        _currentPage = 1;
        ApplyFilter();
    }

    partial void OnIsShowingUpdatesChanged(bool value)
    {
        _currentPage = 1;
        ApplyFilter();
    }

    /// <summary>
    /// 重新检测：清除本分区的洞察缓存后重扫（对齐 PCL-CE 的手动刷新=删除 LocalComp.json），
    /// 用于缓存里缺图标/来源不全时强制走一轮完整识别。
    /// </summary>
    [RelayCommand]
    private async Task RecheckAsync()
    {
        if (IsCheckingUpdates || _directory.Length == 0)
        {
            return;
        }

        try
        {
            var cacheKey = ContentInsightCache.MakeKey(_directory, _resourceType?.ToString() ?? "local");
            ContentInsightCache.Clear(_services.Paths.CacheDirectory, cacheKey);
            // 一并丢弃进程内元数据缓存：否则「重新检测」仍会命中上次解压得到的名称/依赖，
            // 用户看不到任何变化
            LocalContentMetadataReader.ClearCache();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉就让它自然过期，不强求
        }

        StatusMessage = "已清除缓存，正在重新检测…";
        await LoadAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void ShowAll()
    {
        IsShowingUpdates = false;
    }

    [RelayCommand]
    private void ShowUpdates()
    {
        if (CanCheckUpdates)
        {
            IsShowingUpdates = true;
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        var select = !AllSelected;
        foreach (var item in Items)
        {
            item.IsSelected = select;
        }

        OnPropertyChanged(nameof(AllSelected));
        OnPropertyChanged(nameof(AllSelectText));
        OnPropertyChanged(nameof(SelectionText));
    }

    [RelayCommand]
    private void ToggleSortDirection()
    {
        SortDescending = !SortDescending;
    }

    [RelayCommand]
    private void DownloadNew()
    {
        if (_resourceType is not { } type)
        {
            return;
        }

        // 模组必须有模组加载器才能加载：原版（或只有 OptiFine 之类非加载器整合）实例
        // 先弹出与 PCL-CE 一致的「该实例不可使用模组」提示，而不是直接跳下载页。
        if (type == CompResourceType.Mod && !IsLoaderCapable(_loader))
        {
            LoaderBlockedTitle = $"该实例不可使用{CompLocalization.TypeName(type)}";
            IsLoaderBlockedDialogVisible = true;
            return;
        }

        DownloadRequested?.Invoke(type);
    }

    /// <summary>提示卡里的「转到下载页面」：仍然跳转下载页，用户可自行安装加载器。</summary>
    [RelayCommand]
    private void GoDownloadPageFromBlocked()
    {
        IsLoaderBlockedDialogVisible = false;
        if (_resourceType is { } type)
        {
            DownloadRequested?.Invoke(type);
        }
    }

    /// <summary>提示卡里的「实例选择」：收起提示并引导到左侧版本列表。</summary>
    [RelayCommand]
    private void PickAnotherInstance()
    {
        IsLoaderBlockedDialogVisible = false;
        InstancePickRequested?.Invoke();
    }

    [RelayCommand]
    private void CloseLoaderBlockedDialog() => IsLoaderBlockedDialogVisible = false;

    /// <summary>实例是否具备加载模组的能力（原版 / 仅 OptiFine 都不算）。</summary>
    private static bool IsLoaderCapable(string loader) => loader.Trim().ToLowerInvariant() switch
    {
        "forge" or "cleanroom" or "neoforge" or "fabric" or "legacy fabric" or "quilt" or "liteloader" => true,
        _ => false
    };

    [RelayCommand]
    private async Task InstallFromFileAsync()
    {
        var picker = FilePicker;
        if (picker is null || _directory.Length == 0)
        {
            StatusMessage = "当前目录不可用，无法从文件安装。";
            return;
        }

        var picked = await picker(_directory).ConfigureAwait(true);
        if (picked is null)
        {
            return;
        }

        var source = Path.GetFullPath(picked);
        if (!File.Exists(source))
        {
            StatusMessage = "所选文件不存在，可能已被移动。";
            return;
        }

        var extension = Path.GetExtension(source);
        var allowed = _extensions
            .Select(item => item.StartsWith('.') ? item : $".{item}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!allowed.Contains(extension))
        {
            StatusMessage = $"文件类型不匹配：当前分区只接受 {string.Join(" / ", _extensions)}";
            return;
        }

        if (extension.Equals(".jar", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var archive = System.IO.Compression.ZipFile.OpenRead(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or InvalidDataException)
            {
                StatusMessage = $"文件校验失败（不是有效的压缩包）：{ex.Message}";
                return;
            }
        }

        var fileName = Path.GetFileName(source);
        var target = Path.Combine(_directory, fileName);
        if (File.Exists(target) || File.Exists(target + ".disabled"))
        {
            StatusMessage = $"已存在同名文件，未导入：{fileName}";
            return;
        }

        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            File.Copy(source, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"导入失败：{ex.Message}";
            _services.Logger.Error("从文件安装资源失败", ex);
            return;
        }

        StatusMessage = $"已导入：{fileName}";
        await LoadAsync();
    }

    [RelayCommand]
    private async Task ExportInfoAsync()
    {
        var picker = SaveInfoPicker;
        if (picker is null)
        {
            StatusMessage = "当前平台不支持选择保存位置。";
            return;
        }

        var target = await picker($"{SectionTitle}-{DateTime.Now:yyyyMMdd-HHmm}.csv").ConfigureAwait(true);
        if (target is null)
        {
            return;
        }

        if (!target.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            target += ".csv";
        }

        var lines = new List<string> { "名称,版本,来源,文件名,路径,大小,是否启用,可更新" };
        foreach (var item in Items)
        {
            lines.Add(string.Join(',', new[]
            {
                Csv(item.Name),
                Csv(item.VersionText),
                Csv(item.SourceText),
                Csv(System.IO.Path.GetFileName(item.Path)),
                Csv(item.Path),
                Csv(InstanceContentService.FormatSize(item.File.Size)),
                Csv(item.IsEnabled ? "是" : "否"),
                Csv(item.UpdateText.Length > 0 ? item.UpdateText : "否")
            }));
        }

        try
        {
            await File.WriteAllTextAsync(
                    target,
                    string.Join(Environment.NewLine, lines),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))
                .ConfigureAwait(true);
            StatusMessage = $"已导出 {Items.Count} 项到 {target}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"导出信息失败：{ex.Message}";
            _services.Logger.Error("导出资源列表信息失败", ex);
        }
    }

    [RelayCommand]
    private void ShowRelations()
    {
        var entries = _allItems
            .Where(item => !item.IsDirectory && item.Metadata.ModId.Length > 0)
            .Select(item => (item.File, item.Metadata))
            .ToList();
        var lines = ModRelationAnalyzer.Analyze(entries);
        Relations.Clear();
        foreach (var line in lines
                     .OrderByDescending(item => item.IsProblem)
                     .ThenBy(item => item.ModName, StringComparer.OrdinalIgnoreCase))
        {
            Relations.Add(line);
        }

        var problems = lines.Count(item => item.IsProblem);
        RelationsSummary = entries.Count == 0
            ? "没有可解析的模组元数据（仅支持 Fabric / Forge / NeoForge 模组）。"
            : problems == 0
                ? $"共 {lines.Count} 条依赖关系，未发现缺失或冲突。"
                : $"共 {lines.Count} 条依赖关系，其中 {problems} 条缺失前置或冲突。";
        IsRelationsDialogVisible = true;
    }

    [RelayCommand]
    private void CloseModRelations()
    {
        IsRelationsDialogVisible = false;
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (_directory.Length == 0)
        {
            return;
        }

        _services.System.OpenFolder(_directory);
    }

    [RelayCommand]
    private void OpenItem(LocalContentItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (item.IsDirectory)
        {
            _services.System.OpenFolder(item.Path);
        }
        else
        {
            // 文件用「打开所在文件夹并定位」，而不是按关联程序打开（jar 无法关联且会误触发）
            _services.System.RevealFile(item.Path);
        }
    }

    [RelayCommand]
    private async Task ToggleAsync(LocalContentItemViewModel? item)
    {
        if (item is null || item.IsDirectory)
        {
            return;
        }

        var (success, message) = InstanceContentService.ToggleEnabled(item.Path);
        StatusMessage = message;
        if (success)
        {
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(LocalContentItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var success = InstanceContentService.Delete(item.Path, _gameDirectory, _services.Logger);
        StatusMessage = success ? $"已删除：{item.Name}（可在回收站恢复）" : $"删除失败：{item.Name}";
        if (success)
        {
            await LoadAsync();
        }
    }

    private static string Csv(string value)
        => value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;

    /// <summary>
    /// 真实更新检测（带缓存）：计算 SHA-1 / CurseForge 指纹 → 未变动的文件直接复用 24h 内的本地缓存
    /// （不重复请求）→ 其余文件走 Modrinth 批量反查（已装版本 + 最新兼容版本）→ 未命中 Modrinth 的
    /// 文件走 CurseForge 指纹反查（含与当前版本兼容的最新文件）→ 识别到的项目批量取图标。
    /// 结果持久化到数据目录 cache/content-insight，重开页面秒显且省请求。
    /// </summary>
    private async Task RunUpdateCheckAsync(int generation)
    {
        var candidates = _allItems.Where(item => !item.IsDirectory).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        CancelUpdateCheck();
        var cts = new CancellationTokenSource();
        _updateCts = cts;
        var token = cts.Token;
        IsCheckingUpdates = true;
        UpdateCheckText = "正在比对本地缓存…";
        try
        {
            // 指纹落盘缓存：路径 + 大小 + 修改时间没变就不再读文件内容。
            // 洞察缓存 TTL 只有 24 小时，过期后原本要把整个 mods 目录完整重读两遍
            // （SHA-1 + murmur2 各一趟），几百 MB 的整合包进一次页面就是几百 MB 磁盘 IO。
            var hashCache = ModpackHashCache.Load(_services.Paths.CacheDirectory, _directory);
            var hashCacheUpdates = new Dictionary<string, (long, long, string, uint)>(StringComparer.OrdinalIgnoreCase);
            var hashed = await Task.Run(async () =>
            {
                var list = new List<(LocalContentItemViewModel Item, ModpackFileHashes Hash)>();
                foreach (var item in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var key = ModpackHashCache.MakeKey(_directory, item.Path);
                        if (hashCache.TryGetValue(key, out var cachedHash))
                        {
                            var info = new FileInfo(item.Path);
                            if (info.Exists
                                && info.Length == item.File.Size
                                && info.LastWriteTimeUtc.Ticks == item.File.Modified.ToUniversalTime().Ticks)
                            {
                                list.Add((item, new ModpackFileHashes(cachedHash.Sha1, "", cachedHash.Murmur2, item.File.Size)));
                                hashCacheUpdates[key] = (item.File.Size, info.LastWriteTimeUtc.Ticks, cachedHash.Sha1, cachedHash.Murmur2);
                                continue;
                            }
                        }

                        // 列表刷新只需 SHA-1 + 指纹（不导出整合包，SHA-512 是白算的额外一趟读盘）
                        var hash = await ModpackHash.ComputeLookupAsync(item.Path, token).ConfigureAwait(false);
                        list.Add((item, hash));
                        hashCacheUpdates[key] = (hash.Size, item.File.Modified.ToUniversalTime().Ticks, hash.Sha1, hash.Murmur2);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 单个不可读文件跳过，不影响其余项
                    }
                }

                return list;
            }, token).ConfigureAwait(true);

            if (hashCacheUpdates.Count > 0)
            {
                // 落盘放到后台：几百条 JSON 序列化不应占着 UI 线程
                var cacheDir = _services.Paths.CacheDirectory;
                var dir = _directory;
                var payload = hashCacheUpdates;
                _ = Task.Run(() => ModpackHashCache.Save(cacheDir, dir, payload));
            }
            token.ThrowIfCancellationRequested();
            if (generation != _loadGeneration)
            {
                return;
            }

            // ① 缓存复用：路径/大小/修改时间/SHA-1 一致且 24h 内检查过的文件，直接回填结果。
            // 先按路径建索引再匹配：foreach 内 FirstOrDefault 线性扫描是 O(n²)
            // （500 mod × 500 条 = 25 万次 4 字段比对）。
            var cacheKey = ContentInsightCache.MakeKey(_directory, _resourceType?.ToString() ?? "local");
            var loadedSnapshot = ContentInsightCache.Load(_services.Paths.CacheDirectory, cacheKey);
            // 旧格式缓存（没有版本号/发布时刻字段）无法做语义判定，直接当作无缓存重查一次，
            // 否则「6.2.3 → 5.6.3」这类假更新会从旧缓存里继续显示出来。
            var cachedSnapshot = ContentInsightCache.IsCurrentSchema(loadedSnapshot)
                ? loadedSnapshot
                : new ContentInsightSnapshot();
            var cachedByPath = cachedSnapshot.Entries
                .GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var working = new Dictionary<string, LookupWorking>(StringComparer.OrdinalIgnoreCase);
            var reusedCount = 0;
            foreach (var (item, hash) in hashed)
            {
                // 未变动的文件一律复用缓存（含未识别到社区的「本地」条目）：
                // 只要文件指纹一致，就说明不是新加/改动的资源，没必要再发一次反查请求。
                // 需要强制重查时走「重新检测」（清缓存）或等 TTL 过期。
                // 只认文件指纹，不再看 24 小时 TTL：文件一个字节都没变时，
                // 社区项目与最新版本不可能因此改变，再发一轮请求纯属浪费内存与带宽
                // （TTL 到期时几百个模组同时进入 pending，Modrinth/CurseForge 的
                // 全部响应同时压在 LOH 上，正是进模组页内存飙高的元凶）。
                // 需要主动刷新时走「重新检测」按钮，与 PCL-CE / HMCL 的按需刷新一致。
                var cached = cachedByPath.TryGetValue(item.Path, out var samePath)
                             && ContentInsightCache.MatchesFile(samePath, item.Path, item.File.Size, item.File.Modified.Ticks, hash.Sha1)
                    ? samePath
                    : null;
                if (cached is null)
                {
                    continue;
                }

                reusedCount++;
                var state = FromEntry(cached);
                working[hash.Sha1] = state;
                ApplyLookup(item, state, cached.LatestVersionId.Length > 0 && cached.LatestVersionId != cached.InstalledVersionId);
            }

            // ② 网络检测（参考 PCL-CE 的双源并行）：Modrinth 与 CurseForge 同时查全部待检文件，
            //    任一来源失败不影响另一个；两边都命中的以 Modrinth 为准（更新定向更准），
            //    CurseForge 命中用于补来源/图标，并作为 Modrinth 缺图标时的兜底
            var pending = hashed.Where(entry => !working.ContainsKey(entry.Hash.Sha1)).ToList();
            Dictionary<string, CurseForgeFingerprintInfo>? cfBySha1ForIcons = null;
            if (pending.Count > 0)
            {
                UpdateCheckText = "正在通过 Modrinth 与 CurseForge 并行校验…";
                var modrinth = new ModrinthClient(_services.CompRequester);
                var curseForge = new CurseForgeClient(_services.CompRequester, _services.Logger);
                var sha1s = pending.Select(entry => entry.Hash.Sha1).ToList();
                var murmur2s = pending.Select(entry => entry.Hash.Murmur2).Distinct().ToList();

                var modrinthTask = Task.Run<(IReadOnlyDictionary<string, ModrinthHashMatch>? Installed, IReadOnlyDictionary<string, ModrinthLatestFile>? Latest)>(
                    async () =>
                    {
                        try
                        {
                            var installedTask = modrinth.LookupBySha1Async(sha1s, token);
                            var latestTask = modrinth.LookupLatestBySha1Async(sha1s, _gameVersion, UpdateLoaders(), token);
                            await Task.WhenAll(installedTask, latestTask).ConfigureAwait(false);
                            return (Installed: await installedTask.ConfigureAwait(false), Latest: await latestTask.ConfigureAwait(false));
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _services.Logger.Warn($"Modrinth 反查失败（该来源本轮跳过，由 CurseForge 补齐）：{ex.Message}");
                            return (Installed: null, Latest: null);
                        }
                    },
                    token);

                var curseForgeTask = Task.Run(
                    async () =>
                    {
                        try
                        {
                            return await curseForge
                                .LookupFingerprintInfosAsync(murmur2s, _gameVersion, token)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _services.Logger.Warn($"CurseForge 指纹反查失败（该来源本轮跳过，由 Modrinth 补齐）：{ex.Message}");
                            return null;
                        }
                    },
                    token);
                await Task.WhenAll(modrinthTask, curseForgeTask).ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
                if (generation != _loadGeneration)
                {
                    return;
                }

                var modrinthResult = modrinthTask.Result;
                var installed = modrinthResult.Installed;
                var latest = modrinthResult.Latest;
                // CurseForge 反查结果按 SHA-1 对齐（与 PCL-CE 的 group by hash 同款）：
                // fingerprints 响应的 exactMatches[].id 实测是 projectId 而非指纹，
                // 不能用 murmur2 对齐；BuildFile 已把命中的 sha1 写进 File.Hash
                var cfInfos = curseForgeTask.Result;
                var cfBySha1 = cfInfos is null
                    ? new Dictionary<string, CurseForgeFingerprintInfo>(StringComparer.OrdinalIgnoreCase)
                    : cfInfos
                        .Where(info => !string.IsNullOrEmpty(info.File.Hash))
                        .GroupBy(info => info.File.Hash!, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
                _services.Logger.Info($"[本地资源] 双源匹配完成：Modrinth 命中 {(installed?.Count ?? 0)}，CurseForge 命中 {(cfInfos?.Count ?? 0)} / 待检 {pending.Count}");
                // 图标兜底字典：Modrinth 命中但无图标的文件，用同文件的 CurseForge 记录补图标
                cfBySha1ForIcons = cfInfos is null
                    ? null
                    : cfInfos
                        .Where(info => !string.IsNullOrEmpty(info.File.Hash))
                        .GroupBy(info => info.File.Hash!, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var (item, hash) in pending)
                {
                    if (installed is not null && installed.TryGetValue(hash.Sha1, out var match))
                    {
                        var state = new LookupWorking
                        {
                            Source = "Modrinth",
                            ProjectId = match.ProjectId,
                            InstalledVersionId = match.VersionId,
                            InstalledVersionName = match.VersionNumber,
                            InstalledPublished = match.DatePublished
                        };
                        var updateAvailable = false;
                        if (latest is not null && latest.TryGetValue(hash.Sha1, out var newest))
                        {
                            // 关键：先把「最新」记下来，再由 DecideUpdate 用版本号语义判定是否真的更新。
                            // 之前只看 Id 不同 + 日期更新，于是
                            // ① 已装 6.2.3 会被提示更新到 5.6.3（接口按 loaders 过滤后返回了另一个
                            //    加载器侧更旧的版本，但它的发布日期更晚）；
                            // ② 已装 3.8.0 会被提示更新到 3.8.0+forge（SemVer 构建元数据，同一版本）。
                            state.LatestVersionId = newest.VersionId;
                            state.LatestVersionName = newest.VersionNumber.Length > 0
                                ? newest.VersionNumber
                                : Path.GetFileNameWithoutExtension(newest.FileName);
                            state.LatestFileName = newest.FileName;
                            state.LatestDownloadUrl = newest.DownloadUrl;
                            state.LatestSha1 = newest.Sha1;
                            state.LatestPublished = newest.DatePublished;
                            updateAvailable = DecideUpdate(
                                installedVersionName: match.VersionNumber,
                                installedVersionId: match.VersionId,
                                installedPublished: match.DatePublished,
                                candidateVersionName: newest.VersionNumber,
                                candidateVersionId: newest.VersionId,
                                candidatePublished: newest.DatePublished,
                                out var rejectReason);
                            if (!updateAvailable && rejectReason.Length > 0)
                            {
                                _services.Logger.Info($"[更新检测] {item.FileName} 不计为可更新：{rejectReason}");
                            }
                        }

                        working[hash.Sha1] = state;
                        ApplyLookup(item, state, updateAvailable);
                    }
                    else if (cfBySha1.TryGetValue(hash.Sha1, out var info))
                    {
                        var state = new LookupWorking
                        {
                            Source = "CurseForge",
                            ProjectId = info.ProjectId.ToString(),
                            InstalledVersionId = info.File.Id,
                            InstalledVersionName = InstalledVersionNameOf(info.File),
                            InstalledPublished = info.File.ReleaseDate,
                            FromCf = true
                        };
                        var updateAvailable = false;
                        if (info.LatestCompatible is { } newest)
                        {
                            // CurseForge 的 CompFile.Version 在 BuildFile 里是空的（CF 没有独立版本号字段），
                            // 只能用文件名里的版本段做语义比较；解析不出来时回退发布日期。
                            var installedName = InstalledVersionNameOf(info.File);
                            var candidateName = InstalledVersionNameOf(newest);
                            updateAvailable = DecideUpdate(
                                installedVersionName: installedName,
                                installedVersionId: info.File.Id,
                                installedPublished: info.File.ReleaseDate,
                                candidateVersionName: candidateName,
                                candidateVersionId: newest.Id,
                                candidatePublished: newest.ReleaseDate,
                                out var rejectReason);
                            if (!updateAvailable && rejectReason.Length > 0)
                            {
                                _services.Logger.Info($"[更新检测] {item.FileName} 不计为可更新：{rejectReason}");
                            }

                            if (updateAvailable)
                            {
                                state.LatestVersionId = newest.Id;
                                state.LatestVersionName = newest.DisplayName.Length > 0
                                    ? newest.DisplayName
                                    : Path.GetFileNameWithoutExtension(newest.FileName);
                                state.LatestPublished = newest.ReleaseDate;
                                state.LatestFileName = newest.FileName;
                                state.LatestDownloadUrl = newest.DownloadUrls.FirstOrDefault() ?? "";
                                state.LatestSha1 = newest.Hash ?? "";
                            }
                        }

                        working[hash.Sha1] = state;
                        ApplyLookup(item, state, updateAvailable);
                    }
                }
            }

            // ③ 图标：识别到的项目批量取图标 URL（交给 HyclImage 的磁盘缓存加载）。
            //    缓存复用的条目若缺图标（旧版本缓存/图标阶段曾失败）也补一次——图标接口很轻
            var missingIconCount = working.Values.Count(state => state.IconUrl.Length == 0 && state.ProjectId.Length > 0);
            if (missingIconCount > 0)
            {
                try
                {
                    UpdateCheckText = "正在获取资源图标…";
                    var modrinthIds = working.Values
                        .Where(state => !state.FromCf && state.ProjectId.Length > 0)
                        .Select(state => state.ProjectId)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var modrinthIcons = modrinthIds.Count > 0
                        ? await new ModrinthClient(_services.CompRequester).GetProjectIconUrlsAsync(modrinthIds, token).ConfigureAwait(true)
                        : new Dictionary<string, string>();
                    var cfIds = working.Values
                        .Where(state => state.FromCf && long.TryParse(state.ProjectId, out var id) && id > 0)
                        .Select(state => long.Parse(state.ProjectId))
                        .Distinct()
                        .ToList();
                    var cfIcons = cfIds.Count > 0
                        ? await new CurseForgeClient(_services.CompRequester, _services.Logger).GetModIconUrlsAsync(cfIds, token).ConfigureAwait(true)
                        : new Dictionary<long, string>();
                    foreach (var (item, hash) in hashed)
                    {
                        if (!working.TryGetValue(hash.Sha1, out var state) || state.IconUrl.Length > 0)
                        {
                            continue;
                        }

                        var icon = state.FromCf
                            ? (long.TryParse(state.ProjectId, out var id) && cfIcons.TryGetValue(id, out var cfIcon) ? cfIcon : "")
                            : (modrinthIcons.TryGetValue(state.ProjectId, out var mrIcon) ? mrIcon : "");
                        // Modrinth 命中但没有图标的文件：用同文件的 CurseForge 记录兜底
                        if (icon.Length == 0
                            && !state.FromCf
                            && cfBySha1ForIcons is not null
                            && cfBySha1ForIcons.TryGetValue(hash.Sha1, out var cfInfo)
                            && cfIcons.TryGetValue(cfInfo.ProjectId, out var fallbackIcon))
                        {
                            icon = fallbackIcon;
                        }

                        if (icon.Length > 0)
                        {
                            state.IconUrl = icon;
                            item.IconUrl = icon;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 图标缺失只影响观感，不提示错误
                    _services.Logger.Warn($"获取资源图标失败（忽略）：{ex.Message}");
                }
            }

            // ④ 缓存落盘：全部文件（含缓存复用与图标回填后）都刷新检查时间，
            //    图标补齐的结果也一并持久化，下次打开直接秒显
            var entries = new List<ContentInsightEntry>(hashed.Count);
            foreach (var (item, hash) in hashed)
            {
                var state = working.TryGetValue(hash.Sha1, out var value)
                    ? value
                    : new LookupWorking();
                entries.Add(new ContentInsightEntry
                {
                    Path = item.Path,
                    Size = item.File.Size,
                    MTimeTicks = item.File.Modified.Ticks,
                    Sha1 = hash.Sha1,
                    Source = state.Source,
                    ProjectId = state.ProjectId,
                    IconUrl = state.IconUrl,
                    InstalledVersionId = state.InstalledVersionId,
                    InstalledVersionName = state.InstalledVersionName,
                    InstalledPublishedTicks = state.InstalledPublished?.UtcTicks ?? 0,
                    LatestVersionId = state.LatestVersionId,
                    LatestVersionName = state.LatestVersionName,
                    LatestPublishedTicks = state.LatestPublished?.UtcTicks ?? 0,
                    LatestFileName = state.LatestFileName,
                    LatestDownloadUrl = state.LatestDownloadUrl,
                    LatestSha1 = state.LatestSha1,
                    IsFromCurseForge = state.FromCf,
                    CheckedAtTicks = DateTime.UtcNow.Ticks
                });
                item.Insight = entries[^1];
            }

            ContentInsightCache.Save(
                _services.Paths.CacheDirectory,
                cacheKey,
                new ContentInsightSnapshot
                {
                    // 签名来自本轮的扫描结果：下次打开只要文件集没变，就能直接命中缓存、不联网
                    Signature = ContentInsightCache.ComputeSignature(
                        hashed.Select(entry => (entry.Item.Path, entry.Item.File.Size, entry.Item.File.Modified.Ticks))),
                    Entries = entries,
                    SavedAtTicks = DateTime.UtcNow.Ticks
                });

            if (generation != _loadGeneration)
            {
                return;
            }

            var updatable = _allItems.Count(item => item.IsUpdateAvailable);
            OnPropertyChanged(nameof(UpdatableCountText));
            OnPropertyChanged(nameof(UpdatableCount));
            OnPropertyChanged(nameof(HasUpdatable));
            ApplyFilter();

            var networkCount = hashed.Count - reusedCount;
            UpdateCheckText = $"已校验 {hashed.Count} 个文件，{updatable} 个可更新"
                              + (reusedCount > 0 && networkCount == 0 ? "（缓存复用，无需请求）" : "")
                              + (updatable == 0 && networkCount > 0 ? "（未识别的本地资源不参与更新判断）" : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 切换分区/刷新导致的取消：不提示错误
        }
        catch (Exception ex)
        {
            UpdateCheckText = $"更新检测失败：{ex.Message}";
            _services.Logger.Warn($"本地资源更新检测失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_updateCts, cts))
            {
                _updateCts = null;
                IsCheckingUpdates = false;
            }

            cts.Dispose();
            // 指纹反查/图标响应的大缓冲都在 LOH：检测结束后延迟全收集
            GcReclaimer.RequestSettle($"{SectionTitle}更新检测", _services.Logger);
        }
    }

    /// <summary>
    /// 判断「候选版本」是否真的比「已装版本」新。判据优先级：
    /// <list type="number">
    /// <item>版本号语义比较（<see cref="ModVersionComparer"/>）：能比较就以它为准——
    /// 这一条同时挡住「6.2.3 → 5.6.3 降级」和「3.8.0 → 3.8.0+forge 假更新」。</item>
    /// <item>版本号解析不出来时，才回退「版本 Id 不同 + 发布日期更晚」。</item>
    /// </list>
    /// </summary>
    private static bool DecideUpdate(
        string installedVersionName,
        string installedVersionId,
        DateTimeOffset? installedPublished,
        string candidateVersionName,
        string candidateVersionId,
        DateTimeOffset? candidatePublished,
        out string rejectReason)
    {
        rejectReason = "";

        // 同一个版本 Id：无论如何都没有更新
        if (candidateVersionId.Length > 0
            && candidateVersionId.Equals(installedVersionId, StringComparison.OrdinalIgnoreCase))
        {
            rejectReason = $"版本相同（{candidateVersionId}）";
            return false;
        }

        // ① 版本号语义比较
        if (ModVersionComparer.Compare(candidateVersionName, installedVersionName) is { } comparison)
        {
            if (comparison <= 0)
            {
                rejectReason = comparison == 0
                    ? $"版本号等价（{installedVersionName} ≡ {candidateVersionName}）"
                    : $"候选版本更旧（已装 {installedVersionName}，候选 {candidateVersionName}）";
                return false;
            }

            return true;
        }

        // ② 版本号不可比较（"latest"、纯日期串等）：按发布日期兜底，且必须真的更晚
        if (installedPublished is { } older && candidatePublished is { } newer && newer > older)
        {
            return true;
        }

        rejectReason = "版本号无法比较且发布日期不晚于已装版本";
        return false;
    }

    /// <summary>
    /// 从 CurseForge 文件里取版本段用于语义比较：CF 的 <see cref="CompFile.Version"/> 为空，
    /// 文件名形如 <c>IMBlocker-6.2.3-forge.jar</c>，取「第一段像版本号的部分」。
    /// 取不到时返回空串，让判定回退到发布日期。
    /// </summary>
    private static string InstalledVersionNameOf(CompFile file)
    {
        if (file.Version.Length > 0)
        {
            return file.Version;
        }

        var stem = Path.GetFileNameWithoutExtension(file.FileName);
        if (stem.Length == 0)
        {
            return "";
        }

        // 优先「字母 + 数字」分段里第一段符合 x.y(.z) 形态的片段
        foreach (var token in stem.Split(['-', '_', '+', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (char.IsDigit(token[0]) && token.Contains('.') && ModVersionComparer.Compare(token, "0") is not null)
            {
                return token;
            }
        }

        return "";
    }

    private sealed class LookupWorking
    {
        public string Source { get; set; } = "本地";
        public string ProjectId { get; set; } = "";
        public string IconUrl { get; set; } = "";
        public string InstalledVersionId { get; set; } = "";
        public string InstalledVersionName { get; set; } = "";
        public DateTimeOffset? InstalledPublished { get; set; }
        public string LatestVersionId { get; set; } = "";
        public string LatestVersionName { get; set; } = "";
        public DateTimeOffset? LatestPublished { get; set; }
        public string LatestFileName { get; set; } = "";
        public string LatestDownloadUrl { get; set; } = "";
        public string LatestSha1 { get; set; } = "";
        public bool FromCf { get; set; }
    }

    private static LookupWorking FromEntry(ContentInsightEntry entry) => new()
    {
        Source = entry.Source,
        ProjectId = entry.ProjectId,
        IconUrl = entry.IconUrl,
        InstalledVersionId = entry.InstalledVersionId,
        InstalledVersionName = entry.InstalledVersionName,
        InstalledPublished = entry.InstalledPublishedTicks > 0
            ? new DateTimeOffset(entry.InstalledPublishedTicks, TimeSpan.Zero)
            : null,
        LatestVersionId = entry.LatestVersionId,
        LatestVersionName = entry.LatestVersionName,
        LatestPublished = entry.LatestPublishedTicks > 0
            ? new DateTimeOffset(entry.LatestPublishedTicks, TimeSpan.Zero)
            : null,
        LatestFileName = entry.LatestFileName,
        LatestDownloadUrl = entry.LatestDownloadUrl,
        LatestSha1 = entry.LatestSha1,
        FromCf = entry.IsFromCurseForge
    };

    private static ContentInsightEntry ToEntry(LocalContentItemViewModel item, ModpackFileHashes hash, LookupWorking state)
        => new()
        {
            Path = item.Path,
            Size = item.File.Size,
            MTimeTicks = item.File.Modified.Ticks,
            Sha1 = hash.Sha1,
            Source = state.Source,
            ProjectId = state.ProjectId,
            IconUrl = state.IconUrl,
            InstalledVersionId = state.InstalledVersionId,
            InstalledVersionName = state.InstalledVersionName,
            InstalledPublishedTicks = state.InstalledPublished?.UtcTicks ?? 0,
            LatestVersionId = state.LatestVersionId,
            LatestVersionName = state.LatestVersionName,
            LatestPublishedTicks = state.LatestPublished?.UtcTicks ?? 0,
            LatestFileName = state.LatestFileName,
            LatestDownloadUrl = state.LatestDownloadUrl,
            LatestSha1 = state.LatestSha1,
            IsFromCurseForge = state.FromCf,
            CheckedAtTicks = DateTime.UtcNow.Ticks
        };

    private static void ApplyLookup(LocalContentItemViewModel item, LookupWorking state, bool updateAvailable)
    {
        item.SourceText = state.Source;
        if (state.IconUrl.Length > 0)
        {
            item.IconUrl = state.IconUrl;
        }

        item.IsUpdateAvailable = updateAvailable;
        item.LatestVersion = updateAvailable ? state.LatestVersionName : "";
    }

    /// <summary>
    /// 一键更新全部可更新资源：按缓存里记录的最新兼容版本逐个下载替换（复用全局下载线程数/
    /// 断点续传），旧文件名不同（版本号变化）时把旧文件移入回收站。单个失败不阻断其余更新。
    /// </summary>
    [RelayCommand]
    private async Task UpdateAllAsync()
    {
        if (IsUpdating || IsCheckingUpdates)
        {
            return;
        }

        var targets = _allItems.Where(item => item.IsUpdateAvailable && item.IsEnabled && item.Insight is not null).ToList();
        if (targets.Count == 0)
        {
            StatusMessage = "没有可更新的资源";
            return;
        }

        IsUpdating = true;
        var gameDirectory = _gameDirectory.Length > 0 ? _gameDirectory : _services.Config.EffectiveGameDirectory;
        var updated = 0;
        var failed = 0;
        try
        {
            foreach (var item in targets)
            {
                var entry = item.Insight!;
                var latestFile = new CompFile
                {
                    ProjectId = entry.ProjectId,
                    Id = entry.LatestVersionId,
                    DisplayName = entry.LatestVersionName,
                    FileName = entry.LatestFileName,
                    Version = entry.LatestVersionName,
                    Hash = entry.LatestSha1.Length > 0 ? entry.LatestSha1 : null,
                    Size = 0,
                    DownloadUrls = entry.LatestDownloadUrl.Length > 0 ? [entry.LatestDownloadUrl] : [],
                    Type = _resourceType ?? CompResourceType.Mod,
                    FromCurseForge = entry.IsFromCurseForge
                };
                StatusMessage = $"正在更新 {item.Name} → {entry.LatestVersionName}…";
                try
                {
                    await _services.CompInstall
                        .InstallFileToDirectoryAsync(latestFile, _directory, null, CancellationToken.None)
                        .ConfigureAwait(true);
                    // 新版本文件名与旧文件不同（版本号变化）时，删除旧文件避免同 mod 双份共存
                    if (!Path.GetFileName(item.Path).Equals(latestFile.FileName, StringComparison.OrdinalIgnoreCase))
                    {
                        Services.RecycleBin.DeleteFile(item.Path, gameDirectory, item.FileName, _services.Logger);
                    }

                    updated++;
                }
                catch (Exception ex)
                {
                    failed++;
                    _services.Logger.Warn($"更新 {item.Name} 失败：{ex.Message}");
                    StatusMessage = $"更新 {item.Name} 失败：{ex.Message}";
                }
            }
        }
        finally
        {
            IsUpdating = false;
            StatusMessage = $"批量更新完成：成功 {updated} 个" + (failed > 0 ? $"，失败 {failed} 个" : "");
            await LoadAsync().ConfigureAwait(true);
        }
    }

    private IReadOnlyList<string>? UpdateLoaders()
    {
        if (_resourceType != CompResourceType.Mod)
        {
            return null;
        }

        return _loader switch
        {
            "Forge" or "Cleanroom" => ["forge"],
            "NeoForge" => ["neoforge"],
            "Fabric" or "Legacy Fabric" => ["fabric"],
            "Quilt" => ["quilt"],
            "LiteLoader" => ["liteloader"],
            _ => null
        };
    }

    private void CancelUpdateCheck()
    {
        var current = _updateCts;
        _updateCts = null;
        if (current is null)
        {
            return;
        }

        try
        {
            current.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已在其它路径释放
        }
    }
}

/// <summary>导出内容列表的一行：标题、补充信息与勾选状态（扁平树，用缩进表示层级）。</summary>
public sealed partial class ExportTreeItemViewModel : ObservableObject
{
    public ExportTreeItemViewModel(
        string title,
        string? detail = null,
        bool isChild = false,
        bool isChecked = true,
        bool isEnabled = true,
        string? packName = null,
        IReadOnlyList<ExportTreeItemViewModel>? children = null)
    {
        Title = title;
        Detail = detail;
        IsChild = isChild;
        _isChecked = isChecked;
        _isEnabled = isEnabled;
        PackName = packName;
        Children = children ?? [];
    }

    public string Title { get; }

    public string? Detail { get; }

    public bool HasDetail => !string.IsNullOrEmpty(Detail);

    public bool IsChild { get; }

    /// <summary>资源包条目对应的顶层文件名/文件夹名；其它行为 null。</summary>
    public string? PackName { get; }

    public IReadOnlyList<ExportTreeItemViewModel> Children { get; }

    [ObservableProperty]
    private bool _isChecked;

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsCheckedChanged(bool value)
    {
        // 分组（模组 / 资源包）勾选时联动子项：勾选状态与可编辑状态一起同步
        foreach (var child in Children)
        {
            child.IsEnabled = value;
            child.IsChecked = value;
        }
    }
}

/// <summary>
/// 导出实例为整合包：选择格式与内容 → 选择保存位置 → 在线反查 → 打包并校验。
/// 清单里能按项目 ID 还原的内容写入 files[]，其余内容原样进入 overrides。
/// </summary>
public sealed partial class InstanceExportViewModel : ObservableObject
{
    private readonly LauncherServices _services;
    private readonly Action<string> _notify;
    private readonly List<ExportTreeItemViewModel> _resourcePackItems = [];
    private MinecraftInstance? _instance;
    private string _contentRoot = "";
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _previewCts;
    private ExportTreeItemViewModel? _modsGroup;
    private ExportTreeItemViewModel? _resourcePacksGroup;
    private ExportTreeItemViewModel? _packDataItem;
    private ExportTreeItemViewModel? _modConfigItem;
    private ExportTreeItemViewModel? _mapsItem;
    private ExportTreeItemViewModel? _jeiItem;
    private ExportTreeItemViewModel? _patchouliItem;
    private ExportTreeItemViewModel? _shaderGroup;
    private ExportTreeItemViewModel? _dataPackGroup;
    private ExportTreeItemViewModel? _savesGroup;
    private ExportTreeItemViewModel? _screenshotsGroup;
    private ExportTreeItemViewModel? _schematicsGroup;
    private ExportTreeItemViewModel? _serversGroup;

    public InstanceExportViewModel(LauncherServices services, Action<string> notify)
    {
        _services = services;
        _notify = notify;
    }

    /// <summary>由 UI 层注入的保存文件选择器（取消返回 null）。</summary>
    public Func<string?, Task<string?>>? SaveFilePicker { get; set; }

    public IReadOnlyList<string> FormatOptions { get; } =
    [
        "Modrinth（.mrpack）",
        "CurseForge（manifest.json）",
        "MultiMC / Prism（.zip）"
    ];

    [ObservableProperty]
    private string _selectedFormatOption = "MultiMC / Prism（.zip）";

    [ObservableProperty]
    private string _exportName = "";

    [ObservableProperty]
    private string _exportVersion = "1.0.0";

    /// <summary>游戏本体一行显示的版本与加载器信息，例如「正式版 1.21.6, NeoForge 26.0.1」。</summary>
    [ObservableProperty]
    private string _gameBodyText = "";

    /// <summary>「导出内容列表」的扁平化勾选树。</summary>
    public System.Collections.ObjectModel.ObservableCollection<ExportTreeItemViewModel> ExportTree { get; } = new();

    [ObservableProperty]
    private bool _isExporting;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _progressText = "";

    [ObservableProperty]
    private string _statusMessage = "";

    private ModpackExportFormat Format => SelectedFormatOption switch
    {
        "CurseForge（manifest.json）" => ModpackExportFormat.CurseForge,
        "MultiMC / Prism（.zip）" => ModpackExportFormat.MultiMc,
        _ => ModpackExportFormat.Modrinth
    };

    public string SuggestedFileName
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(ExportName) ? "instance" : ExportName.Trim();
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(invalid, '-');
            }

            name = name.Trim().TrimEnd('.');
            if (name.Length == 0)
            {
                name = "instance";
            }

            return $"{name}.{(Format == ModpackExportFormat.Modrinth ? "mrpack" : "zip")}";
        }
    }

    /// <summary>导出文件名清洗：剔除非 ASCII 字符，空白折叠成连字符；全部被剔除时返回空串（由调用方回退）。</summary>
    private static string SanitizeExportName(string raw)
    {
        var builder = new System.Text.StringBuilder();
        var pendingSpace = false;
        foreach (var c in raw)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (c <= 127 && !Path.GetInvalidFileNameChars().Contains(c))
            {
                if (pendingSpace && builder.Length > 0 && builder[^1] != '-')
                {
                    builder.Append('-');
                }

                pendingSpace = false;
                builder.Append(c);
            }
            else
            {
                pendingSpace = false;
            }
        }

        return builder.ToString().Trim('-');
    }

    public void Configure(MinecraftInstance? instance, string contentRoot)
    {
        _instance = instance;
        _contentRoot = contentRoot;
        // 导出文件名默认不带中文：其它启动器/系统对非 ASCII 文件名处理参差（HMCL 传输、
        // 网盘解压等都可能出乱码），非 ASCII 字符直接剔除，保留 ASCII 字母数字与常用符号
        ExportName = instance is null ? "" : SanitizeExportName(instance.Id) is { Length: > 0 } ascii
            ? ascii
            : SanitizeExportName($"modpack-{instance.GameVersion}") is { Length: > 0 } fallback
                ? fallback
                : "modpack";
        StatusMessage = "";
        Progress = 0;
        ProgressText = "";
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        BuildExportTree(null);
        if (instance is not null)
        {
            _ = RefreshPreviewAsync();
        }
    }

    partial void OnSelectedFormatOptionChanged(string value)
        => OnPropertyChanged(nameof(SuggestedFileName));

    partial void OnExportNameChanged(string value)
        => OnPropertyChanged(nameof(SuggestedFileName));

    [RelayCommand]
    private void CancelExport() => _exportCts?.Cancel();

    private async Task RefreshPreviewAsync()
    {
        var instance = _instance;
        if (instance is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        try
        {
            var preview = await _services.ModpackExport
                .PreviewAsync(instance, _contentRoot, cts.Token)
                .ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(_instance, instance))
            {
                return;
            }

            GameBodyText = preview.GameTitle;
            BuildExportTree(preview);
        }
        catch (OperationCanceledException)
        {
            // 切换到其它实例/分区：保留已有内容
        }
        catch (Exception ex)
        {
            _services.Logger.Warn($"读取导出预览失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
            {
                _previewCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>构建「导出内容列表」：游戏本体 / 模组（含个人数据子项）/ 资源包（按文件）/ 其它分区。</summary>
    private void BuildExportTree(ModpackExportPreview? preview)
    {
        ExportTree.Clear();
        _resourcePackItems.Clear();
        _modsGroup = null;
        _resourcePacksGroup = null;

        if (_instance is null)
        {
            GameBodyText = "";
            return;
        }

        var gameTitle = preview?.GameTitle ?? GameBodyText;
        if (string.IsNullOrWhiteSpace(gameTitle))
        {
            gameTitle = _instance.Description;
        }

        // 游戏本体由清单声明，导出时不可去掉，因此勾选框固定勾选且不可编辑
        ExportTree.Add(new ExportTreeItemViewModel(
            "游戏本体",
            gameTitle,
            isChecked: true,
            isEnabled: false));

        var packDataItem = new ExportTreeItemViewModel(
            "整合包重要数据", "脚本、KubeJS、默认配置、数据包", isChild: true);
        var modConfigItem = new ExportTreeItemViewModel(
            "模组设置", "config 与 options.txt", isChild: true);
        var mapsItem = new ExportTreeItemViewModel(
            "已绘制的地图", "Xaero / JourneyMap / MapWriter", isChild: true);
        var jeiItem = new ExportTreeItemViewModel(
            "JEI 个人信息", "config/jei", isChild: true);
        var patchouliItem = new ExportTreeItemViewModel(
            "帕秋莉手册个人信息", "patchouli_books", isChild: true);
        _packDataItem = packDataItem;
        _modConfigItem = modConfigItem;
        _mapsItem = mapsItem;
        _jeiItem = jeiItem;
        _patchouliItem = patchouliItem;

        var modsGroup = new ExportTreeItemViewModel(
            "模组",
            preview is null ? "本实例的全部模组" : $"{preview.ModCount} 个文件",
            children:
            [
                packDataItem,
                modConfigItem,
                mapsItem,
                jeiItem,
                patchouliItem
            ]);
        _modsGroup = modsGroup;
        ExportTree.Add(modsGroup);
        foreach (var child in modsGroup.Children)
        {
            ExportTree.Add(child);
        }

        var packChildren = new List<ExportTreeItemViewModel>();
        if (preview is not null)
        {
            foreach (var pack in preview.ResourcePacks)
            {
                var detail = pack.IsDirectory ? $"文件夹 · {pack.FileCount} 个文件" : "资源包文件";
                var item = new ExportTreeItemViewModel(
                    pack.Name, detail, isChild: true, packName: pack.Name);
                packChildren.Add(item);
                _resourcePackItems.Add(item);
            }
        }

        var resourcePacksGroup = new ExportTreeItemViewModel(
            "资源包",
            packChildren.Count == 0 ? "没有资源包" : $"{packChildren.Count} 项",
            isEnabled: packChildren.Count > 0,
            children: packChildren);
        _resourcePacksGroup = resourcePacksGroup;
        ExportTree.Add(resourcePacksGroup);
        foreach (var child in packChildren)
        {
            ExportTree.Add(child);
        }

        _shaderGroup = AddSimpleGroup("光影包", "shaderpacks", isChecked: true);
        _dataPackGroup = AddSimpleGroup("数据包", "存档内的 datapacks", isChecked: true);
        _savesGroup = AddSimpleGroup("存档", "saves 下的全部世界", isChecked: false);
        _screenshotsGroup = AddSimpleGroup("截图", "screenshots", isChecked: false);
        _schematicsGroup = AddSimpleGroup("投影原理图", "schematics", isChecked: false);
        _serversGroup = AddSimpleGroup("服务器列表", "servers.dat", isChecked: false);
    }

    private ExportTreeItemViewModel AddSimpleGroup(string title, string detail, bool isChecked)
    {
        var item = new ExportTreeItemViewModel(title, detail, isChecked: isChecked);
        ExportTree.Add(item);
        return item;
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (_instance is null || IsExporting)
        {
            return;
        }

        var name = ExportName.Trim();
        if (name.Length == 0)
        {
            StatusMessage = "请填写整合包名称。";
            _notify(StatusMessage);
            return;
        }

        if (InstanceNameValidator.ValidateName(name) is not null)
        {
            StatusMessage = "整合包名称包含非法字符，请修改后重试。";
            _notify(StatusMessage);
            return;
        }

        var version = ExportVersion.Trim();
        if (version.Length == 0)
        {
            StatusMessage = "请填写整合包版本。";
            _notify(StatusMessage);
            return;
        }

        var picker = SaveFilePicker;
        if (picker is null)
        {
            StatusMessage = "当前平台不支持选择保存位置。";
            return;
        }

        var target = await picker(SuggestedFileName);
        if (target is null)
        {
            return;
        }

        var extension = Format == ModpackExportFormat.Modrinth ? ".mrpack" : ".zip";
        if (!target.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            target += extension;
        }

        var author = string.IsNullOrWhiteSpace(_services.Config.UserName)
            ? "Hycl"
            : _services.Config.UserName;
        var modsChecked = _modsGroup?.IsChecked ?? true;
        var resourcePacksChecked = _resourcePacksGroup?.IsChecked ?? true;
        var options = new ModpackExportOptions
        {
            Format = Format,
            Name = name,
            Version = version,
            Author = author,
            IncludeMods = modsChecked,
            IncludePackData = modsChecked && (_packDataItem?.IsChecked ?? true),
            IncludeModConfig = modsChecked && (_modConfigItem?.IsChecked ?? true),
            IncludeMaps = modsChecked && (_mapsItem?.IsChecked ?? true),
            IncludeJei = modsChecked && (_jeiItem?.IsChecked ?? true),
            IncludePatchouli = modsChecked && (_patchouliItem?.IsChecked ?? true),
            IncludeResourcePacks = resourcePacksChecked,
            SelectedResourcePacks = resourcePacksChecked
                ? new HashSet<string>(
                    _resourcePackItems.Where(item => item.IsChecked).Select(item => item.PackName!),
                    StringComparer.OrdinalIgnoreCase)
                : null,
            IncludeShaderPacks = _shaderGroup?.IsChecked ?? true,
            IncludeDataPacks = _dataPackGroup?.IsChecked ?? true,
            IncludeSaves = _savesGroup?.IsChecked ?? false,
            IncludeScreenshots = _screenshotsGroup?.IsChecked ?? false,
            IncludeSchematics = _schematicsGroup?.IsChecked ?? false,
            IncludeServers = _serversGroup?.IsChecked ?? false
        };

        IsExporting = true;
        Progress = 0;
        ProgressText = "准备导出…";
        StatusMessage = "";
        _exportCts = new CancellationTokenSource();
        try
        {
            var report = new Progress<ModpackExportProgress>(value =>
            {
                Progress = value.Percent;
                ProgressText = value.Stage;
            });
            var result = await _services.ModpackExport
                .ExportAsync(_instance, _contentRoot, target, options, report, _exportCts.Token)
                .ConfigureAwait(true);
            Progress = 100;
            ProgressText = "导出完成";
            StatusMessage = $"已导出：{result.OutputPath}（清单 {result.ManifestFileCount} 项，overrides {result.OverrideFileCount} 项）"
                            + (result.Warning is null ? "" : $" {result.Warning}");
            _notify($"整合包已导出：{Path.GetFileName(result.OutputPath)}");
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消导出。";
            ProgressText = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or CompException)
        {
            StatusMessage = $"导出失败：{ex.Message}";
            ProgressText = "";
            _services.Logger.Error("导出整合包失败", ex);
            _notify(StatusMessage);
        }
        finally
        {
            _exportCts?.Dispose();
            _exportCts = null;
            IsExporting = false;
        }
    }
}

/// <summary>服务器页：读写实例的 servers.dat（名称 / 地址 / 图标）。</summary>
public sealed partial class InstanceServersViewModel : ObservableObject
{
    private readonly LauncherServices _services;
    private readonly Action<string> _notify;
    private string _contentRoot = "";
    private string _path = "";

    public InstanceServersViewModel(LauncherServices services, Action<string> notify)
    {
        _services = services;
        _notify = notify;
        Servers.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasServers));
            OnPropertyChanged(nameof(CountText));
        };
    }

    public ObservableCollection<GameServerEntry> Servers { get; } = new();

    [ObservableProperty]
    private string _newServerName = "";

    [ObservableProperty]
    private string _newServerIp = "";

    [ObservableProperty]
    private string _statusMessage = "";

    public string ServerPath => _path;

    public bool HasServers => Servers.Count > 0;

    public string CountText => Servers.Count == 0 ? "" : $"共 {Servers.Count} 个服务器";

    public void Configure(string contentRoot)
    {
        _contentRoot = contentRoot;
        _path = Path.Combine(contentRoot, "servers.dat");
        NewServerName = "";
        NewServerIp = "";
        StatusMessage = "";
        OnPropertyChanged(nameof(ServerPath));
        Refresh();
    }

    [RelayCommand]
    private void Refresh()
    {
        Servers.Clear();
        if (_path.Length == 0)
        {
            return;
        }

        foreach (var server in ServersDatService.Read(_path))
        {
            Servers.Add(server);
        }
    }

    [RelayCommand]
    private void AddServer()
    {
        var ip = NewServerIp.Trim();
        if (ip.Length == 0)
        {
            StatusMessage = "请填写服务器地址，例如 play.example.com:25565";
            return;
        }

        if (Servers.Any(server => server.Ip.Equals(ip, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"服务器已存在：{ip}";
            return;
        }

        var name = NewServerName.Trim();
        if (name.Length == 0)
        {
            name = ip;
        }

        Servers.Add(new GameServerEntry(name, ip, ""));
        if (!Save())
        {
            Servers.RemoveAt(Servers.Count - 1);
            return;
        }

        NewServerName = "";
        NewServerIp = "";
        StatusMessage = $"已添加服务器：{name}";
        _notify(StatusMessage);
    }

    [RelayCommand]
    private void DeleteServer(GameServerEntry? server)
    {
        if (server is null)
        {
            return;
        }

        var index = Servers.IndexOf(server);
        if (index < 0)
        {
            return;
        }

        Servers.RemoveAt(index);
        if (!Save())
        {
            Servers.Insert(index, server);
            return;
        }

        StatusMessage = $"已删除服务器：{server.Name}";
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (_contentRoot.Length == 0)
        {
            return;
        }

        _services.System.OpenFolder(_contentRoot);
    }

    private bool Save()
    {
        if (_path.Length == 0)
        {
            StatusMessage = "实例目录不可用，无法保存服务器列表";
            return false;
        }

        try
        {
            ServersDatService.Write(_path, Servers.ToList());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"保存服务器列表失败：{ex.Message}";
            _services.Logger.Error("写入 servers.dat 失败", ex);
            return false;
        }
    }
}
