using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Cehpalon.Engine.Composition;
using Cehpalon.Engine.Core;
using Cehpalon.Engine.Transports.GraphQL;
using Cehpalon.Engine.Transports.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// ADR-0057 Lane S: shutdown and recovery visibility as exact counts on loopback fixtures.
// This process runs nothing else and every check is serialized, so the process-wide Core and Composition
// histograms count only the current check's work. Every check has a broken-fixture control that must fail.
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
// so every check below starts with the instrument in place and no point recorded.
await LaneS.PublishDispatchHistogramAsync();

await Check("graceful-drain-yields-one-completion-per-admitted-unit-before-the-drain-completes", async () =>
    await LaneS.GracefulDrainAsync(new()));
await Check("forced-deadline-loses-and-duplicates-no-completion", async () =>
    await LaneS.ForcedDeadlineAsync(new(SkipAbort: false, WithNonCooperative: true)));
await Check("activation-fault-rollback-and-fresh-activation-stay-visible", async () =>
    await LaneS.RecoveryAsync(lateListener: false));
await Check("throwing-callback-and-listener-leave-graceful-drain-results-unchanged", async () =>
{
    var baseline = await LaneS.GracefulDrainAsync(new());
    var isolated = await LaneS.GracefulDrainAsync(new(CallbackThrows: true, ListenerThrows: true));
    LaneS.Require(isolated == baseline, "isolation", $"Expected {baseline}; got {isolated}.");
    return null;
});

await Control("control-undersized-sink-fails-graceful-drain", "sink", () =>
    LaneS.GracefulDrainAsync(new(SinkShortfall: 1)));
await Control("control-dispatcher-without-callback-fails-graceful-drain", "ordering", () =>
    LaneS.GracefulDrainAsync(new(WithoutCallback: true)));
await Control("control-counting-without-awaiting-the-drain-fails-graceful-drain", "ordering", () =>
    LaneS.GracefulDrainAsync(new(CountWithoutDrain: true)));
await Control("control-skipped-abort-fails-forced-deadline", "forced", () =>
    LaneS.ForcedDeadlineAsync(new(SkipAbort: true, WithNonCooperative: false)));
await Control("control-late-lifecycle-listener-fails-recovery", "lifecycle", () =>
    LaneS.RecoveryAsync(lateListener: true));
await Control("control-callback-failing-before-projection-fails-isolation", "ordering", () =>
    LaneS.GracefulDrainAsync(new(CallbackThrows: true, ListenerThrows: true, CallbackThrowsBeforeProjection: true)));

var report = new
{
    scope = "Experimental ADR-0057 Lane S loopback fixtures; visibility only, no export, durability, timing budget or production proof",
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
    int SinkShortfall = 0, bool WithoutCallback = false, bool CountWithoutDrain = false,
    bool CallbackThrows = false, bool ListenerThrows = false, bool CallbackThrowsBeforeProjection = false);

sealed record ForcedOptions(bool SkipAbort, bool WithNonCooperative);

static class LaneS
{
    public static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(30); // Failure bound only; barriers set the order.
    private const string CapacityCode = OperationConcurrencyBudget.CapacityExceededCode;

    public static async Task PublishDispatchHistogramAsync()
    {
        var registry = new OperationRegistryBuilder()
            .Register<Request, Response>(LaneSFixture.WorkId, () => new DispatchModule.ImmediateHandler()).Build();
        var result = await new OperationDispatcher(registry)
            .DispatchAsync<Request, Response>(LaneSFixture.WorkId, new("A", 0), new OperationContext("lane-s-warmup"));
        Require(result.IsSuccess, "fixture", "The warm-up dispatch must succeed.");
    }

    public static void Require(bool condition, string marker, string message)
    {
        if (!condition) throw new LaneSFailure(marker, message);
    }

