using System.Text.Json;
using Cehpalon.Engine.Core;

/// <summary>How a fixture host wires its budget drain to host shutdown.</summary>
enum HostDrain
{
    /// <summary>No recipe: the host never drains the budget on stop.</summary>
    None,
    /// <summary>The documented recipe.</summary>
    Awaited,
    /// <summary>Broken recipe: closes admission but returns from stop without awaiting the drain.</summary>
    NotAwaited,
    /// <summary>Broken recipe: awaits the drain without the host's shutdown token.</summary>
    Unbounded
}

/// <summary>
/// The host recipe documented in the README. <see cref="StoppingAsync"/> runs before any service or the web server
/// stops, and closes the budget's admission. A <c>WebApplication</c> stops its web server before user hosted services,
/// so the server stops accepting and waits for in-flight requests first. That order comes from WebApplicationBuilder's
/// registration order with the default sequential stop; other host builders or <c>ServicesStopConcurrently</c> change it. <see cref="StopAsync"/> then waits for any
/// admitted operation that outlives its request or never had one (for example a worker dispatch), bounded by the host's
/// shutdown token. If that wait ends first, admitted work continues and admission stays closed. The <c>mode</c> switch
/// and <c>returned</c> hook exist for the contract checks only.
/// </summary>
sealed class DrainOnHostStop(OperationConcurrencyBudget budget, HostDrain mode = HostDrain.Awaited,
    Action<bool>? returned = null, Action? stopEntered = null) : IHostedLifecycleService
{
    private Task drained = Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        drained = budget.DrainAsync();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Publish the barrier after the recipe either suspended on the drain or returned synchronously.
        var stop = WaitForDrainAsync(cancellationToken);
        stopEntered?.Invoke();
        return stop;
    }

    private async Task WaitForDrainAsync(CancellationToken cancellationToken)
    {
        var timedOut = false;
        try
        {
            if (mode == HostDrain.Awaited)
                await drained.WaitAsync(cancellationToken);
            else if (mode == HostDrain.Unbounded)
                await drained; // Broken: ignores the host's shutdown timeout.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
        }
        returned?.Invoke(timedOut);
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

static class HostStop
{
    private static readonly TimeSpan Barrier = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(10);
    private const string CapacityCode = OperationConcurrencyBudget.CapacityExceededCode;

    /// <summary>Host stop closes admission while an HTTP unit is in flight. The in-flight unit completes with 200,
    /// a request sent during stop is never admitted, a worker-style dispatch after stopping is rejected, and the
    /// recipe's StopAsync does not begin while the server is still waiting for the held request.</summary>
    public static async Task<string> AdmissionClosesAtStoppingAsync(HostDrain drain, bool servicesStopConcurrently = false)
    {
        var f = await LaneSFixture.StartAsync(new(Capacity: 2, HoldCleanup: false, SinkCapacity: 4, WithCallback: true,
            HostDrain: drain, ServicesStopConcurrently: servicesStopConcurrently));
        string late;
        await using (f)
        {
            var held = Task.Run(() => f.PostHttpAsync("/work", 4)); // Non-cooperative: completes only when released.
            await f.WaitEnteredAsync(1);
            var bridgeCalls = f.BridgeCalls;
            var stopping = f.StopHostAsync();
            await WaitClosedAsync(f);
            var response = await f.PostHttpAsync("/work", 10).WaitAsync(LaneS.Watchdog);
            late = response.Status == -1 ? "no-response" : $"{response.Status},{Code(response.Body)}";
            // The server may refuse or reset the request, or the budget may reject it: neither admits it.
            LaneS.Require(late is "no-response" or "503," + CapacityCode, "stop-admission",
                $"A request sent during host stop must not be admitted; got {late}.");
            var worker = await f.DispatchDirectAsync(20);
            LaneS.Require(!worker.IsSuccess && worker.Error!.Code == CapacityCode, "stop-admission",
                "A worker-style dispatch after stopping must be rejected with " + CapacityCode + ".");
            LaneS.Require(!stopping.IsCompleted, "stop-order", "Host stop completed while an admitted HTTP unit was still held.");
            // Give a mis-ordered host time to call the recipe's StopAsync before checking.
            await Task.WhenAny(f.HostDrainStopEntered.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
            LaneS.Require(!f.HostDrainStopEntered.Task.IsCompleted, "server-first",
                "The recipe's StopAsync began while the server was still waiting for the held request.");
            f.NonCooperativeRelease.TrySetResult();
            var heldResponse = await held.WaitAsync(LaneS.Watchdog);
            LaneS.Require(heldResponse.Status == 200, "stop-held", $"The held unit must complete with 200; got {heldResponse.Status}.");
            await stopping.WaitAsync(LaneS.Watchdog);
            LaneS.Require(f.BridgeCalls - bridgeCalls == (late == "no-response" ? 0 : 1), "stop-admission",
                "Only a late request answered by the budget may have reached the bridge.");
            RequireSuccesses(f);
            f.MarkCounted();
        }
        f.RequireNothingAfterCounting();
        return $"late request={late}; worker dispatch={CapacityCode}; recipe stop after server wait; held=200; " +
            "completions=success:1; histogram=success:1";
    }

    /// <summary>Keep one real GraphQL request active across ApplicationStopping and probe the shared budget directly.</summary>
    public static async Task<string> GraphQLAdmissionClosesAtStoppingAsync(HostDrain drain)
    {
        var f = await LaneSFixture.StartAsync(new(Capacity: 2, HoldCleanup: false, SinkCapacity: 4, WithCallback: true,
            HostDrain: drain));
        bool admissionClosed;
        await using (f)
        {
            var applicationStopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = f.ApplicationStopping.Register(() => applicationStopping.TrySetResult());
            var held = f.PostGraphQLAsync(("held", 4)); // Released explicitly after the admission probe.
            Task? stopping = null;
            try
            {
                await f.WaitEnteredAsync(1);
                stopping = f.StopHostAsync();
                await applicationStopping.Task.WaitAsync(LaneS.Watchdog);
                var duringStop = f.Budget.GetSnapshot();
                admissionClosed = duringStop.IsAdmissionClosed;
                LaneS.Require(duringStop.ActiveOperations == 1 && !held.IsCompleted && !stopping.IsCompleted
                    && f.HandlerEntries == 1 && f.Sink.Accepted == 0 && f.Metrics.DispatchCount == 0,
                    "graphql-stop-held", "Expected exactly one held GraphQL field during ApplicationStopping.");

                var probe = await f.DispatchDirectAsync(20).AsTask().WaitAsync(LaneS.Watchdog);
                if (drain == HostDrain.None)
                {
                    LaneS.Require(!admissionClosed && probe.IsSuccess && f.HandlerEntries == 2,
                        "graphql-open-probe", "Without the drain recipe the direct probe must reach its handler and succeed.");
                }
                else
                {
                    LaneS.Require(admissionClosed && !probe.IsSuccess && probe.Error!.Code == CapacityCode
                        && f.HandlerEntries == 1, "graphql-stop-admission",
                        "The drain recipe must reject the direct probe before it reaches its handler.");
                }

                var probeCount = drain == HostDrain.None ? 1 : 0;
                LaneS.Require(f.Sink.Accepted == probeCount && f.Metrics.DispatchCount == probeCount
                    && f.Budget.GetSnapshot().ActiveOperations == 1,
                    "graphql-stop-probe-counts", "Only the admitted probe can add telemetry before the held field finishes.");
            }
            finally
            {
                f.NonCooperativeRelease.TrySetResult();
                if (stopping is not null) await stopping.WaitAsync(LaneS.Watchdog);
            }

            var response = await held.WaitAsync(LaneS.Watchdog);
            LaneS.Require(response == (200, """{"data":{"held":{"id":4,"label":"ok"}}}""")
                && f.BridgeCalls == 1, "graphql-stop-response",
                $"Expected exactly one successful loopback GraphQL field; got {response.Status} and {response.Body}.");
            RequireSuccesses(f, expected: drain == HostDrain.None ? 2 : 1, closed: admissionClosed);
            f.MarkCounted();
        }
        f.RequireNothingAfterCounting();
        LaneS.Require(admissionClosed, "graphql-stop-closed",
            "The recipe-disabled host left admission open and the direct probe reached its handler.");
        return $"ApplicationStopping observed; direct probe={CapacityCode} before handler; held GraphQL field=200; " +
            "completions=success:1; histogram=success:1; active=0; drops=0";
    }

    /// <summary>The aborted GraphQL request leaves the web pipeline while the fixture still owns its dispatch.</summary>
    public static async Task<string> StopAwaitsGraphQLDispatchAfterAbortAsync(HostDrain drain)
    {
        var f = await LaneSFixture.StartAsync(new(Capacity: 2, HoldCleanup: false, SinkCapacity: 4, WithCallback: true,
            HostDrain: drain, EndRequestOnAbort: true));
        (int Completions, int Points, bool TimedOut) atReturn;
        await using (f)
        {
            var request = f.PostGraphQLAsync(("held", 4));
            Task? stopping = null;
            try
            {
                await f.WaitEnteredAsync(1);
                stopping = f.StopHostAsync();
                await WaitClosedAsync(f);
                f.AbortInFlight();
                var response = await request.WaitAsync(LaneS.Watchdog);
                await f.HostDrainStopEntered.Task.WaitAsync(LaneS.Watchdog);
                LaneS.Require(response.Status == -1 && f.RequestsFinished && f.OutlivingDispatch is { IsCompleted: false }
                    && f.BridgeCalls == 1 && f.HandlerEntries == 1
                    && f.Budget.GetSnapshot() is { IsAdmissionClosed: true, ActiveOperations: 1 }
                    && f.Sink.Accepted == 0 && f.Metrics.DispatchCount == 0, "graphql-post-web",
                    "Expected one held dispatch and no telemetry after the aborted GraphQL request and web server stopped.");
                if (drain == HostDrain.Awaited)
                    LaneS.Require(!stopping.IsCompleted && !f.HostDrainReturned.Task.IsCompleted, "graphql-stop-pending",
                        "The recipe and host must still be waiting for the admitted GraphQL dispatch.");
                else
                    LaneS.Require(await f.HostDrainReturned.Task.WaitAsync(LaneS.Watchdog) == (0, 0, false),
                        "graphql-skipped-wait", "The skip-wait control must return before either observation exists.");
            }
            finally
            {
                f.NonCooperativeRelease.TrySetResult();
                if (f.OutlivingDispatch is { } unit) await unit.WaitAsync(LaneS.Watchdog);
                if (stopping is not null) await stopping.WaitAsync(LaneS.Watchdog);
            }
            atReturn = await f.HostDrainReturned.Task.WaitAsync(LaneS.Watchdog);
            RequireSuccesses(f);
            f.MarkCounted();
        }
        f.RequireNothingAfterCounting();
        RequireDrainBeforeStop(atReturn);
        return "aborted GraphQL request, post-web active=1, atRecipeReturn=1 completion and 1 point, active=0, drops=0";
    }

    private static void RequireDrainBeforeStop((int Completions, int Points, bool TimedOut) atReturn) =>
        LaneS.Require(atReturn == (1, 1, false), "drain-before-stop",
            $"The recipe must return after one completion and one point, without timing out; got {atReturn}.");

    /// <summary>With no HTTP request in flight, host stop returns only after an admitted worker-style unit's
    /// completion and histogram point exist. The server does not wait for such work; only the recipe does.</summary>
    public static async Task<string> StopAwaitsAdmittedWorkerUnitAsync(HostDrain drain)
    {
        var f = await LaneSFixture.StartAsync(new(Capacity: 2, HoldCleanup: false, SinkCapacity: 4, WithCallback: true, HostDrain: drain));
        (int Completions, int Points, bool TimedOut) atReturn;
        await using (f)
        {
            var unit = f.DispatchDirectAsync(4).AsTask();
            await f.WaitEnteredAsync(1);
            var stopping = f.StopHostAsync();
            await WaitClosedAsync(f);
            // A recipe that skips the wait returns at once; give it time to do so before the release.
            await Task.WhenAny(f.HostDrainReturned.Task, Task.Delay(Barrier));
            if (drain == HostDrain.Awaited)
                LaneS.Require(!stopping.IsCompleted, "stop-order", "Host stop completed while an admitted worker unit was still held.");
            f.NonCooperativeRelease.TrySetResult();
            LaneS.Require((await unit.WaitAsync(LaneS.Watchdog)).IsSuccess, "stop-held", "The worker unit must succeed.");
            await stopping.WaitAsync(LaneS.Watchdog);
            atReturn = await f.HostDrainReturned.Task.WaitAsync(LaneS.Watchdog);
            RequireDrainBeforeStop(atReturn);
            RequireSuccesses(f);
            f.MarkCounted();
        }
        f.RequireNothingAfterCounting();
        return $"atRecipeReturn=completions:{atReturn.Completions},points:{atReturn.Points},timedOut:{atReturn.TimedOut}";
    }

    /// <summary>The shutdown timeout ends the recipe's wait without faulting host stop; the unit still completes once.</summary>
    public static async Task<string> ShutdownTimeoutEndsWaitAsync(TimeSpan shutdownTimeout, HostDrain drain)
    {
        var f = await LaneSFixture.StartAsync(new(Capacity: 2, HoldCleanup: false, SinkCapacity: 4, WithCallback: true,
            HostDrain: drain, ShutdownTimeout: shutdownTimeout));
        string note;
        await using (f)
        {
            var unit = f.DispatchDirectAsync(4).AsTask();
            await f.WaitEnteredAsync(1);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Exception? stopFault = null;
            try { await f.StopHostAsync().WaitAsync(StopBound); }
            catch (Exception error) { stopFault = error; }
            var stopSeconds = clock.Elapsed.TotalSeconds;
            LaneS.Require(stopFault is null, "timeout-stop",
                $"Host stop must return without fault within {StopBound.TotalSeconds:F0} s of a {shutdownTimeout.TotalSeconds:F0} s " +
                $"shutdown timeout; got {stopFault?.GetType().Name ?? "none"} after {stopSeconds:F1} s.");
            var atReturn = await f.HostDrainReturned.Task.WaitAsync(LaneS.Watchdog);
            LaneS.Require(atReturn == (0, 0, true), "timeout-wait",
                $"The recipe's wait must end at the shutdown timeout before the unit completes; got {atReturn}.");
            LaneS.Require(f.Budget.GetSnapshot() is { IsAdmissionClosed: true, ActiveOperations: 1 }, "timeout-budget",
                "Admission must stay closed with the unit still admitted after the timeout.");
            f.NonCooperativeRelease.TrySetResult();
            LaneS.Require((await unit.WaitAsync(LaneS.Watchdog)).IsSuccess, "timeout-completion", "The released unit must succeed.");
            await f.Budget.DrainAsync().WaitAsync(LaneS.Watchdog);
            RequireSuccesses(f);
            f.MarkCounted();
            note = $"stop returned in {stopSeconds:F1} s with a {shutdownTimeout.TotalSeconds:F0} s timeout; " +
                "atRecipeReturn=0/0 timedOut; after release: completions=success:1; histogram=success:1";
        }
        f.RequireNothingAfterCounting();
        return note;
    }

    private static async Task WaitClosedAsync(LaneSFixture f) =>
        LaneS.Require(await WaitUntilAsync(() => f.Budget.GetSnapshot().IsAdmissionClosed), "stop-closed",
            "Host stop never closed the budget's admission.");

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Barrier;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(10);
        }
        return true;
    }

    private static void RequireSuccesses(LaneSFixture f, int expected = 1, bool closed = true)
    {
        var records = f.Sink.Records();
        LaneS.Require(f.Sink.Accepted == expected && records.Count == expected && records.All(record => record.Outcome == "success")
            && f.Sink.Drops == 0 && f.Sink.Nulls == 0
            && f.Metrics.DispatchCount == expected && f.Metrics.DispatchOutcomes.All(outcome => outcome == "success")
            && f.Budget.GetSnapshot() is { ActiveOperations: 0 } snapshot && snapshot.IsAdmissionClosed == closed, "stop-counts",
            $"Expected {expected} successful completions and points with zero active operations and admission closed={closed}; got {f.Sink.Accepted} completions " +
            $"and {f.Metrics.DispatchCount} points.");
    }

    private static string Code(string body)
    {
        try { return JsonDocument.Parse(body).RootElement.GetProperty("code").GetString() ?? ""; }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) { return ""; }
    }
}
