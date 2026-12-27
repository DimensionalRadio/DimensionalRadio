namespace DimensionalRadio.Core.Show;

/// <summary>自定义演出版式里能摆的元素。</summary>
public enum ShowElementKind
{
    Cover,
    Title,
    Artist,
    Lyrics,
    Progress,
    Spectrum,
    Header,
    Text,
    Clock,
    Date,
    Rectangle,
    Image,
    LyricsPanel,
    VinylRecord,
    HoloRing,
    Glow,
    WarningTape,
    SealTape,
    ShowTitle,
    PlaybackStatus,
    MediaText,
    BrandLogo
}

/// <summary>媒体文本能显示的字段。编辑器里选哪一项，舞台就画哪一项。</summary>
public static class ShowMediaFields
{
    public static readonly (string Id, string Label)[] All =
    [
        ("Title", "歌曲标题"),
        ("Artist", "歌手"),
        ("Album", "专辑"),
        ("Position", "已播放"),
        ("Duration", "总时长"),
        ("Remaining", "剩余时长"),
        ("SourceName", "来源播放器"),
        ("PlaybackStatus", "播放状态"),
        ("ShowTitle", "演出标题")
    ];

    public static string Normalize(string? field) =>
        All.Any(item => item.Id == field) ? field! : "Title";

    public static string LabelOf(string? field) =>
        All.FirstOrDefault(item => item.Id == Normalize(field)).Label;
}

/// <summary>版式里的一个元素。坐标和尺寸都按 1600×900 的舞台逻辑像素算。</summary>
public sealed class ShowSceneElement
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public ShowElementKind Kind { get; set; }
    public string Name { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double Rotation { get; set; }
    public double Opacity { get; set; } = 1;
    public bool IsVisible { get; set; } = true;
    public bool IsLocked { get; set; }

    /// <summary>封面圆角，只有封面元素用。</summary>
    public double CornerRadius { get; set; } = 24;

    /// <summary>
    /// 外形样式。封面和图片：Rounded / Square / Circle / Frame / RoundedFrame / CircleFrame / Polaroid。
    /// 唱片：White / Black。进度条：Rounded / Square / Thick。
    /// </summary>
    public string CoverStyle { get; set; } = "Rounded";

    /// <summary>Text 控件的文字内容，可以换行。</summary>
    public string Text { get; set; } = "自定义文本";

    /// <summary>文字元素的字号。</summary>
    public double FontSize { get; set; } = 36;

    /// <summary>文字、进度和频谱的主色，#RRGGBB 或 #AARRGGBB。</summary>
    public string Color { get; set; } = "#FFFFFF";

    /// <summary>文字对齐：Left / Center / Right。</summary>
    public string Alignment { get; set; } = "Left";

    public bool ShowTranslation { get; set; } = true;
    public bool ShowRomanization { get; set; } = true;
    /// <summary>歌词面板是否显示和声 / 背景人声那一行。旧版式缺这个字段时按显示处理。</summary>
    public bool ShowBackground { get; set; } = true;
    public bool ShowTimes { get; set; } = true;
    public bool ShowSeconds { get; set; }
    public bool ShowWeekday { get; set; } = true;
    public int BarCount { get; set; } = 36;

    /// <summary>频谱插件样式名，和演出页的频谱样式列表同名。</summary>
    public string SpectrumStyle { get; set; } = "镜像柱";

    /// <summary>图片或 GIF 的文件路径，导入时会复制到应用数据目录下。</summary>
    public string ImagePath { get; set; } = string.Empty;

    /// <summary>图片铺放方式：Fill 填充裁剪 / Fit 完整显示 / Stretch 拉伸。</summary>
    public string ImageFit { get; set; } = "Fill";

    public bool PulseOnBeat { get; set; } = false;

    /// <summary>封面在播放期间是否平滑旋转（暂停时停在当前角度）。</summary>
    public bool SpinWhenPlaying { get; set; }

    /// <summary>媒体文本显示哪一项，取值见 <see cref="ShowMediaFields"/>。</summary>
    public string MediaField { get; set; } = "Title";

    /// <summary>文字字体。空字符串表示跟元素自己的默认字体。</summary>
    public string FontFamily { get; set; } = string.Empty;

    public bool ShadowEnabled { get; set; }
    public string ShadowColor { get; set; } = "#000000";
    public double ShadowOpacity { get; set; } = 0.55;
    public double ShadowBlur { get; set; } = 16;
    public double ShadowOffsetX { get; set; }
    public double ShadowOffsetY { get; set; } = 4;

    public bool StrokeEnabled { get; set; }
    public string StrokeColor { get; set; } = "#FFFFFF";
    public double StrokeThickness { get; set; } = 2;

    public bool BorderEnabled { get; set; }
    public string BorderColor { get; set; } = "#66FFFFFF";
    public double BorderThickness { get; set; } = 2;

    public ShowSceneElement Clone() => (ShowSceneElement)MemberwiseClone();
}

