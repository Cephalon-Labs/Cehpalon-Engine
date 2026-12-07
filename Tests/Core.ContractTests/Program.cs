using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Cehpalon.Engine.Core;

var checks = new List<object>();
var failures = 0;
var context = new OperationContext("core-contracts");

async Task Check(string name, Func<Task> test)
{
    try
    {
        await test();
        checks.Add(new { name, passed = true });
    }
    catch (Exception error)
    {
        failures++;
        checks.Add(new { name, passed = false, detail = error.ToString() });
    }
}
Task Sync(Action test) { test(); return Task.CompletedTask; }
void Assert(bool condition, string message = "Assertion failed")
{
    if (!condition) throw new InvalidOperationException(message);
}
T Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T error) { return error; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T error) { return error; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
OperationDispatcher Dispatcher(Func<IOperationHandler<int, int>> factory,
    Action<OperationDispatchCompletion>? observer = null)
    => new(new OperationRegistryBuilder().Register("test.run", factory).Build(), observer);

bool IsDispatchDuration(Instrument instrument) => instrument.Meter.Name == "Cehpalon.Engine.Core" &&
    instrument.Name == "cehpalon.operation.dispatch.duration";

async Task CheckFirstPublication(bool failPublication)
{
    var factories = 0;
    var cleanups = 0;
    var publications = 0;
    var unpublications = 0;
    var measurements = 0;
    var dispatcher = Dispatcher(() =>
    {
        Interlocked.Increment(ref factories);
        return new Handler(cleanup: () => Interlocked.Increment(ref cleanups));
    });

    async Task Dispatch(int value) =>
        Assert((await dispatcher.DispatchAsync<int, int>("test.run", value, context)).Value == value);

    using (var observer = new MeterListener())
    {
        observer.InstrumentPublished = (instrument, current) =>
        {
            if (!IsDispatchDuration(instrument)) return;
            publications++;
            current.EnableMeasurementEvents(instrument);
            if (failPublication) throw new InvalidOperationException("Publishing listener failed.");

            Dispatch(2).GetAwaiter().GetResult();
            Task.Run(() => Dispatch(3)).GetAwaiter().GetResult();
        };
        observer.MeasurementsCompleted = (instrument, _) =>
        {
            if (!IsDispatchDuration(instrument) || !failPublication) return;
            unpublications++;
            throw new InvalidOperationException("Completing listener failed.");
        };
        observer.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref measurements));
        observer.Start();
        Assert(publications == 0, "The probe must start before the instrument exists.");
        await Dispatch(1);
        var expectedCalls = failPublication ? 1 : 3;
        Assert(factories == expectedCalls && cleanups == expectedCalls);
        Assert(publications == 1 && unpublications == (failPublication ? 1 : 0));
        Assert(measurements == (failPublication ? 0 : 1), "Only the owning publication attempt can be timed.");
    }

    if (failPublication)
    {
        using var laterObserver = new MeterListener();
        laterObserver.InstrumentPublished = (instrument, _) =>
        {
            if (IsDispatchDuration(instrument)) publications++;
        };
        laterObserver.Start();
        await Dispatch(4);
        Assert(factories == 2 && cleanups == 2 && publications == 1,
            "A failed publication must neither strand the original meter nor disable later dispatch.");
    }
}

const string publicationFault = "--dispatch-publication-fault-probe";
const string publicationReentry = "--dispatch-publication-reentry-probe";
const string publicationTrace = "--dispatch-publication-trace-probe";
if (args is [publicationFault] or [publicationReentry] or [publicationTrace])
{
    try
    {
        if (args[0] == publicationTrace)
        {
            using var entry = new Activity("dispatch-entry").SetIdFormat(ActivityIdFormat.W3C).Start();
            using var replacement = new Activity("instrument-publication").SetIdFormat(ActivityIdFormat.W3C);
            OperationDispatchCompletion? record = null;
            var publications = 0;
            var dispatcher = Dispatcher(() => new Handler((request, _, _) =>
            {
                Assert(ReferenceEquals(Activity.Current, replacement));
                return ValueTask.FromResult(OperationResult<int>.Success(request));
            }), completion => record = completion);
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, _) =>
            {
                if (!IsDispatchDuration(instrument)) return;
                publications++;
                replacement.Start();
            };
            listener.Start();
            Assert(publications == 0, "The probe must start before the instrument exists.");
            Assert((await dispatcher.DispatchAsync<int, int>("test.run", 1, context)).Value == 1);
            Assert(publications == 1 && record?.TraceId == entry.TraceId && record?.SpanId == entry.SpanId);
        }
        else
        {
            await CheckFirstPublication(args[0] == publicationFault);
        }
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error);
        return 1;
    }
}

async Task RunPublicationProbe(string argument)
{
    var launcher = Environment.ProcessPath ?? throw new InvalidOperationException("The test launcher path is missing.");
    var start = new ProcessStartInfo(launcher) { RedirectStandardError = true };
    if (string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(Handler).Assembly.Location);
    start.ArgumentList.Add(argument);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the publication probe.");
    var error = child.StandardError.ReadToEndAsync();
    try
    {
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }
    catch (TimeoutException)
    {
        if (!child.HasExited) child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync();
        throw;
    }
    Assert(child.ExitCode == 0, $"Publication probe exited with {child.ExitCode}. {await error}");
}

await Check("dispatch-first-publication-fault-preserves-ownership", () => RunPublicationProbe(publicationFault));
await Check("dispatch-first-publication-allows-reentrant-and-concurrent-callers", () => RunPublicationProbe(publicationReentry));
await Check("dispatch-completion-captures-entry-before-instrument-publication", () => RunPublicationProbe(publicationTrace));

await Check("dispatch-duration-records-only-bounded-outcomes", async () =>
{
    var outcomes = new List<string>();
    var validMeasurements = true;
    var success = Dispatcher(() => new Handler((_, _, _) =>
        ValueTask.FromResult(OperationResult<int>.Success(1))));
    Assert((await success.DispatchAsync<int, int>("test.run", 0, context)).Value == 1);
    var callbacks = 0;
    Instrument? observed = null;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, _) =>
    {
        if (IsDispatchDuration(instrument))
        {
            validMeasurements &= instrument.Unit == "s";
            observed = instrument;
        }
    };
    listener.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
    {
        validMeasurements &= double.IsFinite(seconds) && seconds >= 0 &&
            tags.Length == 1 && tags[0].Key == "outcome";
        callbacks++;
        if (tags.Length == 1 && tags[0].Value is string outcome)
            outcomes.Add(outcome);
        throw new InvalidOperationException("Listener failure");
    });
    listener.Start();
    Assert(observed is not null, "Dispatch histogram was not published.");
    listener.EnableMeasurementEvents(observed!);
    Assert(observed?.Enabled == true, "Dispatch histogram was not enabled.");

    Assert((await success.DispatchAsync<int, int>("test.run", 0, context)).Value == 1);

    var failure = Dispatcher(() => new Handler((_, _, _) =>
        ValueTask.FromResult(OperationResult<int>.Failure(new OperationError("test.failure", "private")))));
    Assert(!(await failure.DispatchAsync<int, int>("test.run", 0, context)).IsSuccess);

    using var cts = new CancellationTokenSource();
    var canceled = Dispatcher(() => new Handler((_, _, token) =>
    {
        cts.Cancel();
        return ValueTask.FromCanceled<OperationResult<int>>(token);
    }));
    var cancellation = await ThrowsAsync<OperationCanceledException>(async () =>
        await canceled.DispatchAsync<int, int>("test.run", 0, context, cts.Token));
    Assert(cancellation.CancellationToken == cts.Token);

    var expected = new InvalidOperationException("private factory exception");
    var fault = Dispatcher(() => throw expected);
    var actual = await ThrowsAsync<InvalidOperationException>(async () =>
        await fault.DispatchAsync<int, int>("test.run", 0, context));
    Assert(ReferenceEquals(expected, actual));
    var cleanupFault = Dispatcher(() => new Handler(cleanup: () => throw expected));
    var cleanupError = await ThrowsAsync<InvalidOperationException>(async () =>
        await cleanupFault.DispatchAsync<int, int>("test.run", 0, context));
    Assert(ReferenceEquals(expected, cleanupError));

    using var cleanupCancellation = new CancellationTokenSource();
    var expectedCleanupCancellation = new OperationCanceledException(cleanupCancellation.Token);
    var canceledCleanup = Dispatcher(() => new Handler(cleanup: () =>
    {
        cleanupCancellation.Cancel();
        throw expectedCleanupCancellation;
    }));
    var canceledCleanupError = await ThrowsAsync<OperationCanceledException>(async () =>
        await canceledCleanup.DispatchAsync<int, int>("test.run", 0, context, cleanupCancellation.Token));
    Assert(ReferenceEquals(expectedCleanupCancellation, canceledCleanupError));

    var cleanupGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var asynchronousHandler = new AsyncHandler(() => new ValueTask(cleanupGate.Task));
    var pending = Dispatcher(() => asynchronousHandler).DispatchAsync<int, int>("test.run", 14, context);
    OperationResult<int> afterCleanup;
    try
    {
        Assert(asynchronousHandler.AsyncDisposeCalls == 1 && !pending.IsCompleted && callbacks == 6,
            "The measurement must wait for cleanup completion.");
    }
    finally
    {
        cleanupGate.TrySetResult();
        afterCleanup = await pending;
    }
    Assert(afterCleanup.Value == 14);

    Assert(!(await success.DispatchAsync<int, int>("unknown", 0, context)).IsSuccess);
    Assert(!(await success.DispatchAsync<string, int>("test.run", "mismatch", context)).IsSuccess);
    await ThrowsAsync<OperationCanceledException>(async () =>
        await success.DispatchAsync<int, int>("test.run", 0, context, cts.Token));
    Assert(validMeasurements && outcomes.SequenceEqual(new[] { "success", "failure", "canceled", "fault", "fault", "fault", "success" }),
        $"Valid measurements: {validMeasurements}. Callbacks: {callbacks}. Outcomes: {string.Join(", ", outcomes)}.");
});

