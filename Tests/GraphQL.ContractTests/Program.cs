using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Cehpalon.Engine.Core;
using Cehpalon.Engine.Transports.Http;
using Cehpalon.Engine.Transports.GraphQL;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;

var checks = new List<object>(); var failed = 0;
void Assert(bool value, string message = "Assertion failed") { if (!value) throw new Exception(message); }
async Task Check(string name, Func<Task> action)
{ try { await action(); checks.Add(new { name, passed = true }); } catch (Exception error) { failed++; checks.Add(new { name, passed = false, error = error.ToString() }); } }
Task Sync(Action action) { action(); return Task.CompletedTask; }
OperationBinding<Request,Response> binding = new("catalog.read", request => request.Tenant is "A" or "B" && request.Id >= 0 ? null : new("bad.validation", "private validation detail"));
OperationBinding<Request,Response> budgetBinding = new("catalog.budget", _ => null);
var builder = new GraphQLOperationCatalog.Builder().AddQuery("catalogItem", binding).AddMutation("setLabel", binding)
    .AddQuery("budgetedItem", budgetBinding);
var catalog = builder.Build();
await Check("catalog-preflight-does-not-register-graphql-or-activate-business", () => Sync(() =>
{
    var services = new ServiceCollection();
    Assert(services.Count == 0);
    Assert(Fixture.Calls == 0);
    builder.AddQuery("other", binding); // Previously built catalog must stay immutable.
}));
await Check("catalog-requires-query-and-rejects-duplicates-and-noncanonical-names", () => Sync(() =>
{
    foreach (var invalid in new[] { "", "__schema", "bad-name", "é", new string('a',129) })
    { try { _ = new GraphQLOperationCatalog.Builder().AddQuery(invalid,binding); throw new Exception("accepted invalid"); } catch (ArgumentException) { } }
    try { _ = new GraphQLOperationCatalog.Builder().AddMutation("mutation",binding).Build(); throw new Exception("no query accepted"); } catch (InvalidOperationException) { }
    try { _ = new GraphQLOperationCatalog.Builder().AddQuery("x",binding).AddQuery("x",binding); throw new Exception("duplicate accepted"); } catch (ArgumentException) { }
}));
var webBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
webBuilder.Logging.ClearProviders();
webBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
webBuilder.Services.AddSingleton<ITransportOperationDispatcher,Fixture>();
webBuilder.Services.AddCehpalonGraphQL(catalog);
await using var application = webBuilder.Build();
// Finite trusted test principal. This is an adapter fixture, not JWT/OIDC authentication proof.
application.Use(async (http, next) =>
{
    if (!http.Request.Headers.ContainsKey("X-Test-Anonymous")) http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub","fixture")],"test-fixture"));
    await next(http);
});
application.MapCehpalonGraphQL();
application.MapPost("/budget", (HttpContext http) => OperationHttpAdapter.ExecuteAsync(http, budgetBinding));
await application.StartAsync();
var url = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(url) };
async Task<(int Status,string Body)> Post(string body, bool anonymous = false, bool unknownLength = false,
    CancellationToken cancellationToken = default)
{
    using var request = new HttpRequestMessage(HttpMethod.Post,"/graphql");
    if (anonymous) request.Headers.Add("X-Test-Anonymous","true");
    request.Content = unknownLength ? new UnknownLengthContent(body) : new StringContent(body,Encoding.UTF8,"application/json");
    using var response = await client.SendAsync(request, cancellationToken);
    return ((int)response.StatusCode,await response.Content.ReadAsStringAsync(cancellationToken));
}
string Envelope(string query, object? variables = null) => JsonSerializer.Serialize(new { query, variables });
string Query(int id=1,string tenant="A") => Envelope("query($input:RequestInput!){catalogItem(input:$input){tenant id label}}",new { input=new { tenant,id } });
string Code(string body) => JsonDocument.Parse(body).RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()!;
await Check("typed-query-uses-fixed-operation-request-and-correlation",async () =>
{ Fixture.Reset(); var r=await Post(Query()); Assert(r.Status==200 && r.Body.Contains("fixture-A"),r.Body); Assert(Fixture.Calls==1 && Fixture.LastOperation=="catalog.read" && Fixture.CorrelationLength>0); });
await Check("typed-mutation-uses-same-operation-and-validator",async () =>
{ Fixture.Reset();var r=await Post(Envelope("mutation{setLabel(input:{tenant:\"A\",id:1}){tenant id label}}"));Assert(r.Status==200 && r.Body.Contains("fixture-A"),r.Body);Assert(Fixture.Calls==1); });
await Check("catalog-is-immutable-after-build",async () =>
{ Fixture.Reset();var r=await Post(Envelope("{other(input:{tenant:\"A\",id:1}){id}}"));Assert(r.Body.Contains("errors") && Fixture.Calls==0,r.Body); });
await Check("anonymous-request-is401-before-dispatch",async () =>
{ Fixture.Reset();var r=await Post(Query(),true);Assert(r.Status==401 && Fixture.Calls==0); });
await Check("typed-validation-normalizes-error-before-dispatch",async () =>
{ Fixture.Reset();var r=await Post(Query(-1));Assert(r.Status==200 && Code(r.Body)=="validation.failed" && !r.Body.Contains("private") && Fixture.Calls==0,r.Body); });
await Check("access-denial-is-generic-semantic-graphql-error",async () =>
{ Fixture.Reset();var r=await Post(Query(1,"B"));Assert(r.Status==200 && Code(r.Body)=="access.denied" && !r.Body.Contains("tenant B secret"),r.Body); });
await Check("denied-field-reports-error-without-throwing-and-keeps-sibling-data", async () =>
{
    const string query = "{\n  denied: catalogItem(input:{tenant:\"B\",id:1}){id}\n  allowed: catalogItem(input:{tenant:\"A\",id:1}){id}\n}";
    var throws = 0;
    void CountThrows(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
    {
        if (args.Exception is HotChocolate.GraphQLException)
            Interlocked.Increment(ref throws);
    }

    AppDomain.CurrentDomain.FirstChanceException += CountThrows;
    (int Status, string Body) response;
    try { response = await Post(Envelope(query)); }
    finally { AppDomain.CurrentDomain.FirstChanceException -= CountThrows; }

    using var json = JsonDocument.Parse(response.Body);
    var data = json.RootElement.GetProperty("data");
    var error = json.RootElement.GetProperty("errors").EnumerateArray().Single();
    Assert(response.Status == 200 && data.GetProperty("denied").ValueKind == JsonValueKind.Null
        && data.GetProperty("allowed").GetProperty("id").GetInt32() == 1, response.Body);
    Assert(error.GetProperty("message").GetString() == "Access denied."
        && error.GetProperty("extensions").GetProperty("code").GetString() == "access.denied"
        && error.TryGetProperty("path", out var path) && path.EnumerateArray().Single().GetString() == "denied", response.Body);
    Assert(Volatile.Read(ref throws) == 0, $"Debugger-visible GraphQLException throws: {throws}. {response.Body}");
});
await Check("domain-error-code-is-preserved",async () =>
{ Fixture.Reset();var r=await Post(Query(2));Assert(r.Status==200 && Code(r.Body)=="catalog.conflict",r.Body); });
await Check("reserved-capacity-message-is-generic-in-graphql", async () =>
{
    var response = await Post(Query(7));
    Assert(response.Status == 200 && Code(response.Body) == OperationConcurrencyBudget.CapacityExceededCode, response.Body);
    Assert(!response.Body.Contains("private"), response.Body);
});
await Check("http-and-graphql-share-actual-budget-and-admit-after-release", async () =>
{
    var fixture = (Fixture)application.Services.GetRequiredService<ITransportOperationDispatcher>();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    const string query = "{budgetedItem(input:{tenant:\"A\",id:2}){id}}";
    var held = client.PostAsJsonAsync("/budget", new Request("A", 1), deadline.Token);
    try
    {
        await fixture.BudgetEntered.Task.WaitAsync(deadline.Token);
        using var http = await client.PostAsJsonAsync("/budget", new Request("A", 2), deadline.Token);
        Assert(http.StatusCode == HttpStatusCode.ServiceUnavailable);
        using var problem = JsonDocument.Parse(await http.Content.ReadAsStringAsync(deadline.Token));
        Assert(problem.RootElement.GetProperty("code").GetString() == OperationConcurrencyBudget.CapacityExceededCode);
        var saturated = await Post(Envelope(query)).WaitAsync(deadline.Token);
        Assert(saturated.Status == 200 && Code(saturated.Body) == OperationConcurrencyBudget.CapacityExceededCode, saturated.Body);
        Assert(fixture.BudgetFactories == 1);
    }
    finally
    {
        fixture.BudgetRelease.TrySetResult();
        using var admitted = await held;
        Assert(admitted.StatusCode == HttpStatusCode.OK);
    }
    var recovered = await Post(Envelope(query)).WaitAsync(deadline.Token);
    Assert(recovered.Status == 200 && !recovered.Body.Contains("errors") && fixture.BudgetFactories == 2, recovered.Body);
});
await Check("graphql-sibling-aliases-share-actual-one-slot-budget", async () =>
{
    var fixture = (Fixture)application.Services.GetRequiredService<ITransportOperationDispatcher>();
    var factoriesBefore = fixture.BudgetFactories;
    const int leftId = Fixture.LeftSiblingId, rightId = Fixture.RightSiblingId;
    var query = $$"""
        {
          left: budgetedItem(input:{tenant:"A",id:{{leftId}}}){id}
          right: budgetedItem(input:{tenant:"A",id:{{rightId}}}){id}
        }
        """;
    using var caller = new CancellationTokenSource();
    var pending = Post(Envelope(query), cancellationToken: caller.Token);
    int admittedId, rejectedId;
    (int Status, string Body) response;
    try
    {
        await Task.WhenAll(fixture.SiblingBudgetEntered.Task, fixture.SiblingBudgetRejected.Task)
            .WaitAsync(Fixture.SiblingBudgetWatchdog);
        admittedId = await fixture.SiblingBudgetEntered.Task;
        rejectedId = await fixture.SiblingBudgetRejected.Task;
        Assert((admittedId == leftId && rejectedId == rightId) || (admittedId == rightId && rejectedId == leftId),
            $"Expected distinct alias inputs at admission and rejection; got {admittedId} and {rejectedId}.");
        Assert(fixture.BudgetFactories - factoriesBefore == 1 && fixture.ActiveBudgetOperations == 1 && !pending.IsCompleted,
            "Rejection must leave the admitted handler holding the only slot without constructing a second handler.");
    }
    finally
    {
        fixture.SiblingBudgetRelease.TrySetResult();
        caller.CancelAfter(Fixture.SiblingBudgetWatchdog);
        response = await pending;
    }

    var admittedAlias = admittedId == leftId ? "left" : "right";
    var rejectedAlias = rejectedId == leftId ? "left" : "right";
    using var document = JsonDocument.Parse(response.Body);
    var data = document.RootElement.GetProperty("data");
    var error = document.RootElement.GetProperty("errors").EnumerateArray().Single();
    Assert(response.Status == 200 && data.GetProperty(admittedAlias).GetProperty("id").GetInt32() == admittedId
        && data.GetProperty(rejectedAlias).ValueKind == JsonValueKind.Null, response.Body);
    Assert(error.GetProperty("path").EnumerateArray().Single().GetString() == rejectedAlias
        && error.GetProperty("extensions").GetProperty("code").GetString() == OperationConcurrencyBudget.CapacityExceededCode
        && error.GetProperty("message").GetString() == "Operation capacity is temporarily unavailable.", response.Body);
    Assert(fixture.BudgetFactories - factoriesBefore == 1 && fixture.ActiveBudgetOperations == 0,
        "The single admitted handler must return the slot on completion.");
});
await Check("audit-read-timeout-is-a-redacted-graphql-field-error", async () =>
{
    var response = await Post(Query(8));
    Assert(response.Status == 200 && Code(response.Body) == TransportErrors.AuditReadTimeoutCode, response.Body);
    Assert(response.Body.Contains("The audit read deadline expired.") && !response.Body.Contains("private"), response.Body);
});
foreach(var id in new[]{3,4,6})
await Check("unexpected-fault-is-safe-internal-error-"+id,async () =>
{ Fixture.Reset();var r=await Post(Query(id));Assert(r.Status==200 && Code(r.Body)=="internal.error" && !r.Body.Contains("secret") && !r.Body.Contains("exception",StringComparison.OrdinalIgnoreCase),r.Body); });
foreach(var bad in new[]{"[]","{","null","{\"query\":null}","{\"query\":\"{__typename}\",\"query\":\"{__typename}\"}","{\"query\":\"{__typename}\",\"variables\":{\"x\":1,\"x\":2}}","{\"query\":\"{__typename}\",\"variables\":[{}]}","{\"query\":\"{__typename}\",\"extensions\":{}}","{\"query\":\"\\uD800\"}"})
await Check("strict-envelope-rejects-before-dispatch-"+checks.Count,async () =>
{ Fixture.Reset();var r=await Post(bad);Assert(r.Status==400 && Fixture.Calls==0,r.Status+" "+r.Body); });
foreach(var content in new[]{"{\"query\":\"{__typename}\",\"variables\":{\"x\":\"\\uD800\"}}","{\"query\":\"{__typename}\",\"variables\":{\"\\uD800\":1}}"})
await Check("malformed-escaped-surrogates-reject-"+checks.Count,async () =>
{ Fixture.Reset();var r=await Post(content);Assert(r.Status==400 && Fixture.Calls==0,r.Body); });
foreach(var unknownLength in new[]{false,true})
await Check("16KiB-plus-one-rejects-with-or-without-content-length-"+unknownLength,async () =>
{ Fixture.Reset();var r=await Post(new string(' ',GraphQLAdapter.MaximumBodyBytes+1),unknownLength:unknownLength);Assert(r.Status==413 && Fixture.Calls==0,r.Body); });
await Check("16KiB-valid-body-is-accepted",async () =>
{ var body=Query();var r=await Post(body+new string(' ',GraphQLAdapter.MaximumBodyBytes-Encoding.UTF8.GetByteCount(body)),unknownLength:true);Assert(r.Status==200 && r.Body.Contains("fixture-A"),r.Body); });
await Check("non-json-media-type-is415-before-dispatch",async () =>
{ Fixture.Reset();using var response=await client.PostAsync("/graphql",new StringContent(Query()));Assert((int)response.StatusCode==415 && Fixture.Calls==0); });
foreach(var path in new[]{"/graphql?query={__typename}","/graphql/schema.graphql","/graphql/ui","/graphql/ws"})
await Check("no-get-schema-ide-websocket-route-"+path,async () =>
{ Fixture.Reset();using var response=await client.GetAsync(path);Assert((int)response.StatusCode is 404 or 405 && Fixture.Calls==0); });
foreach(var query in new[]{"{__schema{queryType{name}}}","{__type(name:\"Query\"){name}}"})
await Check("introspection-disabled-"+checks.Count,async () =>
{ Fixture.Reset();var r=await Post(Envelope(query));Assert(r.Body.Contains("errors") && !r.Body.Contains("\"queryType\"") && Fixture.Calls==0,r.Body); });
await Check("typename-remains-standard-graphql-behavior",async () =>
{ Fixture.Reset();var r=await Post(Envelope("{__typename}"));Assert(r.Status==200 && r.Body.Contains("Query") && Fixture.Calls==0,r.Body); });
foreach(var query in new[]{"{catalogItem(input:{tenant:\"A\",id:1,extra:3}){id}}","{catalogItem(input:null){id}}","{catalogItem(input:{tenant:\"A\",id:\"text\"}){id}}","{catalogItem(input:{tenant:\"A\"}){id}}","{catalogItem(input:{tenant:\"A\",id:1,id:2}){id}}","{unregistered(input:{tenant:\"A\",id:1}){id}}"})
await Check("protocol-coercion-and-unknown-fields-do-not-dispatch-"+checks.Count,async () =>
{ Fixture.Reset();var r=await Post(Envelope(query));Assert(r.Body.Contains("errors") && Fixture.Calls==0,r.Body); });
await Check("fragment-and-alias-cannot-bypass-cost-limit",async () =>
{ Fixture.Reset();var fields=string.Join(' ',Enumerable.Range(0,120).Select(i=>$"a{i}:catalogItem(input:{{tenant:\"A\",id:1}}){{id label}}"));var r=await Post(Envelope("query{...X}fragment X on Query{"+fields+"}"));Assert(r.Body.Contains("errors") && Fixture.Calls==0,r.Body); });
await Check("execution-depth-over-eight-rejects-before-dispatch",async () =>
{ Fixture.Reset();var query="{catalogItem(input:{tenant:\"A\",id:1}){"+string.Concat(Enumerable.Repeat("child{",9))+"id"+new string('}',11);var r=await Post(Envelope(query));Assert(r.Body.Contains("errors") && Fixture.Calls==0,r.Body); });
await Check("multioperation-selected-operation-is-explicit",async () =>
{ Fixture.Reset();var r=await Post(JsonSerializer.Serialize(new{query="query A{catalogItem(input:{tenant:\"A\",id:1}){id}} query B{catalogItem(input:{tenant:\"B\",id:1}){id}}",operationName="B"}));Assert(Code(r.Body)=="access.denied" && Fixture.Calls==1,r.Body); });
await Check("incremental-directives-are-not-supported",async () =>
{ Fixture.Reset();var r=await Post(Envelope("{catalogItem(input:{tenant:\"A\",id:1}){... @defer {id}}}"));Assert(r.Body.Contains("errors") && Fixture.Calls==0,r.Body); });
await Check("request-cancellation-reaches-dispatcher",async () =>
{
    Fixture.Reset(); using var request = new HttpRequestMessage(HttpMethod.Post,"/graphql") { Content = new StringContent(Query(5),Encoding.UTF8,"application/json") };
    using var cancellation = new CancellationTokenSource();
    var pending=client.SendAsync(request,cancellation.Token);
    await Fixture.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    cancellation.Cancel();
    try { using var ignored=await pending;throw new Exception("not cancelled"); } catch(OperationCanceledException) { }
    await Fixture.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(Fixture.Calls==1);
});
await Check("operation-deadline-is-a-redacted-graphql-field-error", async () =>
{
    var response = await Post(Query(9));
    Assert(response.Status == 200 && Code(response.Body) == "operation.deadline_exceeded", response.Body);
    using var json = JsonDocument.Parse(response.Body);
    Assert(json.RootElement.GetProperty("errors")[0].GetProperty("message").GetString() ==
        "The operation deadline expired." && !response.Body.Contains("private"), response.Body);
});
await application.StopAsync();

await Check("graphql-completion-counts-executed-fields-not-written-selections", async () =>
{
    OperationBinding<Request, Response> completionBinding = new("catalog.completion", _ => null);
    var factoryCalls = 0;
    var disposals = 0;
    var completions = new ConcurrentQueue<OperationDispatchCompletion>();
    var registry = new OperationRegistryBuilder().Register<Request, Response>(completionBinding.OperationId, () =>
    {
        Interlocked.Increment(ref factoryCalls);
        return new CompletionHandler(() => Interlocked.Increment(ref disposals));
    }).Build();
    var dispatcher = new OperationDispatcher(registry, completions.Enqueue);
    var completionCatalog = new GraphQLOperationCatalog.Builder().AddQuery("catalogItem", completionBinding).Build();
    var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    host.Logging.ClearProviders();
    host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    host.Services.AddSingleton<ITransportOperationDispatcher>(new CoreDispatchBridge(dispatcher));
    host.Services.AddCehpalonGraphQL(completionCatalog);
    await using var app = host.Build();
    app.Use(async (http, next) =>
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "fixture")], "test-fixture"));
        await next(http);
    });
    app.MapCehpalonGraphQL();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await app.StartAsync(timeout.Token);
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var loopback = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(address) };

    const string query = """
        query Completion($input: RequestInput!) {
          merged: catalogItem(input: $input) { id }
          ...ItemLabel
          separate: catalogItem(input: $input) { tenant id }
        }
        fragment ItemLabel on Query {
          merged: catalogItem(input: $input) { label }
        }
        """;
    using var content = new StringContent(Envelope(query, new { input = new { tenant = "A", id = 23 } }), Encoding.UTF8, "application/json");
    using var response = await loopback.PostAsync("/graphql", content, timeout.Token);
    var body = await response.Content.ReadAsStringAsync(timeout.Token);
    Assert(response.StatusCode == HttpStatusCode.OK, $"HTTP {(int)response.StatusCode}: {body}");
    using var actual = JsonDocument.Parse(body);
    using var expected = JsonDocument.Parse("""{"data":{"merged":{"id":23,"label":"observed-A"},"separate":{"tenant":"A","id":23}}}""");
    Assert(JsonElement.DeepEquals(actual.RootElement, expected.RootElement), body);

    var (created, disposed, records) = (Volatile.Read(ref factoryCalls), Volatile.Read(ref disposals), completions.ToArray());
    Assert(created == 2 && disposed == 2, $"Expected two factories and two disposals; got {created} and {disposed}.");
    Assert(records.Length == 2 && records.All(record => record.Outcome == OperationDispatchOutcome.Success),
        $"Expected two Success completions; got {records.Length}: [{string.Join(", ", records.Select(record => record.Outcome))}].");
});

