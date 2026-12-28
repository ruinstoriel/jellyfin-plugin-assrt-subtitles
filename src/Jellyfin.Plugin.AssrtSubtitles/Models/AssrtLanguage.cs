using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AssrtSubtitles.Models;

/// <summary>
/// assrt 语言识别：把 langlist / 描述文本 / 文件名归一成 ISO 639-3 代码集合。
/// 搜索结果排序（<see cref="JevRanker.Order"/>）与下载阶段的文件、包内条目打分共用，
/// 保证“喜好语言（默认简中）在前、中英双语更优先”的判定在两处完全一致。
/// </summary>
public static class AssrtLanguage
{
    /// <summary>
    /// assrt langlist 的键到 ISO 639-3 代码的映射。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> KeyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["langeng"] = "eng",
        ["langen"] = "eng",
        ["langzho"] = "zho",
        ["langchi"] = "zho",
        ["langchs"] = "zho",
        ["langcht"] = "zho",
        ["langdou"] = "zho",
        ["langkor"] = "kor",
        ["langjpn"] = "jpn",
        ["langjap"] = "jpn",
        ["langfre"] = "fra",
        ["langfra"] = "fra",
        ["langspa"] = "spa",
        ["langpor"] = "por",
        ["langpol"] = "pol",
        ["langdut"] = "nld",
        ["langger"] = "deu",
        ["langdeu"] = "deu",
        ["langita"] = "ita",
        ["langrus"] = "rus",
        ["langtha"] = "tha",
        ["langvie"] = "vie",
        ["langukr"] = "ukr"
    };

    // 文件名里的 ASCII 语言标记：只要前后不是字母就算独立标记（. - _ & 空格 都算分隔符），
    // 因此 disc / screen / kitchen 这种“字母构成”的词不会命中，而 movie_eng.srt、chs&eng 会命中
    private static readonly Regex ZhoToken = new (@"(?<![a-zA-Z])(?:chs|cht|chinese|zho|chi|zh|sc|tc)(?![a-zA-Z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EngToken = new (@"(?<![a-zA-Z])(?:eng|english|en)(?![a-zA-Z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JpnToken = new (@"(?<![a-zA-Z])(?:jpn|japanese|jp)(?![a-zA-Z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex KorToken = new (@"(?<![a-zA-Z])(?:kor|korean|kr)(?![a-zA-Z])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 条目的语言集合：langlist / 描述文本，再并上文件名里的标记（文件名常带“简体&amp;英文”这类双语信息）。
    /// </summary>
    /// <param name="entry">搜索结果条目。</param>
    /// <returns>命中的 ISO 639-3 代码，可能同时包含多个（用于识别双语）。</returns>
    public static List<string> OfEntry(AssrtSubtitleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var languages = FromInfo(entry.LanguageInfo);
        foreach (var language in FromFileName(entry.FileName))
        {
            if (!languages.Contains(language))
            {
                languages.Add(language);
            }
        }

        return languages;
    }

    /// <summary>
    /// 从 assrt 的 langlist 与描述文本提取语言代码。
    /// </summary>
    /// <param name="info">assrt 返回的语言信息，可为 null。</param>
    /// <returns>命中的 ISO 639-3 代码，langlist 优先、顺序稳定。</returns>
    public static List<string> FromInfo(AssrtLanguageInfo? info)
    {
        var languages = new List<string>();

        if (info?.LangList is not null)
        {
            foreach (var lang in info.LangList.Where(kv => kv.Value))
            {
                if (KeyMap.TryGetValue(lang.Key, out var mapped))
                {
                    Add(languages, mapped);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(info?.Description))
        {
            AddByText(languages, info.Description);
        }

        return languages;
    }

    /// <summary>
    /// 从文件名提取所有命中的语言。同一文件名可同时命中多个（例如 “简体&amp;英文” → zho + eng），
    /// 这正是“中英双语优先”判定的依据。
    /// </summary>
    /// <param name="name">文件名，可为 null。</param>
    /// <returns>命中的 ISO 639-3 代码。</returns>
    public static List<string> FromFileName(string? name)
    {
        var languages = new List<string>();
        if (string.IsNullOrWhiteSpace(name))
        {
            return languages;
        }

        // 中文标记（简/繁/中/英/日/韩）—— 只认这些明确的字，避免日文标题里的汉字被误判
        AddByText(languages, name);

        AddToken(languages, ZhoToken, "zho", name);
        AddToken(languages, EngToken, "eng", name);
        AddToken(languages, JpnToken, "jpn", name);
        AddToken(languages, KorToken, "kor", name);

        return languages;
    }

    private static void AddByText(ICollection<string> languages, string text)
    {
        // 顺序与历史行为一致：先英后中，保证 ResolveLanguage 在“无喜好语言命中”时的兜底结果不变
        if (text.Contains("英", StringComparison.Ordinal))
        {
            Add(languages, "eng");
        }

        if (text.Contains("中", StringComparison.Ordinal) ||
            text.Contains("简", StringComparison.Ordinal) ||
            text.Contains("繁", StringComparison.Ordinal))
        {
            Add(languages, "zho");
        }

        if (text.Contains("日", StringComparison.Ordinal))
        {
            Add(languages, "jpn");
        }

        if (text.Contains("韩", StringComparison.Ordinal))
        {
            Add(languages, "kor");
        }
    }

    private static void AddToken(ICollection<string> languages, Regex token, string code, string name)
    {
        if (token.IsMatch(name))
        {
            Add(languages, code);
        }
    }

    private static void Add(ICollection<string> languages, string code)
    {
        if (!languages.Contains(code))
        {
            languages.Add(code);
        }
    }
}
