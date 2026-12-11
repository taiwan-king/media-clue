using System.Text;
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

public sealed class SearchProvider(AiClient ai, ISearchManager searches, ILibraryManager library,
    IUserManager users, DeviceMessages messages, ILogger<SearchProvider> logger) : IInternalSearchProvider
{
    private static readonly BaseItemKind[] Supported = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Audio];
    private static readonly string[] CluePhrases = ["哪部", "哪首", "哪一部", "哪一首", "哪齣", "有一部", "有首", "有一首", "劇情是", "歌詞有", "有部電影", "有一齣", "what movie", "what song", "which movie", "which song", "film where", "movie where", "song that", "的片頭曲", "的片尾曲", "的主題曲", "的插曲", "的片头曲", "的主题曲", "剧情是", "歌词有", "opening theme for", "opening theme of", "ending theme for", "ending theme of", "theme song for", "theme song from"];
    public string Name => "Media Clue";
    public int Priority => 50;
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    public bool CanSearch(SearchProviderQuery query) => Plugin.Instance?.Configuration is { IsReady: true } config &&
        query.UserId is { } id && id != Guid.Empty && EligibleKinds(query).Length > 0 && GetClue(query.SearchTerm, config.AutoDetect) is not null;

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        if (Plugin.Instance?.Configuration is not { IsReady: true } config || query.UserId is not { } id || users.GetUserById(id) is not { } user ||
            GetClue(query.SearchTerm, config.AutoDetect) is not { } clue || searches.GetProviders()
                .FirstOrDefault(x => x is IInternalSearchProvider && x.Name == "Database") is not { } database)
            return [];
        try
        {
            await Task.Delay(220, ct);
            BaseItem? ReadVisible(Guid itemId) => library.GetItemById<BaseItem>(itemId, user);
            var explicitSearch = HasAiPrefix(query.SearchTerm?.TrimStart() ?? string.Empty);
            if (!explicitSearch && await HasExactTitleAsync(database, id, clue, ReadVisible, ct)) return [];
            var candidates = await ai.ResolveAsync(config, id, clue, ct);
            var kinds = EligibleKinds(query);
            var matches = await LookupAsync(database, query, candidates, kinds, ReadVisible, ct);
            if (candidates.Length > 0 && (matches.Count == 0 || candidates.Length > 1) &&
                config.ShowDeviceMessages && messages.CanNotify(id))
            {
                // Clients request media types separately. Check each candidate against the entire
                // library available to the same user before labeling it as unmatched.
                var globalQuery = new SearchProviderQuery { SearchTerm = clue, UserId = id };
                var missing = new List<Candidate>();
                foreach (var candidate in candidates)
                {
                    if ((await LookupAsync(database, globalQuery, [candidate], Supported, ReadVisible, ct)).Count == 0)
                        missing.Add(candidate);
                }
                if (missing.Count > 0)
                    await messages.NotifyAsync(id, clue, missing, explicitSearch, ct);
            }
            return matches.Take(Math.Clamp(query.Limit ?? 12, 1, 30)).ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
        catch (MediaClueException ex)
        {
            logger.LogDebug("Media Clue skipped web search results: {Reason}", ex.Message);
            return [];
        }
        catch (Exception ex)
        {
            logger.LogWarning("Media Clue search failed ({Type}); using regular Jellyfin search.", ex.GetType().Name);
            return [];
        }
    }

    private static BaseItemKind[] EligibleKinds(SearchProviderQuery query) => Supported.Where(kind =>
        query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes.Contains(kind) : !query.ExcludeItemTypes.Contains(kind)).ToArray();

    internal static string? GetClue(string? input, bool auto)
    {
        var query = input?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 600) return null;
        if (HasAiPrefix(query))
        {
            var clue = query[3..].Trim();
            return clue.Length >= 3 ? clue : null;
        }
        return auto && (HasThemeSuffix(query) || query.Length >= 8 && (query.EndsWith('?') || query.EndsWith('？') ||
            CluePhrases.Any(text => query.Contains(text, StringComparison.OrdinalIgnoreCase)))) ? query : null;
    }

    private static bool HasAiPrefix(string query) => query.StartsWith("AI ", StringComparison.OrdinalIgnoreCase) ||
        query.StartsWith("AI:", StringComparison.OrdinalIgnoreCase) || query.StartsWith("AI：", StringComparison.OrdinalIgnoreCase);

    private static bool HasThemeSuffix(string query)
    {
        var titleAndSuffix = query.TrimEnd('?', '？').TrimEnd();
        if (titleAndSuffix.Length < 4 || char.IsAsciiLetterOrDigit(titleAndSuffix[^3])) return false;
        var suffix = titleAndSuffix.AsSpan(^2);
        return suffix.Equals("OP", StringComparison.OrdinalIgnoreCase) || suffix.Equals("ED", StringComparison.OrdinalIgnoreCase);
    }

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
        Candidate[] candidates, BaseItemKind[] kinds, Func<Guid, BaseItem?> readVisible, CancellationToken ct)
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
                    if (ids.Contains(hit.ItemId) || readVisible(hit.ItemId) is not { } item || !Matches(candidate, item)) continue;
                    ids.Add(hit.ItemId);
                    var score = 98f - i * 5f;
                    if (item is Audio audio && Same(candidate.Album, audio.Album)) score += 1f;
                    results.Add(new SearchResult(hit.ItemId, score));
                }
            }
        }
        return results;
    }

    internal static bool Matches(Candidate candidate, BaseItem item)
    {
        if (!candidate.Names.Any(alias => Same(alias, item.Name) || Same(alias, item.OriginalTitle))) return false;
        if (item is not Audio audio)
            return candidate.Year is null || item.ProductionYear is null || item.ProductionYear == candidate.Year;
        // The same recording can appear on a single, soundtrack, and compilation.
        var artists = audio.Artists.Any(artist => !string.IsNullOrWhiteSpace(artist)) ? audio.Artists : audio.AlbumArtists;
        return candidate.PerformerNames.Any(name => artists.Any(artist => Same(name, artist)));
    }

    private static bool Same(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        static string Canonical(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
        var a = Canonical(left);
        return a.Length > 0 && a == Canonical(right);
    }
}

