using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Cehpalon.Engine.Composition;
using Cehpalon.Engine.Core;
using Cehpalon.Engine.Tenancy;

// Process-wide census of Engine metric instruments against the draft #18 label budget.
// The listener starts before any Engine instrument is published so the census sees every one.
var checks = new List<object>();
var failures = 0;
void Assert(bool condition, string message = "Assertion failed")
{
    if (!condition) throw new InvalidOperationException(message);
}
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

const string hostBudgetMeter = "Host.Deployment.Budget";
var published = new List<(string Meter, string Name, string? Unit, string Kind)>();
var measurements = new List<(string Meter, string Name, string Tags)>();
var census = new object();
string Kind(Instrument instrument) => instrument.GetType().Name.Split('`')[0] + "<" +
    string.Join(",", instrument.GetType().GetGenericArguments().Select(type => type.Name)) + ">";
string Tags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
{
    var pairs = new List<string>();
    foreach (var tag in tags) pairs.Add(tag.Key + "=" + Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture));
    pairs.Sort(StringComparer.Ordinal);
    return string.Join(";", pairs);
}
void Measured<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
{
    var row = (instrument.Meter.Name, instrument.Name, Tags(tags));
    lock (census) measurements.Add(row);
}

using var listener = new MeterListener();
listener.InstrumentPublished = (instrument, observer) =>
{
    // Engine meters and the one host-selected budget meter. Anything else in the process is out of scope.
    if (!instrument.Meter.Name.StartsWith("Cehpalon.", StringComparison.Ordinal) && instrument.Meter.Name != hostBudgetMeter)
        return;
    lock (census) published.Add((instrument.Meter.Name, instrument.Name, instrument.Unit, Kind(instrument)));
    observer.EnableMeasurementEvents(instrument);
};
listener.SetMeasurementEventCallback<double>(Measured);
listener.SetMeasurementEventCallback<int>(Measured);
listener.SetMeasurementEventCallback<long>(Measured);
listener.Start();

// Workload: every native dispatch outcome plus a nested invocation, using private-looking inputs.
var privateContext = new OperationContext("synthetic-tenant-a-correlation",
    new Dictionary<string, string> { ["tenant"] = "synthetic-tenant-a", ["private-key"] = "private-value" });
OperationDispatcher? inner = null;
var registry = new OperationRegistryBuilder()
    .Register<int, int>("private.run", () => new Handler(async (request, context, token) =>
    {
        switch (request)
        {
            case 1: return OperationResult<int>.Failure(new OperationError("private.failure", "synthetic-tenant-a failed"));
            case 2:
                // Ends only through the caller's token; no timing dependence.
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Expected caller cancellation.");
            case 3: throw new InvalidOperationException("private fault for synthetic-tenant-a");
            case 4: return await inner!.DispatchAsync<int, int>("private.run", 0, context, token);
            default: return OperationResult<int>.Success(request);
        }
    }))
    .Build();
var dispatcher = new OperationDispatcher(registry);
inner = dispatcher;
Assert((await dispatcher.DispatchAsync<int, int>("private.run", 0, privateContext)).IsSuccess);
Assert(!(await dispatcher.DispatchAsync<int, int>("private.run", 1, privateContext)).IsSuccess);
using (var canceled = new CancellationTokenSource())
{
    var call = dispatcher.DispatchAsync<int, int>("private.run", 2, privateContext, canceled.Token).AsTask();
    canceled.Cancel();
    try { await call; throw new InvalidOperationException("Expected cancellation."); }
    catch (OperationCanceledException) { }
}
try { await dispatcher.DispatchAsync<int, int>("private.run", 3, privateContext); throw new InvalidOperationException("Expected fault."); }
catch (InvalidOperationException error) when (error.Message.StartsWith("private fault", StringComparison.Ordinal)) { }
Assert((await dispatcher.DispatchAsync<int, int>("private.run", 4, privateContext)).IsSuccess);

