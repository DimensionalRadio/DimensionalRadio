using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DimensionalRadio.Core.Models;

namespace DimensionalRadio.Core.Wallpaper;

/// <summary>Wallpaper Engine 的网页项目：项目根目录、入口页、可调属性定义和默认值。</summary>
public sealed class WeWebProject
{
    public required string RootDirectory { get; init; }
    public required string EntryRelativePath { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Date { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string WorkshopId { get; init; } = string.Empty;
    public string PreviewRelativePath { get; init; } = string.Empty;
    public bool SupportsAudioProcessing { get; init; }
    public JsonObject DefaultProperties { get; init; } = [];
    public IReadOnlyList<WePropertyDefinition> Properties { get; init; } = [];

    public string EntryFullPath => Path.GetFullPath(Path.Combine(RootDirectory, EntryRelativePath));

    /// <summary>项目目录里的 project.json；纯 html 网页没有这个文件。</summary>
    public string ProjectJsonPath => Path.Combine(RootDirectory, "project.json");

    /// <summary>卡片封面用的预览图；没有声明或文件不存在时为 null。</summary>
    public string? PreviewFullPath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(PreviewRelativePath)) return null;
            var full = CombineInside(RootDirectory, PreviewRelativePath);
            return full is not null && File.Exists(full) ? full : null;
        }
    }

    /// <summary>有没有能在设置面板里改的属性。</summary>
    public bool HasEditableProperties => Properties.Any(property => property.IsEditable);

    /// <summary>把用户改过的属性值覆盖到默认定义上，返回页面真正收到的那份属性表。</summary>
    public JsonObject BuildEffectiveProperties(IReadOnlyDictionary<string, string>? overrides)
    {
        var result = (JsonObject)DefaultProperties.DeepClone();
        if (overrides is null || overrides.Count == 0) return result;

        foreach (var (key, rawJson) in overrides)
        {
            if (!result.TryGetPropertyValue(key, out var node) || node is not JsonObject definition) continue;
            try
            {
                definition["value"] = JsonNode.Parse(rawJson);
            }
            catch (JsonException)
            {
                // 设置文件里坏掉的单条值直接忽略，按默认值显示。
            }
        }

        return result;
    }

    /// <summary>WE 用 schemecolor 当壁纸主题色；没有、格式不对或者是纯黑时返回 null，宿主保持原配色。</summary>
    public static string? ResolveSchemeColorHex(JsonObject effectiveProperties)
    {
        string? raw = null;
        foreach (var (key, node) in effectiveProperties)
        {
            if (!string.Equals(key, "schemecolor", StringComparison.OrdinalIgnoreCase)) continue;
            if (node is JsonObject definition) raw = ReadString(definition, "value");
            break;
        }

        if (!WeColor.TryParse(raw, out var r, out var g, out var b)) return null;
        if (WeColor.IsNearlyBlack(r, g, b)) return null;
        return WeColor.ToHex(r, g, b);
    }

    /// <summary>
    /// 从场景路径找 WE 网页项目。传 project.json 直接读它；传 html 就看同目录有没有 project.json。
    /// 不是 WE 项目或项目不完整时返回 null，调用方按普通网页处理。
    /// </summary>
    public static WeWebProject? TryLoad(string scenePath)
    {
        if (string.IsNullOrWhiteSpace(scenePath)) return null;
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(scenePath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        if (!File.Exists(fullPath)) return null;

        if (string.Equals(Path.GetFileName(fullPath), "project.json", StringComparison.OrdinalIgnoreCase))
            return ParseWebProject(fullPath, null);

        if (WebWallpaperPackager.IsDrWebFile(fullPath))
            return DrWebVirtualPackage.TryLoadProjectMetadata(fullPath);

        if (!IsHtml(fullPath)) return null;

        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory)) return null;
        var projectJson = Path.Combine(directory, "project.json");
        if (!File.Exists(projectJson)) return null;

        return ParseWebProject(projectJson, Path.GetFileName(fullPath));
    }

    private static WeWebProject? ParseWebProject(string projectJsonPath, string? entryOverride)
    {
        var root = ReadObject(projectJsonPath);
        if (root is null) return null;
        if (!string.Equals(ReadString(root, "type"), "web", StringComparison.OrdinalIgnoreCase)) return null;

        var directory = Path.GetDirectoryName(Path.GetFullPath(projectJsonPath));
        if (string.IsNullOrEmpty(directory)) return null;

        return ParseFromJsonObject(
            directory,
            root,
            entryFull => File.Exists(entryFull),
            entryOverride);
    }

    internal static WeWebProject? ParseFromJsonObject(
        string rootOrPackagePath,
        JsonObject root,
        Func<string, bool>? entryExistsCheck,
        string? entryOverride = null)
    {
        if (!string.Equals(ReadString(root, "type"), "web", StringComparison.OrdinalIgnoreCase)) return null;

        var isVirtualPackage = WebWallpaperPackager.IsDrWebFile(rootOrPackagePath);
        var entry = entryOverride;
        if (string.IsNullOrWhiteSpace(entry)) entry = ReadString(root, "file");
        if (string.IsNullOrWhiteSpace(entry)) entry = "index.html";

        string entryRelative;
        string previewRelative;
        if (isVirtualPackage)
        {
            var normalizedEntry = WebWallpaperPackager.NormalizeSafeRelativePath(entry) ?? "index.html";
            if (entryExistsCheck is not null && !entryExistsCheck(normalizedEntry))
            {
                normalizedEntry = "index.html";
                if (!entryExistsCheck(normalizedEntry)) return null;
            }
            entryRelative = normalizedEntry;
            var declaredPreview = ReadString(root, "preview");
            previewRelative = WebWallpaperPackager.NormalizeSafeRelativePath(declaredPreview ?? string.Empty) ?? string.Empty;
        }
        else
        {
            var entryFull = CombineInside(rootOrPackagePath, entry);
            if (entryFull is null)
            {
                entry = "index.html";
                entryFull = CombineInside(rootOrPackagePath, entry);
            }
            if (entryFull is null) return null;
            if (entryExistsCheck is not null && !entryExistsCheck(entryFull)) return null;
            entryRelative = Path.GetRelativePath(rootOrPackagePath, entryFull).Replace('\\', '/');
            previewRelative = ResolvePreviewRelative(rootOrPackagePath, ReadString(root, "preview"));
        }

        var general = root["general"] as JsonObject;
        var supportsAudio = ReadBool(general, "supportsaudioprocessing");
        var localization = general?["localization"] as JsonObject;
        var (properties, defaultProperties) = ParseProperties(general?["properties"] as JsonObject, localization);

        var author = ReadString(root, "author");
        if (string.IsNullOrWhiteSpace(author)) author = ReadString(general, "author");
        var date = ReadString(root, "date");
        if (string.IsNullOrWhiteSpace(date)) date = ReadString(root, "updatedAt");
        if (string.IsNullOrWhiteSpace(date)) date = ReadString(root, "updated");

        return new WeWebProject
        {
            RootDirectory = rootOrPackagePath,
            EntryRelativePath = entryRelative,
            Title = ReadString(root, "title") ?? string.Empty,
            Author = author ?? string.Empty,
            Version = ReadScalar(root, "version"),
            Date = date ?? string.Empty,
            Description = ReadString(root, "description") ?? string.Empty,
            WorkshopId = ReadScalar(root, "workshopid"),
            PreviewRelativePath = previewRelative,
            SupportsAudioProcessing = supportsAudio,
            DefaultProperties = defaultProperties,
            Properties = properties
        };
    }

    private static string ReadScalar(JsonObject? obj, string key) =>
        obj?[key] is { } node ? RawScalarString(node) : string.Empty;

    /// <summary>优先用 project.json 里写的 preview，没有就按 WE 常见命名在项目根目录兜底找一张。</summary>
    private static string ResolvePreviewRelative(string directory, string? declared)
    {
        if (!string.IsNullOrWhiteSpace(declared))
        {
            var full = CombineInside(directory, declared);
            if (full is not null && File.Exists(full))
                return Path.GetRelativePath(directory, full).Replace('\\', '/');
        }

        foreach (var name in new[] { "preview.jpg", "preview.png", "preview.gif", "preview.webp" })
        {
            var full = Path.Combine(directory, name);
            if (File.Exists(full)) return name;
        }

        return string.Empty;
    }

    private static (IReadOnlyList<WePropertyDefinition> Properties, JsonObject DefaultProperties) ParseProperties(
        JsonObject? definitions, JsonObject? localization)
    {
        var defaults = new JsonObject();
        var entries = new List<(double Order, int Sequence, WePropertyDefinition Definition)>();
        if (definitions is null) return ([], defaults);

        var sequence = 0;
        foreach (var (key, node) in definitions)
        {
            if (node is not JsonObject definition) continue;

            var rawType = ReadString(definition, "type")?.Trim() ?? string.Empty;
            var text = WePropertyText.Resolve(localization, ReadString(definition, "text"), key);
            // WE 里没写 type 的文本分隔项（常见 key 叫 textline）按普通说明文字处理。
            if (rawType.Length == 0)
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                rawType = "text";
            }
            var type = rawType.ToLowerInvariant();
            var isLayout = type is "group" or "groupend" or "title" or "text" or "divider" or "image";
            var order = ReadDouble(definition, "order") ?? ReadDouble(definition, "index") ?? 999999d;

            if (isLayout)
            {
                entries.Add((order, sequence++, new WePropertyDefinition
                {
                    Key = key,
                    Type = type,
                    Text = text,
                    Condition = ReadString(definition, "condition") ?? string.Empty
                }));
                continue;
            }

            var property = (JsonObject)definition.DeepClone();
            // 安全边界：禁止不可信壁纸包自带本机路径默认值（directory / file），必须由用户在宿主面板显式选取。
            if (type is "directory" or "file")
                property["value"] = JsonValue.Create(string.Empty);
            else if (!property.ContainsKey("value") || property["value"] is null)
                property["value"] = DefaultValue(type, definition);
            defaults[key] = property;

            entries.Add((order, sequence++, new WePropertyDefinition
            {
                Key = key,
                Type = type,
                Text = text,
                Condition = ReadString(definition, "condition") ?? string.Empty,
                Options = ParseOptions(definition, localization),
                Min = ReadDouble(definition, "min") ?? 0d,
                Max = ReadDouble(definition, "max") ?? 100d,
                Decimals = ReadSliderDecimals(definition),
                EditableSlider = ReadBool(definition, "editable")
            }));
        }

        var ordered = entries
            .OrderBy(entry => entry.Order)
            .ThenBy(entry => entry.Sequence)
            .Select(entry => entry.Definition)
            .ToArray();

        return (ordered, defaults);
    }

    private static IReadOnlyList<WePropertyOption> ParseOptions(JsonObject definition, JsonObject? localization)
    {
        if (definition["options"] is not JsonArray options || options.Count == 0) return [];

        var result = new List<WePropertyOption>(options.Count);
        foreach (var option in options)
        {
            if (option is JsonObject optionObject)
            {
                var rawValue = optionObject["value"]?.DeepClone() ?? JsonValue.Create(string.Empty);
                var value = RawScalarString(rawValue);
                var label = WePropertyText.Resolve(localization, ReadString(optionObject, "label"), value);
                result.Add(new WePropertyOption(label, value, rawValue.ToJsonString()));
            }
            else if (option is not null)
            {
                var rawValue = option.DeepClone();
                var value = RawScalarString(rawValue);
                result.Add(new WePropertyOption(value, value, rawValue.ToJsonString()));
            }
        }

        return result;
    }

    private static string RawScalarString(JsonNode? node)
    {
        if (node is not JsonValue value) return string.Empty;
        if (value.TryGetValue<string>(out var text)) return text;
        if (value.TryGetValue<bool>(out var flag)) return flag ? "true" : "false";
        if (value.TryGetValue<double>(out var number))
            return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return value.ToJsonString();
    }

    private static int ReadSliderDecimals(JsonObject definition)
    {
        if (definition["fraction"] is JsonValue fractionValue && fractionValue.TryGetValue<bool>(out var fraction) && !fraction)
            return 0;

        if (ReadDouble(definition, "precision") is { } precision)
            return Math.Clamp((int)Math.Round(precision), 0, 4);

        return 1;
    }

    private static JsonNode DefaultValue(string type, JsonObject definition) => type switch
    {
        "bool" => JsonValue.Create(false),
        "slider" => JsonValue.Create(ReadDouble(definition, "min") ?? 0d),
        "color" => JsonValue.Create("1 1 1"),
        "combo" => ReadFirstComboValue(definition) ?? JsonValue.Create(string.Empty),
        "file" or "directory" => JsonValue.Create(string.Empty),
        _ => JsonValue.Create(string.Empty)
    };

    private static JsonNode? ReadFirstComboValue(JsonObject definition)
    {
        if (definition["options"] is not JsonArray options || options.Count == 0) return null;

        foreach (var option in options)
        {
            if (option is JsonObject optionObject && optionObject["value"] is { } value)
                return value.DeepClone();
            if (option is not null)
                return option.DeepClone();
        }

        return null;
    }

    internal static JsonObject? ReadObject(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static string? ReadString(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue value) return null;
        return value.TryGetValue<string>(out var text) ? text : null;
    }

    private static bool ReadBool(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue value) return false;
        if (value.TryGetValue<bool>(out var flag)) return flag;
        return value.TryGetValue<string>(out var text) && bool.TryParse(text, out flag) && flag;
    }

    private static double? ReadDouble(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var number)) return number;
        return value.TryGetValue<string>(out var text) && double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    internal static bool IsHtml(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm";

    /// <summary>拼出项目目录内的文件；带 .. 或绝对路径越界时返回 null。</summary>
    internal static string? CombineInside(string rootDirectory, string relativePath)
    {
        try
        {
            var root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
            var combined = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            return combined.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? combined : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

/// <summary>场景文件认类型：普通文件按扩展名，WE 的 project.json 按项目声明解析。</summary>
public static class WallpaperSource
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"
    };

    public static SceneResourceType DetectType(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return SceneResourceType.Video;

        if (string.Equals(Path.GetFileName(path), "project.json", StringComparison.OrdinalIgnoreCase))
        {
            return ReadProjectType(path) switch
            {
                "web" => SceneResourceType.Web,
                "video" => SceneResourceType.Video,
                _ => SceneResourceType.Video
            };
        }

        var extension = Path.GetExtension(path);
        if (extension.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".htm", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(WebWallpaperPackager.FileExtension, StringComparison.OrdinalIgnoreCase))
            return SceneResourceType.Web;
        if (ImageExtensions.Contains(extension)) return SceneResourceType.Image;
        return SceneResourceType.Video;
    }

    /// <summary>
    /// 把用户选中的文件解析成真正要存进场景的路径：WE 视频项目落到具体视频文件，
    /// 其余原样返回。类型和标题也一并给出，省得每个入口各写一套扩展名判断。
    /// </summary>
    public static (SceneResourceType Type, string Path, string Title) ResolveSelection(string selectedPath)
    {
        var fullPath = Path.GetFullPath(selectedPath);

        if (string.Equals(Path.GetFileName(fullPath), "project.json", StringComparison.OrdinalIgnoreCase))
        {
            var project = WeWebProject.ReadObject(fullPath);
            var projectType = ReadType(project);
            var title = WeWebProject.ReadString(project, "title") ?? string.Empty;

            if (projectType == "web")
            {
                // 项目声明是网页但入口文件缺失时，不要落入下面 DetectType 再把 project.json 当网页场景返回。
                if (WeWebProject.TryLoad(fullPath) is not null)
                    return (SceneResourceType.Web, fullPath, title);
                return (SceneResourceType.Video, string.Empty, title);
            }
            else if (projectType == "video")
            {
                var entry = WeWebProject.ReadString(project, "file");
                var directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(entry) && !string.IsNullOrEmpty(directory))
                {
                    var videoPath = WeWebProject.CombineInside(directory, entry);
                    if (videoPath is not null && File.Exists(videoPath))
                        return (SceneResourceType.Video, videoPath, title);
                }
            }
        }

        var type = DetectType(fullPath);
        if (type == SceneResourceType.Web)
        {
            // 选了项目里的 index.html 也算整个网页项目：路径归到 project.json，名字用项目标题。
            if (WeWebProject.TryLoad(fullPath) is { } webProject)
                return (SceneResourceType.Web, webProject.ProjectJsonPath, webProject.Title);
            return (SceneResourceType.Web, fullPath, ReadHtmlTitle(fullPath));
        }

        if (DrVidPackager.IsDrVidFile(fullPath))
        {
            try
            {
                var info = DrVidPackager.Peek(fullPath);
                return (SceneResourceType.Video, fullPath, info.Title);
            }
            catch
            {
                return (SceneResourceType.Video, fullPath, Path.GetFileNameWithoutExtension(fullPath));
            }
        }

        return (type, fullPath, string.Empty);
    }

    /// <summary>
    /// 场景/壁纸显示名：网页优先项目标题或页面 &lt;title&gt;，其余沿用调用方给的名字或文件名。
    /// 以前选 index.html 会把默认场景名存成 index，这里统一兜回来。
    /// </summary>
    public static string ResolveDisplayTitle(string? path, string? fallback = null)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (DrVidPackager.IsDrVidFile(path))
            {
                try
                {
                    var info = DrVidPackager.Peek(path);
                    if (!string.IsNullOrWhiteSpace(info.Title)) return info.Title;
                }
                catch
                {
                }
            }

            var project = WeWebProject.TryLoad(path);
            if (project is not null && !string.IsNullOrWhiteSpace(project.Title)) return project.Title.Trim();

            if (DetectType(path) == SceneResourceType.Web)
            {
                var htmlTitle = ReadHtmlTitle(path);
                if (!string.IsNullOrWhiteSpace(htmlTitle)) return htmlTitle;
            }
        }

        if (!string.IsNullOrWhiteSpace(fallback)) return fallback.Trim();
        return Path.GetFileNameWithoutExtension(path ?? string.Empty);
    }

    private static string ReadHtmlTitle(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;

            // 只读页面开头一段，够拿到 <title> 就行，不把整个大文件读进内存。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[32 * 1024];
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) return string.Empty;

            var text = Encoding.UTF8.GetString(buffer, 0, read);
            var match = Regex.Match(text, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (!match.Success) return string.Empty;

            var title = Regex.Replace(WebUtility.HtmlDecode(match.Groups[1].Value), @"\s+", " ").Trim();
            return title.Length > 120 ? title[..120] : title;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>选文件弹窗的统一过滤器；传 null 表示视频、图片、网页都能选。</summary>
    public static string BuildDialogFilter(SceneResourceType? type = null) => type switch
    {
        SceneResourceType.Web => "网页 / 壁纸包|project.json;*.drweb;*.html;*.htm|所有文件|*.*",
        SceneResourceType.Image => "图片 / GIF|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif|所有文件|*.*",
        SceneResourceType.Video => "视频|*.mp4;*.webm;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.drvid|所有文件|*.*",
        _ => "视频|*.mp4;*.webm;*.mkv;*.mov;*.avi;*.wmv;*.flv;*.drvid|图片 / GIF|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif|网页 / 壁纸包|project.json;*.drweb;*.html;*.htm|所有文件|*.*"
    };

    private static string? ReadProjectType(string path) => ReadType(WeWebProject.ReadObject(path));

    private static string? ReadType(JsonObject? project)
    {
        var type = WeWebProject.ReadString(project, "type");
        return type?.Trim().ToLowerInvariant();
    }
}