using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Hycl.Launcher.UI.Controls;

/// <summary>
/// 页面自适应缩放层：按窗口可用尺寸对整页内容做等比放大。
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
/// </summary>
public class PageScaleHost : LayoutTransformControl
{
    /// <summary>设计稿基准宽度（与主窗口默认尺寸一致）。</summary>
    private const double ReferenceWidth = 900;

    /// <summary>设计稿基准高度。</summary>
    private const double ReferenceHeight = 570;

    /// <summary>
    /// 放大上限：再大元素会显得笨重，反而不好看。
    /// 取 2.0 是在「2K 屏幕铺满」和「4K 上别把控件放成巨人」之间的折中：
    /// 1920×1080 时实际放大 1.89、2560×1440 时 2.0，都能把页面填得比较满。
    /// </summary>
    private const double MaxScale = 2.0;

    /// <summary>开启/关闭自适应放大（便于喜欢原始信息密度的用户）。</summary>
    public static readonly StyledProperty<bool> IsScalingEnabledProperty =
        AvaloniaProperty.Register<PageScaleHost, bool>(nameof(IsScalingEnabled), defaultValue: true);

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
        var scale = 1d;
        if (IsScalingEnabled
            && !double.IsInfinity(availableSize.Width)
            && !double.IsInfinity(availableSize.Height)
            && availableSize.Width > 0
            && availableSize.Height > 0)
        {
            // 取「宽、高各自所需倍率」中较小的一个：两个方向都放得下，不会横向溢出；
            // 只放大不缩小（下限 1），窗口很小时保持设计稿密度。
            var byWidth = availableSize.Width / ReferenceWidth;
            var byHeight = availableSize.Height / ReferenceHeight;
            scale = Math.Clamp(Math.Min(byWidth, byHeight), 1, MaxScale);
        }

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
        if (change.Property == IsScalingEnabledProperty)
        {
            // 开关变化后必须重新量一次，否则要等到窗口尺寸变化才生效
            _appliedScale = 0;
            InvalidateMeasure();
        }
    }
}
