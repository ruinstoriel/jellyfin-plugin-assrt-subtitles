using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AssrtSubtitles.Configuration;
using Jellyfin.Plugin.AssrtSubtitles.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using SharpCompress.Common;
using Microsoft.Extensions.Caching.Memory;
namespace Jellyfin.Plugin.AssrtSubtitles;

/// <summary>
/// Subtitle provider for assrt.net.
/// </summary>
public class AssrtSubtitleProvider : ISubtitleProvider
{
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".ass", ".ssa", ".sub", ".vtt" };
    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase) { ".zip", ".rar", ".7z" };

    private static readonly Dictionary<string, string> LanguageKeyMap = new(StringComparer.OrdinalIgnoreCase)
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

    private readonly IMemoryCache _queryCache = new MemoryCache(new MemoryCacheOptions());

    /// <summary>
    /// 按剧名缓存“剧的年份”，整部剧的所有集共用同一个年份，避免每次搜索都查媒体库。
    /// </summary>
    private readonly IMemoryCache _seriesYearCache = new MemoryCache(new MemoryCacheOptions());
    private readonly AssrtApiClient _apiClient;
    private readonly TypeSafeClient _typeSafeClient;
    private readonly ILibraryManager _libraryManager;

    private readonly ILogger<AssrtSubtitleProvider> _logger;
    private PluginConfiguration _configuration = new ();
    private List<string> _preferredLanguages = new ();

    /// <summary>
    /// Initializes a new instance of the <see cref="AssrtSubtitleProvider"/> class.
    /// </summary>
    public AssrtSubtitleProvider(
        AssrtApiClient apiClient,
        TypeSafeClient typeSafeClient,
        ILibraryManager libraryManager,
        ILogger<AssrtSubtitleProvider> logger)
    {
        _apiClient = apiClient;
        _typeSafeClient = typeSafeClient;
        _libraryManager = libraryManager;
        _logger = logger;
        Instance = this;
        if (Plugin.Instance?.Configuration is { } config)
        {
            ConfigurationChanged(config);
        }
    }

    /// <summary>
    /// Gets the singleton provider instance.
    /// </summary>
    public static AssrtSubtitleProvider? Instance { get; private set; }

    /// <inheritdoc />
    public string Name => "Assrt.net";

    /// <inheritdoc />
    public IEnumerable<VideoContentType> SupportedMediaTypes => new[] { VideoContentType.Episode, VideoContentType.Movie };

    /// <inheritdoc />
    public async Task<IEnumerable<RemoteSubtitleInfo>> Search(SubtitleSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var token = GetApiToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            _logger.LogWarning("Assrt API token not configured; skipping search");
            return Enumerable.Empty<RemoteSubtitleInfo>();
        }

        // 剧集统一使用“剧的年份”（见 ResolveSearchYear），让整部剧的搜索词和排序保持一致
        var searchYear = ResolveSearchYear(request);
        var query = BuildQuery(request, searchYear);
        if (string.IsNullOrWhiteSpace(query))
        {
            _logger.LogDebug("Could not build a search query for the incoming request");
            return Enumerable.Empty<RemoteSubtitleInfo>();
        }

        var preferredLanguages = BuildPreferredLanguageList(request);
        var results = await _apiClient.SearchAsync(token, query, cancellationToken).ConfigureAwait(false);

        var candidates = results
            .Where(entry => !string.IsNullOrWhiteSpace(entry.VideoName))
            .Where(entry => entry.FileList is { Count: > 0 and < 100 })
            .ToList();

        var ordered = await RankCandidatesAsync(candidates, request, searchYear, cancellationToken).ConfigureAwait(false);
        return ordered.Select(entry => MapToResult(entry, preferredLanguages, request));
    }

    /// <summary>
    /// Orders search results by JEV relevance, falling back to the legacy upload-year proximity when JEV is unavailable.
    /// </summary>
    private async Task<IReadOnlyList<AssrtSubtitleEntry>> RankCandidatesAsync(IReadOnlyList<AssrtSubtitleEntry> entries, SubtitleSearchRequest request, int? searchYear, CancellationToken cancellationToken)
    {
        var year = searchYear is int productionYear && productionYear > 0
            ? productionYear
            : DateTime.Now.Year;

        if (entries.Count > 1)
        {
            var ranked = await TryRankWithJevAsync(entries, request, year, cancellationToken).ConfigureAwait(false);
            if (ranked is not null)
            {
                return ranked;
            }
        }

        // 兜底：未配置 TypeSafe token 或 JEV 请求失败时，沿用“上传年份最接近”的排序
        return entries
            .OrderBy(entry => JevRanker.UploadYearDistance(entry, year))
            .ThenBy(entry => entry.Id)
            .ToList();
    }

    private async Task<IReadOnlyList<AssrtSubtitleEntry>?> TryRankWithJevAsync(IReadOnlyList<AssrtSubtitleEntry> entries, SubtitleSearchRequest request, int year, CancellationToken cancellationToken)
    {
        var apiKey = _configuration.TypeSafeApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogDebug("TypeSafe API key not configured; ordering search results by upload date");
            return null;
        }

        var criteria = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            criteria[JevRanker.BuildCandidateKey(entry)] = JevRanker.ResolveDisplayName(entry);
        }

        if (criteria.Count < 2)
        {
            return null;
        }

        var state = JevRanker.BuildState(request, year);
        var instructions = JevRanker.BuildInstructions(request);
        _logger.LogInformation("Ranking {CandidateCount} subtitle candidates with JEV. State: {State}", criteria.Count, state);

        var answer = await _typeSafeClient.EvaluateChoiceAsync(
            apiKey,
            _configuration.TypeSafeApiUrl,
            state,
            instructions,
            criteria,
            cancellationToken).ConfigureAwait(false);

        if (answer is null)
        {
            _logger.LogWarning("JEV ranking returned no answer; ordering search results by upload date");
            return null;
        }

        _logger.LogInformation("JEV picked subtitle {Choice} with confidence {Confidence}", answer.Choice, answer.Confidence ?? 0d);
        return JevRanker.Order(entries, answer.Probabilities, answer.Choice, year);
    }

    /// <inheritdoc />
    public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Fetching subtitle details for id {SubtitleId}, preferred languages: {PreferredLanguages}", id, string.Join(", ", _preferredLanguages));
        if (!int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var subtitleId))
        {
            throw new ArgumentException("Subtitle id must be numeric", nameof(id));
        }

        var token = GetApiToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Assrt API token is not configured.");
        }

        var detail = await _apiClient.GetDetailAsync(token, subtitleId, cancellationToken).ConfigureAwait(false);
        if (detail is null)
        {
            throw new FileNotFoundException($"Subtitle {subtitleId} could not be found on assrt.net");
        }

        var preferredLanguages = _preferredLanguages;
        SubtitleSearchRequest request;
        var language = ResolveLanguage(detail.LanguageInfo, preferredLanguages, preferredLanguages.FirstOrDefault());
        _logger.LogInformation("Resolved language for subtitle id {SubtitleId} is '{Language}'", subtitleId, language ?? "unknown");
        var file = SelectFile(detail, preferredLanguages,_queryCache.TryGetValue(subtitleId, out request) ? request : null);
        if (file is null || string.IsNullOrWhiteSpace(file.Url))
        {
            throw new FileNotFoundException($"Subtitle {subtitleId} does not expose downloadable files.");
        }

        byte[] data;
        try
        {
            data = await _apiClient.DownloadAsync(file.Url, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            // assrt 的 onthefly 单文件直链对部分字幕会 302 跳到错误页并返回 493（服务端解压故障），
            // 而整包 /download 直链一直可用，因此失败时回退到整包，下载后在本地解压。
            var fallback = SelectPackageFallback(detail, file);
            if (fallback is null)
            {
                throw;
            }

            _logger.LogWarning(ex, "Downloading {FileName} from {FileUrl} failed with {StatusCode}; falling back to package {PackageUrl} for subtitle {SubtitleId}", file.FileName, file.Url, ex.StatusCode, fallback.Url, subtitleId);
            file = fallback;
            data = await _apiClient.DownloadAsync(fallback.Url!, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Downloaded  subtitle file {FileName} ({FileSize} bytes) for subtitle id {SubtitleId} from {FileUrl}", file.FileName, data.Length, subtitleId, file.Url);
        var extension = GetExtension(file.FileName);

        // 默认zip 的 filelist 是解压文件，这里的zip 是 filelist 中的依然是压缩文件，这种情况不多见，但也不是没有，所以优先判断扩展名，如果是压缩包则尝试解压，否则直接当做字幕文件处理
        if (ArchiveExtensions.Contains(extension))
        {

            var (stream, format) = ExtractFromArchive(data, preferredLanguages,_queryCache.TryGetValue(subtitleId, out request) ? request : null);
            if (stream is null)
            {
                throw new InvalidDataException($"Unable to extract a usable subtitle from archive {file.FileName ?? file.Url}");
            }

            return new SubtitleResponse
            {
                Format = format ?? "srt",
                Language = language,
                Stream = stream
            };
        }

        return new SubtitleResponse
        {
            Format = NormalizeFormatFromExtension(extension),
            Language = language,
            Stream = new MemoryStream(data)
        };
    }

    /// <summary>
    /// Updates internal configuration cache.
    /// </summary>
    public void ConfigurationChanged(PluginConfiguration configuration)
    {
        _configuration = configuration;
        _logger.LogInformation("Configuration updated. Preferred languages: {PreferredLanguages}", string.Join(", ", configuration.PreferredLanguages));
        _preferredLanguages = configuration.PreferredLanguages
            .Select(l => l.Trim().ToLowerInvariant())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct()
            .ToList();
    }
    private RemoteSubtitleInfo MapToResult(AssrtSubtitleEntry entry, IReadOnlyList<string> preferredLanguages, SubtitleSearchRequest request)
    {
        var language = ResolveLanguage(entry.LanguageInfo, preferredLanguages, request.Language);
        var name = JevRanker.ResolveDisplayName(entry);
        _logger.LogInformation("Mapping subtitle entry {SubtitleId} with name '{EntryName}' and resolved language '{Language}'", entry.Id, name, language);
        if(ArchiveExtensions.Contains(GetExtension(entry.FileName)) && request.IndexNumber != null)
        {
            _logger.LogInformation("Caching search result for subtitle {SubtitleId} with request index {Index} to improve archive entry selection in GetSubtitles.", entry.Id, request.IndexNumber);
            // 设置缓存策略
            var cacheOptions = new MemoryCacheEntryOptions()
                // 绝对过期时间：从现在起 30 分钟后雷打不动必定过期
                .SetAbsoluteExpiration(TimeSpan.FromMinutes(10))
                // 滑动过期时间（可选）：如果 10 分钟内有人访问过，顺延 10 分钟
                .SetSlidingExpiration(TimeSpan.FromMinutes(5));
            _queryCache.Set(entry.Id, request, cacheOptions);
        }
        string dateStr = (entry.UploadTime != null && entry.UploadTime.Length >= 10) 
                 ? $" [{entry.UploadTime[0..10]}]" 
                 : "";
        
        return new RemoteSubtitleInfo
        {
            Id = entry.Id.ToString(CultureInfo.InvariantCulture),
            ProviderName = Name,
            Name = name+"-"+dateStr, // 添加上传日期到名称，格式为 YYYY-MM-DD
            Comment = entry.LanguageInfo?.Description ?? entry.ReleaseSite,
            Author = entry.ReleaseSite,
            ThreeLetterISOLanguageName = language ?? request.Language,
            DateCreated = ParseDate(entry.UploadTime),
            CommunityRating = entry.VoteScore.HasValue ? (float?)entry.VoteScore.Value : null,
            DownloadCount = entry.DownCount,
            Format = NormalizeFormat(entry.SubType),
            IsHashMatch = false,
            HearingImpaired = false,
            MachineTranslated = false,
            AiTranslated = false,
            Forced = false
        };
    }
    private string? GetApiToken()
    {
        var token = _configuration.ApiToken?.Trim();
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private static string BuildQuery(SubtitleSearchRequest request, int? searchYear)
    {
        string? title = null;

        if (request.ContentType == VideoContentType.Episode
            && !string.IsNullOrWhiteSpace(request.SeriesName)
            && request.ParentIndexNumber.HasValue
            && request.IndexNumber.HasValue)
        {
            title = request.SeriesName;
        }
        else if (!string.IsNullOrWhiteSpace(request.Name))
        {
            title = request.Name;
        }
        else if (!string.IsNullOrWhiteSpace(request.MediaPath))
        {
            title = Path.GetFileNameWithoutExtension(request.MediaPath);
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        title = title.Trim();

        // 追加空格 + 年份，缩小搜索范围、提高命中准确度（如 "美国队长：复仇者先锋 2011"）；
        // 若标题里已经带了该年份（常见于用文件名兜底的情况）就不重复追加。
        var yearText = searchYear is int year && year > 0
            ? year.ToString(CultureInfo.InvariantCulture)
            : null;

        if (yearText is not null && !title.Contains(yearText, StringComparison.Ordinal))
        {
            return $"{title} {yearText}";
        }

        return title;
    }

    /// <summary>
    /// 解析本次搜索使用的年份。
    /// 电影直接沿用请求里的 ProductionYear；剧集则去媒体库查一次“剧的年份”，
    /// 整部剧（所有季、所有集）统一用这一个年份，避免每集各自的播出年份
    /// 造成搜索词和按上传年份的排序每集都不一样。
    /// </summary>
    private int? ResolveSearchYear(SubtitleSearchRequest request)
    {
        if (request.ContentType != VideoContentType.Episode)
        {
            return request.ProductionYear is int movieYear && movieYear > 0 ? movieYear : null;
        }

        var seriesName = request.SeriesName?.Trim();
        if (string.IsNullOrWhiteSpace(seriesName))
        {
            // 拿不到剧名时只能退回请求自带的年份（很可能是单集播出年份）
            return request.ProductionYear;
        }

        if (_seriesYearCache.TryGetValue(seriesName, out int cachedYear))
        {
            return cachedYear;
        }

        var seriesYear = FindSeriesYear(request, seriesName);
        if (seriesYear is int year)
        {
            _logger.LogDebug("Resolved series year {Year} for series {SeriesName}", year, seriesName);
            _seriesYearCache.Set(seriesName, year, new MemoryCacheEntryOptions()
                .SetAbsoluteExpiration(TimeSpan.FromMinutes(30)));
            return year;
        }

        _logger.LogDebug("Could not resolve a series year for {SeriesName}; falling back to request year {Year}", seriesName, request.ProductionYear);
        return request.ProductionYear;
    }

    /// <summary>
    /// 从媒体库取剧集的年份：优先 ProductionYear，其次首播日期的年份。
    /// 查不到或查询出错时返回 null，由调用方决定兜底年份。
    /// </summary>
    private int? FindSeriesYear(SubtitleSearchRequest request, string seriesName)
    {
        try
        {
            var series = FindSeries(request, seriesName);
            if (series is null)
            {
                return null;
            }

            var year = series.ProductionYear ?? series.PremiereDate?.Year;
            return year is int resolved && resolved > 0 ? resolved : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve the series year for {SeriesName}", seriesName);
            return null;
        }
    }

    /// <summary>
    /// 定位剧集条目：先用视频文件路径反查（最准确，避免同名剧集串台），
    /// 路径查不到再按剧名在媒体库里找 Series。
    /// </summary>
    private Series? FindSeries(SubtitleSearchRequest request, string seriesName)
    {
        if (!string.IsNullOrWhiteSpace(request.MediaPath)
            && _libraryManager.FindByPath(request.MediaPath, false) is Episode episode
            && episode.Series is { } seriesByPath)
        {
            return seriesByPath;
        }

        return _libraryManager
            .GetItemList(new InternalItemsQuery
            {
                Name = seriesName,
                IncludeItemTypes = new[] { BaseItemKind.Series },
                Recursive = true,
                Limit = 5
            })
            .OfType<Series>()
            .FirstOrDefault();
    }

    private static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private IReadOnlyList<string> BuildPreferredLanguageList(SubtitleSearchRequest request)
    {
        var languages = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Language))
        {
            languages.Add(request.Language.Trim().ToLowerInvariant());
        }

        languages.AddRange(_preferredLanguages);
        return languages.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? ResolveLanguage(AssrtLanguageInfo? languageInfo, IReadOnlyList<string> preferredLanguages, string? fallback)
    {
        var candidates = new List<string>();

        if (languageInfo?.LangList is not null)
        {
            foreach (var lang in languageInfo.LangList.Where(kv => kv.Value))
            {
                if (LanguageKeyMap.TryGetValue(lang.Key, out var mapped))
                {
                    candidates.Add(mapped);
                }
            }
        }

        // Try to guess from description text.
        if (!string.IsNullOrWhiteSpace(languageInfo?.Description))
        {
            var desc = languageInfo.Description.ToLowerInvariant();
            if (desc.Contains("英"))
            {
                candidates.Add("eng");
            }

            if (desc.Contains("中") || desc.Contains("简") || desc.Contains("繁"))
            {
                candidates.Add("zho");
            }

            if (desc.Contains("日"))
            {
                candidates.Add("jpn");
            }

            if (desc.Contains("韩"))
            {
                candidates.Add("kor");
            }
        }

        foreach (var preferred in preferredLanguages)
        {
            var hit = candidates.FirstOrDefault(c => string.Equals(c, preferred, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(hit))
            {
                return hit;
            }
        }

        return candidates.FirstOrDefault() ?? fallback;
    }

    private static string NormalizeFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return "srt";
        }

        var lower = format.ToLowerInvariant();
        if (lower.Contains("ass"))
        {
            return "ass";
        }

        if (lower.Contains("vobsub"))
        {
            return "sub";
        }

        if (lower.Contains("ssa"))
        {
            return "ssa";
        }

        return lower.Contains("srt", StringComparison.OrdinalIgnoreCase) ? "srt" : lower;
    }

    private static string NormalizeFormatFromExtension(string extension)
    {
        var ext = extension.TrimStart('.').ToLowerInvariant();
        return string.IsNullOrWhiteSpace(ext) ? "srt" : ext;
    }

    private static string GetExtension(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetExtension(path);
    }

    private AssrtFileEntry? SelectFile(AssrtSubtitleEntry detail, IReadOnlyList<string> preferredLanguages, SubtitleSearchRequest? request)
    {
        var files = detail.FileList?.Where(f => !string.IsNullOrWhiteSpace(f.Url)).ToList() ?? new List<AssrtFileEntry>();

        if (files.Count == 0 && !string.IsNullOrWhiteSpace(detail.Url))
        {
            files.Add(new AssrtFileEntry
            {
                Url = detail.Url,
                FileName = detail.FileName ?? detail.NativeName ?? $"assrt-{detail.Id}.zip"
            });
        }

        return files
            .OrderByDescending(f => ScoreFile(f, preferredLanguages, request))
            .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    /// <summary>
    /// Builds a fallback entry that downloads the whole assrt package instead of the failed per-file link.
    /// assrt's onthefly single-file links sometimes answer HTTP 493 while the package link stays usable.
    /// Returns null when there is no distinct package URL to fall back to.
    /// </summary>
    internal static AssrtFileEntry? SelectPackageFallback(AssrtSubtitleEntry detail, AssrtFileEntry failedFile)
    {
        var packageUrl = detail.Url;
        if (string.IsNullOrWhiteSpace(packageUrl) ||
            string.Equals(packageUrl, failedFile.Url, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new AssrtFileEntry
        {
            Url = packageUrl,
            FileName = ResolvePackageFileName(detail, packageUrl)
        };
    }

    private static string ResolvePackageFileName(AssrtSubtitleEntry detail, string packageUrl)
    {
        // 整包永远是压缩包：优先用 filename，缺扩展名时从 URL（/download/<id>/<filename>）解析，
        // 实在解析不出就按 .zip 处理走解压分支（ArchiveFactory 按文件头识别真实格式）。
        if (!string.IsNullOrWhiteSpace(detail.FileName) && !string.IsNullOrWhiteSpace(Path.GetExtension(detail.FileName)))
        {
            return detail.FileName;
        }

        if (Uri.TryCreate(packageUrl, UriKind.Absolute, out var uri))
        {
            var fromUrl = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(fromUrl) && !string.IsNullOrWhiteSpace(Path.GetExtension(fromUrl)))
            {
                return fromUrl;
            }
        }

        return $"assrt-{detail.Id}.zip";
    }

    private  int ScoreFile(AssrtFileEntry file, IReadOnlyList<string> preferredLanguages, SubtitleSearchRequest? request)
    {
        var name = file.FileName ?? string.Empty;
        var score = 0;
        var extension = GetExtension(file.FileName);

        if (SubtitleExtensions.Contains(extension))
        {
            score += 100;
        }
        else if (ArchiveExtensions.Contains(extension))
        {
            score += 50;
        }

        if (preferredLanguages.Count > 0)
        {
            if (TryGuessLanguageFromFileName(file.FileName) is { } guessed &&
                preferredLanguages.Any(l => string.Equals(l, guessed, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("File {FileName} TryGuessLanguageFromFileName contains preferred language {Language}, increasing score.", name, guessed);
                score += 30;
            }
            // 文件名中有搜索过的索引   Regex.IsMatch(lowered, @"(?<![a-z])chs|chinese|zh|sc|tc", RegexOptions.IgnoreCase)
            if (request?.IndexNumber is int index && Regex.IsMatch(name, index.ToString("D2") + @"(?![a-zA-Z0-9])", RegexOptions.IgnoreCase))
            {
                _logger.LogInformation("File {FileName} contains the episode index {Index}, increasing score.", name, request.IndexNumber);
                score += 30;
            }
            // 仅提取最后一级目录名，例如 "Cyberpunk Edgerunners"
            string folderName = !string.IsNullOrEmpty(request?.MediaPath) 
                ? System.IO.Path.GetFileName(request.MediaPath.TrimEnd('\\', '/')) 
                : string.Empty;

            string content = string.Concat(folderName, request?.SeriesName, request?.Name);

            // 算分
            double finalScore = MediaMatcher.CalculateSimilarity(content, name);
            
            // 通常设定一个阈值（比如 0.6 或 0.75），大于该值判定为匹配成功
            bool isMatch = finalScore > 0.1; // 这个阈值可以根据实际情况调整
            if (isMatch)            {
                _logger.LogInformation("File {FileName} has a media similarity score of {Score:F2} against content '{Content}', which is above the threshold. Increasing score.", name, finalScore, content);
                score += (int)(finalScore * 100); // 根据相似度增加额外分数，最高可增加100分
            }
        }
        _logger.LogInformation("File {FileName} scored {Score} for subtitle selection.", name, score);
        return score;
    }

    private static string? TryGuessLanguageFromFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var lowered = name.ToLowerInvariant();
        if (Regex.IsMatch(lowered, @"(?<![a-z])chs|chinese|zh|sc|tc", RegexOptions.IgnoreCase))
        {
            return "zho";
        }

        if (Regex.IsMatch(lowered, @"(?<![a-z])eng|english|en(?![a-z])", RegexOptions.IgnoreCase))
        {
            return "eng";
        }

        if (Regex.IsMatch(lowered, @"(?<![a-z])jpn|japanese|jp", RegexOptions.IgnoreCase))
        {
            return "jpn";
        }

        if (Regex.IsMatch(lowered, @"(?<![a-z])kor|korean|kr", RegexOptions.IgnoreCase))
        {
            return "kor";
        }

        return null;
    }

    private  (MemoryStream? Stream, string? Format) ExtractFromArchive(byte[] data, IReadOnlyList<string> preferredLanguages, SubtitleSearchRequest? request)
    {
        using var archive = ArchiveFactory.OpenArchive(new MemoryStream(data));
        var entries = archive.Entries.Where(entry => !entry.IsDirectory).ToList();
        if (entries.Count == 0)
        {
            return (null, null);
        }

        var selected = entries
            .OrderByDescending(entry => ScoreArchiveEntry(entry.Key ?? string.Empty, preferredLanguages,request?.IndexNumber))
            .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .First();

        var output = new MemoryStream();
        using (var entryStream = selected.OpenEntryStream())
        {
            entryStream.CopyTo(output);
        }

        output.Position = 0;
        return (output, NormalizeFormatFromExtension(GetExtension(selected.Key)));
    }

    private  int ScoreArchiveEntry(string name, IReadOnlyList<string> preferredLanguages, int? requestIndex)
    {
        var extension = GetExtension(name);
        var score = SubtitleExtensions.Contains(extension) ? 5 : 1;

        if (preferredLanguages.Count > 0)
        {
            // 文件名中有喜好语言
            if (TryGuessLanguageFromFileName(name) is { } guessed &&
                preferredLanguages.Any(l => string.Equals(l, guessed, StringComparison.OrdinalIgnoreCase)))
            {
                score += 2;
            }
            // 文件名中有搜索过的索引
            if(requestIndex != null && (name.Contains($"{requestIndex.Value:D2}", StringComparison.OrdinalIgnoreCase) || name.Contains($"{requestIndex.Value:D2}", StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("Archive entry {EntryName} contains the episode index {Index}, increasing score.", name, requestIndex);
                score += 4;
            }

        }

        return score;
    }
}
