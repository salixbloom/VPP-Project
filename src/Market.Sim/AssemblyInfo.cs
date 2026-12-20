using System.Runtime.CompilerServices;

// Market.Sim's types are internal because CA1515 is correct for an application assembly.
// Integration.Tests exercises the real Timescale-backed settlement ledger and its schema
// (TimescaleSettlementLedger, LedgerSchema), which are internal for the same reason decision
// 0053 already gave Vpp.Ingest's own storage types.
[assembly: InternalsVisibleTo("Integration.Tests")]