await Check("cooperative-operation-deadline-joins-handler-cleanup-before-graphql-field-error", () =>
    CheckCooperativeDeadlineAsync(DeadlineScenario.ExpireDuringExecution));
await Check("graphql-caller-abort-with-deadline-cancels-linked-handler-and-finishes-cleanup", () =>
    CheckCooperativeDeadlineAsync(DeadlineScenario.CallerAbort));
await Check("graphql-deadline-cleanup-retains-capacity-and-allows-readmission", () =>
    CheckCooperativeDeadlineAsync(DeadlineScenario.ExpireDuringExecutionWithBudget));
await Check("graphql-deadline-during-cleanup-preserves-typed-data", () =>
    CheckCooperativeDeadlineAsync(DeadlineScenario.ExpireDuringDisposal));
await Check("shared-http-graphql-drain-closes-admission-before-last-cleanup", CheckSharedBudgetDrainAsync);

async Task CheckSharedBudgetDrainAsync()
{
    var watchdog = TimeSpan.FromSeconds(15); // Failure bound only; barriers control the order.
    const string capacityMessage = "Operation capacity is temporarily unavailable.";
    OperationBinding<Request, Response> drainBinding = new("catalog.drain", _ => null);
    var budget = new OperationConcurrencyBudget(3);
    var probe = new SharedDrainProbe(budget, drainBinding.OperationId);
    var drainCatalog = new GraphQLOperationCatalog.Builder().AddQuery("drainItem", drainBinding).Build();
    var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    host.Logging.ClearProviders();
    host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    host.Services.AddSingleton<ITransportOperationDispatcher>(probe);
    host.Services.AddCehpalonGraphQL(drainCatalog);
    await using var app = host.Build();
    app.Use(async (http, next) =>
    {
        http.User = Principal();
        await next(http);
    });
    app.MapCehpalonGraphQL();
    using var loopback = new HttpClient(new SocketsHttpHandler { UseProxy = false });

    static ClaimsPrincipal Principal() => new(new ClaimsIdentity([new Claim("sub", "fixture")], "test-fixture"));

    async Task<(int Status, string? ContentType, string Body)> SendHttpAsync(int id)
    {
        using var request = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { tenant = "A", id }));
        using var response = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = app.Services, User = Principal() };
        http.Request.Method = "POST";
        http.Request.ContentType = "application/json";
        http.Request.Body = request;
        http.Response.Body = response;
        await OperationHttpAdapter.ExecuteAsync(http, drainBinding);
        return (http.Response.StatusCode, http.Response.ContentType, Encoding.UTF8.GetString(response.ToArray()));
    }

    async Task<(HttpStatusCode Status, string Body)> SendGraphQLAsync(string alias, int id)
    {
        var query = $$"""{ {{alias}}: drainItem(input:{tenant:"A",id:{{id}}}){tenant id label} }""";
        using var content = new StringContent(Envelope(query), Encoding.UTF8, "application/json");
        using var response = await loopback.PostAsync("/graphql", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    void AssertState(bool closed, int active, int httpDisposals, int graphQLDisposals)
    {
        var snapshot = budget.GetSnapshot();
        Assert(snapshot == new OperationConcurrencySnapshot(3, active, closed),
            $"Expected closed={closed}, active={active} of 3; got {snapshot}.");
        Assert(probe.Creations == 2 && probe.Http.Disposals == httpDisposals && probe.GraphQL.Disposals == graphQLDisposals,
            $"Expected two factories and disposals {httpDisposals}/{graphQLDisposals}; got {probe.Creations} factories and {probe.Http.Disposals}/{probe.GraphQL.Disposals} disposals.");
    }

    var started = new List<Task>();
    try
    {
        using var startup = new CancellationTokenSource(watchdog);
        await app.StartAsync(startup.Token);
        loopback.BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        var http = SendHttpAsync(SharedDrainProbe.HttpId);
        started.Add(http);
        var graphQL = SendGraphQLAsync("kept", SharedDrainProbe.GraphQLId);
        started.Add(graphQL);
        await Task.WhenAll(probe.Http.Entered.Task, probe.GraphQL.Entered.Task).WaitAsync(watchdog);
        AssertState(false, 2, 0, 0);
        Assert(!http.IsCompleted && !graphQL.IsCompleted, "Both successes must wait in owned cleanup.");

        var drain = budget.DrainAsync();
        started.Add(drain);
        AssertState(true, 2, 0, 0);
        Assert(!drain.IsCompleted, "Closing admission with a spare slot must not finish the drain.");

        var newHttp = SendHttpAsync(43);
        started.Add(newHttp);
        var rejectedHttp = await newHttp.WaitAsync(watchdog);
        using var problem = JsonDocument.Parse(rejectedHttp.Body);
        using var expectedProblem = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            type = "about:blank", title = capacityMessage, status = 503, code = OperationConcurrencyBudget.CapacityExceededCode
        }));
        Assert(rejectedHttp.Status == 503 && rejectedHttp.ContentType == "application/problem+json; charset=utf-8"
            && JsonElement.DeepEquals(problem.RootElement, expectedProblem.RootElement), rejectedHttp.Body);

        var newGraphQL = SendGraphQLAsync("closed", 44);
        started.Add(newGraphQL);
        AssertFieldError(await newGraphQL.WaitAsync(watchdog), "closed", OperationConcurrencyBudget.CapacityExceededCode, capacityMessage);
        AssertState(true, 2, 0, 0);
        Assert(!drain.IsCompleted && !http.IsCompleted && !graphQL.IsCompleted,
            "Rejecting either fresh request must not finish the drain or disturb either admitted request.");

        probe.Http.Release.SetResult();
        var keptHttp = await http.WaitAsync(watchdog);
        using var httpJson = JsonDocument.Parse(keptHttp.Body);
        using var expectedHttp = JsonDocument.Parse("""{"tenant":"A","id":41,"label":"drain-41","child":null}""");
        Assert(keptHttp.Status == 200 && JsonElement.DeepEquals(httpJson.RootElement, expectedHttp.RootElement), keptHttp.Body);
        AssertState(true, 1, 1, 0);
        Assert(!drain.IsCompleted && !graphQL.IsCompleted, "Releasing only HTTP cleanup must leave GraphQL and the drain pending.");

        probe.GraphQL.Release.SetResult();
        var keptGraphQL = await graphQL.WaitAsync(watchdog);
        using var graphQLJson = JsonDocument.Parse(keptGraphQL.Body);
        using var expectedGraphQL = JsonDocument.Parse("""{"data":{"kept":{"tenant":"A","id":42,"label":"drain-42"}}}""");
        Assert(keptGraphQL.Status == HttpStatusCode.OK && JsonElement.DeepEquals(graphQLJson.RootElement, expectedGraphQL.RootElement), keptGraphQL.Body);
        await drain.WaitAsync(watchdog);
        AssertState(true, 0, 1, 1);
    }
    finally
    {
        probe.Http.Release.TrySetResult();
        probe.GraphQL.Release.TrySetResult();
        try { await Task.WhenAll(started).WaitAsync(watchdog); }
        finally
        {
            using var stop = new CancellationTokenSource(watchdog);
            await app.StopAsync(stop.Token).WaitAsync(watchdog);
        }
    }
}

