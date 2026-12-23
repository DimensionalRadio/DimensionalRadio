using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>WE 组合框里的一个选项：显示名、用来比较的字符串值和原始 JSON 值。</summary>
public sealed record WePropertyOption(string Label, string Value, string RawJson);

/// <summary>
/// project.json 里的一条用户属性定义，已把本地化文案和数值范围整理好，设置面板直接照着画。
/// 标题、说明、分隔线这些布局项也留在列表里，保证和 WE 自己的排列顺序一致。
/// </summary>
public sealed class WePropertyDefinition
{
    public required string Key { get; init; }
    public required string Type { get; init; }
    public string Text { get; init; } = string.Empty;
    public string Condition { get; init; } = string.Empty;
    public IReadOnlyList<WePropertyOption> Options { get; init; } = [];
    public double Min { get; init; }
    public double Max { get; init; } = 100;
    public int Decimals { get; init; } = 1;
    public bool EditableSlider { get; init; }

    /// <summary>设置面板能直接编辑的类型；directory 的文件夹只能由宿主面板选，页面回传不认。</summary>
    public bool IsEditable => Type is "bool" or "slider" or "color" or "combo" or "textinput" or "file" or "directory";
}

/// <summary>WE 的颜色值转换：页面里用 0..1 的“r g b”浮点，宿主界面用 Color。</summary>
public static class WeColor
{
    /// <summary>把 WE 的“r g b”或十六进制 #RGB/#RRGGBB/#AARRGGBB 转成 RGB。带透明度时只取后面的 RGB。</summary>
    public static bool TryParse(string? raw, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('#'))
        {
            var hex = trimmed[1..];
            if (hex.Length == 3)
                hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
            if (hex.Length == 8) hex = hex[2..];
            if (hex.Length != 6) return false;

            return byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
                   byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
                   byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
        }

        var parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return false;
        if (!TryParseComponent(parts[0], out var first) ||
            !TryParseComponent(parts[1], out var second) ||
            !TryParseComponent(parts[2], out var third))
            return false;

        // WE 网页属性统一是 0..1；少数老项目直接写 0..255。
        var scale = Math.Max(first, Math.Max(second, third)) > 1.0001 ? 255d : 1d;
        r = ToByte(first / scale);
        g = ToByte(second / scale);
        b = ToByte(third / scale);
        return true;
    }

    /// <summary>颜色转回 WE 页面要的“r g b”，保留三位小数。</summary>
    public static string Format(byte r, byte g, byte b) => string.Create(CultureInfo.InvariantCulture,
        $"{r / 255d:0.###} {g / 255d:0.###} {b / 255d:0.###}");

    public static string ToHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";

    public static bool IsNearlyBlack(byte r, byte g, byte b) =>
        (0.299 * r + 0.587 * g + 0.114 * b) / 255d < 0.08;

    private static bool TryParseComponent(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);

    private static byte ToByte(double normalized) =>
        (byte)Math.Round(Math.Clamp(normalized, 0d, 1d) * 255d, MidpointRounding.AwayFromZero);
}

/// <summary>把网页回传的属性值按 project.json 的定义校验、换算成宿主存盘用的原始 JSON。</summary>
public static class WePropertyValueNormalizer
{
    public static bool TryNormalize(WePropertyDefinition definition, JsonNode? value, out string rawJson)
    {
        rawJson = string.Empty;
        if (!definition.IsEditable || value is null || definition.Type == "directory") return false;

        return definition.Type switch
        {
            "bool" => TryNormalizeBool(value, out rawJson),
            "slider" => TryNormalizeSlider(definition, value, out rawJson),
            "color" => TryNormalizeColor(value, out rawJson),
            "combo" => TryNormalizeCombo(definition, value, out rawJson),
            "textinput" => TryNormalizeText(value, out rawJson),
            "file" => TryNormalizeFile(value, out rawJson),
            _ => false
        };
    }

    private static bool TryNormalizeBool(JsonNode? value, out string rawJson)
    {
        rawJson = string.Empty;
        if (value is not JsonValue jsonValue) return false;

        bool flag;
        if (jsonValue.TryGetValue<bool>(out var boolValue)) flag = boolValue;
        else if (jsonValue.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed)) flag = parsed;
        else return false;

