using System.Diagnostics;

namespace Cehpalon.Engine.Core;

/// <summary>Experimental (M0) propagator that never adopts caller-supplied trace context on ingress.</summary>
/// <remarks>
/// Extraction returns no parent, no trace state and no baggage without reading the carrier, so a host
/// that registers this propagator for ingress starts a local root instead of continuing the caller's trace.
/// Injection is delegated unchanged to the egress propagator; this type applies no egress policy and does
/// not identify trusted peers. It is not wired into adapters and exports nothing.
/// </remarks>
public sealed class LocalRootIngressPropagator : DistributedContextPropagator
{
    private readonly DistributedContextPropagator egress;

    /// <summary>Delegate injection to the runtime's default propagator.</summary>
    public LocalRootIngressPropagator() : this(CreateDefaultPropagator()) { }

    /// <summary>Delegate injection to <paramref name="egress"/>.</summary>
    public LocalRootIngressPropagator(DistributedContextPropagator egress) =>
        this.egress = egress ?? throw new ArgumentNullException(nameof(egress));

    /// <inheritdoc />
    public override IReadOnlyCollection<string> Fields => egress.Fields;

    /// <inheritdoc />
    public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter) =>
        egress.Inject(activity, carrier, setter);

    /// <summary>Return no parent and no trace state; the carrier is not read.</summary>
    public override void ExtractTraceIdAndState(object? carrier, PropagatorGetterCallback? getter,
        out string? traceId, out string? traceState)
    {
        traceId = null;
        traceState = null;
    }

    /// <summary>Return no baggage; the carrier is not read.</summary>
    public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier, PropagatorGetterCallback? getter) =>
        null;
}