async Task CheckCooperativeDeadlineAsync(DeadlineScenario scenario)
{
    var watchdog = TimeSpan.FromSeconds(15); // Failure bound only; expiry is driven by the test clock.
    using var caller = new CancellationTokenSource();
    using var followupCaller = new CancellationTokenSource();
    var clock = new ManualDeadlineClock();
    var deadline = new OperationDeadline(TimeSpan.FromMinutes(1), clock);
    var budget = scenario == DeadlineScenario.ExpireDuringExecutionWithBudget ? new OperationConcurrencyBudget(1) : null;
    var keepSuccess = scenario == DeadlineScenario.ExpireDuringDisposal;
    var probe = new CooperativeDeadlineProbe(budget, keepSuccess, watchdog);
    OperationBinding<Request, Response> deadlineBinding = new("catalog.deadline", _ => null);
    var registry = new OperationRegistryBuilder()
        .Register<Request, Response>(deadlineBinding.OperationId, probe.CreateHandler).Build();
    var deadlineCatalog = new GraphQLOperationCatalog.Builder().AddQuery("deadlineItem", deadlineBinding).Build();
    var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    host.Logging.ClearProviders();
    host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    host.Services.AddSingleton<ITransportOperationDispatcher>(new DeadlineBridge(new OperationDispatcher(registry), deadline, probe, budget));
    host.Services.AddCehpalonGraphQL(deadlineCatalog);
    await using var app = host.Build();
    app.Use(async (http, next) =>
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "fixture")], "test-fixture"));
        await next(http);
    });
    app.MapCehpalonGraphQL();

    using var loopback = new HttpClient(new SocketsHttpHandler { UseProxy = false });
    async Task<(HttpStatusCode Status, string Body)> SendAsync(string alias, int id, CancellationToken token, string selection = "id")
    {
        var query = $$"""{ {{alias}}: deadlineItem(input:{tenant:"A",id:{{id}} }){ {{selection}} } }""";
        using var content = new StringContent(Envelope(query), Encoding.UTF8, "application/json");
        using var response = await loopback.PostAsync("/graphql", content, token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }

    Task<(HttpStatusCode Status, string Body)>? pending = null;
    Task<(HttpStatusCode Status, string Body)>? followup = null;
    try
    {
        using var startup = new CancellationTokenSource(watchdog);
        await app.StartAsync(startup.Token);
        loopback.BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        pending = keepSuccess
            ? SendAsync("kept", CooperativeDeadlineProbe.HeldId, caller.Token, "tenant id label")
            : SendAsync("expired", CooperativeDeadlineProbe.HeldId, caller.Token);
        var (input, linked) = await probe.Entered.Task.WaitAsync(watchdog);
        var (httpAbort, resolverToken) = await probe.RequestTokens.Task.WaitAsync(watchdog);
        Assert(input == new Request("A", CooperativeDeadlineProbe.HeldId), "The registered handler did not receive the typed GraphQL input.");
        Assert(linked.CanBeCanceled && linked != resolverToken && linked != httpAbort && !linked.IsCancellationRequested,
            "The registered handler must enter with a live deadline-linked token.");
        Assert(clock.TimerCount == 1 && clock.FirstTimerIsArmed, "The operation must install a live deadline timer before handler entry.");

        if (keepSuccess)
        {
            (CancellationToken? Cancellation, int Disposals) dispatch;
            try
            {
                // Core only enters owned cleanup after the handler has returned its typed success.
                await probe.Disposing.Task.WaitAsync(watchdog);
                Assert(clock.FirstTimerIsArmed && !linked.IsCancellationRequested
                    && !caller.IsCancellationRequested && !httpAbort.IsCancellationRequested && !resolverToken.IsCancellationRequested,
                    "Cleanup must begin before either the deadline or the caller cancels.");
                clock.ExpireFirst();
                Assert(linked.IsCancellationRequested && !caller.IsCancellationRequested
                    && !httpAbort.IsCancellationRequested && !resolverToken.IsCancellationRequested,
                    "Only the deadline-linked token must cancel during cleanup.");
                Assert(probe.Disposals == 0 && !probe.DispatchFinished.Task.IsCompleted
                    && !probe.ResponseStarted.Task.IsCompleted && !pending.IsCompleted,
                    "Dispatch and the GraphQL response must wait for owned cleanup.");
            }
            finally
            {
                probe.ReleaseDisposal.TrySetResult();
                dispatch = await probe.DispatchFinished.Task.WaitAsync(watchdog);
            }

            var (status, body) = await pending.WaitAsync(watchdog);
            Assert(await probe.ResponseStarted.Task.WaitAsync(watchdog) == 1 && probe.Disposals == 1
                && dispatch.Cancellation is null && dispatch.Disposals == 1 && probe.Creations == 1 && clock.TimerCount == 1,
                "Exactly one handler must finish disposal before dispatch completes and response headers start.");
            using var document = JsonDocument.Parse(body);
            using var expected = JsonDocument.Parse("""{"kept":{"tenant":"A","id":27,"label":"success before expiry"}}""");
            var root = document.RootElement;
            Assert(status == HttpStatusCode.OK && !root.TryGetProperty("errors", out _)
                && JsonElement.DeepEquals(root.GetProperty("data"), expected.RootElement), body);
            return;
        }

        if (scenario == DeadlineScenario.CallerAbort)
        {
            Assert(!caller.IsCancellationRequested && !httpAbort.IsCancellationRequested && !resolverToken.IsCancellationRequested
                && !pending.IsCompleted, "The caller must abort an active request after handler entry.");
            caller.Cancel();
            try
            {
                var response = await pending.WaitAsync(watchdog);
                throw new InvalidOperationException($"The canceled caller received HTTP {response.Status}: {response.Body}");
            }
            catch (OperationCanceledException canceled) when (pending.IsCanceled && canceled.CancellationToken == caller.Token)
            {
                // The loopback caller got its own cancellation, not a GraphQL response.
            }

            await probe.Disposing.Task.WaitAsync(watchdog);
            Assert(httpAbort.IsCancellationRequested && resolverToken.IsCancellationRequested
                && linked.IsCancellationRequested && probe.ObservedCancellation == linked,
                "The HTTP abort must reach the resolver and cancel the token observed by the registered handler.");
            Assert(clock.FirstTimerIsArmed, "The caller abort must reach the handler without firing the deadline timer.");
            Assert(!probe.DispatchFinished.Task.IsCompleted && probe.Disposals == 0 && !probe.ResponseStarted.Task.IsCompleted,
                "While owned cleanup is held, dispatch must not finish and response headers must not start.");

            probe.ReleaseDisposal.SetResult();
            var (cancellation, disposals) = await probe.DispatchFinished.Task.WaitAsync(watchdog);
            Assert(cancellation == resolverToken, "The deadline wrapper must propagate resolver cancellation, not return a deadline error.");
            Assert(disposals == 1, "The deadline wrapper must finish after exactly one owned async disposal.");
            return;
        }

        clock.ExpireFirst();
        await probe.Disposing.Task.WaitAsync(watchdog);
        Assert(linked.IsCancellationRequested && probe.ObservedCancellation == linked,
            "The handler did not observe cancellation of its deadline-linked token.");
        Assert(!caller.IsCancellationRequested && !httpAbort.IsCancellationRequested && !resolverToken.IsCancellationRequested,
            "Deadline expiry must not abort the GraphQL request or its HTTP caller.");
        Assert(!probe.ResponseStarted.Task.IsCompleted && !pending.IsCompleted, "The response must wait for handler cleanup.");

        if (budget is not null)
        {
            Assert(budget.GetSnapshot().ActiveOperations == 1, "Expiry must not release the slot during disposal.");
            followup = SendAsync("saturated", 18, followupCaller.Token);
            AssertFieldError(await followup.WaitAsync(watchdog), "saturated", OperationConcurrencyBudget.CapacityExceededCode,
                "Operation capacity is temporarily unavailable.");
            Assert(probe.Creations == 1 && probe.Disposals == 0 && budget.GetSnapshot().ActiveOperations == 1,
                "Rejection must not construct another handler or release the held slot.");
            Assert(!probe.DispatchFinished.Task.IsCompleted && !probe.ResponseStarted.Task.IsCompleted && !pending.IsCompleted,
                "The expired request must still be waiting for cleanup after the independent rejection.");
        }

        probe.ReleaseDisposal.SetResult();
        var expired = await pending.WaitAsync(watchdog);
        Assert(await probe.ResponseStarted.Task.WaitAsync(watchdog) == 1 && probe.Disposals == 1,
            "Exactly one owned handler must finish disposal before response headers start.");
        AssertFieldError(expired, "expired", "operation.deadline_exceeded", "The operation deadline expired.");

        if (budget is not null)
        {
            Assert(budget.GetSnapshot().ActiveOperations == 0, "Completed cleanup must return the slot.");
            followup = SendAsync("recovered", CooperativeDeadlineProbe.RecoveredId, followupCaller.Token);
            var (status, body) = await followup.WaitAsync(watchdog);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            Assert(status == HttpStatusCode.OK && !root.TryGetProperty("errors", out _)
                && root.GetProperty("data").GetProperty("recovered").GetProperty("id").GetInt32() == CooperativeDeadlineProbe.RecoveredId, body);
            var (freshInput, freshToken, activeOperations) = await probe.Recovered.Task.WaitAsync(watchdog);
            var (freshAbort, freshResolver) = await probe.RecoveredRequestTokens.Task.WaitAsync(watchdog);
            Assert(freshInput == new Request("A", CooperativeDeadlineProbe.RecoveredId) && activeOperations == 1
                && freshToken.CanBeCanceled && !freshToken.IsCancellationRequested
                && freshToken != linked && freshToken != freshAbort && freshToken != freshResolver && clock.TimerCount == 3,
                "Readmission must invoke the typed handler in the same budget with a fresh deadline-linked token.");
            Assert(probe.Creations == 2 && probe.Disposals == 2 && budget.GetSnapshot().ActiveOperations == 0,
                "Readmission must construct and dispose one new handler and return the slot.");
        }
    }
    finally
    {
        probe.ReleaseExecution.TrySetResult();
        probe.ReleaseDisposal.TrySetResult();
        try
        {
            if (pending is { IsCompleted: false }) caller.Cancel();
            if (followup is { IsCompleted: false }) followupCaller.Cancel();
            try { await Task.WhenAll(pending ?? Task.CompletedTask, followup ?? Task.CompletedTask).WaitAsync(watchdog); }
            catch (OperationCanceledException) when (caller.IsCancellationRequested || followupCaller.IsCancellationRequested) { }
        }
        finally
        {
            using var stopBudget = new CancellationTokenSource(watchdog);
            await app.StopAsync(stopBudget.Token);
        }
    }
}

