using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ServiceDefaults;

/// <summary>
/// Cross-cutting service configuration: OpenTelemetry traces and metrics, health checks and
/// structured logging (<c>PLAN.md</c> 0.6).
/// <para>
/// Record 0033 permits every service to use this, including <c>Vpp.Ingest</c>. It carries no
/// simulation types and no knowledge of the model - only infrastructure - which is what keeps the
/// VPP side blind to the simulation while still sharing telemetry wiring.
/// </para>
/// </summary>
public static class ServiceDefaultsExtensions
{
    /// <summary>Health-check tag for checks that decide whether the process is alive at all.</summary>
    public const string LiveTag = "live";

    /// <summary>Where every service reports its own <see cref="StageTimings"/>.</summary>
    public const string ProfilePath = "/profile";

    private const string HealthPath = "/health";
    private const string AlivePath = "/alive";

    /// <summary>
    /// Adds telemetry, health checks and structured logging. Call once at startup, before the
    /// service adds anything of its own.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceName">
    /// The name this service reports as in traces and metrics. Explicit rather than derived from
    /// the assembly, so a rename cannot silently fragment a dashboard's history.
    /// </param>
    public static THostBuilder AddServiceDefaults<THostBuilder>(
        this THostBuilder builder, string serviceName)
        where THostBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithMetrics(metrics => metrics
                .AddRuntimeInstrumentation()
                .AddAspNetCoreInstrumentation()
                // Both meters are declared here rather than in the services, so a service cannot
                // emit metrics the collector is not listening for.
                .AddMeter(TelemetryNames.SimMeter)
                .AddMeter(TelemetryNames.VppMeter))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddSource(TelemetryNames.SimActivitySource)
                .AddSource(TelemetryNames.VppActivitySource));

        // The OTLP exporter is only wired when an endpoint is configured. Aspire injects
        // OTEL_EXPORTER_OTLP_ENDPOINT; outside Aspire there is nothing listening, and an exporter
        // retrying against a dead endpoint produces noise that looks like a fault.
        if (!string.IsNullOrWhiteSpace(
                builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        builder.Services
            .AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: [LiveTag]);

        return builder;
    }

    /// <summary>
    /// Maps the health endpoints. <c>PLAN.md</c> 0.6's end-to-end test waits for health before
    /// asserting anything, and Aspire's own resource readiness uses these, so they are what makes
    /// "bring everything up healthy" a checkable claim rather than a hope.
    /// </summary>
    /// <remarks>
    /// Both endpoints are mapped unconditionally, including outside Development. Aspire's standard
    /// template restricts them to Development because exposing health detail publicly is a
    /// disclosure risk; that caveat is noted here and deliberately not applied, because this
    /// project never runs outside a developer machine or CI, and a health endpoint that vanishes in
    /// Release would make the end-to-end test pass or fail depending on configuration. Revisit if
    /// anything here is ever exposed to a network that is not a developer's own.
    /// </remarks>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Decision 0087: every request by route, except the measuring itself, open sockets and files.
        app.Use(static async (context, next) =>
        {
            if (context.WebSockets.IsWebSocketRequest
                || (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText is not { } route
                || route is ProfilePath or HealthPath or AlivePath || route.Contains('.', StringComparison.Ordinal))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            using (StageTimings.Stage($"http/{context.Request.Method} {route}").Measure())
            {
                await next(context).ConfigureAwait(false);
            }
        });
        app.MapGet(ProfilePath, () => Results.Json(StageTimings.Snapshot()));

        // All checks must pass for the service to be considered ready.
        app.MapHealthChecks(HealthPath);

        // Only the liveness-tagged checks: "the process is up", not "it can do its job".
        app.MapHealthChecks(AlivePath, new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(LiveTag),
        });

        return app;
    }
}

/// <summary>
/// The names used for activity sources and meters, in one place so publisher and collector cannot
/// disagree about them. A typo here is invisible at runtime - telemetry simply never appears -
/// which is why they are constants rather than literals at call sites.
/// </summary>
public static class TelemetryNames
{
    /// <summary>Activity source for the simulation side.</summary>
    public const string SimActivitySource = "SpokaneVpp.Sim";

    /// <summary>Activity source for the VPP side.</summary>
    public const string VppActivitySource = "SpokaneVpp.Vpp";

    /// <summary>Meter for the simulation side.</summary>
    public const string SimMeter = "SpokaneVpp.Sim";

    /// <summary>Meter for the VPP side.</summary>
    public const string VppMeter = "SpokaneVpp.Vpp";
}
