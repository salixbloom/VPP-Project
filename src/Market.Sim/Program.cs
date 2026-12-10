// Market.Sim: Market simulator. Stub in Phase 0/1 (PLAN.md 0.6).
//
// Behaviour comes later (PLAN.md 1.13). What it needs now is to come up healthy, because
// PLAN.md's Phase 0 exit criterion is "dotnet run --project src/AppHost brings everything up
// healthy" - a stub that exits immediately would make the AppHost report a crashed resource.
using Microsoft.AspNetCore.Builder;
using ServiceDefaults;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults("market-sim");

WebApplication app = builder.Build();
app.MapDefaultEndpoints();

await app.RunAsync().ConfigureAwait(false);
