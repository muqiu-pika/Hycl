using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Hycl.Launcher.UI.Controls;

/// <summary>
/// 带回车提交的搜索框：输入过程中照常双向绑定 <see cref="TextBox.Text"/>，
/// 按回车（或小键盘 Enter）时触发 <see cref="SubmitCommand"/>。
///
/// 为什么需要它：社区资源搜索原先只有「搜索」按钮能发起，
/// 在输入框里敲完名字回车毫无反应（用户直觉里回车就是搜索）。
/// 对即时过滤的两个搜索框（实例列表、实例资源列表），
/// 回车额外把「300ms 防抖 / 跨文件夹扫描」立刻结算一次，
/// 不必等定时器，也不会重复请求——命令内部自带防重入。
/// </summary>
public class SearchBox : TextBox
{
    /// <summary>回车时执行的命令（可为空：为空时回车只是普通按键行为）。</summary>
    public static readonly StyledProperty<ICommand?> SubmitCommandProperty =
        AvaloniaProperty.Register<SearchBox, ICommand?>(nameof(SubmitCommand));

    private TopLevel? _topLevel;
    private bool _hooked;

    public SearchBox()
    {
        // 输入法（IME）确认时也会产生回车：Avalonia 会把带 ImeProcessed 的按键标出来，
        // 这里只处理真正的提交键，避免中文候选词上屏就触发搜索。
        AddHandler(KeyDownEvent, OnKeyDownHook, RoutingStrategies.Tunnel);
    }

    public ICommand? SubmitCommand
    {
        get => GetValue(SubmitCommandProperty);
        set => SetValue(SubmitCommandProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookTopLevel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnhookTopLevel();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// 顶层窗口的 Tunnel 阶段兜底：部分平台（IME 打开、焦点在宿主窗口时）
    /// Enter 不一定走控件的 KeyDown，这里在同一窗口上再拦一次。
    /// </summary>
    private void HookTopLevel()
    {
        if (_hooked)
        {
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top is null)
        {
            return;
        }

        _topLevel = top;
        top.AddHandler(KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Tunnel);
        _hooked = true;
    }

    private void UnhookTopLevel()
    {
        if (!_hooked)
        {
            return;
        }

        _topLevel?.RemoveHandler(KeyDownEvent, OnTopLevelKeyDown);
        _topLevel = null;
        _hooked = false;
    }

    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        // 只接管本控件自己拿到焦点时的回车
        if (e.Handled || !IsFocused)
        {
            return;
        }

        TrySubmit(e);
    }

    private void OnKeyDownHook(object? sender, KeyEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        TrySubmit(e);
    }

    private void TrySubmit(KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Return))
        {
            return;
        }

        // 输入法组词中的回车属于「上屏」，不该触发搜索
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            return;
        }

        var command = SubmitCommand;
        if (command is null)
        {
            return;
        }

        e.Handled = true;
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }
}
