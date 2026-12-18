using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cehpalon.Engine.Composition;
using Cehpalon.Engine.Core;
using Cehpalon.Engine.Transports.GraphQL;
using Cehpalon.Engine.Transports.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// ADR-0057 Lane S: shutdown and recovery visibility as exact counts on loopback fixtures.
// This process runs nothing else and every check is serialized, so the process-wide Core and Composition
// histograms count only the current check's work. Each control names the one marker its broken fixture must
// trip, and that marker occurs once in the check it targets.
const string coldProbe = "--cold-dispatch-histogram";
const string coldControl = "--cold-dispatch-histogram-no-overlap";
const string coldGraphQLProbe = "--cold-dispatch-histogram-graphql";
const string coldGraphQLControl = "--cold-dispatch-histogram-graphql-no-overlap";
if (args is [coldProbe or coldControl or coldGraphQLProbe or coldGraphQLControl])
{
    try
    {
        Console.WriteLine(await LaneS.ColdHistogramAsync(forceOverlap: args[0] is coldProbe or coldGraphQLProbe,
            graphQL: args[0] is coldGraphQLProbe or coldGraphQLControl));
        return 0;
    }
    catch (LaneSFailure failure) when (failure.Marker == LaneS.ColdOverlapMarker)
    {
        Console.Error.WriteLine(failure.Message);
        return 2;
    }
}

var checks = new List<object>();
var failed = 0;
async Task Check(string name, Func<Task<string?>> action)
{
    try
    {
        var note = await action();
        checks.Add(note is null ? new { name, passed = true } : new { name, passed = true, note });
    }
    catch (Exception error)
    {
        failed++;
        checks.Add(new { name, passed = false, error = error.ToString() });
    }
}
async Task Control(string name, string marker, Func<Task> broken) => await Check(name, async () =>
{
    try { await broken(); }
    catch (LaneSFailure failure) when (failure.Marker == marker) { return "failed as expected: " + failure.Message; }
    throw new LaneSFailure("control", $"The broken fixture did not fail with [{marker}].");
});

// Core publishes its process-wide dispatch histogram on the first registered dispatch, and dispatches that race
// that publication record no point by design. One unobserved dispatch before any listener exists publishes it,
// so the existing Lane S rows start with the instrument in place. Cold checks run in separate processes.
await Check("cold-http-dispatch-observes-first-publication-overlap", () => RunColdChildAsync(coldProbe, 0));
await Check("control-cold-http-without-overlap-fails-overlap-assertion", () => RunColdChildAsync(coldControl, 2));
await Check("cold-graphql-field-observes-first-publication-overlap", () => RunColdChildAsync(coldGraphQLProbe, 0));
await Check("control-cold-graphql-without-overlap-fails-overlap-assertion", () => RunColdChildAsync(coldGraphQLControl, 2));

