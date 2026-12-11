using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MediaClue;

[Flags]
internal enum ThemeRoles { None = 0, Opening = 1, Ending = 2, Both = Opening | Ending }

public sealed class SearchProvider(AiClient ai, ISearchManager searches, ILibraryManager library,
    IUserManager users, DeviceMessages messages, ILogger<SearchProvider> logger) : IInternalSearchProvider
{
    private static readonly BaseItemKind[] Supported = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Audio];
    private static readonly string[] CluePhrases = ["哪部", "哪首", "哪一部", "哪一首", "哪齣", "有一部", "有首", "有一首", "劇情是", "歌詞有", "有部電影", "有一齣", "what movie", "what song", "which movie", "which song", "film where", "movie where", "song that", "的片頭曲", "的片尾曲", "的主題曲", "的插曲", "的片头曲", "的主题曲", "剧情是", "歌词有", "opening theme for", "opening theme of", "ending theme for", "ending theme of", "theme song for", "theme song from"];
    private static readonly string[] OpeningPhrases = ["片頭曲", "片头曲", "片頭歌", "片头歌", "opening theme", "opening song", "オープニング"];
    private static readonly string[] EndingPhrases = ["片尾曲", "片尾歌", "ending theme", "ending song", "エンディング"];
    private static readonly string[] ThemePhrases = ["主題曲", "主题曲", "theme song", "テーマソング"];
    private static readonly Regex ThemeAbbreviation = new(@"(?<![a-z0-9])(?:OP|ED)(?:[1-9][0-9]?)?(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrackNumber = new(@"^\s*(?:[0-9]{1,3}[.、)_:–-]\s+|\[[0-9]{1,3}\]\s*)", RegexOptions.CultureInvariant);
    public string Name => "Media Clue";
    public int Priority => 50;
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    public bool CanSearch(SearchProviderQuery query)
    {
        if (Plugin.Instance?.Configuration is not { } config || query.UserId is not { } userId || userId == Guid.Empty)
            return false;
        if (PopupCommand.Parse(query.SearchTerm) is not null)
        {
            if (config.ShowDeviceMessages) messages.ObserveSearch(userId, query.SearchTerm?.Trim());
            return true;
        }
        if (!config.IsReady) return false;
        var clue = GetClue(query.SearchTerm, config.AutoDetect);
        if (config.ShowDeviceMessages) messages.ObserveSearch(userId, clue ?? query.SearchTerm?.Trim());
        return EligibleKinds(query).Length > 0 && clue is not null;
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        if (Plugin.Instance?.Configuration is not { } config || query.UserId is not { } id || users.GetUserById(id) is not { } user)
            return [];
        if (PopupCommand.Parse(query.SearchTerm) is { } command)
        {
            await messages.HandleSettingsAsync(id, command, ct);
            return [];
        }
        if (!config.IsReady || GetClue(query.SearchTerm, config.AutoDetect) is not { } clue || searches.GetProviders()
                .FirstOrDefault(x => x is IInternalSearchProvider && x.Name == "Database") is not { } database)
            return [];
        var explicitSearch = HasAiPrefix(query.SearchTerm?.TrimStart() ?? string.Empty);
        var themes = IsThemeClue(clue);
        var audience = config.ShowDeviceMessages ? messages.Capture(id, clue) : null;
        BaseItem? ReadVisible(Guid itemId) => library.GetItemById<BaseItem>(itemId, user);
        try
        {
            await Task.Delay(220, ct);
            if (!explicitSearch && await HasExactTitleAsync(database, id, clue, ReadVisible, ct)) return [];
            var candidates = AddSeriesContext(await ai.ResolveAsync(config, id, clue, ct), clue, themes);
            var matchStart = Stopwatch.GetTimestamp();
            var matches = await LookupAsync(database, query, candidates, EligibleKinds(query), ReadVisible, ct);
            if (audience is not null && (themes || candidates.Length > 1 || matches.Count == 0))
                await NotifyResultsAsync(database, audience, candidates, themes, ReadVisible, ct);
            if (themes) logger.LogInformation("Media Clue matched {Count} native items in {Milliseconds:F0} ms after web search.",
                matches.Count, Stopwatch.GetElapsedTime(matchStart).TotalMilliseconds);
            var limit = themes ? Math.Max(1, query.Limit ?? int.MaxValue) : Math.Clamp(query.Limit ?? 12, 1, 30);
            return matches.Take(limit).ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (MediaClueException ex)
        {
            logger.LogDebug("Media Clue skipped web search results: {Reason}", ex.Message);
            if (audience is not null && (themes || explicitSearch)) await messages.FailedAsync(audience, ex, ct);
            return [];
        }
        catch (Exception ex)
        {
            logger.LogWarning("Media Clue search failed ({Type}); using regular Jellyfin search.", ex.GetType().Name);
            return [];
        }
    }

    private async Task NotifyResultsAsync(ISearchProvider database, SearchAudience audience, Candidate[] candidates,
        bool themes, Func<Guid, BaseItem?> readVisible, CancellationToken ct)
    {
        if (!messages.IsCurrent(audience)) return;
        var found = new HashSet<Candidate>();
        // The client may be making a movie or song request. The notice must use the entire visible library.
        var global = new SearchProviderQuery { SearchTerm = audience.Clue, UserId = audience.UserId };
        await LookupAsync(database, global, candidates, Supported, readVisible, ct, found);
        var rows = candidates.Select(candidate => new SongNotice(candidate, found.Contains(candidate)))
            .Where(row => themes || !row.InLibrary).ToArray();
        if (themes || rows.Length > 0) await messages.NotifyAsync(audience, rows, themes, ct);
    }

    private static Candidate[] AddSeriesContext(Candidate[] candidates, string clue, bool themes)
    {
        if (!themes) return candidates;
        // A compact title followed by OP/ED often exactly matches the local soundtrack folder.
        var parts = ThemeAbbreviation.Matches(clue);
        if (parts.Count != 1 || clue[(parts[0].Index + parts[0].Length)..].Trim(' ', '?', '？').Length > 0) return candidates;
        var title = clue[..parts[0].Index].Trim();
        return title.Length is < 2 or > 120 ? candidates : candidates.Select(candidate => candidate with
        {
            SeriesNames = [.. (candidate.SeriesNames ?? []), title]
        }).ToArray();
    }

    private static BaseItemKind[] EligibleKinds(SearchProviderQuery query) => Supported.Where(kind =>
        query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes.Contains(kind) : !query.ExcludeItemTypes.Contains(kind)).ToArray();

    internal static string? GetClue(string? input, bool auto)
    {
        var query = input?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 600 || PopupCommand.IsReserved(query)) return null;
        if (HasAiPrefix(query))
        {
            var clue = query[3..].Trim();
            return clue.Length >= 3 ? clue : null;
        }
        return auto && (IsThemeClue(query) || query.Length >= 8 && (query.EndsWith('?') || query.EndsWith('？') ||
            CluePhrases.Any(text => query.Contains(text, StringComparison.OrdinalIgnoreCase)))) ? query : null;
    }

    private static bool HasAiPrefix(string query) => query.StartsWith("AI ", StringComparison.OrdinalIgnoreCase) ||
        query.StartsWith("AI:", StringComparison.OrdinalIgnoreCase) || query.StartsWith("AI：", StringComparison.OrdinalIgnoreCase);

    internal static bool IsThemeClue(string query) => GetThemeRoles(query) != ThemeRoles.None;

    internal static ThemeRoles GetThemeRoles(string query)
    {
        if (query.Length < 4) return ThemeRoles.None;
        var text = query.Normalize(NormalizationForm.FormKC);
        var roles = ReadThemeCredits(text);
        return roles != ThemeRoles.None ? roles : ContainsAny(text, ThemePhrases) ? ThemeRoles.Both : ThemeRoles.None;
    }

    internal static ThemeRoles ReadThemeCredits(string text)
    {
        var roles = ThemeRoles.None;
        if (ContainsAny(text, OpeningPhrases)) roles |= ThemeRoles.Opening;
        if (ContainsAny(text, EndingPhrases)) roles |= ThemeRoles.Ending;
        foreach (Match abbreviation in ThemeAbbreviation.Matches(text))
            roles |= abbreviation.Value.StartsWith("op", StringComparison.OrdinalIgnoreCase) ? ThemeRoles.Opening : ThemeRoles.Ending;
        return roles;
    }

    private static bool ContainsAny(string query, string[] phrases) =>
        phrases.Any(phrase => query.Contains(phrase, StringComparison.OrdinalIgnoreCase));

    private static async Task<bool> HasExactTitleAsync(ISearchProvider database, Guid userId, string clue,
        Func<Guid, BaseItem?> readVisible, CancellationToken ct)
    {
        // Some official titles contain question marks or common clue phrases. Only an explicit
        // AI request overrides an exact title already visible to this user.
        var hits = await database.SearchAsync(new SearchProviderQuery
        {
            SearchTerm = clue, UserId = userId, IncludeItemTypes = Supported, Limit = 12
        }, ct);
        return hits.Any(hit => readVisible(hit.ItemId) is { } item && (Same(clue, item.Name) || Same(clue, item.OriginalTitle)));
    }

    private static async Task<List<SearchResult>> LookupAsync(ISearchProvider database, SearchProviderQuery query,
        Candidate[] candidates, BaseItemKind[] kinds, Func<Guid, BaseItem?> readVisible, CancellationToken ct,
        HashSet<Candidate>? found = null)
    {
        var results = new List<SearchResult>();
        var ids = new HashSet<Guid>();
        for (var i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            var kind = candidate.Kind switch { "song" => BaseItemKind.Audio, "series" => BaseItemKind.Series, _ => BaseItemKind.Movie };
            if (!kinds.Contains(kind)) continue;
            foreach (var alias in candidate.Names)
            {
                ct.ThrowIfCancellationRequested();
                var hits = await database.SearchAsync(new SearchProviderQuery
                {
                    SearchTerm = alias, UserId = query.UserId, ParentId = query.ParentId,
                    IncludeItemTypes = [kind], MediaTypes = query.MediaTypes, Limit = 12
                }, ct);
                foreach (var hit in hits)
                {
                    if (readVisible(hit.ItemId) is not { } item || !Matches(candidate, item)) continue;
                    found?.Add(candidate);
                    if (!ids.Add(hit.ItemId)) continue;
                    var score = Math.Max(75f, 98f - i);
                    if (item is Audio audio && Same(candidate.Album, audio.Album)) score += 1f;
                    results.Add(new SearchResult(hit.ItemId, score));
                }
            }
        }
        return results;
    }

    internal static bool Matches(Candidate candidate, BaseItem item)
    {
        if (item is not Audio audio)
            return candidate.Names.Any(alias => Same(alias, item.Name) || Same(alias, item.OriginalTitle)) &&
                (candidate.Year is null || item.ProductionYear is null || item.ProductionYear == candidate.Year);

        if (!candidate.Names.Any(alias => SameTrackTitle(alias, audio.Name) || SameTrackTitle(alias, audio.OriginalTitle))) return false;
        var artists = audio.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist)).ToArray();
        if (artists.Length == 0) artists = audio.AlbumArtists.Where(artist => !string.IsNullOrWhiteSpace(artist)).ToArray();
        if (artists.Length > 0) return candidate.PerformerNames.Any(name => artists.Any(artist => Same(name, artist)));
        // Untagged tracks need a second match. Accept a known album or a parent folder for the identified series.
        if (Same(candidate.Album, audio.Album)) return true;
        var folders = audio.Path?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).SkipLast(1).TakeLast(3) ?? [];
        return candidate.SeriesNames?.Any(series => folders.Any(folder => Same(series, folder))) == true;
    }

    private static bool SameTrackTitle(string title, string? local) => Same(title, local) ||
        (local is not null && Same(title, TrackNumber.Replace(local.Normalize(NormalizationForm.FormKC), string.Empty)));

    private static bool Same(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        static string Canonical(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
        var a = Canonical(left);
        return a.Length > 0 && a == Canonical(right);
    }
}

