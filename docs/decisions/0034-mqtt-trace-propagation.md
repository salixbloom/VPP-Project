# 0034. Trace context is propagated over MQTT explicitly, with a named propagator

- **Status:** Accepted
- **Date:** 2026-12-09

## Context

`PLAN.md` 0.6 asks for an end-to-end test proving "a trace spans sim publish → ingest receive".
Writing it surfaced two things that were assumed rather than true.

**MQTT carries no trace context.** Over HTTP, ASP.NET instrumentation reads `traceparent` from the
request headers and the consumer span joins the producer's trace with no application code involved.
MQTT has no such convention: a published payload arrives at the subscriber with nothing linking it
to the publisher's activity. A first draft of `TelemetryPublisher` carried a comment claiming "the
trace context rides on the MQTT message", which was simply wrong - the assertion `PLAN.md` asks for
was unsatisfiable, not merely unproven.

**`Propagators.DefaultTextMapPropagator` is a no-op until the OpenTelemetry SDK replaces it.**
The first implementation injected through that global. It silently wrote nothing: no fields on the
message, every receive starting its own trace, and no error anywhere. Inside the services it would
have happened to work, because `AddServiceDefaults` initialises the SDK first - so the bug would
have been invisible until some future reordering of startup broke it. The integration test caught
it because a bare test process never initialises the SDK.

## Decision

1. **Propagate explicitly.** `Sim.Host` injects the W3C trace context into MQTT 5 **user
   properties**; `Vpp.Ingest` extracts it and starts its receive activity with that context as
   parent. Both sides pin `MqttProtocolVersion.V500`: user properties do not exist in MQTT 3.1.1,
   so falling back would silently break propagation.

2. **Name the propagator.** `ServiceDefaults.TraceContextCarrier` holds its own
   `CompositeTextMapPropagator` of `TraceContextPropagator` + `BaggagePropagator` - the same pair
   the SDK installs by default - instead of reading the mutable global. Behaviour matches a
   correctly initialised host, but it cannot degrade to a no-op depending on initialisation order.

3. **Keep the carrier transport-agnostic.** `Inject`/`Extract` work over a string dictionary, not an
   MQTT type, so `ServiceDefaults` needs no broker dependency and stays the cross-cutting
   infrastructure that [0033](0033-servicedefaults-carve-out.md) justifies sharing with the VPP
   side.

## Consequences

- Absent context degrades to a root span rather than an error, which is the right behaviour for an
  un-instrumented publisher - but it is also indistinguishable from broken propagation at runtime.
  That is why the tests assert on the parent span id, not merely that a span exists.
- The end-to-end assertion works by comparing ids the two services report over HTTP
  (`/published` and `/stats`), because each runs in its own process and neither can see the other's
  activities. Those endpoints exist for that test; they are diagnostics, not product surface.
- `PooledMessage` cannot cross the `await` of an async publish - it is a `ref struct`, and the
  compiler rejects it (CS4007), exactly as [0030](0030-protobuf-contracts.md) intended. The payload
  is therefore copied to a heap array before publishing, so **the pooled serializer buys nothing on
  the MQTT path**. Pooling pays off where batches are built synchronously (`PLAN.md` 1.11), not at
  the broker boundary. Worth knowing before optimising the wrong end.

## Enforcement

- `tests/Integration.Tests/MqttRoundTripTests.cs` -
  `Trace_context_survives_the_broker_and_links_publish_to_receive` runs against a real Mosquitto
  container, because whether user properties survive a broker hop is not answerable in process. It
  registers an `ActivityListener` first: without a listener `StartActivity` returns null and the
  assertions would pass vacuously.
- `tests/EndToEnd.Tests/PipelineTests.cs` - `A_trace_spans_sim_publish_to_ingest_receive` asserts
  ingest's trace id and parent span id match a batch the sim reported publishing, and rejects
  all-zero ids, which is what an absent context decodes to.