public sealed class DeviceMessages(IHttpContextAccessor context, ISessionManager sessions, ILogger<DeviceMessages> logger) : IDisposable
{
    private readonly MemoryCache _recent = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly object _gate = new();

    internal bool CanNotify(Guid userId) => FindSession(userId) is not null;

    internal async Task NotifyAsync(Guid userId, string clue, IReadOnlyList<Candidate> missing, bool explicitSearch, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || FindSession(userId) is not { } sessionId) return;
        var key = (sessionId, clue);
        lock (_gate)
        {
            if (_recent.TryGetValue(key, out _)) return;
            _recent.Set(key, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30) });
        }
        var names = DescribeCandidates(missing);
        var locale = context.HttpContext?.Request.GetTypedHeaders().AcceptLanguage
            .OrderByDescending(language => language.Quality ?? 1)
            .FirstOrDefault()?.Value.ToString();
        var chinese = locale is not null && (locale.Equals("zh", StringComparison.OrdinalIgnoreCase) || locale.StartsWith("zh-", StringComparison.OrdinalIgnoreCase));
        var simplified = locale is not null && (locale.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
            locale.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) || locale.Equals("zh-SG", StringComparison.OrdinalIgnoreCase));
        try
        {
            await sessions.SendMessageCommand(sessionId, sessionId, new MessageCommand
            {
                Header = simplified ? "媒体线索" : chinese ? "媒體線索" : "Media Clue",
                Text = simplified ? $"媒体库未匹配到这些网页搜索候选。{names}" : chinese
                    ? $"館藏未配對到這些網搜候選。{names}" : $"No library matches for these web search candidates. {names}",
                TimeoutMs = explicitSearch ? null : 9000
            }, ct);
        }
        catch (Exception ex) { logger.LogDebug("Could not display Media Clue message ({Type}).", ex.GetType().Name); }
    }

    internal static string DescribeCandidates(IReadOnlyList<Candidate> candidates)
    {
        static string PlainText(string text, int limit) => new string(text.Where(c => !char.IsControl(c)).Take(limit).ToArray())
            .Trim().Replace('<', '‹').Replace('>', '›');
        return string.Join(" / ", candidates.Select(candidate =>
        {
            var title = PlainText(candidate.Title, 64);
            var artist = candidate.Kind == "song" ? candidate.PerformerNames.FirstOrDefault() : null;
            return artist is null ? $"「{title}」" : $"「{title}」 — {PlainText(artist, 48)}";
        }).Distinct(StringComparer.OrdinalIgnoreCase).Take(3));
    }

    private string? FindSession(Guid userId)
    {
        var principal = context.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true || !Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var authenticatedId) ||
            authenticatedId != userId || userId == Guid.Empty || string.Equals(principal.FindFirst("Jellyfin-IsApiKey")?.Value, "true", StringComparison.OrdinalIgnoreCase)) return null;
        var device = principal.FindFirst("Jellyfin-DeviceId")?.Value;
        var client = principal.FindFirst("Jellyfin-Client")?.Value;
        if (string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(client)) return null;
        var matches = sessions.Sessions.Where(session => session.UserId == userId && session.DeviceId == device && session.Client == client &&
            session.SupportedCommands.Contains(GeneralCommandType.DisplayMessage) && session.SessionControllers.Any(controller => controller.IsSessionActive)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Id : null;
    }

    public void Dispose() => _recent.Dispose();
}
