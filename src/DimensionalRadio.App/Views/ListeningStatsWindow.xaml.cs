using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Storage;
using DimensionalRadio.Core.Wallpaper;
using Microsoft.Win32;

namespace DimensionalRadio.App.Views;

/// <summary>纯本地听歌足迹统计窗，并支持一键生成分享海报卡片（复制剪贴板 / 保存 PNG）。</summary>
public partial class ListeningStatsWindow : Window
{
    private readonly LibraryStore _library;
    private readonly ImageSource? _fallbackCover;
    private LibraryStore.ListeningStatsReport? _current;
    private string _rangeLabel = "近 30 天";

    public ListeningStatsWindow(LibraryStore library, ImageSource? fallbackCover = null)
    {
        InitializeComponent();
        _library = library;
        _fallbackCover = fallbackCover;
        Loaded += (_, _) => Reload();
    }

    private void Reload()
    {
        if (!IsLoaded) return;

        int? days = null;
        if (Range7Radio.IsChecked == true)
        {
            days = 7;
            _rangeLabel = "近 7 天";
        }
        else if (Range30Radio.IsChecked == true)
        {
            days = 30;
            _rangeLabel = "近 30 天";
        }
        else
        {
            _rangeLabel = "全部记录";
        }

        var report = _library.GetListeningStats(days);
        _current = report;

        TotalPlaysText.Text = report.TotalPlays.ToString();
        UniqueTracksText.Text = report.UniqueTracks.ToString();
        UniqueArtistsText.Text = report.UniqueArtists.ToString();
        UniqueWorksText.Text = report.UniqueWorks.ToString();

        if (report.TotalPlays == 0)
        {
            SummaryHintText.Text = string.Empty;
        }
        else
        {
            var hourText = report.PeakHour >= 0
                ? $"最常听 {FormatPeakLabel(report.PeakHour)}（{report.PeakHour:00}:00）"
                : string.Empty;
            var dayText = $"活跃 {report.ActiveDays} 天";
            SummaryHintText.Text = string.IsNullOrEmpty(hourText) ? dayText : $"{dayText} · {hourText}";
        }

        PopulateTracks(report);
        PopulateNameList(TopWorksPanel, EmptyWorksText, report.TopWorks);
        PopulateNameList(TopArtistsPanel, EmptyArtistsText, report.TopArtists);
    }