await Check("dispatch-completion-uses-fixed-projection-and-optional-w3c-ids", async () =>
{
    var completions = new List<OperationDispatchCompletion>();
    var registry = new OperationRegistryBuilder().Register<int, int>("test.run", () => new Handler()).Build();
    var observed = new OperationDispatcher(registry, completions.Add);
    var privateContext = new OperationContext("private-correlation",
        new Dictionary<string, string> { ["private-key"] = "private-value" });
    Assert((await new OperationDispatcher(registry).DispatchAsync<int, int>("test.run", 1, privateContext)).Value == 1);
    Assert((await new OperationDispatcher(registry, null).DispatchAsync<int, int>("test.run", 2, privateContext)).Value == 2);
    Assert(completions.Count == 0 && Activity.Current is null);
    await observed.DispatchAsync<int, int>("test.run", 3, privateContext);
    using var hierarchical = new Activity("private-activity").SetIdFormat(ActivityIdFormat.Hierarchical).Start();
    hierarchical.AddBaggage("private-baggage", "private-value");
    await observed.DispatchAsync<int, int>("test.run", 4, privateContext);
    Assert(ReferenceEquals(Activity.Current, hierarchical));
    Assert(completions.Count == 2 && completions.All(record => record.Outcome == OperationDispatchOutcome.Success &&
        record.TraceId is null && record.SpanId is null && record.Duration >= TimeSpan.Zero));
    Assert(OperationDispatchCompletion.EventName == "cehpalon.operation.dispatch.completed");
    var fields = typeof(OperationDispatchCompletion).GetProperties().Select(property => property.Name).Order();
    Assert(fields.SequenceEqual(new[] { "Duration", "Outcome", "SpanId", "TraceId" }));
});

await Check("dispatch-completion-only-observes-validated-registered-invocations", async () =>
{
    var factoryCalls = 0;
    var callbacks = 0;
    var observed = Dispatcher(() => { factoryCalls++; return new Handler(); }, _ => callbacks++);
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    await ThrowsAsync<ArgumentException>(() => observed.DispatchAsync<int, int>("Bad", 0, context).AsTask());
    await ThrowsAsync<ArgumentNullException>(() => observed.DispatchAsync<int, int>("test.run", 0, null!).AsTask());
    await ThrowsAsync<OperationCanceledException>(() => observed.DispatchAsync<int, int>("test.run", 0, context, canceled.Token).AsTask());
    Assert((await observed.DispatchAsync<int, int>("unknown", 0, context)).Error.Code == "operation.not_found");
    Assert((await observed.DispatchAsync<string, int>("test.run", "mismatch", context)).Error.Code == "operation.contract_mismatch");
    Assert(factoryCalls == 0 && callbacks == 0);
});

await Check("dispatch-completion-observes-bounded-outcomes-without-changing-results", async () =>
{
    var outcomes = new List<OperationDispatchOutcome>();
    var observerError = new InvalidOperationException("observer fault");
    OperationDispatcher Observe(Func<IOperationHandler<int, int>> factory) => Dispatcher(factory, completion =>
    {
        outcomes.Add(completion.Outcome);
        throw observerError;
    });

    Assert((await Observe(() => new Handler()).DispatchAsync<int, int>("test.run", 8, context)).Value == 8);
    var expectedFailure = new OperationError("test.failure", "Private detail.");
    var failure = new Handler((_, _, _) => ValueTask.FromResult(OperationResult<int>.Failure(expectedFailure)));
    Assert(ReferenceEquals((await Observe(() => failure).DispatchAsync<int, int>("test.run", 1, context)).Error, expectedFailure));

    using var cancellation = new CancellationTokenSource();
    var expectedCancellation = new OperationCanceledException(cancellation.Token);
    var canceled = new Handler((_, _, _) => { cancellation.Cancel(); throw expectedCancellation; });
    var actualCancellation = await ThrowsAsync<OperationCanceledException>(() =>
        Observe(() => canceled).DispatchAsync<int, int>("test.run", 0, context, cancellation.Token).AsTask());
    Assert(ReferenceEquals(actualCancellation, expectedCancellation));

    var execution = new ApplicationException("execution fault");
    var executionFault = new Handler((_, _, _) => throw execution);
    Assert(ReferenceEquals(await ThrowsAsync<ApplicationException>(() =>
        Observe(() => executionFault).DispatchAsync<int, int>("test.run", 0, context).AsTask()), execution));

    using var cleanupCancellation = new CancellationTokenSource();
    var cleanup = new OperationCanceledException(cleanupCancellation.Token);
    var cleanupFault = new Handler(cleanup: () => { cleanupCancellation.Cancel(); throw cleanup; });
    Assert(ReferenceEquals(await ThrowsAsync<OperationCanceledException>(() =>
        Observe(() => cleanupFault).DispatchAsync<int, int>("test.run", 0, context, cleanupCancellation.Token).AsTask()), cleanup));

    var bothFault = new Handler((_, _, _) => throw execution, () => throw cleanup);
    var aggregate = await ThrowsAsync<AggregateException>(() =>
        Observe(() => bothFault).DispatchAsync<int, int>("test.run", 0, context).AsTask());
    Assert(aggregate.InnerExceptions.SequenceEqual(new Exception[] { execution, cleanup }));
    Assert(new[] { failure, canceled, executionFault, cleanupFault, bothFault }.All(handler => handler.DisposeCalls == 1));
    Assert(outcomes.SequenceEqual(new[] { OperationDispatchOutcome.Success, OperationDispatchOutcome.Failure,
        OperationDispatchOutcome.Canceled, OperationDispatchOutcome.Fault, OperationDispatchOutcome.Fault,
        OperationDispatchOutcome.Fault }));
});

