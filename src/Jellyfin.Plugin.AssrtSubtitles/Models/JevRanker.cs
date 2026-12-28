using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;

namespace Jellyfin.Plugin.AssrtSubtitles.Models;

/// <summary>
/// Pure helpers backing the JEV (TypeSafe) ranking of search results.
/// Kept free of side effects so the prompt building and ordering rules can be unit tested without HTTP traffic.
/// </summary>
public static class JevRanker
{
    /// <summary>
    /// Builds the natural language <c>state</c> describing the media the subtitles must match.
    /// </summary>
    public static string BuildState(SubtitleSearchRequest request)
        => BuildState(request, request.ProductionYear);

    /// <summary>
    /// 同上，但年份由调用方统一给出：剧集用“剧的年份”（见 AssrtSubtitleProvider.ResolveSearchYear），
    /// 保证同一部剧的所有集生成的提示词年份一致。
    /// </summary>
    /// <param name="request">The subtitle search request.</param>
    /// <param name="productionYear">覆盖使用的年份；为 null 或 &lt;= 0 时不写入年份。</param>
    /// <returns>The natural language state.</returns>
    public static string BuildState(SubtitleSearchRequest request, int? productionYear)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.ContentType == VideoContentType.Episode
            ? BuildEpisodeState(request, productionYear)
            : BuildMovieState(request, productionYear);
    }

    /// <summary>
    /// 剧集：搜索到的字幕条目几乎都是整季/整剧包，同名条目之间靠集数无法区分，
    /// 具体是哪一集在下载完成后由归档内部的文件名挑选（见 ScoreArchiveEntry）。
    /// 因此这里只描述剧名（和年份、季），刻意不写入集号、单集标题和视频文件名，
    /// 避免 JEV 被集数带偏而选中“同名但不同剧”的结果。
    /// </summary>
    private static string BuildEpisodeState(SubtitleSearchRequest request, int? productionYear)
    {
        var builder = new StringBuilder("找到最匹配剧集的字幕。");

        if (!string.IsNullOrWhiteSpace(request.SeriesName))
        {
            builder.Append("剧名是").Append(request.SeriesName.Trim()).Append('。');
        }

        if (productionYear is int year && year > 0)
        {
            builder.Append("发行年份是").Append(year.ToString(CultureInfo.InvariantCulture)).Append('。');
        }

        if (request.ParentIndexNumber is int season && season > 0)
        {
            builder.Append("季是第").Append(season.ToString(CultureInfo.InvariantCulture)).Append("季。");
        }

        return builder.ToString();
    }

    /// <summary>
    /// 电影：片名 + 年份 + 视频文件名一起给出，便于 JEV 区分同名/重制版本。
    /// </summary>
    private static string BuildMovieState(SubtitleSearchRequest request, int? productionYear)
    {
        var builder = new StringBuilder("找到最匹配电影的字幕。");

        var title = !string.IsNullOrWhiteSpace(request.Name) ? request.Name : request.SeriesName;
        if (!string.IsNullOrWhiteSpace(title))
        {
            builder.Append("作品名字是").Append(title.Trim()).Append('。');
        }

        if (productionYear is int year && year > 0)
        {
            builder.Append("发行年份是").Append(year.ToString(CultureInfo.InvariantCulture)).Append('。');
        }

        var mediaFileName = GetMediaFileName(request);
        if (!string.IsNullOrWhiteSpace(mediaFileName))
        {
            builder.Append("文件是 ").Append(mediaFileName).Append('。');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Builds the choice question asked to JEV for the supplied request.
    /// </summary>
    public static string BuildInstructions(SubtitleSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.ContentType == VideoContentType.Episode
            ? "哪一个最有可能是本剧的字幕。"
            : "哪一个最有可能是本电影的字幕。";
    }

    /// <summary>
    /// Key used for a candidate in the TypeSafe <c>criteria</c> map.
    /// </summary>
    public static string BuildCandidateKey(AssrtSubtitleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Id.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Human readable name of a search result, mirroring what is shown to the user.
    /// </summary>
    public static string ResolveDisplayName(AssrtSubtitleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!string.IsNullOrWhiteSpace(entry.NativeName))
        {
            return entry.NativeName;
        }

        if (!string.IsNullOrWhiteSpace(entry.VideoName))
        {
            return entry.VideoName;
        }

        if (!string.IsNullOrWhiteSpace(entry.Title))
        {
            return entry.Title;
        }

        if (!string.IsNullOrWhiteSpace(entry.FileName))
        {
            return entry.FileName;
        }

        return $"Assrt #{entry.Id}";
    }

    /// <summary>
    /// Orders candidates in layers:
    /// 1. JEV 的最优选择（<paramref name="choice"/>；缺失时取概率最高者）**无条件排第一**，模型只负责这一位；
    /// 2. 其余条目先看语言：命中喜好语言（默认简中）的保证在前；
    /// 3. 同为喜好语言时，中英双语（zho + eng，且 pre 含 zho）再优先；
    /// 4. 同一层内才由 JEV 概率决定先后，最后按上传年份接近度与 id 打破平局。
    /// 未传 <paramref name="preferredLanguages"/>（或为空）时语言键全部相等，退化为 JEV 优先 + 年份排序。
    /// </summary>
    public static IReadOnlyList<AssrtSubtitleEntry> Order(
        IReadOnlyList<AssrtSubtitleEntry> entries,
        IReadOnlyDictionary<string, double>? probabilities,
        string? choice,
        int year,
        IReadOnlyList<string>? preferredLanguages = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var preferred = preferredLanguages ?? Array.Empty<string>();
        var zhoPreferred = preferred.Any(p => string.Equals(p, "zho", StringComparison.OrdinalIgnoreCase));

        // JEV 的最优：显式 choice 优先，没有 choice 时取概率最高的那个
        var topKey = choice;
        if (topKey is null && probabilities is { Count: > 0 })
        {
            topKey = probabilities
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .FirstOrDefault()
                .Key;
        }

        double Score(AssrtSubtitleEntry entry)
        {
            var key = BuildCandidateKey(entry);
            if (probabilities is { Count: > 0 } && probabilities.TryGetValue(key, out var probability))
            {
                return probability;
            }

            return string.Equals(choice, key, StringComparison.Ordinal) ? 1d : 0d;
        }

        // 是否命中喜好语言 / 是否“简中保证 + 含 eng”的中英双语
        (bool Hits, bool Bilingual) LanguageKeys(AssrtSubtitleEntry entry)
        {
            if (preferred.Count == 0)
            {
                return (false, false);
            }

            var languages = AssrtLanguage.OfEntry(entry);
            var hits = languages.Any(l => preferred.Any(p => string.Equals(p, l, StringComparison.OrdinalIgnoreCase)));
            var bilingual = hits && zhoPreferred && languages.Contains("zho") && languages.Contains("eng");
            return (hits, bilingual);
        }

        bool IsJevTop(AssrtSubtitleEntry entry)
            => topKey is not null && string.Equals(topKey, BuildCandidateKey(entry), StringComparison.Ordinal);

        return entries
            .Select(entry => new
            {
                Entry = entry,
                JevTop = IsJevTop(entry),
                Keys = LanguageKeys(entry),
                Score = Score(entry),
                Year = UploadYearDistance(entry, year)
            })
            .OrderByDescending(item => item.JevTop)
            .ThenByDescending(item => item.Keys.Hits)
            .ThenByDescending(item => item.Keys.Bilingual)
            .ThenByDescending(item => item.Score)
            .ThenBy(item => item.Year)
            .ThenBy(item => item.Entry.Id)
            .Select(item => item.Entry)
            .ToList();
    }

    /// <summary>
    /// Legacy fallback ordering: distance between the upload year and the target year.
    /// Entries without a parsable upload date sort last.
    /// </summary>
    public static int UploadYearDistance(AssrtSubtitleEntry? entry, int year)
    {
        if (entry?.UploadTime is { Length: >= 4 } uploadTime
            && int.TryParse(uploadTime.AsSpan(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uploadYear))
        {
            return Math.Abs(uploadYear - year);
        }

        return int.MaxValue;
    }

    private static string? GetMediaFileName(SubtitleSearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.MediaPath))
        {
            return null;
        }

        var fileName = Path.GetFileName(request.MediaPath.Trim());
        return string.IsNullOrWhiteSpace(fileName) ? null : fileName;
    }
}
