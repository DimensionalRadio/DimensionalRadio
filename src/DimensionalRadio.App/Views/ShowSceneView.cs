using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using DimensionalRadio.App.ViewModels;
using DimensionalRadio.Core.Show;
using DimensionalRadio.Plugins;

namespace DimensionalRadio.App.Views;

/// <summary>
/// 自定义演出版的渲染器：直接按 1600×900 逻辑坐标画元素。
/// 普通元素自己画，频谱元素直接嵌频谱插件的内容；舞台、演出页预览和编辑器共用这一份。
/// </summary>
public sealed class ShowSceneView : Canvas
{
    public const double StageWidth = 1600;
    public const double StageHeight = 900;
    private const double LyricsPanelDesignWidth = 540;

    private const double DefaultAccentR = 0x7F, DefaultAccentG = 0xB6, DefaultAccentB = 0xFF;

    private static readonly Typeface RegularFace = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface SemiBoldFace = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface BoldFace = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface IconFace = new(new FontFamily("Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface MonoFace = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly LinearGradientBrush BrandLogoGradient = CreateBrandLogoGradient();
    private static readonly SolidColorBrush LogoBarDimBrush = CreateFrozenBrush(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LogoBarBrightBrush = CreateFrozenBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LogoBorderBrush = CreateFrozenBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));

    private static LinearGradientBrush CreateBrandLogoGradient()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x5A, 0xB8, 0xFF), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x6E, 0x78, 0xFF), 0.52));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x9B, 0x63, 0xFF), 1));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private sealed class PluginHost
    {
        public required IShowPanel Panel;
        public required Grid Root;
        public required ScaleTransform Scale;
        public required RotateTransform Rotate;
        public required TranslateTransform Translate;
        public ShowSceneElement? Element;
        public string Style = string.Empty;
        public string Accent = string.Empty;
        public ILyricsShowPanel? Lyrics;
        public Grid? LyricsDesign;
        public FrameworkElement? LyricsRoot;
        public bool ShowTranslation = true;
        public bool ShowRomanization = true;
        public bool ShowBackground = true;
        public string Alignment = string.Empty;
    }

    private sealed class ImageHost
    {
        public required Grid Root;
        public required Rectangle Shape;
        public required ImageBrush Brush;
        public required TextBlock Placeholder;
        public required ScaleTransform Scale;
        public required RotateTransform Rotate;
        public required TranslateTransform Translate;
        public ShowSceneElement? Element;
        public GifPlayback? Playback;
        public string Path = string.Empty;
        public string Fit = string.Empty;
    }

    /// <summary>连续的一段普通元素合成一层，按原图层顺序插在频谱宿主之间，叠放关系不串。</summary>
    private sealed class SceneLayer : FrameworkElement
    {
        private readonly ShowSceneView _owner;
        private readonly List<ShowSceneElement> _elements;

        public SceneLayer(ShowSceneView owner, List<ShowSceneElement> elements)
        {
            _owner = owner;
            _elements = elements;
            Width = StageWidth;
            Height = StageHeight;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext dc) => _owner.DrawElements(dc, _elements);
    }

    private ShowScene? _scene;
    private object? _source;
    private INotifyPropertyChanged? _sourceNotifier;
    private INotifyPropertyChanged? _progressNotifier;
    private INotifyPropertyChanged? _panelNotifier;

    /// <summary>桌面舞台用：快照背后的 ShowViewModel，用来听插件装卸。</summary>
    public object? PanelSource
    {
        get => _panelSource;
        set
        {
            if (ReferenceEquals(_panelSource, value)) return;
            _panelSource = value;
            if (_source is not null)
            {
                AttachSource();
                SyncElements();
            }
        }
    }

    private object? _panelSource;
    private System.Windows.Threading.DispatcherTimer? _animTimer;
    private double _coverSpinAngle;
    private long _lastSpinTick;
    private long _lastIdleClockTick;
    private readonly Dictionary<string, PluginHost> _pluginHosts = new();
    private readonly Dictionary<string, ImageHost> _imageHosts = new();
    // 插件没装时，频谱和歌词面板的位置放一块提示，不然画布上只剩一片空白。
    private readonly Dictionary<string, MissingHost> _missingHosts = new();

    private sealed class MissingHost
    {
        public required Grid Root;
        public required ScaleTransform Scale;
        public required RotateTransform Rotate;
        public required TranslateTransform Translate;
        public ShowSceneElement? Element;
    }

    /// <summary>没有歌词或媒体时画示例文字，只给编辑器用，真实舞台上没数据就不画。</summary>
    public bool UseSampleText { get; set; }

    /// <summary>离线预览用：插件面板缺失时不画“需要插件”文字，改画示例歌词墙/频谱图。</summary>
    public bool RenderPluginPlaceholdersAsSample { get; set; }

    public ShowScene? Scene
    {
        get => _scene;
        set
        {
            if (ReferenceEquals(_scene, value)) return;
            _scene = value;
            SyncElements();
        }
    }

    public object? Source
    {
        get => _source;
        set
        {
            if (ReferenceEquals(_source, value)) return;
            DetachSource();
            DisposeHosts();
            Children.Clear();
            StopAnimTimer();
            _source = value;
            if (value is null) return;
            AttachSource();
            SyncElements();
        }
    }

    public ShowSceneView()
    {
        SnapsToDevicePixels = false;
        ClipToBounds = true;
        Loaded += (_, _) =>
        {
            AttachSource();
            SyncElements();
        };
        Unloaded += (_, _) =>
        {
            StopAnimTimer();
            DetachSource();
            DisposeHosts();
            Children.Clear();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                StopAnimTimer();
                DisposeHosts();
                Children.Clear();
            }
            else
            {
                SyncElements();
            }
        };
    }

    private void AttachSource()
    {
        DetachSource();
        if (_source is not INotifyPropertyChanged notifier) return;
        _sourceNotifier = notifier;
        notifier.PropertyChanged += OnSourcePropertyChanged;

        // 桌面舞台的数据源是快照，插件装卸的通知要从舞台背后的 ShowViewModel 上听。
        _panelNotifier = _source is StageSnapshot && _panelSource is INotifyPropertyChanged panels ? panels : null;
        if (_panelNotifier is not null)
            _panelNotifier.PropertyChanged += OnPanelSourcePropertyChanged;

        _progressNotifier = _source switch
        {
            ShowViewModel viewModel => viewModel.Progress,
            StageSnapshot snapshot => snapshot.Progress,
            _ => null
        };
        if (_progressNotifier is not null)
            _progressNotifier.PropertyChanged += OnSourcePropertyChanged;
    }

    private void DetachSource()
    {
        if (_sourceNotifier is not null)
            _sourceNotifier.PropertyChanged -= OnSourcePropertyChanged;
        if (_progressNotifier is not null)
            _progressNotifier.PropertyChanged -= OnSourcePropertyChanged;
        if (_panelNotifier is not null)
            _panelNotifier.PropertyChanged -= OnPanelSourcePropertyChanged;
        _sourceNotifier = null;
        _progressNotifier = null;
        _panelNotifier = null;
    }

    private void OnPanelSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShowViewModel.ShowPanelsRevision)) SyncElements();
    }

    private Func<string, IShowPanel?>? ResolvePanelFactory() => _source switch
    {
        ShowViewModel viewModel => viewModel.CreateShowPanel,
        StageSnapshot snapshot => snapshot.PanelFactory,
        _ => null
    };

    /// <summary>按当前场景重建子层：频谱元素挂插件面板，其余元素按连续段合成绘制层，保持图层上下顺序。</summary>
    private void SyncElements()
    {
        var scene = _scene;
        if (scene is null || !IsVisible)
        {
            StopAnimTimer();
            DisposeHosts();
            Children.Clear();
            return;
        }
        UpdateAnimTimer(scene);

        var factory = ResolvePanelFactory();
        var used = new HashSet<string>();
        var nextChildren = new List<UIElement>();

        foreach (var element in ShowSceneLimits.VisibleElements(scene.Elements))
        {
            if (!element.IsVisible) continue;

            if (element.Kind is ShowElementKind.Spectrum or ShowElementKind.LyricsPanel or ShowElementKind.Image)
            {
                UIElement? hostRoot;
                if (element.Kind == ShowElementKind.Image)
                {
                    hostRoot = EnsureImageHost(element)?.Root;
                }
                else if (EnsurePluginHost(element, factory) is { } pluginHost)
                {
                    // 插件装回来了，之前的缺插件提示就撤掉。
                    _missingHosts.Remove(element.Id);
                    hostRoot = pluginHost.Root;
                }
                else if (RenderPluginPlaceholdersAsSample)
                {
                    var sampleLayer = new SceneLayer(this, [element]);
                    ApplyShadow(sampleLayer, element);
                    nextChildren.Add(sampleLayer);
                    continue;
                }
                else
                {
                    hostRoot = EnsureMissingHost(element).Root;
                }
                if (hostRoot is not null)
                {
                    used.Add(element.Id);
                    ApplyShadow(hostRoot, element);
                    nextChildren.Add(hostRoot);
                }
            }
            else
            {
                var layer = new SceneLayer(this, [element]);
                ApplyShadow(layer, element);
                nextChildren.Add(layer);
            }
        }

        foreach (var id in _pluginHosts.Keys.Where(id => !used.Contains(id)).ToList())
        {
            _pluginHosts[id].Panel.Dispose();
            _pluginHosts.Remove(id);
        }

        foreach (var id in _imageHosts.Keys.Where(id => !used.Contains(id)).ToList())
        {
            _imageHosts[id].Playback?.Dispose();
            _imageHosts.Remove(id);
        }

        foreach (var id in _missingHosts.Keys.Where(id => !used.Contains(id)).ToList())
            _missingHosts.Remove(id);

        Children.Clear();
        foreach (var child in nextChildren)
            Children.Add(child);
    }

    private ImageHost? EnsureImageHost(ShowSceneElement element)
    {
        if (!_imageHosts.TryGetValue(element.Id, out var host))
        {
            var brush = new ImageBrush { Stretch = Stretch.UniformToFill };
            var shape = new Rectangle { Fill = brush, IsHitTestVisible = false };
            var placeholder = new TextBlock
            {
                FontSize = 18,
                Foreground = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Text = "导入图片"
            };
            var root = new Grid
            {
                ClipToBounds = true,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            root.Children.Add(shape);
            root.Children.Add(placeholder);

            var scale = new ScaleTransform();
            var rotate = new RotateTransform();
            var translate = new TranslateTransform();
            root.RenderTransform = new TransformGroup { Children = { scale, rotate, translate } };

            host = new ImageHost
            {
                Root = root,
                Shape = shape,
                Brush = brush,
                Placeholder = placeholder,
                Scale = scale,
                Rotate = rotate,
                Translate = translate
            };
            _imageHosts[element.Id] = host;
        }

        var path = element.ImagePath ?? string.Empty;
        if (!string.Equals(host.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            host.Path = path;
            host.Playback?.Dispose();
            host.Playback = null;
            host.Brush.ImageSource = null;

            if (path.Length > 0 && File.Exists(path))
            {
                try
                {
                    host.Playback = new GifPlayback(path);
                    host.Brush.ImageSource = host.Playback.Image;
                }
                catch
                {
                    host.Playback = null;
                    host.Brush.ImageSource = null;
                    host.Placeholder.Text = "图片读取失败";
                }
            }
            else if (path.Length > 0)
            {
                host.Placeholder.Text = "图片文件丢失";
            }
            else
            {
                host.Placeholder.Text = "导入图片";
            }
        }

        host.Placeholder.Visibility = host.Playback is null && UseSampleText ? Visibility.Visible : Visibility.Collapsed;

        var fit = element.ImageFit ?? "Fill";
        if (!string.Equals(host.Fit, fit, StringComparison.Ordinal))
        {
            host.Fit = fit;
            host.Brush.Stretch = fit switch
            {
                "Fit" => Stretch.Uniform,
                "Stretch" => Stretch.Fill,
                _ => Stretch.UniformToFill
            };
        }

        var width = Math.Max(1, element.Width);
        var height = Math.Max(1, element.Height);
        ApplyImageShape(host, element, width, height);
        host.Root.Width = width;
        host.Root.Height = height;
        host.Element = element;
        UpdateImageHostVisual(host);
        return host;
    }

    private static void ApplyImageShape(ImageHost host, ShowSceneElement element, double width, double height)
    {
        var style = element.CoverStyle;
        var framed = style is "Frame" or "RoundedFrame" or "CircleFrame" or "Polaroid";
        var inset = framed ? Math.Max(6, Math.Min(width, height) * (style == "Polaroid" ? 0.06 : 0.028)) : 0;
        var bottomExtra = style == "Polaroid" ? Math.Max(10, height * 0.08) : 0;
        host.Shape.Width = Math.Max(1, width - inset * 2);
        host.Shape.Height = Math.Max(1, height - inset * 2 - bottomExtra);
        host.Shape.HorizontalAlignment = HorizontalAlignment.Center;
        host.Shape.VerticalAlignment = style == "Polaroid" ? VerticalAlignment.Top : VerticalAlignment.Center;
        host.Shape.Margin = style == "Polaroid" ? new Thickness(0, inset, 0, 0) : new Thickness(0);

        if (style is "Circle" or "CircleFrame")
        {
            var side = Math.Min(host.Shape.Width, host.Shape.Height);
            host.Shape.Width = side;
            host.Shape.Height = side;
            host.Shape.RadiusX = side / 2;
            host.Shape.RadiusY = side / 2;
            host.Root.Clip = new EllipseGeometry(new Point(width / 2, height / 2), width / 2, height / 2);
        }
        else
        {
            var radius = style is "Square" or "Frame" ? 0
                : Math.Clamp(element.CornerRadius, 0, Math.Min(host.Shape.Width, host.Shape.Height) / 2);
            host.Shape.RadiusX = radius;
            host.Shape.RadiusY = radius;
            host.Root.Clip = null;
        }

        host.Root.Background = style == "Polaroid"
            ? new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEA))
            : style == "Frame" ? new SolidColorBrush(Color.FromRgb(0x12, 0x14, 0x1A)) : Brushes.Transparent;
    }

    private void UpdateImageHostVisual(ImageHost host)
    {
        if (host.Element is not { } element) return;

        host.Root.Opacity = Math.Clamp(element.Opacity, 0, 1);
        host.Rotate.Angle = element.Rotation;
        host.Translate.X = element.X;
        host.Translate.Y = element.Y;
        var scale = element.PulseOnBeat ? 1 + Math.Clamp(DataDouble("BeatPulse"), 0, 1) * 0.022 : 1;
        host.Scale.ScaleX = scale;
        host.Scale.ScaleY = scale;
    }

    private void DisposeHosts()
    {
        foreach (var host in _pluginHosts.Values)
            host.Panel.Dispose();
        _pluginHosts.Clear();

        foreach (var host in _imageHosts.Values)
            host.Playback?.Dispose();
        _imageHosts.Clear();
        _missingHosts.Clear();
    }

    /// <summary>插件面板建不出来时的占位：元素框里居中写一句需要哪个插件，位置、旋转、透明度跟元素走。</summary>
    private MissingHost EnsureMissingHost(ShowSceneElement element)
    {
        if (!_missingHosts.TryGetValue(element.Id, out var host))
        {
            var scale = new ScaleTransform();
            var rotate = new RotateTransform();
            var translate = new TranslateTransform();
            var root = new Grid
            {
                ClipToBounds = true,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new TransformGroup { Children = { scale, rotate, translate } }
            };
            root.Children.Add(new TextBlock
            {
                Text = element.Kind == ShowElementKind.LyricsPanel ? "需要歌词面板插件" : "需要频谱插件",
                FontFamily = RegularFace.FontFamily,
                FontSize = 18,
                Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            });

            host = new MissingHost { Root = root, Scale = scale, Rotate = rotate, Translate = translate };
            _missingHosts[element.Id] = host;
        }

        host.Element = element;
        host.Root.Width = Math.Max(1, element.Width);
        host.Root.Height = Math.Max(1, element.Height);
        UpdateMissingHostVisual(host);
        return host;
    }

    private static void UpdateMissingHostVisual(MissingHost host)
    {
        if (host.Element is not { } element) return;

        host.Root.Opacity = Math.Clamp(element.Opacity, 0, 1);
        host.Rotate.Angle = element.Rotation;
        host.Translate.X = element.X;
        host.Translate.Y = element.Y;
    }

    private PluginHost? EnsurePluginHost(ShowSceneElement element, Func<string, IShowPanel?>? factory)
    {
        if (!_pluginHosts.TryGetValue(element.Id, out var host))
        {
            var panelId = element.Kind == ShowElementKind.LyricsPanel ? "lyrics-panel" : "spectrum";
            var panel = factory?.Invoke(panelId);
            if (panel?.Content is not UIElement content)
            {
                panel?.Dispose();
                return null;
            }

            // 频谱内容自带固定宽高，套 Viewbox 才能跟着元素框缩放。
            // 歌词面板内部是 Canvas，期望尺寸是 0，不能直接丢进 Viewbox。
            // 按元素真实宽高比动态计算设计框高度，既避免上下留白，也让字号随元素框舒适放大。
            UIElement hosted;
            Grid? lyricsDesign = null;
            FrameworkElement? lyricsRoot = null;
            if (element.Kind == ShowElementKind.LyricsPanel)
            {
                var designHeight = ComputeLyricsDesignHeight(element);
                if (content is FrameworkElement rootElement)
                {
                    lyricsRoot = rootElement;
                    lyricsRoot.Width = LyricsPanelDesignWidth;
                    lyricsRoot.Height = designHeight;
                    lyricsRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
                    lyricsRoot.VerticalAlignment = VerticalAlignment.Stretch;
                }

                lyricsDesign = new Grid
                {
                    Width = LyricsPanelDesignWidth,
                    Height = designHeight,
                    ClipToBounds = true
                };
                lyricsDesign.Children.Add(content);
                hosted = new Viewbox
                {
                    Child = lyricsDesign,
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.Both
                };
            }
            else
            {
                hosted = new Viewbox { Child = content, Stretch = Stretch.Fill };
            }

            var root = new Grid
            {
                ClipToBounds = true,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            root.Children.Add(hosted);

            var scale = new ScaleTransform();
            var rotate = new RotateTransform();
            var translate = new TranslateTransform();
            root.RenderTransform = new TransformGroup { Children = { scale, rotate, translate } };

            host = new PluginHost
            {
                Panel = panel,
                Root = root,
                Scale = scale,
                Rotate = rotate,
                Translate = translate,
                Lyrics = panel as ILyricsShowPanel,
                LyricsDesign = lyricsDesign,
                LyricsRoot = lyricsRoot
            };
            _pluginHosts[element.Id] = host;
        }

        if (element.Kind == ShowElementKind.Spectrum && !string.Equals(host.Style, element.SpectrumStyle, StringComparison.Ordinal))
        {
            if (host.Panel is IShowPanelStyle style) style.SetStyle(element.SpectrumStyle);
            host.Style = element.SpectrumStyle;
        }

        if (element.Kind == ShowElementKind.Spectrum)
        {
            var resolvedAccent = ResolveAccentHex(element.Color);
            if (!string.Equals(host.Accent, resolvedAccent, StringComparison.OrdinalIgnoreCase))
            {
                if (host.Panel is IShowPanelAccent accent) accent.SetAccent(resolvedAccent);
                host.Accent = resolvedAccent;
            }
        }

        if (element.Kind == ShowElementKind.LyricsPanel && host.Panel is ILyricsShowPanelOptions lyricsOptions)
        {
            var alignment = element.Alignment is "Center" or "Right" ? element.Alignment : "Left";
            if (host.ShowTranslation != element.ShowTranslation
                || host.ShowRomanization != element.ShowRomanization
                || host.ShowBackground != element.ShowBackground
                || !string.Equals(host.Alignment, alignment, StringComparison.Ordinal))
            {
                lyricsOptions.SetDisplay(element.ShowTranslation, element.ShowRomanization, alignment, element.ShowBackground);
                host.ShowTranslation = element.ShowTranslation;
                host.ShowRomanization = element.ShowRomanization;
                host.ShowBackground = element.ShowBackground;
                host.Alignment = alignment;
            }
        }

        if (element.Kind == ShowElementKind.LyricsPanel && host.LyricsDesign is not null)
        {
            var designHeight = ComputeLyricsDesignHeight(element);
            host.LyricsDesign.Width = LyricsPanelDesignWidth;
            host.LyricsDesign.Height = designHeight;
            if (host.LyricsRoot is not null)
            {
                host.LyricsRoot.Width = LyricsPanelDesignWidth;
                host.LyricsRoot.Height = designHeight;
            }
        }

        host.Element = element;
        host.Root.Width = Math.Max(1, element.Width);
        host.Root.Height = Math.Max(1, element.Height);
        UpdatePluginHostVisual(host);
        if (host.Lyrics is not null && DataLyricsPanel() is { } lyricsFrame)
            host.Lyrics.Render(lyricsFrame);
        return host;
    }

    private static double ComputeLyricsDesignHeight(ShowSceneElement element) =>
        Math.Clamp(LyricsPanelDesignWidth * (Math.Max(1, element.Height) / Math.Max(1, element.Width)), 220, 720);

    private void UpdatePluginHostVisual(PluginHost host)
    {
        if (host.Element is not { } element) return;

        host.Root.Opacity = Math.Clamp(element.Opacity, 0, 1);
        host.Rotate.Angle = element.Rotation;
        host.Translate.X = element.X;
        host.Translate.Y = element.Y;
        var scale = element.PulseOnBeat ? 1 + Math.Clamp(DataDouble("BeatPulse"), 0, 1) * 0.022 : 1;
        host.Scale.ScaleX = scale;
        host.Scale.ScaleY = scale;
    }

    private void OnSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 编辑器的数据源就是 ShowViewModel，插件装卸直接在这里收到。
        if (e.PropertyName == nameof(ShowViewModel.ShowPanelsRevision))
        {
            SyncElements();
            return;
        }

        // 只有画面会用到的字段才重画，像 EffectTitle 之类的不用管。
        if (e.PropertyName is "Cover" or "CoverAccentHex" or "Title" or "Artist" or "Album" or "SourceName" or "LyricText"
            or "LyricTranslation" or "LyricRomanization" or "ShowName" or "ShowEnglishName"
            or "PlaybackStateText" or "IsPlaying" or "BeatPulse" or "Scene" or null
            or "Fraction" or "PositionText" or "DurationText" or "RemainingText" or "LyricsPanel")
        {
            foreach (var child in Children)
                if (child is SceneLayer layer) layer.InvalidateVisual();
            if (e.PropertyName is "CoverAccentHex" or "Scene" or null)
                UpdateSpectrumAccents();
            var lyricsFrame = DataLyricsPanel();
            foreach (var host in _pluginHosts.Values)
            {
                UpdatePluginHostVisual(host);
                if (host.Lyrics is not null && lyricsFrame is not null)
                    host.Lyrics.Render(lyricsFrame);
            }
            foreach (var host in _imageHosts.Values)
                UpdateImageHostVisual(host);
            foreach (var host in _missingHosts.Values)
                UpdateMissingHostVisual(host);
        }
    }

    private void UpdateSpectrumAccents()
    {
        foreach (var host in _pluginHosts.Values)
        {
            if (host.Element is not { Kind: ShowElementKind.Spectrum } element) continue;
            var resolvedAccent = ResolveAccentHex(element.Color);
            if (string.Equals(host.Accent, resolvedAccent, StringComparison.OrdinalIgnoreCase)) continue;
            if (host.Panel is IShowPanelAccent accent) accent.SetAccent(resolvedAccent);
            host.Accent = resolvedAccent;
        }
    }

    private void DrawElements(DrawingContext dc, List<ShowSceneElement> elements)
    {
        if (elements.Count == 0) return;

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, StageWidth, StageHeight)));
        try
        {
            var accent = ParseAccent(DataString("CoverAccentHex"));
            var beat = Math.Clamp(DataDouble("BeatPulse"), 0, 1);
            var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip is > 0 and var dip ? dip : 1.0;

            foreach (var element in elements)
            {
                dc.PushOpacity(Math.Clamp(element.Opacity, 0, 1));

                var width = Math.Max(1, element.Width);
                var height = Math.Max(1, element.Height);
                var pulsable = element.PulseOnBeat && element.Kind is ShowElementKind.Cover or ShowElementKind.Rectangle
                    or ShowElementKind.HoloRing or ShowElementKind.Glow;
                var scale = pulsable ? 1 + beat * 0.022 : 1;
                var transform = new TransformGroup();
                transform.Children.Add(new ScaleTransform(scale, scale, width / 2, height / 2));
                transform.Children.Add(new RotateTransform(element.Rotation, width / 2, height / 2));
                transform.Children.Add(new TranslateTransform(element.X, element.Y));
                dc.PushTransform(transform);
                try
                {
                    switch (element.Kind)
                    {
                        case ShowElementKind.Cover:
                            DrawCover(dc, element, width, height, accent, pixelsPerDip);
                            break;
                        case ShowElementKind.Title:
                            DrawText(dc, element, width, height, ResolveTitle(), element.FontSize <= 0 ? 56 : element.FontSize,
                                ResolveFace(element, BoldFace), pixelsPerDip, 1.0);
                            break;
                        case ShowElementKind.Artist:
                            DrawText(dc, element, width, height, ResolveArtist(), element.FontSize <= 0 ? 24 : element.FontSize,
                                ResolveFace(element, RegularFace), pixelsPerDip, 1.0);
                            break;
                        case ShowElementKind.Header:
                            DrawHeader(dc, element, width, height, accent, pixelsPerDip);
                            break;
                        case ShowElementKind.ShowTitle:
                            DrawShowTitle(dc, element, width, height, pixelsPerDip);
                            break;
                        case ShowElementKind.PlaybackStatus:
                            DrawPlaybackStatus(dc, element, width, height, accent, pixelsPerDip);
                            break;
                        case ShowElementKind.MediaText:
                            DrawText(dc, element, width, height, ResolveMediaText(element),
                                element.FontSize <= 0 ? 28 : element.FontSize, ResolveFace(element, RegularFace), pixelsPerDip, 1.0);
                            break;
                        case ShowElementKind.Lyrics:
                            DrawLyrics(dc, element, width, height, pixelsPerDip);
                            break;
                        case ShowElementKind.LyricsPanel:
                            DrawSampleLyricsPanel(dc, element, width, height, pixelsPerDip);
                            break;
                        case ShowElementKind.Spectrum:
                            DrawSampleSpectrum(dc, element, width, height, accent);
                            break;
                        case ShowElementKind.Progress:
                            DrawProgress(dc, element, width, height, accent, pixelsPerDip);
                            break;
                        case ShowElementKind.Text:
                            DrawFreeText(dc, element, width, height, pixelsPerDip);
                            break;
                        case ShowElementKind.Clock:
                            DrawClock(dc, element, width, height, pixelsPerDip);
                            break;
                        case ShowElementKind.Date:
                            DrawDate(dc, element, width, height, pixelsPerDip);
                            break;
                        case ShowElementKind.Rectangle:
                            DrawRectangleShape(dc, element, width, height);
                            break;
                        case ShowElementKind.VinylRecord:
                            DrawVinylRecord(dc, element, width, height, accent, pixelsPerDip);
                            break;
                        case ShowElementKind.HoloRing:
                            DrawHoloRing(dc, element, width, height, accent);
                            break;
                        case ShowElementKind.Glow:
                            DrawGlow(dc, element, width, height, accent);
                            break;
                        case ShowElementKind.WarningTape:
                            DrawWarningTape(dc, element, width, height);
                            break;
                        case ShowElementKind.SealTape:
                            DrawSealTape(dc, element, width, height, pixelsPerDip);
                            break;
                        case ShowElementKind.BrandLogo:
                            DrawBrandLogo(dc, element, width, height);
                            break;
                    }

                    if (element.StrokeEnabled)
                        DrawTextStroke(dc, element, width, height, pixelsPerDip);
                    if (element.BorderEnabled)
                        DrawElementBorder(dc, element, width, height);
                }
                finally
                {
                    dc.Pop();
                }

                dc.Pop();
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private void DrawCover(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent, double pixelsPerDip)
    {
        var style = element.CoverStyle;
        var framed = style is "Frame" or "RoundedFrame" or "CircleFrame";
        var polaroid = style == "Polaroid";
        var circle = style is "Circle" or "CircleFrame";
        var rect = new Rect(0, 0, width, height);
        var inset = framed || polaroid ? Math.Max(6, Math.Min(width, height) * (polaroid ? 0.06 : 0.028)) : 0;
        var bottomExtra = polaroid ? Math.Max(10, height * 0.08) : 0;
        var imageRect = inset > 0
            ? new Rect(inset, inset, Math.Max(1, width - inset * 2), Math.Max(1, height - inset * 2 - bottomExtra))
            : rect;
        var radius = style switch
        {
            "Square" or "Frame" => 0,
            "Circle" or "CircleFrame" => Math.Min(imageRect.Width, imageRect.Height) / 2,
            _ => Math.Clamp(element.CornerRadius, 0, Math.Min(imageRect.Width, imageRect.Height) / 2)
        };
        Geometry geometry = circle
            ? new EllipseGeometry(
                new Point(imageRect.X + imageRect.Width / 2, imageRect.Y + imageRect.Height / 2),
                imageRect.Width / 2, imageRect.Height / 2)
            : new RectangleGeometry(imageRect, radius, radius);

        if (polaroid)
        {
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), null,
                ShiftGeometry(new RectangleGeometry(rect, 4, 4), Math.Min(14, height * 0.03)));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0xF4, 0xF1, 0xEA)),
                new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), 1), rect, 4, 4);
        }
        else if (style == "Frame")
        {
            // 方形四角框沿用证物框的深色底板。圆形框和圆角框不能铺这块方板，否则圆外面会露出黑边。
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x12, 0x14, 0x1A)),
                new Pen(new SolidColorBrush(Color.FromRgb(0x2E, 0x32, 0x3C)), 1), rect);
        }
        else if (framed)
        {
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), null, ShiftGeometry(geometry, Math.Min(14, height * 0.03)));
        }
        else
        {
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), null, ShiftGeometry(geometry, Math.Min(14, height * 0.03)));
        }

        var fallback = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xDD, accent.R, accent.G, accent.B), 0),
                new GradientStop(Color.FromRgb(0x12, 0x18, 0x28), 1)
            }
        };
        dc.DrawGeometry(fallback, null, geometry);

        dc.PushClip(geometry);
        try
        {
            var rotated = false;
            if (element.SpinWhenPlaying)
            {
                dc.PushTransform(new RotateTransform(
                    _coverSpinAngle,
                    imageRect.X + imageRect.Width / 2,
                    imageRect.Y + imageRect.Height / 2));
                rotated = true;
            }
            try
            {
                var cover = DataImage("Cover");
                if (cover is not null)
                    DrawImageFilled(dc, cover, imageRect);
                else
                    DrawCoverPlaceholder(dc, width, height, pixelsPerDip);
            }
            finally
            {
                if (rotated) dc.Pop();
            }
        }
        finally
        {
            dc.Pop();
        }

        var frameColor = ResolveColor(element.Color, Color.FromRgb(0xF5, 0xC8, 0x00));
        if (style is "Frame" or "RoundedFrame")
        {
            DrawCornerFrame(dc, width, height, frameColor);
            return;
        }

        if (style == "CircleFrame")
        {
            var ring = Math.Max(3, Math.Min(width, height) * 0.018);
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(frameColor), ring),
                new Point(width / 2, height / 2), width / 2 - ring, height / 2 - ring);
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)), 1.2),
                new Point(width / 2, height / 2), Math.Min(imageRect.Width, imageRect.Height) / 2, Math.Min(imageRect.Width, imageRect.Height) / 2);
            return;
        }

        if (!polaroid)
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1.5), geometry);
    }

    private static Geometry ShiftGeometry(Geometry geometry, double dy)
    {
        var shifted = geometry.Clone();
        shifted.Transform = new TranslateTransform(0, dy);
        return shifted;
    }

    /// <summary>四角粗 L 线，臂长和线宽随封面大小缩放。</summary>
    private static void DrawCornerFrame(DrawingContext dc, double width, double height, Color color)
    {
        var side = Math.Min(width, height);
        var arm = Math.Max(12, side * 0.13);
        var pen = new Pen(new SolidColorBrush(color), Math.Max(2, side * 0.011))
        {
            StartLineCap = PenLineCap.Square,
            EndLineCap = PenLineCap.Square
        };
        pen.Freeze();

        var corners = new StreamGeometry();
        using (var ctx = corners.Open())
        {
            ctx.BeginFigure(new Point(0, arm), false, false);
            ctx.LineTo(new Point(0, 0), true, false);
            ctx.LineTo(new Point(arm, 0), true, false);

            ctx.BeginFigure(new Point(width - arm, 0), false, false);
            ctx.LineTo(new Point(width, 0), true, false);
            ctx.LineTo(new Point(width, arm), true, false);

            ctx.BeginFigure(new Point(0, height - arm), false, false);
            ctx.LineTo(new Point(0, height), true, false);
            ctx.LineTo(new Point(arm, height), true, false);

            ctx.BeginFigure(new Point(width - arm, height), false, false);
            ctx.LineTo(new Point(width, height), true, false);
            ctx.LineTo(new Point(width, height - arm), true, false);
        }
        corners.Freeze();
        dc.DrawGeometry(null, pen, corners);
    }

    /// <summary>封条：一条纯色横带，中间写字，斜着贴就靠元素自己的旋转。</summary>
    private void DrawSealTape(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var tape = ResolveColor(element.Color, Color.FromRgb(0xF5, 0xC8, 0x00));
        dc.DrawRectangle(new SolidColorBrush(tape), null, new Rect(0, 0, width, height));

        var text = string.IsNullOrWhiteSpace(element.Text) ? "DO NOT CROSS" : element.Text;
        var fontSize = element.FontSize <= 0 ? Math.Max(10, height * 0.5) : element.FontSize;
        // 浅色封条配深字，深色封条配白字。
        var luminance = 0.299 * tape.R + 0.587 * tape.G + 0.114 * tape.B;
        var ink = luminance > 150 ? Color.FromRgb(0x0D, 0x0E, 0x11) : Colors.White;
        var line = MakeLine(text, fontSize, new SolidColorBrush(ink), BoldFace, TextAlignment.Center, width, pixelsPerDip);
        dc.DrawText(line, new Point(0, Math.Max(0, (height - line.Height) / 2)));
    }

    private static void DrawImageFilled(DrawingContext dc, ImageSource image, Rect dest)
    {
        // ImageBrush 的 UniformToFill 负责居中裁切，避免封面被拉扁。
        var brush = new ImageBrush(image)
        {
            Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center
        };
        dc.DrawRectangle(brush, null, dest);
    }

    private void DrawCoverPlaceholder(DrawingContext dc, double width, double height, double pixelsPerDip)
    {
        var size = Math.Min(width, height) * 0.26;
        var text = new FormattedText("\uE8D6", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            IconFace, Math.Max(8, size), new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)), pixelsPerDip)
        {
            TextAlignment = TextAlignment.Center,
            MaxTextWidth = width,
            MaxLineCount = 1
        };
        dc.DrawText(text, new Point(0, (height - text.Height) / 2));
    }

    private void DrawText(DrawingContext dc, ShowSceneElement element, double width, double height, string text,
        double fontSize, Typeface face, double pixelsPerDip, double maxOpacity)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var color = ResolveColor(element.Color, Colors.White);
        var brush = new SolidColorBrush(WithAlpha(color, (byte)Math.Round(0xB8 * maxOpacity)));
        if (maxOpacity >= 0.99) brush = new SolidColorBrush(color);
        var formatted = MakeLine(text, fontSize, brush, face, ParseAlignment(element.Alignment), width, pixelsPerDip);
        dc.DrawText(formatted, new Point(0, Math.Max(0, (height - formatted.Height) / 2)));
    }

    private void DrawLyrics(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var main = DataString("LyricText");
        var translation = DataString("LyricTranslation");
        var romanization = DataString("LyricRomanization");
        if (UseSampleText)
        {
            if (string.IsNullOrWhiteSpace(main)) main = "当前歌词会显示在这里";
            if (string.IsNullOrWhiteSpace(translation)) translation = "译文会跟着歌词一起出现";
            if (string.IsNullOrWhiteSpace(romanization)) romanization = "ローマ字";
        }
        if (string.IsNullOrWhiteSpace(main)) return;

        var fontSize = element.FontSize <= 0 ? 42 : element.FontSize;
        var alignment = ParseAlignment(element.Alignment);
        var color = ResolveColor(element.Color, Colors.White);
        var regular = ResolveFace(element, RegularFace);
        var bold = ResolveFace(element, SemiBoldFace);
        var lines = new List<(FormattedText Text, double GapBefore)>();

        if (element.ShowRomanization && !string.IsNullOrWhiteSpace(romanization))
        {
            lines.Add((MakeLine(romanization, fontSize * 0.46, new SolidColorBrush(WithAlpha(color, 0x8C)), regular, alignment, width, pixelsPerDip), 0));
        }
        lines.Add((MakeLine(main, fontSize, new SolidColorBrush(color), bold, alignment, width, pixelsPerDip),
            lines.Count > 0 ? fontSize * 0.12 : 0));
        if (element.ShowTranslation && !string.IsNullOrWhiteSpace(translation))
        {
            lines.Add((MakeLine(translation, fontSize * 0.56, new SolidColorBrush(WithAlpha(color, 0xB8)), regular, alignment, width, pixelsPerDip), fontSize * 0.16));
        }

        var totalHeight = lines.Sum(line => line.Text.Height + line.GapBefore);
        var y = Math.Max(0, (height - totalHeight) / 2);
        foreach (var (line, gap) in lines)
        {
            y += gap;
            dc.DrawText(line, new Point(0, y));
            y += line.Height;
        }
    }

    private void DrawSampleLyricsPanel(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var alignment = ParseAlignment(element.Alignment);
        var color = ResolveColor(element.Color, Colors.White);
        var regular = ResolveFace(element, RegularFace);
        var bold = ResolveFace(element, SemiBoldFace);
        var mainSize = Math.Clamp(Math.Min(width * 0.048, height * 0.072), 20, 34);
        var subSize = mainSize * 0.56;
        var romaSize = mainSize * 0.44;
        var padX = Math.Clamp(width * 0.04, 12, 28);
        var textWidth = Math.Max(1, width - padX * 2);

        var lines = new List<(FormattedText Text, double GapBefore)>
        {
            (MakeLine("星光落在窗沿上", mainSize * 0.78, new SolidColorBrush(WithAlpha(color, 0x52)), regular, alignment, textWidth, pixelsPerDip), 0)
        };
        if (element.ShowRomanization)
            lines.Add((MakeLine("hoshikage ga madobe ni ochite", romaSize, new SolidColorBrush(WithAlpha(color, 0x8A)), regular, alignment, textWidth, pixelsPerDip), mainSize * 0.55));
        lines.Add((MakeLine("这一句正在随旋律轻轻亮起", mainSize, new SolidColorBrush(color), bold, alignment, textWidth, pixelsPerDip),
            element.ShowRomanization ? mainSize * 0.14 : mainSize * 0.55));
        if (element.ShowTranslation)
            lines.Add((MakeLine("译文与和声会在这里柔和呈现", subSize, new SolidColorBrush(WithAlpha(color, 0xB8)), regular, alignment, textWidth, pixelsPerDip), mainSize * 0.18));
        lines.Add((MakeLine("晚风吹过静谧的街角", mainSize * 0.78, new SolidColorBrush(WithAlpha(color, 0x58)), regular, alignment, textWidth, pixelsPerDip), mainSize * 0.62));
        lines.Add((MakeLine("把未完的心事留在副歌里", mainSize * 0.78, new SolidColorBrush(WithAlpha(color, 0x38)), regular, alignment, textWidth, pixelsPerDip), mainSize * 0.42));

        var totalHeight = lines.Sum(l => l.Text.Height + l.GapBefore);
        var y = Math.Max(8, (height - totalHeight) / 2);
        foreach (var (line, gap) in lines)
        {
            y += gap;
            if (y + line.Height > height + 4) break;
            dc.DrawText(line, new Point(padX, y));
            y += line.Height;
        }
    }

    private void DrawSampleSpectrum(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent)
    {
        var color = ResolveColor(element.Color, accent);
        var count = Math.Clamp(element.BarCount <= 0 ? 36 : element.BarCount, 12, 72);
        var style = element.SpectrumStyle ?? "镜像柱";
        var step = width / count;

        if (style.Contains("叠浪", StringComparison.Ordinal))
        {
            for (var wave = 0; wave < 2; wave++)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(0, height), true, true);
                    for (var i = 0; i <= count; i++)
                    {
                        var t = i / (double)count;
                        var amp = 0.25 + 0.5 * Math.Abs(Math.Sin(t * Math.PI * (2.6 + wave * 0.8) + wave * 1.1));
                        var y = height - amp * height * (wave == 0 ? 0.82 : 0.55);
                        ctx.LineTo(new Point(t * width, y), true, true);
                    }
                    ctx.LineTo(new Point(width, height), true, true);
                }
                geo.Freeze();
                dc.DrawGeometry(new SolidColorBrush(WithAlpha(color, wave == 0 ? (byte)0x55 : (byte)0x90)), null, geo);
            }
            return;
        }

        var isLine = style.Contains("细线", StringComparison.Ordinal);
        var isMirror = style.Contains("镜像", StringComparison.Ordinal);
        var barWidth = isLine ? Math.Max(1.8, step * 0.26) : Math.Max(2.5, step * 0.56);
        var brush = new SolidColorBrush(color);
        var glowBrush = new SolidColorBrush(WithAlpha(color, 0x38));
        var isGlow = style.Contains("辉光", StringComparison.Ordinal);

        for (var i = 0; i < count; i++)
        {
            var t = i / (double)Math.Max(1, count - 1);
            var env = Math.Sin(t * Math.PI);
            var amp = 0.14 + 0.8 * env * (0.45 + 0.55 * Math.Abs(Math.Sin(i * 0.62 + 0.4)));
            var barH = Math.Max(4, height * amp * (isMirror ? 0.92 : 0.88));
            var x = i * step + (step - barWidth) / 2;
            var y = isMirror ? (height - barH) / 2 : height - barH;
            var radius = Math.Min(barWidth / 2, barH / 2);

            if (isGlow)
                dc.DrawRoundedRectangle(glowBrush, null, new Rect(x - 2, y - 3, barWidth + 4, barH + 6), radius + 1.5, radius + 1.5);
            dc.DrawRoundedRectangle(brush, null, new Rect(x, y, barWidth, barH), radius, radius);
        }
    }

    private void DrawProgress(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent, double pixelsPerDip)
    {
        var fraction = Math.Clamp(DataDouble("Fraction"), 0, 1);
        var color = ResolveColor(element.Color, accent);
        var showTimes = element.ShowTimes && height >= 26;
        var timeSize = Math.Min(16, Math.Max(11, element.FontSize <= 0 ? 13 : Math.Min(16, element.FontSize)));
        var timeHeight = showTimes ? timeSize * 1.5 : 0;
        var thick = element.CoverStyle == "Thick";
        var square = element.CoverStyle == "Square";
        var trackHeight = thick
            ? Math.Min(18, Math.Max(8, (height - timeHeight) * 0.42))
            : Math.Min(10, Math.Max(4, (height - timeHeight) * 0.24));
        var radius = square ? 0 : trackHeight / 2;
        var trackY = showTimes ? Math.Max(0, (height - timeHeight - trackHeight) / 2) : (height - trackHeight) / 2;

        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)), null,
            new Rect(0, trackY, width, trackHeight), radius, radius);

        if (fraction > 0.001)
        {
            var fillWidth = Math.Max(trackHeight, width * fraction);
            dc.DrawRoundedRectangle(new SolidColorBrush(color), null,
                new Rect(0, trackY, Math.Min(width, fillWidth), trackHeight), radius, radius);
        }

        if (!showTimes) return;

        var timeColor = color;
        if (timeColor.A == 255) timeColor.A = 0x99;
        var timeBrush = new SolidColorBrush(timeColor);
        var position = DataString("ProgressPosition");
        var duration = DataString("ProgressDuration");
        var top = height - timeHeight;
        var left = MakeLine(string.IsNullOrWhiteSpace(position) ? "0:00" : position, timeSize, timeBrush, MonoFace, TextAlignment.Left, width, pixelsPerDip);
        var right = MakeLine(string.IsNullOrWhiteSpace(duration) ? "0:00" : duration, timeSize, timeBrush, MonoFace, TextAlignment.Right, width, pixelsPerDip);
        dc.DrawText(left, new Point(0, top + Math.Max(0, (timeHeight - left.Height) / 2)));
        dc.DrawText(right, new Point(0, top + Math.Max(0, (timeHeight - right.Height) / 2)));
    }

    private void DrawHeader(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent, double pixelsPerDip)
    {
        var fontSize = element.FontSize <= 0 ? 17 : element.FontSize;
        var color = ResolveColor(element.Color, Colors.White);
        var name = DataString("ShowName");
        if (string.IsNullOrWhiteSpace(name)) name = "次元电台";
        var english = DataString("ShowEnglishName");
        var state = DataString("PlaybackStateText");
        var alignment = ParseAlignment(element.Alignment);

        if (alignment == TextAlignment.Center)
        {
            var centered = MakeLine(english.Length > 0 ? $"{name}  {english}" : name, fontSize, new SolidColorBrush(color),
                SemiBoldFace, TextAlignment.Center, width, pixelsPerDip);
            dc.DrawText(centered, new Point(0, Math.Max(0, (height - centered.Height) / 2)));
            return;
        }

        var nameText = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            SemiBoldFace, fontSize, new SolidColorBrush(color), pixelsPerDip);
        var nameWidth = nameText.WidthIncludingTrailingWhitespace;
        var stateWidth = 0.0;
        if (!string.IsNullOrWhiteSpace(state) && width > 240)
        {
            var stateText = new FormattedText($"● {state}", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                SemiBoldFace, fontSize * 0.66, new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)), pixelsPerDip);
            stateWidth = stateText.WidthIncludingTrailingWhitespace + 20;
            if (width - stateWidth > 80)
            {
                // 状态圆点单独用强调色画，后面的字留白。
                dc.DrawEllipse(new SolidColorBrush(accent), null, new Point(width - stateWidth + 5, height / 2), 3.2, 3.2);
                var stateOnly = MakeLine(state, fontSize * 0.66, new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
                    SemiBoldFace, TextAlignment.Right, width, pixelsPerDip);
                dc.DrawText(stateOnly, new Point(0, Math.Max(0, (height - stateOnly.Height) / 2)));
            }
            else
            {
                stateWidth = 0;
            }
        }

        var maxNameWidth = Math.Max(40, width - stateWidth - 12);
        var nameFormatted = MakeLine(name, fontSize, new SolidColorBrush(color), SemiBoldFace, TextAlignment.Left, maxNameWidth, pixelsPerDip);
        var nameY = Math.Max(0, (height - nameFormatted.Height) / 2);
        dc.DrawText(nameFormatted, new Point(0, nameY));

        if (string.IsNullOrWhiteSpace(english)) return;
        var englishText = new FormattedText(english, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            RegularFace, fontSize * 0.58, new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)), pixelsPerDip);
        var englishX = nameWidth + 12;
        if (englishX + englishText.WidthIncludingTrailingWhitespace <= maxNameWidth)
            dc.DrawText(englishText, new Point(englishX, nameY + (nameFormatted.Height - englishText.Height) / 2 + 1));
    }

    private void DrawShowTitle(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var fontSize = element.FontSize <= 0 ? 17 : element.FontSize;
        var color = ResolveColor(element.Color, Colors.White);
        var name = DataString("ShowName");
        if (string.IsNullOrWhiteSpace(name)) name = "次元电台";
        var english = DataString("ShowEnglishName");
        var alignment = ParseAlignment(element.Alignment);
        var nameBrush = new SolidColorBrush(color);

        if (alignment != TextAlignment.Left || string.IsNullOrWhiteSpace(english))
        {
            var line = alignment == TextAlignment.Left || string.IsNullOrWhiteSpace(english)
                ? name
                : $"{name}  {english}";
            var formatted = MakeLine(line, fontSize, nameBrush, SemiBoldFace, alignment, width, pixelsPerDip);
            dc.DrawText(formatted, new Point(0, Math.Max(0, (height - formatted.Height) / 2)));
            return;
        }

        var nameText = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            SemiBoldFace, fontSize, nameBrush, pixelsPerDip);
        var nameWidth = nameText.WidthIncludingTrailingWhitespace;
        var nameFormatted = MakeLine(name, fontSize, nameBrush, SemiBoldFace, TextAlignment.Left, width, pixelsPerDip);
        var nameY = Math.Max(0, (height - nameFormatted.Height) / 2);
        dc.DrawText(nameFormatted, new Point(0, nameY));

        var englishText = new FormattedText(english, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            RegularFace, fontSize * 0.58, new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)), pixelsPerDip);
        var englishX = nameWidth + 12;
        if (englishX + englishText.WidthIncludingTrailingWhitespace <= width)
            dc.DrawText(englishText, new Point(englishX, nameY + (nameFormatted.Height - englishText.Height) / 2 + 1));
    }

    private void DrawPlaybackStatus(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent, double pixelsPerDip)
    {
        var state = DataString("PlaybackStateText");
        if (string.IsNullOrWhiteSpace(state))
        {
            if (!UseSampleText) return;
            state = "PLAYING";
        }

        var fontSize = element.FontSize <= 0 ? 12 : element.FontSize;
        var color = ResolveColor(element.Color, Colors.White);
        var alignment = ParseAlignment(element.Alignment);
        var textBrush = new SolidColorBrush(Color.FromArgb(0xB8, color.R, color.G, color.B));
        var formatted = MakeLine(state, fontSize, textBrush, SemiBoldFace, alignment, Math.Max(1, width - 16), pixelsPerDip);
        var textY = Math.Max(0, (height - formatted.Height) / 2);
        var textWidth = formatted.WidthIncludingTrailingWhitespace;
        var dotX = alignment switch
        {
            TextAlignment.Right => Math.Max(4, width - textWidth - 12),
            TextAlignment.Center => Math.Max(4, (width - textWidth) / 2 - 10),
            _ => 5
        };
        var textX = alignment switch
        {
            TextAlignment.Right => 16,
            TextAlignment.Center => 10,
            _ => 14
        };

        dc.DrawEllipse(new SolidColorBrush(accent), null, new Point(dotX, height / 2), 3.2, 3.2);
        dc.DrawText(formatted, new Point(textX, textY));
    }

    /// <summary>自由文本控件：内容来自元素本身，支持换行，竖向居中。</summary>
    private void DrawFreeText(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var text = element.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        var fontSize = element.FontSize <= 0 ? 32 : element.FontSize;
        var brush = new SolidColorBrush(ResolveColor(element.Color, Colors.White));
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            ResolveFace(element, RegularFace), Math.Max(1, fontSize), brush, pixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, width),
            MaxTextHeight = Math.Max(1, height),
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = ParseAlignment(element.Alignment)
        };
        dc.DrawText(formatted, new Point(0, Math.Max(0, (height - formatted.Height) / 2)));
    }

    private void DrawClock(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var text = DateTime.Now.ToString(element.ShowSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);
        DrawSimpleText(dc, element, width, height, text, element.FontSize <= 0 ? 44 : element.FontSize, ResolveFace(element, SemiBoldFace), pixelsPerDip);
    }

    private static readonly string[] WeekdayNames = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];

    private void DrawDate(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var now = DateTime.Now;
        var text = $"{now.Month}月{now.Day}日";
        if (element.ShowWeekday) text += " " + WeekdayNames[(int)now.DayOfWeek];
        DrawSimpleText(dc, element, width, height, text, element.FontSize <= 0 ? 20 : element.FontSize, ResolveFace(element, RegularFace), pixelsPerDip);
    }

    private void DrawSimpleText(DrawingContext dc, ShowSceneElement element, double width, double height, string text,
        double fontSize, Typeface face, double pixelsPerDip)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var brush = new SolidColorBrush(ResolveColor(element.Color, Colors.White));
        var formatted = MakeLine(text, fontSize, brush, face, ParseAlignment(element.Alignment), width, pixelsPerDip);
        dc.DrawText(formatted, new Point(0, Math.Max(0, (height - formatted.Height) / 2)));
    }

    private Color ResolveVinylColor(ShowSceneElement element) => element.CoverStyle switch
    {
        "Black" => Color.FromRgb(0x1C, 0x1C, 0x22),
        "White" => Color.FromRgb(0xF1, 0xED, 0xF6),
        _ => ResolveColor(ShowVinylColors.Normalize(element.Color), Color.FromRgb(0xF1, 0xED, 0xF6))
    };

    private static Color MixVinyl(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private static double VinylLuminance(Color color) => 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;

    private void DrawVinylRecord(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent, double pixelsPerDip)
    {
        var size = Math.Min(width, height);
        var radius = size / 2;
        if (radius < 2) return;

        var cx = width / 2;
        var cy = height / 2;
        var center = new Point(cx, cy);

        // 白胶唱片：浅色盘面亮在左上，沟槽跟着整盘转；盘心圆标直接用当前封面
        var angle = DataBool("IsPlaying") ? Environment.TickCount64 * 0.036 % 360 : 0;
        dc.PushTransform(new RotateTransform(angle, cx, cy));
        try
        {
            var disc = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.34, 0.27),
                RadiusX = 0.86,
                RadiusY = 0.86
            };
            var discColor = ResolveVinylColor(element);
            disc.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.White, 0.28), 0));
            disc.GradientStops.Add(new GradientStop(discColor, 0.46));
            disc.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.Black, 0.18), 0.82));
            disc.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.Black, 0.32), 0.97));
            disc.GradientStops.Add(new GradientStop(MixVinyl(discColor, Colors.Black, 0.46), 1));
            dc.DrawEllipse(disc, new Pen(new SolidColorBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF)), Math.Max(1, size * 0.0048)), center, radius, radius);

            var groove = VinylLuminance(discColor) < 140 ? Colors.White : Color.FromRgb(12, 12, 20);
            for (var index = 0; index < 26; index++)
            {
                var ratio = 0.30 + index / 25.0 * 0.66;
                var alpha = (byte)(index % 5 == 0 ? 0x24 : 0x0F);
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, groove.R, groove.G, groove.B)), Math.Max(0.7, size * 0.0024));
                dc.DrawEllipse(null, pen, center, radius * ratio, radius * ratio);
            }

            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)), Math.Max(1, size * 0.005)), center, radius * 0.986, radius * 0.986);

            var labelRadius = radius * 0.506;
            var cover = DataImage("Cover");
            if (cover is not null)
            {
                dc.PushClip(new EllipseGeometry(center, labelRadius, labelRadius));
                try
                {
                    dc.DrawRectangle(new ImageBrush(cover) { Stretch = Stretch.UniformToFill }, null,
                        new Rect(cx - labelRadius, cy - labelRadius, labelRadius * 2, labelRadius * 2));
                }
                finally
                {
                    dc.Pop();
                }
            }
            else
            {
                dc.DrawEllipse(new SolidColorBrush(WithAlpha(accent, 0xE0)), null, center, labelRadius, labelRadius);
            }

            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), Math.Max(1, size * 0.003)), center, labelRadius, labelRadius);
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)), 1), center, labelRadius * 1.045, labelRadius * 1.045);
            var hole = Math.Max(2, size * 0.016);
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x1C)), null, center, hole, hole);
        }
        finally
        {
            dc.Pop();
        }
    }

    private void UpdateAnimTimer(ShowScene scene)
    {
        var needsFast = scene.Elements.Any(e => e.IsVisible && (
            e.Kind is ShowElementKind.HoloRing or ShowElementKind.VinylRecord or ShowElementKind.BrandLogo
            || (e.Kind == ShowElementKind.Cover && e.SpinWhenPlaying)));
        var needsSlow = !needsFast && scene.Elements.Any(e => e.IsVisible && e.Kind is ShowElementKind.Clock or ShowElementKind.Date);

        if (!needsFast && !needsSlow)
        {
            StopAnimTimer();
            return;
        }

        var interval = TimeSpan.FromMilliseconds(needsFast ? 33 : 1000);
        if (_animTimer is null)
        {
            _animTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render)
            {
                Interval = interval
            };
            _animTimer.Tick += OnAnimTimerTick;
        }
        else if (_animTimer.Interval != interval)
        {
            _animTimer.Interval = interval;
        }

        if (!_animTimer.IsEnabled) _animTimer.Start();
    }

    private void StopAnimTimer()
    {
        _lastSpinTick = 0;
        if (_animTimer is null) return;
        _animTimer.Stop();
        _animTimer.Tick -= OnAnimTimerTick;
        _animTimer = null;
    }

    private void OnAnimTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _scene is null)
        {
            StopAnimTimer();
            return;
        }

        var now = Environment.TickCount64;
        var playing = DataBool("IsPlaying");
        if (_lastSpinTick > 0 && playing)
        {
            var dt = Math.Clamp(now - _lastSpinTick, 0, 120);
            _coverSpinAngle = (_coverSpinAngle + dt * 0.024) % 360;
        }
        _lastSpinTick = now;

        // 暂停且无常转全息光环时，仅按 1 秒节流刷新时钟/日期，避免 30fps 空转重绘。
        if (!playing && !_scene.Elements.Any(el => el.IsVisible && el.Kind == ShowElementKind.HoloRing))
        {
            var hasClock = _scene.Elements.Any(el => el.IsVisible && el.Kind is ShowElementKind.Clock or ShowElementKind.Date);
            if (!hasClock) return;
            if (now - _lastIdleClockTick < 1000) return;
            _lastIdleClockTick = now;
        }

        foreach (var child in Children)
            if (child is SceneLayer layer) layer.InvalidateVisual();
    }

    private void DrawBrandLogo(DrawingContext dc, ShowSceneElement element, double width, double height)
    {
        var side = Math.Min(width, height);
        if (side < 8) return;

        var left = (width - side) / 2;
        var top = (height - side) / 2;
        var radius = side * (12.0 / 38.0);
        var unit = side / 38.0;

        Brush bg;
        var raw = element.Color?.Trim();
        if (string.IsNullOrEmpty(raw) || string.Equals(raw, "brand", StringComparison.OrdinalIgnoreCase))
        {
            bg = BrandLogoGradient;
        }
        else
        {
            var baseColor = ResolveColor(raw, Color.FromRgb(0x6E, 0x78, 0xFF));
            var custom = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            custom.GradientStops.Add(new GradientStop(MixVinyl(baseColor, Colors.White, 0.22), 0));
            custom.GradientStops.Add(new GradientStop(baseColor, 0.52));
            custom.GradientStops.Add(new GradientStop(MixVinyl(baseColor, Colors.Black, 0.22), 1));
            custom.Freeze();
            bg = custom;
        }

        var borderPen = new Pen(LogoBorderBrush, Math.Max(0.8, unit));
        borderPen.Freeze();
        dc.DrawRoundedRectangle(bg, borderPen, new Rect(left, top, side, side), radius, radius);

        var playing = DataBool("IsPlaying");
        var tick = Environment.TickCount64;

        static double Wave(long now, double min, double max, double periodMs)
        {
            var phase = (now % periodMs) / periodMs;
            var t = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2);
            return min + (max - min) * t;
        }

        var barW = 3.0 * unit;
        var gap = 3.0 * unit;
        var barR = 1.5 * unit;
        var startX = left + (side - (barW * 3 + gap * 2)) / 2;
        var centerY = top + side / 2;

        ReadOnlySpan<(double BaseH, SolidColorBrush Brush, double Min, double Max, double Period)> bars =
        [
            (10.0, LogoBarDimBrush, 0.55, 1.25, 1240),
            (18.0, LogoBarBrightBrush, 1.00, 0.48, 960),
            (13.0, LogoBarDimBrush, 0.60, 1.20, 1120)
        ];

        for (var i = 0; i < bars.Length; i++)
        {
            var b = bars[i];
            var scaleY = playing ? Wave(tick, b.Min, b.Max, b.Period) : 1.0;
            var barH = Math.Max(barW, b.BaseH * unit * scaleY);
            var x = startX + i * (barW + gap);
            var y = centerY - barH / 2;
            dc.DrawRoundedRectangle(b.Brush, null, new Rect(x, y, barW, barH), barR, barR);
        }
    }

    private void DrawHoloRing(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent)
    {
        var size = Math.Min(width, height);
        if (size < 4) return;

        var color = ResolveColor(element.Color, accent);
        var center = new Point(width / 2, height / 2);
        var angle = Environment.TickCount64 * 0.018 % 360;

        // 中心一层淡光，再套发光环、细实线和内圈，外圈点划弧缓慢旋转
        var halo = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        halo.GradientStops.Add(new GradientStop(WithAlpha(color, 0x5C), 0));
        halo.GradientStops.Add(new GradientStop(WithAlpha(color, 0x14), 0.62));
        halo.GradientStops.Add(new GradientStop(WithAlpha(color, 0x00), 1));
        dc.DrawEllipse(halo, null, center, size * 0.32, size * 0.32);

        var ringBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        ringBrush.GradientStops.Add(new GradientStop(WithAlpha(color, 0x5A), 0));
        ringBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x5C, 0xED, 0xE6, 0xFF), 0.55));
        ringBrush.GradientStops.Add(new GradientStop(WithAlpha(color, 0x5A), 1));
        dc.DrawEllipse(null, new Pen(ringBrush, Math.Max(4, size * 0.045)), center, size * 0.36, size * 0.36);

        dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(0xE6, 0xED, 0xE6, 0xFF)), Math.Max(1.2, size * 0.003)), center, size * 0.36, size * 0.36);
        dc.DrawEllipse(null, new Pen(new SolidColorBrush(WithAlpha(color, 0x8C)), Math.Max(1, size * 0.0025)), center, size * 0.28, size * 0.28);

        var outerPen = new Pen(new SolidColorBrush(WithAlpha(color, 0x8C)), Math.Max(1, size * 0.0028))
        {
            DashStyle = new DashStyle([1.6, 9], 0)
        };
        dc.PushTransform(new RotateTransform(angle, center.X, center.Y));
        try
        {
            dc.DrawEllipse(null, outerPen, center, size * 0.46, size * 0.46);
            outerPen.DashStyle = new DashStyle([0.8, 14], 0);
            dc.PushTransform(new RotateTransform(-angle * 1.7, center.X, center.Y));
            dc.DrawEllipse(null, outerPen, center, size * 0.49, size * 0.49);
            dc.Pop();
        }
        finally
        {
            dc.Pop();
        }
    }

    private void DrawGlow(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent)
    {
        var fallback = WithAlpha(accent, 0xFF);
        var color = ResolveColor(element.Color, fallback);
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0xB8), 0));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0x52), 0.46));
        brush.GradientStops.Add(new GradientStop(WithAlpha(color, 0x00), 1));
        dc.DrawEllipse(brush, null, new Point(width / 2, height / 2), width / 2, height / 2);
    }

    private void DrawWarningTape(DrawingContext dc, ShowSceneElement element, double width, double height)
    {
        var radius = Math.Clamp(element.CornerRadius, 0, Math.Min(width, height) / 2);
        var clip = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        var stripeColor = ResolveColor(element.Color, Color.FromRgb(0xF5, 0xC8, 0x00));
        var background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        background.GradientStops.Add(new GradientStop(Color.FromRgb(0x12, 0x14, 0x1A), 0));
        background.GradientStops.Add(new GradientStop(Color.FromRgb(0x1C, 0x1F, 0x28), 1));

        dc.PushClip(clip);
        try
        {
            dc.DrawRectangle(background, null, new Rect(0, 0, width, height));
            var stripe = new SolidColorBrush(stripeColor);
            var band = Math.Max(14, height * 0.95);
            var step = band * 2;
            for (var x = -height - step; x < width + height + step; x += step)
            {
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    ctx.BeginFigure(new Point(x + height, 0), true, true);
                    ctx.LineTo(new Point(x + height + band, 0), true, false);
                    ctx.LineTo(new Point(x + band, height), true, false);
                    ctx.LineTo(new Point(x, height), true, false);
                }
                geometry.Freeze();
                dc.DrawGeometry(stripe, null, geometry);
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private void DrawRectangleShape(DrawingContext dc, ShowSceneElement element, double width, double height)
    {
        var color = ResolveColor(element.Color, Color.FromRgb(0x7F, 0xB6, 0xFF));
        var radius = Math.Clamp(element.CornerRadius, 0, Math.Min(width, height) / 2);
        dc.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(0, 0, width, height), radius, radius);
    }

    private static FormattedText MakeLine(string text, double fontSize, Brush brush, Typeface face, TextAlignment alignment,
        double maxWidth, double pixelsPerDip)
    {
        return new FormattedText(text ?? string.Empty, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            face, Math.Max(1, fontSize), brush, pixelsPerDip)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = alignment
        };
    }

    private void ApplyShadow(UIElement visual, ShowSceneElement element)
    {
        if (!element.ShadowEnabled)
        {
            visual.Effect = null;
            return;
        }

        var color = ResolveColor(element.ShadowColor, Colors.Black);
        var offsetX = element.ShadowOffsetX;
        var offsetY = element.ShadowOffsetY;
        var depth = Math.Sqrt(offsetX * offsetX + offsetY * offsetY);
        var direction = depth < 0.01 ? 270 : Math.Atan2(-offsetY, offsetX) * 180 / Math.PI;
        if (direction < 0) direction += 360;

        visual.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = color,
            Opacity = Math.Clamp(element.ShadowOpacity, 0, 1),
            BlurRadius = Math.Clamp(element.ShadowBlur, 0, 80),
            ShadowDepth = depth,
            Direction = direction,
            RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance
        };
    }

    private static Typeface ResolveFace(ShowSceneElement element, Typeface fallback)
    {
        if (string.IsNullOrWhiteSpace(element.FontFamily)) return fallback;
        try
        {
            return new Typeface(new FontFamily(element.FontFamily), fallback.Style, fallback.Weight, fallback.Stretch);
        }
        catch
        {
            return fallback;
        }
    }

    private string ResolveMediaText(ShowSceneElement element)
    {
        var field = ShowMediaFields.Normalize(element.MediaField);
        var text = field switch
        {
            "Artist" => DataString("Artist"),
            "Album" => DataString("Album"),
            "Position" => DataString("ProgressPosition"),
            "Duration" => DataString("ProgressDuration"),
            "Remaining" => DataString("ProgressRemaining"),
            "SourceName" => DataString("SourceName"),
            "PlaybackStatus" => DataString("PlaybackStateText"),
            "ShowTitle" => DataString("ShowName"),
            _ => DataString("Title")
        };

        if (!string.IsNullOrWhiteSpace(text)) return text;
        if (!UseSampleText) return string.Empty;
        return field switch
        {
            "Artist" => "歌手名",
            "Album" => "专辑名",
            "Position" => "1:23",
            "Duration" => "4:05",
            "Remaining" => "2:42",
            "SourceName" => "播放器",
            "PlaybackStatus" => "PLAYING",
            "ShowTitle" => "次元电台",
            _ => "歌曲标题"
        };
    }

    private void DrawTextStroke(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var text = element.Kind switch
        {
            ShowElementKind.Title => ResolveTitle(),
            ShowElementKind.Artist => ResolveArtist(),
            ShowElementKind.MediaText => ResolveMediaText(element),
            ShowElementKind.Text or ShowElementKind.SealTape => element.Text,
            ShowElementKind.ShowTitle => string.IsNullOrWhiteSpace(DataString("ShowName")) ? "次元电台" : DataString("ShowName"),
            ShowElementKind.PlaybackStatus => string.IsNullOrWhiteSpace(DataString("PlaybackStateText"))
                ? (UseSampleText ? "PLAYING" : string.Empty)
                : DataString("PlaybackStateText"),
            ShowElementKind.Clock => DateTime.Now.ToString(element.ShowSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture),
            ShowElementKind.Date => DateTime.Now.Month + "月" + DateTime.Now.Day + "日",
            ShowElementKind.Lyrics => string.IsNullOrWhiteSpace(DataString("LyricText")) && UseSampleText
                ? "当前歌词会显示在这里"
                : DataString("LyricText"),
            _ => string.Empty
        };
        if (string.IsNullOrWhiteSpace(text)) return;

        var fontSize = element.FontSize <= 0 ? 28 : element.FontSize;
        var face = ResolveFace(element, RegularFace);
        var formatted = MakeLine(text, fontSize, Brushes.Transparent, face, ParseAlignment(element.Alignment), width, pixelsPerDip);
        var geometry = formatted.BuildGeometry(new Point(0, Math.Max(0, (height - formatted.Height) / 2)));
        var pen = new Pen(new SolidColorBrush(ResolveColor(element.StrokeColor, Colors.White)), Math.Max(0.5, element.StrokeThickness))
        {
            LineJoin = PenLineJoin.Round
        };
        dc.DrawGeometry(null, pen, geometry);
    }

    private void DrawElementBorder(DrawingContext dc, ShowSceneElement element, double width, double height)
    {
        var thickness = Math.Max(0.5, element.BorderThickness);
        var pen = new Pen(new SolidColorBrush(ResolveColor(element.BorderColor, Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF))), thickness);
        var inset = thickness / 2;
        dc.DrawRoundedRectangle(null, pen, new Rect(inset, inset, Math.Max(0, width - thickness), Math.Max(0, height - thickness)),
            Math.Max(0, element.CornerRadius), Math.Max(0, element.CornerRadius));
    }

    private string ResolveTitle()
    {
        var title = DataString("Title");
        if (!string.IsNullOrWhiteSpace(title)) return title;
        return UseSampleText ? "歌曲标题" : "次元电台";
    }

    private string ResolveArtist()
    {
        var artist = DataString("Artist");
        if (!string.IsNullOrWhiteSpace(artist)) return artist;
        return UseSampleText ? "歌手名" : string.Empty;
    }

    private string DataString(string property)
    {
        return _source switch
        {
            ShowViewModel vm => property switch
            {
                "CoverAccentHex" => vm.CoverAccentHex ?? string.Empty,
                "Title" => vm.Title,
                "Artist" => vm.Artist,
                "Album" => vm.Album,
                "SourceName" => vm.SourceName,
                "LyricText" => vm.LyricText,
                "LyricTranslation" => vm.LyricTranslation,
                "LyricRomanization" => vm.LyricRomanization,
                "ShowName" => vm.ShowName,
                "ShowEnglishName" => vm.ShowEnglishName,
                "PlaybackStateText" => vm.PlaybackStateText,
                "ProgressPosition" => vm.Progress.PositionText,
                "ProgressDuration" => vm.Progress.DurationText,
                "ProgressRemaining" => vm.Progress.RemainingText,
                _ => string.Empty
            },
            StageSnapshot snapshot => property switch
            {
                "CoverAccentHex" => snapshot.CoverAccentHex ?? string.Empty,
                "Title" => snapshot.Title,
                "Artist" => snapshot.Artist,
                "Album" => snapshot.Album,
                "SourceName" => snapshot.SourceName,
                "LyricText" => snapshot.LyricText,
                "LyricTranslation" => snapshot.LyricTranslation,
                "LyricRomanization" => snapshot.LyricRomanization,
                "ShowName" => snapshot.ShowName,
                "ShowEnglishName" => snapshot.ShowEnglishName,
                "PlaybackStateText" => snapshot.PlaybackStateText,
                "ProgressPosition" => snapshot.Progress.PositionText,
                "ProgressDuration" => snapshot.Progress.DurationText,
                "ProgressRemaining" => snapshot.Progress.RemainingText,
                _ => string.Empty
            },
            _ => string.Empty
        };
    }

    private double DataDouble(string property)
    {
        return _source switch
        {
            ShowViewModel vm => property switch
            {
                "BeatPulse" => vm.BeatPulse,
                "Fraction" => vm.Progress.Fraction,
                _ => 0
            },
            StageSnapshot snapshot => property switch
            {
                "BeatPulse" => snapshot.BeatPulse,
                "Fraction" => snapshot.Progress.Fraction,
                _ => 0
            },
            _ => 0
        };
    }

    private LyricsPanelFrame? DataLyricsPanel()
    {
        var live = _source switch
        {
            ShowViewModel viewModel => viewModel.LyricsPanel,
            StageSnapshot snapshot => snapshot.LyricsPanel,
            _ => null
        };

        // 编辑器没歌、或当前曲目还没词时，歌词面板自己会整块收成透明。
        // 预览要能看见这块元素，所以这时改喂一份示例词。
        if (!UseSampleText) return live;
        if (live is { HasTrack: true, Document.Lines.Count: > 0 }) return live;
        return SampleLyricsFrame;
    }

    private static readonly LyricsPanelFrame SampleLyricsFrame = new(
        false,
        true,
        new LyricDocument(
        [
            new LyricLine(0, 4, "上一句歌词会停在这里", "The previous line stays here", "shang yi ju ge ci hui ting zai zhe li", []),
            new LyricLine(4, 8, "当前歌词会显示在这里", "译文会跟着歌词一起出现", "dang qian ge ci hui xian shi zai zhe li", [],
                new LyricBackground("（和声会显示在这里）", [])),
            new LyricLine(8, 12, "下一句歌词会跟着上来", "The next line follows", "xia yi ju ge ci hui gen zhe shang lai", []),
            new LyricLine(12, 16, "编辑器里先用这几句预览", "Preview uses these sample lines", "bian ji qi li xian yong zhe ji ju yu lan", [])
        ], "预览"),
        1,
        5.2,
        1.2);

    private bool DataBool(string property)
    {
        return _source switch
        {
            ShowViewModel vm when property == "IsPlaying" => vm.IsPlaying,
            StageSnapshot snapshot when property == "IsPlaying" => snapshot.IsPlaying,
            _ => false
        };
    }

    private ImageSource? DataImage(string property)
    {
        return _source switch
        {
            ShowViewModel vm when property == "Cover" => vm.Cover,
            StageSnapshot snapshot when property == "Cover" => snapshot.Cover,
            _ => null
        };
    }

    private Color CurrentAccent() => ParseAccent(DataString("CoverAccentHex"));

    private string ResolveAccentHex(string? value)
    {
        if (!TryResolveAccentToken(value, out var color)) return value ?? string.Empty;
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    private Color ResolveColor(string? value, Color fallback)
    {
        if (TryResolveAccentToken(value, out var tokenColor)) return tokenColor;
        return TryParseColor(value, out var color) ? color : fallback;
    }

    /// <summary>
    /// 解析动态专辑主色令牌：accent（原色）、accent-deep（浅底压暗保证可读）、
    /// accent-bright（深底提亮保证鲜明），均支持可选 :AA 十六进制透明度后缀。
    /// </summary>
    private bool TryResolveAccentToken(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var trimmed = value.Trim();
        byte alpha = 0xFF;
        var colon = trimmed.IndexOf(':');
        string name;
        if (colon >= 0)
        {
            name = trimmed[..colon];
            var alphaHex = trimmed[(colon + 1)..];
            if (alphaHex.Length != 2 || !byte.TryParse(alphaHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out alpha))
                return false;
        }
        else
        {
            name = trimmed;
        }

        Color resolved;
        if (string.Equals(name, "accent", StringComparison.OrdinalIgnoreCase))
            resolved = CurrentAccent();
        else if (string.Equals(name, "accent-deep", StringComparison.OrdinalIgnoreCase))
            resolved = EnsureReadableAccent(CurrentAccent(), forLightBackground: true);
        else if (string.Equals(name, "accent-bright", StringComparison.OrdinalIgnoreCase))
            resolved = EnsureReadableAccent(CurrentAccent(), forLightBackground: false);
        else
            return false;

        color = WithAlpha(resolved, alpha);
        return true;
    }

    private static Color EnsureReadableAccent(Color c, bool forLightBackground)
    {
        var lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        if (forLightBackground)
        {
            if (lum <= 0.42) return c;
            var factor = 0.42 / lum;
            return Color.FromRgb(
                (byte)Math.Clamp(Math.Round(c.R * factor), 0, 255),
                (byte)Math.Clamp(Math.Round(c.G * factor), 0, 255),
                (byte)Math.Clamp(Math.Round(c.B * factor), 0, 255));
        }

        if (lum >= 0.48) return c;
        var lift = Math.Clamp((0.48 - lum) / Math.Max(0.01, 1.0 - lum), 0, 0.72);
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(c.R + (255 - c.R) * lift), 0, 255),
            (byte)Math.Clamp(Math.Round(c.G + (255 - c.G) * lift), 0, 255),
            (byte)Math.Clamp(Math.Round(c.B + (255 - c.B) * lift), 0, 255));
    }

    private static Color ParseAccent(string? hex)
    {
        if (TryParseColor(hex, out var color) && color.A > 0) return color;
        return Color.FromRgb((byte)DefaultAccentR, (byte)DefaultAccentG, (byte)DefaultAccentB);
    }

    private static Color ParseColor(string? value, Color fallback)
    {
        return TryParseColor(value, out var color) ? color : fallback;
    }

    private static bool TryParseColor(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.StartsWith('#')) text = text[1..];
        if (text.Length == 6) text = "FF" + text;
        if (text.Length != 8) return false;
        if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb)) return false;
        color = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        return true;
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static TextAlignment ParseAlignment(string? value) => value switch
    {
        "Center" => TextAlignment.Center,
        "Right" => TextAlignment.Right,
        _ => TextAlignment.Left
    };
}