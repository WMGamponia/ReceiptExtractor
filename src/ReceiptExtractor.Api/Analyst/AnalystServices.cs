using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Extraction;
using ReceiptExtractor.Api.Hosting;

namespace ReceiptExtractor.Api.Analyst;

public static class AnalystServices
{
    /// <summary>
    /// The analyst's model gateway and call log, for the app only (never the live demo: analyst.db is a file).
    /// The local tier follows the "Ollama" settings unless "Analyst:Local" sets its own.
    /// </summary>
    public static IServiceCollection AddAnalyst(this IServiceCollection services, IConfiguration configuration,
        string dataRoot)
    {
        services.Configure<AnalystOptions>(configuration.GetSection("Analyst"));
        services.AddOptions<AnalystOptions>().PostConfigure<IOptions<OllamaOptions>>((o, ollama) =>
        {
            if (string.IsNullOrWhiteSpace(o.Local.Model)) o.Local.Model = ollama.Value.Model;
            if (string.IsNullOrWhiteSpace(o.Local.BaseUrl)) o.Local.BaseUrl = ollama.Value.BaseUrl.TrimEnd('/') + "/v1";
            o.LogPath = DesktopMode.InDataRoot(dataRoot, o.LogPath);
        });

        // Each tier sets its own timeout (the first call also loads the model), so the client has none.
        services.AddHttpClient("analyst", http => http.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<ChatCompletionClient>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new LlmCallLog(sp.GetRequiredService<IOptions<AnalystOptions>>().Value.LogPath,
            sp.GetRequiredService<ILogger<LlmCallLog>>()));
        services.AddSingleton<LlmGateway>();
        services.AddSingleton<ILlmGateway>(sp => sp.GetRequiredService<LlmGateway>());
        services.AddSingleton<AnalystService>();
        return services;
    }
}
