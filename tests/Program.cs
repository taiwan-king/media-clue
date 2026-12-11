using System.Text.Json;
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
Console.WriteLine("Media Clue smoke checks passed.");
