using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class WallpaperCenterView : UserControl
{
    private UniformGrid? _cardsGrid;
    private UniformGrid? _localCardsGrid;

    public WallpaperCenterView() => InitializeComponent();

    private void OnOnlineCardsGridLoaded(object sender, RoutedEventArgs e)
    {
        _cardsGrid = sender as UniformGrid;
        UpdateColumns(_cardsGrid, OnlineScroll.ActualWidth);
    }

    private void OnOnlineScrollSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateColumns(_cardsGrid, OnlineScroll.ActualWidth);

    private void OnLocalCardsGridLoaded(object sender, RoutedEventArgs e)
    {
        _localCardsGrid = sender as UniformGrid;
        UpdateColumns(_localCardsGrid, LocalScroll.ActualWidth);
    }

    private void OnLocalScrollSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateColumns(_localCardsGrid, LocalScroll.ActualWidth);

    private static void UpdateColumns(UniformGrid? grid, double width)
    {
        if (grid is null || width <= 0) return;

        // 每列目标最小约 290px：默认窗口宽度下稳稳排满 3 列，拉宽或最大化时自动扩到 4~5 列
        var columns = Math.Clamp((int)((width + 14) / 290), 2, 5);
        if (grid.Columns != columns) grid.Columns = columns;
    }

    private void OnBindLocalSceneClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VideoItemVm item } button ||
            DataContext is not WallpaperCenterViewModel vm)
            return;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom
        };

        var currentTitle = vm.CurrentPlayingTitle;
        if (!string.IsNullOrWhiteSpace(currentTitle))
        {
            var currentItem = new MenuItem { Header = $"绑定到当前歌曲「{currentTitle}」" };
            currentItem.Click += (_, _) => _ = vm.BindLocalToCurrentTrackAsync(item);
            menu.Items.Add(currentItem);
        }

        var scenes = vm.GetAvailableScenes();
        if (scenes.Count > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            foreach (var scene in scenes)
            {
                var target = scene;
                var sceneItem = new MenuItem { Header = $"{scene.WorkName} · {scene.Name}" };
                sceneItem.Click += (_, _) => _ = vm.BindLocalToSceneAsync(item, target);
                menu.Items.Add(sceneItem);
            }
        }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "暂无可绑定场景（先播歌或在场景库新建）", IsEnabled = false });

        menu.IsOpen = true;
    }
}
