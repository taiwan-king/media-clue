using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MediaClue;

[Flags]
internal enum ThemeRoles { None = 0, Opening = 1, Ending = 2, Both = Opening | Ending }

public sealed class SearchProvider(AiClient ai, ISearchManager searches, ILibraryManager library,
    IUserManager users, IHttpContextAccessor requests, ILogger<SearchProvider> logger) : IInternalSearchProvider
{
    private static readonly BaseItemKind[] Supported = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Audio];
    private static readonly string[] CluePhrases = ["哪部", "哪首", "哪一部", "哪一首", "哪齣", "有一部", "有首", "有一首", "劇情是", "歌詞有", "有部電影", "有一齣", "what movie", "what song", "which movie", "which song", "film where", "movie where", "song that", "的片頭曲", "的片尾曲", "的主題曲", "的插曲", "的片头曲", "的主题曲", "剧情是", "歌词有", "opening theme for", "opening theme of", "ending theme for", "ending theme of", "theme song for", "theme song from"];
    private static readonly string[] OpeningPhrases = ["片頭曲", "片头曲", "片頭歌", "片头歌", "opening theme", "opening song", "オープニング"];
    private static readonly string[] EndingPhrases = ["片尾曲", "片尾歌", "ending theme", "ending song", "エンディング"];
    private static readonly string[] ThemePhrases = ["主題曲", "主题曲", "theme song", "テーマソング"];
    private static readonly Regex ThemeAbbreviation = new(@"(?<![a-z0-9])(?:OP|ED)(?:[1-9][0-9]?)?(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrackNumber = new(@"^\s*(?:[0-9]{1,3}[.、)_:–-]\s+|\[[0-9]{1,3}\]\s*)", RegexOptions.CultureInvariant);
    private static readonly Regex LeadingThemeTitle = new(@"^(?:what\s+(?:is|are)\s+)?(?:the\s+)?(?:(?:opening|ending)\s+(?:theme|song)|op|ed)\s+(?:of|from|for)\s+(?<title>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrailingSeason = new(@"(?:\s*(?:第[0-9一二三四五六七八九十]+[季期](?:前半|後半|后半|上半|下半)?|(?:season|cour|part)\s+[0-9]+)\s*)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public string Name => "Media Clue";
    public int Priority => 50;
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    public bool CanSearch(SearchProviderQuery query)
    {
        if (Plugin.Instance?.Configuration is not { IsReady: true } config || query.UserId is not { } id ||
            id == Guid.Empty || GetClue(query.SearchTerm, config.AutoDetect) is not { } clue) return false;
        if (EligibleKinds(query, IsThemeClue(clue)).Length > 0) return true;
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Media Clue {Search} request {Request}: search scope excludes the eligible item types.",
                AiClient.LogReference(id, clue), LogValue(requests.HttpContext?.TraceIdentifier));
        return false;
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken ct)
    {
        if (Plugin.Instance?.Configuration is not { IsReady: true } config || query.UserId is not { } id || users.GetUserById(id) is not { } user ||
            GetClue(query.SearchTerm, config.AutoDetect) is not { } clue || searches.GetProviders()
                .FirstOrDefault(x => x is IInternalSearchProvider && x.Name == "Database") is not { } database)
            return [];
        var explicitSearch = HasAiPrefix(query.SearchTerm?.TrimStart() ?? string.Empty);
        var themes = IsThemeClue(clue);
        var kinds = EligibleKinds(query, themes);
        if (kinds.Length == 0) return [];
        var reference = AiClient.LogReference(id, clue);
        var http = requests.HttpContext;
        var request = LogValue(http?.TraceIdentifier);
        var client = LogValue(http?.User.FindFirst("Jellyfin-Client")?.Value);
        var version = LogValue(http?.User.FindFirst("Jellyfin-Version")?.Value);
        var series = themes ? GetSeriesHint(clue) : null;
        Func<CancellationToken, Task<LibraryTrackHint[]>>? findHints = series is { } show
            ? token => FindTrackHintsAsync(database, id, show, token)
            : null;
        BaseItem? ReadVisible(Guid itemId) => library.GetItemById<BaseItem>(itemId, user);
        try
        {
            await Task.Delay(220, ct);
            if (!explicitSearch && await HasExactTitleAsync(database, id, clue, ReadVisible, ct))
            {
                logger.LogDebug("Media Clue {Search} request {Request}: exact library title took priority.", reference, request);
                return [];
            }
            logger.LogInformation("Media Clue {Search} request {Request}: {Client} {ClientVersion}, item types {ItemTypes}, limited to library {Scoped}.",
                reference, request, client, version, string.Join(",", kinds), query.ParentId is { } parentId && parentId != Guid.Empty);
            var candidates = await ai.ResolveAsync(config, id, clue, ct, reference, request, findHints);
            if (series is not null) candidates = candidates.Select(candidate => candidate with
            {
                SeriesNames = [.. (candidate.SeriesNames ?? []), series]
            }).ToArray();
            var matchStart = Stopwatch.GetTimestamp();
            var matches = await LookupAsync(database, query, candidates, kinds, ReadVisible, ct);
            var limit = themes ? Math.Max(1, query.Limit ?? int.MaxValue) : Math.Clamp(query.Limit ?? 12, 1, 30);
            var results = matches.Take(limit).ToArray();
            logger.LogInformation("Media Clue {Search} request {Request}: {CandidateCount} accepted AI candidates, {MatchCount} library matches in {Milliseconds:F0} ms.",
                reference, request, candidates.Length, results.Length, Stopwatch.GetElapsedTime(matchStart).TotalMilliseconds);
            return results;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation("Media Clue {Search} request {Request}: search request canceled before returning results.", reference, request);
            return [];
        }
        catch (MediaClueException ex)
        {
            logger.LogInformation("Media Clue {Search} request {Request}: could not return AI results. {Reason}", reference, request, ex.EnglishMessage);
            return [];
        }
        catch (Exception ex)
        {
            logger.LogWarning("Media Clue {Search} request {Request}: search failed ({Type}); using regular Jellyfin search.",
                reference, request, ex.GetType().Name);
            return [];
        }
    }

    private static string LogValue(string? value) => string.IsNullOrWhiteSpace(value)
        ? "unknown"
        : new string(value.Where(c => !char.IsControl(c)).Take(80).ToArray());

    internal static string? GetSeriesHint(string clue)
    {
        var text = clue.Normalize(NormalizationForm.FormKC).Trim().TrimEnd('?');
        var leading = LeadingThemeTitle.Match(text);
        var end = text.Length;
        if (!leading.Success)
        {
            foreach (Match abbreviation in ThemeAbbreviation.Matches(text))
                if (abbreviation.Index > 0) end = Math.Min(end, abbreviation.Index);
            foreach (var phrase in OpeningPhrases.Concat(EndingPhrases).Concat(ThemePhrases))
            {
                var index = text.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
                if (index > 0) end = Math.Min(end, index);
            }
            if (end == text.Length) return null;
        }
        var title = leading.Success ? leading.Groups["title"].Value : text[..end];
        title = title.Trim(' ', ':', '：', '「', '」', '『', '』', '《', '》', '"', '的', 'の');
        title = TrailingSeason.Replace(title, string.Empty).Trim();
        return title.Length is >= 2 and <= 100 ? title : null;
    }

    private async Task<LibraryTrackHint[]> FindTrackHintsAsync(ISearchProvider database, Guid userId, string series, CancellationToken ct)
    {
        if (users.GetUserById(userId) is not { } user) return [];
        try
        {
            var albums = await database.SearchAsync(new SearchProviderQuery
            {
                SearchTerm = series, UserId = userId, IncludeItemTypes = [BaseItemKind.MusicAlbum], Limit = 12
            }, ct);
            var hints = new List<LibraryTrackHint>();
            var seen = new HashSet<Guid>();
            foreach (var item in albums)
            {
                ct.ThrowIfCancellationRequested();
                if (library.GetItemById<BaseItem>(item.ItemId, user) is not { } album || !WithinSeries(album.Name, series)) continue;
                var tracks = library.GetItemList(new InternalItemsQuery(user)
                {
                    ParentId = album.Id, Recursive = true, IncludeItemTypes = [BaseItemKind.Audio],
                    Limit = 16, EnableTotalRecordCount = false
                }, allowExternalContent: false);
                foreach (var track in tracks)
                {
                    ct.ThrowIfCancellationRequested();
                    if (library.GetItemById<Audio>(track.Id, user) is not { } audio ||
                        string.IsNullOrWhiteSpace(audio.Name) || !seen.Add(audio.Id)) continue;
                    hints.Add(new LibraryTrackHint(Short(audio.Name), audio.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist))
                        .Take(4).Select(Short).ToArray(), Short(album.Name)));
                    if (hints.Count == 16) return hints.ToArray();
                }
            }
            return hints.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Media Clue library candidates unavailable ({Type}); using web evidence.", ex.GetType().Name);
            return [];
        }

        static string Short(string value) => value[..Math.Min(value.Length, 180)];
    }

    private static BaseItemKind[] EligibleKinds(SearchProviderQuery query, bool themes) => Supported.Where(kind =>
        (!themes || kind == BaseItemKind.Audio) &&
        (query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes.Contains(kind) : !query.ExcludeItemTypes.Contains(kind))).ToArray();

    internal static string? GetClue(string? input, bool auto)
    {
        var query = input?.Trim();
        if (string.IsNullOrEmpty(query) || query.Length > 600) return null;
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
        var roles = ReadThemeCredits(text, LeadingThemeTitle.IsMatch(text) || text.StartsWith("OP ", StringComparison.Ordinal) ||
            text.StartsWith("ED ", StringComparison.Ordinal));
        return roles != ThemeRoles.None ? roles : ContainsAny(text, ThemePhrases) ? ThemeRoles.Both : ThemeRoles.None;
    }

    internal static ThemeRoles ReadThemeCredits(string text, bool includeLeadingAbbreviation = true)
    {
        var roles = ThemeRoles.None;
        if (ContainsAny(text, OpeningPhrases)) roles |= ThemeRoles.Opening;
        if (ContainsAny(text, EndingPhrases)) roles |= ThemeRoles.Ending;
        foreach (Match abbreviation in ThemeAbbreviation.Matches(text))
            if (abbreviation.Index > 0 || includeLeadingAbbreviation)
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
                    if (readVisible(hit.ItemId) is not { } item || !Matches(candidate, item)) continue;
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
        if (artists.Length > 0) return candidate.PerformerNames.Any(name => artists.Any(artist => SameCredit(name, artist)));
        if (candidate.PerformerNames.Any(name => audio.AlbumArtists.Any(artist => SameCredit(name, artist)))) return true;
        // Album-wide credits can describe a different track. For untagged tracks, use the verified work or album.
        if (Same(candidate.Album, audio.Album)) return true;
        var folders = audio.Path?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).SkipLast(1).TakeLast(3) ?? [];
        return candidate.SeriesNames?.Any(series => WithinSeries(audio.Album, series) || folders.Any(folder => WithinSeries(folder, series))) == true;
    }

    private static bool SameCredit(string name, string? local)
    {
        if (string.IsNullOrWhiteSpace(local)) return false;
        if (Same(name, local)) return true;
        var separator = local.IndexOf(" · ", StringComparison.Ordinal);
        return separator > 0 && Same(name, local[..separator]);
    }

    private static bool WithinSeries(string? local, string series)
    {
        if (Same(local, series)) return true;
        if (string.IsNullOrWhiteSpace(local) || string.IsNullOrWhiteSpace(series) || series.Trim().Length < 3) return false;
        var title = series.Normalize(NormalizationForm.FormKC).Trim();
        var label = local.Normalize(NormalizationForm.FormKC).Trim();
        if (label.Length <= title.Length || !label.StartsWith(title, StringComparison.OrdinalIgnoreCase)) return false;
        return !char.IsLetterOrDigit(label[title.Length]) || title[^1] > 127 && label[title.Length] > 127;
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
