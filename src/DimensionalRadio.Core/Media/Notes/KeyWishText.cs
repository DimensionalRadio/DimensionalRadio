namespace DimensionalRadio.Core.Media.Notes;

/// <summary>
/// 按系统语言挑光玉寄语的展示文本：优先取对应语言的译文，没有译文但原文就是该语言就用原文；
/// 两者都对不上就返回 null（由调用方清洗掉），避免中文界面里冒出看不懂的日语、英语原文。
/// </summary>
public static class KeyWishText
{
    /// <summary>
    /// 按语言代码（如 zh、ja、en，允许带地区后缀）挑一条留言该展示的文本。
    /// 界面只有中文：系统语言不在中/日/英里时按中文处理。
    /// </summary>
    public static string? Pick(KeyWishItem wish, string? languageCode)
    {
        var target = Normalize(languageCode);
        if (target.Length == 0) target = "zh";

        var translated = target switch
        {
            "ja" => wish.TranslationJa,
            "en" => wish.TranslationEn,
            _ => wish.TranslationZh
        };
        if (!string.IsNullOrWhiteSpace(translated)) return translated.Trim();

        var original = OriginalLanguage(wish.Language);
        if (original.Length > 0 && !string.Equals(original, target, StringComparison.Ordinal)) return null;

        return wish.Content;
    }

    private static string Normalize(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode)) return string.Empty;

        var code = languageCode.Trim().ToLowerInvariant();
        var dash = code.IndexOf('-');
        if (dash > 0) code = code[..dash];

        return code is "zh" or "ja" or "en" ? code : string.Empty;
    }

    private static string OriginalLanguage(string? language) =>
        (language ?? string.Empty).Trim() switch
        {
            "中文" or "简体中文" or "繁體中文" or "繁体中文" or "汉语" => "zh",
            "日本語" or "日语" or "日文" => "ja",
            "English" or "英语" or "英文" => "en",
            _ => string.Empty
        };
}