await Check("dispatch-completion-waits-for-cleanup-and-ends-its-clock-before-callback", async () =>
{
    var cleanupRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cleanupStarted = 0L;
    var cleanupCompleted = 0L;
    var callbackStarted = 0L;
    OperationDispatchCompletion? observed = null;
    var handler = new AsyncHandler(async () =>
    {
        cleanupStarted = Stopwatch.GetTimestamp();
        await cleanupRelease.Task;
        cleanupCompleted = Stopwatch.GetTimestamp();
    });
    var dispatcher = Dispatcher(() => handler, completion =>
    {
        callbackStarted = Stopwatch.GetTimestamp();
        observed = completion;
    });
    var beforeDispatch = Stopwatch.GetTimestamp();
    var pending = dispatcher.DispatchAsync<int, int>("test.run", 9, context);
    try
    {
        Assert(!pending.IsCompleted && handler.AsyncDisposeCalls == 1 && observed is null);
    }
    finally
    {
        cleanupRelease.TrySetResult();
    }
    Assert((await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Value == 9);
    Assert(observed is { } record && record.Duration >= Stopwatch.GetElapsedTime(cleanupStarted, cleanupCompleted) &&
        record.Duration <= Stopwatch.GetElapsedTime(beforeDispatch, callbackStarted) &&
        callbackStarted >= cleanupCompleted && handler.SyncDisposeCalls == 0);
});

await Check("dispatch-completion-suppresses-callback-originated-flow-across-awaits", async () =>
{
    var callbacks = 0;
    var nestedCallbacks = 0;
    var nestedCleanups = 0;
    var nestedResult = 0;
    var nested = Dispatcher(() => new Handler(async (request, _, _) =>
    {
        await Task.Yield();
        return OperationResult<int>.Success(request);
    }, () => Interlocked.Increment(ref nestedCleanups)), _ => Interlocked.Increment(ref nestedCallbacks));
    var outer = Dispatcher(() => new Handler(), _ =>
    {
        callbacks++;
        nestedResult = Task.Run(async () => (await nested.DispatchAsync<int, int>("test.run", 42, context)).Value)
            .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        throw new ApplicationException("observer fault after nested dispatch");
    });
    Assert((await outer.DispatchAsync<int, int>("test.run", 1, context)).Value == 1);
    Assert(callbacks == 1 && nestedResult == 42 && nestedCleanups == 1 && nestedCallbacks == 0);
    Assert((await nested.DispatchAsync<int, int>("test.run", 2, context)).Value == 2);
    Assert(nestedCallbacks == 1 && nestedCleanups == 2);
});

await Check("dispatch-completion-captures-independent-w3c-contexts-during-overlap", async () =>
{
    var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered = 0;
    var records = new System.Collections.Concurrent.ConcurrentQueue<OperationDispatchCompletion>();
    var dispatcher = Dispatcher(() => new Handler(async (request, _, _) =>
    {
        if (Interlocked.Increment(ref entered) == 2) bothEntered.TrySetResult();
        await release.Task;
        return OperationResult<int>.Success(request);
    }), records.Enqueue);

    async Task<(ActivityTraceId, ActivitySpanId)> Invoke(int request)
    {
        using var activity = new Activity("private-dispatch-context").SetIdFormat(ActivityIdFormat.W3C).Start();
        var ids = (activity.TraceId, activity.SpanId);
        Assert((await dispatcher.DispatchAsync<int, int>("test.run", request, context)).Value == request);
        Assert(ReferenceEquals(Activity.Current, activity));
        return ids;
    }

    var first = Task.Run(() => Invoke(1));
    var second = Task.Run(() => Invoke(2));
    try
    {
        await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(records.IsEmpty);
    }
    finally
    {
        release.TrySetResult();
    }
    var expected = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
    var actual = records.ToArray();
    Assert(expected[0].Item1 != expected[1].Item1 && actual.Length == 2 &&
        expected.All(ids => actual.Count(record => record.TraceId == ids.Item1 && record.SpanId == ids.Item2) == 1));
});

const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
const string parentSpanId = "00f067aa0ba902b7";
const string validTraceParent = "00-" + traceId + "-" + parentSpanId + "-01";

foreach (var (flagsHex, flags) in new[]
    { ("00", 0), ("01", 1), ("09", 0x09), ("9f", 0x9f), ("af", 0xaf), ("ff", 0xff) })
{
    await Check($"traceparent-accepts-55-characters-with-flags-{flagsHex}", () => Sync(() =>
    {
        var value = validTraceParent[..^2] + flagsHex;
        Assert(value.Length == 55);
        var parsed = TraceParent.ParseOrNull([value]);
        Assert(parsed is { } result &&
            result.TraceId == ActivityTraceId.CreateFromString(traceId) &&
            result.ParentSpanId == ActivitySpanId.CreateFromString(parentSpanId) && result.Flags == flags);
    }));
}

Task RejectTraceParent(string reason, params string?[] values) =>
    Check($"traceparent-rejects-{reason}", () => Sync(() => Assert(TraceParent.ParseOrNull(values) is null)));

await RejectTraceParent("absent", []);
await RejectTraceParent("null-value", [null]);
await RejectTraceParent("empty-value", "");
await RejectTraceParent("duplicate-values", validTraceParent, validTraceParent);
await RejectTraceParent("multiple-values-even-if-one-is-empty", "", validTraceParent);
await RejectTraceParent("comma-combined-values", validTraceParent + "," + validTraceParent);
await RejectTraceParent("54-characters", validTraceParent[..^1]);
await RejectTraceParent("56-characters", validTraceParent + "0");
await RejectTraceParent("uppercase-trace-id", $"00-{traceId.ToUpperInvariant()}-{parentSpanId}-01");
await RejectTraceParent("uppercase-parent-id", $"00-{traceId}-{parentSpanId.ToUpperInvariant()}-01");
await RejectTraceParent("non-ascii-trace-id", $"00-{traceId[..3]}\uFF19{traceId[4..]}-{parentSpanId}-01");
await RejectTraceParent("non-ascii-parent-id", $"00-{traceId}-{parentSpanId[..1]}\uFF10{parentSpanId[2..]}-01");
await RejectTraceParent("uppercase-flags", validTraceParent[..^2] + "aF");
await RejectTraceParent("non-ascii-hex-lookalike", validTraceParent[..^1] + "\uFF11");
await RejectTraceParent("uppercase-high-flags-nibble", validTraceParent[..53] + "A" + validTraceParent[54..]);
await RejectTraceParent("non-ascii-high-flags-nibble", validTraceParent[..53] + "\uFF10" + validTraceParent[54..]);
await RejectTraceParent("non-hex-high-flags-nibble", validTraceParent[..53] + "g" + validTraceParent[54..]);
await RejectTraceParent("unsupported-version", "01" + validTraceParent[2..]);
await RejectTraceParent("invalid-version-ff", "ff" + validTraceParent[2..]);
await RejectTraceParent("zero-trace-id", $"00-{new string('0', 32)}-{parentSpanId}-01");
await RejectTraceParent("zero-parent-id", $"00-{traceId}-{new string('0', 16)}-01");
await RejectTraceParent("non-hex-flags", validTraceParent[..^1] + "g");
await RejectTraceParent("whitespace-padding", " " + validTraceParent);
await RejectTraceParent("trailing-space-at-55-characters", validTraceParent[..^1] + " ");
await RejectTraceParent("trailing-tab-at-55-characters", validTraceParent[..^1] + "\t");
await RejectTraceParent("trailing-space-at-56-characters", validTraceParent + " ");
await RejectTraceParent("trailing-tab-at-56-characters", validTraceParent + "\t");
foreach (var index in new[] { 2, 35, 52 })
    await RejectTraceParent($"bad-separator-at-{index}", validTraceParent[..index] + ":" + validTraceParent[(index + 1)..]);

await Check("traceparent-invalid-input-never-throws-or-yields-a-partial-result", () => Sync(() =>
{
    for (var index = 0; index < validTraceParent.Length; index++)
        Assert(TraceParent.ParseOrNull([validTraceParent[..index] + '\0' + validTraceParent[(index + 1)..]]) is null,
            $"Invalid character at offset {index} must be treated as absent.");
}));

await Check("canonical-id-grammar-and-boundaries", () => Sync(() =>
{
    foreach (var value in new[] { "a", "test.run-1_v2", new string('a', 128) }) Assert(OperationId.IsValid(value));
    foreach (var value in new string?[] { null, "", " ", "A", "aB", "0a", "a/b", "a:b", "á", "a\n", "a\0", new('a', 129) })
    {
        Assert(!OperationId.IsValid(value));
        Throws<ArgumentException>(() => OperationId.RequireValid(value));
    }
}));
await Check("attribute-validates-id-without-handler-activation", () => Sync(() =>
{
    Assert(new OperationAttribute("catalog.get").Id == "catalog.get");
    Throws<ArgumentException>(() => new OperationAttribute("Catalog.Get"));
}));
await Check("success-result-and-error-access-guard", () => Sync(() =>
{
    var result = OperationResult<int>.Success(7);
    Assert(result.IsSuccess && result.Value == 7);
    Throws<InvalidOperationException>(() => _ = result.Error);
}));
await Check("failure-result-and-value-access-guard", () => Sync(() =>
{
    var error = new OperationError("catalog.missing", "The item does not exist.");
    var result = OperationResult<int>.Failure(error);
    Assert(!result.IsSuccess && ReferenceEquals(result.Error, error));
    Throws<InvalidOperationException>(() => _ = result.Value);
    Throws<ArgumentNullException>(() => OperationResult<int>.Failure(null!));
}));
await Check("nullable-success-is-intentional", () => Sync(() => Assert(OperationResult<string?>.Success(null).Value is null)));
await Check("error-code-message-contract", () => Sync(() =>
{
    Throws<ArgumentException>(() => new OperationError("Invalid", "safe"));
    Throws<ArgumentException>(() => new OperationError("valid", " "));
    Throws<ArgumentException>(() => new OperationError("valid", new('a', 4097)));
}));
await Check("context-defensive-snapshot-and-readonly-view", () => Sync(() =>
{
    var original = new Dictionary<string, string> { ["source"] = "first" };
    var snapshot = new OperationContext("correlation", original);
    original["source"] = "changed";
    original["new"] = "added";
    Assert(snapshot.CorrelationId == "correlation" && snapshot.Metadata["source"] == "first" && snapshot.Metadata.Count == 1);
    Throws<NotSupportedException>(() => ((IDictionary<string, string>)snapshot.Metadata).Add("tamper", "no"));
}));
await Check("context-rejects-invalid-and-unbounded-metadata", () => Sync(() =>
{
    Throws<ArgumentException>(() => new OperationContext(" "));
    Throws<ArgumentException>(() => new OperationContext(new('a', 257)));
    Throws<ArgumentException>(() => new OperationContext("ok", new[] { KeyValuePair.Create("key", "first"), KeyValuePair.Create("key", "second") }));
    Throws<ArgumentException>(() => new OperationContext("ok", new[] { KeyValuePair.Create(" ", "value") }));
    Throws<ArgumentNullException>(() => new OperationContext("ok", new[] { KeyValuePair.Create("key", (string)null!) }));
    Throws<ArgumentException>(() => new OperationContext("ok", new[] { KeyValuePair.Create(new string('k', 129), "value") }));
    Throws<ArgumentException>(() => new OperationContext("ok", new[] { KeyValuePair.Create("key", new string('v', 4097)) }));
    Throws<ArgumentException>(() => new OperationContext("ok", Enumerable.Range(0, 65).Select(x => KeyValuePair.Create("key"+x, "value"))));
}));
await Check("registration-build-and-enumeration-invoke-no-factory", () => Sync(() =>
{
    var calls = 0;
    var registry = new OperationRegistryBuilder().Register<int, int>("test.run", () => { calls++; return new Handler(); }).Build();
    Assert(registry.OperationIds.SequenceEqual(new[] { "test.run" }) && calls == 0);
}));
await Check("registry-snapshot-is-independent-and-ordinally-ordered", () => Sync(() =>
{
    var builder = new OperationRegistryBuilder().Register<int, int>("z", () => new Handler());
    var old = builder.Build();
    builder.Register<int, int>("a", () => new Handler());
    var current = builder.Build();
    Assert(old.OperationIds.SequenceEqual(new[] { "z" }));
    Assert(current.OperationIds.SequenceEqual(new[] { "a", "z" }));
    Throws<NotSupportedException>(() => ((IList<string>)current.OperationIds)[0] = "tamper");
}));
await Check("duplicate-invalid-and-null-factory-registration-rejected", () => Sync(() =>
{
    var builder = new OperationRegistryBuilder().Register<int, int>("test.run", () => new Handler());
    Throws<ArgumentException>(() => builder.Register<int, int>("test.run", () => new Handler()));
    Throws<ArgumentException>(() => builder.Register<int, int>("TEST.run", () => new Handler()));
    Throws<ArgumentNullException>(() => builder.Register<int, int>("other", null!));
}));
await Check("unknown-operation-returns-known-error-with-zero-factory", async () =>
{
    var calls = 0;
    var dispatcher = Dispatcher(() => { calls++; return new Handler(); });
    var result = await dispatcher.DispatchAsync<int, int>("test.unknown", 1, context);
    Assert(!result.IsSuccess && result.Error.Code == "operation.not_found" && calls == 0);
});
await Check("request-type-mismatch-does-zero-factory-work", async () =>
{
    var calls = 0;
    var dispatcher = Dispatcher(() => { calls++; return new Handler(); });
    var result = await dispatcher.DispatchAsync<string, int>("test.run", "wrong", context);
    Assert(!result.IsSuccess && result.Error.Code == "operation.contract_mismatch" && calls == 0);
});
await Check("response-type-mismatch-does-zero-factory-work", async () =>
{
    var calls = 0;
    var dispatcher = Dispatcher(() => { calls++; return new Handler(); });
    var result = await dispatcher.DispatchAsync<int, string>("test.run", 1, context);
    Assert(!result.IsSuccess && result.Error.Code == "operation.contract_mismatch" && calls == 0);
});
await Check("invalid-context-and-id-before-factory", async () =>
{
    var calls = 0;
    var dispatcher = Dispatcher(() => { calls++; return new Handler(); });
    await ThrowsAsync<ArgumentNullException>(() => dispatcher.DispatchAsync<int, int>("test.run", 1, null!).AsTask());
    await ThrowsAsync<ArgumentException>(() => dispatcher.DispatchAsync<int, int>("Bad", 1, context).AsTask());
    Assert(calls == 0);
});
await Check("already-canceled-dispatch-before-factory", async () =>
{
    var calls = 0;
    using var cts = new CancellationTokenSource(); cts.Cancel();
    var error = await ThrowsAsync<OperationCanceledException>(() => Dispatcher(() => { calls++; return new Handler(); }).DispatchAsync<int, int>("test.run", 1, context, cts.Token).AsTask());
    Assert(calls == 0 && error.CancellationToken == cts.Token);
});
await Check("handler-receives-request-context-and-exact-token", async () =>
{
    using var cts = new CancellationTokenSource();
    var handler = new Handler((request, suppliedContext, token) =>
    {
        Assert(request == 9 && ReferenceEquals(suppliedContext, context) && token == cts.Token);
        return ValueTask.FromResult(OperationResult<int>.Success(request * 2));
    });
    var result = await Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 9, context, cts.Token);
    Assert(result.Value == 18 && handler.DisposeCalls == 1);
});
await Check("factory-triggered-cancellation-skips-handler-and-disposes-owned-instance", async () =>
{
    using var cts = new CancellationTokenSource();
    var businessCalls = 0;
    var handler = new Handler((request, _, _) => { businessCalls++; return ValueTask.FromResult(OperationResult<int>.Success(request)); });
    var error = await ThrowsAsync<OperationCanceledException>(() => Dispatcher(() => { cts.Cancel(); return handler; }).DispatchAsync<int, int>("test.run", 1, context, cts.Token).AsTask());
    Assert(error.CancellationToken == cts.Token && businessCalls == 0 && handler.DisposeCalls == 1);
});
await Check("business-failure-is-preserved-and-handler-disposed", async () =>
{
    var expected = new OperationError("business.denied", "The operation was denied.");
    var handler = new Handler((_, _, _) => ValueTask.FromResult(OperationResult<int>.Failure(expected)));
    var result = await Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 0, context);
    Assert(ReferenceEquals(expected, result.Error) && handler.DisposeCalls == 1);
});
await Check("unexpected-exception-propagates-and-handler-disposed", async () =>
{
    var expected = new ApplicationException("fixture exception");
    var handler = new Handler((_, _, _) => throw expected);
    var actual = await ThrowsAsync<ApplicationException>(() => Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 1, context).AsTask());
    Assert(ReferenceEquals(expected, actual) && handler.DisposeCalls == 1);
});
await Check("cooperative-cancellation-propagates-and-disposes", async () =>
{
    using var cts = new CancellationTokenSource();
    var handler = new Handler((_, _, token) => { cts.Cancel(); token.ThrowIfCancellationRequested(); return ValueTask.FromResult(OperationResult<int>.Success(1)); });
    var actual = await ThrowsAsync<OperationCanceledException>(() => Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 1, context, cts.Token).AsTask());
    Assert(actual.CancellationToken == cts.Token && handler.DisposeCalls == 1);
});
await Check("asynchronous-disposal-is-awaited-before-completion", async () =>
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handler = new AsyncHandler(async () => { entered.SetResult(); await release.Task; });
    var dispatch = Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 2, context).AsTask();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(!dispatch.IsCompleted && handler.AsyncDisposeCalls == 1);
    release.SetResult();
    Assert((await dispatch.WaitAsync(TimeSpan.FromSeconds(5))).Value == 2);
});
await Check("async-disposal-preferred-over-sync-without-double-dispose", async () =>
{
    var handler = new AsyncHandler(() => ValueTask.CompletedTask);
    await Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 2, context);
    Assert(handler.AsyncDisposeCalls == 1 && handler.SyncDisposeCalls == 0);
});
await Check("faulty-null-result-rejected-and-handler-disposed", async () =>
{
    var handler = new Handler((_, _, _) => ValueTask.FromResult<OperationResult<int>>(null!));
    await ThrowsAsync<InvalidOperationException>(() => Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 1, context).AsTask());
    Assert(handler.DisposeCalls == 1);
});
await Check("faulty-null-factory-result-rejected", async () =>
{
    await ThrowsAsync<InvalidOperationException>(() => Dispatcher(() => null!).DispatchAsync<int, int>("test.run", 1, context).AsTask());
});
await Check("factory-exception-is-not-converted-to-business-error", async () =>
{
    var expected = new ApplicationException("factory failure");
    var actual = await ThrowsAsync<ApplicationException>(() => Dispatcher(() => throw expected).DispatchAsync<int, int>("test.run", 1, context).AsTask());
    Assert(ReferenceEquals(actual, expected));
});
await Check("cleanup-only-failure-propagates", async () =>
{
    var expected = new ApplicationException("cleanup failure");
    var handler = new Handler(cleanup: () => throw expected);
    var actual = await ThrowsAsync<ApplicationException>(() => Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 1, context).AsTask());
    Assert(ReferenceEquals(expected, actual) && handler.DisposeCalls == 1);
});
await Check("execution-and-cleanup-failures-both-preserved-in-order", async () =>
{
    var execution = new ApplicationException("execution");
    var cleanup = new ApplicationException("cleanup");
    var handler = new Handler((_, _, _) => throw execution, () => throw cleanup);
    var actual = await ThrowsAsync<AggregateException>(() => Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 1, context).AsTask());
    Assert(actual.InnerExceptions.Count == 2 && ReferenceEquals(actual.InnerExceptions[0], execution) && ReferenceEquals(actual.InnerExceptions[1], cleanup) && handler.DisposeCalls == 1);
});
await Check("cancellation-plus-cleanup-failure-retains-cancellation-token", async () =>
{
    using var cts = new CancellationTokenSource();
    var handler = new Handler((_, _, token) => { cts.Cancel(); throw new OperationCanceledException(token); }, () => throw new ApplicationException("cleanup"));
    var actual = await ThrowsAsync<AggregateException>(() => Dispatcher(() => handler).DispatchAsync<int, int>("test.run", 1, context, cts.Token).AsTask());
    Assert(actual.InnerExceptions[0] is OperationCanceledException canceled && canceled.CancellationToken == cts.Token && handler.DisposeCalls == 1);
});
await Check("concurrent-dispatches-use-independent-owned-handlers", async () =>
{
    const int count = 64;
    var factoryCalls = 0; var entered = 0; var disposed = 0;
    var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var dispatcher = Dispatcher(() =>
    {
        Interlocked.Increment(ref factoryCalls);
        return new Handler(async (request, supplied, _) =>
        {
            Assert(ReferenceEquals(supplied, context));
            if (Interlocked.Increment(ref entered) == count) allEntered.TrySetResult();
            await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return OperationResult<int>.Success(request);
        }, () => Interlocked.Increment(ref disposed));
    });
    var results = await Task.WhenAll(Enumerable.Range(0, count).Select(value => Task.Run(async () =>
        await dispatcher.DispatchAsync<int, int>("test.run", value, context))));
    Assert(factoryCalls == count && entered == count && disposed == count && results.Select(x => x.Value).Order().SequenceEqual(Enumerable.Range(0,count)));
});
await Check("independent-callers-share-one-business-contract-and-handler", async () =>
{
    var dispatcher = Dispatcher(() => new Handler((request, _, _) => ValueTask.FromResult(OperationResult<int>.Success(request * 3))));
    async Task<int> CallerOne(int value) => (await dispatcher.DispatchAsync<int, int>("test.run", value, context)).Value;
    async Task<int> CallerTwo(int value) => (await dispatcher.DispatchAsync<int, int>("test.run", value, context)).Value;
    Assert(await CallerOne(4) == 12 && await CallerTwo(4) == 12);
});
await Check("core-assembly-has-only-bcl-references", () => Sync(() =>
{
    var names = typeof(OperationDispatcher).Assembly.GetReferencedAssemblies().Select(x => x.Name!).ToArray();
    Assert(names.All(x => x.StartsWith("System.", StringComparison.Ordinal) || x == "netstandard"), string.Join(",", names));
}));