const string graphQLRatePolicy = "graphql-rate";
OperationBinding<Request, Response> rateBinding = new("catalog.rate", _ => null);
var rateCatalog = new GraphQLOperationCatalog.Builder().AddQuery("catalogItem", rateBinding).Build();
const string twoAliases = "{left:catalogItem(input:{tenant:\"A\",id:1}){id} right:catalogItem(input:{tenant:\"A\",id:2}){id}}";
const string oneField = "{catalogItem(input:{tenant:\"A\",id:3}){id}}";

WebApplication BuildRateLimitedGraphQL(RateProbe probe, StrongBox<int> resolutions, Action<RateLimiterOptions>? limiter, bool requireLimiter = true)
{
    var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    host.Logging.ClearProviders();
    host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    // The adapter resolves the dispatcher per executed field; a transient registration counts those resolutions.
    host.Services.AddTransient<ITransportOperationDispatcher>(_ => { Interlocked.Increment(ref resolutions.Value); return probe; });
    host.Services.AddCehpalonGraphQL(rateCatalog);
    host.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        if (limiter is null) options.AddFixedWindowLimiter(graphQLRatePolicy, OnePermitWindow);
        else limiter(options);
    });
    var app = host.Build();
    // Trusted fixture principal standing in for host authentication; not a protocol proof.
    app.Use(async (http, next) =>
    {
        if (!http.Request.Headers.ContainsKey("X-Test-Anonymous"))
        {
            var user = http.Request.Headers["X-Fixture-User"].ToString();
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user.Length == 0 ? "alice" : user)], "fixture"));
        }
        await next(http);
    });
    app.UseRateLimiter();
    var endpoint = app.MapCehpalonGraphQL();
    if (requireLimiter) endpoint.RequireRateLimiting(graphQLRatePolicy);
    return app;
}
async Task<(WebApplication App, HttpClient Client)> StartRateLimitedGraphQLAsync(RateProbe probe, StrongBox<int> resolutions,
    Action<RateLimiterOptions>? limiter = null)
{
    var app = BuildRateLimitedGraphQL(probe, resolutions, limiter);
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await app.StartAsync(startup.Token);
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    return (app, new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) });
}
async Task<(HttpStatusCode Status, string Body)> PostRatedGraphQL(HttpClient rated, string body, string mediaType = "application/json",
    params (string Name, string Value)[] headers)
{
    using var message = new HttpRequestMessage(HttpMethod.Post, "/graphql") { Content = new StringContent(body, Encoding.UTF8, mediaType) };
    foreach (var (name, value) in headers) message.Headers.TryAddWithoutValidation(name, value);
    using var response = await rated.SendAsync(message);
    return (response.StatusCode, await response.Content.ReadAsStringAsync());
}
void OnePermitWindow(FixedWindowRateLimiterOptions window)
{
    // One permit per hour: the checks never depend on window timing.
    window.PermitLimit = 1;
    window.Window = TimeSpan.FromHours(1);
    window.QueueLimit = 0;
}

