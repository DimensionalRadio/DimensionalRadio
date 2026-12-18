using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DimensionalRadio.App.ViewModels;

/// <summary>信息框里的一条：正文 + 署名行；FullText 是右键弹层里展示的原样全文，没另存就用 Text。</summary>
public sealed record NoteCardItem(string Text, string Byline, string? FullText = null);

/// <summary>信息框的来源标识：显示名、图标、主色和出处署名。以后接一言这类来源，换的就是这一份。</summary>
/// <param name="Credit">维护方署名（比如由谁维护），框里署名行右侧和右键弹层底部都会显示；没有就留空。</param>
/// <param name="Site">站点地址（如域名），只在右键弹层底部跟在维护方后面；没有就留空。</param>
public sealed record NoteCardSource(string Name, ImageSource Icon, Brush Accent, string? Credit = null, string? Site = null);

/// <summary>信息框可选的来源；一处来源对应一套标识和一批条目。</summary>
internal enum NoteOrigin
{
    /// <summary>当前曲目的网易云热评。</summary>
    NetEaseHot,

    /// <summary>麻枝准相关曲目优先展示的「献给麻枝准先生的光玉」。</summary>
    KeyWish
}

/// <summary>现成的信息来源。</summary>
internal static class NoteCardSources
{
    private static readonly Brush NetEaseBrush = FrozenBrush(0xD4, 0x3C, 0x33);
    private static readonly Brush KeyBrush = FrozenBrush(0xD9, 0xA0, 0x50);

    /// <summary>
    /// 网易云热评：官方圆形 logo（24×24 网格），主色用网易云红 #D43C33。
    /// logo 路径取自 Simple Icons，F1 前缀按 nonzero 规则镂空。
    /// </summary>
    public static readonly NoteCardSource NetEaseHot = new("网易云热评",
        FrozenLogo("F1 " + NetEaseLogoPath, NetEaseBrush), NetEaseBrush);

    /// <summary>献给麻枝准先生的光玉（网友寄语）：站点 favicon（48×48 帧转 PNG），名称配色用暖金和网易云的红区分开。</summary>
    public static readonly NoteCardSource KeyMemorial = new("献给麻枝准先生的光玉",
        FrozenResourceImage("Assets/key-favicon.png"), KeyBrush,
        "由广东 Key 社团建筹备组维护", "key.richardliuda.top");

    /// <summary>把几何路径包成 DrawingImage，和位图图标走同一条显示路径。</summary>
    private static ImageSource FrozenLogo(string path, Brush fill)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        var drawing = new GeometryDrawing(fill, null, geometry);
        drawing.Freeze();
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    /// <summary>读程序集里打包的图片资源，马上解码并冻结，不在 UI 线程外出岔子。</summary>
    private static ImageSource FrozenResourceImage(string relativeUri)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri($"pack://application:,,,/{relativeUri}", UriKind.Absolute);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static Brush FrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private const string NetEaseLogoPath =
        "M 13.046 9.388 a 3.919 3.919 0 0 0 -.66 .19 c -.809 .312 -1.447 .991 -1.666 1.775 a 2.269 2.269 0 0 0 -.074 .81 " +
        "c .048 .546 .333 1.05 .764 1.35 a 1.483 1.483 0 0 0 2.01 -.286 c .406 -.531 .355 -1.183 .24 -1.636 " +
        "-.098 -.387 -.22 -.816 -.345 -1.249 a 64.76 64.76 0 0 1 -.269 -.954 z m -.82 10.07 " +
        "c -3.984 0 -7.224 -3.24 -7.224 -7.223 0 -.98 .226 -3.02 1.884 -4.822 A 7.188 7.188 0 0 1 9.502 5.6 " +
        "a .792 .792 0 1 1 .587 1.472 5.619 5.619 0 0 0 -2.795 2.462 5.538 5.538 0 0 0 -.707 2.7 " +
        "5.645 5.645 0 0 0 5.638 5.638 c 1.844 0 3.627 -.953 4.542 -2.428 1.042 -1.68 .772 -3.931 -.627 -5.238 " +
        "a 3.299 3.299 0 0 0 -1.437 -.777 c .172 .589 .334 1.18 .494 1.772 .284 1.12 .1 2.181 -.519 2.989 " +
        "-.39 .51 -.956 .888 -1.592 1.064 a 3.038 3.038 0 0 1 -2.58 -.44 3.45 3.45 0 0 1 -1.44 -2.514 " +
        "c -.04 -.467 .002 -.93 .128 -1.376 .35 -1.256 1.356 -2.339 2.622 -2.826 a 5.5 5.5 0 0 1 .823 -.246 " +
        "l -.134 -.505 c -.37 -1.371 .25 -2.579 1.547 -3.007 .329 -.109 .68 -.145 1.025 -.105 .792 .09 1.476 .592 1.709 1.023 " +
        ".258 .507 -.096 1.153 -.706 1.153 a .788 .788 0 0 1 -.54 -.213 c -.088 -.08 -.163 -.174 -.259 -.247 " +
        "a .825 .825 0 0 0 -.632 -.166 .807 .807 0 0 0 -.634 .551 c -.056 .191 -.031 .406 .02 .595 .07 .256 .159 .597 .217 .82 " +
        "1.11 .098 2.162 .54 2.97 1.296 1.974 1.844 2.35 4.886 .892 7.233 -1.197 1.93 -3.509 3.177 -5.889 3.177 z " +
        "M 0 12 c 0 6.627 5.373 12 12 12 s 12 -5.373 12 -12 S 18.627 0 12 0 0 5.373 0 12 Z";
}
