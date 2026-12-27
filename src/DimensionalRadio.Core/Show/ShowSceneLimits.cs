namespace DimensionalRadio.Core.Show;

/// <summary>
/// 一场演出里各类元素的摆放上限。歌词面板、频谱这类会拉起插件窗口，多放会把舞台拖垮。
/// 编辑器拦新增，绘制时再丢掉超出的份，旧版式多放了也不会把插件开爆。
/// </summary>
public static class ShowSceneLimits
{
    public const int MaxElements = 32;

    public static int MaxCount(ShowElementKind kind) => kind switch
    {
        ShowElementKind.LyricsPanel => 1,
        ShowElementKind.Lyrics => 2,
        ShowElementKind.Spectrum => 2,
        ShowElementKind.Cover => 3,
        ShowElementKind.VinylRecord => 2,
        ShowElementKind.Progress => 2,
        ShowElementKind.BrandLogo => 2,
        _ => MaxElements
    };

    public static string KindLabel(ShowElementKind kind) => kind switch
    {
        ShowElementKind.LyricsPanel => "歌词面板",
        ShowElementKind.Lyrics => "歌词",
        ShowElementKind.Spectrum => "频谱",
        ShowElementKind.Cover => "封面",
        ShowElementKind.VinylRecord => "唱片",
        ShowElementKind.Progress => "进度条",
        ShowElementKind.BrandLogo => "动态徽标",
        _ => "元素"
    };

    /// <summary>还能不能再加这一种。不能加时返回给用户看的原因。</summary>
    public static string? BlockReason(IEnumerable<ShowSceneElement> existing, ShowElementKind kind)
    {
        var list = existing as IReadOnlyList<ShowSceneElement> ?? [.. existing];
        if (list.Count >= MaxElements)
            return $"一场演出最多 {MaxElements} 个元素";

        var max = MaxCount(kind);
        if (max >= MaxElements) return null;

        var count = 0;
        foreach (var element in list)
        {
            if (element.Kind == kind) count++;
        }

        return count >= max ? $"{KindLabel(kind)}一场演出最多放 {max} 个" : null;
    }

    /// <summary>按绘制顺序留下未超限的元素，多出来的重元素直接跳过。</summary>
    public static List<ShowSceneElement> VisibleElements(IEnumerable<ShowSceneElement> elements)
    {
        var counts = new Dictionary<ShowElementKind, int>();
        var result = new List<ShowSceneElement>();
        foreach (var element in elements)
        {
            if (result.Count >= MaxElements) break;

            // 隐藏的不占绘制名额，免得把后面还能看见的同类型元素挤掉。
            if (!element.IsVisible)
            {
                result.Add(element);
                continue;
            }

            counts.TryGetValue(element.Kind, out var used);
            if (used >= MaxCount(element.Kind)) continue;

            counts[element.Kind] = used + 1;
            result.Add(element);
        }

        return result;
    }

    /// <summary>打开旧版式时如果已经超限，给编辑器一条提示。没超限返回 null。</summary>
    public static string? OverflowHint(IEnumerable<ShowSceneElement> elements)
    {
        var list = elements as IReadOnlyList<ShowSceneElement> ?? [.. elements];
        if (list.Count > MaxElements)
            return $"元素超过 {MaxElements} 个，演出里只显示前 {MaxElements} 个";

        foreach (var group in list.GroupBy(element => element.Kind))
        {
            var max = MaxCount(group.Key);
            if (max >= MaxElements) continue;
            var extra = group.Count() - max;
            if (extra > 0)
                return $"{KindLabel(group.Key)}超过 {max} 个，演出里只显示前 {max} 个";
        }

        return null;
    }
}
