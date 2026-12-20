# 0066. Settlement ledger: append-only by interface shape, real Avista retail rate

Status: Accepted
Date: 2026-12-20

## Context

`PLAN-phase2.md` 3.6 asks for an append-only settlement ledger (device, service, interval,
amount), a customer/VPP revenue split, a net-metering flag paid at the real EIA-861 retail rate,
a check that a net-metered device is never paid wholesale energy twice, and durability across a
restart mid-interval.

## Decision

**`ISettlementLedger` has exactly one method, `AppendAsync`.** "No code path updates or deletes
ledger rows" is enforced by the interface's own shape rather than a convention every
implementation has to remember - there is no `UpdateAsync`/`DeleteAsync` to call, checked
directly by a reflection test over the interface's members.

**`LedgerEntry.Service` is a plain string (`LedgerServices.DayAheadEnergy`/`.../.../`), not
`Contracts.V1.MarketProduct`.** The same reasoning decision 0063 already gave
`UtilityEventPayment`: the ledger needs to be able to name things that are not one of the four
wholesale products at all, and a `MarketProduct`-typed field would foreclose that even though
nothing currently writes a non-wholesale entry.

**A net-metered device's wholesale energy entry is never written at all - not written as zero,
not redirected to a retail-rate entry in the same ledger.** A net-metered device's excess
generation is already credited through its ordinary utility bill, entirely outside this
solution; writing a second entry here (even a retail-rate one) would be exactly the double
payment 3.6's own test exists to catch. `NetMeteringRule.IsPayable(netMetered, product)` is the
gate, checked before a `LedgerEntry` is ever constructed. `NetMeteringRule.RetailCreditUsd` is a
separate, explicitly informational calculation - what that existing retail credit is worth - that
returns a plain `decimal`, never a `LedgerEntry`, so it can never accidentally end up written to
the wholesale ledger it is not part of.

**The retail rate is real, not a configured placeholder**: `data/eia861.py`, matching
`data/pjm.py`'s established convention (pinned SHA-256, stdlib-only `zipfile`/`ElementTree`
parsing, no third-party XLSX dependency), downloads EIA-861's genuinely public "Sales to Ultimate
Customers" annual archive and computes Avista Corp's actual 2025 Washington residential bundled
rate: $384,862,100 revenue over 2,718,096,000 kWh sold, $0.141593/kWh. Fetched and verified this
session the same way decision 0061 verified PJM's capacity data - no fabricated number stands in
where a real, public one was available to compute instead.

**`RevenueSplit.Split` gives the VPP the exact remainder, not a separately rounded percentage.**
`vppShare = total - customerShare` rather than `total * (100 - percent) / 100`, so the two shares
always sum back to the original total exactly - "money conservation, every interval, exactly"
(3.6's own `Financial` test) applies to this one function's own arithmetic, not only to the
ledger as a whole.

**The real, durable ledger storage lives in `Market.Sim`, not in `Vpp.Settlement`.** `LedgerEntry`/
`RevenueSplit`/`NetMeteringRule`/`ISettlementLedger` are pure types with no infrastructure
dependency at all; `Market.Sim.Storage.TimescaleSettlementLedger` is the first real
implementation, in the same Postgres instance telemetry and meters already use (one more table,
not a new AppHost database resource) - mirroring `Vpp.Ingest.Storage.TimescaleTelemetryStore`'s
own upsert-with-`ON CONFLICT DO NOTHING` shape for the identical reason: a restart mid-interval
that recomputes and re-appends the same entry must never create a duplicate row. This is also
why `Market.Sim`'s `Program.cs` now actually constructs an `NpgsqlDataSource` and ensures the
ledger schema at startup, rather than staying the health-check-only stub it was before - a
storage type nothing ever constructs is dead code (CA1812 caught this directly, not by
inspection), and `Vpp.Settlement`'s own architecture bar forbids it from owning that
infrastructure itself.

**"Restart mid-interval leaves no duplicate or missing entries" is tested as a fresh store
instance against the same connection, not a killed process.** The same honest substitution
`IngestStorageTests` already uses for telemetry: a real process restart cannot be exercised by an
xunit test, but a second `TimescaleSettlementLedger` instance re-appending the identical entry is
the faithful analogue, and it is what the idempotent `ON CONFLICT DO NOTHING` upsert is actually
for.

## Consequences

- `AppHost` now gives `market-sim` a reference to the `telemetry` Postgres resource it did not
  have before. `Market.Sim` otherwise remains the Phase-0/1 stub in every other respect - no MQTT
  subscriptions, no bidding loop - that live-host wiring is still deferred, consistent with every
  other Phase 3 engine.
- A future product beyond the four wholesale ones (if one is ever added) has a direct precedent
  for its own `LedgerServices` constant rather than forcing `MarketProduct` to grow a non-wholesale
  value.
