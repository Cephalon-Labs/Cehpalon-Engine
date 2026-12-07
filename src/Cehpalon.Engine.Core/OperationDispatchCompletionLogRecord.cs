namespace Cehpalon.Engine.Core;

/// <summary>Experimental (M0) projection of one <see cref="OperationDispatchCompletion"/> into the fixed,
/// allowlisted structured-log fields of the draft observability contract.</summary>
/// <remarks>This type writes, buffers and exports nothing. The host owns the clock, the correlation policy,
/// the logger or sink, export, access and retention. It carries no message text, tenant, identity, payload,
/// operation identifier, caller correlation or exception data.</remarks>
public sealed class OperationDispatchCompletionLogRecord
{
    /// <summary>The fixed field names, in emission order. The last two are optional and appear together.</summary>
    public static IReadOnlyList<string> FieldNames { get; } = Array.AsReadOnly(new[]
    {
        "event_name", "timestamp_utc", "severity", "outcome", "duration_ms", "trace_id", "span_id"
    });

    private OperationDispatchCompletionLogRecord(
        DateTimeOffset timestampUtc, string severity, string outcome, double durationMs, string? traceId, string? spanId)
    {
        TimestampUtc = timestampUtc;
        Severity = severity;
        Outcome = outcome;
        DurationMs = durationMs;
        TraceId = traceId;
        SpanId = spanId;
    }

    /// <summary>Always <see cref="OperationDispatchCompletion.EventName"/>.</summary>
    public string EventName => OperationDispatchCompletion.EventName;

    /// <summary>The host-supplied UTC time at which the host observed the completion. Text formatting
    /// belongs to the host's encoder.</summary>
    public DateTimeOffset TimestampUtc { get; }

    /// <summary><c>info</c> for success, failure or canceled; <c>error</c> for fault; <c>warn</c> for unknown.</summary>
    public string Severity { get; }

    /// <summary><c>success</c>, <c>failure</c>, <c>canceled</c>, <c>fault</c>, or <c>unknown</c> for an
    /// undefined enum value. Core never reports <c>unknown</c>.</summary>
    public string Outcome { get; }

    /// <summary>The completion's monotonic duration in milliseconds; finite and nonnegative.</summary>
    public double DurationMs { get; }

    /// <summary>Lowercase 32-character W3C trace ID, or null. Present only together with <see cref="SpanId"/>.</summary>
    public string? TraceId { get; }

    /// <summary>Lowercase 16-character W3C span ID, or null. Present only together with <see cref="TraceId"/>.</summary>
    public string? SpanId { get; }

    /// <summary>Project a completion, or return null when a required field cannot be produced.</summary>
    /// <param name="completion">The record received by a dispatcher completion callback.</param>
    /// <param name="timestampUtc">The host's observation time. A nonzero offset or the unset default value
    /// rejects the record; any other value is the host's responsibility.</param>
    /// <param name="includeCorrelation">The host's boundary decision that these IDs may be logged. Pass false
    /// unless the host has applied its trust policy to the context the IDs came from; this method cannot tell.</param>
    /// <remarks>A negative duration rejects the record. When correlation is not permitted, or either ID is
    /// absent or all-zero, both IDs are omitted and the rest of the record is kept.</remarks>
    public static OperationDispatchCompletionLogRecord? ProjectOrNull(
        OperationDispatchCompletion completion, DateTimeOffset timestampUtc, bool includeCorrelation)
    {
        if (timestampUtc == default || timestampUtc.Offset != TimeSpan.Zero || completion.Duration < TimeSpan.Zero)
            return null;

        var (outcome, severity) = completion.Outcome switch
        {
            OperationDispatchOutcome.Success => ("success", "info"),
            OperationDispatchOutcome.Failure => ("failure", "info"),
            OperationDispatchOutcome.Canceled => ("canceled", "info"),
            OperationDispatchOutcome.Fault => ("fault", "error"),
            _ => ("unknown", "warn")
        };

        string? traceId = null;
        string? spanId = null;
        if (includeCorrelation && completion.TraceId is { } trace && completion.SpanId is { } span &&
            trace != default && span != default)
        {
            traceId = trace.ToHexString();
            spanId = span.ToHexString();
        }

        return new(timestampUtc, severity, outcome, completion.Duration.TotalMilliseconds, traceId, spanId);
    }

    /// <summary>A new snapshot of the populated fields in <see cref="FieldNames"/> order.</summary>
    public IReadOnlyList<KeyValuePair<string, object>> ToFields()
    {
        var fields = new List<KeyValuePair<string, object>>(SpanId is null ? 5 : 7)
        {
            new("event_name", EventName),
            new("timestamp_utc", TimestampUtc),
            new("severity", Severity),
            new("outcome", Outcome),
            new("duration_ms", DurationMs)
        };
        if (TraceId is not null && SpanId is not null) // Set together by ProjectOrNull.
        {
            fields.Add(new("trace_id", TraceId));
            fields.Add(new("span_id", SpanId));
        }
        return fields.AsReadOnly();
    }
}
