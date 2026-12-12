using System.Text;
using System.Text.Json;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaClue;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

static void Check(bool condition, string scenario)
{
    if (!condition) throw new InvalidOperationException(scenario);
}

static JsonDocument Response(string status, string text) => JsonDocument.Parse(JsonSerializer.Serialize(new
{
    output = new object[]
    {
        new { type = "web_search_call", status },
        new { type = "message", content = new[] { new { type = "output_text", text } } }
    }
}));

static JsonElement LibraryCall(string arguments, string? callId = "call_standard", string name = "search_library", int count = 1) =>
    JsonSerializer.SerializeToElement(new
    {
        output = Enumerable.Repeat(new { type = "function_call", name, id = "call_relay", call_id = callId, arguments }, count)
    });
const string libraryArgs = """{"kind":"series","terms":["果實","果實","Fruit Master"]}""";
Check(AiClient.ReadLibraryCall(LibraryCall(libraryArgs)) is { CallId: "call_standard", Kind: "series" } lookupCall &&
    lookupCall.Terms.SequenceEqual(new[] { "果實", "Fruit Master" }), "Prefer the real call_id and deduplicate terms.");
Check(AiClient.ReadLibraryCall(LibraryCall(libraryArgs, null))?.CallId == "call_relay", "Support relays that return only id.");
Check(AiClient.ReadLibraryCall(LibraryCall(libraryArgs, name: "other")) is null &&
    AiClient.ReadLibraryCall(LibraryCall(libraryArgs, count: 2)) is null, "Reject unknown and repeated calls.");
foreach (var invalid in new[]
{
    "{", "null", """{"kind":"other","terms":["movie"]}""", """{"kind":"movie","terms":["**"]}""",
    """{"kind":"movie","terms":["title"],"userId":"other"}""", """{"kind":"song","terms":[]}""",
    """{"kind":"any","terms":["aa","bb","cc","dd","ee","ff","gg"]}"""
}) Check(AiClient.ReadLibraryCall(LibraryCall(invalid)) is null, "Reject malformed or unbounded library requests.");
using var localResponse = Response("completed", """
    {"candidates":[{"kind":"series","title":"Foreign fruit show","libraryIndex":0,"year":2025}]}
    """);
var localChoice = AiClient.ParseResponse(localResponse.RootElement).Single();
LibraryHit[] localRows = [new("series", "果實大師", "", 2024, [], "")];
Check(AiClient.WithLibraryTitle(localChoice, localRows).Names.Contains("果實大師"), "Retain a confirmed localized title despite a year difference.");
Check(!AiClient.WithLibraryTitle(localChoice with { Kind = "movie" }, localRows).Names.Contains("果實大師") &&
    !AiClient.WithLibraryTitle(localChoice with { LibraryIndex = -1 }, localRows).Names.Contains("果實大師") &&
    !AiClient.WithLibraryTitle(localChoice with { LibraryIndex = 1 }, localRows).Names.Contains("果實大師"),
    "Do not attach unrelated or out-of-range library rows.");

using var proven = Response("completed", """
    {"candidates":[{"kind":"movie","title":"The Martian","aliases":["絕地救援"],"year":2015},
    {"kind":"song","title":"Space Oddity","artist":"David Bowie"},
    {"kind":"song","title":"Ambiguous"}]}
    """);
var media = AiClient.ParseResponse(proven.RootElement);
Check(media.Length == 2 && media[0].Names.Contains("絕地救援") && media[1].Artist == "David Bowie", "Keep compatible media candidates and genuine title aliases.");

using var identities = Response("completed", """
    {"candidates":[{"kind":"series","title":"Foreign Language Release","aliases":["A","B","C","D","E","館藏影集"],
      "identityUrls":["https://www.imdb.com/title/tt9912345/releaseinfo/","https://www.themoviedb.org/movie/1234",
                      "https://www.themoviedb.org/tv/987654-test","https://imdb.com.example.org/title/tt1234567/"]},
     {"kind":"song","title":"First Light","artist":"Test performer","aliases":["晨光"],
      "identityUrls":["https://musicbrainz.org/work/00000000-1111-2222-3333-444444444444",
                      "https://musicbrainz.org/recording/12345678-1234-1234-1234-123456789abc"]}]}
    """);
var identitiesFound = AiClient.ParseResponse(identities.RootElement);
var seriesIds = SearchProvider.ReadProviderIds(identitiesFound[0]);
Check(seriesIds.Count == 2 && seriesIds["Imdb"] == "tt9912345" && seriesIds["Tmdb"] == "987654" &&
    SearchProvider.Matches(identitiesFound[0], new Series { Name = "館藏影集" }),
    "Keep verified localized names and use TV identifiers only for a series.");
Check(SearchProvider.ReadProviderIds(identitiesFound[1])["MusicBrainzRecording"] == "12345678-1234-1234-1234-123456789abc",
    "Use the specific MusicBrainz recording identity.");
Check(SearchProvider.ReadProviderIds(identitiesFound[1] with
    { IdentityUrls = ["https://musicbrainz.org/work/00000000-1111-2222-3333-444444444444"] }).Count == 0,
    "A MusicBrainz work ID cannot replace the recording ID.");

