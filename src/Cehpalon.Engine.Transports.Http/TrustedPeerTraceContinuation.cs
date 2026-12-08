using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Cehpalon.Engine.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Cehpalon.Engine.Transports.Http;

/// <summary>
/// Experimental (M0) opt-in step that continues one validated W3C <c>traceparent</c> only for a peer whose TLS
/// client certificate the host allowlists. It is ADR-0056 mechanism B.
/// </summary>
/// <remarks>
/// <para>Every other request is left unchanged, so a host pairs this step with <see cref="LocalRootIngressPropagator"/>.
/// For an allowlisted peer with exactly one value accepted by <see cref="TraceParent.ParseOrNull"/>, the step starts
/// one request-scoped server activity from <see cref="Source"/>. Its parent is the caller's trace and span ID, marked
/// remote. Its flags are the local recording decision for hosting's request activity, never the caller's flags.
/// Listeners the host adds to <see cref="Source"/> may still choose to record more.</para>
/// <para><c>tracestate</c>, <c>baggage</c> and other headers are never applied. No response header is written, and no
/// status, error or result changes. The step is not a tenant, authorization or authentication authority, and it never
/// reads IP addresses, ports, forwarded headers, end-user claims or tenant selection.</para>
/// <para>The certificate is read from <see cref="ConnectionInfo.ClientCertificate"/>, which is the handshake
/// certificate only while nothing replaces the TLS connection feature. Never run this step behind
/// <c>UseCertificateForwarding</c> or any middleware that sets a certificate from a header: a forwarded public
/// certificate proves no private-key possession.</para>
/// <para>The host owns the allowlist, the certificate chain and revocation policy, and the connection-age exposure
/// described in ADR-0056. The allowlist predicate is evaluated on every request that has a client certificate and a
/// valid value. If it throws, the request stays on the local root and the fault is not reported, so a host that needs
/// to notice a broken allowlist handles faults inside its predicate. Kestrel checks the chain only at the handshake. This type requests no certificate, so it never
/// triggers renegotiation.</para>
/// <para>It makes no qualification, overhead or production claim.</para>
/// </remarks>
public sealed class TrustedPeerTraceContinuation : IDisposable
{
    /// <summary>The operation name of the continued request activity.</summary>
    public const string ActivityName = "Cehpalon.Engine.TrustedPeerRequest";

    private readonly Func<X509Certificate2, bool> isAllowlistedPeer;
    private readonly ActivityListener listener;

    /// <summary>Create the step with a host-named activity source and a per-request certificate allowlist.</summary>
    /// <param name="sourceName">The host-owned <see cref="ActivitySource"/> name for continued request activities.</param>
    /// <param name="isAllowlistedPeer">Decides from the handshake certificate alone whether the peer is allowlisted.
    /// It must compare an explicit identity, such as a SHA-256 thumbprint or SPKI pin, against a host allowlist.</param>
    public TrustedPeerTraceContinuation(string sourceName, Func<X509Certificate2, bool> isAllowlistedPeer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        this.isAllowlistedPeer = isAllowlistedPeer ?? throw new ArgumentNullException(nameof(isAllowlistedPeer));
        Source = new ActivitySource(sourceName);
        // The step's own listener keeps continuity independent of sampling: it never returns less than
        // PropagationData, and it records only when the locally decided parent flags say so.
        listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, Source),
            Sample = static (ref ActivityCreationOptions<ActivityContext> options) =>
                (options.Parent.TraceFlags & ActivityTraceFlags.Recorded) != 0
                    ? ActivitySamplingResult.AllDataAndRecorded
                    : ActivitySamplingResult.PropagationData,
        };
        ActivitySource.AddActivityListener(listener);
    }

    /// <summary>The host-named source of continued request activities.</summary>
    public ActivitySource Source { get; }

    /// <summary>Run the step. Requests that do not continue a parent pass through unchanged.</summary>
    public Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        return ContinuedParentOrNull(context) is { } parent ? RunContinuedAsync(context, next, parent) : next(context);
    }

    /// <summary>
    /// Stop listening and dispose <see cref="Source"/>. Call it after the server has stopped: activities still in
    /// flight would otherwise lose their stop notifications. Later requests pass through unchanged.
    /// </summary>
    public void Dispose()
    {
        listener.Dispose();
        Source.Dispose();
    }

    private ActivityContext? ContinuedParentOrNull(HttpContext context)
    {
        if (context.Connection.ClientCertificate is not { } certificate) return null;
        if (TraceParent.ParseOrNull(context.Request.Headers.TraceParent.ToArray()) is not { } parent) return null;
        if (!IsAllowlisted(certificate)) return null;
        // Flags come from the local decision already made for hosting's request activity, never from the caller.
        var hosting = context.Features.Get<IHttpActivityFeature>()?.Activity;
        var flags = hosting?.Recorded == true ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None;
        return new ActivityContext(parent.TraceId, parent.ParentSpanId, flags, traceState: null, isRemote: true);
    }

    // A faulting host predicate must not change the request's status: the request stays on the local root.
    private bool IsAllowlisted(X509Certificate2 certificate)
    {
        try { return isAllowlistedPeer(certificate); }
        catch (Exception) { return false; }
    }

    private async Task RunContinuedAsync(HttpContext context, RequestDelegate next, ActivityContext parent)
    {
        var previous = Activity.Current;
        var activity = Source.StartActivity(ActivityName, ActivityKind.Server, parent);
        try
        {
            await next(context);
        }
        finally
        {
            activity?.Stop();
            // Defensive: an async step's AsyncLocal writes do not reach its caller, but code here must not see
            // whatever Stop() left as current.
            Activity.Current = previous;
        }
    }
}

/// <summary>Pipeline registration for <see cref="TrustedPeerTraceContinuation"/>.</summary>
public static class TrustedPeerTraceContinuationExtensions
{
    /// <summary>
    /// Add the step. Place it after exception handling and <c>UseAuthentication</c>, and before authorization and
    /// endpoints. The host keeps ownership of <paramref name="continuation"/> and disposes it at shutdown.
    /// </summary>
    public static IApplicationBuilder UseTrustedPeerTraceContinuation(this IApplicationBuilder app,
        TrustedPeerTraceContinuation continuation)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(continuation);
        return app.Use(continuation.InvokeAsync);
    }
}
