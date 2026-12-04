namespace Hycl.Launcher.Core.Services;

/// <summary>
/// 主窗口初始尺寸的自适应计算：让默认窗口随屏幕变大，避免高分辨率屏幕上
/// 900×570 的小窗口只占屏幕一小块、显得空旷。
///
/// 关键取舍：**只调窗口尺寸，不动界面排版**。
/// 字号、间距、卡片都保持设计稿数值（900×570 下最协调），
/// 屏幕越大只是让这个设计稿有更多空间展示内容，而不是把内容拉大。
///
/// 规则：
/// <list type="bullet">
/// <item>按工作区（排除任务栏）的固定比例取窗口尺寸；</item>
/// <item>不超过逻辑上限（<see cref="MaxWidth"/>×<see cref="MaxHeight"/>）——
///       无限放大会让窗口失去“启动器”该有的紧凑感；</item>
/// <item>不小于设计稿尺寸与最小尺寸；</item>
/// <item>屏幕太小（工作区不足）时直接铺满工作区，不再留边。</item>
/// </list>
/// 注意这里全部是**逻辑像素**：Avalonia 的 Width/Height 用的就是逻辑单位，
/// 系统 DPI 缩放由框架处理，不需要自己乘缩放系数（乘了会导致小屏幕上也开过大窗口）。
/// </summary>
public static class LauncherWindowSizing
{
    /// <summary>设计稿宽度（界面排版按这个尺寸调过）。</summary>
    public const double DesignWidth = 900;

    /// <summary>设计稿高度。</summary>
    public const double DesignHeight = 570;

    /// <summary>窗口最小宽度（与 MainWindow 的 MinWidth 保持一致）。</summary>
    public const double MinWidth = 860;

    /// <summary>窗口最小高度。</summary>
    public const double MinHeight = 520;

    /// <summary>
    /// 逻辑尺寸上限：再大就超出“启动器”该有的紧凑感。
    /// 1360×850 是内容能舒展、又不至于显得空荡的区间；
    /// 再放大收益很小（内容早已不再拥挤），反而失去窗口感。
    /// </summary>
    public const double MaxWidth = 1360;

    public const double MaxHeight = 850;

    /// <summary>
    /// 默认取工作区的比例（宽、高各自）。留白让窗口看起来像“窗口”而不是“全屏”。
    /// 高度比例略小于宽度：屏幕底部通常被任务栏占用，纵向留白多一点更协调。
    /// </summary>
    public const double WorkAreaRatio = 0.72;

    /// <summary>高度方向的额外收紧比例（配合 <see cref="WorkAreaRatio"/>）。</summary>
    public const double WorkAreaHeightRatio = 0.70;

    /// <summary>
    /// 边框/阴影安全余量（逻辑像素）。
    /// 窗口是无边框（WindowDecorations=None），但 Windows 仍会为可调整大小的窗口
    /// 保留一圈透明阴影边距：实测宽高各多出约 17/34 px。
    /// 这里预留足够余量，保证窗口外框（含阴影）仍在工作区内，内容不被屏幕边缘裁掉。
    /// </summary>
    public const double FrameMargin = 40;

    /// <summary>
    /// 按工作区尺寸算出建议的初始窗口尺寸。
    /// </summary>
    /// <param name="workAreaWidth">屏幕工作区逻辑宽度（排除任务栏）。</param>
    /// <param name="workAreaHeight">屏幕工作区逻辑高度。</param>
    public static (double Width, double Height) Resolve(double workAreaWidth, double workAreaHeight)
    {
        // 拿不到屏幕尺寸（0/NaN/无穷）：退回设计稿尺寸，保持旧行为
        if (!IsUsable(workAreaWidth) || !IsUsable(workAreaHeight))
        {
            return (DesignWidth, DesignHeight);
        }

        // 可用空间先扣掉边框/阴影余量：保证窗口外框仍完整落在工作区内
        var usableWidth = Math.Max(workAreaWidth - FrameMargin, 1);
        var usableHeight = Math.Max(workAreaHeight - FrameMargin, 1);

        var width = usableWidth * WorkAreaRatio;
        var height = usableHeight * WorkAreaHeightRatio;

        // 上限：别让大屏开出巨型窗口
        width = Math.Min(width, MaxWidth);
        height = Math.Min(height, MaxHeight);

        // 下限：不小于设计稿尺寸——但**绝不能超过可用空间**。
        // 小屏（如 1280×720，工作区 1280×672）上 570 的设计稿高度加上边框/阴影
        // 会让实际窗口高于工作区，右侧与底部内容被屏幕边缘裁掉。
        // 因此取下限时以可用空间为硬上限。
        width = Math.Min(Math.Max(width, DesignWidth), usableWidth);
        height = Math.Min(Math.Max(height, DesignHeight), usableHeight);

        // 兜底：不小于窗口最小尺寸（同样不超过可用空间）
        width = Math.Max(width, Math.Min(MinWidth, usableWidth));
        height = Math.Max(height, Math.Min(MinHeight, usableHeight));

        return (Math.Round(width), Math.Round(height));
    }

    private static bool IsUsable(double value)
        => value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
}