        rawJson = flag ? "true" : "false";
        return true;
    }

    private static bool TryNormalizeSlider(WePropertyDefinition definition, JsonNode? value, out string rawJson)
    {
        rawJson = string.Empty;
        if (!TryReadDouble(value, out var number)) return false;

        var decimals = Math.Clamp(definition.Decimals, 0, 4);
        var min = Math.Min(definition.Min, definition.Max);
        var max = Math.Max(definition.Min, definition.Max);
        number = Math.Round(Math.Clamp(number, min, max), decimals);
        rawJson = JsonSerializer.Serialize(number);
        return true;
    }

    private static bool TryNormalizeColor(JsonNode? value, out string rawJson)
    {
        rawJson = string.Empty;
        if (value is not JsonValue jsonValue || !jsonValue.TryGetValue<string>(out var text)) return false;
        if (!WeColor.TryParse(text, out var r, out var g, out var b)) return false;

        rawJson = JsonSerializer.Serialize(WeColor.Format(r, g, b));
        return true;
    }

    private static bool TryNormalizeCombo(WePropertyDefinition definition, JsonNode? value, out string rawJson)
    {
        rawJson = string.Empty;
        if (value is not JsonValue) return false;

        var text = ScalarText(value);
        if (text.Length == 0) return false;

        foreach (var option in definition.Options)
        {
            if (!string.Equals(option.Value, text, StringComparison.Ordinal)) continue;
            rawJson = option.RawJson;
            return true;
        }

        foreach (var option in definition.Options)
        {
            if (!string.Equals(option.Value, text, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(option.Label, text, StringComparison.OrdinalIgnoreCase))
                continue;
            rawJson = option.RawJson;
            return true;
        }

        return false;
    }

    private static bool TryNormalizeText(JsonNode? value, out string rawJson)
    {
        rawJson = string.Empty;
        if (value is not JsonValue) return false;
        rawJson = JsonSerializer.Serialize(ScalarText(value));
        return true;
    }

    private static bool TryNormalizeFile(JsonNode? value, out string rawJson)
    {
        rawJson = string.Empty;
        if (value is not JsonValue) return false;
        var text = ScalarText(value).Trim();
        if (text.Length > 0 && !WebAssetStore.IsAssetUrl(text)) return false;
        rawJson = JsonSerializer.Serialize(text);
        return true;
    }

    private static bool TryReadDouble(JsonNode? node, out double number)
    {
        number = 0;
        if (node is not JsonValue value) return false;
        if (value.TryGetValue<double>(out number)) return double.IsFinite(number);
        return value.TryGetValue<string>(out var text) &&
               double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
               double.IsFinite(number);
    }

    private static string ScalarText(JsonNode? node)
    {
        if (node is not JsonValue value) return string.Empty;
        if (value.TryGetValue<string>(out var text)) return text;
        if (value.TryGetValue<bool>(out var flag)) return flag ? "true" : "false";
        if (value.TryGetValue<double>(out var number)) return number.ToString(CultureInfo.InvariantCulture);
        return value.ToJsonString();
    }
}

internal static class WePropertyText
{
    // WE 自带一批 ui_* 文案，没有放在 project.json 的 localization 里；常用的给一份中文，避免面板里露键名。
    private static readonly Dictionary<string, string> BuiltinText = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ui_browse_properties_scheme_color"] = "主题色",
        ["ui_editor_properties_quality"] = "画质",
        ["ui_browse_mobile_upload_modal_preset_low"] = "低",
        ["ui_browse_mobile_upload_modal_preset_medium"] = "中",
        ["ui_browse_mobile_upload_modal_preset_high"] = "高",
        ["ui_editor_properties_color"] = "颜色",
        ["ui_editor_properties_speed"] = "速度",
        ["ui_editor_properties_opacity"] = "不透明度",
        ["ui_editor_properties_brightness"] = "亮度",
        ["ui_editor_properties_size"] = "大小",
        ["ui_editor_properties_volume"] = "音量",
        ["ui_editor_properties_slider"] = "滑块",
        ["ui_editor_properties_checkbox"] = "开关",
        ["ui_editor_properties_combobox"] = "选项",
        ["ui_editor_properties_text"] = "文本"
    };

    public static string Resolve(JsonObject? localization, string? token, string key)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            foreach (var language in new[] { "zh-chs", "zh-cht", "en-us" })
            {
                if (localization?[language] is JsonObject table &&
                    table[token] is JsonValue value &&
                    value.TryGetValue<string>(out var text) &&
                    !string.IsNullOrWhiteSpace(text))
                {
                    return Clean(text);
                }
            }

            if (BuiltinText.TryGetValue(token, out var builtin)) return builtin;

            // 翻译表里没有的 token 去掉前缀当下位显示，至少别在面板里显示一串内部键。
            if (token.StartsWith("user_", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith("ui_", StringComparison.OrdinalIgnoreCase))
            {
                var name = token.StartsWith("user_", StringComparison.OrdinalIgnoreCase) ? token[5..] : token[3..];
                if (!string.IsNullOrWhiteSpace(name))
                    return Clean(name.Replace('_', ' ').Trim());
            }

            // 很多工坊项目直接把说明文字写在 text 里，里面常夹着 <br /> 之类的 HTML 标签。
            return Clean(token);
        }

        return key;
    }

    private static readonly Regex BreakTagPattern = new(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AnyTagPattern = new(@"<[a-zA-Z/!][^>]*>", RegexOptions.Compiled);

    /// <summary>WE 的说明文案带简单 HTML/Markdown 标记，弹窗里按纯文本显示。</summary>
    public static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var result = BreakTagPattern.Replace(text, "\n");
        result = AnyTagPattern.Replace(result, string.Empty);
        result = WebUtility.HtmlDecode(result).Replace("**", string.Empty, StringComparison.Ordinal);
        result = result.Replace("\r\n", "\n").Replace('\r', '\n');
        result = Regex.Replace(result, @"\n{3,}", "\n\n");
        // 不少工坊项目的属性名是 "Show Clock?" 这类英文问句照搬，中文标签也跟着带问号，设置项里看着很脏。
        result = Regex.Replace(result, @"[?？]+(?=\s*(?:\n|$))", string.Empty);
        return result.Trim();
    }
}