async Task<string?> RunColdChildAsync(string argument, int expectedExit)
{
    var launcher = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test launcher path.");
    var start = new ProcessStartInfo(launcher) { RedirectStandardOutput = true, RedirectStandardError = true };
    if (string.Equals(Path.GetFileNameWithoutExtension(launcher), "dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(LaneS).Assembly.Location);
    start.ArgumentList.Add(argument);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the cold probe.");
    var stdout = child.StandardOutput.ReadToEndAsync();
    var stderr = child.StandardError.ReadToEndAsync();
    try
    {
        await child.WaitForExitAsync().WaitAsync(LaneS.Watchdog + LaneS.Watchdog);
    }
    finally
    {
        if (!child.HasExited)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(LaneS.Watchdog);
        }
    }

    var error = (await stderr).Trim();
    LaneS.Require(child.ExitCode == expectedExit, "cold-child-exit",
        $"Expected exit {expectedExit}; got {child.ExitCode}. {error}");
    if (expectedExit == 0) return (await stdout).Trim();
    LaneS.Require(error.StartsWith($"[{LaneS.ColdOverlapMarker}] ", StringComparison.Ordinal),
        "cold-child-control", $"Unexpected child error: {error}");
    return "failed as expected: " + error;
}

await LaneS.PublishDispatchHistogramAsync();

string? drainBaseline = null, forcedBaseline = null, recoveryBaseline = null;
await Check("graceful-drain-yields-one-completion-per-admitted-unit-while-its-slot-is-held", async () =>
{
    var summary = await LaneS.GracefulDrainAsync(new());
    LaneS.Require(summary == LaneS.ExpectedDrain, "drain-summary", $"Expected {LaneS.ExpectedDrain}; got {summary}.");
    return drainBaseline = summary;
});
await Check("forced-deadline-cooperative-units-complete-exactly-once-within-2-s-of-the-abort", async () =>
{
    var summary = await LaneS.ForcedDeadlineAsync(new());
    LaneS.Require(summary == LaneS.ExpectedForced, "forced-summary", $"Expected {LaneS.ExpectedForced}; got {summary}.");
    return forcedBaseline = summary;
});
await Check("forced-deadline-non-cooperative-unit-completes-exactly-once", async () =>
    await LaneS.NonCooperativeAsync(TimeSpan.FromSeconds(10), duplicateCallback: false, countEarly: false));
await Check("activation-fault-rollback-and-fresh-activation-stay-visible", async () =>
    recoveryBaseline = await LaneS.RecoveryAsync(new()));
await Check("throwing-callback-and-listener-leave-drain-forced-and-recovery-results-unchanged", async () =>
{
    LaneS.Require(drainBaseline is not null && forcedBaseline is not null && recoveryBaseline is not null,
        "isolation-baseline", "Every baseline row must pass first.");
    LaneS.RequireIsolated(drainBaseline!, await LaneS.GracefulDrainAsync(new(CallbackThrows: true, ListenerThrows: true)));
    LaneS.RequireIsolated(forcedBaseline!, await LaneS.ForcedDeadlineAsync(new(CallbackThrows: true, ListenerThrows: true)));
    LaneS.RequireIsolated(recoveryBaseline!, await LaneS.RecoveryAsync(new(ObserversThrow: true)));
    return null;
});

await Control("control-undersized-sink-fails-graceful-drain", "sink-drop", () =>
    LaneS.GracefulDrainAsync(new(SinkShortfall: 1)));
await Control("control-dispatcher-without-callback-fails-graceful-drain", "missing-completions", () =>
    LaneS.GracefulDrainAsync(new(WithoutCallback: true)));
await Control("control-completion-after-slot-release-fails-graceful-drain", "slot-held", () =>
    LaneS.GracefulDrainAsync(new(DeferCallback: true)));
await Control("control-counting-without-awaiting-the-drain-fails-graceful-drain", "count-at-drain", () =>
    LaneS.GracefulDrainAsync(new(CountWithoutDrain: true)));
await Control("control-skipped-abort-fails-forced-deadline", "abort-window", () =>
    LaneS.ForcedDeadlineAsync(new(SkipAbort: true)));
await Control("control-duplicated-completion-fails-non-cooperative-row", "noncooperative-once", () =>
    LaneS.NonCooperativeAsync(TimeSpan.Zero, duplicateCallback: true, countEarly: false));
await Control("control-counting-before-the-last-completion-fails-teardown-check", "late-completion", () =>
    LaneS.NonCooperativeAsync(TimeSpan.Zero, duplicateCallback: false, countEarly: true));
await Control("control-late-lifecycle-listener-fails-recovery", "lifecycle", () =>
    LaneS.RecoveryAsync(new(LateListener: true)));
await Check("recovery-over-http-stops-the-transport-on-rollback-and-serves-again-after-reactivation", async () =>
    await TransportRecovery.RecoveryOverHttpAsync(new()));
await Control("control-rollback-that-leaves-the-host-serving-fails-transport-rollback", "transport-rollback", () =>
    TransportRecovery.RecoveryOverHttpAsync(new(LeakHostOnRollback: true)));
await Control("control-core-drained-before-the-host-stops-fails-transport-order", "transport-order", () =>
    TransportRecovery.RecoveryOverHttpAsync(new(DrainCoreBeforeHostStop: true)));
await Check("recovery-over-graphql-stops-the-transport-on-rollback-and-serves-again-after-reactivation", async () =>
    await TransportRecovery.RecoveryOverHttpAsync(new(GraphQL: true)));
await Control("control-graphql-rollback-that-leaves-the-host-serving-fails-transport-rollback", "transport-rollback", () =>
    TransportRecovery.RecoveryOverHttpAsync(new(LeakHostOnRollback: true, GraphQL: true)));
await Check("host-stop-recipe-closes-admission-and-admits-nothing-new-while-an-http-unit-finishes", async () =>
    await HostStop.AdmissionClosesAtStoppingAsync(HostDrain.Awaited));
await Check("host-stop-recipe-closes-admission-while-a-graphql-field-finishes", async () =>
    await HostStop.GraphQLAdmissionClosesAtStoppingAsync(HostDrain.Awaited));
await Control("control-graphql-host-without-the-recipe-admits-the-direct-probe", "graphql-stop-closed", () =>
    HostStop.GraphQLAdmissionClosesAtStoppingAsync(HostDrain.None));
await Check("host-stop-awaits-graphql-dispatch-after-request-abort-and-web-stop", async () =>
    await HostStop.StopAwaitsGraphQLDispatchAfterAbortAsync(HostDrain.Awaited));
await Control("control-skipping-the-drain-wait-after-graphql-abort-fails-stop-ordering", "drain-before-stop", () =>
    HostStop.StopAwaitsGraphQLDispatchAfterAbortAsync(HostDrain.NotAwaited));
await Check("host-stop-recipe-returns-only-after-an-admitted-worker-unit-is-visible", async () =>
    await HostStop.StopAwaitsAdmittedWorkerUnitAsync(HostDrain.Awaited));
await Check("generic-host-drains-before-worker-stop-observes-completion", async () =>
    await GenericHostStop.RunAsync(reverseRegistration: false));
await Control("control-generic-host-reversed-registration-fails-worker-stop-order", "generic-host-worker-stop-order", () =>
    GenericHostStop.RunAsync(reverseRegistration: true));
await Check("host-shutdown-timeout-ends-the-recipe-wait-without-faulting-stop-and-the-unit-completes-once", async () =>
    await HostStop.ShutdownTimeoutEndsWaitAsync(TimeSpan.FromSeconds(1), HostDrain.Awaited));
await Control("control-host-without-the-recipe-fails-stop-admission", "stop-closed", () =>
    HostStop.AdmissionClosesAtStoppingAsync(HostDrain.None));
await Control("control-concurrent-service-stop-fails-server-first-ordering", "server-first", () =>
    HostStop.AdmissionClosesAtStoppingAsync(HostDrain.Awaited, servicesStopConcurrently: true));
await Control("control-recipe-that-skips-the-drain-wait-fails-stop-ordering", "drain-before-stop", () =>
    HostStop.StopAwaitsAdmittedWorkerUnitAsync(HostDrain.NotAwaited));
await Control("control-recipe-that-ignores-the-shutdown-token-fails-timeout-stop", "timeout-stop", () =>
    HostStop.ShutdownTimeoutEndsWaitAsync(TimeSpan.FromSeconds(1), HostDrain.Unbounded));

await Control("control-observer-failure-that-changes-results-fails-isolation", "isolation", async () =>
{
    LaneS.Require(drainBaseline is not null, "isolation-baseline", "The drain baseline must pass first.");
    LaneS.RequireIsolated(drainBaseline!,
        await LaneS.GracefulDrainAsync(new(CallbackThrows: true, ListenerThrows: true, BreakIsolation: true)));
});

var report = new
{
    scope = "Experimental ADR-0057 Lane S, cold HTTP and GraphQL, and host-stop recipe fixtures (loopback WebApplication and in-process Generic Host); visibility only, no export, durability, timing budget or production proof",
    notCovered = new[]
    {
        "Cold dispatch histogram publication is exercised over HTTP and single-field GraphQL documents only, not multi-field documents or other transports. The drain rows use a primed instrument.",
        "Callback-nested dispatches (completion suppressed, histogram point kept) are covered by Core contract checks, not here.",
        "The lifecycle recovery row dispatches in process; the transport recovery rows cover one loopback entry module serving HTTP or single-field GraphQL only (no Worker or other transport). Both read budget state by snapshot, not by gauges.",
        "Host-stop drain covers loopback WebApplication and an in-process Generic Host with a test-owned service and sequential stop. The GraphQL post-web row uses a fixture bridge that ends its wait on request abort while retaining the admitted dispatch. No production Worker, broker or concurrent Generic Host stop is covered.",
        "The Lane S drain rows still call DrainAsync directly."
    },
    passed = checks.Count - failed,
    failed,
    checks
};
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
var output = args.FirstOrDefault(arg => arg.StartsWith("--output=", StringComparison.Ordinal))?[9..];
if (output is not null) File.WriteAllText(output, json + "\n", new UTF8Encoding(false));
Console.WriteLine(json);
return failed == 0 ? 0 : 1;

public sealed record Request(string Tenant, int Id);
public sealed record Response(string Tenant, int Id, string Label);

sealed class LaneSFailure(string marker, string message) : Exception($"[{marker}] {message}")
{
    public string Marker { get; } = marker;
}

sealed record DrainOptions(
    int SinkShortfall = 0, bool WithoutCallback = false, bool DeferCallback = false, bool CountWithoutDrain = false,
    bool CallbackThrows = false, bool ListenerThrows = false, bool BreakIsolation = false);

sealed record ForcedOptions(bool SkipAbort = false, bool CallbackThrows = false, bool ListenerThrows = false);

sealed record RecoveryOptions(bool LateListener = false, bool ObserversThrow = false);

static class LaneS
{
    public static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30); // Failure bound only; barriers set the order.
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);
    private const string CapacityCode = OperationConcurrencyBudget.CapacityExceededCode;

    public const string ExpectedDrain =
        "unregistered=422,operation.not_found; held=200,409,500; pair=ok,ok; mixed=ok," + CapacityCode +
        "; late=503," + CapacityCode + "," + CapacityCode +
        "; completions=failure:1,fault:1,success:4; histogram=failure:1,fault:1,success:4; gauges=(6,0)->(6,1)->(0,1)";

    // The fixture's cooperative units observe their own request token, so Core reports canceled, not fault.
    public const string ExpectedForced =
        "deadline=504," + OperationDeadline.DeadlineExceededCode + ",canceled; aborted=-1,-1,-1; " +
        "completions=canceled:4; histogram=canceled:4; gauges=(3,1)->(0,1)";

    private static string Gauges((int Active, int Closed) gauges) => $"({gauges.Active},{gauges.Closed})";

    public static async Task PublishDispatchHistogramAsync()
    {
        var registry = new OperationRegistryBuilder()
            .Register<Request, Response>(LaneSFixture.WorkId, () => new DispatchModule.ImmediateHandler()).Build();
        var result = await new OperationDispatcher(registry)
            .DispatchAsync<Request, Response>(LaneSFixture.WorkId, new("A", 0), new OperationContext("lane-s-warmup"));
        Require(result.IsSuccess, "fixture", "The warm-up dispatch must succeed.");
    }

    public const string ColdOverlapMarker = "cold-overlap";

    public static async Task<string> ColdHistogramAsync(bool forceOverlap, bool graphQL = false)
    {
        // Each request is one HTTP request or one single-field GraphQL document; both dispatch one Core unit.
        var transport = graphQL ? "GraphQL field" : "HTTP request";
        using var release = new ManualResetEventSlim();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new MeterListener();
        var publications = 0;
        var publicationTimedOut = 0;
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument is not Histogram<double> || instrument.Name != MetricProbe.DispatchDuration
                || instrument.Meter.Name != "Cehpalon.Engine.Core")
                return;

            Interlocked.Increment(ref publications);
            publishing.TrySetResult();
            if (!release.Wait(Watchdog))
                Volatile.Write(ref publicationTimedOut, 1);
        };

        var fixture = await LaneSFixture.StartAsync(new(2, false, 3, true));
        var overlapObserved = false;
        await using (fixture)
        {
            listener.Start();
            Require(Volatile.Read(ref publications) == 0, "cold-start", $"Dispatch histogram existed before the first {transport}.");
            RequireCounts(0, 0);

            var owner = Task.Run(() => SendAsync(10));
            try
            {
                await publishing.Task.WaitAsync(Watchdog);
                if (forceOverlap)
                {
                    var overlap = await Task.Run(() => SendAsync(20)).WaitAsync(Watchdog);
                    RequireResponse(overlap, 20);
                    overlapObserved = !owner.IsCompleted && !release.IsSet
                        && Volatile.Read(ref publicationTimedOut) == 0
                        && fixture.Budget.GetSnapshot().ActiveOperations == 1;
                    RequireCounts(1, 0);
                }
            }
            finally
            {
                release.Set();
                await owner.WaitAsync(Watchdog);
            }

            RequireResponse(await owner, 10);
            Require(Volatile.Read(ref publications) == 1 && Volatile.Read(ref publicationTimedOut) == 0,
                "cold-publication", "Expected one publication released by the fixture.");
            RequireCounts(forceOverlap ? 2 : 1, 1);
            if (overlapObserved)
            {
                RequireResponse(await SendAsync(30).WaitAsync(Watchdog), 30);
                RequireCounts(3, 2);
            }
            fixture.MarkCounted();

            void RequireCounts(int completions, int points)
            {
                var records = fixture.Sink.Records();
                Require(fixture.Sink.Accepted == completions && records.Count == completions
                    && fixture.Sink.Drops == 0 && fixture.Sink.Nulls == 0
                    && records.All(record => record.Outcome == "success")
                    && fixture.Metrics.DispatchCount == points
                    && fixture.Metrics.DispatchOutcomes.All(outcome => outcome == "success"),
                    "cold-counts", $"Expected {completions} completions and {points} points; got " +
                    $"{fixture.Sink.Accepted} completions and {fixture.Metrics.DispatchCount} points.");
                RequireRecords(records);
            }

        }
        fixture.RequireNothingAfterCounting();
        Require(overlapObserved, ColdOverlapMarker, $"The second {transport} did not complete while publication was held.");
        return $"{transport} completions/points: before=0/0; overlap=1/0; owner released=2/1; subsequent=3/2";

        Task<(int Status, string Body)> SendAsync(int id) =>
            graphQL ? fixture.PostGraphQLAsync(("w", id)) : fixture.PostHttpAsync("/work", id);

        void RequireResponse((int Status, string Body) response, int id)
        {
            Require(response.Status == 200, "cold-response", $"Expected HTTP 200 for {transport} {id}; got {response.Status}.");
            var expected = graphQL
                ? "{\"data\":{\"w\":{\"id\":" + id + ",\"label\":\"ok\"}}}"
                : null;
            Require(graphQL
                    ? JsonNode.DeepEquals(JsonNode.Parse(response.Body), JsonNode.Parse(expected!))
                    : JsonSerializer.Deserialize<Response>(response.Body, JsonSerializerOptions.Web) == new Response("A", id, "ok"),
                "cold-response", $"Unexpected body for {transport} {id}: {response.Body}");
        }
    }

    public static void Require(bool condition, string marker, string message)
    {
        if (!condition) throw new LaneSFailure(marker, message);
    }

    public static void RequireIsolated(string baseline, string isolated) =>
        Require(isolated == baseline, "isolation", $"Expected {baseline}; got {isolated}.");

    /// <summary>Item 1: N admitted units held in handler cleanup, then DrainAsync, then release.
    /// Gate invariants throw; response values are returned in the summary for the caller to compare.</summary>
    public static async Task<string> GracefulDrainAsync(DrainOptions options)
    {
        // Units: three HTTP requests, two fields of one GraphQL document, and the one admitted field of a mixed document.
        const int units = 6;
        var f = await LaneSFixture.StartAsync(new FixtureOptions(
            Capacity: units, HoldCleanup: true, SinkCapacity: units - options.SinkShortfall,
            WithCallback: !options.WithoutCallback, DeferCallback: options.DeferCallback, CallbackThrows: options.CallbackThrows,
            ListenerThrows: options.ListenerThrows, BreakIsolation: options.BreakIsolation));
        string summary;
        try
        {
            // An unregistered ID is admitted (capacity is free and admission is open) and must leave no trace.
            var missing = await f.PostHttpAsync("/missing", 1);
            var idle = f.Metrics.ReadBudget();
            Require(f.BridgeCalls == 1 && idle == (0, 0) && f.Sink.Accepted == 0 && f.Metrics.DispatchCount == 0, "unregistered",
                $"Unregistered row: bridge calls {f.BridgeCalls}, gauges {idle}, {f.Sink.Accepted} completions, {f.Metrics.DispatchCount} points.");

            var success = f.PostHttpAsync("/work", 10);
            var failure = f.PostHttpAsync("/work", 11);
            var fault = f.PostHttpAsync("/work", 12);
            var pair = f.PostGraphQLAsync(("g1", 20), ("g2", 50));
            await f.WaitEnteredAsync(5);
            var mixed = f.PostGraphQLAsync(("m1", 30), ("m2", 40));
            await f.WaitEnteredAsync(1);
            var full = f.Metrics.ReadBudget();
            Require(f.Sink.Accepted == 0 && f.Metrics.DispatchCount == 0, "held-before-cleanup",
                $"Held units must not complete before cleanup ends; {f.Sink.Accepted} completions, {f.Metrics.DispatchCount} points.");

            var drain = f.Budget.DrainAsync();
            // The budget's drain task runs continuations asynchronously, so this snapshot is taken after completion.
            // The per-event slot check below is what proves each completion precedes its slot's release.
            var atDrainCompletion = drain.ContinueWith(_ => (f.Sink.Accepted, f.Metrics.DispatchCount), TaskScheduler.Default);
            var closing = f.Metrics.ReadBudget();
            Require(closing == (units, 1) && !drain.IsCompleted, "gauge-at-close",
                $"Right after DrainAsync: gauges {closing}, completed {drain.IsCompleted}.");

            var lateHttp = await f.PostHttpAsync("/work", 70);
            var lateField = await f.PostGraphQLAsync(("late", 60));
            Require(f.Sink.Accepted == 0 && f.Metrics.DispatchCount == 0 && f.Metrics.ReadBudget() == (units, 1), "rejection",
                "Work rejected after close must add no completion or histogram point.");

            (int Completions, int Points) counted;
            if (options.CountWithoutDrain)
            {
                counted = (f.Sink.Accepted, f.Metrics.DispatchCount);
                f.CleanupRelease.TrySetResult();
                await drain.WaitAsync(Watchdog);
            }
            else
            {
                f.CleanupRelease.TrySetResult();
                await drain.WaitAsync(Watchdog);
                counted = await atDrainCompletion.WaitAsync(Watchdog);
            }

            Require(await f.Sink.WaitForAsync(units, Window), "missing-completions",
                $"{f.Sink.Accepted} of {units} completions arrived.");
            var slotsAtCompletion = f.Sink.ActiveAtAccept();
            var slotsAtPoint = f.Metrics.ActiveAtPoint;
            Require(slotsAtCompletion.All(active => active >= 1) && slotsAtPoint.All(active => active >= 1), "slot-held",
                $"Each completion and point must arrive while its unit holds a slot; active at completions [{string.Join(",", slotsAtCompletion)}], at points [{string.Join(",", slotsAtPoint)}].");
            Require(counted == (units, units), "count-at-drain",
                $"When the drain completed: {counted.Completions} completions and {counted.Points} points; expected {units} of each.");
            Require(f.Sink.Drops == 0 && f.Sink.Nulls == 0, "sink-drop", $"Sink dropped {f.Sink.Drops} and rejected {f.Sink.Nulls} records.");
            var records = f.Sink.Records();
            RequireRecords(records);
            var completions = Multiset(records.Select(record => record.Outcome));
            var points = Multiset(f.Metrics.DispatchOutcomes);
            Require(records.Count == units && points == completions, "histogram-multiset", $"Completions {completions}; histogram {points}.");
            var drained = f.Metrics.ReadBudget();
            Require(drained == (0, 1), "gauge-after-drain", $"After the drain: gauges {drained}.");
            f.MarkCounted();

            var statuses = $"{(await success).Status},{(await failure).Status},{(await fault).Status}";
            var pairBody = (await pair).Body;
            var mixedBody = (await mixed).Body;
            var mixedRow = new[] { "m1", "m2" }.Select(alias => Field(mixedBody, alias)).Order(StringComparer.Ordinal);
            summary = $"unregistered={missing.Status},{HttpCode(missing.Body)}; held={statuses}; " +
                $"pair={Field(pairBody, "g1")},{Field(pairBody, "g2")}; mixed={string.Join(",", mixedRow)}; " +
                $"late={lateHttp.Status},{HttpCode(lateHttp.Body)},{Field(lateField.Body, "late")}; " +
                $"completions={completions}; histogram={points}; gauges={Gauges(full)}->{Gauges(closing)}->{Gauges(drained)}";
        }
        finally
        {
            await f.DisposeAsync();
        }
        f.RequireNothingAfterCounting();
        return summary;
    }

    /// <summary>Item 2, cooperative rows: the drain wait is canceled after 2 s, then in-flight requests are aborted.</summary>
    public static async Task<string> ForcedDeadlineAsync(ForcedOptions options)
    {
        const int units = 3;
        var f = await LaneSFixture.StartAsync(new FixtureOptions(
            Capacity: 8, HoldCleanup: false, SinkCapacity: 8, WithCallback: true,
            CallbackThrows: options.CallbackThrows, ListenerThrows: options.ListenerThrows));
        string summary;
        try
        {
            // OperationDeadline row (unbudgeted): a cooperative handler cut short by a 250 ms deadline.
            var deadline = await f.PostHttpAsync("/deadline", 33);
            await f.WaitEnteredAsync(1);
            Require(await f.Sink.WaitForAsync(1, Window), "deadline-row", "The deadline row produced no completion.");
            var first = f.Sink.Records();
            Require(first.Count == 1 && first[0].DurationMs < 250 + Window.TotalMilliseconds, "deadline-row",
                $"Deadline row: {first.Count} completions, {first.FirstOrDefault()?.DurationMs} ms.");
            Require(deadline.Status == 504 && HttpCode(deadline.Body) == OperationDeadline.DeadlineExceededCode
                && first[0].Outcome == "canceled", "deadline-outcome",
                $"Deadline row: {deadline.Status} {deadline.Body}, outcome {first[0].Outcome}.");

            var cooperative = new[] { f.PostHttpAsync("/work", 3), f.PostHttpAsync("/work", 13), f.PostGraphQLAsync(("c1", 23)) };
            await f.WaitEnteredAsync(units);
            await DrainWaitExpiresAsync(f);
            var closing = f.Metrics.ReadBudget();
            Require(closing == (units, 1) && f.Sink.Accepted == 1, "gauge-at-abort",
                $"After the 2 s drain wait: gauges {closing}, {f.Sink.Accepted} completions.");

            if (!options.SkipAbort) f.AbortInFlight();
            Require(await f.Sink.WaitForAsync(1 + units, Window), "abort-window",
                $"Only {f.Sink.Accepted - 1} of {units} cooperative completions arrived within 2 s of the abort.");
            await f.Budget.DrainAsync().WaitAsync(Watchdog);
            var statuses = new List<int>();
            foreach (var request in cooperative) statuses.Add((await request.WaitAsync(Watchdog)).Status);

            var records = f.Sink.Records();
            Require(f.Sink.Accepted == 1 + units && records.Count == 1 + units, "forced-exact-once",
                $"Expected {1 + units} completions exactly once; got {f.Sink.Accepted}.");
            Require(records.Skip(1).All(record => record.Outcome is "canceled" or "fault"), "cooperative-outcome",
                "Cooperative outcomes " + string.Join(",", records.Skip(1).Select(record => record.Outcome)));
            Require(f.Sink.Drops == 0 && f.Sink.Nulls == 0, "sink-drop", $"Sink dropped {f.Sink.Drops} and rejected {f.Sink.Nulls} records.");
            RequireRecords(records);
            var completions = Multiset(records.Select(record => record.Outcome));
            var points = Multiset(f.Metrics.DispatchOutcomes);
            Require(points == completions, "histogram-multiset", $"Completions {completions}; histogram {points}.");
            var drained = f.Metrics.ReadBudget();
            Require(drained == (0, 1), "gauge-after-drain", $"After the drain: gauges {drained}.");
            f.MarkCounted();
            summary = $"deadline={deadline.Status},{HttpCode(deadline.Body)},{first[0].Outcome}; " +
                $"aborted={string.Join(",", statuses)}; completions={completions}; histogram={points}; gauges={Gauges(closing)}->{Gauges(drained)}";
        }
        finally
        {
            await f.DisposeAsync();
        }
        f.RequireNothingAfterCounting();
        return summary;
    }

    /// <summary>Item 2, separate row: a handler that ignores cancellation is released by the fixture after a delay.</summary>
    public static async Task<string> NonCooperativeAsync(TimeSpan releaseAfter, bool duplicateCallback, bool countEarly)
    {
        var f = await LaneSFixture.StartAsync(new FixtureOptions(
            Capacity: 2, HoldCleanup: false, SinkCapacity: 4, WithCallback: true, DuplicateCallback: duplicateCallback));
        string note;
        try
        {
            var stubborn = f.PostHttpAsync("/work", 4);
            await f.WaitEnteredAsync(1);
            await DrainWaitExpiresAsync(f);
            Require(f.Metrics.ReadBudget() == (1, 1) && f.Sink.Accepted == 0, "gauge-at-abort", "The unit must still hold its slot.");
            var abortedAt = Stopwatch.GetTimestamp();
            f.AbortInFlight();
            if (countEarly) f.MarkCounted(); // Broken fixture: counts before the unit completes.
            await Task.Delay(releaseAfter);
            f.NonCooperativeRelease.TrySetResult();
            await f.Budget.DrainAsync().WaitAsync(Watchdog);
            await stubborn.WaitAsync(Watchdog);
            Require(await f.Sink.WaitForAsync(1, Window), "noncooperative-missing", "The non-cooperative completion never arrived.");
            var records = f.Sink.Records();
            Require(f.Sink.Accepted == 1 && records.Count == 1 && records[0].Outcome == "success", "noncooperative-once",
                $"Expected exactly one success completion; got {Multiset(records.Select(record => record.Outcome))}.");
            Require(Multiset(f.Metrics.DispatchOutcomes) == "success:1", "histogram-multiset",
                "Histogram " + Multiset(f.Metrics.DispatchOutcomes));
            f.MarkCounted();
            var late = Stopwatch.GetElapsedTime(abortedAt, f.Sink.AcceptedAt(0));
            note = $"completion arrived {late.TotalSeconds:F1} s after the abort; release was scheduled at {releaseAfter.TotalSeconds:F0} s (reported, not failed)";
        }
        finally
        {
            await f.DisposeAsync();
        }
        f.RequireNothingAfterCounting();
        return note;
    }

    private static async Task DrainWaitExpiresAsync(LaneSFixture f)
    {
        using var wait = new CancellationTokenSource(Window);
        try
        {
            await f.Budget.DrainAsync(wait.Token);
            throw new LaneSFailure("drain-wait", "The drain finished while units were still running.");
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
    }

    /// <summary>Item 3: an activation fault rolls back; a fresh activation then dispatches and is observed again.</summary>
    public static async Task<string> RecoveryAsync(RecoveryOptions options)
    {
        var compilation = CompositionCompiler.Compile(
            JsonSerializer.Serialize(new
            {
                Cehpalon = new
                {
                    SchemaVersion = 1, Architecture = "Modular", Topology = "SingleProcess", Pattern = "RequestReply",
                    Modules = new { core = new { Enabled = true }, api = new { Enabled = true }, graphql = new { Enabled = true } }
                }
            }),
            [new("core", ModuleRole.Support), new("api", ModuleRole.EntryPoint, ["core"]), new("graphql", ModuleRole.EntryPoint, ["core"])]);
        Require(compilation.IsSuccess, "recovery", string.Join("; ", compilation.Diagnostics));
        var plan = compilation.Plan!;
        var order = plan.ActivationOrder;
        Require(order.Count == 3 && order[0] == "core", "recovery", "Activation order " + string.Join(",", order));

        var sink = new CompletionSink(4);
        var metrics = options.LateListener ? null : new MetricProbe(null, options.ObserversThrow);
        var modules = new List<DispatchModule>();
        ModuleRegistration Registration(string id, bool fail) => new(id, async _ =>
        {
            if (fail) throw new InvalidOperationException("Fixed activation fault.");
            if (id != "core") return new NoResource();
            var module = new DispatchModule(sink, options.ObserversThrow);
            modules.Add(module);
            var result = await module.DispatchAsync();
            Require(result.IsSuccess, "recovery", "A freshly activated dispatcher must serve work.");
            return module;
        });
        try
        {
            try
            {
                await using var _ = await PlanActivator.ActivateAsync(plan, order.Select(id => Registration(id, id == order[^1])));
                throw new LaneSFailure("recovery", "Activation must fault.");
            }
            catch (InvalidOperationException error) when (error.Message == "Fixed activation fault.") { }

            metrics ??= new MetricProbe(null, options.ObserversThrow);
            Require(modules.Count == 1 && modules[0].Budget.GetSnapshot() == new OperationConcurrencySnapshot(1, 0, true),
                "recovery", "Rollback must drain and close the first module's budget.");
            var stale = await modules[0].DispatchAsync();
            Require(!stale.IsSuccess && stale.Error!.Code == CapacityCode && sink.Accepted == 1, "recovery",
                "A rolled-back budget must reject work without a completion.");

            var lease = await PlanActivator.ActivateAsync(plan, order.Select(id => Registration(id, false)));
            await lease.DisposeAsync();
            Require(modules.Count == 2 && modules[1].Budget.GetSnapshot() == new OperationConcurrencySnapshot(1, 0, true),
                "recovery", "The fresh module must be activated and then drained on disposal.");

            Require(await sink.WaitForAsync(2, Window), "missing-completions", $"{sink.Accepted} of 2 completions arrived.");
            var records = sink.Records();
            Require(sink.Accepted == 2 && sink.Drops == 0 && sink.Nulls == 0 && records.All(record => record.Outcome == "success"),
                "recovery", $"Expected two success completions, one per activation; got {Multiset(records.Select(r => r.Outcome))}.");
            RequireRecords(records);

            var expected = order.Take(2).Select(_ => ("activation", "success")).Append(("activation", "fault"))
                .Concat(order.Take(2).Reverse().Select(_ => ("rollback", "success")))
                .Concat(order.Select(_ => ("activation", "success")))
                .Concat(order.Reverse().Select(_ => ("disposal", "success")))
                .ToArray();
            var lifecycle = metrics.Lifecycle.ToArray();
            Require(lifecycle.SequenceEqual(expected), "lifecycle",
                $"Lifecycle {string.Join(", ", lifecycle)}; expected {string.Join(", ", expected)}.");
            var points = Multiset(metrics.DispatchOutcomes);
            Require(points == "success:2", "histogram-multiset", "Dispatch histogram " + points);
            return $"lifecycle={string.Join(",", lifecycle.Select(pair => pair.Item1 + ":" + pair.Item2))}; " +
                $"stale={stale.Error.Code}; completions={Multiset(records.Select(record => record.Outcome))}; histogram={points}";
        }
        finally
        {
            metrics?.Dispose();
        }
    }

    private static void RequireRecords(IReadOnlyList<OperationDispatchCompletionLogRecord> records)
    {
        foreach (var record in records)
        {
            var severity = record.Outcome == "fault" ? "error" : "info";
            Require(record.EventName == OperationDispatchCompletion.EventName && record.TimestampUtc == LaneSFixture.Now
                && record.Severity == severity && record.Outcome is "success" or "failure" or "canceled" or "fault"
                && double.IsFinite(record.DurationMs) && record.DurationMs >= 0,
                "record", $"Unexpected record {string.Join(", ", record.ToFields())}.");
        }
    }

    public static string Multiset(IEnumerable<string> values) =>
        string.Join(",", values.GroupBy(value => value).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key}:{group.Count()}"));

    private static string? HttpCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>A field's label, or its error code, or "absent".</summary>
    private static string Field(string body, string alias)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty(alias, out var field) && field.ValueKind == JsonValueKind.Object)
                return field.GetProperty("label").GetString() ?? "absent";
            if (root.TryGetProperty("errors", out var errors))
                foreach (var error in errors.EnumerateArray())
                    if (error.TryGetProperty("path", out var path) && path.EnumerateArray().Select(segment => segment.ToString()).SequenceEqual([alias]))
                        return error.GetProperty("extensions").GetProperty("code").GetString() ?? "absent";
        }
        catch (JsonException) { }
        return "absent";
    }
}

