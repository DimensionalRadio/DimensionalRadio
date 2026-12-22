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

    private const double DefaultAccentR = 0x7F, DefaultAccentG = 0xB6, DefaultAccentB = 0xFF;

    private static readonly Typeface RegularFace = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface SemiBoldFace = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface BoldFace = new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface IconFace = new(new FontFamily("Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface MonoFace = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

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
    private System.Windows.Threading.DispatcherTimer? _animTimer;
    private readonly Dictionary<string, PluginHost> _pluginHosts = new();
    private readonly Dictionary<string, ImageHost> _imageHosts = new();

    /// <summary>没有歌词或媒体时画示例文字，只给编辑器用，真实舞台上没数据就不画。</summary>
    public bool UseSampleText { get; set; }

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
        _sourceNotifier = null;
        _progressNotifier = null;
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
        var pending = new List<ShowSceneElement>();
        var nextChildren = new List<UIElement>();

        foreach (var element in scene.Elements)
        {
            if (!element.IsVisible) continue;

            if (element.Kind is ShowElementKind.Spectrum or ShowElementKind.LyricsPanel or ShowElementKind.Image)
            {
                if (pending.Count > 0)
                {
                    nextChildren.Add(new SceneLayer(this, pending));
                    pending = [];
                }

                UIElement? hostRoot = element.Kind == ShowElementKind.Image
                    ? EnsureImageHost(element)?.Root
                    : EnsurePluginHost(element, factory)?.Root;
                if (hostRoot is not null)
                {
                    used.Add(element.Id);
                    nextChildren.Add(hostRoot);
                }
            }
            else
            {
                pending.Add(element);
            }
        }

        if (pending.Count > 0) nextChildren.Add(new SceneLayer(this, pending));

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
        var radius = Math.Clamp(element.CornerRadius, 0, Math.Min(width, height) / 2);
        host.Shape.RadiusX = radius;
        host.Shape.RadiusY = radius;
        host.Root.Width = width;
        host.Root.Height = height;
        host.Element = element;
        UpdateImageHostVisual(host);
        return host;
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

            var viewbox = new Viewbox { Child = content, Stretch = Stretch.Fill };
            var root = new Grid
            {
                ClipToBounds = true,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            root.Children.Add(viewbox);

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
                Lyrics = panel as ILyricsShowPanel
            };
            _pluginHosts[element.Id] = host;
        }

        if (element.Kind == ShowElementKind.Spectrum && !string.Equals(host.Style, element.SpectrumStyle, StringComparison.Ordinal))
        {
            if (host.Panel is IShowPanelStyle style) style.SetStyle(element.SpectrumStyle);
            host.Style = element.SpectrumStyle;
        }

        if (element.Kind == ShowElementKind.Spectrum && !string.Equals(host.Accent, element.Color, StringComparison.OrdinalIgnoreCase))
        {
            if (host.Panel is IShowPanelAccent accent) accent.SetAccent(element.Color);
            host.Accent = element.Color;
        }

        host.Element = element;
        host.Root.Width = Math.Max(1, element.Width);
        host.Root.Height = Math.Max(1, element.Height);
        UpdatePluginHostVisual(host);
        if (host.Lyrics is not null && DataLyricsPanel() is { } lyricsFrame)
            host.Lyrics.Render(lyricsFrame);
        return host;
    }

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
        // 只有画面会用到的字段才重画，像 EffectTitle 之类的不用管。
        if (e.PropertyName is "Cover" or "CoverAccentHex" or "Title" or "Artist" or "LyricText"
            or "LyricTranslation" or "LyricRomanization" or "ShowName" or "ShowEnglishName"
            or "PlaybackStateText" or "IsPlaying" or "BeatPulse" or "Scene" or null
            or "Fraction" or "PositionText" or "DurationText" or "LyricsPanel")
        {
            foreach (var child in Children)
                if (child is SceneLayer layer) layer.InvalidateVisual();
            var lyricsFrame = DataLyricsPanel();
            foreach (var host in _pluginHosts.Values)
            {
                UpdatePluginHostVisual(host);
                if (host.Lyrics is not null && lyricsFrame is not null)
                    host.Lyrics.Render(lyricsFrame);
            }
            foreach (var host in _imageHosts.Values)
                UpdateImageHostVisual(host);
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
                                BoldFace, pixelsPerDip, 1.0);
                            break;
                        case ShowElementKind.Artist:
                            DrawText(dc, element, width, height, ResolveArtist(), element.FontSize <= 0 ? 24 : element.FontSize,
                                RegularFace, pixelsPerDip, 1.0);
                            break;
                        case ShowElementKind.Header:
                            DrawHeader(dc, element, width, height, accent, pixelsPerDip);
                            break;
                        case ShowElementKind.Lyrics:
                            DrawLyrics(dc, element, width, height, pixelsPerDip);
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
                    }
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
        var radius = Math.Clamp(element.CornerRadius, 0, Math.Min(width, height) / 2);
        var rect = new Rect(0, 0, width, height);
        var geometry = new RectangleGeometry(rect, radius, radius);

        // 一层浅投影，封面浮起来一点。
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), null,
            new Rect(0, Math.Min(14, height * 0.03), width, height), radius, radius);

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
        dc.DrawRoundedRectangle(fallback, null, rect, radius, radius);

        dc.PushClip(geometry);
        try
        {
            var cover = DataImage("Cover");
            if (cover is not null)
                DrawImageFilled(dc, cover, rect);
            else
                DrawCoverPlaceholder(dc, width, height, pixelsPerDip);
        }
        finally
        {
            dc.Pop();
        }

        dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1.5),
            rect, radius, radius);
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
        var color = ParseColor(element.Color, Colors.White);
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
        var color = ParseColor(element.Color, Colors.White);
        var lines = new List<(FormattedText Text, double GapBefore)>();

        if (element.ShowRomanization && !string.IsNullOrWhiteSpace(romanization))
        {
            lines.Add((MakeLine(romanization, fontSize * 0.46, new SolidColorBrush(WithAlpha(color, 0x8C)), RegularFace, alignment, width, pixelsPerDip), 0));
        }
        lines.Add((MakeLine(main, fontSize, new SolidColorBrush(color), SemiBoldFace, alignment, width, pixelsPerDip),
            lines.Count > 0 ? fontSize * 0.12 : 0));
        if (element.ShowTranslation && !string.IsNullOrWhiteSpace(translation))
        {
            lines.Add((MakeLine(translation, fontSize * 0.56, new SolidColorBrush(WithAlpha(color, 0xB8)), RegularFace, alignment, width, pixelsPerDip), fontSize * 0.16));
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

    private void DrawProgress(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent, double pixelsPerDip)
    {
        var fraction = Math.Clamp(DataDouble("Fraction"), 0, 1);
        var color = ParseColor(element.Color, accent);
        var showTimes = element.ShowTimes && height >= 26;
        var timeSize = Math.Min(16, Math.Max(11, element.FontSize <= 0 ? 13 : Math.Min(16, element.FontSize)));
        var timeHeight = showTimes ? timeSize * 1.5 : 0;
        var trackHeight = Math.Min(10, Math.Max(4, (height - timeHeight) * 0.24));
        var trackY = showTimes ? Math.Max(0, (height - timeHeight - trackHeight) / 2) : (height - trackHeight) / 2;

        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)), null,
            new Rect(0, trackY, width, trackHeight), trackHeight / 2, trackHeight / 2);

        if (fraction > 0.001)
        {
            var fillWidth = Math.Max(trackHeight, width * fraction);
            dc.DrawRoundedRectangle(new SolidColorBrush(color), null,
                new Rect(0, trackY, Math.Min(width, fillWidth), trackHeight), trackHeight / 2, trackHeight / 2);
        }

        if (!showTimes) return;

        var timeBrush = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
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
        var color = ParseColor(element.Color, Colors.White);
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

    /// <summary>自由文本控件：内容来自元素本身，支持换行，竖向居中。</summary>
    private void DrawFreeText(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var text = element.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        var fontSize = element.FontSize <= 0 ? 32 : element.FontSize;
        var brush = new SolidColorBrush(ParseColor(element.Color, Colors.White));
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            RegularFace, Math.Max(1, fontSize), brush, pixelsPerDip)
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
        DrawSimpleText(dc, element, width, height, text, element.FontSize <= 0 ? 44 : element.FontSize, SemiBoldFace, pixelsPerDip);
    }

    private static readonly string[] WeekdayNames = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];

    private void DrawDate(DrawingContext dc, ShowSceneElement element, double width, double height, double pixelsPerDip)
    {
        var now = DateTime.Now;
        var text = $"{now.Month}月{now.Day}日";
        if (element.ShowWeekday) text += " " + WeekdayNames[(int)now.DayOfWeek];
        DrawSimpleText(dc, element, width, height, text, element.FontSize <= 0 ? 20 : element.FontSize, RegularFace, pixelsPerDip);
    }

    private void DrawSimpleText(DrawingContext dc, ShowSceneElement element, double width, double height, string text,
        double fontSize, Typeface face, double pixelsPerDip)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var brush = new SolidColorBrush(ParseColor(element.Color, Colors.White));
        var formatted = MakeLine(text, fontSize, brush, face, ParseAlignment(element.Alignment), width, pixelsPerDip);
        dc.DrawText(formatted, new Point(0, Math.Max(0, (height - formatted.Height) / 2)));
    }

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
            disc.GradientStops.Add(new GradientStop(Color.FromRgb(0xFC, 0xFA, 0xFE), 0));
            disc.GradientStops.Add(new GradientStop(Color.FromRgb(0xF1, 0xED, 0xF6), 0.46));
            disc.GradientStops.Add(new GradientStop(Color.FromRgb(0xDC, 0xD7, 0xE4), 0.82));
            disc.GradientStops.Add(new GradientStop(Color.FromRgb(0xC3, 0xBC, 0xD0), 0.97));
            disc.GradientStops.Add(new GradientStop(Color.FromRgb(0xAD, 0xA5, 0xBE), 1));
            dc.DrawEllipse(disc, new Pen(new SolidColorBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF)), Math.Max(1, size * 0.0048)), center, radius, radius);

            for (var index = 0; index < 26; index++)
            {
                var ratio = 0.30 + index / 25.0 * 0.66;
                var alpha = (byte)(index % 5 == 0 ? 0x24 : 0x0F);
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 12, 12, 20)), Math.Max(0.7, size * 0.0024));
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
        var needsFast = scene.Elements.Any(e => e.IsVisible && e.Kind is ShowElementKind.HoloRing or ShowElementKind.VinylRecord);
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

        foreach (var child in Children)
            if (child is SceneLayer layer) layer.InvalidateVisual();
    }

    private void DrawHoloRing(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent)
    {
        var size = Math.Min(width, height);
        if (size < 4) return;

        var color = ParseColor(element.Color, accent);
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

    private static void DrawGlow(DrawingContext dc, ShowSceneElement element, double width, double height, Color accent)
    {
        var fallback = WithAlpha(accent, 0xFF);
        var color = ParseColor(element.Color, fallback);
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

    private static void DrawWarningTape(DrawingContext dc, ShowSceneElement element, double width, double height)
    {
        var radius = Math.Clamp(element.CornerRadius, 0, Math.Min(width, height) / 2);
        var clip = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        var stripeColor = ParseColor(element.Color, Color.FromRgb(0xF5, 0xC8, 0x00));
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

    private static void DrawRectangleShape(DrawingContext dc, ShowSceneElement element, double width, double height)
    {
        var color = ParseColor(element.Color, Color.FromRgb(0x7F, 0xB6, 0xFF));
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
                "LyricText" => vm.LyricText,
                "LyricTranslation" => vm.LyricTranslation,
                "LyricRomanization" => vm.LyricRomanization,
                "ShowName" => vm.ShowName,
                "ShowEnglishName" => vm.ShowEnglishName,
                "PlaybackStateText" => vm.PlaybackStateText,
                "ProgressPosition" => vm.Progress.PositionText,
                "ProgressDuration" => vm.Progress.DurationText,
                _ => string.Empty
            },
            StageSnapshot snapshot => property switch
            {
                "CoverAccentHex" => snapshot.CoverAccentHex ?? string.Empty,
                "Title" => snapshot.Title,
                "Artist" => snapshot.Artist,
                "LyricText" => snapshot.LyricText,
                "LyricTranslation" => snapshot.LyricTranslation,
                "LyricRomanization" => snapshot.LyricRomanization,
                "ShowName" => snapshot.ShowName,
                "ShowEnglishName" => snapshot.ShowEnglishName,
                "PlaybackStateText" => snapshot.PlaybackStateText,
                "ProgressPosition" => snapshot.Progress.PositionText,
                "ProgressDuration" => snapshot.Progress.DurationText,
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

    private LyricsPanelFrame? DataLyricsPanel() => _source switch
    {
        ShowViewModel viewModel => viewModel.LyricsPanel,
        StageSnapshot snapshot => snapshot.LyricsPanel,
        _ => null
    };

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