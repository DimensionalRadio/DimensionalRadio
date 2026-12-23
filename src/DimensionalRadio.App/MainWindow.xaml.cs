using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Themes;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App;

/// <summary>
/// 主窗口。标题栏是自绘的，系统的非客户区只在拖动、缩放和吸附时起作用。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseIn = new CubicEase { EasingMode = EasingMode.EaseIn };
    private static string? _lastHandledShareCode;
    private bool _allowClose;
    private bool _isPromptingShareCode;
    private MainViewModel? _boundVm;
    private int _pageAnimVersion;
    private int _overlayAnimVersion;
    private int _editorAnimVersion;

    /// <summary>记录程序自己刚复制出去的 DR1 口令，切回主窗口时不重复弹出导入窗。</summary>
    public static void MarkSelfCopiedShareCode(string code)
    {
        if (!string.IsNullOrWhiteSpace(code)) _lastHandledShareCode = code.Trim();
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.ShowEditor.PropertyChanged -= OnShowEditorPropertyChanged;
        }
        _boundVm = e.NewValue as MainViewModel;
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
            _boundVm.ShowEditor.PropertyChanged += OnShowEditorPropertyChanged;
        }
    }

    private void OnShowEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShowEditorViewModel.IsOpen))
            AnimateShowEditorOverlay(_boundVm?.ShowEditor.IsOpen == true);
    }

    /// <summary>编辑器整窗淡入并轻微放大，退出时反向收一下再藏起来，和正在播放抽屉的节奏一致。</summary>
    private void AnimateShowEditorOverlay(bool open)
    {
        var version = ++_editorAnimVersion;

        if (open)
        {
            ResetEditorAnimations();
            ShowEditorOverlay.Opacity = 0;
            ShowEditorSlide.Y = 18;
            ShowEditorScale.ScaleX = 0.985;
            ShowEditorScale.ScaleY = 0.985;
            ShowEditorOverlay.Visibility = Visibility.Visible;

            ShowEditorOverlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = EaseOut });
            ShowEditorSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
            ShowEditorScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.985, 1, TimeSpan.FromMilliseconds(280)) { EasingFunction = EaseOut });
            ShowEditorScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.985, 1, TimeSpan.FromMilliseconds(280)) { EasingFunction = EaseOut });
            return;
        }

        if (ShowEditorOverlay.Visibility != Visibility.Visible) return;

        var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseIn };
        fadeOut.Completed += (_, _) =>
        {
            if (version != _editorAnimVersion) return;
            ResetEditorAnimations();
            ShowEditorOverlay.Visibility = Visibility.Collapsed;
        };
        ShowEditorOverlay.BeginAnimation(OpacityProperty, fadeOut);
        ShowEditorSlide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, 14, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseIn });
        ShowEditorScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, 0.99, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseIn });
        ShowEditorScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(1, 0.99, TimeSpan.FromMilliseconds(160)) { EasingFunction = EaseIn });
    }

    private void ResetEditorAnimations()
    {
        ShowEditorOverlay.BeginAnimation(OpacityProperty, null);
        ShowEditorSlide.BeginAnimation(TranslateTransform.YProperty, null);
        ShowEditorScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ShowEditorScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ShowEditorOverlay.Opacity = 1;
        ShowEditorSlide.Y = 0;
        ShowEditorScale.ScaleX = 1;
        ShowEditorScale.ScaleY = 1;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsNowPlayingOpen))
        {
            AnimateNowPlayingOverlay(_boundVm?.IsNowPlayingOpen == true);
            return;
        }

        if (e.PropertyName != nameof(MainViewModel.CurrentPage)) return;

        // 先把新页压到起始态，等 DataTemplate 构建、Refresh 与首轮布局完成后再起跑动画，
        // 避免场景库、扩展中心、设置等较重页面在布局耗时里把动画时钟吃掉。
        var version = ++_pageAnimVersion;
        PageHost.BeginAnimation(OpacityProperty, null);
        PageSlide.BeginAnimation(TranslateTransform.YProperty, null);
        PageHost.Opacity = 0;
        PageSlide.Y = 14;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (version != _pageAnimVersion) return;

            var duration = TimeSpan.FromMilliseconds(260);
            PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = EaseOut });
            PageSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = EaseOut });
        });
    }

    private void AnimateNowPlayingOverlay(bool open)
    {
        var travel = Math.Max(ActualHeight - 68, 480);

        if (open)
        {
            var version = ++_overlayAnimVersion;
            NowPlayingSlide.BeginAnimation(TranslateTransform.YProperty, null);
            NowPlayingOverlay.BeginAnimation(OpacityProperty, null);
            NowPlayingSlide.Y = travel;
            NowPlayingOverlay.Opacity = 0.25;
            NowPlayingOverlay.Visibility = Visibility.Visible;

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (version != _overlayAnimVersion) return;

                NowPlayingSlide.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(travel, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = EaseOut });
                NowPlayingOverlay.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
            });
            return;
        }

        if (NowPlayingOverlay.Visibility != Visibility.Visible) return;

        var closeVersion = ++_overlayAnimVersion;
        var slideDown = new DoubleAnimation(NowPlayingSlide.Y, travel, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = EaseIn
        };
        slideDown.Completed += (_, _) =>
        {
            if (closeVersion != _overlayAnimVersion) return;
            NowPlayingOverlay.Visibility = Visibility.Collapsed;
            NowPlayingSlide.Y = 0;
        };

        NowPlayingSlide.BeginAnimation(TranslateTransform.YProperty, slideDown);
        NowPlayingOverlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(NowPlayingOverlay.Opacity, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = EaseIn });
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _boundVm?.ShowEditor.IsOpen == true)
        {
            var editor = _boundVm.ShowEditor;
            if (editor.SelectedItem is not null && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
                editor.Select(null);
            else
                editor.Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _boundVm?.IsNowPlayingOpen == true)
        {
            _boundVm.IsNowPlayingOpen = false;
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        WindowAppearance.Apply(this, !App.IsLightTheme);

        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(OnWindowMessage);

        // 任务栏缩略图要窗口句柄，挂在这里之后开关和封面就能往里推了。
        TaskbarThumbnail.Attach(handle);
    }

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private static IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmGetMinMaxInfo) return IntPtr.Zero;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var work = info.rcWork;
                var full = info.rcMonitor;
                var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                mmi.ptMaxPosition.X = Math.Abs(work.Left - full.Left);
                mmi.ptMaxPosition.Y = Math.Abs(work.Top - full.Top);
                mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
                mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);
                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        WindowAppearance.Apply(this);
    }

    /// <summary>
    /// 仅在主窗口切回前台时检查一次剪贴板：识别到新的有效 DR1 口令即弹出导入预览，
    /// 不挂全局常驻监听，同一条口令或程序自己刚复制的口令不重复打扰。
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        TryPromptClipboardShareCode();
    }

    private void TryPromptClipboardShareCode()
    {
        if (!IsLoaded || _isPromptingShareCode || OwnedWindows.Count > 0 || _boundVm is null) return;

        string clip;
        try
        {
            if (!Clipboard.ContainsText()) return;
            clip = Clipboard.GetText();
        }
        catch
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(clip) || !clip.Contains(WorkPackService.ShareCodePrefix, StringComparison.Ordinal))
            return;

        var key = clip.Trim();
        if (string.Equals(key, _lastHandledShareCode, StringComparison.Ordinal)) return;

        if (!WorkPackService.TryParseShareCode(key, out _, out _)) return;

        _lastHandledShareCode = key;
        _isPromptingShareCode = true;

        var library = _boundVm.Library;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            try
            {
                await library.OpenDetectedShareCodeAsync(key);
            }
            finally
            {
                _isPromptingShareCode = false;
            }
        });
    }

    /// <summary>
    /// 点右上角叉不等于退出。先把三条路问清楚，免得用户以为关了、
    /// 结果壁纸还在放，任务栏里也没有窗口。
    /// </summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowClose)
        {
            DetachViewModel();
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;

        // 不能在 Closing 里再同步关一次窗，WPF 会当成关闭期间的操作抛异常。
        Dispatcher.BeginInvoke(new Action(AskExit));
    }

    private void AskExit()
    {
        var runtime = App.Runtime;
        if (runtime is not null)
        {
            switch (runtime.Settings.CloseBehavior)
            {
                case WindowCloseBehavior.MinimizeToTray:
                    HideToTray();
                    return;

                case WindowCloseBehavior.Exit:
                    _allowClose = true;
                    Close();
                    return;
            }
        }

        var choice = ExitConfirmWindow.Ask(this, out var remember);
        if (remember && runtime is not null && choice is ExitChoice.Tray or ExitChoice.Exit)
        {
            var updated = runtime.Settings.Clone();
            updated.CloseBehavior = choice == ExitChoice.Tray
                ? WindowCloseBehavior.MinimizeToTray
                : WindowCloseBehavior.Exit;
            runtime.UpdateSettings(updated);
        }

        switch (choice)
        {
            case ExitChoice.Exit:
                _allowClose = true;
                Close();
                break;

            case ExitChoice.Tray:
                HideToTray();
                break;
        }
    }

    /// <summary>窗口真要关了，先把界面和运行时的连接断掉，免得往已经关掉的窗口上推状态。</summary>
    private void DetachViewModel()
    {
        _dragLeaveTimer?.Stop();
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        _toastCts = null;

        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm.ShowEditor.PropertyChanged -= OnShowEditorPropertyChanged;
            _boundVm = null;
        }
        if (DataContext is MainViewModel viewModel) viewModel.Detach();
    }

    public void HideToTray()
    {
        Hide();
        WindowState = WindowState.Minimized;
        App.Tray?.NotifyHidden();
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>真的退出。托盘菜单也走这里，不弹二次确认。</summary>
    public void Exit()
    {
        _allowClose = true;
        Close();
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeClicked(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    /// <summary>样式包带来的背景图。传 null 就撤掉，回到纯色背景。</summary>
    public void ApplyBackdrop(string? imagePath)
    {
        var backdrop = App.LoadSafeThemeBitmap(
            imagePath,
            maxDecodeSide: 1280,
            ThemePackageStore.MaxBackgroundDimension,
            ThemePackageStore.MaxBackgroundBytes);
        if (backdrop is null)
        {
            Backdrop.Visibility = Visibility.Collapsed;
            BackdropScrim.Visibility = Visibility.Collapsed;
            BackdropBrush.ImageSource = null;
            return;
        }

        BackdropBrush.ImageSource = backdrop;
        Backdrop.Visibility = Visibility.Visible;
        BackdropScrim.Visibility = Visibility.Visible;
    }

    /// <summary>换主题时把标题栏也刷过来，不然窗口顶上一块黑。</summary>
    public void ApplyTitleBarTheme(bool dark) => WindowAppearance.Apply(this, dark);

    // ============ 拖拽导入作品包（.drpack / .json）或本地视频/图片/网页 ============

    private CancellationTokenSource? _toastCts;
    private DispatcherTimer? _dragLeaveTimer;

    private enum DropKind { None, Pack, Media }

    private void CancelPendingDragHide() => _dragLeaveTimer?.Stop();

    private void ScheduleDragHide()
    {
        if (_dragLeaveTimer is null)
        {
            _dragLeaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _dragLeaveTimer.Tick += (_, _) =>
            {
                _dragLeaveTimer?.Stop();
                DropOverlay.Visibility = Visibility.Collapsed;
            };
        }
        _dragLeaveTimer.Stop();
        _dragLeaveTimer.Start();
    }

    private void OnWindowDragEnter(object sender, DragEventArgs e)
    {
        CancelPendingDragHide();
        var (kind, file) = ExtractDroppedFile(e.Data);
        var title = ResolveDropTitle(kind);
        if (kind == DropKind.None || file is null || title is null) return;

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        DropTitleText.Text = title;
        DropFileText.Text = Path.GetFileName(file);
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        CancelPendingDragHide();
        var (kind, file) = ExtractDroppedFile(e.Data);
        var title = ResolveDropTitle(kind);
        if (kind == DropKind.None || file is null || title is null)
        {
            e.Effects = DragDropEffects.None;
            DropOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        DropTitleText.Text = title;
        DropFileText.Text = Path.GetFileName(file);
        DropOverlay.Visibility = Visibility.Visible;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        // 不用坐标边界判断：若资源管理器重叠盖在主窗口上方，鼠标拖回资源管理器时坐标仍在主窗口矩形内。
        // 改用 80ms 防抖隐藏：窗口内跨子控件会立刻被下一次 DragOver 取消，真离开窗口或松手取消后必定收起浮层。
        ScheduleDragHide();
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        CancelPendingDragHide();
        DropOverlay.Visibility = Visibility.Collapsed;
        var (kind, file) = ExtractDroppedFile(e.Data);
        if (kind == DropKind.None || file is null || ResolveDropTitle(kind) is null) return;

        e.Handled = true;

        // 1. 拖入作品包、演出包、网页壁纸包：先让拖拽状态结束，再弹出信息确认窗。
        if (kind == DropKind.Pack)
        {
            if (DataContext is MainViewModel mainVm)
            {
                var packPath = file;
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    try
                    {
                        if (PackageImportConfirm.IsShowPack(packPath))
                            PackageImportConfirm.ImportConfirmedShow(this, packPath);
                        else
                            await mainVm.Library.ImportDroppedPackFileAsync(packPath);
                    }
                    catch (Exception ex)
                    {
                        ConfirmWindow.Alert(this, "导入失败", ex.Message);
                    }
                });
            }
            return;
        }

        // 2. 拖入 .drweb：先确认包信息，再按当前页面配壁纸。
        if (PackageImportConfirm.IsWebPack(file))
        {
            try
            {
                var imported = PackageImportConfirm.PrepareUserWebPack(this, file);
                if (imported is null) return;
                file = imported;
            }
            catch (Exception ex)
            {
                ShowDropToast($"导入 .drweb 失败：{ex.Message}");
                return;
            }
        }

        var (type, resolvedPath, projectTitle) = WallpaperSource.ResolveSelection(file);
        var displayName = string.IsNullOrWhiteSpace(projectTitle)
            ? Path.GetFileName(resolvedPath)
            : projectTitle;
        if (DataContext is MainViewModel vm &&
            vm.CurrentPage is LibraryViewModel &&
            vm.Library.SelectedWork is not null)
        {
            vm.Library.AssignDroppedMedia(resolvedPath, type);
            return;
        }

        var runtime = App.Runtime;
        if (type == SceneResourceType.Video && !MpvLibrary.IsAvailable())
        {
            ShowDropToast("视频引擎缺失，请重新安装次元电台");
            return;
        }

        if (runtime is null)
        {
            ShowDropToast("壁纸后端还没准备好");
            return;
        }

        var deskTitle = !string.IsNullOrWhiteSpace(projectTitle)
            ? projectTitle
            : WallpaperSource.ResolveDisplayTitle(resolvedPath);

        try
        {
            // 壁纸中心和设置页：拖进来的壁纸直接落成桌面默认场景。
            if (DataContext is MainViewModel pageVm &&
                pageVm.CurrentPage is WallpaperCenterViewModel or SettingsViewModel)
            {
                var error = await runtime.SetDefaultSceneAsync(resolvedPath, type, deskTitle);
                if (error is not null)
                {
                    ShowDropToast(error);
                    return;
                }

                if (pageVm.CurrentPage is SettingsViewModel settings)
                {
                    settings.DefaultScenePath = resolvedPath;
                    settings.DefaultSceneTitle = deskTitle;
                    settings.DefaultSceneNotice = $"已设为「{deskTitle}」";
                }
                else if (pageVm.WallpaperCenter.RefreshLocalCommand.CanExecute(null))
                {
                    await pageVm.WallpaperCenter.RefreshLocalCommand.ExecuteAsync(null);
                }

                ShowDropToast($"已将「{displayName}」设为桌面默认场景");
                return;
            }

            // 首页、正在播放、演出页、扩展中心：有歌就配当前歌曲，没歌就落成桌面默认场景。
            if (runtime.State.TrackId is null)
            {
                var error = await runtime.SetDefaultSceneAsync(resolvedPath, type, deskTitle);
                ShowDropToast(error ?? $"已将「{displayName}」设为桌面默认场景");
                return;
            }

            var workName = await runtime.AssignWallpaperToCurrentTrackAsync(resolvedPath, type);
            ShowDropToast($"已将「{displayName}」设为「{workName}」壁纸");
        }
        catch (Exception ex)
        {
            ShowDropToast(ex.Message);
        }
    }

    /// <summary>按当前停留的页面决定是否接受拖放以及浮层标题；返回 null 表示当前页不接受该类型文件。</summary>
    private string? ResolveDropTitle(DropKind kind)
    {
        if (kind == DropKind.Pack) return "松手导入作品包或演出包";
        if (kind != DropKind.Media || DataContext is not MainViewModel vm) return null;

        var page = vm.CurrentPage;
        if (page is LibraryViewModel)
        {
            if (vm.Library.SelectedWork is not { } workItem) return null;
            return vm.Library.SelectedScene is { } scene
                ? $"松手设为场景「{scene.Name}」的素材"
                : $"松手为「{workItem.Work.Name}」新建场景";
        }

        if (page is WallpaperCenterViewModel)
            return "松手导入并设为桌面壁纸";

        if (page is SettingsViewModel)
            return "松手设为桌面默认场景";

        if (page is DashboardViewModel or NowPlayingViewModel or ShowViewModel or PluginCenterViewModel)
            return App.Runtime?.State.TrackId is null
                ? "松手设为桌面默认场景"
                : "松手设为当前歌曲的壁纸";

        return null;
    }

    private static (DropKind Kind, string? Path) ExtractDroppedFile(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop)) return (DropKind.None, null);
        if (data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return (DropKind.None, null);

        var first = files[0];
        if (Directory.Exists(first))
        {
            var projectJson = Path.Combine(first, "project.json");
            return File.Exists(projectJson) ? (DropKind.Media, projectJson) : (DropKind.None, null);
        }

        if (!File.Exists(first)) return (DropKind.None, null);

        if (string.Equals(Path.GetFileName(first), "project.json", StringComparison.OrdinalIgnoreCase))
            return (DropKind.Media, first);

        var ext = Path.GetExtension(first).ToLowerInvariant();
        if (ext is ".drpack" or ".json" or ".drshow") return (DropKind.Pack, first);

        if (ext is ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi" or ".wmv"
            or ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif"
            or ".html" or ".htm" or ".drweb")
            return (DropKind.Media, first);

        return (DropKind.None, null);
    }

    /// <summary>右下角弹出轻量反馈气泡，2.8 秒后自动淡出收回。</summary>
    public void ShowToast(string message) => ShowDropToast(message);

    private async void ShowDropToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        DropToastText.Text = message;
        DropToast.Visibility = Visibility.Visible;
        DropToast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
        DropToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });

        try
        {
            await Task.Delay(2800, token);
            var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut };
            fadeOut.Completed += (_, _) =>
            {
                if (!token.IsCancellationRequested) DropToast.Visibility = Visibility.Collapsed;
            };
            DropToast.BeginAnimation(OpacityProperty, fadeOut);
            DropToastSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 8, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
        }
        catch (OperationCanceledException)
        {
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int cbSize;
        public RectNative rcMonitor;
        public RectNative rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointNative ptReserved;
        public PointNative ptMaxSize;
        public PointNative ptMaxPosition;
        public PointNative ptMinTrackSize;
        public PointNative ptMaxTrackSize;
    }
}