sealed record FixtureOptions(
    int Capacity, bool HoldCleanup, int SinkCapacity, bool WithCallback, bool DeferCallback = false,
    bool DuplicateCallback = false, bool CallbackThrows = false, bool ListenerThrows = false, bool BreakIsolation = false,
    HostDrain HostDrain = HostDrain.None, TimeSpan? ShutdownTimeout = null, bool ServicesStopConcurrently = false,
    bool EndRequestOnAbort = false);

/// <summary>A preallocated, non-blocking completion sink. A full sink counts a drop instead of blocking or growing.
/// <see cref="Accepted"/> counts attempts; a slot is read only after every attempt has been published.</summary>
sealed class CompletionSink(int capacity)
{
    private readonly OperationDispatchCompletionLogRecord?[] slots = new OperationDispatchCompletionLogRecord?[capacity];
    private readonly long[] acceptedAt = new long[capacity];
    private readonly int[] activeAt = new int[capacity];
    private int accepted, published, drops, nulls;

    public int Accepted => Volatile.Read(ref accepted);
    public int Drops => Volatile.Read(ref drops);
    public int Nulls => Volatile.Read(ref nulls);

    /// <param name="active">The budget's active count when the callback ran, or -1 when there is no budget.</param>
    public void Accept(OperationDispatchCompletionLogRecord? record, int active)
    {
        if (record is null)
        {
            Interlocked.Increment(ref nulls);
            return;
        }
        var index = Interlocked.Increment(ref accepted) - 1;
        if (index >= slots.Length)
        {
            Interlocked.Increment(ref drops);
            return;
        }
        acceptedAt[index] = Stopwatch.GetTimestamp();
        activeAt[index] = active;
        Volatile.Write(ref slots[index], record);
        Interlocked.Increment(ref published);
    }

