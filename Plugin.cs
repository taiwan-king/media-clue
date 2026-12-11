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
using Microsoft.Extensions.Logging;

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
    internal static readonly Guid PluginId = new("f5d0e88c-167d-4ce5-bbc9-d37be3ad22af");
    public override Guid Id => PluginId;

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
    public bool ShowDeviceMessages { get; set; } = true;
    public int TimeoutSeconds { get; set; }
    internal bool IsReady => Enabled && !string.IsNullOrWhiteSpace(ApiUrl) && !string.IsNullOrWhiteSpace(Model);
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<AiClient>();
        services.AddSingleton<PopupPreferences>();
        services.AddSingleton<DeviceMessages>();
    }
}

public sealed class PopupPreferences(IDisplayPreferencesManager manager, ILogger<PopupPreferences> logger)
{
    private const string Client = "MediaClue";
    private const string Key = "showSearchPopups";
    private readonly Dictionary<Guid, bool> _accounts = new();
    private readonly object _gate = new();

    internal bool IsEnabled(Guid userId)
    {
        lock (_gate)
        {
            if (_accounts.TryGetValue(userId, out var enabled)) return enabled;
            try
            {
                var values = manager.ListCustomItemDisplayPreferences(userId, Plugin.PluginId, Client);
                enabled = values.TryGetValue(Key, out var value) && value == "true";
                _accounts[userId] = enabled;
                return enabled;
            }
            catch (Exception ex)
            {
                logger.LogDebug("Unable to read Media Clue popup preference ({Type}).", ex.GetType().Name);
                return false;
            }
        }
    }

    internal void SetEnabled(Guid userId, bool enabled)
    {
        lock (_gate)
        {
            manager.SetCustomItemDisplayPreferences(userId, Plugin.PluginId, Client,
                enabled ? new Dictionary<string, string?> { [Key] = "true" } : new());
            _accounts[userId] = enabled;
        }
    }
}

public sealed record SettingsRequest(string? ApiUrl, string? ApiKey, string? Model, bool Enabled,
    bool AutoDetect, bool ShowDeviceMessages, int TimeoutSeconds, bool ClearKey = false);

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
            config.Enabled, config.AutoDetect, config.ShowDeviceMessages, config.TimeoutSeconds });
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

    private BadRequestObjectResult Failed(MediaClueException ex) =>
        BadRequest(new { error = ex.Message, errorEn = ex.EnglishMessage, errorHans = ex.SimplifiedMessage });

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
            AutoDetect = request.AutoDetect, ShowDeviceMessages = request.ShowDeviceMessages,
            TimeoutSeconds = request.TimeoutSeconds <= 0 ? 0 : Math.Clamp(request.TimeoutSeconds, 3, 3600)
        };
    }
}
