// Market.Sim: Market simulator. Stub in Phase 0/1 (PLAN.md 0.6); PLAN-phase2.md 3.6 adds the
// settlement ledger's real, durable storage; 4 adds reading it back for the dashboard's Money
// view. Still no live MQTT bidding loop, which stays deferred to a later increment the same way
// every Phase 3 engine's own host wiring has been (decision 0066).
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
builder.Services.AddSingleton<ISettlementLedger>(
    services => new TimescaleSettlementLedger(services.GetRequiredService<NpgsqlDataSource>()));
builder.Services.AddSingleton<ISettlementLedgerReader>(
    services => new TimescaleSettlementLedgerReader(services.GetRequiredService<NpgsqlDataSource>()));

WebApplication app = builder.Build();
app.MapDefaultEndpoints();

NpgsqlDataSource dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
await LedgerSchema.EnsureCreatedAsync(dataSource, CancellationToken.None).ConfigureAwait(false);

// PLAN-phase2.md 4's Money view.
app.MapGet("/ledger", async (long from, long to, ISettlementLedgerReader reader, CancellationToken ct) =>
    Results.Json(await reader.ReadAsync(from, to, ct).ConfigureAwait(false)));

await app.RunAsync().ConfigureAwait(false);
