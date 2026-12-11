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
var notice = DeviceMessages.DescribeCandidates([song, song, new Candidate("song", "Broadcast <Live>", [], null, "Other performer", null)]);
Check(notice == "「Signal」 — Hoshino Test / 「Broadcast ‹Live›」 — Other performer", "Show distinct plain-text titles and performers in one message.");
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
Console.WriteLine("Media Clue smoke checks passed.");
