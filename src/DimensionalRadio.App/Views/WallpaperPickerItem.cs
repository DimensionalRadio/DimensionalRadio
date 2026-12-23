using System.ComponentModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Models;
using DimensionalRadio.Core.Wallpaper;

namespace DimensionalRadio.App.Views;

/// <summary>选壁纸弹窗里的一行：本地已有的文件，或者壁纸中心仓库里还没下载的在线壁纸。</summary>
public sealed partial class WallpaperPickerItem : ObservableObject
{
    private readonly WallpaperCard? _card;
    private readonly VideoItemVm? _local;
    private ImageSource? _cover;

    public WallpaperPickerItem(VideoItemVm local)
    {
        _local = local;
        _local.PropertyChanged += OnLocalChanged;
    }

    public WallpaperPickerItem(WallpaperCard card, VideoItemVm? local)
    {
        _card = card;
        _local = local;
        if (_local is not null) _local.PropertyChanged += OnLocalChanged;
    }

    public WallpaperCard? Card => _card;
    public VideoItemVm? Local => _local;

    /// <summary>仓库里有这条，但本机还没下，选它得先下载。</summary>
    public bool NeedDownload => _card is not null && _local is null && !_card.HasLocalFile;

    public bool ShowPendingBadge => NeedDownload;
    public bool ShowOtherBadge => _card is not null && !NeedDownload;
    public string StateBadgeText => _card is { IsBuiltIn: true } ? "内置" : NeedDownload ? "未下载" : "已下载";

    public bool HasLocalFile => _local is not null || _card?.HasLocalFile == true;

    public string Title => string.IsNullOrWhiteSpace(_card?.Title) ? _local?.FileName ?? string.Empty : _card.Title;
    public string FullPath => _local?.FullPath ?? _card?.LocalPath ?? string.Empty;

    public SceneResourceType ResourceType
    {
        get
        {
            if (_local is not null) return _local.ResourceType;
            return _card?.Entry.Kind switch
            {
                "web" => SceneResourceType.Web,
                "image" => SceneResourceType.Image,
                _ => SceneResourceType.Video
            };
        }
    }

    public bool IsWeb => ResourceType == SceneResourceType.Web;
    public bool IsImage => ResourceType == SceneResourceType.Image;
    public bool ShowKindBadge => IsWeb || IsImage;
    public string KindBadgeText => IsWeb ? "网页" : "图片";
    public string KindText => IsWeb ? "网页" : IsImage ? "图片" : "视频";

    public ImageSource? Thumbnail => _local?.Thumbnail ?? _cover;
    public string Resolution => _local is { HasResolution: true } ? _local.Resolution : _card?.Entry.Resolution ?? string.Empty;
    public bool HasResolution => !string.IsNullOrWhiteSpace(Resolution);
    public string Duration => _local?.Duration ?? string.Empty;
    public bool HasDuration => !string.IsNullOrWhiteSpace(Duration);

    /// <summary>第二行：本地文件沿用原来的大小/分辨率或作者版本，在线条目给大小和类型。</summary>
    public string MetaText
    {
        get
        {
            if (_local is not null) return _local.CardMetaText;
            if (_card is null) return string.Empty;
            var parts = new List<string>(2);
            if (_card.Entry.SizeBytes > 0) parts.Add(StorageCategoryVm.FormatBytes(_card.Entry.SizeBytes));
            parts.Add(KindText);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>第三行：本地文件给绑定情况，纯在线条目给来源和作者。</summary>
    public string SubText
    {
        get
        {
            if (_local is not null) return _local.BindingText;
            if (_card is null) return string.Empty;
            if (_card.IsBuiltIn) return "随程序内置";
            return string.IsNullOrWhiteSpace(_card.AuthorLine) ? "壁纸中心" : $"壁纸中心 · {_card.AuthorLine}";
        }
    }

    public string SearchText => _card is null
        ? $"{_local?.WebAuthor} {_local?.FullPath}"
        : $"{_card.Title} {_card.Entry.Author} {_card.Entry.Description} {_card.Entry.Id} {_card.Entry.Resolution}";

    /// <summary>封面缩略图按视口加载，离屏或换筛选条件时作废。</summary>
    internal int CoverGeneration;
    internal bool CoverLoading;
    internal bool CoverAttempted;
    internal CancellationTokenSource? CoverCts;

    internal void SetCover(ImageSource? image)
    {
        _cover = image;
        OnPropertyChanged(nameof(Thumbnail));
    }

    /// <summary>行被换掉或窗口关闭时调用：本地条目是窗口共用的，不解绑的话旧行会一直被它挂着。</summary>
    internal void Detach()
    {
        if (_local is not null) _local.PropertyChanged -= OnLocalChanged;
    }

    private void OnLocalChanged(object? sender, PropertyChangedEventArgs e)
    {
        var name = e.PropertyName switch
        {
            nameof(VideoItemVm.CardMetaText) => nameof(MetaText),
            nameof(VideoItemVm.Thumbnail) or nameof(VideoItemVm.Resolution) or nameof(VideoItemVm.Duration)
                or nameof(VideoItemVm.HasResolution) or nameof(VideoItemVm.HasDuration) or nameof(VideoItemVm.BindingText) => e.PropertyName,
            _ => null
        };
        if (name is not null) OnPropertyChanged(name);
    }
}