    /// <summary>Item 1: N admitted units held in handler cleanup, then DrainAsync, then release.</summary>
    public static async Task<string> GracefulDrainAsync(DrainOptions options)
    {
        // Units: three HTTP requests, two fields of one GraphQL document, and the one admitted field of a mixed document.
        const int units = 6;
        await using var f = await LaneSFixture.StartAsync(new FixtureOptions(
            Capacity: units, HoldCleanup: true, SinkCapacity: units - options.SinkShortfall,
            WithCallback: !options.WithoutCallback, CallbackThrows: options.CallbackThrows,
            CallbackThrowsBeforeProjection: options.CallbackThrowsBeforeProjection, ListenerThrows: options.ListenerThrows));

        // An unregistered ID is admitted (capacity is free and admission is open) and must leave no trace.
        var missing = await f.PostHttpAsync("/missing", 1);
        Require(missing.Status == 422 && HttpCode(missing.Body) == "operation.not_found" && f.BridgeCalls == 1,
            "unregistered", $"Unregistered row: {missing.Status} {missing.Body}, bridge calls {f.BridgeCalls}.");
        var idle = f.Metrics.ReadBudget();
        Require(idle == (0, 0) && f.Sink.Accepted == 0 && f.Metrics.DispatchOutcomes.Count == 0,
            "unregistered", $"Unregistered row left gauges {idle}, {f.Sink.Accepted} completions, {f.Metrics.DispatchOutcomes.Count} points.");

        var success = f.PostHttpAsync("/work", 10);
        var failure = f.PostHttpAsync("/work", 11);
        var fault = f.PostHttpAsync("/work", 12);
        var pair = f.PostGraphQLAsync(("g1", 20), ("g2", 50));
        await f.WaitEnteredAsync(5);
        var mixed = f.PostGraphQLAsync(("m1", 30), ("m2", 40));
        await f.WaitEnteredAsync(1);
        var full = f.Metrics.ReadBudget();
        Require(full == (units, 0) && f.Sink.Accepted == 0 && f.Metrics.DispatchOutcomes.Count == 0,
            "ordering", $"Held units must not complete before cleanup; gauges {full}, {f.Sink.Accepted} completions.");

        var drain = f.Budget.DrainAsync();
        var atDrainCompletion = drain.ContinueWith(_ => (f.Sink.Accepted, f.Metrics.DispatchOutcomes.Count),
            TaskContinuationOptions.ExecuteSynchronously);
        var closing = f.Metrics.ReadBudget();
        Require(closing == (units, 1) && !drain.IsCompleted, "gauge", $"Right after DrainAsync: gauges {closing}, completed {drain.IsCompleted}.");

        var lateHttp = await f.PostHttpAsync("/work", 70);
        var lateField = await f.PostGraphQLAsync(("late", 60));
        Require(lateHttp.Status == 503 && HttpCode(lateHttp.Body) == CapacityCode && FieldCode(lateField.Body, "late") == CapacityCode,
            "rejection", $"After close: HTTP {lateHttp.Status} {lateHttp.Body}; GraphQL {lateField.Body}.");
        Require(f.Sink.Accepted == 0 && f.Metrics.DispatchOutcomes.Count == 0 && f.Metrics.ReadBudget() == (units, 1),
            "rejection", "Rejected work must add no completion or histogram point.");

        (int Completions, int Points) counted;
        if (options.CountWithoutDrain)
        {
            counted = (f.Sink.Accepted, f.Metrics.DispatchOutcomes.Count);
            f.CleanupRelease.TrySetResult();
        }
        else
        {
            f.CleanupRelease.TrySetResult();
            await drain.WaitAsync(Watchdog);
            counted = await atDrainCompletion.WaitAsync(Watchdog);
        }
        Require(counted == (units, units), "ordering", $"When the drain completed: {counted.Completions} completions and {counted.Points} points; expected {units} of each.");
        await drain.WaitAsync(Watchdog);

        var statuses = $"{(await success).Status},{(await failure).Status},{(await fault).Status}";
        Require(statuses == "200,409,500", "responses", "HTTP statuses " + statuses);
        var pairBody = (await pair).Body;
        Require(FieldLabel(pairBody, "g1") == "ok" && FieldLabel(pairBody, "g2") == "ok", "responses", pairBody);
        var mixedBody = (await mixed).Body;
        var mixedRow = new[] { "m1", "m2" }.Select(alias => FieldLabel(mixedBody, alias) ?? FieldCode(mixedBody, alias))
            .Order(StringComparer.Ordinal).ToArray();
        Require(mixedRow.SequenceEqual(["ok", CapacityCode]), "responses", "Mixed document " + mixedBody);

        Require(f.Sink.Drops == 0 && f.Sink.Nulls == 0, "sink", $"Sink dropped {f.Sink.Drops} and rejected {f.Sink.Nulls} records.");
        var records = f.Sink.Records();
        RequireRecords(records);
        var completions = Multiset(records.Select(record => record.Outcome));
        var points = Multiset(f.Metrics.DispatchOutcomes);
        Require(completions == "failure:1,fault:1,success:4" && points == completions, "histogram",
            $"Completions {completions}; histogram {points}.");
        var drained = f.Metrics.ReadBudget();
        Require(drained == (0, 1), "gauge", $"After the drain: gauges {drained}.");
        return $"unregistered=422; held={statuses}; pair=ok,ok; mixed=1 admitted,1 rejected; late=503,{CapacityCode}; completions={completions}; histogram={points}; gauges=({units},1)->(0,1)";
    }

