using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DimensionalRadio.Core;
using DimensionalRadio.Core.Show;
using DimensionalRadio.Plugins.Shared;

namespace DimensionalRadio.App.ViewModels;

/// <summary>编辑器里的一个图层项，包着 Core 的元素数据，界面改它就等于改场景。</summary>
public sealed partial class ShowElementItem : ObservableObject
{
    private readonly ShowEditorViewModel _owner;

    public ShowElementItem(ShowEditorViewModel owner, ShowSceneElement model)
    {
        _owner = owner;
        Model = model;
    }

    public ShowSceneElement Model { get; }
    public ShowElementKind Kind => Model.Kind;
    public bool SupportsPulse => Kind is ShowElementKind.Cover or ShowElementKind.Spectrum or ShowElementKind.Rectangle
        or ShowElementKind.HoloRing or ShowElementKind.Glow;

    public string KindLabel => Model.Kind switch
    {
        ShowElementKind.Cover => "封面",
        ShowElementKind.Title => "歌曲标题",
        ShowElementKind.Artist => "歌手",
        ShowElementKind.Lyrics => "歌词",
        ShowElementKind.Progress => "进度条",
        ShowElementKind.Spectrum => "频谱",
        ShowElementKind.Header => "标题与状态",
        ShowElementKind.ShowTitle => "演出标题",
        ShowElementKind.PlaybackStatus => "播放状态",
        ShowElementKind.MediaText => "媒体文本",
        ShowElementKind.Text => "文本",
        ShowElementKind.Clock => "时钟",
        ShowElementKind.Date => "日期",
        ShowElementKind.Rectangle => "色块",
        ShowElementKind.Image => "图片",
        ShowElementKind.LyricsPanel => "歌词面板",
        ShowElementKind.VinylRecord => "唱片",
        ShowElementKind.HoloRing => "全息光环",
        ShowElementKind.Glow => "光晕",
        ShowElementKind.WarningTape => "警戒条",
        ShowElementKind.SealTape => "封条",
        ShowElementKind.BrandLogo => "动态徽标",
        _ => "元素"
    };

    public string KindGlyph => Model.Kind switch
    {
        ShowElementKind.Cover => "\uE91B",
        ShowElementKind.Title => "\uE8D2",
        ShowElementKind.Artist => "\uE77B",
        ShowElementKind.Lyrics => "\uE8D2",
        ShowElementKind.Progress => "\uE823",
        ShowElementKind.Spectrum => "\uE9D9",
        ShowElementKind.Header => "\uE7C3",
        ShowElementKind.ShowTitle => "\uE7C3",
        ShowElementKind.PlaybackStatus => "\uE768",
        ShowElementKind.MediaText => "\uE8D2",
        ShowElementKind.Text => "\uE8D2",
        ShowElementKind.Clock => "\uE916",
        ShowElementKind.Date => "\uE787",
        ShowElementKind.Rectangle => "\uE71A",
        ShowElementKind.Image => "\uEB9F",
        ShowElementKind.LyricsPanel => "\uE8D2",
        ShowElementKind.VinylRecord => "\uE7F4",
        ShowElementKind.HoloRing => "\uE946",
        ShowElementKind.Glow => "\uE945",
        ShowElementKind.WarningTape => "\uE7BA",
        ShowElementKind.SealTape => "\uE8EC",
        ShowElementKind.BrandLogo => "\uE8D6",
        _ => "\uE710"
    };

