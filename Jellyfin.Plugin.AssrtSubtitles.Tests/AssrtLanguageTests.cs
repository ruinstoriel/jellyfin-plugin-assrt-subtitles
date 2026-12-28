using System.Collections.Generic;
using Jellyfin.Plugin.AssrtSubtitles.Models;
using Xunit;

namespace Jellyfin.Plugin.AssrtSubtitles.Tests;

public class AssrtLanguageTests
{
    [Fact]
    public void FromFileName_DetectsBilingualMarkers()
    {
        // assrt 的双语包常见命名：中文标记 + 英文标记同时出现
        var languages = AssrtLanguage.FromFileName("The.Avengers.2012.PROPER.1080p.BluRay.x264.DTS-SWTYBLZ.简体&英文.ass");

        Assert.Contains("zho", languages);
        Assert.Contains("eng", languages);
    }

    [Fact]
    public void FromFileName_DetectsAsciiTokens()
    {
        var languages = AssrtLanguage.FromFileName("Movie.chs&eng.srt");

        Assert.Contains("zho", languages);
        Assert.Contains("eng", languages);
    }

    [Fact]
    public void FromFileName_DetectsSingleLanguageOnly()
    {
        Assert.Contains("zho", AssrtLanguage.FromFileName("Movie.chs.srt"));
        Assert.Contains("eng", AssrtLanguage.FromFileName("Movie.eng.srt"));
        Assert.DoesNotContain("eng", AssrtLanguage.FromFileName("Movie.chs.srt"));
        Assert.DoesNotContain("zho", AssrtLanguage.FromFileName("Movie.eng.srt"));
    }

    [Fact]
    public void FromFileName_IgnoresFalsePositives()
    {
        // sc / en 本身是合法标记（Simplified Chinese / English），
        // 要挡的只是“嵌在别的单词里”的情况：disc / screen / kitchen
        Assert.Empty(AssrtLanguage.FromFileName("The.Kitchen.Disc.S01E02.1080p.srt"));
        Assert.Empty(AssrtLanguage.FromFileName("Movie.Screen.1080p.srt"));
        Assert.Empty(AssrtLanguage.FromFileName("The.Engagement.S01E01.srt"));
    }

    [Fact]
    public void FromFileName_TreatsNonLetterAsSeparator()
    {
        // 下划线、连字符、& 都算分隔符，token 独立即可命中
        var underscore = AssrtLanguage.FromFileName("Show_S01E01_CHS_ENG.srt");
        Assert.Contains("zho", underscore);
        Assert.Contains("eng", underscore);

        var hyphen = AssrtLanguage.FromFileName("movie-sc-en.srt");
        Assert.Contains("zho", hyphen);
        Assert.Contains("eng", hyphen);

        Assert.Contains("eng", AssrtLanguage.FromFileName("movie_eng.srt"));
        Assert.Contains("zho", AssrtLanguage.FromFileName("movie_sc.srt"));
    }

    [Fact]
    public void FromInfo_MapsLangListAndDescription()
    {
        var info = new AssrtLanguageInfo
        {
            LangList = new Dictionary<string, bool>
            {
                ["langchi"] = true,
                ["langeng"] = true,
                ["langjpn"] = false
            },
            Description = "简体&英文"
        };

        var languages = AssrtLanguage.FromInfo(info);

        Assert.Contains("zho", languages);
        Assert.Contains("eng", languages);
        Assert.DoesNotContain("jpn", languages);
    }

    [Fact]
    public void OfEntry_MergesLanguageInfoAndFileName()
    {
        var entry = new AssrtSubtitleEntry
        {
            Id = 1,
            FileName = "Movie.chs&eng.rar",
            LanguageInfo = new AssrtLanguageInfo { LangList = new Dictionary<string, bool> { ["langchi"] = true } }
        };

        var languages = AssrtLanguage.OfEntry(entry);

        Assert.Contains("zho", languages);
        Assert.Contains("eng", languages);
    }
}