// Workload: every reachable lifecycle phase/outcome pair.
var catalog = new[] { new ModuleDescriptor("core", ModuleRole.Support), new ModuleDescriptor("api", ModuleRole.EntryPoint, ["core"]) };
var compiled = CompositionCompiler.Compile(JsonSerializer.Serialize(new
{
    Cehpalon = new { SchemaVersion = 1, Architecture = "Modular", Topology = "SingleProcess", Pattern = "RequestReply",
        Modules = new { core = new { Enabled = true }, api = new { Enabled = true } } }
}), catalog);
Assert(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics));
var plan = compiled.Plan!;
ModuleRegistration Module(string id, Func<CancellationToken, IAsyncDisposable> create) =>
    new(id, token => ValueTask.FromResult(create(token)));
// Activation success, then disposal success.
await (await PlanActivator.ActivateAsync(plan, [Module("core", _ => new Resource()), Module("api", _ => new Resource())])).DisposeAsync();
// Activation fault rolls back core successfully.
await Expect<InvalidOperationException>(() => PlanActivator.ActivateAsync(plan,
    [Module("core", _ => new Resource()), Module("api", _ => throw new InvalidOperationException("private module fault"))]).AsTask());
// Activation fault whose rollback also faults.
await Expect<AggregateException>(() => PlanActivator.ActivateAsync(plan,
    [Module("core", _ => new Resource(fail: true)), Module("api", _ => throw new InvalidOperationException("private module fault"))]).AsTask());
// Activation cancellation observed by a factory.
using (var activation = new CancellationTokenSource())
{
    await Expect<OperationCanceledException>(() => PlanActivator.ActivateAsync(plan,
    [
        Module("core", _ => new Resource()),
        Module("api", token => { activation.Cancel(); token.ThrowIfCancellationRequested(); return new Resource(); })
    ], activation.Token).AsTask());
}
// Disposal fault.
await Expect<AggregateException>(async () =>
    await (await PlanActivator.ActivateAsync(plan, [Module("core", _ => new Resource(fail: true)), Module("api", _ => new Resource())])).DisposeAsync());

// Workload: both budgets on their default meters, with one admission held open during collection.
var coreBudget = new OperationConcurrencyBudget(2);
var tenantBudget = new TenantOperationConcurrencyBudget(4, 2);
using var coreMeter = coreBudget.CreateMetrics();
using var tenantMeter = tenantBudget.CreateMetrics();
var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var holding = new OperationDispatcher(new OperationRegistryBuilder()
    .Register<int, int>("private.hold", () => new Handler(async (request, _, _) =>
    {
        await release.Task;
        return OperationResult<int>.Success(request);
    })).Build());
var held = coreBudget.DispatchAsync<int, int>(holding, "private.hold", 7, privateContext).AsTask();
listener.RecordObservableInstruments();
release.SetResult();
Assert((await held).Value == 7);

const string dispatchHistogram = "cehpalon.operation.dispatch.duration";
const string lifecycleHistogram = "cehpalon.module.lifecycle.duration";
string[] coreGauges = ["cehpalon.operation_budget.active", "cehpalon.operation_budget.capacity", "cehpalon.operation_budget.closed"];
string[] tenantGauges = [.. coreGauges, "cehpalon.operation_budget.active_tenants", "cehpalon.operation_budget.tenant_capacity"];
string[] outcomes = ["canceled", "failure", "fault", "success"];
string[] lifecycleOutcomes = ["canceled", "fault", "success"];
string[] phases = ["activation", "disposal", "rollback"];
List<(string Meter, string Name, string Tags)> Snapshot() { lock (census) return measurements.ToList(); }