    public string Name
    {
        get => Model.Name;
        set
        {
            var next = value ?? string.Empty;
            if (Model.Name == next) return;
            Model.Name = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double X
    {
        get => Model.X;
        set
        {
            if (Math.Abs(Model.X - value) < 0.001) return;
            Model.X = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double Y
    {
        get => Model.Y;
        set
        {
            if (Math.Abs(Model.Y - value) < 0.001) return;
            Model.Y = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double Width
    {
        get => Model.Width;
        set
        {
            var next = Math.Clamp(value, EditorLimits.MinSize, EditorLimits.MaxSize);
            if (Math.Abs(Model.Width - next) < 0.001) return;
            Model.Width = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double Height
    {
        get => Model.Height;
        set
        {
            var next = Math.Clamp(value, EditorLimits.MinSize, EditorLimits.MaxSize);
            if (Math.Abs(Model.Height - next) < 0.001) return;
            Model.Height = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double Rotation
    {
        get => Model.Rotation;
        set
        {
            var next = Math.Clamp(value, -180, 180);
            if (Math.Abs(Model.Rotation - next) < 0.001) return;
            Model.Rotation = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double Opacity
    {
        get => Model.Opacity;
        set
        {
            var next = Math.Clamp(value, 0.05, 1);
            if (Math.Abs(Model.Opacity - next) < 0.001) return;
            Model.Opacity = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(OpacityPercentText));
            _owner.MarkElementDirty(this);
        }
    }

    public string OpacityPercentText => $"{Math.Round(Opacity * 100):0}%";

    public bool IsVisible
    {
        get => Model.IsVisible;
        set
        {
            if (Model.IsVisible == value) return;
            Model.IsVisible = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this, selectionVisualChanged: false);
        }
    }

    public bool IsLocked
    {
        get => Model.IsLocked;
        set
        {
            if (Model.IsLocked == value) return;
            Model.IsLocked = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this, selectionVisualChanged: false);
        }
    }

    public double CornerRadius
    {
        get => Model.CornerRadius;
        set
        {
            var next = Math.Clamp(value, 0, 400);
            if (Math.Abs(Model.CornerRadius - next) < 0.001) return;
            Model.CornerRadius = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string CoverStyle
    {
        get => Model.CoverStyle;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "Rounded" : value;
            if (Model.CoverStyle == next) return;
            Model.CoverStyle = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsRoundedCover));
            OnPropertyChanged(nameof(IsFramedCover));
            _owner.MarkElementDirty(this);
            _owner.RefreshSelectionPanels();
        }
    }

    /// <summary>圆角和圆角框才需要调圆角大小。</summary>
    public bool IsRoundedCover => Model.Kind is ShowElementKind.Cover or ShowElementKind.Image
        && Model.CoverStyle is "Rounded" or "RoundedFrame" or "Polaroid" or "";

    /// <summary>带框的封面和图片可以改框的颜色。</summary>
    public bool IsFramedCover => Model.Kind is ShowElementKind.Cover or ShowElementKind.Image
        && Model.CoverStyle is "Frame" or "RoundedFrame" or "CircleFrame";

    public bool PulseOnBeat
    {
        get => Model.PulseOnBeat;
        set
        {
            if (Model.PulseOnBeat == value) return;
            Model.PulseOnBeat = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double FontSize
    {
        get => Model.FontSize;
        set
        {
            var next = Math.Clamp(value, 8, 220);
            if (Math.Abs(Model.FontSize - next) < 0.001) return;
            Model.FontSize = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string Color
    {
        get => Model.Color;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "#FFFFFF" : value.Trim();
            if (string.Equals(Model.Color, next, StringComparison.OrdinalIgnoreCase)) return;
            Model.Color = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ColorBrush));
            _owner.MarkElementDirty(this);
        }
    }

    public Brush ColorBrush => BrushFromHex(Model.Color, Colors.White);
    public Brush ShadowColorBrush => BrushFromHex(Model.ShadowColor, Colors.Black);
    public Brush StrokeColorBrush => BrushFromHex(Model.StrokeColor, Colors.White);
    public Brush BorderColorBrush => BrushFromHex(Model.BorderColor, System.Windows.Media.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));

    private static Brush BrushFromHex(string? hex, System.Windows.Media.Color fallback)
    {
        try
        {
            var color = (System.Windows.Media.Color)ColorConverter.ConvertFromString(string.IsNullOrWhiteSpace(hex) ? fallback.ToString() : hex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch
        {
            var brush = new SolidColorBrush(fallback);
            brush.Freeze();
            return brush;
        }
    }

    public string Alignment
    {
        get => string.IsNullOrWhiteSpace(Model.Alignment) ? "Left" : Model.Alignment;
        set
        {
            var next = value is "Center" or "Right" ? value : "Left";
            if (Model.Alignment == next) return;
            Model.Alignment = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool ShowTranslation
    {
        get => Model.ShowTranslation;
        set
        {
            if (Model.ShowTranslation == value) return;
            Model.ShowTranslation = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool ShowRomanization
    {
        get => Model.ShowRomanization;
        set
        {
            if (Model.ShowRomanization == value) return;
            Model.ShowRomanization = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool ShowBackground
    {
        get => Model.ShowBackground;
        set
        {
            if (Model.ShowBackground == value) return;
            Model.ShowBackground = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool ShowTimes
    {
        get => Model.ShowTimes;
        set
        {
            if (Model.ShowTimes == value) return;
            Model.ShowTimes = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string Text
    {
        get => Model.Text;
        set
        {
            var next = value ?? string.Empty;
            if (Model.Text == next) return;
            Model.Text = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool ShowSeconds
    {
        get => Model.ShowSeconds;
        set
        {
            if (Model.ShowSeconds == value) return;
            Model.ShowSeconds = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool ShowWeekday
    {
        get => Model.ShowWeekday;
        set
        {
            if (Model.ShowWeekday == value) return;
            Model.ShowWeekday = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public int BarCount
    {
        get => Model.BarCount;
        set
        {
            var next = Math.Clamp(value, 8, 96);
            if (Model.BarCount == next) return;
            Model.BarCount = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string SpectrumStyle
    {
        get => Model.SpectrumStyle;
        set
        {
            var next = value ?? string.Empty;
            if (Model.SpectrumStyle == next) return;
            Model.SpectrumStyle = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string ImagePath
    {
        get => Model.ImagePath;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(Model.ImagePath, next, StringComparison.OrdinalIgnoreCase)) return;
            Model.ImagePath = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ImageName));
            _owner.MarkElementDirty(this);
        }
    }

    public string ImageName => string.IsNullOrWhiteSpace(Model.ImagePath) ? "未选择图片" : Path.GetFileName(Model.ImagePath);

    public string ImageFit
    {
        get => string.IsNullOrWhiteSpace(Model.ImageFit) ? "Fill" : Model.ImageFit;
        set
        {
            var next = value is "Fit" or "Stretch" ? value : "Fill";
            if (Model.ImageFit == next) return;
            Model.ImageFit = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string MediaField
    {
        get => ShowMediaFields.Normalize(Model.MediaField);
        set
        {
            var next = ShowMediaFields.Normalize(value);
            if (Model.MediaField == next) return;
            Model.MediaField = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MediaFieldLabel));
            _owner.MarkElementDirty(this);
        }
    }

    public string MediaFieldLabel
    {
        get => ShowMediaFields.LabelOf(Model.MediaField);
        set
        {
            var match = ShowMediaFields.All.FirstOrDefault(item => item.Label == value);
            MediaField = string.IsNullOrEmpty(match.Id) ? "Title" : match.Id;
        }
    }

    public string FontFamily
    {
        get => string.IsNullOrWhiteSpace(Model.FontFamily) ? "默认" : Model.FontFamily;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) || value == "默认" ? string.Empty : value.Trim();
            if (Model.FontFamily == next) return;
            Model.FontFamily = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool ShadowEnabled
    {
        get => Model.ShadowEnabled;
        set
        {
            if (Model.ShadowEnabled == value) return;
            Model.ShadowEnabled = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string ShadowColor
    {
        get => Model.ShadowColor;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "#000000" : value.Trim();
            if (string.Equals(Model.ShadowColor, next, StringComparison.OrdinalIgnoreCase)) return;
            Model.ShadowColor = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShadowColorBrush));
            _owner.MarkElementDirty(this);
        }
    }

    public double ShadowOpacity
    {
        get => Model.ShadowOpacity;
        set
        {
            var next = Math.Clamp(value, 0, 1);
            if (Math.Abs(Model.ShadowOpacity - next) < 0.001) return;
            Model.ShadowOpacity = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double ShadowBlur
    {
        get => Model.ShadowBlur;
        set
        {
            var next = Math.Clamp(value, 0, 80);
            if (Math.Abs(Model.ShadowBlur - next) < 0.001) return;
            Model.ShadowBlur = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double ShadowOffsetX
    {
        get => Model.ShadowOffsetX;
        set
        {
            var next = Math.Clamp(value, -80, 80);
            if (Math.Abs(Model.ShadowOffsetX - next) < 0.001) return;
            Model.ShadowOffsetX = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public double ShadowOffsetY
    {
        get => Model.ShadowOffsetY;
        set
        {
            var next = Math.Clamp(value, -80, 80);
            if (Math.Abs(Model.ShadowOffsetY - next) < 0.001) return;
            Model.ShadowOffsetY = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool StrokeEnabled
    {
        get => Model.StrokeEnabled;
        set
        {
            if (Model.StrokeEnabled == value) return;
            Model.StrokeEnabled = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string StrokeColor
    {
        get => Model.StrokeColor;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "#FFFFFF" : value.Trim();
            if (string.Equals(Model.StrokeColor, next, StringComparison.OrdinalIgnoreCase)) return;
            Model.StrokeColor = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StrokeColorBrush));
            _owner.MarkElementDirty(this);
        }
    }

    public double StrokeThickness
    {
        get => Model.StrokeThickness;
        set
        {
            var next = Math.Clamp(value, 0.5, 16);
            if (Math.Abs(Model.StrokeThickness - next) < 0.001) return;
            Model.StrokeThickness = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public bool BorderEnabled
    {
        get => Model.BorderEnabled;
        set
        {
            if (Model.BorderEnabled == value) return;
            Model.BorderEnabled = value;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    public string BorderColor
    {
        get => Model.BorderColor;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "#66FFFFFF" : value.Trim();
            if (string.Equals(Model.BorderColor, next, StringComparison.OrdinalIgnoreCase)) return;
            Model.BorderColor = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BorderColorBrush));
            _owner.MarkElementDirty(this);
        }
    }

    public double BorderThickness
    {
        get => Model.BorderThickness;
        set
        {
            var next = Math.Clamp(value, 0.5, 24);
            if (Math.Abs(Model.BorderThickness - next) < 0.001) return;
            Model.BorderThickness = next;
            OnPropertyChanged();
            _owner.MarkElementDirty(this);
        }
    }

    /// <summary>拖动或缩放时直接改完坐标后统一通知界面刷新。</summary>
    public void NotifyGeometryChanged()
    {
        OnPropertyChanged(nameof(X));
        OnPropertyChanged(nameof(Y));
        OnPropertyChanged(nameof(Width));
        OnPropertyChanged(nameof(Height));
        OnPropertyChanged(nameof(Rotation));
    }

    /// <summary>拖拽/缩放时一次性写入位置和尺寸，避免连续触发多次保存和重绘。</summary>
    public void SetGeometry(double x, double y, double width, double height)
    {
        var w = Math.Clamp(width, EditorLimits.MinSize, EditorLimits.MaxSize);
        var h = Math.Clamp(height, EditorLimits.MinSize, EditorLimits.MaxSize);
        if (Math.Abs(Model.X - x) < 0.001 && Math.Abs(Model.Y - y) < 0.001 &&
            Math.Abs(Model.Width - w) < 0.001 && Math.Abs(Model.Height - h) < 0.001) return;
        Model.X = x;
        Model.Y = y;
        Model.Width = w;
        Model.Height = h;
        NotifyGeometryChanged();
        _owner.MarkElementDirty(this);
    }
}

internal sealed record EditorHistoryEntry(string PresetName, List<ShowSceneElement> Elements, string? SelectedId);

internal static class EditorLimits
{
    public const double StageWidth = 1600;
    public const double StageHeight = 900;
    public const double MinSize = 24;
    public const double MaxSize = 4000;
}

/// <summary>演出快捷编辑器的状态：元素栈、选中项、缩放和自动保存都在这里。</summary>
public sealed partial class ShowEditorViewModel : ObservableObject
{
    private readonly ShowViewModel _show;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(320) };
    private readonly Stack<EditorHistoryEntry> _undo = new();
    private readonly Stack<EditorHistoryEntry> _redo = new();
    private bool _loading;
    private bool _dirty;
    private bool _restoring;
    private bool _gesture;
    private string? _coalesceKey;
    private DateTime _coalesceAt;
    private string _presetId = string.Empty;
    private readonly List<ShowElementItem> _selected = [];
    private bool _syncingSelection;

    public ShowEditorViewModel(ShowViewModel show)
    {
        _show = show;
        // 下拉框直接吃字符串列表，自定义 ComboBox 模板不会把对象 ToString 成类型名
        SpectrumStyleNames = [.. show.SpectrumStyleOptions.Select(option => option.Name)];
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            Commit();
        };
    }

    public ShowViewModel Show => _show;

    public IReadOnlyList<string> SpectrumStyleNames { get; }
    public IReadOnlyList<string> MediaFieldLabels { get; } = [.. ShowMediaFields.All.Select(item => item.Label)];
    public IReadOnlyList<string> FontFamilyNames { get; } = BuildFontFamilyNames();
    public ObservableCollection<ShowElementItem> Elements { get; } = [];

    /// <summary>元素位置或属性变了，视图拿这个去重画画布和选中框。</summary>
    public event EventHandler? SceneChanged;
    public event EventHandler? AutoZoomRequested;

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _presetName = string.Empty;
    [ObservableProperty] private string _saveStatus = "已保存";
    [ObservableProperty] private ShowElementItem? _selectedItem;
    [ObservableProperty] private double _zoom = 0.55;
    [ObservableProperty] private bool _isAutoZoom = true;
    [ObservableProperty] private bool _isPreviewMode;

    public ShowScene Scene => new()
    {
        Elements = [.. Elements.Reverse().Select(item => item.Model)]
    };

    public bool HasSelection => _selected.Count > 0;
    public bool HasNoSelection => _selected.Count == 0;
    public bool HasSingleSelection => _selected.Count == 1;
    public bool HasMultiSelection => _selected.Count > 1;
    public bool CanAlignSelection => _selected.Count >= 2;
    public bool CanDistributeSelection => _selected.Count >= 3;
    public int SelectionCount => _selected.Count;
    public IReadOnlyList<ShowElementItem> SelectedItems => _selected;
    public bool IsEmpty => Elements.Count == 0;
    public bool IsNotEmpty => Elements.Count > 0;
    public bool IsCoverSelected => SelectedItem?.Kind == ShowElementKind.Cover;
    public bool IsTextSelected => SelectedItem?.Kind is ShowElementKind.Title or ShowElementKind.Artist or ShowElementKind.Header
        or ShowElementKind.ShowTitle or ShowElementKind.PlaybackStatus or ShowElementKind.MediaText
        or ShowElementKind.Text or ShowElementKind.Clock or ShowElementKind.Date;
    public bool IsMediaTextSelected => SelectedItem?.Kind == ShowElementKind.MediaText;
    public bool IsFontSelected => IsTextSelected || SelectedItem?.Kind is ShowElementKind.Lyrics or ShowElementKind.SealTape;
    public bool IsCustomTextSelected => SelectedItem?.Kind is ShowElementKind.Text or ShowElementKind.SealTape;
    public bool IsClockSelected => SelectedItem?.Kind == ShowElementKind.Clock;
    public bool IsDateSelected => SelectedItem?.Kind == ShowElementKind.Date;
    public bool IsRectangleSelected => SelectedItem?.Kind == ShowElementKind.Rectangle;
    public bool IsLyricsSelected => SelectedItem?.Kind == ShowElementKind.Lyrics;
    public bool IsLyricsPanelSelected => SelectedItem?.Kind == ShowElementKind.LyricsPanel;
    public bool IsProgressSelected => SelectedItem?.Kind == ShowElementKind.Progress;
    public bool IsSpectrumSelected => SelectedItem?.Kind == ShowElementKind.Spectrum;
    public bool IsImageSelected => SelectedItem?.Kind == ShowElementKind.Image;
    public bool IsVinylSelected => SelectedItem?.Kind == ShowElementKind.VinylRecord;
    public bool IsDecorColorSelected => SelectedItem?.Kind is ShowElementKind.HoloRing or ShowElementKind.Glow
        or ShowElementKind.WarningTape or ShowElementKind.SealTape
        || SelectedItem?.IsFramedCover == true;
    public bool CanImportImage => IsImageSelected;
    public string ElementCountText => $"{Elements.Count} 个元素";
    public string SelectedKindLabel => HasMultiSelection
        ? $"已选 {SelectionCount} 个元素"
        : SelectedItem?.KindLabel ?? "演出设置";
    public bool IsEditing => !IsPreviewMode;
    public string ZoomText => $"{Math.Round(Zoom * 100):0}%";
    public bool CanEditSelection => _selected.Count > 0;
    public bool CanMoveUp => SelectedItem is not null && Elements.IndexOf(SelectedItem) > 0;
    public bool CanMoveDown => SelectedItem is not null && Elements.IndexOf(SelectedItem) < Elements.Count - 1;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Open(ShowPreset preset)
    {
        _loading = true;
        _presetId = preset.Id;
        PresetName = preset.Name;
        Elements.Clear();

        var scene = preset.Scene?.Clone() ?? ShowScene.CreateDefault();
        scene.SplitCombinedHeaders();
        foreach (var element in scene.Elements.AsEnumerable().Reverse())
        {
            if (element.Kind == ShowElementKind.Spectrum)
                element.SpectrumStyle = SpectrumStyleCatalog.NormalizeName(element.SpectrumStyle);
            if (element.Kind == ShowElementKind.VinylRecord)
            {
                if (element.CoverStyle == "Black") element.Color = "#1C1C22";
                else if (element.CoverStyle == "White" || string.Equals(element.Color, "#FFFFFF", StringComparison.OrdinalIgnoreCase))
                    element.Color = "#F1EDF6";
                element.CoverStyle = "Custom";
            }
            if (element.Kind == ShowElementKind.Progress && element.CoverStyle is not ("Rounded" or "Square" or "Thick"))
                element.CoverStyle = "Rounded";
            Elements.Add(new ShowElementItem(this, element));
        }

        Select(null);
        IsPreviewMode = false;
        IsAutoZoom = true;
        SaveStatus = ShowSceneLimits.OverflowHint(Elements.Select(item => item.Model)) ?? "已保存";
        _dirty = false;
        _undo.Clear();
        _redo.Clear();
        NotifyUndoState();
        IsOpen = true;
        _loading = false;
        NotifyListState();
        SceneChanged?.Invoke(this, EventArgs.Empty);
        AutoZoomRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>关编辑器前先把没落盘的改动写掉；图层留着，整窗淡出动画期间画面不会突然空掉。</summary>
    public void Close()
    {
        _saveTimer.Stop();
        if (_dirty) Commit();
        IsOpen = false;
    }

    private void Commit()
    {
        if (string.IsNullOrEmpty(_presetId)) return;
        _dirty = false;
        _show.UpdateCustomPreset(_presetId, PresetName, Scene);
        SaveStatus = "已保存";
    }

    partial void OnPresetNameChanged(string value)
    {
        if (_loading) return;
        PushUndo("preset-name");
        MarkDirty();
    }

    partial void OnSelectedItemChanged(ShowElementItem? value)
    {
        if (!_syncingSelection)
        {
            _selected.Clear();
            if (value is not null) _selected.Add(value);
        }

        NotifySelectionState();
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(IsCoverSelected));
        OnPropertyChanged(nameof(IsTextSelected));
        OnPropertyChanged(nameof(IsCustomTextSelected));
        OnPropertyChanged(nameof(IsClockSelected));
        OnPropertyChanged(nameof(IsDateSelected));
        OnPropertyChanged(nameof(IsRectangleSelected));
        OnPropertyChanged(nameof(IsLyricsSelected));
        OnPropertyChanged(nameof(IsLyricsPanelSelected));
        OnPropertyChanged(nameof(IsMediaTextSelected));
        OnPropertyChanged(nameof(IsFontSelected));
        OnPropertyChanged(nameof(IsProgressSelected));
        OnPropertyChanged(nameof(IsSpectrumSelected));
        OnPropertyChanged(nameof(IsImageSelected));
        OnPropertyChanged(nameof(IsVinylSelected));
        OnPropertyChanged(nameof(IsDecorColorSelected));
        OnPropertyChanged(nameof(CanImportImage));
        OnPropertyChanged(nameof(SelectedKindLabel));
        OnPropertyChanged(nameof(CanEditSelection));
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        DuplicateSelectedCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        ImportImageCommand.NotifyCanExecuteChanged();
    }

    partial void OnZoomChanged(double value) => OnPropertyChanged(nameof(ZoomText));

    partial void OnIsPreviewModeChanged(bool value) => OnPropertyChanged(nameof(IsEditing));

    partial void OnIsAutoZoomChanged(bool value)
    {
        if (value) AutoZoomRequested?.Invoke(this, EventArgs.Empty);
    }

    public void SetManualZoom(double zoom)
    {
        IsAutoZoom = false;
        Zoom = Math.Clamp(zoom, 0.2, 1.6);
    }

    public void Select(ShowElementItem? item, bool additive = false)
    {
        if (item is null)
        {
            _selected.Clear();
            SetPrimary(null);
            NotifySelectionState();
            return;
        }

        if (additive)
        {
            if (!_selected.Remove(item))
                _selected.Add(item);
            SetPrimary(_selected.Count == 0 ? null : _selected.Contains(item) ? item : _selected[^1]);
        }
        else
        {
            _selected.Clear();
            _selected.Add(item);
            SetPrimary(item);
        }

        NotifySelectionState();
    }

    /// <summary>多选时点已经选中的元素，只换主选中，不拆掉整组。</summary>
    public void SetPrimary(ShowElementItem? item)
    {
        _syncingSelection = true;
        SelectedItem = item;
        _syncingSelection = false;
        OnPropertyChanged(nameof(SelectedKindLabel));
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    public bool IsSelected(ShowElementItem item) => _selected.Contains(item);

    public void SelectAll()
    {
        _selected.Clear();
        _selected.AddRange(Elements);
        SetPrimary(_selected.Count == 0 ? null : _selected[0]);
        NotifySelectionState();
    }

    public void NudgeSelection(double dx, double dy)
    {
        if (_selected.All(item => item.IsLocked)) return;
        PushUndo("nudge");
        var moved = false;
        foreach (var item in _selected)
        {
            if (item.IsLocked) continue;
            item.SetGeometry(
                Math.Clamp(item.X + dx, 40 - item.Width, 1600 - 40),
                Math.Clamp(item.Y + dy, 40 - item.Height, 900 - 40),
                item.Width,
                item.Height);
            moved = true;
        }

        if (moved) SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifySelectionState()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(HasSingleSelection));
        OnPropertyChanged(nameof(HasMultiSelection));
        OnPropertyChanged(nameof(CanAlignSelection));
        OnPropertyChanged(nameof(CanDistributeSelection));
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(SelectedKindLabel));
        OnPropertyChanged(nameof(CanEditSelection));
        AlignSelectionCommand.NotifyCanExecuteChanged();
        DistributeSelectionCommand.NotifyCanExecuteChanged();
        DuplicateSelectedCommand.NotifyCanExecuteChanged();
        DeleteSelectedCommand.NotifyCanExecuteChanged();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>选中元素的样式变了，右侧面板里跟着样式显隐的几块要重新判断。</summary>
    internal void RefreshSelectionPanels() => OnPropertyChanged(nameof(IsDecorColorSelected));

    internal void MarkElementDirty(ShowElementItem item, bool selectionVisualChanged = true)
    {
        if (_loading || _restoring) return;
        if (!_gesture) PushUndo(item.Model.Id);
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void BeginGesture()
    {
        if (_loading || _restoring) return;
        PushUndo();
        _gesture = true;
    }

    internal void EndGesture()
    {
        _gesture = false;
        _coalesceKey = null;
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(CaptureHistory());
        RestoreHistory(_undo.Pop());
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(CaptureHistory());
        RestoreHistory(_redo.Pop());
    }

    private void PushUndo(string? coalesceKey = null)
    {
        if (_loading || _restoring || !IsOpen) return;
        if (coalesceKey is not null
            && coalesceKey == _coalesceKey
            && (DateTime.UtcNow - _coalesceAt).TotalMilliseconds < 700)
        {
            _coalesceAt = DateTime.UtcNow;
            return;
        }

        _undo.Push(CaptureHistory());
        _redo.Clear();
        _coalesceKey = coalesceKey;
        _coalesceAt = DateTime.UtcNow;
        NotifyUndoState();
    }

    private EditorHistoryEntry CaptureHistory() => new(
        PresetName,
        [.. Elements.Select(item => item.Model.Clone())],
        SelectedItem?.Model.Id);

    private void RestoreHistory(EditorHistoryEntry entry)
    {
        _restoring = true;
        _loading = true;
        PresetName = entry.PresetName;
        Elements.Clear();
        foreach (var element in entry.Elements)
            Elements.Add(new ShowElementItem(this, element.Clone()));
        var restored = Elements.FirstOrDefault(item => item.Model.Id == entry.SelectedId);
        Select(restored);
        _loading = false;
        _restoring = false;
        NotifyListState();
        NotifyUndoState();
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyUndoState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    private void MarkDirty()
    {
        if (_loading || !IsOpen) return;
        _dirty = true;
        SaveStatus = "正在保存…";
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void NotifyListState()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsNotEmpty));
        OnPropertyChanged(nameof(ElementCountText));
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void AddElement(string? kindName)
    {
        if (!Enum.TryParse<ShowElementKind>(kindName, out var kind)) return;
        if (ShowSceneLimits.BlockReason(Elements.Select(item => item.Model), kind) is { } blocked)
        {
            SaveStatus = blocked;
            Views.ConfirmWindow.Alert(Application.Current?.MainWindow, "无法添加", blocked);
            return;
        }

        PushUndo();
        var element = CreateDefaultElement(kind, Elements.Count);
        var item = new ShowElementItem(this, element);
        Elements.Insert(0, item);
        Select(item);
        NotifyListState();
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);

        // 加图片就是奔着选文件来的，直接弹选择框省一步；取消的话画布留着占位框，右栏还能再点导入
        if (kind == ShowElementKind.Image) ImportImage();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelection))]
    private void DeleteSelected()
    {
        if (_selected.Count == 0) return;
        PushUndo();
        var removing = _selected.ToList();
        var index = SelectedItem is null ? 0 : Elements.IndexOf(SelectedItem);
        foreach (var item in removing)
            Elements.Remove(item);
        Select(Elements.Count == 0 ? null : Elements[Math.Clamp(index, 0, Elements.Count - 1)]);
        NotifyListState();
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanEditSelection))]
    private void DuplicateSelected()
    {
        if (_selected.Count == 0) return;

        var copies = new List<ShowElementItem>();
        string? blocked = null;
        foreach (var source in _selected.ToList())
        {
            var projected = Elements.Select(item => item.Model).Concat(copies.Select(item => item.Model));
            if (ShowSceneLimits.BlockReason(projected, source.Kind) is { } reason)
            {
                blocked = reason;
                continue;
            }

            var copy = source.Model.Clone();
            copy.Id = Guid.NewGuid().ToString("N")[..8];
            copy.Name = $"{source.Name} 副本";
            copy.X += 28;
            copy.Y += 28;
            copies.Add(new ShowElementItem(this, copy));
        }

        if (copies.Count == 0)
        {
            if (blocked is not null)
            {
                SaveStatus = blocked;
                Views.ConfirmWindow.Alert(Application.Current?.MainWindow, "无法复制", blocked);
            }
            return;
        }

        PushUndo();
        foreach (var item in copies)
            Elements.Insert(0, item);

        _selected.Clear();
        _selected.AddRange(copies);
        SetPrimary(copies[0]);
        NotifySelectionState();
        NotifyListState();
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
        if (blocked is not null) SaveStatus = blocked;
    }

    [RelayCommand(CanExecute = nameof(CanAlignSelection))]
    private void AlignSelection(string? mode)
    {
        if (_selected.Count < 2 || string.IsNullOrWhiteSpace(mode)) return;
        var items = _selected.Where(item => !item.IsLocked).ToList();
        if (items.Count < 2) return;

        PushUndo();
        var left = items.Min(item => item.X);
        var right = items.Max(item => item.X + item.Width);
        var top = items.Min(item => item.Y);
        var bottom = items.Max(item => item.Y + item.Height);
        var midX = (left + right) / 2;
        var midY = (top + bottom) / 2;

        foreach (var item in items)
        {
            var x = item.X;
            var y = item.Y;
            switch (mode)
            {
                case "Left": x = left; break;
                case "Right": x = right - item.Width; break;
                case "Center": x = midX - item.Width / 2; break;
                case "Top": y = top; break;
                case "Bottom": y = bottom - item.Height; break;
                case "Middle": y = midY - item.Height / 2; break;
            }

            item.SetGeometry(x, y, item.Width, item.Height);
        }

        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanDistributeSelection))]
    private void DistributeSelection(string? axis)
    {
        if (_selected.Count < 3 || string.IsNullOrWhiteSpace(axis)) return;
        var items = _selected.Where(item => !item.IsLocked).ToList();
        if (items.Count < 3) return;

        PushUndo();
        if (axis == "Vertical")
        {
            items.Sort((a, b) => a.Y.CompareTo(b.Y));
            var first = items[0];
            var last = items[^1];
            var span = last.Y + last.Height - first.Y;
            var used = items.Sum(item => item.Height);
            var gap = (span - used) / (items.Count - 1);
            var y = first.Y;
            foreach (var item in items)
            {
                item.SetGeometry(item.X, y, item.Width, item.Height);
                y += item.Height + gap;
            }
        }
        else
        {
            items.Sort((a, b) => a.X.CompareTo(b.X));
            var first = items[0];
            var last = items[^1];
            var span = last.X + last.Width - first.X;
            var used = items.Sum(item => item.Width);
            var gap = (span - used) / (items.Count - 1);
            var x = first.X;
            foreach (var item in items)
            {
                item.SetGeometry(x, item.Y, item.Width, item.Height);
                x += item.Width + gap;
            }
        }

        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => MoveSelectedBy(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => MoveSelectedBy(1);

    private void MoveSelectedBy(int delta)
    {
        if (SelectedItem is null) return;
        PushUndo();
        var index = Elements.IndexOf(SelectedItem);
        var target = index + delta;
        if (target < 0 || target >= Elements.Count) return;
        Elements.Move(index, target);
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanImportImage))]
    private void ImportImage()
    {
        if (SelectedItem is not { Kind: ShowElementKind.Image } item) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择图片或 GIF",
            Filter = "图片 / GIF|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true) return;
        PushUndo();

        var source = dialog.FileName;
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
        {
            SaveStatus = "不支持的图片格式";
            return;
        }

        // 演出里的图片按原图加载，大图会多占内存；只提醒，不拦着用户用。
        var megabytes = new FileInfo(source).Length / (1024.0 * 1024.0);
        if (megabytes > 10)
        {
            Views.ConfirmWindow.Alert(Application.Current?.MainWindow, "图片较大",
                $"这张图片有 {megabytes:0.#} MB。演出会按原图加载，图片越大占用的内存越多。");
        }

        try
        {
            Directory.CreateDirectory(AppPaths.ShowAssetDirectory);
            var target = Path.Combine(AppPaths.ShowAssetDirectory, $"{Guid.NewGuid():N}{extension}");
            File.Copy(source, target, overwrite: false);
            item.ImagePath = target;
            if (string.IsNullOrWhiteSpace(item.Name) || item.Name == "图片")
                item.Name = Path.GetFileNameWithoutExtension(source);
        }
        catch (Exception ex)
        {
            RadioLog.Warn("导入演出图片失败", ex);
            SaveStatus = "导入失败";
        }
    }

    [RelayCommand]
    private void SetColor(string? hex)
    {
        if (SelectedItem is null || string.IsNullOrWhiteSpace(hex)) return;
        SelectedItem.Color = hex;
        if (SelectedItem.Kind == ShowElementKind.VinylRecord)
            SelectedItem.CoverStyle = "Custom";
    }

    private static ShowSceneElement CreateDefaultElement(ShowElementKind kind, int existingCount)
    {
        var offset = existingCount % 6 * 22;
        var element = new ShowSceneElement { Kind = kind, Name = DefaultName(kind) };
        switch (kind)
        {
            case ShowElementKind.Cover:
                element.X = 240 + offset; element.Y = 250 + offset; element.Width = 360; element.Height = 360;
                element.CornerRadius = 28; element.PulseOnBeat = true;
                break;
            case ShowElementKind.Title:
                element.X = 420 + offset; element.Y = 300 + offset; element.Width = 760; element.Height = 86;
                element.FontSize = 56; element.Color = "#FFFFFF";
                break;
            case ShowElementKind.Artist:
                element.X = 420 + offset; element.Y = 394 + offset; element.Width = 760; element.Height = 44;
                element.FontSize = 24; element.Color = "#FFFFFF"; element.Opacity = 0.72;
                break;
            case ShowElementKind.Lyrics:
                element.X = 420 + offset; element.Y = 470 + offset; element.Width = 760; element.Height = 160;
                element.FontSize = 42; element.Color = "#FFFFFF";
                break;
            case ShowElementKind.Progress:
                element.X = 420 + offset; element.Y = 660 + offset; element.Width = 760; element.Height = 54;
                element.Color = FixedColorFromShow();
                break;
            case ShowElementKind.Spectrum:
                element.X = 420 + offset; element.Y = 734 + offset; element.Width = 760; element.Height = 84;
                element.Color = FixedColorFromShow(); element.BarCount = 36; element.Opacity = 0.9;
                break;
            case ShowElementKind.Header:
            case ShowElementKind.ShowTitle:
                element.X = 86 + offset; element.Y = 58 + offset; element.Width = 980; element.Height = 36;
                element.FontSize = 17; element.Color = "#FFFFFF"; element.Opacity = 0.86;
                break;
            case ShowElementKind.PlaybackStatus:
                element.X = 1180 + offset; element.Y = 58 + offset; element.Width = 334; element.Height = 36;
                element.FontSize = 12; element.Color = "#FFFFFF"; element.Opacity = 0.86; element.Alignment = "Right";
                break;
            case ShowElementKind.Text:
                element.X = 596 + offset; element.Y = 180 + offset; element.Width = 520; element.Height = 70;
                element.FontSize = 34; element.Color = "#FFFFFF"; element.Text = "自定义文本";
                break;
            case ShowElementKind.Clock:
                element.X = 1230 + offset; element.Y = 112 + offset; element.Width = 270; element.Height = 62;
                element.FontSize = 48; element.Color = "#FFFFFF"; element.Alignment = "Right";
                break;
            case ShowElementKind.Date:
                element.X = 1230 + offset; element.Y = 180 + offset; element.Width = 270; element.Height = 34;
                element.FontSize = 19; element.Color = "#FFFFFF"; element.Opacity = 0.72; element.Alignment = "Right";
                break;
            case ShowElementKind.Rectangle:
                element.X = 560 + offset; element.Y = 270 + offset; element.Width = 400; element.Height = 300;
                element.Color = FixedColorFromShow(); element.CornerRadius = 28; element.Opacity = 0.25;
                break;
            case ShowElementKind.Image:
                element.X = 400 + offset; element.Y = 225 + offset; element.Width = 800; element.Height = 450;
                element.CornerRadius = 0; element.ImageFit = "Fill"; element.PulseOnBeat = false;
                break;
            case ShowElementKind.LyricsPanel:
                element.X = 410 + offset; element.Y = 300 + offset; element.Width = 780; element.Height = 420;
                element.Alignment = "Left"; element.ShowTranslation = true; element.ShowRomanization = true;
                element.ShowBackground = true; element.PulseOnBeat = false;
                break;
            case ShowElementKind.VinylRecord:
                element.X = 140 + offset; element.Y = 250 + offset; element.Width = 360; element.Height = 360;
                element.CoverStyle = "Custom"; element.Color = "#F1EDF6"; element.PulseOnBeat = false;
                break;
            case ShowElementKind.HoloRing:
                element.X = 430 + offset; element.Y = 140 + offset; element.Width = 560; element.Height = 560;
                element.Color = "#B9AEFF"; element.PulseOnBeat = true;
                break;
            case ShowElementKind.Glow:
                element.X = 200 + offset; element.Y = 220 + offset; element.Width = 440; element.Height = 440;
                element.Color = FixedColorFromShow(); element.Opacity = 0.6; element.PulseOnBeat = true;
                break;
            case ShowElementKind.WarningTape:
                element.X = 86; element.Y = 820 - offset; element.Width = 1428; element.Height = 34;
                element.Color = "#F5C800"; element.CornerRadius = 4; element.PulseOnBeat = false;
                break;
            case ShowElementKind.SealTape:
                element.X = 560 + offset; element.Y = 200 + offset; element.Width = 260; element.Height = 40;
                element.Color = "#F5C800"; element.Text = "DO NOT CROSS"; element.FontSize = 18;
                element.Rotation = -12; element.PulseOnBeat = false;
                break;
            case ShowElementKind.MediaText:
                element.X = 596 + offset; element.Y = 430 + offset; element.Width = 640; element.Height = 48;
                element.FontSize = 28; element.Color = "#FFFFFF"; element.MediaField = "Album";
                element.PulseOnBeat = false;
                break;
            case ShowElementKind.BrandLogo:
                element.X = 756 + offset; element.Y = 406 + offset; element.Width = 88; element.Height = 88;
                element.Color = string.Empty; element.PulseOnBeat = false;
                break;
        }
        return element;
    }

    private static string FixedColorFromShow() => "#7FB6FF";

    private static string DefaultName(ShowElementKind kind) => kind switch
    {
        ShowElementKind.Cover => "封面",
        ShowElementKind.Title => "歌曲标题",
        ShowElementKind.Artist => "歌手",
        ShowElementKind.Lyrics => "歌词",
        ShowElementKind.Progress => "进度条",
        ShowElementKind.Spectrum => "频谱",
        ShowElementKind.Header => "标题与状态",
        ShowElementKind.ShowTitle => "演出标题",
        ShowElementKind.PlaybackStatus => "播放状态",
        ShowElementKind.MediaText => "媒体文本",
        ShowElementKind.Text => "文本",
        ShowElementKind.Clock => "时钟",
        ShowElementKind.Date => "日期",
        ShowElementKind.Rectangle => "色块",
        ShowElementKind.Image => "图片",
        ShowElementKind.LyricsPanel => "歌词面板",
        ShowElementKind.VinylRecord => "唱片",
        ShowElementKind.HoloRing => "全息光环",
        ShowElementKind.Glow => "光晕",
        ShowElementKind.WarningTape => "警戒条",
        ShowElementKind.SealTape => "封条",
        ShowElementKind.BrandLogo => "动态徽标",
        _ => "元素"
    };

    private static IReadOnlyList<string> BuildFontFamilyNames()
    {
        var names = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var family in Fonts.SystemFontFamilies)
        {
            if (!string.IsNullOrWhiteSpace(family.Source))
                names.Add(family.Source);
        }

        return ["默认", .. names];
    }
}