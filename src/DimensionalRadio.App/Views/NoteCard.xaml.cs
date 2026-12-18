using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DimensionalRadio.App.ViewModels;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 轮换信息框：一行来源标识 + 一条正文 + 署名，按固定间隔换下一条。
/// 数据都从外面传（<see cref="ItemsSource"/> / <see cref="Source"/>），换成一言之类的来源只换数据；
/// 没有条目时整块收起，只有一条时不轮换。
/// </summary>
public partial class NoteCard : UserControl
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly Duration FadeIn = TimeSpan.FromMilliseconds(260);

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(NoteCardSource), typeof(NoteCard),
        new PropertyMetadata(null, (d, _) => ((NoteCard)d).Refresh()));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IReadOnlyList<NoteCardItem>), typeof(NoteCard),
        new PropertyMetadata(null, (d, _) => ((NoteCard)d).Refresh()));

    public static readonly DependencyProperty RotateIntervalProperty = DependencyProperty.Register(
        nameof(RotateInterval), typeof(TimeSpan), typeof(NoteCard),
        new PropertyMetadata(TimeSpan.FromSeconds(15), (d, _) => ((NoteCard)d).SyncTimer(restart: true)));

    public static readonly DependencyProperty SwitchSourceCommandProperty = DependencyProperty.Register(
        nameof(SwitchSourceCommand), typeof(ICommand), typeof(NoteCard),
        new PropertyMetadata(null, (d, e) => ((NoteCard)d).OnSwitchCommandChanged((ICommand?)e.NewValue)));

    private readonly DispatcherTimer _timer = new();
    private readonly List<Border> _dots = [];
    private ICommand? _hookedSwitchCommand;
    private int _index;

    public NoteCard()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Next(restart: false);
        Loaded += (_, _) => SyncTimer();
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, _) => SyncTimer();
        Shell.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            Next(restart: true);
        };
        Shell.MouseRightButtonUp += (_, args) =>
        {
            args.Handled = true;
            ShowDetail();
        };

        // 弹层开着时不轮换，收起后重新计 15 秒。
        DetailPopup.Opened += (_, _) => _timer.Stop();
        DetailPopup.Closed += (_, _) => SyncTimer(restart: true);
    }

    public NoteCardSource? Source
    {
        get => (NoteCardSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public IReadOnlyList<NoteCardItem>? ItemsSource
    {
        get => (IReadOnlyList<NoteCardItem>?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    /// <summary>多久换下一条，默认 15 秒。</summary>
    public TimeSpan RotateInterval
    {
        get => (TimeSpan)GetValue(RotateIntervalProperty);
        set => SetValue(RotateIntervalProperty, value);
    }

    /// <summary>点来源标签时执行的命令；给了且当前可执行时，来源名旁边才亮出切换箭头。</summary>
    public ICommand? SwitchSourceCommand
    {
        get => (ICommand?)GetValue(SwitchSourceCommandProperty);
        set => SetValue(SwitchSourceCommandProperty, value);
    }

    /// <summary>换了歌或来源：退回第一条，重新计时。</summary>
    private void Refresh()
    {
        _index = 0;
        if (DetailPopup.IsOpen) DetailPopup.IsOpen = false;
        Render(animate: false);
        SyncTimer(restart: true);
    }

    private void Next(bool restart)
    {
        if (ItemsSource is not { Count: > 1 } items) return;
        _index = (_index + 1) % items.Count;
        Render(animate: true);

        // 自动轮换按固定节拍走，不重置倒计时；手动点一下才重新计 15 秒。
        if (restart) SyncTimer(restart: true);
    }

    private void Render(bool animate)
    {
        if (ItemsSource is not { Count: > 0 } items)
        {
            Shell.Visibility = Visibility.Collapsed;
            return;
        }

        if (_index >= items.Count) _index = 0;

        var item = items[_index];
        var source = Source;

        Shell.Visibility = Visibility.Visible;
        Shell.Cursor = items.Count > 1 ? Cursors.Hand : Cursors.Arrow;
        Shell.ToolTip = items.Count > 1 ? "点击切换下一条，右键查看全文" : "右键查看全文";
        ApplySourceVisual(SourceName, SourceIcon, source);

        BodyText.Text = item.Text;
        Byline.Text = item.Byline;
        Byline.Visibility = string.IsNullOrWhiteSpace(item.Byline) ? Visibility.Collapsed : Visibility.Visible;
        Credit.Text = source?.Credit ?? string.Empty;
        Credit.Visibility = string.IsNullOrWhiteSpace(source?.Credit) ? Visibility.Collapsed : Visibility.Visible;
        Dots.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        UpdateDots(items.Count, source?.Accent);

        Body.BeginAnimation(OpacityProperty, null);
        if (animate)
        {
            Body.Opacity = 0;
            Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, FadeIn) { EasingFunction = EaseOut });
        }
        else
        {
            Body.Opacity = 1;
        }

        UpdateSwitchAffordance();
    }

    /// <summary>点来源标签：让宿主在可用的来源之间切换；事件吃掉，别再触发整框的"下一条"。</summary>
    private void OnSourceSwitchClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (SwitchSourceCommand is { } command && command.CanExecute(null)) command.Execute(null);
    }

    private void OnSwitchCommandChanged(ICommand? command)
    {
        if (_hookedSwitchCommand is not null) _hookedSwitchCommand.CanExecuteChanged -= OnSwitchCanExecuteChanged;
        _hookedSwitchCommand = command;
        if (command is not null) command.CanExecuteChanged += OnSwitchCanExecuteChanged;
        UpdateSwitchAffordance();
    }

    private void OnSwitchCanExecuteChanged(object? sender, EventArgs e) => UpdateSwitchAffordance();

    /// <summary>来源可切换时才亮箭头和手形光标；不可切换时来源标签退化成普通标识。</summary>
    private void UpdateSwitchAffordance()
    {
        var canSwitch = SwitchSourceCommand?.CanExecute(null) == true;
        SwitchGlyph.Visibility = canSwitch ? Visibility.Visible : Visibility.Collapsed;
        SourceSwitch.Cursor = canSwitch ? Cursors.Hand : Cursors.Arrow;
        SourceSwitch.ToolTip = canSwitch ? "切换来源" : null;
    }

    /// <summary>右键：把当前这条原样全文弹出来，框里被两行截掉的部分在这里能看全。</summary>
    private void ShowDetail()
    {
        if (ItemsSource is not { Count: > 0 } items) return;
        if (_index >= items.Count) _index = 0;

        var item = items[_index];
        var source = Source;
        ApplySourceVisual(DetailSource, DetailIcon, source);
        DetailText.Text = item.FullText ?? item.Text;
        DetailByline.Text = item.Byline;
        DetailByline.Visibility = string.IsNullOrWhiteSpace(item.Byline) ? Visibility.Collapsed : Visibility.Visible;
        var credit = FormatCredit(source);
        DetailCredit.Text = credit;
        DetailCredit.Visibility = string.IsNullOrWhiteSpace(credit) ? Visibility.Collapsed : Visibility.Visible;
        DetailPopup.IsOpen = true;
    }

    /// <summary>弹层底部的出处：维护方署名后面跟站点域名；框里只显示维护方那一半。</summary>
    private static string FormatCredit(NoteCardSource? source)
    {
        if (source is null) return string.Empty;
        if (string.IsNullOrWhiteSpace(source.Credit)) return source.Site ?? string.Empty;
        return string.IsNullOrWhiteSpace(source.Site) ? source.Credit : $"{source.Credit} · {source.Site}";
    }

    /// <summary>来源图标和名字一起换：主卡和弹层共用一套配色。</summary>
    private void ApplySourceVisual(TextBlock label, Image icon, NoteCardSource? source)
    {
        label.Text = source?.Name ?? string.Empty;
        label.Foreground = source?.Accent ?? TryFindResource("AccentBrush") as Brush ?? Brushes.White;
        icon.Source = source?.Icon;
        icon.Visibility = source?.Icon is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateDots(int count, Brush? accent)
    {
        if (_dots.Count != count)
        {
            Dots.Children.Clear();
            _dots.Clear();
            for (var i = 0; i < count; i++)
            {
                var dot = new Border
                {
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(3, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                _dots.Add(dot);
                Dots.Children.Add(dot);
            }
        }

        var active = accent ?? TryFindResource("AccentBrush") as Brush ?? Brushes.White;
        var idle = TryFindResource("MutedBrush") as Brush ?? Brushes.Gray;

        for (var i = 0; i < _dots.Count; i++)
        {
            var current = i == _index;
            _dots[i].Width = current ? 12 : 4;
            _dots[i].Background = current ? active : idle;
            _dots[i].Opacity = current ? 0.95 : 0.32;
        }
    }

    /// <summary>该轮换时就开着计时器；重启只在换数据或换间隔时做，正常轮换不重置倒计时。</summary>
    private void SyncTimer(bool restart = false)
    {
        if (!IsLoaded || !IsVisible || ItemsSource is not { Count: > 1 })
        {
            _timer.Stop();
            return;
        }

        _timer.Interval = RotateInterval > TimeSpan.Zero ? RotateInterval : TimeSpan.FromSeconds(15);
        if (restart)
        {
            _timer.Stop();
            _timer.Start();
        }
        else if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }
}
