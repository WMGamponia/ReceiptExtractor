using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Analyst;
using ReceiptExtractor.Api.Extraction;
using ReceiptExtractor.Api.LiveDemo;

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
    public void Tier_on_the_photo_model_loads_it_like_the_photo_reader()
    {
        // Same context size and keep-alive as OllamaExtractor, or Ollama reloads the model on every switch.
        var options = Options(new() { ["Ollama:ContextLength"] = "6000", ["Ollama:KeepAlive"] = "7m" });

        Assert.Equal((6000, "7m"), (options.Local.ContextLength, options.Local.KeepAlive));
        Assert.Equal((null, null), (options.LocalLarge.ContextLength, options.LocalLarge.KeepAlive));
        Assert.Equal((null, null), (options.Judge.ContextLength, options.Judge.KeepAlive));
    }

    [Fact]
    public void Defaults_match_the_photo_reader()
    {
        var options = Options(new());
        var ollama = new OllamaOptions();

        Assert.Equal((ollama.ContextLength, ollama.KeepAlive), (options.Local.ContextLength, options.Local.KeepAlive));
    }

    [Fact]
    public void Live_demo_analyst_loads_the_photo_model_like_the_photo_reader()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ollama:ContextLength"] = "6000", ["Ollama:KeepAlive"] = "7m",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOllamaExtractor(config);
        services.AddLiveAnalyst(config);
        using var provider = services.BuildServiceProvider();

        var local = provider.GetRequiredService<IOptions<AnalystOptions>>().Value.Local;

        Assert.Equal((6000, "7m"), (local.ContextLength, local.KeepAlive));
    }

    [Fact]
    public void Tier_on_another_model_or_a_cloud_keeps_ollama_defaults()
    {
        var other = Options(new() { ["Analyst:Local:Model"] = "y" });
        Assert.Equal((null, null), (other.Local.ContextLength, other.Local.KeepAlive));

        var cloud = Options(new()
        {
            ["Analyst:Local:Provider"] = "cloudco", ["Analyst:Local:BaseUrl"] = "https://cloud.example/v1",
        });
        Assert.Equal((null, null), (cloud.Local.ContextLength, cloud.Local.KeepAlive));
    }

    [Fact]
    public void Explicit_tier_context_length_wins()
    {
        var options = Options(new() { ["Analyst:Local:ContextLength"] = "16384", ["Analyst:Local:KeepAlive"] = "1h" });

        Assert.Equal((16384, "1h"), (options.Local.ContextLength, options.Local.KeepAlive));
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
        Assert.Same(provider.GetRequiredService<AnalystCache>(), provider.GetRequiredService<AnalystCache>());
        Assert.Same(provider.GetRequiredService<LlmGateway>(), provider.GetRequiredService<ILlmGateway>());
    }

    [Fact]
    public void Large_tier_follows_ollama_base_url()
    {
        var options = Options(new() { ["Ollama:BaseUrl"] = "http://h:1" });

        Assert.Equal(("qwen3:14b", "http://h:1/v1", "none"),
            (options.LocalLarge.Model, options.LocalLarge.BaseUrl, options.LocalLarge.ReasoningEffort));
    }

    [Fact]
    public void Large_tier_defaults_match_appsettings()
    {
        var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "appsettings.json"))).RootElement.GetProperty("Analyst");
        var defaults = new AnalystOptions().LocalLarge;

        var large = json.GetProperty("LocalLarge");
        Assert.Equal(defaults.Model, large.GetProperty("Model").GetString());
        Assert.Equal(defaults.ReasoningEffort, large.GetProperty("ReasoningEffort").GetString());
        Assert.Equal(defaults.TimeoutSeconds, large.GetProperty("TimeoutSeconds").GetInt32());
        // No Routing list in appsettings: config lists merge by index, so a user's shorter list could never replace it.
        Assert.False(json.TryGetProperty("Routing", out _));
    }

    [Fact]
    public void Routing_defaults_to_local_then_large()
    {
        Assert.Equal(["local", "local-large"], Options(new()).Routing);
        Assert.Equal(["local-large"], Options(new() { ["Analyst:Routing:0"] = "local-large" }).Routing);
        Assert.Equal(["local"], Options(new() { ["Analyst:Routing:0"] = "local" }).Routing);
    }

    public static TheoryData<string, string> BadSettings => new()
    {
        { "Analyst:Local:BaseUrl", "not a url" },
        { "Analyst:LocalLarge:Model", " " },
        { "Analyst:Local:TimeoutSeconds", "0" },
        { "Analyst:LocalLarge:TimeoutSeconds", "601" },
        { "Analyst:Routing:0", "cloud" },
        { "Analyst:Routing:1", "local" }, // with the default first entry below: a duplicate
    };

    [Theory]
    [MemberData(nameof(BadSettings))]
    public void Bad_tier_settings_fail_at_startup(string key, string value)
    {
        var settings = new Dictionary<string, string?> { [key] = value };
        if (key == "Analyst:Routing:1") settings["Analyst:Routing:0"] = "local";

        Assert.Throws<OptionsValidationException>(() => Options(settings));
    }
}
