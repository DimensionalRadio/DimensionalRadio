using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.App.Views;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.ViewModels;

/// <summary>详情抽屉里的一行信息，以后加字段直接往这里塞。</summary>
public sealed class WallpaperInfoRow(string label, string value)
{
    public string Label { get; } = label;
    public string Value { get; } = value;
}

/// <summary>右侧详情抽屉的数据：在线条目和本地壁纸统一成一份展示，两边有什么就显示什么。</summary>
public sealed partial class WallpaperDetailVm : ObservableObject, IDisposable
{
    private readonly WallpaperCard? _online;
    private readonly VideoItemVm? _local;
    private IReadOnlyList<WallpaperInfoRow>? _infoRows;

    public WallpaperDetailVm(WallpaperCard card)
    {
        _online = card;
        card.PropertyChanged += OnSourceChanged;
    }

    public WallpaperDetailVm(VideoItemVm item)
    {
        _local = item;
        item.PropertyChanged += OnSourceChanged;
    }

    public WallpaperCard? Online => _online;
    public VideoItemVm? Local => _local;
    public bool IsOnline => _online is not null;
    public bool IsLocal => _local is not null;

    public string Title => _online?.Title ?? _local?.FileName ?? string.Empty;

    public string Subtitle
    {
        get
        {
            if (_online is { } card) return card.AuthorLine;
            if (_local is not { } item) return string.Empty;
            if (item.IsWeb) return item.WebMetaText;

            var date = item.ModifiedLocal > DateTime.MinValue ? $" · {item.ModifiedLocal:yyyy-MM-dd}" : string.Empty;
            return $"本地{item.KindText}{date}";
        }
    }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    public string KindText => _online?.KindText ?? _local?.KindText ?? string.Empty;

    public string KindGlyph => KindText switch
    {
        "图片" => "\uEB9F",
        "网页" => "\uE774",
        _ => "\uE714"
    };

    public string Description => _online?.Description ?? _local?.WebDescription ?? string.Empty;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public ImageSource? Cover => _online?.Thumbnail ?? _local?.Thumbnail;
    public bool HasCover => Cover is not null;

    public IReadOnlyList<string> Tags => _online?.Tags ?? [];
    public bool HasTags => Tags.Count > 0;

    public bool IsExclusive =>
        _online?.IsExclusive == true ||
        _local?.IsExclusive == true;

    public bool IsAiGenerated =>
        _online?.IsAiGenerated == true ||
        _local?.IsAiGenerated == true;

    public bool IsDesktop => _online?.IsDesktop ?? _local?.IsDesktop ?? false;
    public bool ShowDownloadedBadge => _online?.HasLocalFile == true;
    public string DesktopText => _online?.DesktopText ?? _local?.DesktopText ?? "设为桌面";
    public bool CanSetDesktop => _online?.CanSetDesktop ?? _local?.CanOperate ?? false;

    public bool CanPreview => _online is not null || (_local is { IsWeb: false, CanOperate: true });
    public string PreviewText => _online is not null ? "预览" : "播放预览";

    public bool ShowDownload => _online is { } card && !string.IsNullOrWhiteSpace(card.Entry.Download);
    public string DownloadText => _online?.DownloadText ?? string.Empty;
    public bool CanDownload => _online?.CanDownload ?? false;

    public bool ShowSettings => _local?.HasWallpaperSettings == true || _online?.HasWallpaperSettings == true;
    public bool CanOpenSettings => _local?.CanOperate ?? _online?.CanOpenSettings ?? false;

    public bool ShowBindScene => _local is not null;
    public bool CanBindScene => _local?.CanOperate ?? false;

    public bool ShowReveal => _local is not null || _online?.HasLocalFile == true;
    public string RevealPath => _local?.FullPath ?? _online?.LocalPath ?? string.Empty;

    public IReadOnlyList<WallpaperInfoRow> InfoRows => _infoRows ??= BuildInfoRows();

    private IReadOnlyList<WallpaperInfoRow> BuildInfoRows()
    {
        var rows = new List<WallpaperInfoRow>();
        if (_online is { } card)
        {
            var entry = card.Entry;
            rows.Add(new WallpaperInfoRow("类型", card.KindText));
            if (!string.IsNullOrWhiteSpace(entry.Author)) rows.Add(new("作者", entry.Author));
            if (!string.IsNullOrWhiteSpace(entry.Date)) rows.Add(new("日期", entry.Date));
            if (!string.IsNullOrWhiteSpace(entry.Resolution)) rows.Add(new("分辨率", entry.Resolution));
            if (!string.IsNullOrWhiteSpace(card.SizeText)) rows.Add(new("大小", card.SizeText));
            rows.Add(new("状态", card.HasLocalFile ? "已下载" : "未下载"));
            if (!string.IsNullOrWhiteSpace(entry.Id)) rows.Add(new("编号", entry.Id));
            if (card.HasLocalFile && !string.IsNullOrWhiteSpace(card.LocalPath))
                rows.Add(new("本地文件", card.LocalPath));
            return rows;
        }

        if (_local is { } item)
        {
            rows.Add(new("类型", item.KindText));
            if (item.Bytes > 0) rows.Add(new("大小", item.SizeText));
            if (!string.IsNullOrWhiteSpace(item.Resolution)) rows.Add(new("分辨率", item.Resolution));
            if (!string.IsNullOrWhiteSpace(item.DrVidFpsText)) rows.Add(new("帧率", item.DrVidFpsText));
            if (!string.IsNullOrWhiteSpace(item.Duration)) rows.Add(new("时长", item.Duration));
            if (item.ModifiedLocal > DateTime.MinValue)
                rows.Add(new("修改时间", item.ModifiedLocal.ToString("yyyy-MM-dd HH:mm")));
            rows.Add(new("绑定场景", item.IsBound ? string.Join("、", item.BoundScenes) : "未绑定"));
            if (!string.IsNullOrWhiteSpace(item.WebAuthor)) rows.Add(new("作者", item.WebAuthor));
            if (!string.IsNullOrWhiteSpace(item.WebVersion)) rows.Add(new("版本", item.WebVersion));
            if (item.IsAiGenerated) rows.Add(new("生成方式", "AI 辅助生成 · 人工精修"));
            if (!string.IsNullOrWhiteSpace(item.WebWorkshopId)) rows.Add(new("工坊编号", item.WebWorkshopId));

            var location = item.IsWeb
                ? WeWebProject.TryLoad(item.FullPath)?.RootDirectory ?? item.FullPath
                : item.FullPath;
            rows.Add(new("文件位置", location));
        }

        return rows;
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        _infoRows = null;
        OnPropertyChanged(string.Empty);
    }

    public void Dispose()
    {
        if (_online is not null) _online.PropertyChanged -= OnSourceChanged;
        if (_local is not null) _local.PropertyChanged -= OnSourceChanged;
    }
}