using var failed = Response("failed", """{"candidates":[{"kind":"movie","title":"The Martian"}]}""");
using var noTool = JsonDocument.Parse("""{"output":[{"type":"message","content":[{"type":"output_text","text":"{\"candidates\":[]}"}]}]}""");
foreach (var fixture in new[] { failed, noTool })
{
    try
    {
        _ = AiClient.ParseResponse(fixture.RootElement);
        throw new InvalidOperationException("A guess without completed web search was accepted.");
    }
    catch (MediaClueException) { }
}

Check(AiClient.Endpoint("https://example.org/gateway/v1/", "models").AbsoluteUri == "https://example.org/gateway/v1/models", "Preserve custom AI base paths.");
Check(SearchProvider.GetClue("  吃果實動漫  ", true) == "吃果實動漫" &&
    SearchProvider.GetClue("絕地救援", true) == "絕地救援", "Accept plain search text for the library-first flow.");
Check(SearchProvider.GetClue("   ", true) is null && SearchProvider.GetClue("吃果實動漫", false) is null,
    "Skip empty searches and honor disabled automatic AI.");
var premiereFixture = new Series { Name = "Media Clue Premiere Fixture", ProductionYear = 2024,
    PremiereDate = new DateTime(2025, 1, 7, 0, 0, 0, DateTimeKind.Utc) };
var premiereCandidate = new Candidate("series", premiereFixture.Name, [], 2025, null, null);
Check(SearchProvider.Matches(premiereCandidate with { Year = 2023 }, premiereFixture),
    "Keep an exact title even when both stored years differ from the candidate year.");
Check(!SearchProvider.Matches(premiereCandidate with { Title = "Another fixture" }, premiereFixture),
    "Keep the exact title requirement for a library match.");
Check(SearchProvider.MatchesEditionYear(premiereCandidate, premiereFixture) &&
    SearchProvider.MatchesEditionYear(premiereCandidate with { Year = 2024 }, premiereFixture) &&
    !SearchProvider.MatchesEditionYear(premiereCandidate with { Year = 2023 }, premiereFixture),
    "Only the production or premiere year can boost a title match.");
Check(SearchProvider.IsThemeClue("星际信号的片头曲"), "Recognize a Simplified Chinese theme clue.");
Check(SearchProvider.IsThemeClue("opening theme for Orbit Signal"), "Recognize an English theme clue.");
Check(SearchProvider.IsThemeClue("星際信號OP"), "Recognize short OP clues without an AI prefix.");
Check(SearchProvider.IsThemeClue("Orbit ED?"), "Recognize the ED suffix at a word boundary.");
Check(!SearchProvider.IsThemeClue("BEBOP"), "Keep ordinary titles ending in letters OP local.");
using var songResponse = Response("completed", """
    {"candidates":[{"kind":"song","title":"Signal","artist":"Hoshino Test","artistAliases":["星野テスト"],"album":"Anime soundtrack"}]}
    """);
var song = AiClient.ParseResponse(songResponse.RootElement).Single();
Check(SearchProvider.Matches(song, new Audio { Name = "Signal", Artists = ["星野テスト"], Album = "Original single" }),
    "Match the original performer when the song is on a different release.");
Check(!SearchProvider.Matches(song, new Audio { Name = "Signal", Artists = ["Cover artist"], AlbumArtists = ["星野テスト"] }),
    "Do not accept a same-title cover credited to a different performer.");
var untagged = new Candidate("song", "Signal", [], null, "Hoshino Test", null, SeriesNames: ["Orbit Signal"]);
Check(SearchProvider.Matches(untagged, new Audio { Name = "01. Signal", Path = "/music/Orbit Signal/01. Signal.flac" }), "Find an untagged numbered track in its series folder.");
Check(!SearchProvider.Matches(untagged, new Audio { Name = "01. Signal", Path = "/music/Other Series/01. Signal.flac" }), "Reject an untagged same-title track from another series.");
Check(!SearchProvider.Matches(untagged, new Audio { Name = "01. Signal (Reprise)", Path = "/music/Orbit Signal/01. Signal (Reprise).flac" }), "Preserve the actual recording version.");
Check(SearchProvider.IsThemeClue("星際信號的 ED2?"), "Recognize numbered opening and ending abbreviations.");
Check(SearchProvider.GetSeriesHint("亂世千金ED?") == "亂世千金" &&
    SearchProvider.GetSeriesHint("無職轉生第二季的片尾曲") == "無職轉生" &&
    SearchProvider.GetSeriesHint("opening theme for Orbit Signal") == "Orbit Signal", "Extract the work from Chinese and English theme clues.");
Check(SearchProvider.GetSeriesHint("fx片尾曲") == "fx" && SearchProvider.GetSeriesHint("ＦＸ ED") == "FX" &&
    SearchProvider.GetSeriesHint("星海的片頭曲") == "星海" && SearchProvider.GetSeriesHint("的確ED") == "的確" &&
    SearchProvider.GetSeriesHint("86 ending theme") == "86", "Keep two-character work names across scripts.");
Check(SearchProvider.WithinSeries("FX戰士久留美", "fx") && SearchProvider.WithinSeries("星海傳說", "星海") &&
    SearchProvider.WithinSeries("86 - Soundtrack", "86") && SearchProvider.WithinSeries("ＱＺ星際航行", "qz") &&
    SearchProvider.WithinSeries("FXMarket", "fx") && SearchProvider.WithinSeries("Other FX", "fx") &&
    !SearchProvider.WithinSeries("Unrelated", "FX"), "Keep two-character clues inside titles, including continuous Latin text.");