var shortDeadline = TimeSpan.FromMilliseconds(50);
var longDeadline = TimeSpan.FromHours(1);
var deadlineWatchdog = TimeSpan.FromSeconds(10); // Only a hang guard, not a timing assertion.

void AssertDeadlineFailure(OperationResult<int> result)
{
    Assert(OperationDeadline.DeadlineExceededCode == "operation.deadline_exceeded");
    Assert(!result.IsSuccess && result.Error.Code == OperationDeadline.DeadlineExceededCode &&
        result.Error.Message == "The operation deadline expired.");
}

await Check("operation-deadline-validates-timeout-bounds", () => Sync(() =>
{
    foreach (var timeout in new[] { TimeSpan.Zero, TimeSpan.FromTicks(-1), longDeadline.Add(TimeSpan.FromTicks(1)) })
        Assert(Throws<ArgumentOutOfRangeException>(() => new OperationDeadline(timeout)).ParamName == "timeout");
    Assert(new OperationDeadline(longDeadline).Timeout == longDeadline);
    Assert(new OperationDeadline(TimeSpan.FromTicks(1)).Timeout == TimeSpan.FromTicks(1));
}));
await Check("operation-deadline-rejects-null-operation", async () =>
{
    var error = await ThrowsAsync<ArgumentNullException>(() => new OperationDeadline(longDeadline).ExecuteAsync<int>(null!).AsTask());
    Assert(error.ParamName == "operation");
});
await Check("operation-deadline-pre-canceled-caller-skips-operation", async () =>
{
    using var caller = new CancellationTokenSource();
    caller.Cancel();
    var clock = new DeadlineTestClock();
    var calls = 0;
    var error = await ThrowsAsync<OperationCanceledException>(() => new OperationDeadline(longDeadline, clock)
        .ExecuteAsync(_ => { calls++; return ValueTask.FromResult(OperationResult<int>.Success(1)); }, caller.Token).AsTask());
    Assert(error.CancellationToken == caller.Token && calls == 0 && clock.Timer is null);
});
await Check("operation-deadline-preserves-immediate-success-and-business-failure", async () =>
{
    var deadline = new OperationDeadline(longDeadline);
    var calls = 0;
    foreach (var result in new[] { OperationResult<int>.Success(7), OperationResult<int>.Failure(new("business.denied", "Denied.")) })
    {
        var actual = await deadline.ExecuteAsync(token =>
        {
            calls++;
            Assert(token.CanBeCanceled && !token.IsCancellationRequested);
            return ValueTask.FromResult(result);
        });
        Assert(ReferenceEquals(actual, result));
    }
    Assert(calls == 2);
});
await Check("operation-deadline-default-clock-expiry-returns-exact-failure", async () =>
{
    var calls = 0;
    var result = await new OperationDeadline(shortDeadline, timeProvider: null).ExecuteAsync<int>(async token =>
    {
        calls++;
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return OperationResult<int>.Success(1);
    }).AsTask().WaitAsync(deadlineWatchdog);
    AssertDeadlineFailure(result);
    Assert(calls == 1);
});
await Check("operation-deadline-does-not-abandon-work-that-ignores-cancellation", async () =>
{
    var clock = new DeadlineTestClock();
    var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var expected = OperationResult<int>.Success(7);
    var pending = new OperationDeadline(shortDeadline, clock).ExecuteAsync(async token =>
    {
        entered.SetResult(token);
        await release.Task;
        return expected;
    }).AsTask();
    try
    {
        var token = await entered.Task.WaitAsync(deadlineWatchdog);
        Assert(clock.Timer?.DueTime == shortDeadline && !token.IsCancellationRequested);
        clock.Expire();
        Assert(token.IsCancellationRequested && !pending.IsCompleted);
    }
    finally { release.TrySetResult(); }
    Assert(ReferenceEquals(await pending.WaitAsync(deadlineWatchdog), expected) && clock.Timer?.Disposed == true);
});
await Check("operation-deadline-caller-cancellation-reaches-linked-token", async () =>
{
    using var caller = new CancellationTokenSource();
    var clock = new DeadlineTestClock();
    var error = await ThrowsAsync<OperationCanceledException>(() => new OperationDeadline(longDeadline, clock)
        .ExecuteAsync<int>(async token =>
        {
            Assert(token != caller.Token && !token.IsCancellationRequested);
            caller.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return OperationResult<int>.Success(1);
        }, caller.Token).AsTask().WaitAsync(deadlineWatchdog));
    Assert(error.CancellationToken == caller.Token && clock.Timer?.Disposed == true);
});
foreach (var cancelPeer in new[] { false, true })
    await Check(cancelPeer ? "operation-deadline-shared-policy-preserves-peer-caller-cancellation" :
        "operation-deadline-shared-policy-preserves-peer-success", async () =>
    {
        var clock = new DeadlineTestClock();
        var deadline = new OperationDeadline(shortDeadline, clock);
        using var peerCaller = new CancellationTokenSource();
        var firstEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedPeer = OperationResult<int>.Success(2);

        Task<OperationResult<int>> Start(TaskCompletionSource<CancellationToken> entered, TaskCompletionSource release,
            OperationResult<int> result, CancellationToken callerToken = default) => Task.Run(async () =>
            await deadline.ExecuteAsync(async token =>
            {
                entered.SetResult(token);
                await release.Task;
                token.ThrowIfCancellationRequested();
                return result;
            }, callerToken));

        var first = Start(firstEntered, releaseFirst, OperationResult<int>.Success(1));
        try
        {
            // Capture timer ownership before scheduling the peer; both operations stay gated.
            var firstToken = await firstEntered.Task.WaitAsync(deadlineWatchdog);
            var firstTimer = clock.Timers.Single();
            var peer = Start(peerEntered, releasePeer, expectedPeer, peerCaller.Token);
            var peerToken = await peerEntered.Task.WaitAsync(deadlineWatchdog);
            Assert(clock.Timers.Count == 2, "Each call must create its own timer.");
            var peerTimer = clock.Timers[1];
            Assert(firstToken != peerToken && !firstToken.IsCancellationRequested && !peerToken.IsCancellationRequested);
            Assert(!first.IsCompleted && !peer.IsCompleted && !firstTimer.Disposed && !peerTimer.Disposed);

            firstTimer.Fire();
            Assert(firstToken.IsCancellationRequested && !peerToken.IsCancellationRequested,
                "Firing the first timer must cancel only the first operation.");
            releaseFirst.SetResult();
            AssertDeadlineFailure(await first.WaitAsync(deadlineWatchdog));
            Assert(!peerToken.IsCancellationRequested && !peer.IsCompleted && !peerTimer.Disposed,
                "Finishing the expired call must leave the peer and its timer active.");

            if (cancelPeer) peerCaller.Cancel();
            Assert(peerToken.IsCancellationRequested == cancelPeer);
            releasePeer.SetResult();
            if (cancelPeer)
            {
                var error = await ThrowsAsync<OperationCanceledException>(() => peer.WaitAsync(deadlineWatchdog));
                Assert(error.CancellationToken == peerCaller.Token);
            }
            else
                Assert(ReferenceEquals(await peer.WaitAsync(deadlineWatchdog), expectedPeer));
            Assert(clock.Timers.Count == 2 && firstTimer.DisposeCalls == 1 && peerTimer.DisposeCalls == 1,
                "Both calls must dispose their own timers exactly once.");
        }
        finally
        {
            releaseFirst.TrySetResult();
            releasePeer.TrySetResult();
        }
    });
