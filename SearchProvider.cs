using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MediaClue;

[Flags]
internal enum ThemeRoles { None = 0, Opening = 1, Ending = 2, Both = Opening | Ending }

public sealed class SearchProvider(AiClient ai, ISearchManager searches, ILibraryManager library,
    IUserManager users, IHttpContextAccessor requests, ILogger<SearchProvider> logger) : IInternalSearchProvider
{
    private static readonly BaseItemKind[] Supported = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Audio];
    private static readonly string[] OpeningPhrases = ["片頭曲", "片头曲", "片頭歌", "片头歌", "opening theme", "opening song", "オープニング"];
    private static readonly string[] EndingPhrases = ["片尾曲", "片尾歌", "ending theme", "ending song", "エンディング"];
    private static readonly string[] ThemePhrases = ["主題曲", "主题曲", "theme song", "テーマソング"];
    private static readonly Regex ThemeAbbreviation = new(@"(?<![a-z0-9])(?:OP|ED)(?:[1-9][0-9]?)?(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrackNumber = new(@"^\s*(?:[0-9]{1,3}[.、)_:–-]\s+|\[[0-9]{1,3}\]\s*)", RegexOptions.CultureInvariant);
    private static readonly Regex LeadingThemeTitle = new(@"^(?:what\s+(?:is|are)\s+)?(?:the\s+)?(?:(?:opening|ending)\s+(?:theme|song)|op|ed)\s+(?:of|from|for)\s+(?<title>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TrailingSeason = new(@"(?:\s*(?:第[0-9一二三四五六七八九十]+[季期](?:前半|後半|后半|上半|下半)?|(?:season|cour|part)\s+[0-9]+)\s*)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RequestedSeason = new(@"第\s*(?<season>[0-9一二三四五六七八九十]+)\s*[季期]|(?<![0-9])(?<season>[0-9]+)\s*[季期]|\bseason\s*(?<season>[0-9]+)|\bS(?<season>[0-9]{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RequestedCour = new(@"(?<first>前半|上半)|(?<second>後半|后半|下半)|\b(?:cour|part)\s*(?<cour>[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly TimeSpan SearchIdle = TimeSpan.FromSeconds(5);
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
        var started = Stopwatch.GetTimestamp();
        if (Plugin.Instance?.Configuration is not { IsReady: true } config || query.UserId is not { } id || users.GetUserById(id) is not { } user ||
            GetClue(query.SearchTerm, config.AutoDetect) is not { } clue || searches.GetProviders()
                .FirstOrDefault(x => x is IInternalSearchProvider && x.Name == "Database") is not { } database)
            return [];
        var themes = IsThemeClue(clue);
        var kinds = EligibleKinds(query, themes);
        if (kinds.Length == 0) return [];
        var reference = AiClient.LogReference(id, clue);
        var http = requests.HttpContext;
        var request = LogValue(http?.TraceIdentifier);
        var client = LogValue(http?.User.FindFirst("Jellyfin-Client")?.Value);
        var version = LogValue(http?.User.FindFirst("Jellyfin-Version")?.Value);
        // Search-as-you-type sends every pause as a new clue. Track the latest clue per user and device so partial
        // clues are skipped and background searches nobody needs any more are stopped.
        var owner = id.ToString("N") + ":" + LogValue(http?.User.FindFirst("Jellyfin-DeviceId")?.Value);
        var series = themes ? GetSeriesHint(clue) : null;
        var parent = query.ParentId ?? Guid.Empty;
        LibraryLookup? lookup = config.UseLibraryTool ? new(parent, (kind, terms, token) =>
            FindLibraryAsync(database, id, parent, kind, terms, themes, token)) : null;
        Func<CancellationToken, Task<LibraryTrackHint[]>>? findHints = series is { } show
            ? token => FindTrackHintsAsync(database, id, show, lookup?.ParentId, token)
            : null;
        BaseItem? ReadVisible(Guid itemId) => library.GetItemById<BaseItem>(itemId, user);
        IReadOnlyList<BaseItem> ReadByProviderId(BaseItemKind kind, Dictionary<string, string> ids) =>
            library.GetItemList(new InternalItemsQuery(user)
            {
                ParentId = query.ParentId ?? Guid.Empty, Recursive = true, IncludeItemTypes = [kind],
                MediaTypes = query.MediaTypes ?? [], HasAnyProviderId = ids, Limit = 12, EnableTotalRecordCount = false
            }, allowExternalContent: false);
        IReadOnlyList<BaseItem> ReadTracks(Guid[] ids) => library.GetItemList(new InternalItemsQuery(user)
        {
            ParentId = parent, Recursive = true, IncludeItemTypes = [BaseItemKind.Audio], ItemIds = ids,
            MediaTypes = query.MediaTypes ?? [], EnableTotalRecordCount = false
        }, allowExternalContent: false);
        var observedAt = ai.NoteSearch(owner, clue);
        SearchAttempt? attempt = null;
        SearchAttempt Trace() => attempt ??= ai.BeginAttempt(owner, parent, observedAt, clue, started);
        void Note(string route, Candidate[] found, SearchResult[] hits) =>
            Trace().Match(route, found, hits.Select(x => x.ItemId), hits.Length != 0 || found.Length == 0 ||
                found.Any(c => kinds.Contains(KindOf(c)) && (query.MediaTypes is not { Length: > 0 } ||
                    query.MediaTypes.Any(t => t.ToString().Equals(c.Kind == "song" ? "Audio" : "Video", StringComparison.OrdinalIgnoreCase)))));
        async Task<SearchResult[]> RecallMatchesAsync(Candidate[] recalled)
        {
            var matches = await LookupAsync(database, query, recalled, kinds, ReadVisible, ReadByProviderId, ct);
            var hits = matches.Take(Math.Clamp(query.Limit ?? 12, 1, 30)).ToArray();
            if (hits.Length > 0)
            {
                Note("knowledge", recalled, hits);
                logger.LogInformation("Media Clue {Search} request {Request}: knowledge pass found {MatchCount} library matches.",
                    reference, request, hits.Length);
            }
            return hits;
        }

        try
        {
            if (SymbolKey(clue) is { } literal)
                return kinds.Contains(BaseItemKind.Audio) ? SymbolTracks(query, clue, literal, ct).Take(query.Limit ?? 12).ToArray() : [];
            if (await HasLibraryResultsAsync(database, query, id, clue, themes, ReadVisible, ct)) return [];
            var webReady = ai.HasOutcome(config, id, clue, findHints, lookup);
            var allowRecall = !themes && lookup is null && (!webReady || !ai.HasVerifiedOutcome(config, id, clue, lookup));
            var cachedRecall = allowRecall ? ai.CachedRecall(config, clue) : null;
            if (cachedRecall is { Length: > 0 } && ai.IsLatest(owner, observedAt))
            {
                Trace().Cache(cachedRecall);
                var hits = await RecallMatchesAsync(cachedRecall);
                if (hits.Length > 0) return hits;
            }

            var idleRemaining = SearchIdle - Stopwatch.GetElapsedTime(observedAt);
            if (!webReady && idleRemaining > TimeSpan.Zero) await Task.Delay(idleRemaining, ct);
            if (!ai.IsLatest(owner, observedAt))
            {
                logger.LogDebug("Media Clue {Search} request {Request}: newer search text replaced this clue.", reference, request);
                return [];
            }

            var trace = Trace();
            var aiStarted = Stopwatch.GetTimestamp();
            var limit = AiClient.WaitLimit(config);
            TimeSpan? Remaining()
            {
                if (limit is not { } total) return null;
                var left = total - Stopwatch.GetElapsedTime(aiStarted);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }

            logger.LogInformation("Media Clue {Search} request {Request}: {Client} {ClientVersion}, item types {ItemTypes}, media {Media}, limited to library {Scoped}.",
                reference, request, client, version, string.Join(",", kinds), string.Join(",", (query.MediaTypes ?? []).Select(t => t.ToString())), query.ParentId is { } parentId && parentId != Guid.Empty);
            var seasonRequest = themes ? ReadSeasonRequest(clue) : default;
            if (allowRecall && cachedRecall is null)
            {
                var recalled = await RecallAsync(config, clue, owner, Remaining(), reference, request, ct, trace);
                if (recalled.Length > 0)
                {
                    var hits = await RecallMatchesAsync(recalled);
                    if (hits.Length > 0) return hits;
                }
            }
            var limitCount = themes ? Math.Max(1, query.Limit ?? int.MaxValue) : Math.Clamp(query.Limit ?? 12, 1, 30);
            Candidate[] Prepare(Candidate[] rows, string pass)
            {
                if (!themes) return rows;
                var selected = KeepRequestedSeason(rows, seasonRequest);
                foreach (var row in rows.Except(selected))
                    logger.LogInformation("Media Clue {Search} request {Request}: {Pass} candidate {Position} excluded (season-or-cour).",
                        reference, request, pass, row.Position);
                return series is null ? selected : selected.Select(c => c with
                {
                    SeriesNames = [.. (c.SeriesNames ?? []), series]
                }).ToArray();
            }
            // Share only raw title lookups inside this category request. The final pass still checks
            // visibility, provider IDs, version, artist, season and ranking from the complete response.
            var early = new Dictionary<(BaseItemKind, string), Task<IReadOnlyList<SearchResult>>>();
            using var previewLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var previewToken = previewLifetime.Token;
            var slots = new SemaphoreSlim(4);
            async Task<IReadOnlyList<SearchResult>> FetchAsync(BaseItemKind kind, string alias)
            {
                await slots.WaitAsync(previewToken);
                try { return await SearchAliasAsync(database, query, kind, alias, previewToken); }
                finally { slots.Release(); }
            }
            void Preview(Candidate row)
            {
                if (previewToken.IsCancellationRequested || row.SelectedTrackId.HasValue || !kinds.Contains(KindOf(row)) ||
                    (themes && !KeepRequestedSeason([row], seasonRequest).Any())) return;
                lock (early)
                {
                    foreach (var name in row.Names)
                    {
                        var key = (KindOf(row), name);
                        if (early.Count >= 64 || early.ContainsKey(key)) continue;
                        var task = Task.Run(() => FetchAsync(key.Item1, name), previewToken);
                        early.Add(key, task);
                        _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
            async Task<SearchResult[]> MatchAsync(Candidate[] rows, string pass)
            {
                if (rows.Length == 0) return [];
                var matches = await LookupAsync(database, query, rows, kinds, ReadVisible, ReadByProviderId, ct, ReadTracks,
                    (position, reason) => logger.LogInformation("Media Clue {Search} request {Request}: {Pass} candidate {Position} excluded ({Reason}).",
                        reference, request, pass, position, reason), pass == "web" ? early : null);
                return matches.Take(limitCount).ToArray();
            }
            async Task<SearchResult[]> QuickAsync(Candidate[] rows)
            {
                var quick = Prepare(rows, "quick");
                var hits = await MatchAsync(quick, "quick");
                if (hits.Length > 0)
                {
                    Note("quick", quick, hits);
                    logger.LogInformation("Media Clue {Search} request {Request}: quick theme pass found {MatchCount} library matches.",
                        reference, request, hits.Length);
                }
                return hits;
            }
            if (findHints is not null && !webReady)
            {
                ai.Prefetch(config, id, clue, owner, reference, request, findHints, lookup, trace);
                var hits = await QuickAsync(await RecallThemesAsync(config, id, clue, owner, Remaining(), reference, request, findHints, lookup?.ParentId, ct, trace));
                if (hits.Length > 0) return hits;
            }
            // A later category may be the first one that can display songs. Reuse the existing quick
            // answer only after a web miss or failure, without starting a second AI request.
            Candidate[] Fallback() => findHints is null ? [] : ai.CachedThemes(config, id, lookup?.ParentId, clue);
            Candidate[] candidates;
            SearchResult[] results;
            long matchStart;
            try
            {
                candidates = Prepare(await ai.ResolveAsync(config, id, clue, owner, Remaining(), ct, reference, request, findHints, lookup, trace, Preview), "web");
                matchStart = Stopwatch.GetTimestamp();
                results = await MatchAsync(candidates, "web");
            }
            catch (MediaClueException) when (findHints is not null)
            {
                var hits = await QuickAsync(Fallback());
                if (hits.Length > 0) return hits;
                throw;
            }
            finally { previewLifetime.Cancel(); }
            if (results.Length == 0 && Fallback() is { Length: > 0 } cached)
            {
                var hits = await QuickAsync(cached);
                if (hits.Length > 0) return hits;
            }
            Note("web", candidates, results);
            logger.LogInformation("Media Clue {Search} request {Request}: {CandidateCount} accepted AI candidates, {MatchCount} library matches in {Milliseconds:F0} ms.",
                reference, request, candidates.Length, results.Length, Stopwatch.GetElapsedTime(matchStart).TotalMilliseconds);
            return results;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var reason = !ai.IsLatest(owner, observedAt) ? "replaced" :
                client.Equals("Jellyfin for Android TV", StringComparison.OrdinalIgnoreCase) &&
                Stopwatch.GetElapsedTime(started).TotalSeconds is >= 27 and <= 35 ? "timeout" : "canceled";
            attempt?.Stop(reason);
            logger.LogInformation("Media Clue {Search} request {Request}: search request canceled before returning results.", reference, request);
            return [];
        }
        catch (MediaClueException ex)
        {
            if (attempt?.Snapshot().ClientState != "limit") attempt?.Stop("failed", ex);
            logger.LogInformation("Media Clue {Search} request {Request}: could not return AI results. {Reason}", reference, request, ex.EnglishMessage);
            return [];
        }
        catch (Exception ex)
        {
            attempt?.Stop("failed");
            logger.LogWarning("Media Clue {Search} request {Request}: search failed ({Type}); using regular Jellyfin search.",
                reference, request, ex.GetType().Name);
            return [];
        }
    }

    private async Task<Candidate[]> RecallAsync(PluginConfiguration config, string clue, string owner, TimeSpan? wait,
        string reference, string request, CancellationToken ct, SearchAttempt trace)
    {
        try { return await ai.RecallAsync(config, clue, owner, wait, ct, reference, request, trace); }
        catch (MediaClueException ex)
        {
            logger.LogDebug("Media Clue {Search} request {Request}: knowledge pass unavailable; using web search. {Reason}", reference, request, ex.EnglishMessage);
            return [];
        }
    }

    private async Task<Candidate[]> RecallThemesAsync(PluginConfiguration config, Guid userId, string clue, string owner, TimeSpan? wait,
        string reference, string request, Func<CancellationToken, Task<LibraryTrackHint[]>> findHints, Guid? libraryScope, CancellationToken ct, SearchAttempt trace)
    {
        try { return await ai.RecallThemesAsync(config, userId, clue, owner, wait, ct, reference, request, findHints, libraryScope, trace); }
        catch (MediaClueException ex)
        {
            logger.LogDebug("Media Clue {Search} request {Request}: quick theme pass unavailable; waiting for web verification. {Reason}", reference, request, ex.EnglishMessage);
            return [];
        }
    }

    private static string LogValue(string? value) => string.IsNullOrWhiteSpace(value)
        ? "unknown"
        : new string(value.Where(c => !char.IsControl(c)).Take(80).ToArray());

    internal readonly record struct SeasonRequest(int? Season, int? Cour);

    // Reads a season or half named in a theme clue, such as 第二季, 2期, season 2, S2, 下半 or part 2.
    internal static SeasonRequest ReadSeasonRequest(string clue)
    {
        var text = clue.Normalize(NormalizationForm.FormKC);
        var season = RequestedSeason.Match(text) is { Success: true } seasonMatch ? SeasonNumber(seasonMatch.Groups["season"].Value) : null;
        var courMatch = RequestedCour.Match(text);
        int? cour = !courMatch.Success ? null
            : courMatch.Groups["first"].Success ? 1
            : courMatch.Groups["second"].Success ? 2
            : SeasonNumber(courMatch.Groups["cour"].Value);
        return new SeasonRequest(season, cour);
    }

    // When the clue names a season or half, drop songs verified for another one. Songs without that detail are
    // dropped only when others have it, so a source that does not split seasons does not hide every song.
    internal static Candidate[] KeepRequestedSeason(Candidate[] candidates, SeasonRequest request)
    {
        if (request.Season is { } season && candidates.Any(candidate => candidate.Season is not null))
            candidates = candidates.Where(candidate => candidate.Season == season).ToArray();
        if (request.Cour is { } cour && candidates.Any(candidate => candidate.Cour is not null))
            candidates = candidates.Where(candidate => candidate.Cour is null || candidate.Cour == cour).ToArray();
        return candidates;
    }

    private static int? SeasonNumber(string text)
    {
        if (int.TryParse(text, out var value)) return value > 0 ? value : null;
        const string digits = "一二三四五六七八九";
        var ten = text.IndexOf('十');
        if (ten < 0) return text.Length == 1 && digits.IndexOf(text[0]) is var single and >= 0 ? single + 1 : null;
        var tens = ten == 0 ? 1 : digits.IndexOf(text[0]) + 1;
        var ones = ten == text.Length - 1 ? 0 : digits.IndexOf(text[^1]) + 1;
        return ten <= 1 && tens > 0 && (ten == text.Length - 1 || ones > 0) ? tens * 10 + ones : null;
    }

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
        title = title.Trim(' ', ':', '：', '「', '」', '『', '』', '《', '》', '"');
        if (title.Length > 2 && title[^1] is '的' or 'の') title = title[..^1].TrimEnd();
        title = TrailingSeason.Replace(title, string.Empty).Trim();
        return title.Length is >= 2 and <= 100 ? title : null;
    }

    private async Task<LibraryHit[]> FindLibraryAsync(ISearchProvider database, Guid userId, Guid parentId,
        string kind, string[] terms, bool themes, CancellationToken ct)
    {
        // The server supplies the account and scope. A model can only suggest title fragments and a kind.
        if (users.GetUserById(userId) is not { } user) return [];
        BaseItemKind[] kinds = themes ? [BaseItemKind.Audio] : kind switch
        {
            "movie" => [BaseItemKind.Movie], "series" => [BaseItemKind.Series],
            "song" => [BaseItemKind.Audio], _ => Supported
        };
        var found = new List<LibraryHit>();
        var seen = new HashSet<Guid>();
        foreach (var term in terms)
        {
            ct.ThrowIfCancellationRequested();
            var request = new SearchProviderQuery
            {
                SearchTerm = term, UserId = userId, ParentId = parentId == Guid.Empty ? null : parentId,
                IncludeItemTypes = kinds, Limit = 8
            };
            var hits = kinds.Contains(BaseItemKind.Audio) && SymbolKey(term) is { } literal
                ? SymbolTracks(request, term, literal, ct) : await database.SearchAsync(request, ct);
            foreach (var hit in hits.Take(8))
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(hit.ItemId) || library.GetItemById<BaseItem>(hit.ItemId, user) is not { } item ||
                    string.IsNullOrWhiteSpace(item.Name)) continue;
                var category = item switch
                {
                    Audio => "song", MediaBrowser.Controller.Entities.TV.Series => "series",
                    MediaBrowser.Controller.Entities.Movies.Movie => "movie", _ => null
                };
                if (category is null || themes && category != "song") continue;
                var track = item as Audio;
                found.Add(new LibraryHit(category, Short(item.Name), Short(item.OriginalTitle), item.ProductionYear,
                    track?.Artists.Take(4).Select(Short).ToArray() ?? [], Short(track?.Album), item.Id));
                if (found.Count == LibraryHit.Limit) return found.ToArray();
            }
        }
        return found.ToArray();
    }

    private static string Short(string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty :
        value.Length <= 180 ? value : value[..(char.IsHighSurrogate(value[179]) ? 179 : 180)];

    private async Task<LibraryTrackHint[]> FindTrackHintsAsync(ISearchProvider database, Guid userId, string series, Guid? parent, CancellationToken ct)
    {
        if (users.GetUserById(userId) is not { } user) return [];
        try
        {
            var albums = await database.SearchAsync(new SearchProviderQuery
            {
                SearchTerm = series, UserId = userId, ParentId = parent == Guid.Empty ? null : parent, IncludeItemTypes = [BaseItemKind.MusicAlbum], Limit = 12
            }, ct);
            var hints = new List<LibraryTrackHint>();
            var seen = new HashSet<Guid>();
            foreach (var item in albums.TakeWhile(_ => hints.Count < 16))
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
                        .Take(4).Select(Short).ToArray(), Short(album.Name), audio.Id));
                    if (hints.Count == 16) break;
                }
            }
            // Single files outside a related album, such as downloads named after the work.
            var loose = await database.SearchAsync(new SearchProviderQuery
            {
                SearchTerm = series, UserId = userId, ParentId = parent == Guid.Empty ? null : parent, IncludeItemTypes = [BaseItemKind.Audio], Limit = 24
            }, ct);
            foreach (var item in loose)
            {
                if (hints.Count >= 24) break;
                ct.ThrowIfCancellationRequested();
                if (library.GetItemById<Audio>(item.ItemId, user) is not { } audio || string.IsNullOrWhiteSpace(audio.Name) ||
                    seen.Contains(audio.Id) || !NamedForSeries(audio, series)) continue;
                seen.Add(audio.Id);
                hints.Add(new LibraryTrackHint(Short(audio.Name), audio.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist))
                    .Take(4).Select(Short).ToArray(), Short(audio.Album ?? string.Empty), audio.Id));
            }
            return hints.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Media Clue library candidates unavailable ({Type}); using web evidence.", ex.GetType().Name);
            return [];
        }
    }

    private static BaseItemKind[] EligibleKinds(SearchProviderQuery query, bool themes) => Supported.Where(kind =>
        (!themes || (kind == BaseItemKind.Audio && (query.MediaTypes is not { Length: > 0 } ||
            query.MediaTypes.Any(type => string.Equals(type.ToString(), "Audio", StringComparison.OrdinalIgnoreCase))))) &&
        (query.IncludeItemTypes.Length > 0 ? query.IncludeItemTypes.Contains(kind) : !query.ExcludeItemTypes.Contains(kind))).ToArray();

    internal static string? GetClue(string? input, bool auto)
    {
        var query = input?.Trim();
        return auto && query is { Length: > 0 and <= 600 } ? query : null;
    }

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

    private static async Task<bool> HasLibraryResultsAsync(ISearchProvider database, SearchProviderQuery query, Guid userId,
        string clue, bool themes, Func<Guid, BaseItem?> readVisible, CancellationToken ct)
    {
        // Clients request media categories separately. Use the same library scope for the fast check in each category.
        var hits = await database.SearchAsync(new SearchProviderQuery
        {
            SearchTerm = clue, UserId = userId, ParentId = query.ParentId, IncludeItemTypes = Supported, Limit = 12
        }, ct);
        // A partial song title can belong to a theme request for the entire series.
        return hits.Any(hit => readVisible(hit.ItemId) is { } item &&
            (!themes || Same(clue, item.Name) || Same(clue, item.OriginalTitle)));
    }

    // An exact Name filter reaches the cleaned-name bucket even when text search has no tokens.
    // Filter on the actual title before applying any limit. Other symbol titles share this bucket.
    private IReadOnlyList<SearchResult> SymbolTracks(SearchProviderQuery query, string title, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (query.UserId is not { } id || users.GetUserById(id) is not { } user) return [];
        var tracks = library.GetItemList(new InternalItemsQuery(user)
        {
            Name = title, ParentId = query.ParentId ?? Guid.Empty, Recursive = true, IncludeItemTypes = [BaseItemKind.Audio],
            MediaTypes = query.MediaTypes ?? [], EnableTotalRecordCount = false
        }, allowExternalContent: false);
        var hits = new List<SearchResult>();
        foreach (var track in tracks)
        {
            ct.ThrowIfCancellationRequested();
            if (track is Audio && SymbolKey(track.Name) == key && library.GetItemById<Audio>(track.Id, user) is not null)
                hits.Add(new SearchResult(track.Id, 100f));
        }
        return hits;
    }

    private Task<IReadOnlyList<SearchResult>> SearchAliasAsync(ISearchProvider database, SearchProviderQuery query,
        BaseItemKind kind, string alias, CancellationToken ct)
    {
        if (kind == BaseItemKind.Audio && SymbolKey(alias) is { } literal)
            return Task.FromResult(SymbolTracks(query, alias, literal, ct));
        return database.SearchAsync(new SearchProviderQuery
        {
            SearchTerm = alias, UserId = query.UserId, ParentId = query.ParentId,
            IncludeItemTypes = [kind], MediaTypes = query.MediaTypes, Limit = 12
        }, ct);
    }

    private async Task<List<SearchResult>> LookupAsync(ISearchProvider database, SearchProviderQuery query,
        Candidate[] candidates, BaseItemKind[] kinds, Func<Guid, BaseItem?> readVisible,
        Func<BaseItemKind, Dictionary<string, string>, IReadOnlyList<BaseItem>> readByProviderId, CancellationToken ct,
        Func<Guid[], IReadOnlyList<BaseItem>>? readTracks = null, Action<int, string>? reject = null,
        Dictionary<(BaseItemKind, string), Task<IReadOnlyList<SearchResult>>>? early = null)
    {
        var eligible = candidates.Select((candidate, index) => (Candidate: candidate, Index: index, Kind: KindOf(candidate)))
            .Where(job => kinds.Contains(job.Kind))
            .Select(job => (job.Candidate, job.Index, job.Kind, ProviderIds: ReadProviderIds(job.Candidate)))
            .ToArray();
        // Recheck the actual recordings against current access and scope in one query. A temporary index
        // cannot override a changed title, a conflicting recording ID or an explicit cover performer.
        var selectedIds = eligible.Where(job => job.Kind == BaseItemKind.Audio).Select(job => job.Candidate.SelectedTrackId)
            .OfType<Guid>().Distinct().ToArray();
        var selected = new Dictionary<int, Audio>();
        var reasons = new Dictionary<int, string>();
        if (selectedIds.Length > 0 && readTracks is not null)
        {
            ct.ThrowIfCancellationRequested();
            var visibleIds = readTracks(selectedIds).Select(item => item.Id).ToHashSet();
            foreach (var job in eligible)
            {
                if (job.Candidate.SelectedTrackId is not { } id || job.Kind != BaseItemKind.Audio) continue;
                if (!visibleIds.Contains(id) || readVisible(id) is not Audio audio) reasons[job.Index] = "outside-visible-scope";
                else if (ConflictingProviderId(audio, job.ProviderIds)) reasons[job.Index] = "recording-id-conflict";
                else if (!Matches(job.Candidate, audio)) reasons[job.Index] = "title-or-performer-conflict";
                else selected.Add(job.Index, audio);
            }
        }
        var jobs = eligible.Where(job => !selected.ContainsKey(job.Index)).SelectMany(job => job.Candidate.Names.Select(alias =>
            (job.Candidate, job.Index, job.Kind, job.ProviderIds, Alias: alias))).ToArray();
        var found = new BaseItem[jobs.Length][];
        var hasRows = new bool[jobs.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, jobs.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (j, token) =>
            {
                var job = jobs[j];
                IReadOnlyList<SearchResult>? hits = null;
                if (early is not null && early.TryGetValue((job.Kind, job.Alias), out var task))
                {
                    try { hits = await task.WaitAsync(token); }
                    catch (Exception) when (!token.IsCancellationRequested) { /* Retry a failed preview once below. */ }
                }
                hits ??= await SearchAliasAsync(database, query, job.Kind, job.Alias, token);
                hasRows[j] = hits.Any();
                found[j] = hits.Select(hit => readVisible(hit.ItemId)).OfType<BaseItem>()
                    .Where(item => !ConflictingProviderId(item, job.ProviderIds) && Matches(job.Candidate, item)).ToArray();
            });
        var results = new List<SearchResult>();
        var ids = new HashSet<Guid>();
        var matched = new HashSet<int>();
        void Add(BaseItem item, Candidate candidate, int rank, float identityBoost)
        {
            matched.Add(rank);
            if (!ids.Add(item.Id)) return;
            var score = Math.Max(75f, 98f - rank) + identityBoost;
            var preferredVersion = item is Audio audio ? Same(candidate.Album, audio.Album) : MatchesEditionYear(candidate, item);
            if (preferredVersion) score += 1f;
            results.Add(new SearchResult(item.Id, Math.Min(100f, score)));
        }
        foreach (var (index, track) in selected) Add(track, candidates[index], index, 2f);
        foreach (var job in eligible.Where(job => job.ProviderIds.Count > 0))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in readByProviderId(job.Kind, job.ProviderIds))
            {
                if (readVisible(item.Id) is { } visible && !ConflictingProviderId(visible, job.ProviderIds))
                    Add(visible, job.Candidate, job.Index, 2f);
            }
        }
        for (var j = 0; j < jobs.Length; j++)
        {
            if (hasRows[j]) reasons.TryAdd(jobs[j].Index, "metadata-conflict");
            foreach (var item in found[j]) Add(item, jobs[j].Candidate, jobs[j].Index, 0f);
        }
        foreach (var job in eligible)
            if (job.Candidate.Position is { } position && !matched.Contains(job.Index))
                reject?.Invoke(position, reasons.GetValueOrDefault(job.Index, "no-visible-title-or-id"));
        return results.OrderByDescending(result => result.Score).ToList();
    }

    internal static Dictionary<string, string> ReadProviderIds(Candidate candidate)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in candidate.IdentityUrls ?? [])
        {
            if (url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo.Length != 0 || !uri.IsDefaultPort) continue;
            var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (path.Length < 2) continue;
            var value = path[1];
            switch (uri.IdnHost)
            {
                case "imdb.com" or "www.imdb.com" when candidate.Kind is "movie" or "series" && path[0] == "title":
                    if (value.Length is >= 9 and <= 14 && value.StartsWith("tt", StringComparison.Ordinal) && value[2..].All(char.IsAsciiDigit))
                        ids.TryAdd(MetadataProvider.Imdb.ToString(), value);
                    break;
                case "themoviedb.org" or "www.themoviedb.org" when
                    (candidate.Kind == "movie" && path[0] == "movie") || (candidate.Kind == "series" && path[0] == "tv"):
                    var tmdb = value.Split('-', 2)[0];
                    if (tmdb.All(char.IsAsciiDigit) && int.TryParse(tmdb, out var number) && number > 0)
                        ids.TryAdd(MetadataProvider.Tmdb.ToString(), tmdb);
                    break;
                case "musicbrainz.org" or "www.musicbrainz.org" when candidate.Kind == "song" && path[0] == "recording":
                    if (Guid.TryParseExact(value, "D", out var recording) && recording != Guid.Empty)
                        ids.TryAdd(MetadataProvider.MusicBrainzRecording.ToString(), recording.ToString("D"));
                    break;
            }
        }
        return ids;
    }

    private static bool ConflictingProviderId(BaseItem item, Dictionary<string, string> ids) =>
        ids.Any(pair => item.ProviderIds.TryGetValue(pair.Key, out var local) && !string.IsNullOrWhiteSpace(local) &&
            !string.Equals(local, pair.Value, StringComparison.OrdinalIgnoreCase));

    private static BaseItemKind KindOf(Candidate candidate) => candidate.Kind switch
    {
        "song" => BaseItemKind.Audio,
        "series" => BaseItemKind.Series,
        _ => BaseItemKind.Movie
    };

    internal static bool MatchesEditionYear(Candidate candidate, BaseItem item) =>
        candidate.Year is { } year && (item.ProductionYear == year || item.PremiereDate?.Year == year);

    internal static bool Matches(Candidate candidate, BaseItem item)
    {
        if (item is not Audio audio)
            return candidate.Names.Any(alias => Same(alias, item.Name) || Same(alias, item.OriginalTitle));

        if (!candidate.Names.Any(alias => SameTrackTitle(alias, audio.Name) || SameTrackTitle(alias, audio.OriginalTitle))) return false;
        var artists = audio.Artists.Where(artist => !string.IsNullOrWhiteSpace(artist)).ToArray();
        if (artists.Length > 0) return candidate.PerformerNames.Any(name => artists.Any(artist => SameCredit(name, artist)));
        if (candidate.SelectedTrackId == audio.Id && audio.Id != Guid.Empty) return true;
        if (candidate.PerformerNames.Any(name => audio.AlbumArtists.Any(artist => SameCredit(name, artist)))) return true;
        // Album-wide credits can describe a different track. For untagged tracks, use the verified work or album.
        if (Same(candidate.Album, audio.Album)) return true;
        return candidate.SeriesNames?.Any(series => WithinSeries(audio.Album, series) || NamedForSeries(audio, series)) == true;
    }

    // A loose recording can carry the work in its own name or in a nearby folder.
    private static bool NamedForSeries(Audio audio, string series) => WithinSeries(audio.Name, series) ||
        (audio.Path?.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).SkipLast(1).TakeLast(3) ?? []).Any(folder => WithinSeries(folder, series));

    private static bool SameCredit(string name, string? local)
    {
        if (string.IsNullOrWhiteSpace(local)) return false;
        if (Same(name, local)) return true;
        var separator = local.IndexOf(" · ", StringComparison.Ordinal);
        return separator > 0 && Same(name, local[..separator]);
    }

    internal static bool WithinSeries(string? local, string series)
    {
        if (Same(local, series)) return true;
        if (string.IsNullOrWhiteSpace(local) || string.IsNullOrWhiteSpace(series) || series.Trim().Length < 2) return false;
        var title = series.Normalize(NormalizationForm.FormKC).Trim();
        var label = local.Normalize(NormalizationForm.FormKC).Trim();
        if (label.Length <= title.Length || !label.StartsWith(title, StringComparison.OrdinalIgnoreCase)) return false;
        // A two-letter abbreviation can introduce a localized title (AB星空), but AB is not a prefix of Able.
        var next = label[title.Length];
        return !char.IsLetterOrDigit(next) || IsEastAsian(next) || IsEastAsian(title[^1]);
    }

    private static bool IsEastAsian(char c) => c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uac00' and <= '\ud7af';

    // Jellyfin's ordinary search discards punctuation. Never compare two empty alphanumeric keys.
    internal static string? SymbolKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var value = TrackNumber.Replace(name.Normalize(NormalizationForm.FormKC), string.Empty);
        if (value.EnumerateRunes().Any(Rune.IsLetterOrDigit) ||
            !value.EnumerateRunes().Any(r => Rune.IsSymbol(r) || Rune.IsPunctuation(r))) return null;
        return string.Concat(value.Where(ch => !char.IsWhiteSpace(ch) && ch is not ('\ufe0e' or '\ufe0f')));
    }

    internal static bool SameTrackTitle(string title, string? local)
    {
        if (string.IsNullOrWhiteSpace(local)) return false;
        var symbols = SymbolKey(title);
        var other = SymbolKey(local);
        if (symbols is not null || other is not null) return symbols is not null && symbols == other;
        return Same(title, local) || Same(title, TrackNumber.Replace(local.Normalize(NormalizationForm.FormKC), string.Empty));
    }

    private static bool Same(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        static string Canonical(string text) => string.Concat(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
        var a = Canonical(left);
        return a.Length > 0 && a == Canonical(right);
    }
}
