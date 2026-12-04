using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Hycl.Launcher.UI.Controls;

/// <summary>
/// 界面等比缩放容器：把子内容按比例整体缩放（字体、图标、间距一起变化），并**铺满**可用空间。
///
/// 为什么不用 <see cref="LayoutTransformControl"/>：
/// 它在「内容比可用空间小」时会把内容**居中**（左右各留一半空白），
/// 在「内容比可用空间大」时又会让内容**溢出被裁**。
/// 两者都不是我们要的效果——需要的是：内容从左上角开始，缩放后正好铺满容器。
///
/// 本控件的做法：
/// <list type="number">
/// <item>测量阶段按可用空间算出倍率，并用「可用空间 ÷ 倍率」去测量子元素
///       （即让子元素始终按未缩放的设计稿坐标布局）；</item>
/// <item>排布阶段把子元素放在 (0,0)，尺寸同样按「未缩放坐标」给足；</item>
/// <item>渲染阶段用 <see cref="Visual.RenderTransform"/> 以左上角为原点整体放大。</item>
/// </list>
/// 因为子元素是按「可用空间 ÷ 倍率」排布的，放大后正好等于可用空间，横向纵向都铺满、不溢出。
///
/// 关于清晰度：RenderTransform 是把变换矩阵交给渲染层，Skia 会以缩放后的目标尺寸绘制矢量内容
/// （文字、图标都是矢量），因此不是位图拉伸，字形保持锐利。
/// </summary>
public class UiScaleHost : Decorator
{
    /// <summary>设计稿宽度（界面排版按这个尺寸调过）。</summary>
    public const double DesignWidth = 900;

    /// <summary>设计稿高度。</summary>
    public const double DesignHeight = 570;

    /// <summary>最小倍率：窗口很小时最多缩到 0.85（再小文字就难认了）。</summary>
    public const double MinScale = 0.85;

    /// <summary>
    /// 最大倍率：1.5 是在「大屏填满空间」与「控件别显得笨重」之间的折中。
    /// 超过 1.5 后继续放大的收益很小，反而会让按钮、图标显得臃肿。
    /// </summary>
    public const double MaxScale = 1.5;

    /// <summary>是否启用缩放。</summary>
    public static readonly StyledProperty<bool> IsScalingEnabledProperty =
        AvaloniaProperty.Register<UiScaleHost, bool>(nameof(IsScalingEnabled), defaultValue: true);

    /// <summary>
    /// 显式倍率：&gt; 0 时直接用该值（供标题栏这类需要与页面区保持同一倍率的场景）。
    /// </summary>
    public static readonly StyledProperty<double> ExplicitScaleProperty =
        AvaloniaProperty.Register<UiScaleHost, double>(nameof(ExplicitScale), defaultValue: 0d);

    private readonly ScaleTransform _transform = new(1, 1);
    private double _appliedScale = 1;

    /// <summary>倍率变化时触发（主窗口据此让标题栏跟随同一倍率）。</summary>
    public event EventHandler<double>? ScaleApplied;

    public UiScaleHost()
    {
        // 注意：缩放变换**不能**设在宿主自身（RenderTransform 会把宿主已经算好的
        // 布局尺寸再乘一遍倍率，导致整体超出窗口、右侧内容被裁）。
        // 变换在 ApplyScale 里下发给子元素：子元素按「未缩放坐标」布局，
        // 再由自己的 RenderTransform 放大，宿主边界保持等于可用空间。
        ClipToBounds = true;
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

    /// <summary>当前实际生效的倍率。</summary>
    public double AppliedScale => _appliedScale;

    /// <summary>
    /// 按可用宽高算倍率：取两个方向所需倍率中较小的一个，
    /// 保证横向纵向都能完整放下、不溢出。结果限制在 [<see cref="MinScale"/>, <see cref="MaxScale"/>]。
    /// </summary>
    public static double ResolveScale(double availableWidth, double availableHeight)
    {
        if (availableWidth <= 0 || availableHeight <= 0
            || double.IsNaN(availableWidth) || double.IsNaN(availableHeight)
            || double.IsInfinity(availableWidth) || double.IsInfinity(availableHeight))
        {
            return 1;
        }

        var scale = Math.Min(availableWidth / DesignWidth, availableHeight / DesignHeight);
        return Math.Clamp(scale, MinScale, MaxScale);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var scale = ResolveEffectiveScale(availableSize);
        ApplyScale(scale);

        if (Child is null)
        {
            return default;
        }

        // 用「可用空间 ÷ 倍率」测量子元素：子元素永远按未缩放的设计稿坐标布局，
        // 放大后正好铺满可用空间。
        var inner = new Size(
            Sanitize(availableSize.Width, scale),
            Sanitize(availableSize.Height, scale));
        Child.Measure(inner);

        // 回报给父容器的尺寸同样是缩放后的结果（承诺占用整块可用空间）
        var width = double.IsInfinity(availableSize.Width)
            ? Child.DesiredSize.Width * scale
            : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height)
            ? Child.DesiredSize.Height * scale
            : availableSize.Height;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not null)
        {
            var scale = _appliedScale <= 0 ? 1 : _appliedScale;
            // 子元素在未缩放坐标下排布，尺寸 = 最终尺寸 ÷ 倍率
            Child.Arrange(new Rect(0, 0, finalSize.Width / scale, finalSize.Height / scale));
        }

        return finalSize;
    }

    private double ResolveEffectiveScale(Size availableSize)
    {
        if (!IsScalingEnabled)
        {
            return 1;
        }

        if (ExplicitScale > 0)
        {
            return Math.Clamp(ExplicitScale, MinScale, MaxScale);
        }

        return ResolveScale(availableSize.Width, availableSize.Height);
    }

    private static double Sanitize(double value, double scale)
    {
        if (double.IsInfinity(value) || double.IsNaN(value) || value <= 0)
        {
            return double.PositiveInfinity;
        }

        return value / (scale <= 0 ? 1 : scale);
    }

    private void ApplyScale(double scale)
    {
        // 变化小于 1% 不重排：拖动窗口时避免每一像素都触发整页布局
        if (Math.Abs(scale - _appliedScale) < 0.01)
        {
            return;
        }

        _appliedScale = scale;
        _transform.ScaleX = scale;
        _transform.ScaleY = scale;

        // 变换下发给子元素（而不是宿主自己）：宿主保持可用空间大小，
        // 子元素以左上角为原点放大后正好铺满宿主，不会溢出窗口。
        if (Child is not null)
        {
            Child.RenderTransformOrigin = RelativePoint.TopLeft;
            Child.RenderTransform = _transform;
        }

        InvalidateMeasure();
        InvalidateArrange();
        ScaleApplied?.Invoke(this, scale);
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
