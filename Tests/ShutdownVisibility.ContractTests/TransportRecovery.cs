using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Cehpalon.Engine.Composition;
using Cehpalon.Engine.Core;
using Cehpalon.Engine.Transports.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

/// <summary>Broken fixtures for the transport-backed recovery row.</summary>
sealed record TransportRecoveryOptions(bool LeakHostOnRollback = false);

/// <summary>
/// An entry-point module resource: a loopback HTTP host that serves the core module's budget and dispatcher. Disposing
/// it stops the host, so rollback and lease disposal stop the transport before the core module drains its budget.
/// </summary>
sealed class HttpEntryModule : IAsyncDisposable
{
    private static readonly OperationBinding<Request, Response> WorkBinding = new(LaneSFixture.WorkId, _ => null);
    private readonly WebApplication app;
    private readonly bool leak;

    private HttpEntryModule(WebApplication app, Uri address, bool leak)
    {
        this.app = app;
        Address = address;
        this.leak = leak;
    }

    public Uri Address { get; }

    public static async Task<HttpEntryModule> StartAsync(DispatchModule core, bool leak)
    {
        var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        host.Logging.ClearProviders();
        host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        host.Services.AddSingleton<ITransportOperationDispatcher>(new Bridge(core));
        var app = host.Build();
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "fixture")], "test-fixture"));
            await next(http);
        });
        app.MapPost("/work", (RequestDelegate)(http => OperationHttpAdapter.ExecuteAsync(http, WorkBinding)));
        using var startup = new CancellationTokenSource(LaneS.Watchdog);
        await app.StartAsync(startup.Token);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new HttpEntryModule(app, new Uri(address), leak);
    }

    /// <summary>Stop and dispose the host even when the broken fixture leaked it.</summary>
    public async ValueTask StopLeakedAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (leak) return; // Broken fixture: rollback leaves the transport serving.
        await app.StopAsync();
        await app.DisposeAsync();
    }

    public static async Task<(int Status, string Body)> PostAsync(Uri address, int id)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            { BaseAddress = address, Timeout = LaneS.Watchdog };
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(new { tenant = "A", id }), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/work", content);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException)
        {
            return (-1, ""); // Nothing listening: no response.
        }
    }

    private sealed class Bridge(DispatchModule core) : ITransportOperationDispatcher
    {
        public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
            string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken) =>
            core.DispatchAsync<TRequest, TResponse>(operationId, request, operationContext, cancellationToken);
    }
}

static class TransportRecovery
{
    private const string CapacityCode = OperationConcurrencyBudget.CapacityExceededCode;

    /// <summary>
    /// A three-module plan whose middle module hosts HTTP over the core module's budget faults on its last activation.
    /// Rollback must stop the transport and drain the budget; a fresh activation must serve HTTP again; every served
    /// request must leave exactly one completion and one histogram point, and work refused by a stopped host none.
    /// </summary>
    public static async Task<string> RecoveryOverHttpAsync(TransportRecoveryOptions options)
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
        LaneS.Require(compilation.IsSuccess, "transport-recovery", string.Join("; ", compilation.Diagnostics));
        var plan = compilation.Plan!;
        var order = plan.ActivationOrder;
        LaneS.Require(order.Count == 3 && order[0] == "core", "transport-recovery", "Activation order " + string.Join(",", order));

        var sink = new CompletionSink(4);
        using var metrics = new MetricProbe(null, throwFromHistograms: false);
        var cores = new List<DispatchModule>();
        var hosts = new List<HttpEntryModule>();
        var served = new List<string>();
        ModuleRegistration Registration(string id, bool fail) => new(id, async _ =>
        {
            if (fail) throw new InvalidOperationException("Fixed activation fault.");
            if (id == order[0])
            {
                var core = new DispatchModule(sink, callbackThrows: false);
                cores.Add(core);
                return core;
            }
            if (id != order[1]) return new NoResource();
            var host = await HttpEntryModule.StartAsync(cores[^1], options.LeakHostOnRollback && hosts.Count == 0);
            hosts.Add(host);
            served.Add(RequireServed(await HttpEntryModule.PostAsync(host.Address, 10 + hosts.Count), 10 + hosts.Count));
            return host;
        });

        try
        {
            try
            {
                await using var _ = await PlanActivator.ActivateAsync(plan, order.Select(id => Registration(id, id == order[^1])));
                throw new LaneSFailure("transport-recovery", "Activation must fault.");
            }
            catch (InvalidOperationException error) when (error.Message == "Fixed activation fault.") { }

            LaneS.Require(cores.Count == 1 && hosts.Count == 1, "transport-recovery", "Expected one core and one HTTP host.");
            LaneS.Require(cores[0].Budget.GetSnapshot() == new OperationConcurrencySnapshot(1, 0, true), "transport-recovery",
                "Rollback must drain and close the first core budget.");
            var afterRollback = await HttpEntryModule.PostAsync(hosts[0].Address, 30);
            var rolledBack = afterRollback.Status == -1 ? "no-response" : $"{afterRollback.Status},{Code(afterRollback.Body)}";
            LaneS.Require(rolledBack == "no-response", "transport-rollback",
                $"After rollback the first host must not answer; got {rolledBack}.");
            LaneS.Require(sink.Accepted == 1 && metrics.DispatchCount == 1, "transport-counts",
                $"After rollback: {sink.Accepted} completions and {metrics.DispatchCount} points; expected 1 and 1.");

            var lease = await PlanActivator.ActivateAsync(plan, order.Select(id => Registration(id, false)));
            LaneS.Require(hosts.Count == 2 && cores.Count == 2, "transport-recovery", "The fresh activation must start a new host.");
            served.Add(RequireServed(await HttpEntryModule.PostAsync(hosts[1].Address, 40), 40));
            await lease.DisposeAsync();
            var afterDisposal = await HttpEntryModule.PostAsync(hosts[1].Address, 50);
            LaneS.Require(afterDisposal.Status == -1, "transport-recovery",
                $"After lease disposal the fresh host must not answer; got {afterDisposal.Status}.");
            LaneS.Require(cores[1].Budget.GetSnapshot() == new OperationConcurrencySnapshot(1, 0, true), "transport-recovery",
                "Lease disposal must drain and close the fresh core budget.");

            LaneS.Require(await sink.WaitForAsync(3, LaneS.Watchdog), "transport-counts", $"{sink.Accepted} of 3 completions arrived.");
            var records = sink.Records();
            var points = string.Join(",", metrics.DispatchOutcomes.GroupBy(o => o).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => g.Key + ":" + g.Count()));
            LaneS.Require(sink.Accepted == 3 && sink.Drops == 0 && sink.Nulls == 0 && records.All(r => r.Outcome == "success")
                && points == "success:3", "transport-counts",
                $"Expected 3 success completions and points (one per served request); got {sink.Accepted} and {points}.");
            return $"served={string.Join(",", served)}; after rollback={rolledBack}; after disposal=no-response; " +
                $"completions=success:3; histogram={points}";
        }
        finally
        {
            if (options.LeakHostOnRollback && hosts.Count > 0)
                await hosts[0].StopLeakedAsync();
        }
    }

    private static string RequireServed((int Status, string Body) response, int id)
    {
        LaneS.Require(response.Status == 200
            && JsonSerializer.Deserialize<Response>(response.Body, JsonSerializerOptions.Web) == new Response("A", id, "ok"),
            "transport-served", $"Expected 200 with id {id}; got {response.Status} {response.Body}.");
        return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Code(string body)
    {
        try { return JsonDocument.Parse(body).RootElement.GetProperty("code").GetString() ?? ""; }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException) { return ""; }
    }
}