await Check("operation-deadline-caller-cancellation-wins-after-expiry", async () =>
{
    using var caller = new CancellationTokenSource();
    var clock = new DeadlineTestClock();
    var error = await ThrowsAsync<OperationCanceledException>(() => new OperationDeadline(shortDeadline, clock)
        .ExecuteAsync<int>(async token =>
        {
            clock.Expire();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { caller.Cancel(); throw; }
            return OperationResult<int>.Success(1);
        }, caller.Token).AsTask().WaitAsync(deadlineWatchdog));
    Assert(error.CancellationToken == caller.Token);
});
await Check("operation-deadline-preserves-foreign-cancellation-after-expiry", async () =>
{
    using var foreign = new CancellationTokenSource();
    foreign.Cancel();
    var expected = new OperationCanceledException(foreign.Token);
    var clock = new DeadlineTestClock();
    var actual = await ThrowsAsync<OperationCanceledException>(() => new OperationDeadline(shortDeadline, clock)
        .ExecuteAsync<int>(async token =>
        {
            clock.Expire();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { throw expected; }
            return OperationResult<int>.Success(1);
        }).AsTask().WaitAsync(deadlineWatchdog));
    Assert(ReferenceEquals(actual, expected));
});
await Check("operation-deadline-does-not-convert-token-match-before-expiry", async () =>
{
    OperationCanceledException? expected = null;
    var clock = new DeadlineTestClock();
    var actual = await ThrowsAsync<OperationCanceledException>(() => new OperationDeadline(longDeadline, clock)
        .ExecuteAsync<int>(token =>
        {
            expected = new OperationCanceledException(token);
            throw expected;
        }).AsTask());
    Assert(ReferenceEquals(actual, expected) && clock.Timer?.Disposed == true);
});
await Check("operation-deadline-preserves-dispatch-handler-fault", async () =>
{
    var expected = new ApplicationException("handler fault");
    var handler = new Handler((_, _, _) => throw expected);
    var clock = new DeadlineTestClock();
    var actual = await ThrowsAsync<ApplicationException>(() => new OperationDeadline(longDeadline, clock)
        .DispatchAsync<int, int>(Dispatcher(() => handler), "test.run", 1, context).AsTask());
    Assert(ReferenceEquals(actual, expected) && handler.DisposeCalls == 1 && clock.Timer?.Disposed == true);
});
await Check("operation-deadline-rejects-null-result", async () =>
{
    var clock = new DeadlineTestClock();
    await ThrowsAsync<InvalidOperationException>(() => new OperationDeadline(longDeadline, clock)
        .ExecuteAsync(_ => ValueTask.FromResult<OperationResult<int>>(null!)).AsTask());
    Assert(clock.Timer?.Disposed == true);
});
await Check("operation-deadline-dispatch-validates-arguments-before-work", async () =>
{
    var clock = new DeadlineTestClock();
    var deadline = new OperationDeadline(longDeadline, clock);
    var calls = 0;
    var dispatcher = Dispatcher(() => { calls++; return new Handler(); });
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    Assert((await ThrowsAsync<ArgumentNullException>(() => deadline
        .DispatchAsync<int, int>(null!, "Bad", 1, null!, canceled.Token).AsTask())).ParamName == "dispatcher");
    Assert((await ThrowsAsync<ArgumentException>(() => deadline
        .DispatchAsync<int, int>(dispatcher, "Bad", 1, null!, canceled.Token).AsTask())).ParamName == "value");
    Assert((await ThrowsAsync<ArgumentNullException>(() => deadline
        .DispatchAsync<int, int>(dispatcher, "test.run", 1, null!, canceled.Token).AsTask())).ParamName == "context");
    Assert((await ThrowsAsync<OperationCanceledException>(() => deadline
        .DispatchAsync<int, int>(dispatcher, "test.run", 1, context, canceled.Token).AsTask())).CancellationToken == canceled.Token);
    Assert(calls == 0 && clock.Timer is null);
});
await Check("operation-deadline-dispatch-runs-registered-handler-and-disposes-timer", async () =>
{
    var clock = new DeadlineTestClock();
    var handler = new Handler((request, suppliedContext, token) =>
    {
        Assert(ReferenceEquals(suppliedContext, context) && !token.IsCancellationRequested);
        return ValueTask.FromResult(OperationResult<int>.Success(request * 2));
    });
    var result = await new OperationDeadline(longDeadline, clock)
        .DispatchAsync<int, int>(Dispatcher(() => handler), "test.run", 6, context);
    Assert(result.Value == 12 && handler.DisposeCalls == 1 && clock.Timer?.Disposed == true);
});