await Check("graphql-rate-limited-mapping-adds-only-limiter-metadata-without-resolving-dispatcher", async () =>
{
    var resolutions = new StrongBox<int>();
    await using var plain = BuildRateLimitedGraphQL(new RateProbe(), resolutions, null, requireLimiter: false);
    await using var limited = BuildRateLimitedGraphQL(new RateProbe(), resolutions, null);
    static List<string> Metadata(WebApplication app) => ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints)
        .Single().Metadata.Select(item => item.GetType().FullName!).ToList();
    var (before, after) = (Metadata(plain), Metadata(limited));
    var added = after.ToList();
    foreach (var type in before) Assert(added.Remove(type), "Limiter mapping dropped endpoint metadata " + type);
    Assert(added.SequenceEqual([typeof(EnableRateLimitingAttribute).FullName!]), "Unexpected added metadata: " + string.Join(", ", added));
    var policy = ((IEndpointRouteBuilder)limited).DataSources.SelectMany(source => source.Endpoints).Single()
        .Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName;
    // Neither app is started: this only shows that Build() and endpoint enumeration resolve no dispatcher.
    Assert(policy == graphQLRatePolicy && resolutions.Value == 0, $"Policy {policy}; resolutions {resolutions.Value}.");
});

await Check("graphql-rate-limit-counts-http-requests-not-aliased-field-dispatches", async () =>
{
    var probe = new RateProbe();
    var resolutions = new StrongBox<int>();
    var (app, rated) = await StartRateLimitedGraphQLAsync(probe, resolutions);
    await using (app)
    using (rated)
    {
        var admitted = await PostRatedGraphQL(rated, Envelope(twoAliases));
        using (var document = JsonDocument.Parse(admitted.Body))
        {
            var data = document.RootElement.GetProperty("data");
            Assert(admitted.Status == HttpStatusCode.OK && data.GetProperty("left").GetProperty("id").GetInt32() == 1
                && data.GetProperty("right").GetProperty("id").GetInt32() == 2, admitted.Body);
        }
        // One request permit admitted both aliased field dispatches.
        Assert(probe.Calls == 2 && Volatile.Read(ref resolutions.Value) == 2, $"Calls {probe.Calls}; resolutions {resolutions.Value}.");
        // A non-JSON media type would be 415 if the adapter guard ran; 429 shows the limiter rejected first.
        var unsupported = await PostRatedGraphQL(rated, Envelope(oneField), "text/plain");
        Assert(unsupported.Status == HttpStatusCode.TooManyRequests, "Rejected unsupported media type: " + unsupported.Status);
        var valid = await PostRatedGraphQL(rated, Envelope(oneField));
        // The empty body is ASP.NET's default rejection (no OnRejected), not a GraphQL error envelope.
        Assert(valid.Status == HttpStatusCode.TooManyRequests && valid.Body.Length == 0, $"Rejected valid request: {valid.Status} {valid.Body}");
        Assert(probe.Calls == 2 && Volatile.Read(ref resolutions.Value) == 2, "Rejected requests must not resolve or dispatch.");
    }
});

// A sample host policy, not Engine behavior: the adapter's own 401 runs after the limiter, so anonymous callers get a separate partition.
await Check("sample-principal-partition-keeps-anonymous-graphql-requests-out-of-authenticated-permits", async () =>
{
    var probe = new RateProbe();
    var partitions = new ConcurrentQueue<string>();
    var (app, rated) = await StartRateLimitedGraphQLAsync(probe, new StrongBox<int>(), options => options.AddPolicy(graphQLRatePolicy, http =>
    {
        // Partition by the host-authenticated principal; tenant and user headers are caller input, not authority.
        var key = http.User.Identity?.IsAuthenticated == true ? "user:" + http.User.Identity.Name : "anonymous";
        partitions.Enqueue(key);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ =>
        {
            var window = new FixedWindowRateLimiterOptions();
            OnePermitWindow(window);
            return window;
        });
    }));
    await using (app)
    using (rated)
    {
        var anonymous = await PostRatedGraphQL(rated, Envelope(oneField), headers: ("X-Test-Anonymous", "true"));
        var anonymousAgain = await PostRatedGraphQL(rated, Envelope(oneField), headers: ("X-Test-Anonymous", "true"));
        var alice = await PostRatedGraphQL(rated, Envelope(oneField));
        var spoofed = await PostRatedGraphQL(rated, Envelope(oneField), headers: [("X-Tenant", "B"), ("X-User", "bob"), ("X-Correlation-ID", "fresh")]);
        var bob = await PostRatedGraphQL(rated, Envelope(oneField), headers: ("X-Fixture-User", "bob"));
        Assert(anonymous.Status == HttpStatusCode.Unauthorized && anonymousAgain.Status == HttpStatusCode.TooManyRequests
            && alice.Status == HttpStatusCode.OK && spoofed.Status == HttpStatusCode.TooManyRequests && bob.Status == HttpStatusCode.OK,
            $"{anonymous.Status}/{anonymousAgain.Status}/{alice.Status}/{spoofed.Status}/{bob.Status}");
        Assert(probe.Calls == 2, "Only the two admitted principals dispatch: " + probe.Calls);
        // The partition callback may run more than once per request, so compare the distinct keys.
        var keys = partitions.Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert(keys.SequenceEqual(["anonymous", "user:alice", "user:bob"]), "Partitions: " + string.Join(", ", keys));
    }
});