/// <summary>一套自定义演出的元素栈，列表顺序就是绘制顺序，靠后的盖在前面。</summary>
public sealed class ShowScene
{
    public List<ShowSceneElement> Elements { get; set; } = [];

    public ShowScene Clone() => new() { Elements = [.. Elements.Select(element => element.Clone())] };

    /// <summary>旧版式把演出名和播放状态绑在一块。拆成两个元素，位置尽量保持原来的左右关系。</summary>
    public void SplitCombinedHeaders()
    {
        for (var i = 0; i < Elements.Count; i++)
        {
            var header = Elements[i];
            if (header.Kind != ShowElementKind.Header) continue;

            var statusWidth = Math.Min(220, Math.Max(120, header.Width * 0.22));
            var title = header.Clone();
            title.Id = Guid.NewGuid().ToString("N")[..8];
            title.Kind = ShowElementKind.ShowTitle;
            title.Name = "演出标题";
            title.Width = Math.Max(80, header.Width - statusWidth - 16);
            if (title.Alignment == "Center") title.Alignment = "Left";

            var status = header.Clone();
            status.Id = Guid.NewGuid().ToString("N")[..8];
            status.Kind = ShowElementKind.PlaybackStatus;
            status.Name = "播放状态";
            status.X = header.X + header.Width - statusWidth;
            status.Width = statusWidth;
            status.Alignment = "Right";
            status.FontSize = Math.Max(10, header.FontSize * 0.66);

            Elements[i] = title;
            Elements.Insert(i + 1, status);
            i++;
        }
    }

    /// <summary>新建版式时的初始构图，和星轨那套大致对齐，但元素全部可拖可删。</summary>
    public static ShowScene CreateDefault()
    {
        return new ShowScene
        {
            Elements =
            [
                new ShowSceneElement
                {
                    Kind = ShowElementKind.ShowTitle,
                    Name = "演出标题",
                    X = 86, Y = 58, Width = 980, Height = 36,
                    FontSize = 17, Color = "#FFFFFF", Opacity = 0.86, Alignment = "Left"
                },
                new ShowSceneElement
                {
                    Kind = ShowElementKind.PlaybackStatus,
                    Name = "播放状态",
                    X = 1180, Y = 58, Width = 334, Height = 36,
                    FontSize = 12, Color = "#FFFFFF", Opacity = 0.86, Alignment = "Right"
                },
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Cover,
                    Name = "封面",
                    X = 108, Y = 228, Width = 420, Height = 420,
                    CornerRadius = 28, Opacity = 1, PulseOnBeat = true
                },
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Title,
                    Name = "歌曲标题",
                    X = 596, Y = 288, Width = 880, Height = 86,
                    FontSize = 60, Color = "#FFFFFF", Alignment = "Left"
                },
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Artist,
                    Name = "歌手",
                    X = 596, Y = 382, Width = 880, Height = 44,
                    FontSize = 25, Color = "#FFFFFF", Opacity = 0.68, Alignment = "Left"
                },
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Lyrics,
                    Name = "歌词",
                    X = 596, Y = 458, Width = 880, Height = 172,
                    FontSize = 42, Color = "#FFFFFF", Alignment = "Left",
                    ShowTranslation = true, ShowRomanization = true
                },
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Progress,
                    Name = "进度条",
                    X = 596, Y = 662, Width = 880, Height = 56,
                    Color = "#7FB6FF", ShowTimes = true
                },
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Spectrum,
                    Name = "频谱",
                    X = 596, Y = 742, Width = 880, Height = 88,
                    Color = "#7FB6FF", BarCount = 36, Opacity = 0.9
                }
            ]
        };
    }
}