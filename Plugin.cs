using System.Text.Json.Serialization;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace MediaClue;

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }
    public override string Name => "Media Clue";
    public override string Description => "Identify movies, series, and songs from web evidence and find them in your library.";
    public override Guid Id => new("f5d0e88c-167d-4ce5-bbc9-d37be3ad22af");

    public IEnumerable<PluginPageInfo> GetPages() =>
        [new() { Name = "MediaClue", EmbeddedResourcePath = "MediaClue.Settings.html" }];
}

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public string ApiUrl { get; set; } = "https://api.openai.com/v1";
    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool AutoDetect { get; set; } = true;
    public int TimeoutSeconds { get; set; }
    public bool UseLibraryTool { get; set; }
    public bool ParallelWebSearch { get; set; }
    public string ReasoningEffort { get; set; } = string.Empty;
    public string SearchContextSize { get; set; } = string.Empty;
    internal bool IsReady => Enabled && !string.IsNullOrWhiteSpace(ApiUrl) && !string.IsNullOrWhiteSpace(Model);
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<AiClient>();
    }
}

public sealed record SettingsRequest(string? ApiUrl, string? ApiKey, string? Model, bool Enabled,
    bool AutoDetect, int TimeoutSeconds, bool ClearKey = false, bool ParallelWebSearch = false, string? ReasoningEffort = null,
        string? SearchContextSize = null, bool UseLibraryTool = false);

public sealed record ForgetRequest(string? Clue);

[ApiController]
[Route("MediaClue")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class SettingsController(AiClient web) : ControllerBase
{
    [HttpGet("Settings")]
    public IActionResult Settings()
    {
        var config = Plugin.Instance!.Configuration;
        return Ok(new { config.ApiUrl, HasKey = config.ApiKey.Length > 0, config.Model,
            config.Enabled, config.AutoDetect, config.TimeoutSeconds, config.UseLibraryTool, config.ParallelWebSearch, config.ReasoningEffort,
                config.SearchContextSize });
    }

    [HttpPost("Settings")]
    public IActionResult Save(SettingsRequest request)
    {
        try
        {
            Plugin.Instance!.UpdateConfiguration(Read(request, request.Enabled));
            return NoContent();
        }
        catch (MediaClueException ex)
        {
            return Failed(ex);
        }
    }

    [HttpPost("Models")]
    public async Task<IActionResult> Models(SettingsRequest request, CancellationToken ct)
    {
        try { return Ok(new { models = await web.ModelsAsync(Read(request, false), ct) }); }
        catch (MediaClueException ex) { return Failed(ex); }
    }

    [HttpPost("Test")]
    public async Task<IActionResult> Test(SettingsRequest request, CancellationToken ct)
    {
        try
        {
            var result = await web.SearchAsync(Read(request, true),
                "Identify the feature film in which a stranded astronaut grows potatoes on Mars.", ct);
            if (result.Length == 0)
            {
                return BadRequest(new
                {
                    error = "網搜已執行，模型沒有交出可用的作品辨認結果。",
                    errorEn = "The model searched the web but did not identify a title.",
                    errorHans = "模型已执行网页搜索，但未识别出作品。"
                });
            }
            return Ok(new { title = result[0].Title });
        }
        catch (MediaClueException ex) { return Failed(ex); }
    }

    // The last clues sent to AI, newest first, for troubleshooting from the settings page.
    [HttpGet("Recent")]
    public IActionResult Recent() => Ok(web.RecentClues());

    // Discards the saved AI answer for one clue, so the next search asks AI again.
    [HttpPost("Forget")]
    public IActionResult Forget(ForgetRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Clue))
        {
            return BadRequest(new { error = "請指定要清除的線索。", errorEn = "Specify the clue to clear.", errorHans = "请指定要清除的线索。" });
        }
        return Ok(new { removed = web.Forget(request.Clue) });
    }

    [HttpPost("ClearCache")]
    public IActionResult ClearCache()
    {
        web.ForgetAll();
        return NoContent();
    }

    private BadRequestObjectResult Failed(MediaClueException ex) =>
        BadRequest(new { error = ex.Message, errorEn = ex.EnglishMessage, errorHans = ex.SimplifiedMessage });

    private static string Pick(string? value, string[] allowed)
    {
        var choice = (value ?? string.Empty).Trim().ToLowerInvariant();
        return allowed.Contains(choice) ? choice : string.Empty;
    }

    private static PluginConfiguration Read(SettingsRequest request, bool requireModel)
    {
        var current = Plugin.Instance!.Configuration;
        var url = (request.ApiUrl ?? string.Empty).Trim();
        var model = (request.Model ?? string.Empty).Trim();
        _ = AiClient.Endpoint(url, "models");
        if (requireModel && model.Length == 0) throw new MediaClueException("請先選擇或輸入模型 ID。", englishMessage: "Select or enter a model ID first.", simplifiedMessage: "请先选择或输入模型 ID。");
        var key = request.ClearKey ? string.Empty : string.IsNullOrWhiteSpace(request.ApiKey)
            ? current.ApiKey : request.ApiKey.Trim();
        return new PluginConfiguration
        {
            ApiUrl = url, ApiKey = key, Model = model, Enabled = request.Enabled,
            AutoDetect = request.AutoDetect, UseLibraryTool = request.UseLibraryTool,
            ParallelWebSearch = request.ParallelWebSearch,
                ReasoningEffort = Pick(request.ReasoningEffort, AiClient.Efforts), SearchContextSize = Pick(request.SearchContextSize, AiClient.ContextSizes),
            TimeoutSeconds = request.TimeoutSeconds <= 0 ? 0 : Math.Clamp(request.TimeoutSeconds, 3, 3600)
        };
    }
}
