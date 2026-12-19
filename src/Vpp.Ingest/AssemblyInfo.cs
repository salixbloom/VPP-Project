using System.Runtime.CompilerServices;

// Vpp.Ingest's types are internal because CA1515 is correct for an application assembly.
// IngestState carries real logic - it folds batches so reported progress cannot go backwards when
// MQTT reorders at QoS 0 - so its test project is granted access rather than the types being made
// public purely for testing.
[assembly: InternalsVisibleTo("Vpp.Ingest.Tests")]

// Decision 0053: Integration.Tests exercises the real Timescale-backed stores and schema
// (ITelemetryStore, IMeterStore, TimescaleSchema), which are internal for the same CA1515 reason.
[assembly: InternalsVisibleTo("Integration.Tests")]