Check(AiClient.ReadLibraryCall(LibraryCall("""{"kind":"song","terms":["✦","$・¥・€","QZ"]}"""))?.Terms.Length == 3 &&
    AiClient.SearchKey("!") != AiClient.SearchKey("!?") && AiClient.SearchKey("??") != AiClient.SearchKey("?"),
    "Keep literal song terms and distinct punctuation cache keys.");
Check(SearchProvider.SameTrackTitle("＄・￥・€", "02. $・¥・€") && SearchProvider.SameTrackTitle("♪", "[03] ♪") &&
    SearchProvider.SameTrackTitle("☆彡", "☆彡") && SearchProvider.SameTrackTitle("❤", "❤️") &&
    SearchProvider.SameTrackTitle("🌙", "🌙") && SearchProvider.SameTrackTitle("！？", "!?") &&
    !SearchProvider.SameTrackTitle("!?", "?!") && !SearchProvider.SameTrackTitle("☆", "★") &&
    !SearchProvider.SameTrackTitle("＄・￥・€", "€・￥・＄") && !SearchProvider.SameTrackTitle("02. ★", "02. ♡") &&
    !SearchProvider.SameTrackTitle("♪", "♪ (Live)") && !SearchProvider.SameTrackTitle("♪", " "),
    "Preserve pure symbols, their order and version markers without matching empty strings.");
var symbolSong = new Candidate("song", "$・¥・€", [], null, "Fixture Artist", "QZ星際航行", Role: "ed");
var symbolRow = new LibraryHit("song", "＄・￥・€", "", null, ["Fixture Artist"], "QZ星際航行", Guid.NewGuid());
Check(AiClient.WithLibraryTitle(symbolSong, [symbolRow]).SelectedTrackId == symbolRow.ItemId &&
    AiClient.WithLibraryTitle(symbolSong, [symbolRow, symbolRow with { ItemId = Guid.NewGuid() }]).SelectedTrackId is null &&
    SearchProvider.Matches(symbolSong, new Audio { Name = "＄・￥・€", Artists = ["Fixture Artist"] }) &&
    !SearchProvider.Matches(symbolSong, new Audio { Name = "＄・￥・€", Artists = ["Cover singer"] }),
    "Bind one exact symbol title while preserving performer and ambiguity checks.");
const string fixtureAlbum = "亂世千金倪亞·利斯頓 轉生為嬌弱千金的弒神武人華麗無雙錄";
var endingSong = new Candidate("song", "ときめきアン・ドゥ・トロワ♪", ["Tokimeki Un, Deux, Trois♪"], null, "魔法映像ひろめ隊", null,
    ArtistAliases: ["Magic Vision Girls Party"], SeriesNames: ["亂世千金"], Role: "ed");
Check(SearchProvider.Matches(endingSong, new Audio { Name = "Tokimeki Un, Deux, Trois♪", Artists = ["Magic Vision Girls Party · Nia Liston (CV: Honoka Inoue)"], Album = fixtureAlbum }),
    "Match a verified localized title and composite cast credit.");
Check(!SearchProvider.Matches(endingSong, new Audio { Name = "Tokimeki Un, Deux, Trois♪", Artists = ["Cover singer"], AlbumArtists = ["Magic Vision Girls Party"], Album = fixtureAlbum }),
    "Reject an explicit cover even when its album credit matches.");
var openingSong = new Candidate("song", "リスポーン!!", [], null, "前田佳織里", null, SeriesNames: ["亂世千金"], Role: "op");
Check(SearchProvider.Matches(openingSong, new Audio { Name = "01. リスポーン!!", AlbumArtists = ["Magic Vision Girls Party"], Album = fixtureAlbum }),
    "Find an untagged numbered recording under the identified work.");
Check(!SearchProvider.Matches(openingSong, new Audio { Name = "01. リスポーン!!", Album = "An unrelated album" }),
    "Reject an untagged recording for a different work.");
Check(new PluginConfiguration().TimeoutSeconds == 0, "Default to no web search time limit.");
Check(AiClient.SearchKey("Orbit   Signal ed?") == AiClient.SearchKey("orbit signal ED？"), "Reuse punctuation and case variants of the same query.");
using var catalog = Response("completed", JsonSerializer.Serialize(new
{
    seriesNames = new[] { "Orbit Signal" },
    candidates = Enumerable.Range(1, 11).Select(i => new
    {
        kind = "song", title = $"Signal {i}", artist = "Hoshino Test",
        season = (i - 1) / 4 + 1, role = "ed", credit = "エンディングテーマ", sourceUrl = "https://example.org/ending"
    }).ToArray()
}));
var themes = AiClient.ParseResponse(catalog.RootElement, scope: ThemeRoles.Ending);
Check(themes.Length == 11 && themes[10].Season == 3 && themes[0].SeriesNames?.Single() == "Orbit Signal", "Keep every verified theme and its season.");
Check(SearchProvider.GetThemeRoles("無職轉生 ED?") == ThemeRoles.Ending &&
    SearchProvider.GetThemeRoles("無職轉生 OP 和 ED?") == ThemeRoles.Both, "Recognize and preserve the requested role.");
