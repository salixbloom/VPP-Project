using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace ServiceDefaults;

/// <summary>
/// Moves W3C trace context across a message boundary that does not carry it automatically.
/// <para>
/// This exists because MQTT has no notion of trace context: unlike HTTP, where ASP.NET
/// instrumentation reads <c>traceparent</c> from the request headers, a published MQTT payload
/// arrives at the subscriber with nothing linking it to the publisher's activity. Without explicit
/// propagation, a publish and the matching receive are two unrelated traces, and
/// <c>PLAN.md</c> 0.6's "a trace spans sim publish → ingest receive" cannot hold - the assertion
/// would be unsatisfiable rather than merely failing.
/// </para>
/// <para>
/// Kept transport-agnostic (a string dictionary, not an MQTT type) so <c>ServiceDefaults</c> stays
/// free of a broker dependency and remains the cross-cutting infrastructure that record 0033
/// justifies sharing with the VPP side.
/// </para>
/// </summary>
public static class TraceContextCarrier
{
    /// <summary>
    /// W3C trace context plus baggage, named explicitly rather than taken from
    /// <c>Propagators.DefaultTextMapPropagator</c>.
    /// <para>
    /// That global is a <i>no-op</i> until the OpenTelemetry SDK replaces it during
    /// initialisation. Reading it here would make propagation depend on whether the SDK had been
    /// configured before the first publish - and the failure is silent: injection writes no
    /// fields, every receive starts its own trace, and nothing logs a problem. The integration
    /// test caught exactly that. Naming the propagator removes the ordering dependency.
    /// </para>
    /// <para>
    /// This is the same pair the SDK installs by default, so behaviour matches a correctly
    /// initialised host; the difference is that it cannot silently degrade.
    /// </para>
    /// </summary>
    private static readonly TextMapPropagator Propagator = new CompositeTextMapPropagator(
    [
        new TraceContextPropagator(),
        new BaggagePropagator(),
    ]);

    /// <summary>
    /// Writes the current activity's trace context into <paramref name="carrier"/>, which the
    /// caller then attaches to the outgoing message (MQTT 5 user properties, headers, whatever the
    /// transport offers).
    /// </summary>
    /// <param name="carrier">Receives the propagation fields. Untouched if there is no activity.</param>
    public static void Inject(IDictionary<string, string> carrier)
    {
        ArgumentNullException.ThrowIfNull(carrier);

        Activity? activity = Activity.Current;
        if (activity is null)
        {
            return;
        }

        Propagator.Inject(
            new PropagationContext(activity.Context, Baggage.Current),
            carrier,
            static (dict, key, value) => dict[key] = value);
    }

    /// <summary>
    /// Reads trace context out of a received message's fields.
    /// </summary>
    /// <param name="carrier">The propagation fields from the incoming message.</param>
    /// <returns>
    /// The extracted context. When the carrier holds no trace context the result's
    /// <see cref="PropagationContext.ActivityContext"/> is default, and passing that to
    /// <see cref="ActivitySource.StartActivity(string, ActivityKind, ActivityContext, IEnumerable{KeyValuePair{string, object?}}?, IEnumerable{ActivityLink}?, DateTimeOffset)"/>
    /// simply starts a root activity - so an un-instrumented publisher degrades to a separate
    /// trace rather than an error.
    /// </returns>
    public static PropagationContext Extract(IReadOnlyDictionary<string, string> carrier)
    {
        ArgumentNullException.ThrowIfNull(carrier);

        return Propagator.Extract(
            default,
            carrier,
            static (dict, key) =>
                dict.TryGetValue(key, out string? value) ? [value] : []);
    }
}
