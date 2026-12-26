using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

public partial class LibraryView : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private LibraryViewModel? _boundVm;

    public LibraryView()
    {
        InitializeComponent();
        _ = new ListWaterfallReveal(WorkList);
        DataContextChanged += OnDataContextChanged;
        // 缩略图只给有容器的行（可见行加缓存页）解码，其余行放掉。
        WorkList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => ScheduleThumbnails()));
        WorkList.ItemContainerGenerator.ItemsChanged += (_, _) => ScheduleThumbnails();
        Loaded += (_, _) => ScheduleThumbnails();
        Unloaded += (_, _) =>
        {
            Unhook();
            ReleaseAllThumbnails();
        };
    }

    private bool _thumbnailsScheduled;

    private void ScheduleThumbnails()
    {
        if (_thumbnailsScheduled) return;
        _thumbnailsScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _thumbnailsScheduled = false;
            SyncThumbnails();
        });
    }

    private void SyncThumbnails()
    {
        if (!IsLoaded) return;

        var generator = WorkList.ItemContainerGenerator;
        foreach (var entry in WorkList.Items)
        {
            if (entry is not WorkListItem item) continue;

            if (generator.ContainerFromItem(item) is null)
            {
                item.Thumbnail = null;
            }
            else if (item.Thumbnail is null && item.ThumbnailPath is { } path)
            {
                item.Thumbnail = LibraryViewModel.LoadWorkThumbnail(path);
            }
        }
    }

    private void ReleaseAllThumbnails()
    {
        foreach (var entry in WorkList.Items)
            if (entry is WorkListItem item) item.Thumbnail = null;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundVm = e.NewValue as LibraryViewModel;
        if (_boundVm is not null) _boundVm.PropertyChanged += OnVmPropertyChanged;
    }

    private void Unhook()
    {
        if (_boundVm is null) return;
        _boundVm.PropertyChanged -= OnVmPropertyChanged;
        _boundVm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null) return;

        switch (e.PropertyName)
        {
            case nameof(LibraryViewModel.SelectedWork) when _boundVm.SelectedWork is not null:
                SlideInFromRight(WorkDetailRoot, WorkDetailSlide);
                break;
            case nameof(LibraryViewModel.ShowDefaultScenePanel) when _boundVm.ShowDefaultScenePanel:
                SlideInFromRight(DefaultSceneRoot, DefaultSceneSlide);
                break;
            case nameof(LibraryViewModel.ShowScenesTab) when _boundVm.ShowScenesTab:
                FadeSlideUp(ScenesTabRoot, ScenesTabSlide);
                break;
            case nameof(LibraryViewModel.ShowWorkTab) when _boundVm.ShowWorkTab:
                FadeSlideUp(WorkTabRoot, WorkTabSlide);
                break;
        }
    }

    private void SlideInFromRight(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        target.Opacity = 0;
        transform.X = 28;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(240);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(28, 0, duration) { EasingFunction = EaseOut });
        });
    }

    private void FadeSlideUp(UIElement target, TranslateTransform transform)
    {
        target.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        target.Opacity = 0;
        transform.Y = 14;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var duration = TimeSpan.FromMilliseconds(240);
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = EaseOut });
        });
    }
}
