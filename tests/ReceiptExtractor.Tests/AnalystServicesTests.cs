using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Extraction;

namespace ReceiptExtractor.Tests;

/// <summary>How the app registers the analyst's gateway and where its settings come from.</summary>
public sealed class AnalystServicesTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings, string dataRoot = "C:/data")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOllamaExtractor(config);
        services.AddAnalyst(config, dataRoot);
        return services.BuildServiceProvider();
    }

    private static AnalystOptions Options(Dictionary<string, string?> settings, string dataRoot = "C:/data")
    {
        using var provider = Build(settings, dataRoot);
        return provider.GetRequiredService<IOptions<AnalystOptions>>().Value;
    }

    [Fact]
    public void Local_tier_follows_ollama_settings()
    {
        var options = Options(new() { ["Ollama:Model"] = "x:1b", ["Ollama:BaseUrl"] = "http://h:1" });

        Assert.Equal(("x:1b", "http://h:1/v1"), (options.Local.Model, options.Local.BaseUrl));
    }

    [Fact]
    public void Ollama_base_url_with_a_trailing_slash_still_gives_v1()
    {
        var options = Options(new() { ["Ollama:BaseUrl"] = "http://h:1/" });

        Assert.Equal("http://h:1/v1", options.Local.BaseUrl);
    }

    [Fact]
    public void Explicit_local_settings_win()
    {
        var options = Options(new()
        {
            ["Ollama:Model"] = "x:1b", ["Analyst:Local:Model"] = "y", ["Analyst:Local:BaseUrl"] = "http://other/v1",
        });

        Assert.Equal(("y", "http://other/v1"), (options.Local.Model, options.Local.BaseUrl));
    }

    [Fact]
    public void Log_lives_in_the_data_folder()
    {
        var root = Path.GetTempPath();

        var options = Options(new(), root);

        Assert.Equal(Path.GetFullPath(Path.Combine(root, "analyst.db")), options.LogPath);
    }

    [Fact]
    public void Gateway_resolves()
    {
        using var provider = Build(new());

        Assert.NotNull(provider.GetRequiredService<LlmGateway>());
        Assert.Same(provider.GetRequiredService<LlmCallLog>(), provider.GetRequiredService<LlmCallLog>());
    }

    [Fact]
    public void Analyst_service_resolves()
    {
        using var provider = Build(new());

        Assert.NotNull(provider.GetRequiredService<AnalystService>());
        Assert.Same(provider.GetRequiredService<LlmGateway>(), provider.GetRequiredService<ILlmGateway>());
    }
}
