
namespace DimensionalRadio.Plugins.LocalLyrics;

/// <summary>
/// 本地歌词与字幕插件：
/// 1. 实现 ILyricsImporter，支持从「正在播放 → 导入字幕」导入 ASS / SSA / SRT / LRC / KRC / QRC / YRC；
/// 2. 实现 ILyricsPlugin，配置本地歌词目录后，切歌时自动扫描匹配同名本地歌词/字幕文件。
/// </summary>
public sealed class LocalLyricsPlugin : ILyricsImporter, ILyricsPlugin, IOpenSourcePlugin, ILegalNoticePlugin
{
    private static readonly string[] SupportedExtensions = [".ass", ".ssa", ".srt", ".lrc", ".krc", ".qrc", ".yrc"];

    private IPluginContext? _context;

    public string Id => "local-lyrics";
    public string Name => "本地歌词与字幕";
    public string Description => "支持 ASS/SSA/SRT 字幕转歌词，以及 LRC、YRC、KRC、QRC 本地歌词导入与目录自动匹配";
    public string Version => GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    public string Author => "Gorden";
    public string Copyright => "© Gorden";

    public IReadOnlyList<string> Extensions => SupportedExtensions;

    public IReadOnlyList<OssNotice> OpenSourceNotices =>
    [
        new("Lyricify.Lyrics.Helper", "0.2.1", "MIT",
            "https://github.com/WXRIW/Lyricify-Lyrics-Helper", "KRC / QRC 解密与 YRC / QRC / KRC 解析")
    ];

    public string PrivacyPolicy =>
        """
        - **文件读取**：只扫你在设置里填的本地歌词目录；设置里的「探测目录」也只是看 QQ 音乐 / 酷狗的常见缓存路径在不在，不读文件内容。
        - **数据去向**：匹配按文件名进行，命中后就在本机解析显示；文件名、目录和歌词内容都不上传，本插件不发起任何网络请求。
        - 目录设置只存在本机。
        """;

    public IReadOnlyList<PluginSetting> Settings { get; } =
    [
        new("autoMatch", "自动匹配本地目录", "切歌时按歌名扫描下方目录；支持 .ass / .ssa / .srt / .lrc / .yrc / .krc / .qrc",
            PluginSettingType.Flag, "true"),
        new("folders", "本地歌词目录", "自动合并同目录 .tlyric / .romalrc / _qmts / _qmRoma，ASS 按 Style 自动分轨合并译文与罗马音",
            PluginSettingType.Folders, string.Empty)
    ];

    public void Initialize(IPluginContext context)
    {
        _context = context;
        _context.Log("本地歌词与字幕插件已就绪");

        if (string.IsNullOrWhiteSpace(context.GetSetting("folders")))
            context.Log("本地歌词目录为空，切歌时不会自动匹配");
    }

    public Task<LyricDocument> ParseAsync(string filePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => LocalLyricsLoader.ParseFile(filePath), cancellationToken);

    public Task<bool> OnTrackChangedAsync(LyricRequest request, ILyricsSink sink,
        CancellationToken cancellationToken = default)
    {
        var autoMatch = (_context?.GetSetting("autoMatch") ?? "true") is not ("0" or "false" or "False");
        var foldersRaw = _context?.GetSetting("folders") ?? string.Empty;
        if (!autoMatch || string.IsNullOrWhiteSpace(foldersRaw) || string.IsNullOrWhiteSpace(request.Title))
            return Task.FromResult(false);

        var folders = foldersRaw
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Directory.Exists)
            .ToArray();
        if (folders.Length == 0) return Task.FromResult(false);

        return Task.Run(() => TryMatchLocal(folders, request, sink, cancellationToken), cancellationToken);
    }

    private bool TryMatchLocal(string[] folders, LyricRequest request, ILyricsSink sink, CancellationToken token)
    {
        LocalLyricFile? best = null;
        var bestScore = 0;
        var scanned = 0;

        foreach (var folder in folders)
        {
            foreach (var file in EnumerateLyricFiles(folder, token))
            {
                token.ThrowIfCancellationRequested();
                scanned++;

                // _qmts / _qmRoma 是同名歌词的译文和罗马音副本，由主文件自己合并，别当独立候选。
                if (LocalLyricFile.IsCompanion(file)) continue;

                var candidate = LocalLyricFile.Parse(file);
                if (candidate.Title is null) continue;

                var score = candidate.Score(request);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
                else if (score == bestScore && best is not null && IsExactTitle(request, candidate))
                {
                    // 同分时曲名一字不差的赢，不然谁先扫到谁截胡。
                    best = candidate;
                }
            }
        }

        if (best is null)
        {
            _context?.Log(scanned == 0
                ? $"本地没匹配：「{request.Title}」/「{request.Artist}」，{folders.Length} 个目录里没有支持的歌词文件"
                : $"本地没匹配：「{request.Title}」/「{request.Artist}」，扫了 {scanned} 个文件，没有一个像的");
            return false;
        }

        if (bestScore < LyricMatch.MinimumScore)
        {
            _context?.Log($"本地没匹配：「{request.Title}」/「{request.Artist}」，最像的是 " +
                          $"{Path.GetFileName(best.Path)}（{bestScore} 分，低于 {LyricMatch.MinimumScore}）");
            return false;
        }

        try
        {
            var doc = LocalLyricsLoader.ParseFile(best.Path, "本地歌词") with { MatchScore = bestScore };
            sink.Submit(doc);
            _context?.Log($"本地命中：{Path.GetFileName(best.Path)}（身份 {bestScore} 分）");
            return true;
        }
        catch (Exception exception)
        {
            _context?.Log($"本地歌词解析失败（{Path.GetFileName(best.Path)}）：{exception.Message}");
            return false;
        }
    }

    /// <summary>曲名剥掉译名括号、统一大小写之后一字不差。</summary>
    private static bool IsExactTitle(LyricRequest request, LocalLyricFile candidate) =>
        string.Equals(LyricMatch.Normalize(request.Title), LyricMatch.Normalize(candidate.Title),
            StringComparison.Ordinal);

    private static IEnumerable<string> EnumerateLyricFiles(string root, CancellationToken token)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerable<string> files;
            IEnumerable<string> subDirs;
            try
            {
                files = Directory.EnumerateFiles(dir);
                subDirs = Directory.EnumerateDirectories(dir);
            }
            catch
            {
                continue;
            }

            foreach (var f in files)
            {
                var ext = Path.GetExtension(f);
                if (SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    yield return f;
            }

            foreach (var sub in subDirs) stack.Push(sub);
        }
    }
}
