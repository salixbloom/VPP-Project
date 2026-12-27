// AppHost: Aspire orchestration (PLAN.md 0.6).
//
// Brings up the containers the system depends on plus the four services, so that
// "dotnet run --project src/AppHost brings everything up healthy" - PLAN.md's Phase 0 exit
// criterion - is a single command.
//
// Needs a running container runtime. Decision 0012 keeps every non-.NET dependency in a container,
// which is what makes this file the whole environment definition.
using Aspire.Hosting;

IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

// Named once so the container declaration and its consumers cannot disagree about it.
const string MqttEndpointName = "mqtt";

// The readiness endpoint ServiceDefaults maps on every service (decision 0033). Aspire does NOT
// health-check a project resource unless it is told how to: without WithHttpHealthCheck every
// service went straight Running -> Ready and the AppHost log said "Resource 'sim-host' has no
// health checks to monitor" for all four, plus mosquitto. Only timescale and telemetry were
// actually monitored, because Aspire's PostgreSQL integration registers their checks for you.
//
// That made PLAN.md's exit criterion - "brings everything up healthy" - unenforced rather than
// false: the services genuinely do answer Healthy on /health and /alive when polled by hand, so
// the criterion held, but nothing in the orchestration asserted it and a service that came up
// broken would still have reached Ready. Found by reading the AppHost's own log while verifying
// the criterion, not by any test.
//
// PROBED, because a health check nobody has seen fail is not known to fail: pointing this
// constant at a path that does not exist, the four services never reach Ready at all, while
// mosquitto, timescale, telemetry and Aspire's own dashboard still do - which is exactly the set
// that has no HTTP check of its own. With "/health" all eight reach Ready and nothing reports
// unhealthy. So this gate bites, and it did not before.
const string HealthPath = "/health";

// Each service declares an HTTP endpoint with no fixed port, so Aspire assigns a free one and
// injects ASPNETCORE_URLS. Without a declared endpoint Aspire injects nothing, every service
// falls back to Kestrel's default port, and all four fight over it - which is how this first
// failed: "Failed to bind to address http://127.0.0.1:5000: address already in use".

// Aspire 17 replaced the generic AddProject<Projects.X>() with AddDotnetProject(name, path): there
// is no longer a generated Projects.* type per referenced project. Paths are relative to this
// project directory and are therefore checked at run time, not compile time - hence the test in
// tests/EndToEnd.Tests that every path here resolves, which a typo would otherwise only reveal
// when the AppHost was run by hand.
const string SimHostProject = "../Sim.Host/Sim.Host.csproj";
const string VppIngestProject = "../Vpp.Ingest/Vpp.Ingest.csproj";
const string MarketSimProject = "../Market.Sim/Market.Sim.csproj";
const string DashboardProject = "../Dashboard/Dashboard.csproj";

// ---------------------------------------------------------------------------------------------
// Infrastructure
// ---------------------------------------------------------------------------------------------

// The MQTT broker every device and service talks through (decision 0005's topic layout).
// Pinned to a concrete minor version rather than `latest`: an orchestration that silently changes
// broker version between runs would undermine the reproducibility the container boundary is for.
IResourceBuilder<ContainerResource> mosquitto = builder
    .AddContainer("mosquitto", "eclipse-mosquitto", "2.0")
    .WithBindMount("mosquitto/mosquitto.conf", "/mosquitto/config/mosquitto.conf", isReadOnly: true)
    .WithEndpoint(port: 1883, targetPort: 1883, name: MqttEndpointName, scheme: "tcp");

EndpointReference mqtt = mosquitto.GetEndpoint(MqttEndpointName);

// Telemetry storage (PLAN.md Phase 2). Declared now because 0.6 asks for it in the AppHost, and
// standing it up early proves the container works before anything depends on it.
//
// TimescaleDB is PostgreSQL plus an extension, so Aspire's PostgreSQL integration manages it with
// the image swapped - that keeps the connection-string and health-check behaviour Aspire provides.
//
// Deliberately NO data volume. Phase 0 stores nothing durable, so there is nothing to keep, and a
// volume that outlives a run leaks state between runs - the same reason the broker has
// persistence off. Phase 2 can add one together with an explicit migration step.
//
// Aspire creates the "telemetry" database itself from a default CREATE DATABASE script. Its health
// check polls before that script has run, so the container logs a few
// 'FATAL: database "telemetry" does not exist' lines on every startup. That is startup noise, not
// a fault: the end-to-end fixture waits for this resource to report healthy and does reach it.
IResourceBuilder<PostgresDatabaseResource> telemetryDb = builder
    .AddPostgres("timescale")
    .WithImage("timescale/timescaledb", "2.17.2-pg17")
    .AddDatabase("telemetry");

// ---------------------------------------------------------------------------------------------
// Services
// ---------------------------------------------------------------------------------------------

