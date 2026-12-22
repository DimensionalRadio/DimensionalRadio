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
    WarningTape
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

    public bool PulseOnBeat { get; set; } = true;

    public ShowSceneElement Clone() => (ShowSceneElement)MemberwiseClone();
}

/// <summary>一套自定义演出的元素栈，列表顺序就是绘制顺序，靠后的盖在前面。</summary>
public sealed class ShowScene
{
    public List<ShowSceneElement> Elements { get; set; } = [];

    public ShowScene Clone() => new() { Elements = [.. Elements.Select(element => element.Clone())] };

    /// <summary>新建版式时的初始构图，和星轨那套大致对齐，但元素全部可拖可删。</summary>
    public static ShowScene CreateDefault()
    {
        return new ShowScene
        {
            Elements =
            [
                new ShowSceneElement
                {
                    Kind = ShowElementKind.Header,
                    Name = "标题与状态",
                    X = 86, Y = 58, Width = 1428, Height = 36,
                    FontSize = 17, Color = "#FFFFFF", Opacity = 0.86, Alignment = "Left"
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