await Check("telemetry-census-publishes-only-the-declared-instruments", () => Sync(() =>
{
    var expected = new List<(string Meter, string Name, string? Unit, string Kind)>
    {
        ("Cehpalon.Engine.Core", dispatchHistogram, "s", "Histogram<Double>"),
        ("Cehpalon.Engine.Composition", lifecycleHistogram, "s", "Histogram<Double>")
    };
    string? Unit(string gauge) => gauge switch
    {
        "cehpalon.operation_budget.closed" => null,
        "cehpalon.operation_budget.active_tenants" => "{tenant}",
        _ => "{operation}"
    };
    expected.AddRange(coreGauges.Select(name => ("Cehpalon.Engine.Core.Budget", name, Unit(name), "ObservableGauge<Int32>")));
    expected.AddRange(tenantGauges.Select(name => ("Cehpalon.Engine.Tenancy.Budget", name, Unit(name), "ObservableGauge<Int32>")));
    List<(string, string, string?, string)> observed;
    lock (census) observed = published.ToList();
    string Render(IEnumerable<(string Meter, string Name, string? Unit, string Kind)> rows) =>
        string.Join(Environment.NewLine, rows.Select(row => $"{row.Meter}/{row.Name} [{row.Unit}] {row.Kind}").Order(StringComparer.Ordinal));
    Assert(Render(observed) == Render(expected), "Published instruments:" + Environment.NewLine + Render(observed));
    var names = observed.Select(row => row.Item2).Distinct().ToArray();
    Assert(names.Length == 7 && names.Count(name => name.EndsWith(".duration", StringComparison.Ordinal)) == 2,
        "The draft allows two histogram names and five gauge names.");
}));

await Check("telemetry-dispatch-histogram-uses-only-the-native-outcome-tag", () => Sync(() =>
{
    var rows = Snapshot().Where(row => row.Name == dispatchHistogram).ToArray();
    Assert(rows.Length == 7, "Seven recorded Core invocations, including one nested and one budgeted: " + rows.Length);
    Assert(rows.All(row => row.Meter == "Cehpalon.Engine.Core" && row.Tags.StartsWith("outcome=", StringComparison.Ordinal) &&
        !row.Tags.Contains(';')), "Only the outcome tag is allowed.");
    var values = rows.Select(row => row.Tags["outcome=".Length..]).Distinct().Order(StringComparer.Ordinal).ToArray();
    Assert(values.SequenceEqual(outcomes), "Observed outcomes: " + string.Join(",", values));
    Assert(rows.Count(row => row.Tags == "outcome=success") == 4, "Plain, outer, nested and budgeted successes each record.");
}));

await Check("telemetry-lifecycle-histogram-uses-only-native-phase-and-outcome-tags", () => Sync(() =>
{
    var rows = Snapshot().Where(row => row.Name == lifecycleHistogram).ToArray();
    Assert(rows.All(row => row.Meter == "Cehpalon.Engine.Composition"));
    var pairs = rows.Select(row =>
    {
        var tags = row.Tags.Split(';');
        Assert(tags.Length == 2 && tags[0].StartsWith("outcome=", StringComparison.Ordinal) &&
            tags[1].StartsWith("phase=", StringComparison.Ordinal), "Unexpected lifecycle tags: " + row.Tags);
        var pair = (Phase: tags[1]["phase=".Length..], Outcome: tags[0]["outcome=".Length..]);
        Assert(phases.Contains(pair.Phase) && lifecycleOutcomes.Contains(pair.Outcome), "Out-of-contract value: " + row.Tags);
        return pair.Phase + "/" + pair.Outcome;
    }).Distinct().Order(StringComparer.Ordinal).ToArray();
    Assert(pairs.SequenceEqual(new[]
    {
        "activation/canceled", "activation/fault", "activation/success",
        "disposal/fault", "disposal/success", "rollback/fault", "rollback/success"
    }), "Observed pairs: " + string.Join(",", pairs));
}));