// Publishes the stub TelemetryBatch each interval.
var simHost = builder.AddDotnetProject("sim-host", SimHostProject)
    .WithHttpEndpoint()
    .WithHttpHealthCheck(HealthPath)
    .WithEnvironment("MQTT_BROKER_HOST", mqtt.Property(EndpointProperty.Host))
    .WithEnvironment("MQTT_BROKER_PORT", mqtt.Property(EndpointProperty.Port))
    // The dashboard outlives the scenario, so its controls and health views need this host to as
    // well (decision 0078).
    .WithEnvironment("SIM_HOLD_WHEN_COMPLETE", "true")
    .WaitFor(mosquitto);

ForwardConfiguration(simHost, "SIM_SCENARIO_PATH", "SIM_CITY_PATH", "SIM_GRID_PATH");

// Receives it. The VPP side: messages only, no simulation types (PLAN.md 0.1, decision 0033).
var vppIngest = builder.AddDotnetProject("vpp-ingest", VppIngestProject)
    .WithHttpEndpoint()
    .WithHttpHealthCheck(HealthPath)
    .WithEnvironment("MQTT_BROKER_HOST", mqtt.Property(EndpointProperty.Host))
    .WithEnvironment("MQTT_BROKER_PORT", mqtt.Property(EndpointProperty.Port))
    .WithReference(telemetryDb)
    .WaitFor(mosquitto)
    .WaitFor(telemetryDb);

// Start simulation only after the ingest subscribers have completed their MQTT
// subscriptions. A healthy HTTP socket alone would drop the first city ticks.
simHost.WaitFor(vppIngest);

ForwardConfiguration(vppIngest, "RULES_PROFILE", "DISPATCH_SCHEDULE_PATH", "GRID_NOTICE_PATH", "TELEMETRY_STORAGE");

// Market.Sim owns the settlement ledger and can settle completed capacity dispatch events
// against the durable home meters provided by ingest.
var marketSim = builder.AddDotnetProject("market-sim", MarketSimProject)
    .WithHttpEndpoint()
    .WithHttpHealthCheck(HealthPath)
    .WithEnvironment("MQTT_BROKER_HOST", mqtt.Property(EndpointProperty.Host))
    .WithEnvironment("MQTT_BROKER_PORT", mqtt.Property(EndpointProperty.Port))
    .WithReference(telemetryDb)
    .WithReference(vppIngest)
    .WaitFor(mosquitto)
    .WaitFor(telemetryDb)
    .WaitFor(vppIngest);

ForwardConfiguration(marketSim, "LIVE_CAPACITY_SETTLEMENT", "CAPACITY_PRICE_USD_PER_MW_DAY",
    "CAPACITY_SHORTFALL_USD_PER_KW", "CUSTOMER_SHARE_PERCENT", "LIVE_MARKET_PRODUCT",
    "MARKET_DURATION_SECONDS", "MARKET_LIMIT_KW", "MARKET_MAX_CALLS", "MARKET_SAFETY_MARGIN",
    "MARKET_ENERGY_PRICE", "MARKET_REALTIME_PRICE", "MARKET_RESERVES_PRICE", "UTILITY_EVENT_RATE", "UTILITY_PEAK_KW");

// PLAN-phase2.md 4: the dashboard polls these three over HTTP (decision 0069) rather than
// subscribing to MQTT itself - it is an operator view, not another VPP-side message consumer, so
// decision 0033's carve-out for infrastructure-only Vpp.* dependencies does not need to stretch
// to cover it. WithReference injects the services__<name>__http__0-shaped config each one's HTTP
// endpoint resolves to, which Dashboard reads directly (no Microsoft.Extensions.ServiceDiscovery
// dependency needed for three fixed, known names).
// ASPNETCORE_ENVIRONMENT=Development, forced rather than left at the default Production: found
// by direct reproduction (decision 0071), not guessed - in Production, Dashboard's Blazor Server
// circuit never issues even the "/_blazor/negotiate" request, so every interactive view (the map,
// pause/resume, replay) stays frozen on its static prerendered defaults forever, with no
// exception anywhere to explain why. ServiceDefaults.MapDefaultEndpoints already documents this
// project's own stance - "this project never runs outside a developer machine or CI" - so this
// does not weaken anything a real deployment would depend on.
builder.AddDotnetProject("dashboard", DashboardProject)
    .WithHttpEndpoint()
    .WithHttpHealthCheck(HealthPath)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithReference(simHost)
    .WithReference(vppIngest)
    .WithReference(marketSim)
    .WithReference(telemetryDb)
    .WaitFor(simHost)
    .WaitFor(vppIngest)
    .WaitFor(marketSim)
    .WithExternalHttpEndpoints();

await builder.Build().RunAsync().ConfigureAwait(false);

// Passes on the settings that are set; an unset one leaves the service its own default.
void ForwardConfiguration<TResource>(IResourceBuilder<TResource> service, params string[] keys)
    where TResource : IResourceWithEnvironment
{
    foreach (string key in keys)
    {
        if (builder.Configuration[key] is { Length: > 0 } value)
        {
            service.WithEnvironment(key, value);
        }
    }
}