    private bool Quiescent => Volatile.Read(ref published) == Math.Min(Accepted, slots.Length);

    public long AcceptedAt(int index) => Volatile.Read(ref acceptedAt[index]);

    public IReadOnlyList<int> ActiveAtAccept()
    {
        LaneS.Require(Quiescent, "sink-race", "Read before every accepted record was published.");
        return activeAt.Take(Volatile.Read(ref published)).ToArray();
    }

    public IReadOnlyList<OperationDispatchCompletionLogRecord> Records()
    {
        LaneS.Require(Quiescent, "sink-race", "Read before every accepted record was published.");
        return slots.Take(Volatile.Read(ref published)).Select(record => record!).ToArray();
    }

    /// <summary>Wait until at least <paramref name="count"/> attempts were made and every stored one is published.</summary>
    public async Task<bool> WaitForAsync(int count, TimeSpan within)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(within.TotalSeconds * Stopwatch.Frequency);
        while (Accepted < count || !Quiescent)
        {
            if (Stopwatch.GetTimestamp() >= deadline) return false;
            await Task.Delay(10);
        }
        return true;
    }
}

/// <summary>Listens to the Core and Composition meters by name and to one caller-named budget meter.</summary>
sealed class MetricProbe : IDisposable
{
    public const string DispatchDuration = "cehpalon.operation.dispatch.duration";
    private readonly MeterListener listener = new();
    private readonly ConcurrentDictionary<string, int> gauges = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Outcome, int Active)> dispatch = new();

    public MetricProbe(string? budgetMeterName, bool throwFromHistograms, Func<int>? activeProbe = null)
    {
        listener.InstrumentPublished = (instrument, current) =>
        {
            if ((instrument.Meter.Name == "Cehpalon.Engine.Core" && instrument.Name == DispatchDuration)
                || (instrument.Meter.Name == "Cehpalon.Engine.Composition" && instrument.Name == "cehpalon.module.lifecycle.duration")
                || (budgetMeterName is not null && instrument.Meter.Name == budgetMeterName))
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            if (instrument.Name == DispatchDuration) dispatch.Enqueue((Tag(tags, "outcome"), activeProbe?.Invoke() ?? -1));
            else Lifecycle.Enqueue((Tag(tags, "phase"), Tag(tags, "outcome")));
            if (throwFromHistograms) throw new InvalidOperationException("Fixture listener fault.");
        });
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) => gauges[instrument.Name] = value);
        listener.Start();
    }

    public int DispatchCount => dispatch.Count;
    public IReadOnlyList<string> DispatchOutcomes => dispatch.Select(point => point.Outcome).ToArray();
    public IReadOnlyList<int> ActiveAtPoint => dispatch.Select(point => point.Active).ToArray();
    public ConcurrentQueue<(string Phase, string Outcome)> Lifecycle { get; } = new();

    /// <summary>Collect the budget gauges now and return (active, closed).</summary>
    public (int Active, int Closed) ReadBudget()
    {
        gauges.Clear();
        listener.RecordObservableInstruments();
        return (gauges.GetValueOrDefault("cehpalon.operation_budget.active", -1),
            gauges.GetValueOrDefault("cehpalon.operation_budget.closed", -1));
    }

    public void Dispose() => listener.Dispose();

    private static string Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (var tag in tags)
            if (tag.Key == key) return tag.Value as string ?? "";
        return "";
    }
}

sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>A loopback host whose HTTP endpoints and GraphQL fields share one Core dispatcher and one budget.</summary>
sealed class LaneSFixture : IAsyncDisposable
{
    public const string WorkId = "lanes.work", MissingId = "lanes.missing", DeadlineId = "lanes.deadline";
    public const string BudgetMeterName = "Cehpalon.Tests.ShutdownVisibility.Budget";
    public static readonly DateTimeOffset Now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly OperationBinding<Request, Response> WorkBinding = new(WorkId, _ => null);
    private static readonly OperationBinding<Request, Response> MissingBinding = new(MissingId, _ => null);
    private static readonly OperationBinding<Request, Response> DeadlineBinding = new(DeadlineId, _ => null);

    private readonly SemaphoreSlim entered = new(0);
    private readonly ConcurrentDictionary<HttpContext, byte> inFlight = new();
    private readonly Meter budgetMeter;
    private WebApplication? app;
    private HttpClient? client;
    private int bridgeCalls, handlerEntries, observerFaulted;
    private (int Completions, int Points)? counted;
    private string? afterCounting = "The check never marked its counts.";

    private LaneSFixture(FixtureOptions options)
    {
        Options = options;
        Sink = new CompletionSink(options.SinkCapacity);
        Budget = new OperationConcurrencyBudget(options.Capacity);
        Metrics = new MetricProbe(BudgetMeterName, options.ListenerThrows, () => Budget.GetSnapshot().ActiveOperations);
        budgetMeter = Budget.CreateMetrics(BudgetMeterName);
        var clock = new FixedClock(Now);
        var registry = new OperationRegistryBuilder()
            .Register<Request, Response>(WorkId, () => new WorkHandler(this))
            .Register<Request, Response>(DeadlineId, () => new WorkHandler(this))
            .Build();
        Dispatcher = options.WithCallback
            ? new OperationDispatcher(registry, completion =>
            {
                var record = OperationDispatchCompletionLogRecord.ProjectOrNull(completion, clock.GetUtcNow(), includeCorrelation: true);
                if (options.DeferCallback)
                {
                    // Broken fixture: models a notification queued until after the unit released its slot.
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(100);
                        Sink.Accept(record, Budget.GetSnapshot().ActiveOperations);
                    });
                    return;
                }
                Sink.Accept(record, Budget.GetSnapshot().ActiveOperations);
                if (options.DuplicateCallback) Sink.Accept(record, Budget.GetSnapshot().ActiveOperations);
                if (options.CallbackThrows)
                {
                    Volatile.Write(ref observerFaulted, 1);
                    throw new InvalidOperationException("Fixture callback fault.");
                }
            })
            : new OperationDispatcher(registry);
    }

    public FixtureOptions Options { get; }
    public CompletionSink Sink { get; }
    public MetricProbe Metrics { get; }
    public OperationConcurrencyBudget Budget { get; }
    public OperationDispatcher Dispatcher { get; }
    public OperationDeadline Deadline { get; } = new(TimeSpan.FromMilliseconds(250));
    public TaskCompletionSource CleanupRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource NonCooperativeRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int BridgeCalls => Volatile.Read(ref bridgeCalls);
    public int HandlerEntries => Volatile.Read(ref handlerEntries);
    public bool RequestsFinished => inFlight.IsEmpty;
    public Task? OutlivingDispatch { get; private set; }
    public CancellationToken ApplicationStopping => app!.Lifetime.ApplicationStopping;
    /// <summary>Completion and point counts when the host-stop recipe returned, and whether its wait timed out.</summary>
    public TaskCompletionSource<(int Completions, int Points, bool TimedOut)> HostDrainReturned { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Set when the host-stop recipe enters its wait or returns synchronously.</summary>
    public TaskCompletionSource HostDrainStopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Dispatch through the budget without a request, as a worker or background caller would.</summary>
    public ValueTask<OperationResult<Response>> DispatchDirectAsync(int id) =>
        Budget.DispatchAsync<Request, Response>(Dispatcher, WorkId, new("A", id), new OperationContext("lanes-worker"));

    /// <summary>Stop the host as its lifetime would, without the fixture's own release and abort.</summary>
    public Task StopHostAsync() => app!.StopAsync();

    public static async Task<LaneSFixture> StartAsync(FixtureOptions options)
    {
        var fixture = new LaneSFixture(options);
        try
        {
            await fixture.StartHostAsync();
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    private async Task StartHostAsync()
    {
        var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        host.Logging.ClearProviders();
        host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        host.Services.AddSingleton<ITransportOperationDispatcher>(new Bridge(this));
        if (Options.ShutdownTimeout is { } shutdownTimeout)
            host.Services.Configure<HostOptions>(hostOptions => hostOptions.ShutdownTimeout = shutdownTimeout);
        if (Options.ServicesStopConcurrently) // Broken ordering for the control only.
            host.Services.Configure<HostOptions>(hostOptions => hostOptions.ServicesStopConcurrently = true);
        // The host recipe under test. WebApplicationBuilder appends the web server's hosted service in Build(), after
        // this one, and the host stops services in reverse order, so it stops the server first.
        if (Options.HostDrain != HostDrain.None)
            host.Services.AddHostedService(_ => new DrainOnHostStop(Budget, Options.HostDrain,
                returned: timedOut => HostDrainReturned.TrySetResult((Sink.Accepted, Metrics.DispatchCount, timedOut)),
                stopEntered: () => HostDrainStopEntered.TrySetResult()));
        host.Services.AddCehpalonGraphQL(new GraphQLOperationCatalog.Builder().AddQuery("work", WorkBinding).Build());
        app = host.Build();
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "fixture")], "test-fixture"));
            inFlight.TryAdd(http, 0);
            try { await next(http); }
            finally { inFlight.TryRemove(http, out _); }
        });
        app.MapCehpalonGraphQL();
        app.MapPost("/work", (RequestDelegate)(http => OperationHttpAdapter.ExecuteAsync(http, WorkBinding)));
        app.MapPost("/missing", (RequestDelegate)(http => OperationHttpAdapter.ExecuteAsync(http, MissingBinding)));
        app.MapPost("/deadline", (RequestDelegate)(http => OperationHttpAdapter.ExecuteAsync(http, DeadlineBinding)));
        using var startup = new CancellationTokenSource(LaneS.Watchdog);
        await app.StartAsync(startup.Token);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(address), Timeout = LaneS.Watchdog };
    }

    public void SignalEntered() => entered.Release();

    public async Task WaitEnteredAsync(int count)
    {
        for (var index = 0; index < count; index++)
            LaneS.Require(await entered.WaitAsync(LaneS.Watchdog), "fixture", "A unit never reached its barrier.");
    }

    /// <summary>Abort every request still in the pipeline, as a forced shutdown would.</summary>
    public void AbortInFlight()
    {
        foreach (var http in inFlight.Keys)
        {
            try { http.Abort(); }
            catch (ObjectDisposedException) { } // The request finished while the snapshot was taken.
        }
    }

    public Task<(int Status, string Body)> PostHttpAsync(string path, int id) =>
        SendAsync(path, JsonSerializer.Serialize(new { tenant = "A", id }));

    public Task<(int Status, string Body)> PostGraphQLAsync(params (string Alias, int Id)[] fields) =>
        SendAsync("/graphql", JsonSerializer.Serialize(new
        {
            query = "{ " + string.Join(" ", fields.Select(field =>
                $$"""{{field.Alias}}: work(input:{tenant:"A",id:{{field.Id}}}){ id label }""")) + " }"
        }));

    private async Task<(int Status, string Body)> SendAsync(string path, string json)
    {
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client!.PostAsync(path, content);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException)
        {
            return (-1, ""); // An aborted request has no response.
        }
    }

    /// <summary>Record the completion and point counts the check has just asserted. The first call wins.</summary>
    public void MarkCounted() => counted ??= (Sink.Accepted, Metrics.DispatchCount);

    /// <summary>Nothing may arrive between the check's counting and the end of host shutdown.</summary>
    public void RequireNothingAfterCounting() => LaneS.Require(afterCounting is null, "late-completion", afterCounting ?? "");

    public async ValueTask DisposeAsync()
    {
        CleanupRelease.TrySetResult();
        NonCooperativeRelease.TrySetResult();
        AbortInFlight();
        try
        {
            if (app is not null)
            {
                using var stop = new CancellationTokenSource(LaneS.Watchdog);
                await app.StopAsync(stop.Token);
                await app.DisposeAsync();
            }
        }
        finally
        {
            client?.Dispose();
            // The sink and listener outlive every unit: the host has stopped before they stop counting.
            if (counted is { } marked)
                afterCounting = marked == (Sink.Accepted, Metrics.DispatchCount) ? null
                    : $"Counted {marked}; {Sink.Accepted} completions and {Metrics.DispatchCount} points after host stop.";
            budgetMeter.Dispose();
            Metrics.Dispose();
            entered.Dispose();
        }
    }

    private sealed class Bridge(LaneSFixture fixture) : ITransportOperationDispatcher
    {
        public async ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
            string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
        {
            if (operationId == DeadlineId)
                return await fixture.Deadline.DispatchAsync<TRequest, TResponse>(
                    fixture.Dispatcher, operationId, request, operationContext, cancellationToken);
            Interlocked.Increment(ref fixture.bridgeCalls);
            var dispatch = fixture.Budget.DispatchAsync<TRequest, TResponse>(
                fixture.Dispatcher, operationId, request, operationContext, cancellationToken);
            if (fixture.Options.EndRequestOnAbort)
            {
                // Only this single-field fixture lets the resolver exit on abort. The handler still receives
                // cancellation and the fixture owns the underlying non-cooperative dispatch until it finishes.
                var unit = dispatch.AsTask();
                fixture.OutlivingDispatch = unit;
                return await unit.WaitAsync(cancellationToken);
            }
            var result = await dispatch;
            // Broken fixture: lets an observer failure change the transport result.
            if (fixture.Options.BreakIsolation && Volatile.Read(ref fixture.observerFaulted) != 0)
                throw new InvalidOperationException("Observer failure leaked into the result.");
            return result;
        }
    }

    /// <summary>The request ID's last digit selects the behavior: 0 success, 1 failure, 2 fault,
    /// 3 cooperative wait until canceled, 4 non-cooperative wait until the fixture releases it.</summary>
    private sealed class WorkHandler(LaneSFixture fixture) : IOperationHandler<Request, Response>, IAsyncDisposable
    {
        public async ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
        {
            Interlocked.Increment(ref fixture.handlerEntries);
            switch (request.Id % 10)
            {
                case 1:
                    return OperationResult<Response>.Failure(new OperationError("resource.conflict", "Fixed conflict."));
                case 2:
                    throw new InvalidOperationException("Fixed fault.");
                case 3:
                    fixture.SignalEntered();
                    await Task.Delay(Timeout.Infinite, token);
                    break;
                case 4:
                    fixture.SignalEntered();
                    await fixture.NonCooperativeRelease.Task; // Deliberately ignores cancellation.
                    break;
            }
            return OperationResult<Response>.Success(new(request.Tenant, request.Id, "ok"));
        }

        public async ValueTask DisposeAsync()
        {
            if (!fixture.Options.HoldCleanup) return;
            fixture.SignalEntered();
            await fixture.CleanupRelease.Task;
        }
    }
}