internal readonly record struct PopupCommand(string? Code)
{
    private static readonly string[] OpenTerms = ["媒體線索設定", "媒体线索设置", "Media Clue settings"];
    private static readonly string[] CodePrefixes = ["媒體線索提示 ", "媒体线索提示 ", "Media Clue popup "];

    internal static PopupCommand? Parse(string? text)
    {
        var query = text?.Trim().Normalize(NormalizationForm.FormKC);
        if (string.IsNullOrEmpty(query)) return null;
        if (OpenTerms.Contains(query.TrimEnd('!'), StringComparer.OrdinalIgnoreCase)) return new PopupCommand(null);
        foreach (var prefix in CodePrefixes)
        {
            if (!query.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var code = query[prefix.Length..];
            return code.Length == 6 && code.All(char.IsAsciiDigit) ? new PopupCommand(code) : null;
        }
        return null;
    }

    internal static bool IsReserved(string query) => OpenTerms.Concat(CodePrefixes)
        .Any(prefix => query.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}

internal sealed record SearchAudience(string SessionId, Guid UserId, string Client, string DeviceId, string Clue, string Language);
internal sealed record SongNotice(Candidate Candidate, bool InLibrary);

public sealed class DeviceMessages(IHttpContextAccessor context, ISessionManager sessions, PopupPreferences preferences, ILogger<DeviceMessages> logger) : IDisposable
{
    private readonly MemoryCache _recent = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly MemoryCache _latest = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly MemoryCache _settingsCodes = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly object _gate = new();
    private sealed record SettingsCode(string Value, bool Enable);

    internal void ObserveSearch(Guid userId, string? clue)
    {
        if (string.IsNullOrWhiteSpace(clue) || Capture(userId, clue) is not { } audience) return;
        _latest.Set(audience.SessionId, clue, new MemoryCacheEntryOptions { Size = 1 });
    }

    internal SearchAudience? Capture(Guid userId, string clue) => preferences.IsEnabled(userId) ? CaptureDevice(userId, clue) : null;

    private SearchAudience? CaptureDevice(Guid userId, string clue)
    {
        var principal = context.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true || !Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var authenticatedId) ||
            authenticatedId != userId || userId == Guid.Empty || string.Equals(principal.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase)) return null;
        var device = principal.FindFirst("Jellyfin-DeviceId")?.Value;
        var client = principal.FindFirst("Jellyfin-Client")?.Value;
        if (string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(client)) return null;
        var matches = sessions.Sessions.Where(session => session.UserId == userId && session.DeviceId == device && session.Client == client &&
            session.SupportedCommands.Contains(GeneralCommandType.DisplayMessage) && session.SessionControllers.Any(controller => controller.IsSessionActive)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var locale = context.HttpContext?.Request.GetTypedHeaders().AcceptLanguage
            .OrderByDescending(language => language.Quality ?? 1).FirstOrDefault()?.Value.ToString() ?? string.Empty;
        var language = locale.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
            locale.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) || locale.Equals("zh-SG", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" :
            locale.Equals("zh", StringComparison.OrdinalIgnoreCase) || locale.StartsWith("zh-", StringComparison.OrdinalIgnoreCase) ? "zh-Hant" : "en";
        return new SearchAudience(matches[0].Id, userId, client, device, clue, language);
    }

    internal bool IsCurrent(SearchAudience audience) =>
        Plugin.Instance?.Configuration.ShowDeviceMessages == true && preferences.IsEnabled(audience.UserId) &&
        (!_latest.TryGetValue<string>(audience.SessionId, out var clue) || StringComparer.OrdinalIgnoreCase.Equals(clue, audience.Clue)) &&
        sessions.Sessions.Any(session => session.Id == audience.SessionId && session.UserId == audience.UserId &&
            session.DeviceId == audience.DeviceId && session.Client == audience.Client &&
            session.SupportedCommands.Contains(GeneralCommandType.DisplayMessage) && session.SessionControllers.Any(controller => controller.IsSessionActive));

    internal async Task HandleSettingsAsync(Guid userId, PopupCommand command, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || CaptureDevice(userId, string.Empty) is not { } audience) return;
        var key = (userId, audience.SessionId);
        string text;
        try
        {
            lock (_gate)
            {
                if (ct.IsCancellationRequested) return;
                _settingsCodes.TryGetValue<SettingsCode>(key, out var pending);
                if (command.Code is null)
                {
                    if (pending is not null) return;
                    var enabled = preferences.IsEnabled(userId);
                    var nonce = RandomNumberGenerator.GetInt32(100000, 1000000).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    pending = new SettingsCode(nonce, !enabled);
                    _settingsCodes.Set(key, pending, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
                    text = audience.Language switch
                    {
                        "zh-Hant" => enabled ? $"目前已開啟。搜尋「媒體線索提示 {nonce}」關閉。代碼 5 分鐘內可用一次。"
                            : $"目前已關閉。搜尋「媒體線索提示 {nonce}」開啟。代碼 5 分鐘內可用一次。",
                        "zh-Hans" => enabled ? $"当前已开启。搜索「媒体线索提示 {nonce}」关闭。代码 5 分钟内可用一次。"
                            : $"当前已关闭。搜索「媒体线索提示 {nonce}」开启。代码 5 分钟内可用一次。",
                        _ => enabled ? $"Popups are on. Search for ‘Media Clue popup {nonce}’ to turn them off. The code works once in the next 5 minutes."
                            : $"Popups are off. Search for ‘Media Clue popup {nonce}’ to turn them on. The code works once in the next 5 minutes."
                    };
                }
                else
                {
                    if (pending is null || pending.Value != command.Code) return;
                    _settingsCodes.Remove(key);
                    preferences.SetEnabled(userId, pending.Enable);
                    text = audience.Language switch
                    {
                        "zh-Hant" => pending.Enable ? "此帳號的搜尋彈窗已開啟。" : "此帳號的搜尋彈窗已關閉。",
                        "zh-Hans" => pending.Enable ? "此账号的搜索提示已开启。" : "此账号的搜索提示已关闭。",
                        _ => pending.Enable ? "Search popups are on for this account." : "Search popups are off for this account."
                    };
                }
            }
            var title = audience.Language switch { "zh-Hant" => "媒體線索提示設定", "zh-Hans" => "媒体线索提示设置", _ => "Media Clue popup settings" };
            await sessions.SendMessageCommand(audience.SessionId, audience.SessionId,
                new MessageCommand { Header = title, Text = text, TimeoutMs = command.Code is null ? null : 3000 }, ct);
        }
        catch (Exception ex) { logger.LogDebug("Could not complete Media Clue popup settings ({Type}).", ex.GetType().Name); }
    }

    internal Task NotifyAsync(SearchAudience audience, IReadOnlyList<SongNotice> rows, bool themes, CancellationToken ct)
    {
        var formatForWeb = audience.Client.Contains("Web", StringComparison.OrdinalIgnoreCase) ||
            audience.Client.Contains("Jellyfin Mobile", StringComparison.OrdinalIgnoreCase);
        return SendAsync(audience, DescribeCandidates(rows, audience.Language, themes, formatForWeb), false, ct);
    }

    internal Task FailedAsync(SearchAudience audience, MediaClueException error, CancellationToken ct) =>
        SendAsync(audience, audience.Language switch { "zh-Hant" => error.Message, "zh-Hans" => error.SimplifiedMessage, _ => error.EnglishMessage }, true, ct);

    private async Task SendAsync(SearchAudience audience, string text, bool failure, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !IsCurrent(audience)) return;
        var key = (audience.SessionId, AiClient.SearchKey(audience.Clue), failure);
        lock (_gate)
        {
            if (_recent.TryGetValue(key, out _)) return;
            _recent.Set(key, true, new MemoryCacheEntryOptions { Size = 1 });
        }
        var header = audience.Language switch { "zh-Hant" => "媒體線索", "zh-Hans" => "媒体线索", _ => "Media Clue" };
        try
        {
            await sessions.SendMessageCommand(audience.SessionId, audience.SessionId, new MessageCommand
            {
                Header = $"{header} · {PlainText(audience.Clue, 72)}",
                Text = text,
                TimeoutMs = null
            }, ct);
        }
        catch (Exception ex) { logger.LogDebug("Could not display Media Clue message ({Type}).", ex.GetType().Name); }
    }

    private static string PlainText(string text, int limit) => new string(text.Where(c => !char.IsControl(c)).Take(limit).ToArray())
        .Trim().Replace('<', '‹').Replace('>', '›');

    internal static string DescribeCandidates(IReadOnlyList<SongNotice> rows, string language, bool themes, bool web = false)
    {
        string Local(string traditional, string simplified, string english) => language switch
        {
            "zh-Hant" => traditional, "zh-Hans" => simplified, _ => english
        };
        if (rows.Count == 0) return Local("網搜完成，未能查證歌名。", "网页搜索完成，未能查证歌名。", "Web search finished without verified song titles.");
        var lines = new List<string>();
        if (themes) lines.Add(Local("各季查證到的歌曲與館藏狀態", "各季已查证的歌曲和媒体库状态", "Verified songs by season and library status"));
        else lines.Add(Local("館藏未配對到這些網搜候選。", "媒体库未匹配到这些网页搜索候选。", "No library matches for these web search candidates."));
        if (themes && rows.Any(row => row.Candidate.CoverageIncomplete))
            lines.Add(Local("部分季別的曲目未核實齊全。", "部分季别的曲目尚未核实齐全。", "Some seasons may have themes that could not be verified."));
        foreach (var row in rows.OrderBy(row => row.Candidate.Season ?? int.MaxValue).ThenBy(row => row.Candidate.Cour ?? 0))
        {
            var candidate = row.Candidate;
            var title = PlainText(candidate.Title, 200);
            var artist = candidate.Kind == "song" ? candidate.PerformerNames.FirstOrDefault() : null;
            var name = artist is null ? $"「{title}」" : $"「{title}」 — {PlainText(artist, 120)}";
            if (!themes) { lines.Add(name); continue; }
            var season = candidate.Season is > 0 ? Local($"第 {candidate.Season} 季", $"第 {candidate.Season} 季", $"Season {candidate.Season}") :
                Local("季別未確認", "季别待确认", "Season unverified");
            if (candidate.Cour is > 0) season += Local($" 第 {candidate.Cour} 部分", $" 第 {candidate.Cour} 部分", $" Part {candidate.Cour}");
            var episodes = string.IsNullOrWhiteSpace(candidate.Episodes) ? string.Empty : $" · {PlainText(candidate.Episodes, 48)}";
            var role = candidate.Role?.ToLowerInvariant() switch { "op" => " · OP", "ed" => " · ED", _ => string.Empty };
            var status = row.InLibrary ? Local("已收錄", "已收录", "In library") : Local("未配對", "未匹配", "Unmatched");
            lines.Add($"{season}{role}{episodes} · [{status}] {name}");
        }
        if (!web) return string.Join(" • ", lines);
        var body = string.Join("<br>", lines.Select(line => System.Net.WebUtility.HtmlEncode(line)));
        return $"<div style=\"max-height:50vh;overflow-y:auto;text-align:start;overflow-wrap:anywhere\">{body}</div>";
    }

    public void Dispose()
    {
        _recent.Dispose();
        _latest.Dispose();
        _settingsCodes.Dispose();
    }
}
