using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Extraction;

namespace ReceiptExtractor.Api.LiveDemo;

public static class LiveAnalyst
{
    /// <summary>
    /// The analyst for the live demo's POST /api/ask, with no files: the 8B alone (the "local" tier, on Ollama), no
    /// caches and no call log (those live in analyst.db). Questions are only ever asked over the receipts a visitor
    /// posts (<see cref="AnalystConnection.FromReceipts"/>), so nothing here can reach receipts.db.
    /// Never <see cref="AnalystServices.AddAnalyst"/>: that one is for the app.
    /// </summary>
    public static IServiceCollection AddLiveAnalyst(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.Configure<AnalystOptions>(configuration.GetSection("Analyst"));
        services.AddOptions<AnalystOptions>().PostConfigure<IOptions<OllamaOptions>>((o, ollama) =>
        {
            o.Routing = ["local"];
            o.Cache.Enabled = false;
            AnalystServices.UseOllamaForLocal(o, ollama.Value);
        });
        services.AddSingleton<IValidateOptions<AnalystOptions>, AnalystOptionsValidator>();
        services.AddOptions<AnalystOptions>().ValidateOnStart();

        // The tier sets its own timeout (the first call also loads the model), so the client has none.
        services.AddHttpClient("analyst", http => http.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<ChatCompletionClient>();
        services.AddSingleton<ILlmCallLog, NoLlmCallLog>();
        services.AddSingleton<IAnalystCache, NoAnalystCache>();
        services.AddSingleton<ILlmGateway, LlmGateway>();
        services.AddSingleton<AnalystService>();
        return services;
    }
}