/// <summary>A module that owns one budget and a callback-observed dispatcher; disposal drains the budget.</summary>
sealed class DispatchModule : IAsyncDisposable
{
    private readonly OperationDispatcher dispatcher;

    public DispatchModule(CompletionSink sink, bool callbackThrows)
    {
        var clock = new FixedClock(LaneSFixture.Now);
        var registry = new OperationRegistryBuilder()
            .Register<Request, Response>(LaneSFixture.WorkId, () => new ImmediateHandler()).Build();
        dispatcher = new OperationDispatcher(registry, completion =>
        {
            sink.Accept(OperationDispatchCompletionLogRecord.ProjectOrNull(completion, clock.GetUtcNow(), includeCorrelation: true),
                Budget.GetSnapshot().ActiveOperations);
            if (callbackThrows) throw new InvalidOperationException("Fixture callback fault.");
        });
    }

    public OperationConcurrencyBudget Budget { get; } = new(1);

    public ValueTask<OperationResult<Response>> DispatchAsync() =>
        Budget.DispatchAsync<Request, Response>(dispatcher, LaneSFixture.WorkId, new("A", 0), new OperationContext("lane-s"));

    /// <summary>Dispatch through this module's budget, as a transport bridge would.</summary>
    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(string operationId, TRequest request,
        OperationContext context, CancellationToken cancellationToken) =>
        Budget.DispatchAsync<TRequest, TResponse>(dispatcher, operationId, request, context, cancellationToken);

    public async ValueTask DisposeAsync() => await Budget.DrainAsync();

    public sealed class ImmediateHandler : IOperationHandler<Request, Response>
    {
        public ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token) =>
            ValueTask.FromResult(OperationResult<Response>.Success(new(request.Tenant, request.Id, "ok")));
    }
}

sealed class NoResource : IAsyncDisposable
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