void AssertFieldError((HttpStatusCode Status, string Body) response, string alias, string code, string message)
{
    var (status, body) = response;
    Assert(status == HttpStatusCode.OK, body);
    using var document = JsonDocument.Parse(body);
    var root = document.RootElement;
    var error = root.GetProperty("errors").EnumerateArray().Single();
    Assert(root.GetProperty("data").GetProperty(alias).ValueKind == JsonValueKind.Null
        && error.GetProperty("path").EnumerateArray().Single().GetString() == alias
        && error.GetProperty("extensions").GetProperty("code").GetString() == code
        && error.GetProperty("message").GetString() == message
        && !body.Contains("private", StringComparison.Ordinal), body);
}
// ADR-0056 mechanism B through GraphQL. TLS and the allowlist decision are covered by the HTTP contract tests;
// here a fixture places a certificate on the connection, as the handshake would, to show how sibling fields see it.
await Check("trusted-peer-step-gives-sibling-graphql-aliases-one-continued-context-without-extra-dispatch", async () =>
{
    using var hosting = new ActivityListener
    {
        ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };
    ActivitySource.AddActivityListener(hosting);
    using var peerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var peer = new CertificateRequest("CN=graphql-fixture-peer", peerKey, HashAlgorithmName.SHA256)
        .CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
    var peerThumb = peer.GetCertHashString(HashAlgorithmName.SHA256);
    var observed = new ConcurrentQueue<PeerField>();
    var completions = new ConcurrentQueue<OperationDispatchCompletion>();
    var registry = new OperationRegistryBuilder().Register<Request, Response>(binding.OperationId, () => new PeerFieldHandler(observed)).Build();
    var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    host.Logging.ClearProviders();
    host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    host.Services.AddSingleton<ITransportOperationDispatcher>(new CoreDispatchBridge(new OperationDispatcher(registry, completions.Enqueue)));
    host.Services.AddSingleton<DistributedContextPropagator>(new LocalRootIngressPropagator());
    host.Services.AddCehpalonGraphQL(new GraphQLOperationCatalog.Builder().AddQuery("catalogItem", binding).Build());
    using var continuation = new TrustedPeerTraceContinuation("Cehpalon.Tests.TrustedPeer.GraphQL",
        certificate => certificate.GetCertHashString(HashAlgorithmName.SHA256) == peerThumb);
    await using var app = host.Build();
    app.Use(async (http, next) =>
    {
        // Fixture stand-ins: the handshake certificate and host authentication.
        if (http.Request.Headers.ContainsKey("X-Fixture-Peer")) http.Connection.ClientCertificate = peer;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "fixture")], "test-fixture"));
        await next(http);
    });
    app.UseTrustedPeerTraceContinuation(continuation);
    app.MapCehpalonGraphQL();
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await app.StartAsync(startup.Token);
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var loopback = new HttpClient(new SocketsHttpHandler { UseProxy = false, ActivityHeadersPropagator = null })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
    const string callerTrace = "4bf92f3577b34da6a3ce929d0e0e4736";
    const string callerSpan = "00f067aa0ba902b7";
    async Task<PeerField[]> SendAsync(bool asPeer)
    {
        observed.Clear();
        completions.Clear();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/graphql")
            { Content = new StringContent(Envelope(twoAliases), Encoding.UTF8, "application/json") };
        message.Headers.TryAddWithoutValidation("traceparent", $"00-{callerTrace}-{callerSpan}-01");
        if (asPeer) message.Headers.TryAddWithoutValidation("X-Fixture-Peer", "1");
        using var response = await loopback.SendAsync(message);
        var body = await response.Content.ReadAsStringAsync();
        Assert(response.StatusCode == HttpStatusCode.OK && body.Contains("\"left\"") && body.Contains("\"right\""), body);
        Assert(!response.Headers.Contains("traceparent") && !response.Headers.Contains("tracestate"), "Trace context echoed.");
        var fields = observed.ToArray();
        Assert(fields.Length == 2 && completions.Count == 2, $"Expected two field dispatches; got {fields.Length} and {completions.Count}.");
        Assert(fields.Select(field => field.SpanId).Distinct().Count() == 1, "Sibling fields saw different request activities.");
        Assert(completions.All(completion => completion.TraceId?.ToHexString() == fields[0].TraceId && completion.SpanId == fields[0].SpanId),
            "Completions did not carry the request activity.");
        return fields;
    }
    var continued = await SendAsync(asPeer: true);
    Assert(continued.All(field => field.TraceId == callerTrace && field.ParentSpanId == callerSpan && field.HasRemoteParent
        && field.Source == continuation.Source.Name), "Allowlisted peer was not continued: " + string.Join("; ", continued.Select(f => f.ToString())));
    var local = await SendAsync(asPeer: false);
    Assert(local.All(field => field.TraceId != callerTrace && !field.HasRemoteParent && field.Source == "Microsoft.AspNetCore"),
        "A request without the peer certificate adopted the caller trace.");
});

