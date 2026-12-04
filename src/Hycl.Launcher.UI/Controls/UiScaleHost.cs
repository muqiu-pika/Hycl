using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Hycl.Launcher.UI.Controls;

/// <summary>
/// 界面等比缩放层：让整块内容（含字体、图标、间距）随可用空间一起放大/缩小。
///
/// 用途：界面排版按 900×570 设计稿调好，窗口变大后如果内容保持原尺寸，
/// 四周就会留出大片空白。这一层把「整页」当作一张设计稿来缩放——
/// 字体、图标、内边距全都按同一比例变化，视觉密度与设计稿完全一致。
///
/// 为什么用 <see cref="LayoutTransformControl"/> 而不是 <c>RenderTransform</c>：
/// 布局变换参与测量/排布，文字按缩放后的尺寸重新排版、矢量图标重新栅格化，字形保持锐利；
/// <c>RenderTransform</c> 只是把已经画好的位图拉伸，放大后必然发糊。
///
/// 倍率规则见 <see cref="ResolveScale"/>；缩放范围刻意限制在温和区间，
/// 既能在高分辨率屏幕上填满空间，又不会让控件显得笨重。
/// </summary>
public class UiScaleHost : LayoutTransformControl
{
    /// <summary>设计稿宽度（界面排版按这个尺寸调过）。</summary>
    public const double DesignWidth = 900;

    /// <summary>设计稿高度。</summary>
    public const double DesignHeight = 570;

    /// <summary>
    /// 最小倍率：窗口很小时最多缩到 0.85（再小文字就难认了）。
    /// </summary>
    public const double MinScale = 0.85;

    /// <summary>
    /// 最大倍率：1.5 是在「2K/4K 上填满空间」与「控件别显得笨重」之间的折中。
    /// 超过 1.5 后继续放大的收益很小，反而会让按钮、图标显得臃肿。
    /// </summary>
    public const double MaxScale = 1.5;

    /// <summary>是否启用缩放。</summary>
    public static readonly StyledProperty<bool> IsScalingEnabledProperty =
        AvaloniaProperty.Register<UiScaleHost, bool>(nameof(IsScalingEnabled), defaultValue: true);

    /// <summary>
    /// 显式倍率：&gt; 0 时直接用该值。供标题栏这类自身量不到「整窗尺寸」的场景使用
    /// （标题栏位于固定高度的行内，按自身高度算会永远落到下限）。
    /// </summary>
    public static readonly StyledProperty<double> ExplicitScaleProperty =
        AvaloniaProperty.Register<UiScaleHost, double>(nameof(ExplicitScale), defaultValue: 0d);

    /// <summary>倍率变化时通知外部（主窗口据此同步标题栏的行高）。</summary>
    public event EventHandler<double>? ScaleApplied;

    private readonly ScaleTransform _scale = new(1, 1);
    private double _appliedScale = 1;

    public UiScaleHost()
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

    /// <summary>当前实际生效的倍率。</summary>
    public double AppliedScale => _appliedScale;

    /// <summary>
    /// 按可用宽高算倍率：取「宽」「高」两个方向所需倍率中较小的一个，
    /// 保证两个方向都能完整放下、不会出现横向溢出。
    /// 结果限制在 [<see cref="MinScale"/>, <see cref="MaxScale"/>]。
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
        ApplyScale(availableSize);
        return base.MeasureOverride(availableSize);
    }

    private void ApplyScale(Size availableSize)
    {
        var scale = IsScalingEnabled
            ? (ExplicitScale > 0
                // 显式倍率由主窗口按整窗尺寸算好，这里只做范围收敛
                ? Math.Clamp(ExplicitScale, MinScale, MaxScale)
                : ResolveScale(availableSize.Width, availableSize.Height))
            : 1;

        SetScale(scale);
    }

    private void SetScale(double scale)
    {
        // 变化小于 1% 不重排：拖动窗口时避免每个像素都触发整页布局
        if (Math.Abs(scale - _appliedScale) < 0.01)
        {
            return;
        }

        _appliedScale = scale;
        _scale.ScaleX = scale;
        _scale.ScaleY = scale;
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
