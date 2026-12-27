// Market.Sim: Market simulator. Stub in Phase 0/1 (PLAN.md 0.6); PLAN-phase2.md 3.6 adds the
// settlement ledger's real, durable storage. Phase 4 adds live settlement of measured,
// scheduled capacity calls and the operator ledger view.
using Market.Sim;
using Market.Sim.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ServiceDefaults;
using Vpp.Settlement;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("market-sim");

string telemetryDbConnectionString = builder.Configuration.GetConnectionString("telemetry")
    ?? throw new InvalidOperationException(
        "Missing ConnectionStrings:telemetry - the AppHost must reference the 'telemetry' database.");

// The settlement ledger lives in the same Postgres instance as telemetry and meters (decision
// 0053's "separate tables, not separate databases" shape), not a dedicated database resource -
// one more table costs nothing a new AppHost resource would not.
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(telemetryDbConnectionString));
builder.Services.AddSingleton<TimescaleSettlementLedger>();
builder.Services.AddSingleton<ISettlementLedger>(services => services.GetRequiredService<TimescaleSettlementLedger>());
builder.Services.AddSingleton<ISettlementLedgerReader>(
    services => new TimescaleSettlementLedgerReader(services.GetRequiredService<NpgsqlDataSource>()));
CapacitySettlementSettings settlementSettings = CapacitySettlementSettings.Read(builder.Configuration);
LiveMarketSettings marketSettings = LiveMarketSettings.Read(builder.Configuration, settlementSettings);
if (marketSettings.Enabled)
{
    settlementSettings = settlementSettings with { Enabled = true };
}
builder.Services.AddSingleton(settlementSettings);
builder.Services.AddSingleton(marketSettings);
builder.Services.AddHttpClient();
if (settlementSettings.Enabled)
{
    string ingestAddress = builder.Configuration["services:vpp-ingest:http:0"]
        ?? throw new InvalidOperationException("Live settlement requires the vpp-ingest service reference.");
    builder.Services.AddHttpClient(HttpClientNames.Ingest, client => client.BaseAddress = new Uri(ingestAddress));
}

builder.Services.AddSingleton<LiveCapacitySettlement>();
builder.Services.AddHostedService(services => services.GetRequiredService<LiveCapacitySettlement>());
builder.Services.AddHostedService<LiveMarketPlanner>();

WebApplication app = builder.Build();
app.MapDefaultEndpoints();

NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
await LedgerSchema.EnsureCreatedAsync(dataSource, CancellationToken.None).ConfigureAwait(false);

// PLAN-phase2.md 4's Money view.
app.MapGet("/ledger", async (long from, long to, ISettlementLedgerReader reader, CancellationToken ct) =>
    Results.Json(await reader.ReadAsync(from, to, ct).ConfigureAwait(false)));
app.MapGet("/settlement/status", (LiveCapacitySettlement settlement) => Results.Json(settlement.Status));

await app.RunAsync().ConfigureAwait(false);
