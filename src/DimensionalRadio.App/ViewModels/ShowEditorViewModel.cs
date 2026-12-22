using System.Collections.ObjectModel;
using System.IO;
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
        ShowElementKind.Text => "文本",
        ShowElementKind.Clock => "时钟",
        ShowElementKind.Date => "日期",
        ShowElementKind.Rectangle => "色块",
        ShowElementKind.Image => "图片",
        ShowElementKind.LyricsPanel => "歌词面板",
        ShowElementKind.VinylRecord => "黑胶唱片",
        ShowElementKind.HoloRing => "全息光环",
        ShowElementKind.Glow => "光晕",
        ShowElementKind.WarningTape => "警戒条",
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

    public Brush ColorBrush
    {
        get
        {
            try
            {
                var color = (Color)ColorConverter.ConvertFromString(Model.Color);
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }
            catch
            {
                return Brushes.White;
            }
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
    private bool _loading;
    private bool _dirty;
    private string _presetId = string.Empty;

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

    public bool HasSelection => SelectedItem is not null;
    public bool HasNoSelection => SelectedItem is null;
    public bool IsEmpty => Elements.Count == 0;
    public bool IsNotEmpty => Elements.Count > 0;
    public bool IsCoverSelected => SelectedItem?.Kind == ShowElementKind.Cover;
    public bool IsTextSelected => SelectedItem?.Kind is ShowElementKind.Title or ShowElementKind.Artist or ShowElementKind.Header
        or ShowElementKind.Text or ShowElementKind.Clock or ShowElementKind.Date;
    public bool IsCustomTextSelected => SelectedItem?.Kind == ShowElementKind.Text;
    public bool IsClockSelected => SelectedItem?.Kind == ShowElementKind.Clock;
    public bool IsDateSelected => SelectedItem?.Kind == ShowElementKind.Date;
    public bool IsRectangleSelected => SelectedItem?.Kind == ShowElementKind.Rectangle;
    public bool IsLyricsSelected => SelectedItem?.Kind == ShowElementKind.Lyrics;
    public bool IsProgressSelected => SelectedItem?.Kind == ShowElementKind.Progress;
    public bool IsSpectrumSelected => SelectedItem?.Kind == ShowElementKind.Spectrum;
    public bool IsImageSelected => SelectedItem?.Kind == ShowElementKind.Image;
    public bool IsDecorColorSelected => SelectedItem?.Kind is ShowElementKind.HoloRing or ShowElementKind.Glow or ShowElementKind.WarningTape;
    public bool CanImportImage => IsImageSelected;
    public string ElementCountText => $"{Elements.Count} 个元素";
    public string SelectedKindLabel => SelectedItem?.KindLabel ?? "演出设置";
    public bool IsEditing => !IsPreviewMode;
    public string ZoomText => $"{Math.Round(Zoom * 100):0}%";
    public bool CanEditSelection => SelectedItem is not null;
    public bool CanMoveUp => SelectedItem is not null && Elements.IndexOf(SelectedItem) > 0;
    public bool CanMoveDown => SelectedItem is not null && Elements.IndexOf(SelectedItem) < Elements.Count - 1;

    public void Open(ShowPreset preset)
    {
        _loading = true;
        _presetId = preset.Id;
        PresetName = preset.Name;
        Elements.Clear();

        var scene = preset.Scene?.Clone() ?? ShowScene.CreateDefault();
        foreach (var element in scene.Elements.AsEnumerable().Reverse())
        {
            if (element.Kind == ShowElementKind.Spectrum)
                element.SpectrumStyle = SpectrumStyleCatalog.NormalizeName(element.SpectrumStyle);
            Elements.Add(new ShowElementItem(this, element));
        }

        SelectedItem = null;
        IsPreviewMode = false;
        IsAutoZoom = true;
        SaveStatus = "已保存";
        _dirty = false;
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
        MarkDirty();
    }

    partial void OnSelectedItemChanged(ShowElementItem? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(IsCoverSelected));
        OnPropertyChanged(nameof(IsTextSelected));
        OnPropertyChanged(nameof(IsCustomTextSelected));
        OnPropertyChanged(nameof(IsClockSelected));
        OnPropertyChanged(nameof(IsDateSelected));
        OnPropertyChanged(nameof(IsRectangleSelected));
        OnPropertyChanged(nameof(IsLyricsSelected));
        OnPropertyChanged(nameof(IsProgressSelected));
        OnPropertyChanged(nameof(IsSpectrumSelected));
        OnPropertyChanged(nameof(IsImageSelected));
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

    public void Select(ShowElementItem? item) => SelectedItem = item;

    internal void MarkElementDirty(ShowElementItem item, bool selectionVisualChanged = true)
    {
        if (_loading) return;
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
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

        var element = CreateDefaultElement(kind, Elements.Count);
        var item = new ShowElementItem(this, element);
        Elements.Insert(0, item);
        SelectedItem = item;
        NotifyListState();
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);

        // 加图片就是奔着选文件来的，直接弹选择框省一步；取消的话画布留着占位框，右栏还能再点导入
        if (kind == ShowElementKind.Image) ImportImage();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelection))]
    private void DeleteSelected()
    {
        if (SelectedItem is null) return;
        var index = Elements.IndexOf(SelectedItem);
        Elements.Remove(SelectedItem);
        SelectedItem = Elements.Count == 0 ? null : Elements[Math.Min(index, Elements.Count - 1)];
        NotifyListState();
        MarkDirty();
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanEditSelection))]
    private void DuplicateSelected()
    {
        if (SelectedItem is null) return;
        var copy = SelectedItem.Model.Clone();
        copy.Id = Guid.NewGuid().ToString("N")[..8];
        copy.Name = $"{SelectedItem.Name} 副本";
        copy.X += 28;
        copy.Y += 28;
        var item = new ShowElementItem(this, copy);
        var index = Elements.IndexOf(SelectedItem);
        Elements.Insert(Math.Max(0, index), item);
        SelectedItem = item;
        NotifyListState();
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

        var source = dialog.FileName;
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
        {
            SaveStatus = "不支持的图片格式";
            return;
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
                element.X = 86 + offset; element.Y = 58 + offset; element.Width = 1428; element.Height = 36;
                element.FontSize = 17; element.Color = "#FFFFFF"; element.Opacity = 0.86;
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
                element.PulseOnBeat = false;
                break;
            case ShowElementKind.VinylRecord:
                element.X = 140 + offset; element.Y = 250 + offset; element.Width = 360; element.Height = 360;
                element.PulseOnBeat = false;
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
        ShowElementKind.Text => "文本",
        ShowElementKind.Clock => "时钟",
        ShowElementKind.Date => "日期",
        ShowElementKind.Rectangle => "色块",
        ShowElementKind.Image => "图片",
        ShowElementKind.LyricsPanel => "歌词面板",
        ShowElementKind.VinylRecord => "黑胶唱片",
        ShowElementKind.HoloRing => "全息光环",
        ShowElementKind.Glow => "光晕",
        ShowElementKind.WarningTape => "警戒条",
        _ => "元素"
    };
}