(string Title, int Season)[] knownEndings =
[
    ("オンリー", 1), ("風と行く道", 1), ("Clover", 2), ("ムスビメ", 2), ("花咲み", 2),
    ("守りたいもの", 2), ("ツバサ", 2), ("かげくらべの唄", 2), ("祈り、終われば", 3), ("一縷", 3)
];
(string Title, int Season)[] wrongRole = [("旅人の唄", 1), ("spiral", 2), ("決意の唄", 3)];
var mixedRoles = knownEndings.Select(song => new Candidate("song", song.Title, [], null, "Test performer", null,
        Season: song.Season, Role: "ed", SourceUrl: "https://example.org/ending", Credit: "ED"))
    .Concat(wrongRole.Select(song => new Candidate("song", song.Title, [], null, "Test performer", null,
        Season: song.Season, Role: "op", SourceUrl: "https://example.org/opening", Credit: "OP")))
    .Append(new Candidate("song", "Opening with wrong role label", [], null, "Test performer", null,
        Season: 1, Role: "ed", SourceUrl: "https://example.org/opening", Credit: "オープニングテーマ"))
    .ToArray();
using var mixed = Response("completed", JsonSerializer.Serialize(new { candidates = mixedRoles }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
var endings = AiClient.ParseResponse(mixed.RootElement, scope: ThemeRoles.Ending);
Check(endings.Select(song => song.Title).SequenceEqual(knownEndings.Select(song => song.Title)),
    "Keep ten ending themes across three seasons and exclude opening credits.");
using var inconsistent = Response("completed", """
    {"note":"search complete"}
    ```json
    {"candidates":[
      {"kind":"song","title":"String season","artist":"Test singer","season":"Season 2","cour":"Part 1",
       "role":"op","credit":"OP","sourceUrl":"https://example.org/opening"},
      {"kind":"song","title":"Alternate performer spelling","artist":"Test singer","season":2,
       "artistAliases":"Test alias","role":"op","credit":"オープニングテーマ","sourceUrl":"https://example.org/opening"},
      {"kind":"song","title":[],"artist":"Unusable"}, false,
    ]}
    ```
    {"note":"end"}
    """);
var recovered = AiClient.ParseResponse(inconsistent.RootElement, scope: ThemeRoles.Opening);
Check(recovered.Length == 2 && recovered[0].Season == 2 && recovered[0].Cour == 1 &&
    recovered[1].PerformerNames.Contains("Test alias"),
    "Read usable songs even with optional field variants, padding, invalid rows and a trailing comma.");
static MemoryStream Events(params object[] events) => new(Encoding.UTF8.GetBytes(
    string.Concat(events.Select(value => "data: " + JsonSerializer.Serialize(value) + "\r\n\r\n"))));

var completedSignal = new { type = "response.web_search_call.completed", item_id = "ws_1" };
var candidateMessage = new
{
    type = "response.output_item.done",
    item = new { type = "message", content = new[] { new { type = "output_text", text = """{"candidates":[{"kind":"movie","title":"The Martian"}]}""" } } }
};
var finish = new { type = "response.completed", response = new { output = Array.Empty<object>() } };
using (var streamingVerified = Events(completedSignal, candidateMessage, finish))
{
    var streamed = await AiClient.ParseEventStreamAsync(streamingVerified, CancellationToken.None);
    Check(streamed.Single().Title == "The Martian", "Accept verified web events and messages omitted from the final envelope.");
}
foreach (var fixture in new[] { Events(candidateMessage, finish), Events(completedSignal, candidateMessage) })
{
    using (fixture)
    {
        try
        {
            _ = await AiClient.ParseEventStreamAsync(fixture, CancellationToken.None);
            throw new InvalidOperationException("Incomplete or unverified streaming result was accepted.");
        }
        catch (MediaClueException) { }
    }
}
using var recall = JsonDocument.Parse(JsonSerializer.Serialize(new
{
    output = new object[]
    {
        new { type = "reasoning" },
        new { type = "message", content = new[] { new { type = "output_text", text = """{"candidates":[{"kind":"movie","title":"The Martian","year":2015},{"kind":"song","title":"No performer"}]}""" } } }
    }
}));
var recalled = AiClient.ParseRecall(recall.RootElement);
Check(recalled.Length == 1 && recalled[0].Year == 2015, "Read knowledge candidates without a web search and drop unusable rows.");
Check(AiClient.ParseRecall(noTool.RootElement).Length == 0, "Treat an empty knowledge answer as no candidates.");
using var prose = Response("completed", "I am not sure which film this is.");
Check(AiClient.ParseRecall(prose.RootElement).Length == 0, "Ignore a knowledge answer without JSON.");
Check(AiClient.WaitLimit(new PluginConfiguration()) is null &&
    AiClient.WaitLimit(new PluginConfiguration { TimeoutSeconds = 8 }) == TimeSpan.FromSeconds(8), "Wait without a limit unless the administrator sets one.");
using var quickThemes = Response("completed", """
    {"seriesNames":["Orbit Signal"],"candidates":[
      {"kind":"song","title":"Lift Off","artist":"Test singer","aliases":["01. Lift Off"],"role":"op","credit":"OP"},
      {"kind":"song","title":"Landing","artist":"Test singer","role":"ed","credit":"ED"},
      {"kind":"song","title":"Mislabeled","artist":"Test singer","role":"op","credit":"エンディングテーマ"}]}
    """);
var quickOpenings = AiClient.ParseThemeRecall(quickThemes.RootElement, ThemeRoles.Opening);
Check(quickOpenings.Length == 1 && quickOpenings[0].Title == "Lift Off" && quickOpenings[0].SeriesNames?.Single() == "Orbit Signal",
    "Accept quick theme answers without a source but keep only songs credited in the requested role.");
Check(AiClient.ParseThemeRecall(quickThemes.RootElement, ThemeRoles.None).Length == 0, "Use the quick theme pass only for theme clues.");
Check(SearchProvider.GetThemeRoles("無職轉生op") == ThemeRoles.Opening && SearchProvider.GetSeriesHint("無職轉生op") == "無職轉生",
    "Read a lowercase opening suffix without a separator or punctuation.");
var trackId = Guid.NewGuid();
var trackRow = new LibraryHit("song", "01. Lift Off", "", null, [], "Orbit Signal", trackId);
var bound = AiClient.WithLibraryTitle(quickOpenings.Single() with { LibraryIndex = 0 }, [trackRow]);
Check(bound.SelectedTrackId == trackId && SearchProvider.Matches(bound, new Audio { Id = trackId, Name = trackRow.Title }),
    "Keep a selected track without performer or album tags.");
Check(!SearchProvider.Matches(bound, new Audio { Id = Guid.NewGuid(), Name = trackRow.Title }) &&
    !SearchProvider.Matches(bound, new Audio { Id = trackId, Name = trackRow.Title, Artists = ["Cover singer"] }) &&
    !SearchProvider.Matches(bound, new Audio { Id = trackId, Name = "Lift Off (Live)" }),
    "An index must not allow a different, retagged or covered recording.");
Check(AiClient.WithLibraryTitle(quickOpenings.Single(), [trackRow]).SelectedTrackId == trackId &&
    AiClient.WithLibraryTitle(quickOpenings.Single(), [trackRow, trackRow with { ItemId = Guid.NewGuid() }]).SelectedTrackId is null &&
    AiClient.WithLibraryTitle(quickOpenings.Single() with { LibraryIndex = 123 }, [trackRow]).SelectedTrackId is null &&
    !JsonSerializer.Serialize(trackRow).Contains(trackId.ToString()), "Only a unique exact title can replace an omitted index. Keep internal IDs private.");
using var themeRows = Response("completed", """
    {"candidates":[
      {"kind":"song","title":"Lift Off","artist":"Test singer","role":"opening theme","sourceUrl":"https://example.org/op","selectedTrackId":"12345678-1234-1234-1234-123456789012"},
      {"kind":"song","title":"Other","artist":"Test singer","credit":"オープニングテーマ","sourceUrl":"https://example.org/op"},
      {"kind":"song","title":"Landing","artist":"Test singer","role":"ed"},
      {"kind":"song","title":"Mixed","artist":"Test singer","role":"op","credit":"ED"},
      {"kind":"song","title":"No source","artist":"Test singer","role":"op"},
      {"kind":"song","title":"No credit","artist":"Test singer"},false]}
    """);
var exclusions = new List<(int, string)>();
var accepted = AiClient.ParseResponse(themeRows.RootElement, scope: ThemeRoles.Opening, reject: (p, r) => exclusions.Add((p, r)));
Check(accepted.Length == 2 && accepted.All(c => c.SelectedTrackId is null && c.Role == "op") &&
    exclusions.SequenceEqual([(3, "wrong-role"), (4, "conflicting-credit"), (5, "missing-source"), (6, "ambiguous-role"), (7, "invalid-row")]),
    "Keep the original row positions, reject conflicting and unsupported credits, and ignore model-supplied IDs.");
var looseOpening = new Candidate("song", "刀劍神域 OP courage", [], null, "戸松遥", null, SeriesNames: ["刀劍神域"]);
Check(SearchProvider.Matches(looseOpening, new Audio { Name = "刀劍神域 OP courage", Path = "/downloads/刀劍神域 OP courage.mp3" }),
    "Match a loose recording named after the work.");
Check(!SearchProvider.Matches(looseOpening with { SeriesNames = ["Orbit Signal"] }, new Audio { Name = "刀劍神域 OP courage", Path = "/downloads/刀劍神域 OP courage.mp3" }),
    "Reject a loose recording named after a different work.");

var storePath = Path.Combine(Path.GetTempPath(), "media-clue-" + Guid.NewGuid().ToString("N"), "ai-outcomes.json");
var savedStore = new OutcomeStore(storePath);
savedStore.Put("saved", [new Candidate("song", "Lift Off", ["01. Lift Off"], null, "Test singer", null, Role: "op",
    SeriesNames: ["Orbit Signal"], SourceUrl: "https://example.org/opening", Credit: "OP")]);
savedStore.Flush();
var reloaded = new OutcomeStore(storePath).Get("saved");
Check(reloaded is { Length: 1 } && reloaded[0].Names.Contains("01. Lift Off") && reloaded[0].SeriesNames?.Single() == "Orbit Signal" &&
    reloaded[0].Credit == "OP", "Keep AI outcomes across restarts.");
Check(new OutcomeStore(storePath).Get("missing") is null, "Report outcomes that were never saved as missing.");

var clearPath = Path.Combine(Path.GetTempPath(), "media-clue-" + Guid.NewGuid().ToString("N"), "ai-outcomes.json");
var clearStore = new OutcomeStore(clearPath);
var oneSong = new[] { new Candidate("song", "Lift Off", [], null, null, null) };
clearStore.Put("wrong-a", oneSong, "clue-wrong");
clearStore.Put("wrong-b", oneSong, "clue-wrong");
clearStore.Put("right", oneSong, "clue-right");
Check(clearStore.RemoveClue("clue-wrong") == 2, "Clear every saved outcome of one clue.");
clearStore.Flush();
var afterClear = new OutcomeStore(clearPath);
Check(afterClear.Get("wrong-a") is null && afterClear.Get("wrong-b") is null && afterClear.Get("right") is not null,
    "Keep the other clues when one clue is cleared, also after a restart.");
afterClear.Clear();
afterClear.Flush();
Check(new OutcomeStore(clearPath).Get("right") is null, "Clear all saved outcomes.");

var emptyPath = Path.Combine(Path.GetTempPath(), "media-clue-" + Guid.NewGuid().ToString("N"), "ai-outcomes.json");
var emptyStore = new OutcomeStore(emptyPath);
emptyStore.Put("empty", [], "clue-empty");
emptyStore.Flush();
Check(new OutcomeStore(emptyPath).GetEntry("empty") is null, "Ignore saved empty answers so the clue is asked again.");
Check(AiClient.EmptyLifetime <= TimeSpan.FromMinutes(15), "Let empty answers expire within minutes.");

Check(SearchProvider.ReadSeasonRequest("無職轉生 第二季 OP") == new SearchProvider.SeasonRequest(2, null), "Read a season written in Chinese numerals.");
Check(SearchProvider.ReadSeasonRequest("刀劍神域 S3 OP").Season == 3, "Read a season written as S3.");
Check(SearchProvider.ReadSeasonRequest("Orbit Signal season 2 opening").Season == 2, "Read a season written in English.");
Check(SearchProvider.ReadSeasonRequest("某作品 第十二季 ED").Season == 12, "Read a two-digit Chinese season.");
Check(SearchProvider.ReadSeasonRequest("亂世千金 第一季下半 ED") == new SearchProvider.SeasonRequest(1, 2), "Read the second half of a season.");
Check(SearchProvider.ReadSeasonRequest("刀劍神域OP2") == default, "Keep an opening number apart from a season.");
var seasonal = new[]
{
    new Candidate("song", "First", [], null, null, null, Season: 1),
    new Candidate("song", "Second", [], null, null, null, Season: 2, Cour: 1),
    new Candidate("song", "Second later", [], null, null, null, Season: 2, Cour: 2),
    new Candidate("song", "Unknown", [], null, null, null),
};
Check(SearchProvider.KeepRequestedSeason(seasonal, new(2, null)).Select(c => c.Title).SequenceEqual(["Second", "Second later"]),
    "Keep only songs of the requested season.");
Check(SearchProvider.KeepRequestedSeason(seasonal, new(2, 2)).Single().Title == "Second later", "Keep only songs of the requested half.");
Check(SearchProvider.KeepRequestedSeason(seasonal, default).Length == 4, "Keep every song when no season is named.");
var unlabeled = new[] { new Candidate("song", "Plain", [], null, null, null) };
Check(SearchProvider.KeepRequestedSeason(unlabeled, new(2, null)).Length == 1, "Keep songs when the source does not split seasons.");

var tuning = new { model = "m", tools = new[] { new { type = "web_search" } } };
var tuned = AiClient.Shape(new PluginConfiguration { ReasoningEffort = "low", SearchContextSize = "low" }, "responses", tuning).ToJsonString();
Check(tuned.Contains("\"reasoning\":{\"effort\":\"low\"}") && tuned.Contains("\"search_context_size\":\"low\""), "Send optional provider tuning.");
Check(AiClient.Shape(new PluginConfiguration(), "responses", tuning).ToJsonString() == "{\"model\":\"m\",\"tools\":[{\"type\":\"web_search\"}]}",
    "Leave requests unchanged without tuning.");
Check(AiClient.Shape(new PluginConfiguration { ReasoningEffort = "extreme" }, "responses", tuning).ToJsonString().Contains("reasoning") == false,
    "Ignore unknown tuning values.");

var shareConfig = new PluginConfiguration { ApiUrl = "https://example.org/v1", Model = "test-model" };
using var shareLifetime = new TestLifetime();
using var shared = new AiClient(shareLifetime, NullLogger<AiClient>.Instance);
var sharedRuns = 0;
async Task<Candidate[]> SharedRun(CancellationToken token)
{
    Interlocked.Increment(ref sharedRuns);
    await Task.Delay(300, token);
    return [new Candidate("movie", "Shared", [], 2015, null, null)];
}
var pair = await Task.WhenAll(shared.ShareAsync(shareConfig, "web", "shared clue", "first", null, CancellationToken.None, SharedRun),
    shared.ShareAsync(shareConfig, "web", "Shared clue?", "second", null, CancellationToken.None, SharedRun));
Check(sharedRuns == 1 && pair.All(found => found.Single().Title == "Shared"), "Share one AI search between identical clues.");
Check(new PluginConfiguration { ApiUrl = "https://example.org/v1/", Model = "test-model", TimeoutSeconds = 30 } is var resaved &&
    (await shared.ShareAsync(resaved, "web", "shared clue", "first", null, CancellationToken.None, SharedRun)).Single().Title == "Shared" && sharedRuns == 1,
    "Keep cached outcomes when unrelated settings are saved.");

var lateRuns = 0;
async Task<Candidate[]> LateRun(CancellationToken token)
{
    Interlocked.Increment(ref lateRuns);
    await Task.Delay(600, token);
    return [new Candidate("movie", "Late", [], null, null, null)];
}
try
{
    _ = await shared.ShareAsync(shareConfig, "web", "late clue", "first", TimeSpan.FromMilliseconds(100), CancellationToken.None, LateRun);
    throw new InvalidOperationException("A search past the wait limit was reported as finished.");
}
catch (MediaClueException) { }
await Task.Delay(900);
var late = await shared.ShareAsync(shareConfig, "web", "late clue", "first", TimeSpan.FromMilliseconds(100), CancellationToken.None, LateRun);
Check(lateRuns == 1 && late.Single().Title == "Late", "Finish a search past the wait limit in the background and reuse its result.");

var failedRuns = 0;
Task<Candidate[]> FailedRun(CancellationToken token)
{
    Interlocked.Increment(ref failedRuns);
    throw new MediaClueException("fixture");
}
for (var attempt = 0; attempt < 2; attempt++)
{
    try
    {
        _ = await shared.ShareAsync(shareConfig, "web", "failing clue", "first", null, CancellationToken.None, FailedRun);
        throw new InvalidOperationException("A failed AI search was reported as finished.");
    }
    catch (MediaClueException) { }
}
Check(failedRuns == 1, "Reuse a recent failure instead of calling the AI service again.");

var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
async Task<Candidate[]> AbandonedRun(CancellationToken token)
{
    using var registration = token.Register(() => abandoned.TrySetResult());
    await Task.Delay(Timeout.Infinite, token);
    return [];
}
var originalObservation = shared.NoteSearch("quiet-device", "first clue");
Check(shared.NoteSearch("quiet-device", "first clue") == originalObservation, "Sibling requests keep the original idle timer.");
shared.NoteSearch("quiet-device", "different clue");
var replacedObservation = shared.NoteSearch("quiet-device", "first clue");
Check(!shared.IsLatest("quiet-device", originalObservation) && shared.IsLatest("quiet-device", replacedObservation),
    "Returning to an earlier query starts a fresh idle timer.");
shared.NoteSearch("typist", "partial clue");
using (var typing = new CancellationTokenSource(100))
{
    try { _ = await shared.ShareAsync(shareConfig, "web", "partial clue", "typist", null, typing.Token, AbandonedRun); }
    catch (OperationCanceledException) { }
}
Check(!abandoned.Task.IsCompleted, "Keep a search while its device still shows the clue.");
shared.NoteSearch("typist", "partial clue completed");
Check(await Task.WhenAny(abandoned.Task, Task.Delay(2000)) == abandoned.Task, "Stop a search nobody waits for once the device moves on.");

var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
async Task<Candidate[]> CommittedRun(CancellationToken token)
{
    using var registration = token.Register(() => committed.TrySetResult());
    await Task.Delay(1500, token);
    return [];
}
shared.NoteSearch("viewer", "background clue");
shared.StartShared(shareConfig, "web", "background clue", "viewer", CommittedRun);
shared.NoteSearch("viewer", "next clue");
Check(await Task.WhenAny(committed.Task, Task.Delay(500)) != committed.Task, "Keep a background search that was started on purpose.");
// Four category requests share one task and one trace. Their cancellation must not discard the result.
var burstTime = System.Diagnostics.Stopwatch.GetTimestamp();
var inputAt = shared.NoteSearch("screen", "dodgeball");
var journal = shared.BeginAttempt("screen", Guid.Empty, inputAt, "dodgeball", burstTime);
var finishWeb = new TaskCompletionSource<Candidate[]>(TaskCreationOptions.RunContinuationsAsynchronously);
var searchesStarted = 0;
Task<Candidate[]> SlowWeb(CancellationToken token)
{
    Interlocked.Increment(ref searchesStarted);
    return finishWeb.Task.WaitAsync(token);
}
using (var tv = new CancellationTokenSource())
{
    var requests = Enumerable.Range(0, 4).Select(i => shared.ShareAsync(shareConfig, "web", "dodgeball", "screen", null, tv.Token,
        SlowWeb, shared.BeginAttempt("screen", Guid.Empty, inputAt, "dodgeball", burstTime + i))).ToArray();
    Check(shared.RecentClues() is [{ State: "running", Matches: null, Cached: false }], "One live row during the four requests.");
    tv.Cancel();
    try { await Task.WhenAll(requests); throw new InvalidOperationException("Expected canceled waiters."); }
    catch (OperationCanceledException) { journal.Stop("timeout"); }
}
var laterTime = burstTime + 32 * System.Diagnostics.Stopwatch.Frequency;
var later = shared.BeginAttempt("screen", Guid.Empty, inputAt, "dodgeball", laterTime);
Check(!ReferenceEquals(journal, later), "Retry after disconnect must have independent client state.");
finishWeb.SetResult([localChoice]);
for (var i = 0; i < 100 && journal.Snapshot().State == "running"; i++) await Task.Delay(10);
Check(journal.Snapshot() is { State: "done", ClientState: "timeout", Matches: null, Candidates.Length: 1, Cached: false },
    "Completion must update the detached row without reporting a false zero.");
var replayed = await shared.ShareAsync(shareConfig, "web", "dodgeball", "screen", null, CancellationToken.None, SlowWeb, later);
later.Match("web", replayed, [], false);
Check(later.Snapshot().Matches is null, "An unrelated category cannot mark a series as unmatched.");
var distinctItem = Guid.NewGuid();
later.Match("web", replayed, [distinctItem], true);
later.Match("web", replayed, [distinctItem, Guid.NewGuid()], true);
Check(later.Snapshot() is { Cached: true, Matches: 2, ClientState: "returned", Milliseconds: 0 } && searchesStarted == 1,
    "A cache hit must count distinct items and leave AI duration at zero.");
Check(shared.BeginAttempt("screen", Guid.NewGuid(), inputAt, "dodgeball", laterTime) != later &&
    shared.BeginAttempt("other screen", Guid.Empty, inputAt, "dodgeball", laterTime) != later, "Keep devices and scopes separate.");
var evicted = new TaskCompletionSource<Candidate[]>(TaskCreationOptions.RunContinuationsAsynchronously);
var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var oldRequest = shared.ShareAsync(shareConfig, "web", "detached", "screen", null, CancellationToken.None,
    _ => { begun.SetResult(); return evicted.Task; });
await begun.Task.WaitAsync(TimeSpan.FromSeconds(3));
shared.Forget("detached");
evicted.SetResult([localChoice]);
await oldRequest;
Check((await shared.ShareAsync(shareConfig, "web", "detached", "screen", null, CancellationToken.None,
    _ => Task.FromResult(Array.Empty<Candidate>()))).Length == 0, "A cleared pending result cannot refill the cache.");
for (var i = 0; i < 55; i++) shared.BeginAttempt("screen", Guid.Empty, inputAt + i + 1, i.ToString(), laterTime);
Check(shared.RecentClues().Length == 50, "Bound the recent list.");

// Compact references never select a song or an unrelated slot and require a public source.
const string compactRow = """{"libraryIndex":0,"sourceUrl":"https://example.org/fruit"}""";
const string slicedAnswer = """{"candidates":[{"libraryIndex":0,"sourceUrl":"https://example.org/fruit"},{"kind":"movie","title":"Part } Two","sourceUrl":"https://example.org/movie"}]}""";
using var compactResponse = Response("completed", slicedAnswer);
var restored = AiClient.ParseResponse(compactResponse.RootElement, supplied: localRows);
Check(restored.Length == 2 && restored[0] is { Title: "果實大師", Year: 2024, Kind: "series" }, "Restore a verified local reference.");
foreach (var badRow in new[] { """{"libraryIndex":0}""", compactRow.Replace(":0", ":-1"), compactRow.Replace(":0", ":1"),
    compactRow.Replace("https:", "file:"), compactRow.Replace("{", "{\"kind\":\"movie\",") })
{
    using var invalidIndex = Response("completed", "{\"candidates\":[" + badRow + "]}");
    Check(!AiClient.ParseResponse(invalidIndex.RootElement, supplied: localRows).Any(), "Reject missing evidence or incorrect library references.");
}
static string Sse(object value) => "data: " + JsonSerializer.Serialize(value) + "\n\n";
var eventHead = Sse(new { type = "response.web_search_call.completed", item_id = "ws" });
var deltas = string.Concat(slicedAnswer.Chunk(3).Select(chunk => Sse(new { type = "response.output_text.delta", delta = new string(chunk) })));
var eventEnd = Sse(new { type = "response.completed", response = compactResponse.RootElement });
var streamFeed = new CandidateFeed();
var streamedRows = new List<Candidate>();
using var feedObserver = streamFeed.Subscribe(streamedRows.Add);
using (var broken = new MemoryStream(Encoding.UTF8.GetBytes(eventHead + deltas + Sse(new { type = "response.incomplete" }))))
{
    try { await AiClient.ParseEventStreamAsync(broken, default, supplied: localRows, feed: streamFeed); throw new InvalidOperationException("An incomplete stream succeeded."); }
    catch (MediaClueException) { }
}
Check(streamedRows.Select(c => c.Title).SequenceEqual(restored.Select(c => c.Title)), "Start only complete rows before the final event, even across escaped fragments.");
var replayCount = 0;
using (streamFeed.Subscribe(_ => replayCount++)) Check(replayCount == 2, "Late categories see verified rows too.");
using (var beforeSearch = new MemoryStream(Encoding.UTF8.GetBytes(deltas + eventHead + eventEnd)))
{
    var finalRows = await AiClient.ParseEventStreamAsync(beforeSearch, default, supplied: localRows, feed: streamFeed);
    Check(streamedRows.Count == 2 && finalRows.Length == 2, "Never prefetch before web verification finishes.");
}
Console.WriteLine("Media Clue smoke checks passed.");

sealed class TestLifetime : IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => _stopping.Token;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() => _stopping.Cancel();
    public void Dispose() => _stopping.Dispose();
}