    private void PopulateTracks(LibraryStore.ListeningStatsReport report)
    {
        TopTracksPanel.Children.Clear();
        EmptyTracksText.Visibility = report.TopTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (report.TopTracks.Count == 0) return;

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.SkyBlue;
        var muted = TryFindResource("MutedBrush") as Brush ?? Brushes.Gray;
        var text = TryFindResource("TextBrush") as Brush ?? Brushes.White;
        var maxCount = Math.Max(1, report.TopTracks[0].PlayCount);

        for (var i = 0; i < report.TopTracks.Count; i++)
        {
            var item = report.TopTracks[i];
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var rank = new TextBlock
            {
                Text = $"{i + 1}",
                FontSize = 13,
                FontWeight = i < 3 ? FontWeights.Bold : FontWeights.Normal,
                Foreground = i < 3 ? accent : muted,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(rank, 0);
            row.Children.Add(rank);

            var info = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            info.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = text,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var sub = string.IsNullOrWhiteSpace(item.WorkName)
                ? item.Artist
                : $"{item.Artist} · {item.WorkName}";
            info.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 11,
                Foreground = muted,
                Margin = new Thickness(0, 1, 0, 3),
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var ratio = Math.Clamp((double)item.PlayCount / maxCount, 0.08, 1.0);
            var barTrack = new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            barTrack.Child = new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = accent,
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 180 * ratio
            };
            info.Children.Add(barTrack);

            Grid.SetColumn(info, 1);
            row.Children.Add(info);

            var countText = new TextBlock
            {
                Text = $"{item.PlayCount} 次",
                FontSize = 12,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(countText, 2);
            row.Children.Add(countText);

            TopTracksPanel.Children.Add(row);
        }
    }

    private void PopulateNameList(StackPanel panel, TextBlock emptyText, IReadOnlyList<LibraryStore.ListeningNameRank> items)
    {
        panel.Children.Clear();
        emptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count == 0) return;

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.SkyBlue;
        var muted = TryFindResource("MutedBrush") as Brush ?? Brushes.Gray;
        var text = TryFindResource("TextBrush") as Brush ?? Brushes.White;

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var rank = new TextBlock
            {
                Text = $"{i + 1}",
                FontSize = 12,
                FontWeight = i == 0 ? FontWeights.Bold : FontWeights.Normal,
                Foreground = i == 0 ? accent : muted,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(rank, 0);
            row.Children.Add(rank);

            var name = new TextBlock
            {
                Text = item.Name,
                FontSize = 12.5,
                Foreground = text,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);

            var count = new TextBlock
            {
                Text = $"{item.PlayCount} 次",
                FontSize = 11.5,
                Foreground = muted,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(count, 2);
            row.Children.Add(count);

            panel.Children.Add(row);
        }
    }

    private static string FormatPeakLabel(int hour) => hour switch
    {
        >= 0 and < 5 => "深夜电台",
        >= 5 and < 9 => "晨间电波",
        >= 9 and < 12 => "上午时光",
        >= 12 and < 14 => "午间小憩",
        >= 14 and < 18 => "午后电波",
        >= 18 and < 22 => "晚间放松",
        _ => "夜猫时刻"
    };

    private ImageSource? ResolveSpotlightCover(LibraryStore.FavoriteWorkSpotlight? work)
    {
        if (work is { SceneResourcePath: { Length: > 0 } resourcePath } && File.Exists(resourcePath))
        {
            try
            {
                if (work.SceneResourceType == SceneResourceType.Image)
                    return LoadPosterImage(resourcePath, 640);

                var thumbPath = ThumbnailCachePath(resourcePath);
                if (File.Exists(thumbPath))
                    return LoadPosterImage(thumbPath, 640);

                if (work.SceneResourceType == SceneResourceType.Web)
                {
                    var previewPath = WeWebProject.TryLoad(resourcePath)?.PreviewFullPath;
                    if (previewPath is not null && File.Exists(previewPath))
                        return LoadPosterImage(previewPath, 640);
                }
                else if (work.SceneResourceType == SceneResourceType.Video)
                {
                    if (ShellVideoInfo.TryGetThumbnail(resourcePath, 640, 360) is { } frame)
                        return frame;
                }
            }
            catch (Exception ex)
            {
                RadioLog.Warn($"听歌足迹海报加载作品封面失败：{resourcePath}", ex);
            }
        }

        return _fallbackCover;
    }

    private static string ThumbnailCachePath(string resourcePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(resourcePath.ToLowerInvariant()));
        return System.IO.Path.Combine(AppPaths.ThumbnailDirectory, $"video-{Convert.ToHexString(hash, 0, 8).ToLowerInvariant()}.jpg");
    }

    private static ImageSource? LoadPosterImage(string path, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private BitmapSource RenderShareCard(LibraryStore.ListeningStatsReport report)
    {
        const int width = 900;
        const int height = 1280;

        var accentColor = (TryFindResource("AccentBrush") as SolidColorBrush)?.Color
                          ?? Color.FromRgb(0x7D, 0xD3, 0xFC);
        var accentBrush = new SolidColorBrush(accentColor);
        var accentSoftBrush = new SolidColorBrush(Color.FromArgb(0x28, accentColor.R, accentColor.G, accentColor.B));
        var white = new SolidColorBrush(Color.FromRgb(0xF5, 0xF7, 0xFF));
        var sub = new SolidColorBrush(Color.FromRgb(0xA9, 0xB3, 0xCB));
        var cardBg = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
        var cardBorder = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));

        var cover = ResolveSpotlightCover(report.FavoriteWork);

