using Cehpalon.Engine.Core;

static class GenericHostStop
{
    public static async Task<string> RunAsync(bool reverseRegistration)
    {
        var budget = new OperationConcurrencyBudget(2);
        var sink = new CompletionSink(2);
        using var metrics = new MetricProbe(null, false, () => budget.GetSnapshot().ActiveOperations);
        var handler = new HeldHandler();
        var registry = new OperationRegistryBuilder()
            .Register<Request, Response>(LaneSFixture.WorkId, () => handler).Build();
        var dispatcher = new OperationDispatcher(registry, completion => sink.Accept(
            OperationDispatchCompletionLogRecord.ProjectOrNull(completion, DateTimeOffset.UnixEpoch, includeCorrelation: true),
            budget.GetSnapshot().ActiveOperations));
        (int Logs, int Points) Observe() => (sink.Accepted, metrics.DispatchCount);
        var worker = new Worker(budget, dispatcher, Observe);
        var recipeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = new DrainOnHostStop(budget, stopEntered: () => recipeEntered.TrySetResult());
        // Empty settings prevent local appsettings/environment from affecting the fixture host.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.Configure<HostOptions>(options =>
        {
            options.ServicesStopConcurrently = false;
            options.ShutdownTimeout = LaneS.Watchdog + LaneS.Watchdog;
        });
        if (reverseRegistration)
        {
            builder.Services.AddSingleton<IHostedService>(drain);
            builder.Services.AddSingleton<IHostedService>(worker);
        }
        else
        {
            builder.Services.AddSingleton<IHostedService>(worker);
            builder.Services.AddSingleton<IHostedService>(drain);
        }

        using (var host = builder.Build())
        {
            Task? stopping = null;
            try
            {
                await host.StartAsync().WaitAsync(LaneS.Watchdog);
                await handler.Entered.Task.WaitAsync(LaneS.Watchdog);
                stopping = host.StopAsync();
                await recipeEntered.Task.WaitAsync(LaneS.Watchdog);
                LaneS.Require(!stopping.IsCompleted && worker.Unit is { IsCompleted: false }
                    && budget.GetSnapshot() is { IsAdmissionClosed: true, ActiveOperations: 1 }
                    && Observe() == (0, 0), "generic-host-held", "Expected one admitted Worker unit held without observations.");
                var late = await worker.DispatchAsync(20).WaitAsync(LaneS.Watchdog);
                LaneS.Require(!late.IsSuccess && late.Error?.Code == OperationConcurrencyBudget.CapacityExceededCode
                    && handler.Calls == 1 && Observe() == (0, 0), "generic-host-admission",
                    "A second Worker dispatch must be rejected before the handler without observations.");
            }
            finally
            {
                handler.Release.TrySetResult();
                try
                {
                    if (stopping is not null) await stopping.WaitAsync(LaneS.Watchdog);
                    else await host.StopAsync().WaitAsync(LaneS.Watchdog);
                }
                finally { if (worker.Unit is { } unit) await unit.WaitAsync(LaneS.Watchdog); }
            }
            LaneS.Require(worker.Unit is { IsCompletedSuccessfully: true } finished && finished.Result.IsSuccess && budget.GetSnapshot().ActiveOperations == 0,
                "generic-host-completion", "The held dispatch must finish successfully and release its admission.");
        }

        LaneS.Require(Observe() == (1, 1) && sink.Drops == 0 && sink.Nulls == 0
            && sink.Records().Count == 1 && sink.ActiveAtAccept().SequenceEqual([1])
            && metrics.DispatchOutcomes.SequenceEqual(["success"]) && metrics.ActiveAtPoint.SequenceEqual([1]),
            "generic-host-counts", "Expected exactly one completion and one success point while the admission was active.");
        if (reverseRegistration)
            LaneS.Require(worker.AtStop == (0, 0), "generic-host-negative-control-setup",
                $"The reversed fixture must actually enter Worker StopAsync before observations; got {worker.AtStop}.");
        LaneS.Require(worker.AtStop is { Logs: 1, Points: 1 }, "generic-host-worker-stop-order",
            $"Worker StopAsync must see both observations after the drain recipe; got {worker.AtStop}.");
        return "Generic Host sequential stop: closed admission before probe; Worker StopAsync saw 1 completion and 1 point; active=0; drops=0";
    }

    private sealed class Worker(OperationConcurrencyBudget budget, OperationDispatcher dispatcher,
        Func<(int Logs, int Points)> observe) : IHostedService
    {
        public Task<OperationResult<Response>>? Unit { get; private set; }
        public (int Logs, int Points)? AtStop { get; private set; }
        public Task<OperationResult<Response>> DispatchAsync(int id) =>
            budget.DispatchAsync<Request, Response>(dispatcher, LaneSFixture.WorkId, new("A", id),
                new OperationContext("lane-s-generic-worker")).AsTask();

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Unit = DispatchAsync(4);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            AtStop = observe();
            return Task.CompletedTask;
        }
    }

    private sealed class HeldHandler : IOperationHandler<Request, Response>
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            if (request.Id == 4)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
            return OperationResult<Response>.Success(new(request.Tenant, request.Id, "ok"));
        }
    }
}
