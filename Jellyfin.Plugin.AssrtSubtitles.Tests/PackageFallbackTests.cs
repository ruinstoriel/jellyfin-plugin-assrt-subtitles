using Jellyfin.Plugin.AssrtSubtitles.Models;
using Xunit;

namespace Jellyfin.Plugin.AssrtSubtitles.Tests;

/// <summary>
/// Tests for the HTTP 493 fallback: when assrt's onthefly per-file link fails,
/// the provider must fall back to the whole-package /download link.
/// </summary>
public class PackageFallbackTests
{
    [Fact]
    public void SelectPackageFallback_WithDistinctPackageUrl_ReturnsPackageEntry()
    {
        var detail = new AssrtSubtitleEntry
        {
            Id = 162222,
            FileName = "Resident Evil.Afterlife.生化危机4.来生.2010.rar",
            Url = "http://file0.assrt.net/download/162222/Resident%20Evil.Afterlife.2010.rar?api=1"
        };
        var failed = new AssrtFileEntry
        {
            FileName = "Resident Evil.Afterlife.生化危机4.来生.2010.srt",
            Url = "http://file0.assrt.net/onthefly/162222/-/1/Resident%20Evil.Afterlife.2010.srt?api=1"
        };

        var fallback = AssrtSubtitleProvider.SelectPackageFallback(detail, failed);

        Assert.NotNull(fallback);
        Assert.Equal(detail.Url, fallback!.Url);
        // 整包必须按压缩包处理，才能走进解压分支
        Assert.Equal(".rar", Path.GetExtension(fallback.FileName));
    }

    [Fact]
    public void SelectPackageFallback_WhenFileAlreadyIsPackage_ReturnsNull()
    {
        var detail = new AssrtSubtitleEntry
        {
            Id = 718167,
            FileName = "生化危机4国配特效字幕.zip",
            Url = "http://file1.assrt.net/download/718167/x.zip?api=1"
        };
        var failed = new AssrtFileEntry
        {
            FileName = "生化危机4国配特效字幕.zip",
            Url = detail.Url
        };

        Assert.Null(AssrtSubtitleProvider.SelectPackageFallback(detail, failed));
    }

    [Fact]
    public void SelectPackageFallback_WithoutPackageUrl_ReturnsNull()
    {
        var detail = new AssrtSubtitleEntry { Id = 1, Url = null };
        var failed = new AssrtFileEntry { FileName = "a.srt", Url = "http://file1.assrt.net/onthefly/1/-/1/a.srt" };

        Assert.Null(AssrtSubtitleProvider.SelectPackageFallback(detail, failed));
    }

    [Fact]
    public void SelectPackageFallback_WhenFileNameLacksExtension_ParsesUrlFileName()
    {
        var detail = new AssrtSubtitleEntry
        {
            Id = 42,
            FileName = null,
            Url = "http://file1.assrt.net/download/42/Some%20Subtitle.7z?api=1"
        };
        var failed = new AssrtFileEntry { FileName = "a.srt", Url = "http://file1.assrt.net/onthefly/42/-/1/a.srt" };

        var fallback = AssrtSubtitleProvider.SelectPackageFallback(detail, failed);

        Assert.NotNull(fallback);
        Assert.Equal("Some Subtitle.7z", fallback!.FileName);
    }

    [Fact]
    public void SelectPackageFallback_WhenNothingHasExtension_DefaultsToZip()
    {
        var detail = new AssrtSubtitleEntry
        {
            Id = 7,
            FileName = "无扩展名",
            Url = "http://file1.assrt.net/download/7/noext?api=1"
        };
        var failed = new AssrtFileEntry { FileName = "a.srt", Url = "http://file1.assrt.net/onthefly/7/-/1/a.srt" };

        var fallback = AssrtSubtitleProvider.SelectPackageFallback(detail, failed);

        Assert.NotNull(fallback);
        Assert.Equal(".zip", Path.GetExtension(fallback!.FileName));
    }
}
