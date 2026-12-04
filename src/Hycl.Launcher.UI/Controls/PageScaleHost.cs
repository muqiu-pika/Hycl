using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Hycl.Launcher.UI.Controls;

/// <summary>
/// 界面自适应缩放层：按窗口可用尺寸对内容做等比放大。
///
/// 为什么需要它：界面里所有字号、内边距、图标尺寸都是「900×570 设计稿」的固定像素值。
/// 在高分辨率（尤其同时开了高 DPI 缩放）的屏幕上窗口被拉大后，这些固定值不变，
/// 于是页面只剩一片稀稀拉拉的留白——内容挤在中间很小一块，看起来「很空」。
/// DPI 缩放（系统级）只让像素变细腻，并不会让设计的排版跟随窗口变大，两者是两回事。
///
/// 做法：以设计稿尺寸为基准算出一个 ≥1 的缩放系数（窗口越大越放大，上限见
/// <see cref="MaxScale"/>），再用 <see cref="LayoutTransformControl"/> 施加。
/// 用布局变换而不是 <c>RenderTransform</c>：前者会参与测量/排布，文字按放大后的
/// 逻辑尺寸重新排版，字形依旧锐利；后者只是把位图拉伸，会糊。
///
/// 两种用法：
/// <list type="bullet">
/// <item>页面区（默认）：按自身可用尺寸自算倍率。</item>
/// <item>标题栏：设置 <see cref="ExplicitScale"/> 跟随页面区算出的倍率，
///       保证顶栏与内容用同一个比例缩放，视觉上是一体的。</item>
/// </list>
/// </summary>
public class PageScaleHost : LayoutTransformControl
{
    /// <summary>设计稿基准宽度（与主窗口默认尺寸一致）。</summary>
    public const double ReferenceWidth = 900;

    /// <summary>设计稿基准高度。</summary>
    public const double ReferenceHeight = 570;

    /// <summary>
    /// 放大上限：再大元素会显得笨重，反而不好看。
    /// 取 2.0 是在「2K 屏幕铺满」和「4K 上别把控件放成巨人」之间的折中：
    /// 1920×1080 时实际放大 1.89、2560×1440 时 2.0，都能把页面填得比较满。
    /// </summary>
    public const double MaxScale = 2.0;

    /// <summary>开启/关闭自适应放大（便于喜欢原始信息密度的用户）。</summary>
    public static readonly StyledProperty<bool> IsScalingEnabledProperty =
        AvaloniaProperty.Register<PageScaleHost, bool>(nameof(IsScalingEnabled), defaultValue: true);

    /// <summary>
    /// 显式倍率：&gt; 0 时直接用这个值，不再按自身尺寸自算。
    /// 供标题栏这类「内容尺寸由主窗口决定、自身量不到有效可用尺寸」的场景使用
    /// （标题栏位于固定高度 48 的 Grid 行，按高度算会永远得到下限 1）。
    /// </summary>
    public static readonly StyledProperty<double> ExplicitScaleProperty =
        AvaloniaProperty.Register<PageScaleHost, double>(nameof(ExplicitScale), defaultValue: 0d);

    private readonly ScaleTransform _scale = new(1, 1);
    private double _appliedScale = 1;

    public PageScaleHost()
    {
        LayoutTransform = _scale;
    }

    public bool IsScalingEnabled
    {
        get => GetValue(IsScalingEnabledProperty);
        set => SetValue(IsScalingEnabledProperty, value);
    }

    public double ExplicitScale
    {
        get => GetValue(ExplicitScaleProperty);
        set => SetValue(ExplicitScaleProperty, value);
    }

    /// <summary>
    /// 按窗口尺寸（可用宽高）算出应使用的倍率。标题栏与页面区共用这一套规则，
    /// 由主窗口算一次后同时喂给两边，避免各算各的出现比例差。
    /// </summary>
    public static double ResolveScale(double width, double height, bool enabled)
    {
        if (!enabled || width <= 0 || height <= 0
            || double.IsInfinity(width) || double.IsInfinity(height))
        {
            return 1;
        }

        // 取「宽、高各自所需倍率」中较小的一个：两个方向都放得下，不会横向溢出；
        // 只放大不缩小（下限 1），窗口很小时保持设计稿密度。
        return Math.Clamp(Math.Min(width / ReferenceWidth, height / ReferenceHeight), 1, MaxScale);
    }

    /// <summary>
    /// 在测量阶段按父容器给出的可用尺寸算倍率。
    /// 不能用 Bounds：布局变换后的 Bounds 已经含缩放，拿它反算会自我循环。
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        ApplyScale(availableSize);
        return base.MeasureOverride(availableSize);
    }

    private void ApplyScale(Size availableSize)
    {
        var scale = IsScalingEnabled && ExplicitScale > 0
            // 显式倍率（标题栏）：主窗口已按整窗尺寸算好，直接采用
            ? Math.Clamp(ExplicitScale, 1, MaxScale)
            : ResolveScale(availableSize.Width, availableSize.Height, IsScalingEnabled);
        SetScale(scale);
    }

    private void SetScale(double scale)
    {
        // 变化小于 1% 就不动：拖动窗口时避免每一像素都触发全页重排
        if (Math.Abs(scale - _appliedScale) < 0.01)
        {
            return;
        }

        _appliedScale = scale;
        _scale.ScaleX = scale;
        _scale.ScaleY = scale;
        InvalidateMeasure();
        InvalidateArrange();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsScalingEnabledProperty || change.Property == ExplicitScaleProperty)
        {
            // 开关/倍率变化后必须重新量一次，否则要等到窗口尺寸变化才生效
            _appliedScale = 0;
            InvalidateMeasure();
        }
    }
}
