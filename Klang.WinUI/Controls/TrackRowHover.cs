using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Klang_WinUI.Services;

namespace Klang_WinUI.Controls;

/// <summary>
/// 曲库和云端列表的歌曲行共用的悬停效果：封面上浮出播放图标，右侧出现“…”，按下时整行轻微缩小。
/// 行的结构是固定的：第一个子元素是封面 Border → Grid → 最后一个子元素是播放图标；“…”是行里唯一的 Button。
/// </summary>
internal static class TrackRowHover
{
    private static UIElement? PlayIcon(object row) =>
        row is Grid { Children: [Border { Child: Grid g }, ..] } && g.Children.Count > 0 ? g.Children[^1] : null;

    private static Button? MoreButton(object row) => (row as Grid)?.Children.OfType<Button>().FirstOrDefault();

    public static void Enter(object row, bool showMore)
    {
        if (PlayIcon(row) is { } icon) { icon.Opacity = 1; UiAnimations.FadeIn(icon, 160); }
        if (showMore && MoreButton(row) is { } more) more.Visibility = Visibility.Visible;
    }

    public static void Exit(object row)
    {
        if (PlayIcon(row) is { } icon) UiAnimations.OpacityTo(icon, 0f, 140);
        if (MoreButton(row) is { } more) more.Visibility = Visibility.Collapsed;
        if (row is FrameworkElement fe) UiAnimations.ScaleTo(fe, 1f);
    }

    public static void Press(object row, PointerRoutedEventArgs e)
    {
        if (row is FrameworkElement fe && e.GetCurrentPoint(fe).Properties.IsLeftButtonPressed) UiAnimations.ScaleTo(fe, 0.975f, 90);
    }

    public static void Release(object row)
    {
        if (row is FrameworkElement fe) UiAnimations.ScaleTo(fe, 1f, 220);
    }

    /// <summary>在“…”下面弹出菜单。菜单挂在整行上：鼠标移到菜单上时“…”会消失，不能拿它当锚点。</summary>
    public static void ShowMenu(Button more, MenuFlyout menu)
    {
        if (more.Parent is not FrameworkElement row) return;
        var at = more.TransformToVisual(row).TransformPoint(new Windows.Foundation.Point(0, more.ActualHeight));
        menu.ShowAt(row, new FlyoutShowOptions { Position = at });
    }
}