foreach (var useBudget in new[] { false, true })
    await Check(useBudget ? "operation-deadline-expiry-releases-concurrency-permit" :
        "operation-deadline-dispatch-expiry-disposes-handler-and-observes-canceled", async () =>
    {
        var clock = new DeadlineTestClock();
        var deadline = new OperationDeadline(shortDeadline, clock);
        var budget = new OperationConcurrencyBudget(1);
        var observed = new List<OperationDispatchOutcome>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (_, _, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return OperationResult<int>.Success(1);
        });
        var dispatcher = Dispatcher(() => handler, completion => observed.Add(completion.Outcome));
        var pending = (useBudget
            ? deadline.ExecuteAsync(token => budget.DispatchAsync<int, int>(dispatcher, "test.run", 1, context, token))
            : deadline.DispatchAsync<int, int>(dispatcher, "test.run", 1, context)).AsTask();
        await entered.Task.WaitAsync(deadlineWatchdog);
        try { Assert(!useBudget || budget.GetSnapshot().ActiveOperations == 1); }
        finally { clock.Expire(); }
        AssertDeadlineFailure(await pending.WaitAsync(deadlineWatchdog));
        Assert(handler.DisposeCalls == 1 && observed.SequenceEqual([OperationDispatchOutcome.Canceled]));
        Assert(budget.GetSnapshot().ActiveOperations == 0);
    });

await Check("operation-deadline-preserves-capacity-rejection", async () =>
{
    var clock = new DeadlineTestClock();
    var budget = new OperationConcurrencyBudget(1);
    await budget.DrainAsync();
    var dispatcher = Dispatcher(() => throw new InvalidOperationException("A rejected call must not create a handler."));
    var expected = await budget.DispatchAsync<int, int>(dispatcher, "test.run", 1, context);
    var actual = await new OperationDeadline(shortDeadline, clock).ExecuteAsync(
        token => budget.DispatchAsync<int, int>(dispatcher, "test.run", 1, context, token));
    Assert(ReferenceEquals(expected, actual) && actual.Error.Code == OperationConcurrencyBudget.CapacityExceededCode);
    Assert(clock.Timer?.Disposed == true);
});