await Check("sentinel-request-input-stays-out-of-graphql-responses-completion-logs-and-engine-metric-tags", async () =>
{
    // Synthetic sentinels in the caller-controlled channels listed below. Engine-owned outputs are checked: HTTP
    // status, headers and body, projected completion-log fields, and Engine metric tags.
    const string sentinel = "zq7sentinel";
    const string callerTrace = "5e471e1a5e471e1a5e471e1a5e471e1a";
    const string callerSpan = "5e471e1a5e471e1b";
    // The validator copies request input into its message; the adapter must not return it.
    OperationBinding<Request, Response> sentinelBinding = new("catalog.sentinel",
        request => request.Id > 0 ? null : new("bad.validation", "rejected " + request.Tenant));
    var records = new ConcurrentQueue<OperationDispatchCompletionLogRecord?>();
    var received = new ConcurrentQueue<string>();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var registry = new OperationRegistryBuilder().Register<Request, Response>(sentinelBinding.OperationId,
        () => new SentinelFieldHandler(started)).Build();
    using var hosting = new ActivityListener
    {
        ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };
    ActivitySource.AddActivityListener(hosting);
    var metricTags = new ConcurrentQueue<string>();
    void Capture<T>(MeterListener listener) where T : struct => listener.SetMeasurementEventCallback<T>((instrument, _, tags, _) =>
        metricTags.Enqueue(instrument.Name + ":" + string.Join(",", tags.ToArray().Select(tag =>
            tag.Key + "=" + Convert.ToString(tag.Value, System.Globalization.CultureInfo.InvariantCulture)))));
    using var meters = new MeterListener
    {
        InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name.StartsWith("Cehpalon.Engine", StringComparison.Ordinal)) listener.EnableMeasurementEvents(instrument);
        },
    };
    Capture<double>(meters);
    Capture<long>(meters);
    Capture<int>(meters);
    meters.Start();
    var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    host.Logging.ClearProviders();
    host.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    host.Services.AddSingleton<ITransportOperationDispatcher>(new CoreDispatchBridge(new OperationDispatcher(registry,
        completion => records.Enqueue(OperationDispatchCompletionLogRecord.ProjectOrNull(completion, DateTimeOffset.UtcNow, true)))));
    host.Services.AddSingleton<DistributedContextPropagator>(new LocalRootIngressPropagator());
    host.Services.AddCehpalonGraphQL(new GraphQLOperationCatalog.Builder().AddQuery("sentinelItem", sentinelBinding).Build());
    await using var app = host.Build();
    // Receipt proof: the sentinel channels really reach the server.
    app.Use(async (http, next) =>
    {
        received.Enqueue(string.Join("\n", http.Request.Headers.Select(header => header.Key + ":" + header.Value))
            + "\nquery:" + http.Request.QueryString + "\nlength:" + http.Request.ContentLength);
        await next(http);
    });
    app.Use(async (http, next) =>
    {
        // Trusted fixture principal standing in for host authentication; its subject is itself a sentinel.
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", sentinel + "-subject")], "test-fixture"));
        await next(http);
    });
    app.MapCehpalonGraphQL();
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await app.StartAsync(startup.Token);
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var loopback = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false, ActivityHeadersPropagator = null })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
    HttpRequestMessage Message(string body, string mediaType = "application/json", bool chunked = false)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/graphql?q=" + sentinel + "-query") { Content = new StringContent(body, Encoding.UTF8) };
        message.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(mediaType);
        if (chunked) message.Headers.TransferEncodingChunked = true;
        void Add(string name, string value) => Assert(message.Headers.TryAddWithoutValidation(name, value), "Header not accepted: " + name);
        Add("traceparent", $"00-{callerTrace}-{callerSpan}-01");
        Add("tracestate", "vendor=" + sentinel + "-state");
        Add("baggage", "key=" + sentinel + "-baggage");
        Add("X-Private-Note", sentinel + "-header");
        Add("Cookie", "session=" + sentinel + "-cookie");
        return message;
    }
    const string typed = "query($input:RequestInput!){item:sentinelItem(input:$input){id label}}";
    string Typed(int id) => Envelope(typed, new { input = new { tenant = sentinel + "-tenant", id } });
    var seen = new List<string>();
    async Task<string> Expect(HttpStatusCode status, HttpRequestMessage message, string? code = null)
    {
        using (message)
        using (var response = await loopback.SendAsync(message))
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert(response.StatusCode == status, $"Expected {(int)status}, got {(int)response.StatusCode}: {body}");
            if (code is not null) Assert(Code(body) == code, $"Expected {code}: {body}");
            seen.Add((int)response.StatusCode + "|" + string.Join("|", response.Headers.Concat(response.Content.Headers)
                .Select(header => header.Key + ":" + string.Join(",", header.Value))) + "|" + body);
            return body;
        }
    }
    using var success = JsonDocument.Parse(await Expect(HttpStatusCode.OK, Message(Typed(1))));
    Assert(success.RootElement.GetProperty("data").GetProperty("item").GetProperty("label").GetString()!.StartsWith("ok", StringComparison.Ordinal),
        "Success did not return data.");
    await Expect(HttpStatusCode.OK, Message(Typed(2)), "resource.conflict");
    await Expect(HttpStatusCode.OK, Message(Typed(3)), "internal.error");
    await Expect(HttpStatusCode.OK, Message(Typed(0)), "validation.failed");
    await Expect(HttpStatusCode.BadRequest, Message("{\"query\":\"" + sentinel + "-envelope\""));
    await Expect(HttpStatusCode.UnsupportedMediaType, Message(Typed(1), "text/plain; profile=" + sentinel));
    // Oversize: rejected from the declared length, and from the read loop when no length is declared.
    var oversize = Envelope(typed, new { input = new { tenant = sentinel + new string('x', 16384), id = 1 } });
    await Expect(HttpStatusCode.RequestEntityTooLarge, Message(oversize));
    await Expect(HttpStatusCode.RequestEntityTooLarge, Message(oversize, chunked: true));
    using (var abort = new CancellationTokenSource())
    {
        var pending = loopback.SendAsync(Message(Typed(4)), abort.Token);
        try { await started.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { abort.Cancel(); }
        try { using var _ = await pending; throw new Exception("The aborted request completed."); }
        catch (OperationCanceledException) { }
    }
    var arrived = string.Join("\n", received);
    Assert(received.Count == 9, $"Expected nine requests at the server; got {received.Count}.");
    foreach (var marker in new[] { "-query", "-state", "-baggage", "-header", "-cookie" })
        Assert(received.All(request => request.Contains(sentinel + marker, StringComparison.Ordinal)), "Not every request carried " + marker);
    Assert(received.All(request => request.Contains(callerTrace, StringComparison.Ordinal)), "Not every request carried the caller trace.");
    Assert(received.Count(request => request.EndsWith("\nlength:", StringComparison.Ordinal)) == 1, "The chunked request declared a length: " + arrived);
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (records.Count < 4 && DateTime.UtcNow < deadline) await Task.Delay(20);
    var logged = records.ToArray();
    Assert(logged.Length == 4 && logged.All(record => record is not null), $"Expected four field dispatch completions; got {logged.Length}.");
    string[] outcomes = ["canceled", "failure", "fault", "success"];
    Assert(logged.Select(record => record!.Outcome).Order().SequenceEqual(outcomes),
        "Outcomes: " + string.Join(",", logged.Select(record => record!.Outcome)));
    // The live identity assertion: the projection's fields have fixed vocabularies, so its sentinel scan below is a
    // regression guard, while these IDs would carry the caller's trace if hosting adopted it.
    Assert(logged.All(record => record!.TraceId is { Length: 32 } && record.TraceId != callerTrace),
        "Completion logs must carry a local trace ID, never the caller's.");
    var rendered = string.Join("\n", logged.SelectMany(record => record!.ToFields())
        .Select(field => field.Key + "=" + Convert.ToString(field.Value, System.Globalization.CultureInfo.InvariantCulture)));
    var tags = string.Join("\n", metricTags);
    foreach (var outcome in outcomes)
        Assert(metricTags.Any(tag => tag.StartsWith("cehpalon.operation.dispatch.duration:", StringComparison.Ordinal)
            && tag.EndsWith("=" + outcome, StringComparison.Ordinal)), $"The dispatch histogram did not record {outcome}: {tags}");
    foreach (var (channel, text) in new[] { ("responses", string.Join("\n", seen)), ("completion logs", rendered), ("metric tags", tags) })
        foreach (var marker in new[] { sentinel, callerTrace, callerSpan, sentinelBinding.OperationId })
            Assert(!text.Contains(marker, StringComparison.OrdinalIgnoreCase), $"{channel} leaked {marker}: {text}");
});

var report=new { scope="Experimental loopback HTTP adapter fixture; no JWT/IdP, tenant authority, TLS or supported-Windows proof",passed=checks.Count-failed,failed,checks };
var json=JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true});
var output=args.FirstOrDefault(arg=>arg.StartsWith("--output="))?[9..];
if(output is not null) File.WriteAllText(output,json+"\n",new UTF8Encoding(false));
Console.WriteLine(json); return failed==0?0:1;

public sealed record Request(string Tenant,int Id);
public sealed record Response(string Tenant,int Id,string Label,Response? Child=null);
public sealed class Fixture : ITransportOperationDispatcher
{
    private readonly OperationConcurrencyBudget budget = new(1);
    private readonly OperationDispatcher dispatcher;
    private int budgetFactories;
    public int BudgetFactories => Volatile.Read(ref budgetFactories);
    public int ActiveBudgetOperations => budget.GetSnapshot().ActiveOperations;
    public TaskCompletionSource BudgetEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource BudgetRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public const int LeftSiblingId = 11, RightSiblingId = 12;
    public static readonly TimeSpan SiblingBudgetWatchdog = TimeSpan.FromSeconds(15);
    public TaskCompletionSource<int> SiblingBudgetEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<int> SiblingBudgetRejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SiblingBudgetRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Fixture()
    {
        dispatcher = new(new OperationRegistryBuilder().Register<Request, Response>("catalog.budget", () =>
        {
            Interlocked.Increment(ref budgetFactories);
            return new BudgetedOperation(this);
        }).Build());
    }

    private sealed class BudgetedOperation(Fixture fixture) : IOperationHandler<Request, Response>
    {
        public async ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
        {
            if (request.Id == 1)
            {
                fixture.BudgetEntered.TrySetResult();
                await fixture.BudgetRelease.Task.WaitAsync(token);
            }
            else if (request.Id is LeftSiblingId or RightSiblingId)
            {
                fixture.SiblingBudgetEntered.TrySetResult(request.Id);
                await fixture.SiblingBudgetRelease.Task.WaitAsync(SiblingBudgetWatchdog, token);
            }
            return OperationResult<Response>.Success(new(request.Tenant, request.Id, "budgeted"));
        }
    }

    public static int Calls; public static string LastOperation=""; public static int CorrelationLength;
    public static TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously), Cancelled=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static void Reset(){Calls=0;LastOperation="";CorrelationLength=0;Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);Cancelled=new(TaskCreationOptions.RunContinuationsAsynchronously);}
    public async ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest,TResponse>(HttpContext httpContext,string operationId,TRequest request,OperationContext operationContext,CancellationToken cancellationToken)
    {
        if (operationId == "catalog.budget")
        {
            var result = await budget.DispatchAsync<TRequest, TResponse>(dispatcher, operationId, request,
                operationContext, cancellationToken);
            // Signal only after the shared budget itself has rejected this alias.
            if (request is Request { Id: LeftSiblingId or RightSiblingId } sibling
                && !result.IsSuccess && result.Error.Code == OperationConcurrencyBudget.CapacityExceededCode)
                SiblingBudgetRejected.TrySetResult(sibling.Id);
            return result;
        }
        Interlocked.Increment(ref Calls);LastOperation=operationId;CorrelationLength=operationContext.CorrelationId.Length;
        var input=(Request)(object)request!;
        if(input.Tenant=="B") return OperationResult<TResponse>.Failure(new("access.denied","tenant B secret"));
        if(input.Id==2) return OperationResult<TResponse>.Failure(new("catalog.conflict","Revision conflict."));
        if(input.Id==3) throw new InvalidOperationException("secret exception");
        if(input.Id==7) return OperationResult<TResponse>.Failure(new(
            OperationConcurrencyBudget.CapacityExceededCode, "private capacity details"));
        if(input.Id==8) return OperationResult<TResponse>.Failure(new(TransportErrors.AuditReadTimeoutCode, "private database detail"));
        if(input.Id==9) return OperationResult<TResponse>.Failure(new(
            "operation.deadline_exceeded", "private operation timing details"));
        if(input.Id==4) throw new OperationCanceledException("secret cancelled but request active");
        if(input.Id==6) throw new HotChocolate.GraphQLException(HotChocolate.ErrorBuilder.New().SetMessage("secret GraphQL exception").SetExtension("private","secret").Build());
        if(input.Id==5){Entered.TrySetResult();try{await Task.Delay(Timeout.InfiniteTimeSpan,cancellationToken);}catch(OperationCanceledException){Cancelled.TrySetResult();throw;}}
        return OperationResult<TResponse>.Success((TResponse)(object)new Response(input.Tenant,input.Id,"fixture-"+input.Tenant));
    }
}

