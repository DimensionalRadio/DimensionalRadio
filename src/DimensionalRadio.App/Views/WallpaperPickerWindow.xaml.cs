using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>从壁纸中心已识别的本地视频与网页壁纸中选择场景素材（展示缩略图、名称、清晰度、时长与体积）。</summary>
public partial class WallpaperPickerWindow : Window
{
    private readonly List<VideoItemVm> _allItems;
    private readonly ObservableCollection<VideoItemVm> _filtered = [];
    private readonly VideoMetadataViewportLoader _metadataLoader;
    private bool _rangeScheduled;

    public string? SelectedPath { get; private set; }
    public SceneResourceType SelectedType { get; private set; } = SceneResourceType.Video;

    public WallpaperPickerWindow(RadioRuntime runtime, PluginHost host)
    {
        InitializeComponent();
        _metadataLoader = new VideoMetadataViewportLoader(Dispatcher);
        _allItems = VideoDirectoryScanner.Scan(runtime, host.Loaded.OfType<IVideoPanelPlugin>().ToList(), includeWeb: true);
        ItemsList.ItemsSource = _filtered;

        Loaded += (_, _) => ApplyFilter();
        Closed += (_, _) => _metadataLoader.Dispose();
    }

    private void ApplyFilter()
    {
        if (!IsLoaded) return;
        _metadataLoader.Reset();
        _filtered.Clear();

        var keyword = SearchBox.Text.Trim();
        var onlyVideo = FilterVideo.IsChecked == true;
        var onlyWeb = FilterWeb.IsChecked == true;

        foreach (var item in _allItems)
        {
            if (onlyVideo && item.IsWeb) continue;
            if (onlyWeb && !item.IsWeb) continue;
            if (keyword.Length > 0 &&
                !item.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                !item.WebAuthor.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                !item.FullPath.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _filtered.Add(item);
        }

        EmptyText.Visibility = _filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = $"共 {_filtered.Count} 项";
        ConfirmButton.IsEnabled = ItemsList.SelectedItem is VideoItemVm;
        ScheduleVisibleRangeUpdate();
    }

    private void ScheduleVisibleRangeUpdate()
    {
        if (_rangeScheduled || _filtered.Count == 0) return;
        _rangeScheduled = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _rangeScheduled = false;
            var last = Math.Min(_filtered.Count - 1, 24);
            if (FindScrollViewer(ItemsList) is { } sv && sv.ViewportHeight > 0)
            {
                const double itemHeight = 102;
                var first = Math.Max(0, (int)Math.Floor(sv.VerticalOffset / itemHeight) - 2);
                last = Math.Min(_filtered.Count - 1, (int)Math.Ceiling((sv.VerticalOffset + sv.ViewportHeight) / itemHeight) + 3);
                _metadataLoader.UpdateVisibleRange(_filtered, first, last);
                return;
            }
            _metadataLoader.UpdateVisibleRange(_filtered, 0, last);
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv) return sv;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindScrollViewer(System.Windows.Media.VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
    }

    private void ConfirmSelection()
    {
        if (ItemsList.SelectedItem is not VideoItemVm item) return;
        SelectedPath = item.FullPath;
        SelectedType = item.ResourceType;
        DialogResult = true;
        Close();
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnFilterChanged(object sender, RoutedEventArgs e) => ApplyFilter();

    private void OnListScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleVisibleRangeUpdate();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ConfirmButton.IsEnabled = ItemsList.SelectedItem is VideoItemVm;

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e) => ConfirmSelection();

    private void OnConfirmClick(object sender, RoutedEventArgs e) => ConfirmSelection();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
