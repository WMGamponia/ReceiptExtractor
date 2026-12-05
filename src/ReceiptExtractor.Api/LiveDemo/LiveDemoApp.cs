using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using ReceiptExtractor.Api.Extraction;

namespace ReceiptExtractor.Api.LiveDemo;

/// <summary>
/// The live demo (scripts/live-demo.ps1): a separate, minimal app that only reads photos and answers questions about
/// the receipts a visitor posts, for the demo site, through Tailscale Funnel. It registers no database, no storage and
/// no analyst files, so nothing a visitor sends can be kept.
/// See docs/superpowers/specs/2026-09-28-live-demo-design.md and 2026-12-05-live-analyst-design.md.
/// </summary>
public static class LiveDemoApp
{
    /// <summary>True when started with --LiveDemo:Enabled=true (or the LiveDemo__Enabled environment variable).</summary>
    public static bool IsRequested(string[] args) =>
        new ConfigurationBuilder().AddEnvironmentVariables().AddCommandLine(args).Build().GetValue<bool>("LiveDemo:Enabled");

    /// <param name="contentRoot">Where appsettings.json is (default: next to the app's code). Tests pass an empty folder.</param>
    /// <param name="configure">Tests: swap services (e.g. a fake extractor) and use a test server.</param>
    public static WebApplication Build(string[] args, string? contentRoot = null, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = contentRoot ?? AppContext.BaseDirectory,
        });
        var options = builder.Configuration.GetSection("LiveDemo").Get<LiveDemoOptions>() ?? new();

        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss ";
        });
        builder.Services.AddProblemDetails();
        builder.Services.Configure<LiveDemoOptions>(builder.Configuration.GetSection("LiveDemo"));
        builder.Services.AddOllamaExtractor(builder.Configuration);
        builder.Services.AddSingleton<ReadGate>();
        builder.Services.AddSingleton<VisitorLimits>();
        builder.Services.AddSingleton<IdleWatch>();
        builder.Services.AddSingleton<LiveStatusReporter>();
        builder.Services.AddHostedService<LiveIdleStop>();
        builder.Services.AddLiveAnalyst(builder.Configuration);
        builder.Services.AddSingleton(new LiveControlIo(Console.In, Console.Out));
        if (options.Control)
            builder.Services.AddHostedService<LiveControl>();

        // Funnel hands us requests from this PC: trust its X-Forwarded-For (from loopback only, the default).
        builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor);
        builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(options.AllowedOrigin).WithMethods("GET", "POST")
            .WithHeaders("content-type"))); // questions are JSON, which needs a preflight (photos are a form, which doesn't)
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Before a photo is taken in: at most one being read, MaxWaiting waiting and one more on its way, so the
            // photos held in memory stay few. The rest are told it's busy without being uploaded.
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
                HttpMethods.IsPost(http.Request.Method) && http.Request.Path == "/api/extract"
                    ? RateLimitPartition.GetConcurrencyLimiter("uploads",
                        _ => new ConcurrencyLimiterOptions { PermitLimit = options.MaxWaiting + 2, QueueLimit = 0 })
                    : RateLimitPartition.GetNoLimiter("other"));
            // Only the upload limiter is left here: the hourly limits per visitor are VisitorLimits (below).
            o.OnRejected = (context, _) => new ValueTask(
                Results.Problem(LiveDemoEndpoints.Busy, statusCode: StatusCodes.Status503ServiceUnavailable)
                    .ExecuteAsync(context.HttpContext));
        });

        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseForwardedHeaders();
        app.UseCors();
        // A photo or question arriving (refused ones too) is someone using the demo; /api/live is just a tab open.
        app.Use(async (http, next) =>
        {
            var work = HttpMethods.IsPost(http.Request.Method)
                && (http.Request.Path == "/api/extract" || http.Request.Path == LiveDemoEndpoints.AskPath);
            if (work)
                http.RequestServices.GetRequiredService<IdleWatch>().Touch();
            try
            {
                await next(http);
            }
            finally
            {
                if (work)
                    http.RequestServices.GetRequiredService<LiveStatusReporter>().Write();
            }
        });
        app.UseRateLimiter();
        // The visitor's hourly limit, before the handler takes in the photo or question (after the "busy" upload
        // limiter, so a busy refusal doesn't use up a visitor's count).
        app.Use(async (http, next) =>
        {
            if (http.GetEndpoint()?.Metadata.GetMetadata<VisitorLimit>() is { } limit
                && !http.RequestServices.GetRequiredService<VisitorLimits>()
                    .TryTake(http.Connection.RemoteIpAddress?.ToString() ?? "unknown", limit.Kind))
            {
                await Results.Problem(limit.Kind == ReadGate.Work.Question
                        ? LiveDemoEndpoints.QuestionLimit(options.QuestionsPerVisitorPerHour)
                        : LiveDemoEndpoints.OverLimit(options.PerVisitorPerHour),
                    statusCode: StatusCodes.Status429TooManyRequests).ExecuteAsync(http);
                return;
            }
            await next(http);
        });
        app.Use((http, next) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return next(http);
        });
        app.MapLiveDemoEndpoints();

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var model = app.Services.GetRequiredService<IOptions<OllamaOptions>>().Value.Model;
            Console.WriteLine();
            Console.WriteLine($"  Live demo: reading photos with {model}, at most {options.Budget}, and answering at most " +
                $"{options.QuestionBudget} questions; stops at {DateTime.Now + options.StopAfter:HH:mm}" +
                (options.IdleStop > TimeSpan.Zero ? $", or after {options.IdleStop.TotalMinutes:0.#} minutes with nobody using it." : "."));
            Console.WriteLine();

            app.Services.GetRequiredService<IdleWatch>().Touch(); // the quiet time counts from the start
            app.Services.GetRequiredService<LiveStatusReporter>().Write();

            var stop = new Timer(_ => app.Lifetime.StopApplication(), null, options.StopAfter, Timeout.InfiniteTimeSpan);
            app.Lifetime.ApplicationStopping.Register(stop.Dispose);
        });

        return app;
    }
}
