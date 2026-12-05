using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Extraction;
using ReceiptExtractor.Api.Hosting;

namespace ReceiptExtractor.Api.Analyst;

public static class AnalystServices
{
    /// <summary>
    /// The analyst's model gateway, call log and caches, for the app only (never the live demo: analyst.db is a file).
    /// The local tier follows the "Ollama" settings unless "Analyst:Local" sets its own.
    /// </summary>
    public static IServiceCollection AddAnalyst(this IServiceCollection services, IConfiguration configuration,
        string dataRoot)
    {
        services.Configure<AnalystOptions>(configuration.GetSection("Analyst"));
        services.AddOptions<AnalystOptions>().PostConfigure<IOptions<OllamaOptions>>((o, ollama) =>
        {
            UseOllamaForLocal(o, ollama.Value);
            if (o.Routing.Count == 0) o.Routing.AddRange(AnalystOptions.DefaultRouting);
            o.LogPath = DesktopMode.InDataRoot(dataRoot, o.LogPath);
        });
        services.AddSingleton<IValidateOptions<AnalystOptions>, AnalystOptionsValidator>();
        services.AddOptions<AnalystOptions>().ValidateOnStart();

        // Each tier sets its own timeout (the first call also loads the model), so the client has none.
        services.AddHttpClient("analyst", http => http.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<ChatCompletionClient>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new LlmCallLog(sp.GetRequiredService<IOptions<AnalystOptions>>().Value.LogPath,
            sp.GetRequiredService<ILogger<LlmCallLog>>()));
        services.AddSingleton(sp => new AnalystCache(sp.GetRequiredService<IOptions<AnalystOptions>>().Value.LogPath,
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOptions<AnalystOptions>>(),
            sp.GetRequiredService<ILogger<AnalystCache>>()));
        services.AddSingleton<IAnalystCache>(sp => sp.GetRequiredService<AnalystCache>());
        services.AddSingleton<ILlmCallLog>(sp => sp.GetRequiredService<LlmCallLog>());
        services.AddSingleton<LlmGateway>();
        services.AddSingleton<ILlmGateway>(sp => sp.GetRequiredService<LlmGateway>());
        services.AddSingleton<AnalystService>();
        services.AddSingleton<AnalystJudge>();
        return services;
    }

    /// <summary>
    /// The local tiers run on Ollama: its model and URL, unless "Analyst" sets their own (app and live demo). A local
    /// tier on the photo model also loads it the way the photo reader does (Ollama:ContextLength and KeepAlive):
    /// loaded at another context size, the model is reloaded on every switch between photos and questions.
    /// </summary>
    internal static void UseOllamaForLocal(AnalystOptions o, OllamaOptions ollama)
    {
        if (string.IsNullOrWhiteSpace(o.Local.Model)) o.Local.Model = ollama.Model;
        foreach (var tier in new[] { o.Local, o.LocalLarge, o.Judge })
        {
            if (!tier.IsOllama || tier.Model != ollama.Model) continue;
            tier.ContextLength ??= ollama.ContextLength;
            if (string.IsNullOrWhiteSpace(tier.KeepAlive)) tier.KeepAlive = ollama.KeepAlive;
        }
        var ollamaV1 = ollama.BaseUrl.TrimEnd('/') + "/v1";
        if (string.IsNullOrWhiteSpace(o.Local.BaseUrl)) o.Local.BaseUrl = ollamaV1;
        if (string.IsNullOrWhiteSpace(o.LocalLarge.BaseUrl)) o.LocalLarge.BaseUrl = ollamaV1;
        if (string.IsNullOrWhiteSpace(o.Judge.BaseUrl)) o.Judge.BaseUrl = ollamaV1;
    }
}

/// <summary>Bad tier or routing settings fail when the options are first read, with the reason.</summary>
internal sealed class AnalystOptionsValidator : IValidateOptions<AnalystOptions>
{
    public ValidateOptionsResult Validate(string? name, AnalystOptions options) =>
        options.Problem() is { } problem ? ValidateOptionsResult.Fail(problem) : ValidateOptionsResult.Success;
}
