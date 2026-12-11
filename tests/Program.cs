using System.Text;
using System.Text.Json;
using MediaBrowser.Controller.Entities.Audio;
using MediaClue;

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

using var proven = Response("completed", """
    {"candidates":[{"kind":"movie","title":"The Martian","aliases":["絕地救援"],"year":2015},
    {"kind":"song","title":"Space Oddity","artist":"David Bowie"},
    {"kind":"song","title":"Ambiguous"}]}
    """);
var media = AiClient.ParseResponse(proven.RootElement);
Check(media.Length == 2 && media[0].Names.Contains("絕地救援") && media[1].Artist == "David Bowie", "Keep compatible media candidates and genuine title aliases.");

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
Check(SearchProvider.GetClue("絕地救援", true) is null, "Keep normal title searches local.");
Check(SearchProvider.GetClue("AI 太空人在火星種馬鈴薯", false) == "太空人在火星種馬鈴薯", "Honor explicit requests even with auto-detection off.");
Check(SearchProvider.GetClue("有一部片在火星種馬鈴薯", true) is not null, "Detect a natural-language request.");
const string openingClue = "星際信號的片頭曲";
Check(SearchProvider.GetClue(openingClue, true) == openingClue, "Recognize an opening theme without punctuation or an AI prefix.");
Check(SearchProvider.GetClue(openingClue, false) is null, "Honor disabled automatic detection.");
Check(SearchProvider.GetClue("星际信号的片头曲", true) is not null, "Recognize a Simplified Chinese theme clue.");
Check(SearchProvider.GetClue("opening theme for Orbit Signal", true) is not null, "Recognize an English theme clue.");
Check(SearchProvider.GetClue("星際信號OP", true) is not null, "Recognize short OP clues without an AI prefix.");
Check(SearchProvider.GetClue("Orbit ED?", true) is not null, "Recognize the ED suffix at a word boundary.");
Check(SearchProvider.GetClue("BEBOP", true) is null, "Keep ordinary titles ending in letters OP local.");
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
Check(SearchProvider.GetClue("Ed Sheeran", true) is null, "Keep ordinary artist names local.");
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
Console.WriteLine("Media Clue smoke checks passed.");