await Check("telemetry-budget-gauges-carry-no-tags", () => Sync(() =>
{
    var rows = Snapshot().Where(row => row.Name.StartsWith("cehpalon.operation_budget.", StringComparison.Ordinal)).ToArray();
    Assert(rows.Length == coreGauges.Length + tenantGauges.Length, "One collection per gauge: " + rows.Length);
    Assert(rows.All(row => row.Tags.Length == 0), "Budget gauges must have an empty label set.");
    Assert(rows.Select(row => row.Meter).Distinct().Order(StringComparer.Ordinal)
        .SequenceEqual(new[] { "Cehpalon.Engine.Core.Budget", "Cehpalon.Engine.Tenancy.Budget" }), "Two budget meter names at most.");
}));

await Check("telemetry-series-stay-within-the-draft-ceiling", () => Sync(() =>
{
    // Native bound: 4 Core outcomes + 3 phases x 3 Composition outcomes + 3 Core and 5 tenant gauge series = 21.
    // The draft's reserved gauge allowance is 5 names x 2 meters = 10, giving its stated 23; the ceiling is 42.
    var nativeBound = outcomes.Length + phases.Length * lifecycleOutcomes.Length + coreGauges.Length + tenantGauges.Length;
    Assert(nativeBound == 21, "Native series bound changed: " + nativeBound);
    var gaugeAllowance = tenantGauges.Length * 2;
    Assert(gaugeAllowance == 10 && outcomes.Length + phases.Length * lifecycleOutcomes.Length + gaugeAllowance == 23);
    var series = Snapshot().Select(row => row.Meter + "/" + row.Name + "{" + row.Tags + "}").Distinct().Count();
    Assert(series == 4 + 7 + 8, "Observed series: " + series);
    Assert(series <= nativeBound && nativeBound <= 23 && 23 <= 42, "Series must stay under the 42-series ceiling.");
    Assert(8 + 3 * 8 + gaugeAllowance == 42, "Ceiling: 8 Core outcomes, 3 phases x 8 outcomes and 10 gauge series.");
    Assert(outcomes.Length <= 8 && lifecycleOutcomes.Length <= 8 && phases.Length <= 3, "Per-histogram value ceilings.");
}));

await Check("telemetry-tag-values-exclude-ids-context-and-errors", () => Sync(() =>
{
    var rendered = string.Join("|", Snapshot().Select(row => row.Tags));
    foreach (var sentinel in new[] { "synthetic-tenant-a", "private", "tenant", "correlation", "core", "api" })
        Assert(!rendered.Contains(sentinel, StringComparison.OrdinalIgnoreCase), "Metric tags leaked: " + sentinel);
}));

await Check("telemetry-host-selected-budget-meter-keeps-names-and-no-tags", () => Sync(() =>
{
    var before = Snapshot().Count;
    using (var hostMeter = new TenantOperationConcurrencyBudget(3, 1).CreateMetrics(hostBudgetMeter))
    {
        Assert(hostMeter.Name == hostBudgetMeter);
        listener.RecordObservableInstruments();
    }
    var rows = Snapshot().Skip(before).Where(row => row.Meter == hostBudgetMeter).ToArray();
    Assert(rows.Select(row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(tenantGauges.Order(StringComparer.Ordinal)),
        "Host-selected meter instruments: " + string.Join(",", rows.Select(row => row.Name)));
    Assert(rows.All(row => row.Tags.Length == 0));
}));

var output = new
{
    observedAtUtc = DateTimeOffset.UtcNow,
    framework = RuntimeInformation.FrameworkDescription,
    os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    scope = "In-process metric census against the draft #18 label budget. Not exporter, backend, bucket-expansion, overhead or production qualification.",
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

static async Task Expect<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

sealed class Handler(Func<int, OperationContext, CancellationToken, ValueTask<OperationResult<int>>> action)
    : IOperationHandler<int, int>
{
    public ValueTask<OperationResult<int>> HandleAsync(int request, OperationContext context, CancellationToken cancellationToken)
        => action(request, context, cancellationToken);
}

sealed class Resource(bool fail = false) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => fail ? ValueTask.FromException(new InvalidOperationException("private cleanup fault")) : ValueTask.CompletedTask;
}