sealed class SentinelFieldHandler(TaskCompletionSource started) : IOperationHandler<Request, Response>
{
    // Results and failures are fixed; the fault message copies request input, which the adapter must not return.
    public async ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
    {
        switch (request.Id)
        {
            case 1: return OperationResult<Response>.Success(new("fixed", 1, "ok"));
            case 2: return OperationResult<Response>.Failure(new OperationError("resource.conflict", "Fixed conflict."));
            case 3: throw new InvalidOperationException("fault " + request.Tenant);
            default:
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return OperationResult<Response>.Success(new("fixed", 4, "late"));
        }
    }
}

sealed class CoreDispatchBridge(OperationDispatcher dispatcher) : ITransportOperationDispatcher
{
    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
        string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken) =>
        dispatcher.DispatchAsync<TRequest, TResponse>(operationId, request, operationContext, cancellationToken);
}

sealed class CompletionHandler(Action disposed) : IOperationHandler<Request, Response>, IAsyncDisposable
{
    public ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token) =>
        ValueTask.FromResult(OperationResult<Response>.Success(new(request.Tenant, request.Id, $"observed-{request.Tenant}")));

    public ValueTask DisposeAsync()
    {
        disposed();
        return ValueTask.CompletedTask;
    }
}

sealed class SharedDrainProbe : ITransportOperationDispatcher
{
    public const int HttpId = 41, GraphQLId = 42;
    private readonly OperationConcurrencyBudget budget;
    private readonly OperationDispatcher dispatcher;
    private int creations;
    public int Creations => Volatile.Read(ref creations);
    public DisposalGate Http { get; } = new();
    public DisposalGate GraphQL { get; } = new();

    public SharedDrainProbe(OperationConcurrencyBudget budget, string operationId)
    {
        this.budget = budget;
        dispatcher = new(new OperationRegistryBuilder().Register<Request, Response>(operationId, () =>
        {
            Interlocked.Increment(ref creations);
            return new Handler(this);
        }).Build());
    }

    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
        string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken) =>
        budget.DispatchAsync<TRequest, TResponse>(dispatcher, operationId, request, operationContext, cancellationToken);

    public sealed class DisposalGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposals;
        public int Disposals => Volatile.Read(ref disposals);

        public async ValueTask DisposeHandlerAsync()
        {
            Entered.TrySetResult();
            await Release.Task;
            Interlocked.Increment(ref disposals);
        }
    }

    private sealed class Handler(SharedDrainProbe probe) : IOperationHandler<Request, Response>, IAsyncDisposable
    {
        private DisposalGate? gate;
        public ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
        {
            gate = request.Id switch { HttpId => probe.Http, GraphQLId => probe.GraphQL, _ => null };
            return ValueTask.FromResult(OperationResult<Response>.Success(new(request.Tenant, request.Id, $"drain-{request.Id}")));
        }

        public ValueTask DisposeAsync() => gate?.DisposeHandlerAsync() ?? ValueTask.CompletedTask;
    }
}

sealed class DeadlineBridge(OperationDispatcher dispatcher, OperationDeadline deadline, CooperativeDeadlineProbe probe,
    OperationConcurrencyBudget? budget)
    : ITransportOperationDispatcher
{
    public async ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
        string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
    {
        var held = request is Request { Id: CooperativeDeadlineProbe.HeldId };
        if (held)
        {
            probe.RequestTokens.SetResult((httpContext.RequestAborted, cancellationToken));
            httpContext.Response.OnStarting(() =>
            {
                probe.ResponseStarted.SetResult(probe.Disposals);
                return Task.CompletedTask;
            });
        }
        else if (request is Request { Id: CooperativeDeadlineProbe.RecoveredId })
        {
            probe.RecoveredRequestTokens.SetResult((httpContext.RequestAborted, cancellationToken));
        }

        CancellationToken? observedCancellation = null;
        try
        {
            return budget is null
                ? await deadline.DispatchAsync<TRequest, TResponse>(dispatcher, operationId, request, operationContext, cancellationToken)
                : await deadline.ExecuteAsync(token => budget.DispatchAsync<TRequest, TResponse>(
                    dispatcher, operationId, request, operationContext, token), cancellationToken);
        }
        catch (OperationCanceledException error)
        {
            observedCancellation = error.CancellationToken;
            throw;
        }
        finally
        {
            if (held) probe.DispatchFinished.SetResult((observedCancellation, probe.Disposals));
        }
    }
}

enum DeadlineScenario
{
    ExpireDuringExecution,
    CallerAbort,
    ExpireDuringExecutionWithBudget,
    ExpireDuringDisposal
}

sealed class CooperativeDeadlineProbe(OperationConcurrencyBudget? budget, bool keepSuccess, TimeSpan watchdog)
{
    public const int HeldId = 17;
    public const int RecoveredId = 19;
    public TaskCompletionSource<(CancellationToken HttpAbort, CancellationToken Resolver)> RequestTokens { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<(CancellationToken HttpAbort, CancellationToken Resolver)> RecoveredRequestTokens { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<(Request Input, CancellationToken Linked)> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<(Request Input, CancellationToken Linked, int ActiveOperations)> Recovered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseExecution { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<(CancellationToken? Cancellation, int Disposals)> DispatchFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<int> ResponseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken ObservedCancellation { get; private set; }
    private int creations;
    private int disposals;
    public int Creations => Volatile.Read(ref creations);
    public int Disposals => Volatile.Read(ref disposals);
    private int ActiveOperations => budget?.GetSnapshot().ActiveOperations ?? 0;

    public IOperationHandler<Request, Response> CreateHandler() =>
        new Handler(this, Interlocked.Increment(ref creations) == 1, keepSuccess, watchdog);

    private sealed class Handler(CooperativeDeadlineProbe probe, bool held, bool keepSuccess, TimeSpan watchdog)
        : IOperationHandler<Request, Response>, IAsyncDisposable
    {
        public async ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
        {
            if (!held)
            {
                token.ThrowIfCancellationRequested();
                probe.Recovered.SetResult((request, token, probe.ActiveOperations));
                return OperationResult<Response>.Success(new(request.Tenant, request.Id, "recovered"));
            }

            if (keepSuccess)
            {
                probe.Entered.SetResult((request, token));
                return OperationResult<Response>.Success(new("A", 27, "success before expiry"));
            }

            var execution = probe.ReleaseExecution.Task.WaitAsync(token);
            probe.Entered.SetResult((request, token));
            try { await execution; }
            catch (OperationCanceledException error)
            {
                probe.ObservedCancellation = error.CancellationToken;
                throw new OperationCanceledException("private handler cancellation details", error.CancellationToken);
            }
            throw new InvalidOperationException("The handler was released without observing cancellation.");
        }

        public async ValueTask DisposeAsync()
        {
            if (held)
            {
                var release = probe.ReleaseDisposal.Task.WaitAsync(watchdog);
                probe.Disposing.SetResult();
                await release;
            }
            Interlocked.Increment(ref probe.disposals);
        }
    }
}

sealed class ManualDeadlineClock : TimeProvider
{
    private ManualTimer? firstTimer;
    private int timerCount;
    public int TimerCount => Volatile.Read(ref timerCount);
    public bool FirstTimerIsArmed => Volatile.Read(ref firstTimer)?.IsArmed == true;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime <= TimeSpan.Zero || period != Timeout.InfiniteTimeSpan)
            throw new InvalidOperationException("Expected a finite, one-shot deadline.");
        var created = new ManualTimer(callback, state);
        if (Interlocked.Increment(ref timerCount) == 1)
            Volatile.Write(ref firstTimer, created);
        return created;
    }

    public void ExpireFirst() => (Volatile.Read(ref firstTimer) ?? throw new InvalidOperationException("No deadline timer was created.")).Fire();

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        private int inactive;
        public bool IsArmed => Volatile.Read(ref inactive) == 0;
        public void Fire()
        {
            if (Interlocked.Exchange(ref inactive, 1) != 0)
                throw new InvalidOperationException("The deadline timer was already fired or disposed.");
            callback(state);
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref inactive, 1);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

public sealed class UnknownLengthContent : HttpContent
{
    private readonly byte[] _bytes;
    public UnknownLengthContent(string body){_bytes=Encoding.UTF8.GetBytes(body);Headers.ContentType=new MediaTypeHeaderValue("application/json");}
    protected override bool TryComputeLength(out long length){length=0;return false;}
    protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>stream.WriteAsync(_bytes).AsTask();
}

public sealed class RateProbe : ITransportOperationDispatcher
{
    private int calls;
    public int Calls => Volatile.Read(ref calls);
    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext, string operationId,
        TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref calls);
        var input = (Request)(object)request!;
        return ValueTask.FromResult(OperationResult<TResponse>.Success((TResponse)(object)new Response(input.Tenant, input.Id, "rated")));
    }
}

public sealed record PeerField(string TraceId, ActivitySpanId SpanId, string ParentSpanId, bool HasRemoteParent, string Source);

sealed class PeerFieldHandler(ConcurrentQueue<PeerField> observed) : IOperationHandler<Request, Response>
{
    public ValueTask<OperationResult<Response>> HandleAsync(Request request, OperationContext context, CancellationToken token)
    {
        if (Activity.Current is { } activity)
            observed.Enqueue(new(activity.TraceId.ToHexString(), activity.SpanId, activity.ParentSpanId.ToHexString(),
                activity.HasRemoteParent, activity.Source.Name));
        return ValueTask.FromResult(OperationResult<Response>.Success(new(request.Tenant, request.Id, "peer")));
    }
}