    /// <summary>Item 2: the drain wait is canceled after 2 s, then in-flight requests are aborted.</summary>
    public static async Task<string?> ForcedDeadlineAsync(ForcedOptions options)
    {
        var budgeted = options.WithNonCooperative ? 4 : 3;
        await using var f = await LaneSFixture.StartAsync(new FixtureOptions(
            Capacity: 8, HoldCleanup: false, SinkCapacity: 8, WithCallback: true));

        // OperationDeadline row (unbudgeted): a cooperative handler cut short by a 250 ms deadline.
        var deadline = await f.PostHttpAsync("/deadline", 33);
        await f.WaitEnteredAsync(1);
        var first = f.Sink.Records();
        Require(deadline.Status == 504 && HttpCode(deadline.Body) == OperationDeadline.DeadlineExceededCode
            && first.Count == 1 && first[0].Outcome == "canceled" && first[0].DurationMs < 250 + 2_000,
            "deadline", $"Deadline row: {deadline.Status} {deadline.Body}; completions {Multiset(first.Select(r => r.Outcome))}.");

        var cooperative = new[] { f.PostHttpAsync("/work", 3), f.PostHttpAsync("/work", 13), f.PostGraphQLAsync(("c1", 23)) };
        var stubborn = options.WithNonCooperative ? f.PostHttpAsync("/work", 4) : null;
        await f.WaitEnteredAsync(budgeted);

        using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            try
            {
                await f.Budget.DrainAsync(wait.Token);
                throw new LaneSFailure("forced", "The drain finished while every unit was still running.");
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
        }
        var closing = f.Metrics.ReadBudget();
        Require(closing == (budgeted, 1) && f.Sink.Accepted == 1, "forced", $"After the 2 s drain wait: gauges {closing}, {f.Sink.Accepted} completions.");

        var abortedAt = Stopwatch.GetTimestamp();
        if (!options.SkipAbort) f.AbortInFlight();
        var release = options.WithNonCooperative
            ? Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => f.NonCooperativeRelease.TrySetResult(), TaskScheduler.Default)
            : Task.CompletedTask;
        var cooperativeArrived = await f.Sink.WaitForAcceptedAsync(1 + 3, TimeSpan.FromSeconds(2));
        Require(cooperativeArrived, "forced", $"Only {f.Sink.Accepted - 1} of 3 cooperative completions arrived within 2 s of the abort.");
        var cooperativeOutcomes = f.Sink.Records().Skip(1).Take(3).Select(record => record.Outcome).ToArray();
        Require(cooperativeOutcomes.All(outcome => outcome is "canceled" or "fault"), "forced",
            "Cooperative outcomes " + string.Join(",", cooperativeOutcomes));

        await release;
        string? note = null;
        if (options.WithNonCooperative)
        {
            Require(await f.Sink.WaitForAcceptedAsync(1 + 3 + 1, Watchdog), "forced", "The non-cooperative completion never arrived.");
            var late = Stopwatch.GetElapsedTime(abortedAt, f.Sink.AcceptedAt(4));
            note = $"non-cooperative completion arrived {late.TotalSeconds:F1} s after the abort (reported, not failed)";
        }
        await f.Budget.DrainAsync().WaitAsync(Watchdog);
        foreach (var request in cooperative.Append(stubborn ?? Task.FromResult((0, ""))))
            await request.WaitAsync(Watchdog);