await Check("operation-deadline-preserves-expiry-and-cleanup-aggregate", async () =>
{
    var clock = new DeadlineTestClock();
    var cleanup = new IOException("cleanup failed");
    OperationCanceledException? cancellation = null;
    var handler = new Handler((_, _, token) =>
    {
        clock.Expire();
        Assert(token.IsCancellationRequested);
        throw (cancellation = new OperationCanceledException(token));
    }, () => throw cleanup);
    var error = await ThrowsAsync<AggregateException>(() => new OperationDeadline(shortDeadline, clock)
        .DispatchAsync<int, int>(Dispatcher(() => handler), "test.run", 1, context).AsTask());
    Assert(error.InnerExceptions.Count == 2 && ReferenceEquals(error.InnerExceptions[0], cancellation)
        && ReferenceEquals(error.InnerExceptions[1], cleanup));
    Assert(handler.DisposeCalls == 1 && clock.Timer?.Disposed == true);
});

var logTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
var logTraceId = ActivityTraceId.CreateFromString("01010101010101010101010101010101");
var logSpanId = ActivitySpanId.CreateFromString("0202020202020202");
OperationDispatchCompletion LogCompletion(OperationDispatchOutcome outcome, ActivityTraceId? trace = null,
    ActivitySpanId? span = null, TimeSpan? duration = null) => new(outcome, duration ?? TimeSpan.FromMilliseconds(2), trace, span);
OperationDispatchCompletionLogRecord ProjectLog(OperationDispatchCompletion completion, bool includeCorrelation = true)
    => OperationDispatchCompletionLogRecord.ProjectOrNull(completion, logTime, includeCorrelation)
        ?? throw new InvalidOperationException("The projection unexpectedly rejected the record.");

await Check("dispatch-outcome-enum-is-the-pinned-native-set", () => Sync(() =>
{
    // Adding or renaming an outcome changes the histogram tags and the log contract; revise both first.
    Assert(Enum.GetNames<OperationDispatchOutcome>().SequenceEqual(new[] { "Success", "Failure", "Canceled", "Fault" }));
    Assert(Enum.GetValues<OperationDispatchOutcome>().Select(value => (int)value).SequenceEqual(new[] { 0, 1, 2, 3 }));
}));

await Check("completion-log-maps-each-outcome-to-a-fixed-severity", () => Sync(() =>
{
    var expected = new (OperationDispatchOutcome Outcome, string Name, string Severity)[]
    {
        (OperationDispatchOutcome.Success, "success", "info"),
        (OperationDispatchOutcome.Failure, "failure", "info"),
        (OperationDispatchOutcome.Canceled, "canceled", "info"),
        (OperationDispatchOutcome.Fault, "fault", "error"),
        ((OperationDispatchOutcome)4, "unknown", "warn"),
        ((OperationDispatchOutcome)(-1), "unknown", "warn"),
        ((OperationDispatchOutcome)int.MaxValue, "unknown", "warn")
    };
    foreach (var (outcome, name, severity) in expected)
    {
        var record = ProjectLog(LogCompletion(outcome));
        Assert(record.Outcome == name && record.Severity == severity, $"{outcome}: {record.Outcome}/{record.Severity}");
        Assert(record.EventName == OperationDispatchCompletion.EventName);
        var fields = record.ToFields();
        Assert((string)fields[2].Value == severity && (string)fields[3].Value == name, $"{outcome}: fields differ");
    }
}));

await Check("completion-log-exposes-only-allowlisted-fields", () => Sync(() =>
{
    var type = typeof(OperationDispatchCompletionLogRecord);
    Assert(type.IsSealed && type.GetConstructors().Length == 0, "The record must have no public constructor.");
    var instance = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
    Assert(instance.Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(new[]
        { "DurationMs", "EventName", "Outcome", "Severity", "SpanId", "TimestampUtc", "TraceId" }));
    Assert(instance.All(property => property.SetMethod is null), "Record properties must be get-only.");
    const System.Reflection.BindingFlags publicMembers = System.Reflection.BindingFlags.Public |
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly;
    Assert(type.GetFields(publicMembers).Length == 0 && type.GetEvents(publicMembers).Length == 0 &&
        type.GetNestedTypes().Length == 0, "The record must not expose fields, events or nested types.");
    var members = type.GetMembers(publicMembers).Select(member => member.MemberType + " " + member.Name)
        .Order(StringComparer.Ordinal).ToArray();
    Assert(members.SequenceEqual(new[]
    {
        "Method ProjectOrNull", "Method ToFields", "Method get_DurationMs", "Method get_EventName", "Method get_FieldNames",
        "Method get_Outcome", "Method get_Severity", "Method get_SpanId", "Method get_TimestampUtc", "Method get_TraceId",
        "Property DurationMs", "Property EventName", "Property FieldNames", "Property Outcome", "Property Severity",
        "Property SpanId", "Property TimestampUtc", "Property TraceId"
    }.Order(StringComparer.Ordinal)), "Public surface: " + string.Join(", ", members));
    Assert(OperationDispatchCompletionLogRecord.FieldNames.SequenceEqual(new[]
        { "event_name", "timestamp_utc", "severity", "outcome", "duration_ms", "trace_id", "span_id" }));
    Assert(OperationDispatchCompletionLogRecord.FieldNames is not string[], "The field-name list must not be a mutable array.");

    var correlated = ProjectLog(LogCompletion(OperationDispatchOutcome.Success, logTraceId, logSpanId)).ToFields();
    Assert(correlated.Select(field => field.Key).SequenceEqual(OperationDispatchCompletionLogRecord.FieldNames));
    var uncorrelated = ProjectLog(LogCompletion(OperationDispatchOutcome.Success)).ToFields();
    Assert(uncorrelated.Select(field => field.Key).SequenceEqual(OperationDispatchCompletionLogRecord.FieldNames.Take(5)));
    Assert(correlated is not List<KeyValuePair<string, object>> && correlated is not KeyValuePair<string, object>[],
        "Fields must be a read-only snapshot.");
}));

await Check("completion-log-matches-the-draft-synthetic-example", () => Sync(() =>
{
    var fields = ProjectLog(LogCompletion(OperationDispatchOutcome.Success, logTraceId, logSpanId)).ToFields();
    Assert(fields.Count == 7);
    Assert((string)fields[0].Value == "cehpalon.operation.dispatch.completed");
    Assert((DateTimeOffset)fields[1].Value == logTime && ((DateTimeOffset)fields[1].Value).Offset == TimeSpan.Zero);
    Assert((string)fields[2].Value == "info" && (string)fields[3].Value == "success");
    Assert((double)fields[4].Value == 2d);
    Assert((string)fields[5].Value == "01010101010101010101010101010101" && (string)fields[6].Value == "0202020202020202");
}));

await Check("completion-log-includes-ids-only-together-and-when-permitted", () => Sync(() =>
{
    var both = ProjectLog(LogCompletion(OperationDispatchOutcome.Fault, logTraceId, logSpanId));
    Assert(both.TraceId == "01010101010101010101010101010101" && both.SpanId == "0202020202020202");
    var cases = new (string Name, OperationDispatchCompletion Completion, bool Permitted)[]
    {
        ("not-permitted", LogCompletion(OperationDispatchOutcome.Success, logTraceId, logSpanId), false),
        ("absent", LogCompletion(OperationDispatchOutcome.Success), true),
        ("trace-only", LogCompletion(OperationDispatchOutcome.Success, logTraceId, null), true),
        ("span-only", LogCompletion(OperationDispatchOutcome.Success, null, logSpanId), true),
        ("zero-trace", LogCompletion(OperationDispatchOutcome.Success, default(ActivityTraceId), logSpanId), true),
        ("zero-span", LogCompletion(OperationDispatchOutcome.Success, logTraceId, default(ActivitySpanId)), true)
    };
    foreach (var (name, completion, permitted) in cases)
    {
        var record = ProjectLog(completion, permitted);
        Assert(record.TraceId is null && record.SpanId is null && record.ToFields().Count == 5, name);
        Assert(record.Outcome == "success" && record.DurationMs == 2d, name + " kept the required fields");
    }
}));

await Check("completion-log-rejects-records-with-invalid-required-fields", () => Sync(() =>
{
    var valid = LogCompletion(OperationDispatchOutcome.Success, logTraceId, logSpanId);
    foreach (var offset in new[] { TimeSpan.FromHours(7), TimeSpan.FromMinutes(-30), TimeSpan.FromHours(14) })
        Assert(OperationDispatchCompletionLogRecord.ProjectOrNull(valid, new DateTimeOffset(2000, 1, 1, 0, 0, 0, offset), true) is null,
            "A non-UTC timestamp must reject the record: " + offset);
    foreach (var duration in new[] { TimeSpan.FromTicks(-1), TimeSpan.MinValue })
        Assert(OperationDispatchCompletionLogRecord.ProjectOrNull(LogCompletion(OperationDispatchOutcome.Success, logTraceId, logSpanId, duration),
            logTime, true) is null, "A negative duration must reject the record.");
    Assert(OperationDispatchCompletionLogRecord.ProjectOrNull(valid, default, true) is null,
        "An unset timestamp must reject the record.");
    var latest = OperationDispatchCompletionLogRecord.ProjectOrNull(valid, DateTimeOffset.MaxValue, true);
    Assert(latest?.TimestampUtc == DateTimeOffset.MaxValue, "Other UTC values are the host's responsibility.");
    Assert(ProjectLog(LogCompletion(OperationDispatchOutcome.Success, duration: TimeSpan.Zero)).DurationMs == 0d);
    var tick = ProjectLog(LogCompletion(OperationDispatchOutcome.Success, duration: TimeSpan.FromTicks(1))).DurationMs;
    Assert(tick == 0.0001d && double.IsFinite(tick));
    var largest = ProjectLog(LogCompletion(OperationDispatchOutcome.Success, duration: TimeSpan.MaxValue)).DurationMs;
    Assert(double.IsFinite(largest) && largest > 0);
}));