/// <summary>
/// WE 属性的 condition 表达式：支持 !、&&、||、比较、括号和 foo.value 引用。
/// 遇到改文案的三元条件、未知标识符或解析失败一律按显示处理，宁可多显示一条设置项，也别把该有的选项藏没了。
/// </summary>
public static class WePropertyCondition
{
    public static bool IsVisible(string? condition, JsonObject effectiveProperties)
    {
        if (string.IsNullOrWhiteSpace(condition)) return true;
        var text = condition.Trim();
        if (text.Contains('?') || text.Contains(".text", StringComparison.OrdinalIgnoreCase)) return true;

        try
        {
            var parser = new Parser(text, effectiveProperties);
            var result = parser.ParseOr();
            return parser.AtEnd ? result.AsBool() : true;
        }
        catch (FormatException)
        {
            return true;
        }
    }

    private enum ValueKind { Undefined, Bool, Number, String }

    private readonly record struct Value(ValueKind Kind, bool Bool, double Number, string Text)
    {
        public static Value Undefined => new(ValueKind.Undefined, false, 0, string.Empty);
        public static Value FromBool(bool value) => new(ValueKind.Bool, value, 0, string.Empty);
        public static Value FromNumber(double value) => new(ValueKind.Number, false, value, string.Empty);
        public static Value FromString(string value) => new(ValueKind.String, false, 0, value);

        public bool AsBool() => Kind switch
        {
            ValueKind.Bool => Bool,
            ValueKind.Number => Math.Abs(Number) > double.Epsilon,
            ValueKind.String => Text.Length > 0 && !string.Equals(Text, "false", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private sealed class Parser
    {
        private readonly string _text;
        private readonly Dictionary<string, Value> _properties = new(StringComparer.OrdinalIgnoreCase);
        private int _pos;

        public Parser(string text, JsonObject effectiveProperties)
        {
            _text = text;
            foreach (var (key, node) in effectiveProperties)
            {
                var value = node is JsonObject definition && definition.TryGetPropertyValue("value", out var raw)
                    ? raw
                    : node;
                _properties[key] = ToValue(value);
            }
        }

        public bool AtEnd
        {
            get { SkipSpaces(); return _pos >= _text.Length; }
        }

        public Value ParseOr()
        {
            var left = ParseAnd();
            while (Match("||"))
            {
                var right = ParseAnd();
                left = Value.FromBool(left.AsBool() || right.AsBool());
            }
            return left;
        }

        private Value ParseAnd()
        {
            var left = ParseEquality();
            while (Match("&&"))
            {
                var right = ParseEquality();
                left = Value.FromBool(left.AsBool() && right.AsBool());
            }
            return left;
        }

        private Value ParseEquality()
        {
            var left = ParseRelational();
            while (true)
            {
                if (Match("===") || Match("=="))
                {
                    var right = ParseRelational();
                    left = Value.FromBool(EqualsLoose(left, right));
                }
                else if (Match("!==") || Match("!="))
                {
                    var right = ParseRelational();
                    left = Value.FromBool(!EqualsLoose(left, right));
                }
                else return left;
            }
        }

        private Value ParseRelational()
        {
            var left = ParseUnary();
            while (true)
            {
                string op;
                if (Match(">=")) op = ">=";
                else if (Match("<=")) op = "<=";
                else if (Match(">")) op = ">";
                else if (Match("<")) op = "<";
                else return left;

                var right = ParseUnary();
                var comparison = Compare(left, right);
                left = Value.FromBool(op switch
                {
                    ">=" => comparison >= 0,
                    "<=" => comparison <= 0,
                    ">" => comparison > 0,
                    _ => comparison < 0
                });
            }
        }

        private Value ParseUnary()
        {
            if (Match("!")) return Value.FromBool(!ParseUnary().AsBool());
            return ParsePrimary();
        }

        private Value ParsePrimary()
        {
            SkipSpaces();
            if (_pos >= _text.Length) throw new FormatException();
            var ch = _text[_pos];
            if (ch == '(')
            {
                _pos++;
                var inner = ParseOr();
                if (!Match(")")) throw new FormatException();
                return inner;
            }
            if (ch is '\'' or '"') return ParseString(ch);
            if (char.IsDigit(ch) || (ch == '-' && _pos + 1 < _text.Length && char.IsDigit(_text[_pos + 1])))
                return ParseNumber();
            if (char.IsLetter(ch) || ch == '_')
                return ParseIdentifier();
            throw new FormatException();
        }

        private Value ParseString(char quote)
        {
            _pos++;
            var builder = new StringBuilder();
            while (_pos < _text.Length)
            {
                var ch = _text[_pos++];
                if (ch == quote) return Value.FromString(builder.ToString());
                if (ch == '\\' && _pos < _text.Length) ch = _text[_pos++];
                builder.Append(ch);
            }
            throw new FormatException();
        }

        private Value ParseNumber()
        {
            var start = _pos;
            if (_text[_pos] == '-') _pos++;
            while (_pos < _text.Length && (char.IsDigit(_text[_pos]) || _text[_pos] == '.')) _pos++;
            if (!double.TryParse(_text[start.._pos], NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                throw new FormatException();
            return Value.FromNumber(number);
        }

        private Value ParseIdentifier()
        {
            var start = _pos;
            while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] is '_' or '.' or '$')) _pos++;
            var token = _text[start.._pos];
            if (token is "true" or "false") return Value.FromBool(token == "true");
            if (token is "null" or "undefined") return Value.Undefined;

            var key = token.EndsWith(".value", StringComparison.OrdinalIgnoreCase) ? token[..^6] : token;
            return _properties.TryGetValue(key, out var value) ? value : Value.Undefined;
        }

        private bool Match(string token)
        {
            SkipSpaces();
            if (_pos + token.Length > _text.Length || string.CompareOrdinal(_text, _pos, token, 0, token.Length) != 0)
                return false;
            _pos += token.Length;
            return true;
        }

        private void SkipSpaces()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
        }

        private static Value ToValue(JsonNode? node)
        {
            if (node is not JsonValue value) return Value.Undefined;
            if (value.TryGetValue<bool>(out var flag)) return Value.FromBool(flag);
            if (value.TryGetValue<double>(out var number)) return Value.FromNumber(number);
            if (value.TryGetValue<string>(out var text)) return Value.FromString(text);
            return Value.FromString(node.ToJsonString());
        }

        private static bool EqualsLoose(Value left, Value right)
        {
            if (left.Kind == ValueKind.Undefined || right.Kind == ValueKind.Undefined)
                return left.Kind == right.Kind;
            if (left.Kind == right.Kind)
            {
                return left.Kind switch
                {
                    ValueKind.Bool => left.Bool == right.Bool,
                    ValueKind.Number => Math.Abs(left.Number - right.Number) < 1e-9,
                    _ => string.Equals(left.Text, right.Text, StringComparison.Ordinal)
                };
            }

            if (left.Kind == ValueKind.Bool || right.Kind == ValueKind.Bool)
            {
                var boolValue = left.Kind == ValueKind.Bool ? left.Bool : right.Bool;
                var text = left.Kind == ValueKind.String ? left.Text : right.Kind == ValueKind.String ? right.Text : null;
                return text is not null && bool.TryParse(text, out var parsed) && parsed == boolValue;
            }

            if (left.Kind == ValueKind.Number || right.Kind == ValueKind.Number)
            {
                var number = left.Kind == ValueKind.Number ? left.Number : right.Number;
                var text = left.Kind == ValueKind.String ? left.Text : right.Kind == ValueKind.String ? right.Text : null;
                return text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                       Math.Abs(number - parsed) < 1e-9;
            }

            return false;
        }

        private static int Compare(Value left, Value right)
        {
            if (left.Kind == ValueKind.Number && right.Kind == ValueKind.Number)
                return left.Number.CompareTo(right.Number);
            if (left.Kind == ValueKind.String && right.Kind == ValueKind.String)
                return string.CompareOrdinal(left.Text, right.Text);
            if (left.Kind == ValueKind.Bool && right.Kind == ValueKind.Bool)
                return left.Bool.CompareTo(right.Bool);
            throw new FormatException();
        }
    }
}