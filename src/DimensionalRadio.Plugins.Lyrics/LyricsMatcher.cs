using Lyricify.Lyrics.Searchers;

namespace DimensionalRadio.Plugins.Lyrics;

/// <summary>从某个源搜回来的一堆候选里挑最像的一条。分数怎么算见 <see cref="LyricMatch"/>，这里只管挑选。</summary>
internal static class LyricsMatcher
{
    /// <summary>
    /// 挑最像的一条，连分数一起给出来。
    /// 几个源之间再叠加内容质量分算总分，这个分数只当身份分用。
    /// </summary>
    public static (ISearchResult? Result, int Score) PickBest(LyricRequest request, List<ISearchResult>? candidates)
    {
        if (candidates is not { Count: > 0 }) return (null, 0);

        ISearchResult? best = null;
        var bestScore = 0;

        foreach (var candidate in candidates)
        {
            var score = LyricMatch.Score(request, candidate.Title, candidate.Artists, candidate.Album,
                candidate.DurationMs is { } ms ? ms / 1000.0 : null);

            if (best is null || score > bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }

        return bestScore >= LyricMatch.MinimumScore ? (best, bestScore) : (null, bestScore);
    }
}