        var records = f.Sink.Records();
        Require(f.Sink.Accepted == 1 + budgeted && records.Count == 1 + budgeted && f.Sink.Drops == 0 && f.Sink.Nulls == 0,
            "forced", $"Expected {1 + budgeted} completions exactly once; got {f.Sink.Accepted} ({f.Sink.Drops} dropped).");
        RequireRecords(records);
        var completions = Multiset(records.Select(record => record.Outcome));
        var points = Multiset(f.Metrics.DispatchOutcomes);
        Require(points == completions, "histogram", $"Completions {completions}; histogram {points}.");
        if (options.WithNonCooperative)
            Require(records[4].Outcome == "success", "forced", "The non-cooperative unit must complete exactly once, as success.");
        Require(f.Metrics.ReadBudget() == (0, 1), "gauge", "Admission must end closed and empty.");
        return note;
    }

    /// <summary>Item 3: an activation fault rolls back; a fresh activation then dispatches and is observed again.</summary>
    public static async Task<string?> RecoveryAsync(bool lateListener)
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
        var metrics = lateListener ? null : new MetricProbe(null, throwFromHistograms: false);
        var modules = new List<DispatchModule>();
        ModuleRegistration Registration(string id, bool fail) => new(id, async _ =>
        {
            if (fail) throw new InvalidOperationException("Fixed activation fault.");
            if (id != "core") return new NoResource();
            var module = new DispatchModule(sink);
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

            metrics ??= new MetricProbe(null, throwFromHistograms: false);
            Require(modules.Count == 1 && modules[0].Budget.GetSnapshot() == new OperationConcurrencySnapshot(1, 0, true),
                "recovery", "Rollback must drain and close the first module's budget.");
            var stale = await modules[0].DispatchAsync();
            Require(!stale.IsSuccess && stale.Error!.Code == CapacityCode && sink.Accepted == 1, "recovery",
                "A rolled-back budget must reject work without a completion.");

            var lease = await PlanActivator.ActivateAsync(plan, order.Select(id => Registration(id, false)));
            await lease.DisposeAsync();
            Require(modules.Count == 2 && modules[1].Budget.GetSnapshot().IsAdmissionClosed, "recovery",
                "The fresh module must be activated and then drained on disposal.");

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
            Require(Multiset(metrics.DispatchOutcomes) == "success:2", "histogram",
                "Dispatch histogram " + Multiset(metrics.DispatchOutcomes));
            return null;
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

    private static string? FieldLabel(string body, string alias)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty(alias, out var field) && field.ValueKind == JsonValueKind.Object
            ? field.GetProperty("label").GetString()
            : null;
    }

    private static string? FieldCode(string body, string alias)
    {
        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("errors", out var errors)) return null;
        foreach (var error in errors.EnumerateArray())
            if (error.TryGetProperty("path", out var path) && path.EnumerateArray().Select(segment => segment.ToString()).SequenceEqual([alias]))
                return error.GetProperty("extensions").GetProperty("code").GetString();
        return null;
    }
}

sealed record FixtureOptions(
    int Capacity, bool HoldCleanup, int SinkCapacity, bool WithCallback,
    bool CallbackThrows = false, bool CallbackThrowsBeforeProjection = false, bool ListenerThrows = false);

/// <summary>A preallocated, non-blocking completion sink. A full sink counts a drop instead of blocking or growing.</summary>
sealed class CompletionSink(int capacity)
{
    private readonly OperationDispatchCompletionLogRecord?[] slots = new OperationDispatchCompletionLogRecord?[capacity];
    private readonly long[] acceptedAt = new long[capacity];
    private int accepted, drops, nulls;

    public int Accepted => Volatile.Read(ref accepted);
    public int Drops => Volatile.Read(ref drops);
    public int Nulls => Volatile.Read(ref nulls);