await Check("completion-log-projects-live-dispatch-without-private-context", async () =>
{
    var records = new List<OperationDispatchCompletionLogRecord?>();
    var permitted = true;
    var registry = new OperationRegistryBuilder()
        .Register<int, int>("test.run", () => new Handler((request, _, _) => ValueTask.FromResult(request < 0
            ? OperationResult<int>.Failure(new OperationError("private.failure-code", "private failure message"))
            : OperationResult<int>.Success(request))))
        .Build();
    var dispatcher = new OperationDispatcher(registry, completion =>
        records.Add(OperationDispatchCompletionLogRecord.ProjectOrNull(completion, DateTimeOffset.UtcNow, permitted)));
    var privateContext = new OperationContext("private-correlation",
        new Dictionary<string, string> { ["private-key"] = "private-value", ["tenant"] = "synthetic-tenant-a" });
    using (var activity = new Activity("private-activity").SetIdFormat(ActivityIdFormat.W3C).Start())
    {
        activity.AddBaggage("private-baggage", "private-value");
        activity.AddTag("private-tag", "private-value");
        Assert((await dispatcher.DispatchAsync<int, int>("test.run", 5, privateContext)).Value == 5);
        Assert(!(await dispatcher.DispatchAsync<int, int>("test.run", -1, privateContext)).IsSuccess);
        permitted = false;
        Assert((await dispatcher.DispatchAsync<int, int>("test.run", 6, privateContext)).Value == 6);
        Assert(records.Count == 3 && records.All(record => record is not null));
        Assert(records[0]!.TraceId == activity.TraceId.ToHexString() && records[0]!.SpanId == activity.SpanId.ToHexString());
        Assert(records.Select(record => record!.Outcome).SequenceEqual(new[] { "success", "failure", "success" }));
        Assert(records[1]!.TraceId == records[0]!.TraceId);
        Assert(records[2]!.TraceId is null && records[2]!.SpanId is null);
    }
    var rendered = string.Join("|", records.SelectMany(record => record!.ToFields())
        .Select(field => field.Key + "=" + Convert.ToString(field.Value, System.Globalization.CultureInfo.InvariantCulture)));
    foreach (var sentinel in new[] { "private", "synthetic-tenant-a", "test.run", "tenant" })
        Assert(!rendered.Contains(sentinel, StringComparison.OrdinalIgnoreCase), "Projected fields leaked: " + sentinel);
    Assert(records.All(record => record!.TimestampUtc.Offset == TimeSpan.Zero && record.DurationMs >= 0));
});

await Check("local-root-ingress-propagator-extracts-nothing-without-reading-the-carrier", () => Sync(() =>
{
    var reads = 0;
    var carrier = new Dictionary<string, string>
    {
        ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        ["tracestate"] = "vendor=private",
        ["baggage"] = "private-key=private-value",
        ["Request-Id"] = "|private.1.",
        ["Correlation-Context"] = "private-key=private-value",
    };
    void Getter(object? source, string name, out string? value, out IEnumerable<string>? values)
    {
        reads++;
        value = ((Dictionary<string, string>)source!).GetValueOrDefault(name);
        values = null;
    }
    var propagator = new LocalRootIngressPropagator();
    // The control proves the carrier would be adopted by the runtime default.
    DistributedContextPropagator.CreateDefaultPropagator().ExtractTraceIdAndState(carrier, Getter, out var controlId, out _);
    Assert(controlId == carrier["traceparent"] && reads > 0, "Control propagator did not read the carrier.");
    reads = 0;
    propagator.ExtractTraceIdAndState(carrier, Getter, out var traceId, out var traceState);
    var baggage = propagator.ExtractBaggage(carrier, Getter);
    Assert(traceId is null && traceState is null && baggage is null, "Ingress context was extracted.");
    propagator.ExtractTraceIdAndState(null, null, out traceId, out traceState);
    Assert(traceId is null && traceState is null && propagator.ExtractBaggage(null, null) is null && reads == 0,
        "The carrier must not be read: " + reads);
}));

await Check("local-root-ingress-propagator-delegates-injection-unchanged", () => Sync(() =>
{
    try { _ = new LocalRootIngressPropagator(null!); throw new Exception("Null egress accepted."); }
    catch (ArgumentNullException) { }
    var egress = DistributedContextPropagator.CreateDefaultPropagator();
    var propagator = new LocalRootIngressPropagator(egress);
    Assert(propagator.Fields.SequenceEqual(egress.Fields), "Fields must match the egress propagator.");
    using var activity = new Activity("egress").SetIdFormat(ActivityIdFormat.W3C).Start();
    activity.TraceStateString = "vendor=value";
    activity.AddBaggage("key", "value");
    Dictionary<string, string> Inject(DistributedContextPropagator source)
    {
        var headers = new Dictionary<string, string>();
        source.Inject(activity, headers, (target, name, value) => ((Dictionary<string, string>)target!)[name] = value);
        return headers;
    }
    var (expected, actual) = (Inject(egress), Inject(propagator));
    Assert(expected.Count > 0 && expected.OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .SequenceEqual(actual.OrderBy(pair => pair.Key, StringComparer.Ordinal)), "Injection changed.");
    Assert(actual["traceparent"] == activity.Id, "Injected traceparent must be the current activity.");
    Assert(typeof(LocalRootIngressPropagator).IsSealed && typeof(LocalRootIngressPropagator).GetConstructors().Length == 2);
}));

var output = new
{
    observedAtUtc = DateTimeOffset.UtcNow,
    framework = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    scope = "BCL-only experimental Core component contracts. Not tenant/identity authority, supported-Windows/hosted-CI/transport/provider/E2E/benchmark/production qualification.",
    passed = checks.Count - failures,
    failed = failures,
    tests = checks
};
var json = JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true });
var outputArgument = args.SingleOrDefault(x => x.StartsWith("--output=", StringComparison.Ordinal));
if (outputArgument is not null)
{
    var path = Path.GetFullPath(outputArgument[9..]);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    await File.WriteAllTextAsync(path, json + "\n");
}
Console.WriteLine(json);
return failures == 0 ? 0 : 1;

sealed class Handler(
    Func<int, OperationContext, CancellationToken, ValueTask<OperationResult<int>>>? action = null,
    Action? cleanup = null) : IOperationHandler<int, int>, IDisposable
{
    public int DisposeCalls { get; private set; }
    public ValueTask<OperationResult<int>> HandleAsync(int request, OperationContext context, CancellationToken cancellationToken)
        => action?.Invoke(request, context, cancellationToken) ?? ValueTask.FromResult(OperationResult<int>.Success(request));
    public void Dispose() { DisposeCalls++; cleanup?.Invoke(); }
}

sealed class AsyncHandler(Func<ValueTask> cleanup) : IOperationHandler<int, int>, IAsyncDisposable, IDisposable
{
    public int AsyncDisposeCalls { get; private set; }
    public int SyncDisposeCalls { get; private set; }
    public ValueTask<OperationResult<int>> HandleAsync(int request, OperationContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(OperationResult<int>.Success(request));
    public async ValueTask DisposeAsync() { AsyncDisposeCalls++; await cleanup(); }
    public void Dispose() => SyncDisposeCalls++;
}

sealed class DeadlineTestClock : TimeProvider
{
    private readonly List<ProbeTimer> timers = [];
    public IReadOnlyList<ProbeTimer> Timers => timers;
    public ProbeTimer? Timer => timers.Count == 0 ? null : timers[^1];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ProbeTimer(callback, state, dueTime);
        timers.Add(timer);
        return timer;
    }

    public void Expire() => (Timer ?? throw new InvalidOperationException("No deadline timer was created.")).Fire();

    public sealed class ProbeTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private int disposeCalls;
        public TimeSpan DueTime { get; } = dueTime;
        public int DisposeCalls => Volatile.Read(ref disposeCalls);
        public bool Disposed => DisposeCalls != 0;
        public void Fire() { if (!Disposed) callback(state); }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Increment(ref disposeCalls);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