        var canvas = new Grid { Width = width, Height = height };
        canvas.Background = new LinearGradientBrush(
            Color.FromRgb(0x0A, 0x0D, 0x16),
            Color.FromRgb(0x12, 0x18, 0x29),
            new Point(0, 0),
            new Point(1, 1));

        // 柔和封面氛围底图 + 暗化遮罩
        if (cover is not null)
        {
            var backdrop = new Grid
            {
                Height = 480,
                VerticalAlignment = VerticalAlignment.Top,
                ClipToBounds = true
            };
            backdrop.Children.Add(new Image
            {
                Source = cover,
                Stretch = Stretch.UniformToFill,
                Opacity = 0.24
            });
            backdrop.Children.Add(new Border
            {
                Background = new LinearGradientBrush(
                    new GradientStopCollection
                    {
                        new(Color.FromArgb(0x55, 0x0A, 0x0D, 0x16), 0.0),
                        new(Color.FromArgb(0xB8, 0x0A, 0x0D, 0x16), 0.62),
                        new(Color.FromArgb(0xFF, 0x0C, 0x10, 0x1C), 1.0)
                    },
                    new Point(0, 0),
                    new Point(0, 1))
            });
            canvas.Children.Add(backdrop);
        }

        // 极光晕染
        canvas.Children.Add(new Ellipse
        {
            Width = 640,
            Height = 640,
            Margin = new Thickness(0, -260, -180, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Fill = new RadialGradientBrush(
                Color.FromArgb(0x52, accentColor.R, accentColor.G, accentColor.B),
                Color.FromArgb(0x00, accentColor.R, accentColor.G, accentColor.B))
        });
        canvas.Children.Add(new Ellipse
        {
            Width = 560,
            Height = 560,
            Margin = new Thickness(-220, 0, 0, -220),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Fill = new RadialGradientBrush(
                Color.FromArgb(0x38, 0x8B, 0x5C, 0xF6),
                Color.FromArgb(0x00, 0x8B, 0x5C, 0xF6))
        });

        // 极细外框装帧
        canvas.Children.Add(new Border
        {
            Margin = new Thickness(24),
            CornerRadius = new CornerRadius(26),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        });

        var content = new StackPanel { Margin = new Thickness(62, 58, 62, 52) };

        // 顶栏：品牌标题 + 日期胶囊
        var header = new Grid { Margin = new Thickness(0, 0, 0, 30) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(new Border
        {
            Width = 8,
            Height = 30,
            CornerRadius = new CornerRadius(4),
            Background = accentBrush,
            Margin = new Thickness(0, 0, 14, 0)
        });
        brand.Children.Add(new TextBlock
        {
            Text = "次元电台 · 听歌足迹",
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            Foreground = white,
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(brand);

        var datePill = new Border
        {
            Background = cardBg,
            BorderBrush = cardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 7, 16, 7),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{_rangeLabel}  ·  {DateTime.Now:yyyy.MM.dd}",
                FontSize = 17,
                Foreground = sub
            }
        };
        Grid.SetColumn(datePill, 1);
        header.Children.Add(datePill);
        content.Children.Add(header);

        // 主推高光卡：优先展示「最爱作品」封面档案卡，无关联作品时降级为「单曲最爱」
        if (report.FavoriteWork is { } fav)
        {
            var pct = report.TotalPlays > 0 ? (int)Math.Round(fav.PlayCount * 100.0 / report.TotalPlays) : 0;
            content.Children.Add(BuildSpotlightCard(
                badgeText: "最爱作品",
                title: fav.Name,
                originalSub: !string.IsNullOrWhiteSpace(fav.OriginalName) &&
                             !string.Equals(fav.OriginalName, fav.Name, StringComparison.OrdinalIgnoreCase)
                    ? fav.OriginalName
                    : string.Empty,
                statsLine: $"共听 {fav.PlayCount} 次（占本阶段 {pct}%） · 听过 {fav.UniqueTrackCount} 首曲目",
                detailLine: string.IsNullOrWhiteSpace(fav.TopTrackTitle) ? string.Empty : $"代表曲目《{fav.TopTrackTitle}》",
                ratio: report.TotalPlays > 0 ? (double)fav.PlayCount / report.TotalPlays : 0,
                cover: cover,
                accentColor: accentColor,
                accentBrush: accentBrush,
                white: white,
                sub: sub));
        }
        else if (report.TopTracks.Count > 0)
        {
            var top = report.TopTracks[0];
            var pct = report.TotalPlays > 0 ? (int)Math.Round(top.PlayCount * 100.0 / report.TotalPlays) : 0;
            content.Children.Add(BuildSpotlightCard(
                badgeText: "单曲最爱",
                title: top.Title,
                originalSub: string.IsNullOrWhiteSpace(top.Artist) ? string.Empty : top.Artist,
                statsLine: $"共听 {top.PlayCount} 次（占本阶段 {pct}%）",
                detailLine: string.IsNullOrWhiteSpace(top.WorkName) ? string.Empty : $"关联作品《{top.WorkName}》",
                ratio: report.TotalPlays > 0 ? (double)top.PlayCount / report.TotalPlays : 0,
                cover: cover,
                accentColor: accentColor,
                accentBrush: accentBrush,
                white: white,
                sub: sub));
        }

        // 四联核心指标
        var statsGrid = new Grid { Margin = new Thickness(0, 0, 0, 30) };
        for (var c = 0; c < 4; c++)
            statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var statItems = new (string Label, string Value, string Unit, Brush Brush)[]
        {
            ("累计听歌", $"{report.TotalPlays}", "次", accentBrush),
            ("听过曲目", $"{report.UniqueTracks}", "首", white),
            ("常听歌手", $"{report.UniqueArtists}", "位", white),
            ("关联作品", $"{report.UniqueWorks}", "部", white)
        };
        for (var i = 0; i < statItems.Length; i++)
        {
            var margin = i < statItems.Length - 1 ? new Thickness(0, 0, 12, 0) : new Thickness(0);
            var tile = BuildPosterStat(statItems[i].Label, statItems[i].Value, statItems[i].Unit, statItems[i].Brush, sub, margin);
            Grid.SetColumn(tile, i);
            statsGrid.Children.Add(tile);
        }
        content.Children.Add(statsGrid);

        // 常听曲目 TOP 5
        if (report.TopTracks.Count > 0)
        {
            var listHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 14) };
            listHeader.Children.Add(new TextBlock
            {
                Text = "常听曲目",
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Foreground = white
            });
            listHeader.Children.Add(new TextBlock
            {
                Text = $"TOP {Math.Min(5, report.TopTracks.Count)}",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = accentBrush,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(10, 0, 0, 3)
            });
            content.Children.Add(listHeader);

            var listCard = new Border
            {
                Background = cardBg,
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(20),
                Padding = new Thickness(26, 22, 26, 10),
                Margin = new Thickness(0, 0, 0, 28)
            };
            var listStack = new StackPanel();
            var maxTrackPlays = Math.Max(1, report.TopTracks[0].PlayCount);
            var count = Math.Min(5, report.TopTracks.Count);

            for (var i = 0; i < count; i++)
            {
                var t = report.TopTracks[i];
                var r = new Grid { Margin = new Thickness(0, 0, 0, 16) };
                r.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
                r.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                r.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var rankBadge = new Border
                {
                    Width = 32,
                    Height = 32,
                    CornerRadius = new CornerRadius(9),
                    Background = i < 3 ? accentSoftBrush : new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = $"{i + 1}",
                        FontSize = 17,
                        FontWeight = FontWeights.Bold,
                        Foreground = i < 3 ? accentBrush : sub,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                r.Children.Add(rankBadge);

                var trackInfo = new StackPanel { Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
                trackInfo.Children.Add(new TextBlock
                {
                    Text = t.Title,
                    FontSize = 20,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = white,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                var meta = string.IsNullOrWhiteSpace(t.WorkName) ? t.Artist : $"{t.Artist}  ·  《{t.WorkName}》";
                trackInfo.Children.Add(new TextBlock
                {
                    Text = meta,
                    FontSize = 15,
                    Foreground = sub,
                    Margin = new Thickness(0, 2, 0, 6),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var ratio = Math.Clamp((double)t.PlayCount / maxTrackPlays, 0.08, 1.0);
                trackInfo.Children.Add(new Border
                {
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)),
                    Child = new Border
                    {
                        Height = 4,
                        CornerRadius = new CornerRadius(2),
                        Background = i == 0 ? accentBrush : new SolidColorBrush(Color.FromArgb(0xB8, accentColor.R, accentColor.G, accentColor.B)),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Width = 520 * ratio
                    }
                });
                Grid.SetColumn(trackInfo, 1);
                r.Children.Add(trackInfo);

                var cnt = new TextBlock
                {
                    Text = $"{t.PlayCount} 次",
                    FontSize = 18,
                    FontWeight = i == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = i == 0 ? accentBrush : sub,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(cnt, 2);
                r.Children.Add(cnt);

                listStack.Children.Add(r);
            }
            listCard.Child = listStack;
            content.Children.Add(listCard);
        }

        // 底部画像胶囊条
        var tagRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        if (report.ActiveDays > 0)
            tagRow.Children.Add(BuildPosterTag($"活跃 {report.ActiveDays} 天", cardBg, cardBorder, sub));
        if (report.PeakHour >= 0)
            tagRow.Children.Add(BuildPosterTag($"{FormatPeakLabel(report.PeakHour)}（{report.PeakHour:00}:00）", cardBg, cardBorder, sub));
        if (report.TopArtists.Count > 0)
            tagRow.Children.Add(BuildPosterTag($"最常听：{report.TopArtists[0].Name}", cardBg, cardBorder, sub));

        if (tagRow.Children.Count > 0)
            content.Children.Add(tagRow);

        canvas.Children.Add(content);

        canvas.Children.Add(new TextBlock
        {
            Text = "Dimensional Radio  ·  本地听歌足迹",
            FontSize = 16,
            Foreground = new SolidColorBrush(Color.FromArgb(0x88, 0xA9, 0xB3, 0xCB)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 44)
        });

        canvas.Measure(new Size(width, height));
        canvas.Arrange(new Rect(0, 0, width, height));
        canvas.UpdateLayout();

        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(canvas);
        bmp.Freeze();
        return bmp;
    }

    private static Border BuildSpotlightCard(
        string badgeText,
        string title,
        string originalSub,
        string statsLine,
        string detailLine,
        double ratio,
        ImageSource? cover,
        Color accentColor,
        Brush accentBrush,
        Brush white,
        Brush sub)
    {
        var hero = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x20, accentColor.R, accentColor.G, accentColor.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x5A, accentColor.R, accentColor.G, accentColor.B)),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(22),
            Padding = new Thickness(24),
            Margin = new Thickness(0, 0, 0, 26)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(276) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // 左侧封面框（有图铺满，无图显示渐变与唱片图标）
        var coverBox = new Border
        {
            Width = 276,
            Height = 172,
            CornerRadius = new CornerRadius(14),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };

        var coverLayers = new Grid();
        if (cover is not null)
        {
            coverBox.Background = new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
        }
        else
        {
            coverBox.Background = new LinearGradientBrush(
                Color.FromArgb(0x66, accentColor.R, accentColor.G, accentColor.B),
                Color.FromRgb(0x16, 0x1B, 0x2E),
                new Point(0, 0),
                new Point(1, 1));
            coverLayers.Children.Add(new Ellipse
            {
                Width = 84,
                Height = 84,
                Stroke = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            coverLayers.Children.Add(new Ellipse
            {
                Width = 20,
                Height = 20,
                Fill = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        coverLayers.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 4, 10, 4),
            Background = accentBrush,
            Child = new TextBlock
            {
                Text = badgeText,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x0B, 0x0F, 0x1A))
            }
        });
        coverBox.Child = coverLayers;
        grid.Children.Add(coverBox);

        // 右侧作品档案信息
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            Foreground = white,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 76,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(originalSub))
        {
            info.Children.Add(new TextBlock
            {
                Text = originalSub,
                FontSize = 15,
                Foreground = sub,
                Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        info.Children.Add(new TextBlock
        {
            Text = statsLine,
            FontSize = 16,
            Foreground = accentBrush,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(detailLine))
        {
            info.Children.Add(new TextBlock
            {
                Text = detailLine,
                FontSize = 15,
                Foreground = sub,
                Margin = new Thickness(0, 5, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        info.Children.Add(new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 14, 0, 0),
            Child = new Border
            {
                Height = 5,
                CornerRadius = new CornerRadius(2.5),
                Background = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 420 * Math.Clamp(ratio, 0.08, 1.0)
            }
        });

        Grid.SetColumn(info, 2);
        grid.Children.Add(info);
        hero.Child = grid;
        return hero;
    }

    private static Border BuildPosterStat(string label, string value, string unit, Brush valueBrush, Brush subBrush, Thickness margin)
    {
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(20, 16, 18, 16),
            Margin = margin
        };
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = label, FontSize = 16, Foreground = subBrush });
        var numRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        numRow.Children.Add(new TextBlock { Text = value, FontSize = 34, FontWeight = FontWeights.Bold, Foreground = valueBrush });
        numRow.Children.Add(new TextBlock { Text = unit, FontSize = 16, Foreground = subBrush, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(5, 0, 0, 5) });
        sp.Children.Add(numRow);
        border.Child = sp;
        return border;
    }

    private static Border BuildPosterTag(string text, Brush bg, Brush border, Brush fg) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(14),
        Padding = new Thickness(16, 7, 16, 7),
        Margin = new Thickness(6, 0, 6, 8),
        Child = new TextBlock { Text = text, FontSize = 16, Foreground = fg }
    };

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        var all = _library.GetListeningStats(null);
        if (all.TotalPlays == 0)
        {
            StatusText.Text = "当前没有可清理的听歌记录";
            return;
        }

        if (!ConfirmWindow.Show(
                this,
                "清理听歌足迹",
                "将清空本机保存的所有听歌历史记录，不影响曲库、作品与壁纸场景。确认清理吗？",
                "清理"))
        {
            return;
        }

        var removed = _library.ClearPlayHistory();
        Reload();
        StatusText.Text = $"已清理 {removed} 条听歌记录";
    }

    private void OnCopyCardClick(object sender, RoutedEventArgs e)
    {
        if (_current is null || _current.TotalPlays == 0)
        {
            StatusText.Text = "当前时间段暂无记录，先听几首歌再来生成卡片吧";
            return;
        }
        try
        {
            var bmp = RenderShareCard(_current);
            Clipboard.SetImage(bmp);
            StatusText.Text = "分享卡片已复制到剪贴板";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"复制失败：{FriendlyError.Format(ex)}";
        }
    }

    private void OnSaveCardClick(object sender, RoutedEventArgs e)
    {
        if (_current is null || _current.TotalPlays == 0)
        {
            StatusText.Text = "当前时间段暂无记录，先听几首歌再来生成卡片吧";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "保存听歌足迹分享卡片",
            Filter = "PNG 图片 (*.png)|*.png",
            DefaultExt = ".png",
            FileName = $"次元电台-听歌足迹-{DateTime.Now:yyyyMMdd}.png"
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var bmp = RenderShareCard(_current);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(dialog.FileName);
            encoder.Save(fs);
            StatusText.Text = $"已保存：{System.IO.Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存失败：{FriendlyError.Format(ex)}";
        }
    }

    private void OnRangeChanged(object sender, RoutedEventArgs e) => Reload();

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