    public void Accept(OperationDispatchCompletionLogRecord? record)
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
        Volatile.Write(ref acceptedAt[index], Stopwatch.GetTimestamp());
        Volatile.Write(ref slots[index], record);
    }

    public long AcceptedAt(int index) => Volatile.Read(ref acceptedAt[index]);

    public IReadOnlyList<OperationDispatchCompletionLogRecord> Records() =>
        slots.Take(Math.Min(Accepted, slots.Length)).Select(record => record!).ToArray();

    public async Task<bool> WaitForAcceptedAsync(int count, TimeSpan within)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(within.TotalSeconds * Stopwatch.Frequency);
        while (Accepted < count)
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
    private readonly ConcurrentQueue<string> dispatch = new();

    public MetricProbe(string? budgetMeterName, bool throwFromHistograms)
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
            if (instrument.Name == DispatchDuration) dispatch.Enqueue(Tag(tags, "outcome"));
            else Lifecycle.Enqueue((Tag(tags, "phase"), Tag(tags, "outcome")));
            if (throwFromHistograms) throw new InvalidOperationException("Fixture listener fault.");
        });
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) => gauges[instrument.Name] = value);
        listener.Start();
    }

    public IReadOnlyCollection<string> DispatchOutcomes => dispatch.ToArray();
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
    private int bridgeCalls;

    private LaneSFixture(FixtureOptions options)
    {
        Options = options;
        Sink = new CompletionSink(options.SinkCapacity);
        Metrics = new MetricProbe(BudgetMeterName, options.ListenerThrows);
        Budget = new OperationConcurrencyBudget(options.Capacity);
        budgetMeter = Budget.CreateMetrics(BudgetMeterName);
        var clock = new FixedClock(Now);
        var registry = new OperationRegistryBuilder()
            .Register<Request, Response>(WorkId, () => new WorkHandler(this))
            .Register<Request, Response>(DeadlineId, () => new WorkHandler(this))
            .Build();
        Dispatcher = options.WithCallback
            ? new OperationDispatcher(registry, completion =>
            {
                if (options.CallbackThrowsBeforeProjection) throw new InvalidOperationException("Fixture callback fault.");
                Sink.Accept(OperationDispatchCompletionLogRecord.ProjectOrNull(completion, clock.GetUtcNow(), includeCorrelation: true));
                if (options.CallbackThrows) throw new InvalidOperationException("Fixture callback fault.");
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
            return (-1, error.GetType().Name); // An aborted request has no response.
        }
    }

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
            budgetMeter.Dispose();
            Metrics.Dispose(); // The sink and listener outlive every unit: the host has stopped first.
            entered.Dispose();
        }
    }

    private sealed class Bridge(LaneSFixture fixture) : ITransportOperationDispatcher
    {
        public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
            string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
        {
            if (operationId == DeadlineId)
                return fixture.Deadline.DispatchAsync<TRequest, TResponse>(fixture.Dispatcher, operationId, request, operationContext, cancellationToken);
            Interlocked.Increment(ref fixture.bridgeCalls);
            return fixture.Budget.DispatchAsync<TRequest, TResponse>(fixture.Dispatcher, operationId, request, operationContext, cancellationToken);
        }
    }

    /// <summary>The request ID's last digit selects the behavior: 0 success, 1 failure, 2 fault,
    /// 3 cooperative wait until canceled, 4 non-cooperative wait until the fixture releases it.</summary>
    private sealed class WorkHandler(LaneSFixture fixture) : IOperationHandler<Request, Response>, IAsyncDisposable
    {
        public async ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
        {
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

    public DispatchModule(CompletionSink sink)
    {
        var clock = new FixedClock(LaneSFixture.Now);
        var registry = new OperationRegistryBuilder()
            .Register<Request, Response>(LaneSFixture.WorkId, () => new ImmediateHandler()).Build();
        dispatcher = new OperationDispatcher(registry, completion =>
            sink.Accept(OperationDispatchCompletionLogRecord.ProjectOrNull(completion, clock.GetUtcNow(), includeCorrelation: true)));
    }

    public OperationConcurrencyBudget Budget { get; } = new(1);

    public ValueTask<OperationResult<Response>> DispatchAsync() =>
        Budget.DispatchAsync<Request, Response>(dispatcher, LaneSFixture.WorkId, new("A", 0), new OperationContext("lane-s"));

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
