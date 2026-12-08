using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Cehpalon.Engine.Core;
using Cehpalon.Engine.Transports.Http;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var checks = new List<object>();
var failures = 0;
async Task Check(string name, Func<Task> action)
{
    try { await action(); checks.Add(new { name, passed = true }); }
    catch (Exception error) { failures++; checks.Add(new { name, passed = false, detail = error.ToString() }); }
}
void Assert(bool condition, string message = "Assertion failed")
{
    if (!condition) throw new InvalidOperationException(message);
}
var binding = new OperationBinding<Input, Output>("catalog.get", input => input.Id is > 0 and <= 10000 && !string.IsNullOrWhiteSpace(input.Tenant)
    ? null : new OperationError("validation.custom", "unsafe request-specific details"));
DefaultHttpContext Context(string json = "{\"tenant\":\"A\",\"id\":1}", bool authenticated = true, Probe? probe = null)
{
    var context = new DefaultHttpContext();
    context.Request.Method = "POST";
    context.Request.ContentType = "application/json";
    context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
    context.Response.Body = new MemoryStream();
    context.User = new ClaimsPrincipal(new ClaimsIdentity([], authenticated ? "fixture" : null));
    context.TraceIdentifier = "server-correlation";
    if (probe is not null)
        context.RequestServices = new ServiceCollection().AddSingleton<ITransportOperationDispatcher>(probe).BuildServiceProvider();
    return context;
}
string Body(DefaultHttpContext context) => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

await Check("binding-validates-id-and-null-validator-without-work", () =>
{
    try { _ = new OperationBinding<Input, Output>("BAD", _ => null); throw new Exception("accepted ID"); }
    catch (ArgumentException) { }
    try { _ = new OperationBinding<Input, Output>("valid", null!); throw new Exception("accepted null"); }
    catch (ArgumentNullException) { }
    Assert(binding.OperationId == "catalog.get");
    return Task.CompletedTask;
});
await Check("anonymous-denies-before-body-validation-and-service-resolution", async () =>
{
    var context = Context("not-json", false);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 401 && context.Request.Body.Position == 0);
    Assert(Body(context).Contains("authentication.required"));
});
await Check("unvalidated-tenant-and-role-headers-do-not-authenticate", async () =>
{
    var probe = new Probe();
    var context = Context(authenticated: false, probe: probe);
    context.Request.Headers["X-Tenant"] = "A";
    context.Request.Headers["X-Role"] = "admin";
    context.Request.Headers.Authorization = "Bearer forged";
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 401 && probe.Calls == 0);
});
await Check("valid-request-shares-binding-and-server-correlation", async () =>
{
    var probe = new Probe();
    var context = Context(probe: probe);
    context.Request.Headers["X-Correlation-ID"] = "caller-authority";
    context.Request.Headers["X-Tenant"] = "B";
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 200 && probe.Calls == 1 && probe.LastInput == new Input("A", 1));
    Assert(probe.LastOperation == "catalog.get" && probe.LastContext?.CorrelationId == "server-correlation");
    Assert(probe.LastContext!.Metadata.Count == 0 && Body(context) == "{\"label\":\"allowed\"}");
});
await Check("host-correlation-identifier-preserves-valid-and-repairs-invalid", async () =>
{
    var atLimit = new string('A', 255) + "z";
    foreach (var (name, hostId, preserve) in new[]
    {
        ("256 characters", atLimit, true),
        ("257 characters", atLimit + "!", false),
        ("whitespace", " \t ", false)
    })
    {
        var invocations = new List<(Input Request, string CorrelationId)>();
        var registry = new OperationRegistryBuilder().Register<Input, Output>(binding.OperationId,
            () => new HostCorrelationHandler((request, correlationId) => invocations.Add((request, correlationId)))).Build();
        using var services = new ServiceCollection().AddSingleton<ITransportOperationDispatcher>(
            new CoreDispatchBridge(new OperationDispatcher(registry))).BuildServiceProvider();
        var context = Context();
        context.TraceIdentifier = hostId;
        context.RequestServices = services;
        using var requestBody = context.Request.Body;
        using var responseBody = context.Response.Body;

        await OperationHttpAdapter.ExecuteAsync(context, binding);

        Assert(invocations.Count == 1, $"{name}: expected one registered handler invocation, got {invocations.Count}.");
        var (input, observedId) = invocations[0];
        Assert(input == new Input("A", 1), $"{name}: the handler did not receive the typed request.");
        Assert(preserve ? observedId == hostId : Guid.TryParseExact(observedId, "N", out _),
            $"{name}: the handler should receive {(preserve ? "the original host identifier" : "a GUID in N format")}.");
        Assert(context.Response.StatusCode == StatusCodes.Status200OK &&
            context.Response.ContentType == "application/json; charset=utf-8" && Body(context) == "{\"label\":\"host correlation accepted\"}",
            $"{name}: expected typed HTTP 200 JSON, got {context.Response.StatusCode} {context.Response.ContentType}: {Body(context)}");
    }
});
await Check("validation-fails-before-dispatch-and-redacts-validator-message", async () =>
{
    var probe = new Probe();
    var context = Context("{\"tenant\":\"A\",\"id\":0}", probe: probe);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 400 && probe.Calls == 0);
    Assert(Body(context).Contains("validation.failed") && !Body(context).Contains("unsafe"));
});
foreach (var (name, json) in new (string, string)[]
{
    ("malformed", "{"), ("null-root", "null"), ("array-root", "[]"),
    ("duplicate", "{\"tenant\":\"A\",\"id\":1,\"id\":2}"),
    ("escaped-duplicate", "{\"tenant\":\"A\",\"id\":1,\"\\u0069d\":2}"),
    ("wrong-type", "{\"tenant\":\"A\",\"id\":\"1\"}"),
    ("unknown", "{\"tenant\":\"A\",\"id\":1,\"admin\":true}"),
    ("case-ambiguity", "{\"tenant\":\"A\",\"id\":1,\"Id\":2}"),
    ("missing-constructor-field", "{\"id\":1}"),
    ("null-nonnullable", "{\"tenant\":null,\"id\":1}"),
    ("trailing", "{\"tenant\":\"A\",\"id\":1} {}"),
    ("trailing-comma", "{\"tenant\":\"A\",\"id\":1,}"),
    ("comments", "{/*comment*/\"tenant\":\"A\",\"id\":1}"),
    ("invalid-surrogate", "{\"tenant\":\"\\uD800\",\"id\":1}"),
    ("invalid-low-surrogate", "{\"tenant\":\"\\uDC00\",\"id\":1}"),
    ("invalid-name-surrogate", "{\"\\uD800\":\"A\",\"id\":1}")
})
    await Check("strict-json-" + name, async () =>
    {
        var probe = new Probe();
        var context = Context(json, probe: probe);
        await OperationHttpAdapter.ExecuteAsync(context, binding);
        Assert(context.Response.StatusCode == 400 && probe.Calls == 0, Body(context));
    });
await Check("declared-too-large-rejects-before-reading", async () =>
{
    var probe = new Probe();
    var context = Context(probe: probe);
    context.Request.ContentLength = OperationHttpAdapter.MaximumBodyBytes + 1;
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 413 && probe.Calls == 0 && context.Request.Body.Position == 0);
});
await Check("invalid-utf8-json-is-validation-failure", async () =>
{
    var probe = new Probe();
    var context = Context(probe: probe);
    context.Request.Body = new MemoryStream([.. Encoding.UTF8.GetBytes("{\"tenant\":\""), 0xff, .. Encoding.UTF8.GetBytes("\",\"id\":1}")]);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 400 && probe.Calls == 0);
});
await Check("nested-duplicate-json-is-rejected-before-typed-conversion", async () =>
{
    var probe = new Probe();
    var context = Context("{\"tenant\":\"A\",\"id\":1,\"other\":{\"a\":1,\"a\":2}}", probe: probe);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 400 && probe.Calls == 0);
});
await Check("escaped-lone-surrogate-dictionary-key-is-rejected", async () =>
{
    var dictionaryBinding = new OperationBinding<DictionaryInput, Output>("catalog.get", _ => null);
    foreach (var key in new[] { "\\uD800", "\\uDC00" })
    {
        var probe = new Probe();
        var context = Context("{\"values\":{\"" + key + "\":\"x\"}}", probe: probe);
        await OperationHttpAdapter.ExecuteAsync(context, dictionaryBinding);
        Assert(context.Response.StatusCode == 400 && probe.Calls == 0, $"status={context.Response.StatusCode} calls={probe.Calls} body={Body(context)}");
    }
});
await Check("valid-surrogate-pair-and-literal-backslash-u-dictionary-keys-are-accepted", async () =>
{
    var dictionaryBinding = new OperationBinding<DictionaryInput, Output>("catalog.get", _ => null);
    foreach (var key in new[] { "\\uD83D\\uDE00", "\\\\uD800" })
    {
        var probe = new Probe();
        var context = Context("{\"values\":{\"" + key + "\":\"x\"}}", probe: probe);
        await OperationHttpAdapter.ExecuteAsync(context, dictionaryBinding);
        Assert(context.Response.StatusCode == 200 && probe.Calls == 1, Body(context));
    }
});
await Check("escaped-lone-surrogate-raw-json-property-is-rejected", async () =>
{
    var rawBinding = new OperationBinding<RawInput, Output>("catalog.get", _ => null);
    foreach (var key in new[] { "\\uD800", "\\uDC00" })
    {
        var probe = new Probe();
        var context = Context("{\"extra\":{\"" + key + "\":1}}", probe: probe);
        await OperationHttpAdapter.ExecuteAsync(context, rawBinding);
        Assert(context.Response.StatusCode == 400 && probe.Calls == 0, $"status={context.Response.StatusCode} calls={probe.Calls} body={Body(context)}");
    }
});
await Check("streamed-too-large-without-content-length-rejects", async () =>
{
    var probe = new Probe();
    var context = Context(new string(' ', OperationHttpAdapter.MaximumBodyBytes + 1), probe: probe);
    context.Request.Body = new FragmentedStream(((MemoryStream)context.Request.Body).ToArray(), 7);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 413 && probe.Calls == 0);
});
await Check("exact-body-boundary-accepts-valid-json", async () =>
{
    var probe = new Probe();
    const string json = "{\"tenant\":\"A\",\"id\":1}";
    var context = Context(json.PadRight(OperationHttpAdapter.MaximumBodyBytes), probe: probe);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 200 && probe.Calls == 1);
});
foreach (var contentType in new[] { "text/plain", "application/json; charset=utf-16", "broken" })
    await Check("unsupported-content-type-" + contentType, async () =>
    {
        var context = Context();
        context.Request.ContentType = contentType;
        await OperationHttpAdapter.ExecuteAsync(context, binding);
        Assert(context.Response.StatusCode == 415 && context.Request.Body.Position == 0);
    });
await Check("encoded-body-is-not-implicitly-decompressed", async () =>
{
    var context = Context(); context.Request.Headers.ContentEncoding = "gzip";
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 415);
});
await Check("wrong-method-denies-before-body-read", async () =>
{
    var context = Context(); context.Request.Method = "GET";
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 405 && context.Response.Headers.Allow == "POST" && context.Request.Body.Position == 0);
});
await Check("denial-has-generic-problem-and-no-owner-detail", async () =>
{
    var probe = new Probe { ResultError = new OperationError("access.denied", "secret tenant B owns resource") };
    var context = Context(probe: probe);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 403 && Body(context).Contains("Access denied.") && !Body(context).Contains("secret"));
});
await Check("capacity-error-is-generic-service-unavailable", async () =>
{
    var probe = new Probe
    {
        ResultError = new OperationError(OperationConcurrencyBudget.CapacityExceededCode, "private ceiling and queue details")
    };
    var context = Context(probe: probe);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    using var json = JsonDocument.Parse(Body(context));
    Assert(context.Response.StatusCode == 503 && json.RootElement.GetProperty("status").GetInt32() == 503);
    Assert(json.RootElement.GetProperty("code").GetString() == OperationConcurrencyBudget.CapacityExceededCode);
    Assert(!Body(context).Contains("private"));
    Assert(!context.Response.Headers.ContainsKey("Retry-After"));
});
await Check("intentional-business-errors-have-explicit-status", async () =>
{
    foreach (var (code, status) in new[] { ("resource.not_found", 404), ("resource.conflict", 409), ("catalog.failure", 422), ("validation.failed", 400) })
    {
        var context = Context(probe: new Probe { ResultError = new OperationError(code, "Safe business message") });
        await OperationHttpAdapter.ExecuteAsync(context, binding);
        Assert(context.Response.StatusCode == status && Body(context).Contains(code));
    }
});
await Check("audit-read-timeout-error-is-generic-gateway-timeout", async () =>
{
    var context = Context(probe: new Probe { ResultError = new(TransportErrors.AuditReadTimeoutCode, "private database detail") });
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    using var json = JsonDocument.Parse(Body(context));
    Assert(context.Response.StatusCode == 504 && json.RootElement.GetProperty("status").GetInt32() == 504);
    Assert(json.RootElement.GetProperty("code").GetString() == TransportErrors.AuditReadTimeoutCode);
    Assert(Body(context).Contains("The audit read deadline expired.") && !Body(context).Contains("private"));
});
await Check("unexpected-fault-is-safe-internal-error", async () =>
{
    var context = Context(probe: new Probe { Fault = new InvalidOperationException("private infrastructure detail") });
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 500 && Body(context).Contains("internal.error") && !Body(context).Contains("private"));
});
await Check("registered-cleanup-fault-is-observed-before-http-problem", async () =>
{
    var watchdog = TimeSpan.FromSeconds(15);
    const string successLabel = "unpublished handler success";
    const string faultDetail = "private registered cleanup fault";
    var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var completions = new ConcurrentQueue<(int Order, OperationDispatchCompletion Record)>();
    var factoryCalls = 0;
    var disposalAttempts = 0;
    var order = 0;
    var faultOrder = 0;
    var firstWriteOrder = 0;

    var registry = new OperationRegistryBuilder().Register<Input, Output>(binding.OperationId, () =>
    {
        Interlocked.Increment(ref factoryCalls);
        return new CleanupFaultHandler(successLabel, async () =>
        {
            Interlocked.Increment(ref disposalAttempts);
            disposing.TrySetResult();
            await releaseDisposal.Task.WaitAsync(watchdog);
            faultOrder = Interlocked.Increment(ref order);
            throw new InvalidOperationException(faultDetail);
        });
    }).Build();
    var dispatcher = new OperationDispatcher(registry,
        record => completions.Enqueue((Interlocked.Increment(ref order), record)));
    using var services = new ServiceCollection().AddSingleton<ITransportOperationDispatcher>(
        new CoreDispatchBridge(dispatcher)).BuildServiceProvider();
    var context = Context();
    context.RequestServices = services;
    using var requestBody = context.Request.Body;
    using var originalResponseBody = context.Response.Body;
    using var responseBody = new ResponseWriteProbe(() =>
        Interlocked.CompareExchange(ref firstWriteOrder, Interlocked.Increment(ref order), 0));
    context.Response.Body = responseBody;

    var execution = OperationHttpAdapter.ExecuteAsync(context, binding);
    try
    {
        await disposing.Task.WaitAsync(watchdog);
        Assert(completions.IsEmpty, "No completion may be observed while disposal is held.");
        Assert(!execution.IsCompleted && context.Response.ContentType is null &&
            responseBody.WriteAttempts == 0 && responseBody.Length == 0,
            "HTTP must not respond or attempt a body write while disposal is held.");
    }
    finally
    {
        releaseDisposal.TrySetResult();
        await execution.WaitAsync(watchdog);
    }

    Assert(factoryCalls == 1 && disposalAttempts == 1, "Expected one factory call and one disposal attempt.");
    var observed = completions.ToArray();
    Assert(observed.Length == 1 && observed[0].Record.Outcome == OperationDispatchOutcome.Fault,
        "Expected exactly one Fault completion from registered dispatch.");
    Assert(faultOrder > 0 && faultOrder < observed[0].Order && observed[0].Order < firstWriteOrder,
        "The disposal fault must precede completion observation, which must precede the first body write.");
    AssertProblem(context, StatusCodes.Status500InternalServerError, "internal.error", "An internal error occurred.");
    var body = Body(context);
    Assert(!body.Contains(successLabel, StringComparison.Ordinal) && !body.Contains(faultDetail, StringComparison.Ordinal), body);
});
await Check("trusted-validator-fault-is-not-client-validation-error", async () =>
{
    var probe = new Probe();
    var context = Context(probe: probe);
    var faultyBinding = new OperationBinding<Input, Output>("catalog.get", _ => throw new InvalidOperationException("private validator fault"));
    await OperationHttpAdapter.ExecuteAsync(context, faultyBinding);
    Assert(context.Response.StatusCode == 500 && probe.Calls == 0 && !Body(context).Contains("private"));
});
await Check("unrelated-operation-cancelled-is-infrastructure-fault", async () =>
{
    var context = Context(probe: new Probe { Fault = new OperationCanceledException("private timeout") });
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 500 && Body(context).Contains("internal.error"));
});
await Check("missing-dispatcher-is-safe-server-configuration-fault", async () =>
{
    var context = Context();
    context.RequestServices = new ServiceCollection().BuildServiceProvider();
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 500 && !Body(context).Contains("Service"));
});
await Check("request-cancellation-token-reaches-dispatch-and-propagates", async () =>
{
    using var source = new CancellationTokenSource();
    var probe = new Probe { DuringCall = () => source.Cancel() };
    var context = Context(probe: probe); context.RequestAborted = source.Token;
    try { await OperationHttpAdapter.ExecuteAsync(context, binding); throw new Exception("cancellation swallowed"); }
    catch (OperationCanceledException) { }
    Assert(probe.LastToken == source.Token && probe.Calls == 1 && Body(context) == "");
});
await Check("caller-abort-suppresses-late-success-without-response", async () =>
{
    var watchdog = TimeSpan.FromSeconds(15); // Bounds a hung fixture; it does not drive caller cancellation.
    using var caller = new CancellationTokenSource();
    var dispatcher = new LateSuccessDispatcher();
    using var services = new ServiceCollection().AddSingleton<ITransportOperationDispatcher>(dispatcher).BuildServiceProvider();
    var context = Context();
    context.RequestServices = services;
    context.RequestAborted = caller.Token;
    using var requestBody = context.Request.Body;
    using var originalResponseBody = context.Response.Body;
    using var responseBody = new ResponseWriteProbe();
    context.Response.Body = responseBody;

    var execution = OperationHttpAdapter.ExecuteAsync(context, binding);
    try
    {
        var token = await dispatcher.Entered.Task.WaitAsync(watchdog);
        Assert(token == caller.Token && !token.IsCancellationRequested && !execution.IsCompleted,
            "Dispatch must be pending with the live caller token before abort.");
        caller.Cancel();
        dispatcher.Release();

        try { await execution.WaitAsync(watchdog); throw new InvalidOperationException("Caller cancellation was swallowed."); }
        catch (OperationCanceledException error) { Assert(error.CancellationToken == caller.Token, "Expected the original caller token."); }
        Assert(dispatcher.Calls == 1 && dispatcher.Completion.IsCompletedSuccessfully, "Dispatch must return normally exactly once.");
        Assert(context.Response.ContentType is null && responseBody.WriteAttempts == 0 && responseBody.Length == 0,
            "The adapter must not set a content type or attempt to write a response after caller abort.");
    }
    finally
    {
        dispatcher.Release();
        try { await Task.WhenAll(execution, dispatcher.Completion).WaitAsync(watchdog); }
        catch (OperationCanceledException error) when (caller.IsCancellationRequested && error.CancellationToken == caller.Token) { }
    }
});
await Check("pre-cancelled-request-does-zero-work", async () =>
{
    using var source = new CancellationTokenSource(); source.Cancel();
    var probe = new Probe(); var context = Context(probe: probe); context.RequestAborted = source.Token;
    try { await OperationHttpAdapter.ExecuteAsync(context, binding); throw new Exception("cancellation swallowed"); }
    catch (OperationCanceledException) { }
    Assert(probe.Calls == 0 && context.Request.Body.Position == 0);
});
await Check("cancellation-during-body-read-does-no-dispatch", async () =>
{
    using var source = new CancellationTokenSource();
    var probe = new Probe(); var context = Context(probe: probe); context.RequestAborted = source.Token;
    context.Request.Body = new CancelDuringReadStream(source);
    try { await OperationHttpAdapter.ExecuteAsync(context, binding); throw new Exception("cancellation swallowed"); }
    catch (OperationCanceledException) { }
    Assert(probe.Calls == 0 && Body(context) == "");
});
await Check("mapping-is-lazy-and-requires-authorization-metadata", async () =>
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    builder.Services.AddAuthorization();
    await using var app = builder.Build();
    var mappings = (IEndpointRouteBuilder)app;
    Assert(mappings.DataSources.Sum(source => source.Endpoints.Count) == 0);
    app.MapOperation("/api/catalog/get", binding);
    var endpoint = mappings.DataSources.SelectMany(source => source.Endpoints).Single();
    Assert(endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null);
    Assert(endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.SequenceEqual(["POST"]) == true);
    Assert(!app.Services.GetServices<ITransportOperationDispatcher>().Any());
});

const string deadlineCode = "operation.deadline_exceeded";
var deadlineError = new OperationError(deadlineCode, "private operation timing details");
await Check("operation-deadline-status-is-gateway-timeout", () =>
{
    Assert(OperationHttpAdapter.ErrorStatusCode(deadlineError) == StatusCodes.Status504GatewayTimeout);
    return Task.CompletedTask;
});
await Check("operation-deadline-client-error-replaces-private-message", () =>
{
    var error = TransportErrors.ForClient(deadlineError);
    Assert(error.Code == deadlineCode && error.Message == "The operation deadline expired.");
    return Task.CompletedTask;
});
await Check("operation-deadline-request-returns-redacted-504-problem", async () =>
{
    var probe = new Probe { ResultError = deadlineError };
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Services.AddAuthorization();
    builder.Services.AddSingleton<ITransportOperationDispatcher>(probe);
    await using var app = builder.Build();
    // Trusted fixture principal, not a protocol authentication proof.
    app.Use(async (http, next) =>
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity([], "fixture"));
        await next(http);
    });
    app.UseAuthorization();
    app.MapOperation("/deadline", binding);
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
    using var response = await client.PostAsJsonAsync("/deadline", new Input("A", 1));
    var body = await response.Content.ReadAsStringAsync();
    Assert(response.StatusCode == HttpStatusCode.GatewayTimeout && probe.Calls == 1, $"{response.StatusCode}: {body}");
    Assert(response.Content.Headers.ContentType?.MediaType == "application/problem+json");
    using var problem = JsonDocument.Parse(body);
    Assert(problem.RootElement.GetProperty("status").GetInt32() == 504 &&
        problem.RootElement.GetProperty("code").GetString() == deadlineCode &&
        problem.RootElement.GetProperty("title").GetString() == "The operation deadline expired." &&
        !body.Contains("private"), body);
    await app.StopAsync();
});

await Check("cooperative-operation-deadline-joins-handler-cleanup-before-returning-504", () =>
    CheckCooperativeDeadlineAsync(expire: true));
await Check("caller-abort-through-operation-deadline-propagates-original-token-without-response", () =>
    CheckCooperativeDeadlineAsync(expire: false));
await Check("operation-deadline-keeps-http-capacity-until-cleanup-and-allows-a-fresh-request", () =>
    CheckCooperativeDeadlineAsync(expire: true, useBudget: true));
await Check("operation-deadline-during-http-cleanup-preserves-success", async () =>
{
    var watchdog = TimeSpan.FromSeconds(15);
    using var caller = new CancellationTokenSource();
    var clock = new ManualDeadlineClock();
    var deadline = new OperationDeadline(TimeSpan.FromMinutes(1), clock);
    var handler = new GatedSuccessHandler(watchdog);
    var registry = new OperationRegistryBuilder()
        .Register<Input, Output>(binding.OperationId, () => handler).Build();
    using var services = new ServiceCollection().AddSingleton<ITransportOperationDispatcher>(
        new DeadlineBridge(new OperationDispatcher(registry), deadline, budget: null)).BuildServiceProvider();

    var context = Context();
    context.RequestServices = services;
    context.RequestAborted = caller.Token;
    using var requestBody = context.Request.Body;
    using var originalResponseBody = context.Response.Body;
    using var responseBody = new CleanupCheckedResponse(() => handler.Disposals == 1);
    context.Response.Body = responseBody;

    var execution = OperationHttpAdapter.ExecuteAsync(context, binding);
    try
    {
        // Core only enters disposal after the handler has returned its typed success.
        var linked = await handler.Disposing.Task.WaitAsync(watchdog);
        Assert(linked.CanBeCanceled && linked != context.RequestAborted && !linked.IsCancellationRequested,
            "Disposal must start with a live linked operation token.");
        clock.Expire();
        Assert(linked.IsCancellationRequested, "The private timer must cancel the linked operation token during disposal.");
        Assert(context.RequestAborted == caller.Token && !context.RequestAborted.IsCancellationRequested,
            "Private expiry must leave the original HTTP request-abort token live.");
        Assert(handler.Disposals == 0 && !execution.IsCompleted && context.Response.ContentType is null &&
            responseBody.WriteAttempts == 0 && responseBody.Length == 0,
            "The adapter must not finish, set a content type, or attempt to write a response while disposal is held.");
    }
    finally
    {
        handler.ReleaseDisposal.TrySetResult();
        await execution.WaitAsync(watchdog);
    }

    Assert(handler.Disposals == 1, "Exactly one owned handler disposal must complete.");
    Assert(context.Response.StatusCode == StatusCodes.Status200OK &&
        context.Response.ContentType == "application/json; charset=utf-8" && Body(context) == "{\"label\":\"success before expiry\"}",
        $"Expected the original success, got {context.Response.StatusCode}: {Body(context)}");
});

async Task CheckCooperativeDeadlineAsync(bool expire, bool useBudget = false)
{
    var watchdog = TimeSpan.FromSeconds(15); // Fail a hung test; never drives cancellation on the success path.
    using var caller = new CancellationTokenSource();
    using var followupCaller = new CancellationTokenSource();
    var clock = new ManualDeadlineClock();
    var deadline = new OperationDeadline(TimeSpan.FromMinutes(1), clock);
    var budget = useBudget ? new OperationConcurrencyBudget(1) : null;
    var probe = new CooperativeDeadlineProbe();
    var registry = new OperationRegistryBuilder()
        .Register<Input, Output>(binding.OperationId, probe.CreateHandler).Build();
    using var services = new ServiceCollection().AddSingleton<ITransportOperationDispatcher>(
        new DeadlineBridge(new OperationDispatcher(registry), deadline, budget)).BuildServiceProvider();

    async Task InvokeFollowupAsync(string json, Action<DefaultHttpContext> verify)
    {
        var followupContext = Context(json);
        followupContext.RequestServices = services;
        followupContext.RequestAborted = followupCaller.Token;
        using var followupRequest = followupContext.Request.Body;
        using var followupResponse = followupContext.Response.Body;
        await OperationHttpAdapter.ExecuteAsync(followupContext, binding);
        verify(followupContext);
    }

    var context = Context();
    context.RequestServices = services;
    context.RequestAborted = caller.Token;
    using var requestBody = context.Request.Body;
    using var originalResponseBody = context.Response.Body;
    using var responseBody = new CleanupCheckedResponse(() => probe.Disposals == 1);
    context.Response.Body = responseBody;
    var execution = OperationHttpAdapter.ExecuteAsync(context, binding);
    Task? followup = null;
    try
    {
        var (input, operationContext, linked) = await probe.Entered.Task.WaitAsync(watchdog);
        Assert(input == new Input("A", 1) && operationContext.CorrelationId == context.TraceIdentifier);
        Assert(linked.CanBeCanceled && linked != caller.Token && !linked.IsCancellationRequested,
            "The handler must enter with a live linked token, not the request-abort token.");

        if (expire) clock.Expire();
        else caller.Cancel();

        await probe.Disposing.Task.WaitAsync(watchdog);
        Assert(linked.IsCancellationRequested && probe.ObservedCancellation == linked,
            "The handler did not observe cancellation of its linked token.");
        Assert(caller.IsCancellationRequested == !expire, "Deadline expiry must not abort the HTTP caller.");
        Assert(!execution.IsCompleted && Body(context) == "", "The response must wait for owned cleanup.");

        if (budget is not null)
        {
            Assert(budget.GetSnapshot().ActiveOperations == 1, "Expiry must not release the slot during disposal.");
            followup = InvokeFollowupAsync("{\"tenant\":\"A\",\"id\":2}", overloaded =>
            {
                AssertProblem(overloaded, StatusCodes.Status503ServiceUnavailable,
                    OperationConcurrencyBudget.CapacityExceededCode, "Operation capacity is temporarily unavailable.");
                Assert(!overloaded.Response.Headers.ContainsKey("Retry-After"));
            });
            await followup.WaitAsync(watchdog);
            Assert(probe.Creations == 1 && probe.Disposals == 0, "Rejection must not create a handler or release cleanup.");
            Assert(!execution.IsCompleted && Body(context) == "", "The expired request must still be waiting for cleanup.");
        }
        probe.ReleaseDisposal.SetResult();

        if (expire)
        {
            await execution.WaitAsync(watchdog);
            AssertProblem(context, StatusCodes.Status504GatewayTimeout, deadlineCode, "The operation deadline expired.");
        }
        else
        {
            try { await execution.WaitAsync(watchdog); throw new InvalidOperationException("Caller cancellation was swallowed."); }
            catch (OperationCanceledException error) { Assert(error.CancellationToken == caller.Token); }
            Assert(context.Response.StatusCode != StatusCodes.Status504GatewayTimeout && context.Response.ContentType is null && Body(context) == "");
        }
        Assert(probe.Disposals == 1, "Exactly one owned handler must be disposed.");

        if (budget is not null)
        {
            Assert(budget.GetSnapshot().ActiveOperations == 0 && !caller.IsCancellationRequested);
            followup = InvokeFollowupAsync("{\"tenant\":\"A\",\"id\":3}", fresh =>
                Assert(fresh.Response.StatusCode == StatusCodes.Status200OK && Body(fresh) == "{\"label\":\"allowed\"}", Body(fresh)));
            await followup.WaitAsync(watchdog);
            var (freshInput, freshToken) = probe.FreshInvocation;
            Assert(freshInput == new Input("A", 3) && freshToken.CanBeCanceled && !freshToken.IsCancellationRequested &&
                freshToken != linked && freshToken != followupCaller.Token,
                "Readmission must dispatch the new input with its own live deadline token.");
            Assert(probe.Creations == 2 && probe.Disposals == 2 && budget.GetSnapshot().ActiveOperations == 0,
                "Readmission must create and dispose one new handler and return the slot.");
        }
    }
    finally
    {
        probe.ReleaseDisposal.TrySetResult();
        if (!execution.IsCompleted || followup is { IsCompleted: false })
        {
            try
            {
                await Task.WhenAll(caller.CancelAsync(), followupCaller.CancelAsync(), execution, followup ?? Task.CompletedTask)
                    .WaitAsync(watchdog);
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
        }
    }
}

void AssertProblem(DefaultHttpContext context, int status, string code, string title)
{
    var body = Body(context);
    Assert(context.Response.StatusCode == status && context.Response.ContentType == "application/problem+json; charset=utf-8", body);
    using var problem = JsonDocument.Parse(body);
    var root = problem.RootElement;
    Assert(root.GetProperty("status").GetInt32() == status && root.GetProperty("code").GetString() == code &&
        root.GetProperty("title").GetString() == title && root.GetProperty("type").GetString() == "about:blank" &&
        root.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(new[] { "code", "status", "title", "type" }) &&
        !body.Contains("private"), body);
}

await Check("schema-uses-adapter-camelcase-required-and-strict-member-policy", () =>
{
    var schema = OperationHttpAdapter.ExportJsonSchema<Input>();
    var properties = schema["properties"]!.AsObject();
    Assert(properties.ContainsKey("tenant") && properties.ContainsKey("id") && !properties.ContainsKey("Tenant"));
    Assert(properties["id"]!["type"]!.GetValue<string>() == "integer");
    Assert(schema["additionalProperties"]!.GetValue<bool>() == false);
    Assert(schema["required"]!.AsArray().Select(x => x!.GetValue<string>()).Order().SequenceEqual(new[] { "id", "tenant" }));
    return Task.CompletedTask;
});
await Check("schema-result-mutation-cannot-change-future-schema-or-wire-policy", async () =>
{
    var mutated = OperationHttpAdapter.ExportJsonSchema<Input>();
    mutated["properties"]!.AsObject().Remove("id"); mutated["additionalProperties"] = true;
    var fresh = OperationHttpAdapter.ExportJsonSchema<Input>();
    Assert(fresh["properties"]!["id"] is not null && fresh["additionalProperties"]!.GetValue<bool>() == false);
    var probe = new Probe(); var context = Context("{\"tenant\":\"A\",\"id\":1,\"extra\":true}", probe: probe);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 400 && probe.Calls == 0);
});
await Check("schema-nullability-required-and-nested-array-shapes-are-derived", () =>
{
    var schema = OperationHttpAdapter.ExportJsonSchema<SchemaShape>();
    var properties = schema["properties"]!.AsObject();
    var nullable = properties["optional"]!["type"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
    Assert(nullable.Contains("string") && nullable.Contains("null"));
    Assert(schema["required"]!.AsArray().Any(x => x!.GetValue<string>() == "optional"));
    Assert(properties["entries"]!["items"]!["properties"]!["amount"]!["type"]!.GetValue<string>() == "integer");
    return Task.CompletedTask;
});
await Check("schema-recursive-references-resolve-within-detached-document", () =>
{
    var schema = OperationHttpAdapter.ExportJsonSchema<SchemaRecursive>();
    var references = 0;
    void Walk(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonObject obj)
            foreach (var pair in obj)
            {
                if (pair.Key == "$ref")
                {
                    var path = pair.Value!.GetValue<string>(); Assert(path.StartsWith('#'));
                    System.Text.Json.Nodes.JsonNode? target = schema;
                    foreach (var part in path[1..].Split('/', StringSplitOptions.RemoveEmptyEntries))
                        target = target![part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)];
                    Assert(target is not null); references++;
                }
                Walk(pair.Value);
            }
        else if (node is System.Text.Json.Nodes.JsonArray array) foreach (var item in array) Walk(item);
    }
    Walk(schema); Assert(references > 0); return Task.CompletedTask;
});
await Check("concurrent-schema-export-does-not-mutate-request-response-serialization", async () =>
{
    using var start = new Barrier(4);
    var threads = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
    var workers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
    {
        threads.TryAdd(Environment.CurrentManagedThreadId, 0);
        for (var iteration = 0; iteration < 8; iteration++)
        {
            Assert(start.SignalAndWait(TimeSpan.FromSeconds(30)), "Parallel schema workers did not rendezvous.");
            var schema = OperationHttpAdapter.ExportJsonSchema<Input>(); schema["description"] = "caller-owned";
            var probe = new Probe(); var context = Context(probe: probe);
            OperationHttpAdapter.ExecuteAsync(context, binding).GetAwaiter().GetResult();
            Assert(context.Response.StatusCode == 200 && probe.Calls == 1 && Body(context) == "{\"label\":\"allowed\"}");
        }
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
    await Task.WhenAll(workers); Assert(threads.Count == 4);
});
await Check("error-schema-describes-actual-problem-envelope-without-policy-mutation", async () =>
{
    var schema = OperationHttpAdapter.ExportErrorJsonSchema();
    var properties = schema["properties"]!.AsObject();
    Assert(properties.Select(x => x.Key).Order().SequenceEqual(new[] { "code", "status", "title", "type" }));
    Assert(properties["status"]!["type"]!.GetValue<string>() == "integer");
    properties.Remove("code");
    Assert(OperationHttpAdapter.ExportErrorJsonSchema()["properties"]!["code"] is not null);
    var probe = new Probe { ResultError = new("resource.conflict", "Do not expose business details") };
    var context = Context(probe: probe); await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 409 && context.Response.ContentType!.StartsWith("application/problem+json", StringComparison.Ordinal));
    using var body = JsonDocument.Parse(Body(context));
    Assert(body.RootElement.GetProperty("type").GetString() == "about:blank"
        && body.RootElement.GetProperty("status").GetInt32() == 409 && body.RootElement.GetProperty("code").GetString() == "resource.conflict");
    Assert(body.RootElement.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(new[] { "code", "status", "title", "type" }));
});
await Check("response-schema-preserves-root-null-supported-by-actual-success-serialization", async () =>
{
    var schema = OperationHttpAdapter.ExportJsonSchema<Output>();
    Assert(schema["type"]!.AsArray().Any(x => x!.GetValue<string>() == "null"));
    var probe = new Probe { NullResult = true }; var context = Context(probe: probe);
    await OperationHttpAdapter.ExecuteAsync(context, binding);
    Assert(context.Response.StatusCode == 200 && probe.Calls == 1 && Body(context) == "null");
});

// Rate budgets use ASP.NET's built-in rate limiter on the mapped endpoint; the adapter adds no limiter of its own.
const string ratePolicy = "operation-rate";
async Task<(WebApplication App, HttpClient Client)> StartRateLimitedAsync(Probe probe, StrongBox<int> resolutions,
    Action<RateLimiterOptions> limiter)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Services.AddAuthorization();
    // Transient registration counts every dispatcher resolution made by the adapter.
    builder.Services.AddTransient<ITransportOperationDispatcher>(_ => { Interlocked.Increment(ref resolutions.Value); return probe; });
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        limiter(options);
    });
    var app = builder.Build();
    // Trusted fixture principal standing in for host authentication; not a protocol proof.
    app.Use(async (http, next) =>
    {
        var user = http.Request.Headers["X-Fixture-User"].ToString();
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user.Length == 0 ? "alice" : user)], "fixture"));
        await next(http);
    });
    app.UseAuthorization();
    app.UseRateLimiter();
    app.MapOperation("/rated", binding).RequireRateLimiting(ratePolicy);
    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    return (app, new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) });
}
Task<HttpResponseMessage> PostRated(HttpClient client, string json, params (string Name, string Value)[] headers)
{
    var message = new HttpRequestMessage(HttpMethod.Post, "/rated") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    foreach (var (name, value) in headers) message.Headers.TryAddWithoutValidation(name, value);
    return client.SendAsync(message);
}
void SingleWindow(FixedWindowRateLimiterOptions window)
{
    // One permit per hour: the test never depends on window timing.
    window.PermitLimit = 1;
    window.Window = TimeSpan.FromHours(1);
    window.QueueLimit = 0;
}

await Check("rate-limited-mapping-keeps-authorization-and-adds-only-limiter-metadata", async () =>
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    builder.Services.AddAuthorization();
    var resolutions = 0;
    builder.Services.AddTransient<ITransportOperationDispatcher>(_ => { resolutions++; return new Probe(); });
    builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter(ratePolicy, SingleWindow));
    await using var app = builder.Build();
    app.MapOperation("/rated", binding).RequireRateLimiting(ratePolicy);
    var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).Single();
    Assert(endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null, "Authorization metadata must remain.");
    Assert(endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == ratePolicy);
    Assert(endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.SequenceEqual(["POST"]) == true);
    Assert(resolutions == 0, "Mapping and endpoint enumeration must not resolve a dispatcher.");
});

await Check("rate-limit-rejection-returns-429-before-body-validation-and-dispatch", async () =>
{
    var probe = new Probe();
    var resolutions = new StrongBox<int>();
    var (app, client) = await StartRateLimitedAsync(probe, resolutions,
        options => options.AddFixedWindowLimiter(ratePolicy, SingleWindow));
    await using (app)
    using (client)
    {
        using var admitted = await PostRated(client, "{\"tenant\":\"A\",\"id\":1}");
        Assert(admitted.StatusCode == HttpStatusCode.OK && probe.Calls == 1, "First request: " + admitted.StatusCode);
        // Invalid JSON would be a 400 if the adapter ran; a 429 shows the limiter rejected first.
        using var invalid = await PostRated(client, "not-json");
        Assert(invalid.StatusCode == HttpStatusCode.TooManyRequests, "Rejected invalid request: " + invalid.StatusCode);
        using var valid = await PostRated(client, "{\"tenant\":\"A\",\"id\":2}");
        var body = await valid.Content.ReadAsStringAsync();
        // The empty body is ASP.NET's default rejection (no OnRejected), not an adapter problem envelope.
        Assert(valid.StatusCode == HttpStatusCode.TooManyRequests && body.Length == 0, $"Rejected valid request: {valid.StatusCode} {body}");
        Assert(probe.Calls == 1 && probe.LastInput == new Input("A", 1), "Rejected requests must not dispatch.");
        // Only the rejected valid request proves this: admitted invalid JSON would also fail before resolution.
        Assert(Volatile.Read(ref resolutions.Value) == 1, "Rejected requests must not resolve the dispatcher: " + resolutions.Value);
        await app.StopAsync();
    }
});

// A sample host policy, not Engine behavior: it shows a principal-keyed partition composing with MapOperation.
await Check("sample-principal-partition-policy-ignores-caller-headers", async () =>
{
    var probe = new Probe();
    var partitions = new ConcurrentQueue<string>();
    var (app, client) = await StartRateLimitedAsync(probe, new StrongBox<int>(), options => options.AddPolicy(ratePolicy, http =>
    {
        // Partition by the host-authenticated principal; tenant and user headers are caller input, not authority.
        var key = http.User.Identity?.IsAuthenticated == true ? http.User.Identity.Name ?? "" : "";
        partitions.Enqueue(key);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ =>
        {
            var window = new FixedWindowRateLimiterOptions();
            SingleWindow(window);
            return window;
        });
    }));
    await using (app)
    using (client)
    {
        using var alice = await PostRated(client, "{\"tenant\":\"A\",\"id\":1}");
        using var spoofed = await PostRated(client, "{\"tenant\":\"B\",\"id\":1}", ("X-Tenant", "B"), ("X-User", "bob"), ("X-Correlation-ID", "fresh"));
        using var bob = await PostRated(client, "{\"tenant\":\"B\",\"id\":1}", ("X-Fixture-User", "bob"));
        Assert(alice.StatusCode == HttpStatusCode.OK && spoofed.StatusCode == HttpStatusCode.TooManyRequests &&
            bob.StatusCode == HttpStatusCode.OK, $"{alice.StatusCode}/{spoofed.StatusCode}/{bob.StatusCode}");
        Assert(probe.Calls == 2, "Only the two admitted principals dispatch: " + probe.Calls);
        // ASP.NET may evaluate the partition more than once per request; only the set of keys is contractual.
        Assert(partitions.Distinct().Order(StringComparer.Ordinal).SequenceEqual(["alice", "bob"]),
            "Partition keys: " + string.Join(",", partitions));
        await app.StopAsync();
    }
});

const string callerTraceId = "0af7651916cd43dd8448eb211c80319c";
const string callerTraceParent = "00-" + callerTraceId + "-b7ad6b7169203331-01";
async Task<IngressObservation> ObserveIngressAsync(bool localRoot)
{
    var completions = new ConcurrentQueue<OperationDispatchCompletion>();
    IngressObservation? seen = null;
    var registry = new OperationRegistryBuilder().Register<Input, Output>(binding.OperationId, () => new IngressHandler(() =>
    {
        var current = Activity.Current;
        seen = current is null ? null : new IngressObservation(current.TraceId.ToHexString(), current.ParentSpanId,
            current.HasRemoteParent, current.TraceStateString, current.Baggage.Count(), null, false);
    })).Build();
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Services.AddSingleton<ITransportOperationDispatcher>(new CoreDispatchBridge(new OperationDispatcher(registry, completions.Enqueue)));
    // The host registers the ingress propagator; ASP.NET hosting extracts the request parent through it.
    if (localRoot) builder.Services.AddSingleton<DistributedContextPropagator>(new LocalRootIngressPropagator());
    builder.Services.AddAuthorization();
    await using var app = builder.Build();
    // Trusted fixture principal standing in for host authentication; not a protocol proof.
    app.Use(async (http, next) =>
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "fixture"));
        await next(http);
    });
    app.UseAuthorization();
    app.MapOperation("/traced", binding);
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await app.StartAsync(startup.Token);
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    // No client-side propagation: the only trace headers are the explicit caller-supplied ones below.
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, ActivityHeadersPropagator = null })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
    using var request = new HttpRequestMessage(HttpMethod.Post, "/traced")
        { Content = new StringContent("{\"tenant\":\"A\",\"id\":1}", Encoding.UTF8, "application/json") };
    request.Headers.TryAddWithoutValidation("traceparent", callerTraceParent);
    request.Headers.TryAddWithoutValidation("tracestate", "vendor=private");
    request.Headers.TryAddWithoutValidation("baggage", "private-key=private-value");
    request.Headers.TryAddWithoutValidation("Request-Id", "|private.1.");
    request.Headers.TryAddWithoutValidation("Correlation-Context", "private-key=private-value");
    using var response = await client.SendAsync(request);
    Assert(response.StatusCode == HttpStatusCode.OK, "Traced request: " + response.StatusCode);
    var echoed = response.Headers.Contains("traceparent") || response.Headers.Contains("tracestate");
    var completion = completions.Single();
    Assert(seen is not null, "The handler must observe the request activity.");
    return seen! with { CompletionTraceId = completion.TraceId?.ToHexString(), Echoed = echoed };
}

await Check("local-root-ingress-propagator-ignores-caller-trace-context-on-mapped-operation", async () =>
{
    using var listener = new ActivityListener
    {
        ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };
    ActivitySource.AddActivityListener(listener);
    // Control: the default hosting propagator adopts the caller's trace, so the check can detect adoption.
    var control = await ObserveIngressAsync(localRoot: false);
    Assert(control.TraceId == callerTraceId && control.HasRemoteParent && control.CompletionTraceId == callerTraceId,
        "Control host did not adopt the caller trace: " + control);
    var guarded = await ObserveIngressAsync(localRoot: true);
    Assert(guarded.TraceId != callerTraceId && guarded.TraceId != new string('0', 32), "Guarded host adopted the caller trace: " + guarded);
    Assert(guarded.ParentSpanId == default && !guarded.HasRemoteParent && guarded.TraceState is null && guarded.BaggageCount == 0,
        "Guarded host kept caller parent, state or baggage: " + guarded);
    // Core captures the local root, so completion IDs are not caller-chosen.
    Assert(guarded.CompletionTraceId == guarded.TraceId, "Completion trace: " + guarded.CompletionTraceId);
    // Regression guard only: ASP.NET does not write these response headers today, so no control can show the detector firing.
    Assert(!control.Echoed && !guarded.Echoed, "Trace context must not be echoed in the response.");
});

string PeerTraceParent(string flags) =>
    $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-{flags}";

HttpClient PeerClient(PeerPki pki, X509Certificate2? certificate, Version version)
{
    var handler = new SocketsHttpHandler
    {
        UseProxy = false,
        // No client-side propagation: the only trace headers are the explicit caller-supplied ones.
        ActivityHeadersPropagator = null,
        MaxConnectionsPerServer = 1,
        PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
    };
    var serverThumb = PeerPki.Thumb(pki.Server);
    handler.SslOptions.RemoteCertificateValidationCallback = (_, server, _, _) => server is X509Certificate2 x && PeerPki.Thumb(x) == serverThumb;
    if (certificate is not null)
    {
        handler.SslOptions.ClientCertificates = [certificate];
        handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate;
    }
    return new HttpClient(handler)
    {
        DefaultRequestVersion = version,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        Timeout = TimeSpan.FromSeconds(15),
    };
}

HttpRequestMessage PeerRequest(Uri baseUri, int id, string traceparent)
{
    var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/peer"))
        { Content = new StringContent("{\"tenant\":\"A\",\"id\":" + id + "}", Encoding.UTF8, "application/json") };
    request.Headers.TryAddWithoutValidation("x-fixture-id", id.ToString());
    request.Headers.TryAddWithoutValidation("traceparent", traceparent);
    return request;
}

async Task<int> PeerRawHttp11Async(Uri baseUri, PeerPki pki, X509Certificate2 certificate, int id, string[] traceparents)
{
    using var tcp = new System.Net.Sockets.TcpClient();
    await tcp.ConnectAsync(baseUri.Host, baseUri.Port).WaitAsync(TimeSpan.FromSeconds(15));
    await using var tls = new SslStream(tcp.GetStream());
    var serverThumb = PeerPki.Thumb(pki.Server);
    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
    {
        TargetHost = "localhost",
        ClientCertificates = [certificate],
        LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
        RemoteCertificateValidationCallback = (_, server, _, _) => server is X509Certificate2 x && PeerPki.Thumb(x) == serverThumb,
        ApplicationProtocols = [SslApplicationProtocol.Http11],
    }).WaitAsync(TimeSpan.FromSeconds(15));
    var body = "{\"tenant\":\"A\",\"id\":" + id + "}";
    var request = new StringBuilder()
        .Append("POST /peer HTTP/1.1\r\nHost: ").Append(baseUri.Authority)
        .Append("\r\nContent-Type: application/json\r\nContent-Length: ").Append(Encoding.UTF8.GetByteCount(body))
        .Append("\r\nConnection: close\r\nx-fixture-id: ").Append(id).Append("\r\n");
    // Separate header fields, which HttpClient would fold into one comma-joined line.
    foreach (var value in traceparents) request.Append("traceparent: ").Append(value).Append("\r\n");
    request.Append("\r\n").Append(body);
    await tls.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()));
    using var reader = new StreamReader(tls, Encoding.ASCII);
    var statusLine = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) ?? "";
    return int.Parse(statusLine.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
}

// ADR-0056 mechanism B: trusted-peer trace continuation over loopback HTTPS with real client certificates.
var peerPki = PeerPki.Create();
var peerAllowlist = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
peerAllowlist[PeerPki.Thumb(peerPki.Allowed)] = 0;
const string peerSourceName = "Cehpalon.Tests.TrustedPeer";

async Task<PeerHost> StartPeerHostAsync(Func<Input, CancellationToken, ValueTask>? during = null,
    Func<X509Certificate2, bool>? isAllowlistedPeer = null)
{
    var host = new PeerHost();
    var registry = new OperationRegistryBuilder().Register<Input, Output>(binding.OperationId,
        () => new PeerHandler(host, during)).Build();
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
    {
        listen.Protocols = HttpProtocols.Http1AndHttp2;
        listen.UseHttps(https =>
        {
            https.ServerCertificate = peerPki.Server;
            https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
            https.ClientCertificateValidation = (certificate, _, _) => peerPki.Validate(certificate);
        });
    }));
    builder.Services.AddSingleton<ITransportOperationDispatcher>(new CoreDispatchBridge(new OperationDispatcher(registry, host.Completions.Enqueue)));
    builder.Services.AddSingleton<DistributedContextPropagator>(new LocalRootIngressPropagator());
    builder.Services.AddAuthorization();
    host.Continuation = new TrustedPeerTraceContinuation(peerSourceName,
        isAllowlistedPeer ?? (certificate => peerAllowlist.ContainsKey(PeerPki.Thumb(certificate))));
    host.App = builder.Build();
    host.App.Use(async (http, next) =>
    {
        // Fixture bookkeeping only: which connection served which request, and what is current once the step returns.
        var id = http.Request.Headers["x-fixture-id"].ToString();
        var hostingActivity = http.Features.Get<IHttpActivityFeature>()?.Activity;
        if (id.Length > 0)
        {
            host.Connections[id] = http.Connection.Id;
            host.HostingActivityPresent[id] = hostingActivity is not null;
        }
        // Regression guard only: an async step's AsyncLocal writes cannot reach this middleware anyway.
        try { await next(http); }
        finally { if (id.Length > 0) host.CurrentAfterStep[id] = ReferenceEquals(Activity.Current, hostingActivity); }
    });
    // Trusted fixture principal standing in for host authentication; not a protocol proof.
    host.App.Use(async (http, next) =>
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "fixture"));
        await next(http);
    });
    host.App.UseTrustedPeerTraceContinuation(host.Continuation);
    host.App.UseAuthorization();
    host.App.MapOperation("/peer", binding);
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await host.App.StartAsync(startup.Token);
    host.Uri = new Uri(host.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    return host;
}

var peerRequestIds = 0;
async Task<PeerResult> SendPeerAsync(PeerHost host, HttpClient client, string[]? traceparents, params (string Name, string Value)[] extra)
{
    var id = Interlocked.Increment(ref peerRequestIds);
    using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Uri, "/peer"))
    {
        Version = client.DefaultRequestVersion,
        VersionPolicy = client.DefaultVersionPolicy,
        Content = new StringContent("{\"tenant\":\"A\",\"id\":" + id + "}", Encoding.UTF8, "application/json"),
    };
    request.Headers.TryAddWithoutValidation("x-fixture-id", id.ToString());
    foreach (var value in traceparents ?? []) request.Headers.TryAddWithoutValidation("traceparent", value);
    foreach (var (name, value) in extra) request.Headers.TryAddWithoutValidation(name, value);
    using var response = await client.SendAsync(request);
    var echoed = response.Headers.Any(header => header.Key.Equals("traceparent", StringComparison.OrdinalIgnoreCase) ||
        header.Key.Equals("tracestate", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("baggage", StringComparison.OrdinalIgnoreCase));
    host.Observations.TryGetValue(id, out var observation);
    return new PeerResult(id, response.StatusCode, response.Version, observation, echoed);
}

ActivityListener ListenHosting(ActivitySamplingResult result)
{
    var listener = new ActivityListener
    {
        ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => result,
    };
    ActivitySource.AddActivityListener(listener);
    return listener;
}

void AssertContinued(PeerHost host, PeerResult result, string traceparent, bool recorded)
{
    var seen = result.Observation;
    Assert(result.Status == HttpStatusCode.OK && seen is not null, "Continued request: " + result);
    Assert(seen!.TraceId == traceparent[3..35] && seen.ParentSpanId.ToHexString() == traceparent[36..52] && seen.HasRemoteParent,
        "Not continued as a remote parent: " + seen);
    Assert(seen.Source == peerSourceName && seen.OperationName == TrustedPeerTraceContinuation.ActivityName, "Activity owner: " + seen);
    Assert(seen.Recorded == recorded, $"Recorded must follow local policy ({recorded}): " + seen);
    Assert(seen.TraceState is null && seen.BaggageCount == 0 && !result.Echoed, "State, baggage or echo leaked: " + seen);
    var completion = host.Completions.Single(c => c.SpanId == seen.SpanId);
    Assert(completion.TraceId?.ToHexString() == seen.TraceId, "Completion did not carry the continued trace.");
}

void AssertLocal(PeerHost host, PeerResult result, params string[] callerValues)
{
    var seen = result.Observation;
    Assert(result.Status == HttpStatusCode.OK && seen is not null, "Local request: " + result);
    var callerTraces = callerValues.Where(value => value.Length >= 35).Select(value => value[3..35]).ToArray();
    Assert(!callerTraces.Contains(seen!.TraceId) && !seen.HasRemoteParent && seen.Source == "Microsoft.AspNetCore",
        "Fallback adopted caller context: " + seen);
    Assert(!result.Echoed, "Trace context echoed.");
    var completion = host.Completions.Single(c => c.SpanId == seen.SpanId);
    Assert(completion.TraceId?.ToHexString() == seen.TraceId && !callerTraces.Contains(seen.TraceId), "Completion trace was caller-chosen.");
}

await Check("trusted-peer-step-continues-allowlisted-parent-as-remote-with-local-flags", async () =>
{
    using var hosting = ListenHosting(ActivitySamplingResult.AllDataAndRecorded);
    await using var host = await StartPeerHostAsync();
    using var client = PeerClient(peerPki, peerPki.Allowed, HttpVersion.Version11);
    foreach (var flags in new[] { "00", "01" })
    {
        var value = PeerTraceParent(flags);
        var result = await SendPeerAsync(host, client, [value], ("tracestate", "vendor=private"), ("baggage", "private-key=private-value"));
        // Hosting recorded its local root, so the continued activity is recorded whatever the caller's flag says.
        AssertContinued(host, result, value, recorded: true);
    }
    Assert(host.Completions.Count == 2, "Continuation must add no dispatch.");
});

await Check("trusted-peer-step-keeps-continuity-when-local-policy-does-not-record", async () =>
{
    foreach (var hostingResult in new ActivitySamplingResult?[] { ActivitySamplingResult.PropagationData, null })
    {
        using var hosting = hostingResult is { } sampled ? ListenHosting(sampled) : null;
        await using var host = await StartPeerHostAsync();
        using var client = PeerClient(peerPki, peerPki.Allowed, HttpVersion.Version11);
        foreach (var flags in new[] { "00", "01" })
        {
            var value = PeerTraceParent(flags);
            var result = await SendPeerAsync(host, client, [value]);
            AssertContinued(host, result, value, recorded: false);
            Assert(host.HostingActivityPresent[result.Id.ToString()] == hostingResult.HasValue,
                "Hosting activity presence did not match the sampling mode " + hostingResult);
        }
    }
});

await Check("trusted-peer-step-falls-back-to-local-root-for-unproven-peers-and-values", async () =>
{
    using var hosting = ListenHosting(ActivitySamplingResult.AllDataAndRecorded);
    await using var host = await StartPeerHostAsync();
    using var allowed = PeerClient(peerPki, peerPki.Allowed, HttpVersion.Version11);
    using var other = PeerClient(peerPki, peerPki.NotAllowed, HttpVersion.Version11);
    using var anonymous = PeerClient(peerPki, null, HttpVersion.Version11);
    var valid = PeerTraceParent("01");
    AssertLocal(host, await SendPeerAsync(host, anonymous, [valid]), valid);
    AssertLocal(host, await SendPeerAsync(host, other, [valid]), valid);
    // Placement and forwarded identity headers on a connection that is not allowlisted have no effect.
    AssertLocal(host, await SendPeerAsync(host, other, [valid], ("X-Forwarded-For", "127.0.0.1"), ("X-Forwarded-Proto", "https"),
        ("X-Forwarded-Client-Cert", "Hash=" + PeerPki.Thumb(peerPki.Allowed)), ("X-Client-Cert", Convert.ToBase64String(peerPki.Allowed.RawData))), valid);
    AssertLocal(host, await SendPeerAsync(host, allowed, null));
    foreach (var invalid in new[] { "00-zz" + new string('0', 50), "ff" + valid[2..], valid + "0", valid.ToUpperInvariant() })
        AssertLocal(host, await SendPeerAsync(host, allowed, [invalid]), invalid);
    var first = PeerTraceParent("01");
    var second = PeerTraceParent("01");
    AssertLocal(host, await SendPeerAsync(host, allowed, [first, second]), first, second);
    // Two separate traceparent fields, which HttpClient would fold into one line.
    var rawId = Interlocked.Increment(ref peerRequestIds);
    var status = await PeerRawHttp11Async(host.Uri, peerPki, peerPki.Allowed, rawId, [first, second]);
    Assert(status == 200, "Raw duplicate request status: " + status);
    host.Observations.TryGetValue(rawId, out var rawSeen);
    AssertLocal(host, new PeerResult(rawId, HttpStatusCode.OK, HttpVersion.Version11, rawSeen, false), first, second);
});

await Check("trusted-peer-step-refuses-invalid-chain-at-handshake-without-dispatch", async () =>
{
    await using var host = await StartPeerHostAsync();
    using var rogue = PeerClient(peerPki, peerPki.Rogue, HttpVersion.Version11);
    try
    {
        await SendPeerAsync(host, rogue, [PeerTraceParent("01")]);
        throw new InvalidOperationException("A certificate outside the fixture CA completed a request.");
    }
    catch (HttpRequestException) { }
    Assert(host.Completions.IsEmpty && host.Observations.IsEmpty, "A refused handshake reached dispatch.");
});

await Check("trusted-peer-step-isolates-concurrent-http2-streams-and-connections", async () =>
{
    using var hosting = ListenHosting(ActivitySamplingResult.AllDataAndRecorded);
    await using var host = await StartPeerHostAsync(async (_, token) => await Task.Delay(150, token));
    using var allowed = PeerClient(peerPki, peerPki.Allowed, HttpVersion.Version20);
    using var other = PeerClient(peerPki, peerPki.NotAllowed, HttpVersion.Version20);
    var sends = new List<(string Value, bool Trusted, Task<PeerResult> Result)>();
    for (var i = 0; i < 8; i++)
    {
        var trusted = PeerTraceParent("01");
        var untrusted = PeerTraceParent("01");
        sends.Add((trusted, true, SendPeerAsync(host, allowed, [trusted])));
        sends.Add((untrusted, false, SendPeerAsync(host, other, [untrusted])));
    }
    await Task.WhenAll(sends.Select(send => send.Result));
    foreach (var (value, trusted, task) in sends)
    {
        var result = await task;
        Assert(result.Version == HttpVersion.Version20, "Not HTTP/2: " + result.Version);
        if (trusted) AssertContinued(host, result, value, recorded: true); else AssertLocal(host, result, value);
    }
    var trustedConnections = sends.Where(s => s.Trusted).Select(s => host.Connections[s.Result.Result.Id.ToString()]).Distinct().ToArray();
    Assert(trustedConnections.Length == 1, "Allowlisted streams did not share one connection.");
    Assert(host.PeakInFlightByConnection[trustedConnections[0]] > 1,
        "Allowlisted streams did not overlap on their connection: " + host.PeakInFlightByConnection[trustedConnections[0]]);
});

await Check("trusted-peer-allowlist-removal-applies-to-next-request-on-same-connection", async () =>
{
    using var hosting = ListenHosting(ActivitySamplingResult.AllDataAndRecorded);
    await using var host = await StartPeerHostAsync();
    foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20 })
    {
        using var allowed = PeerClient(peerPki, peerPki.Allowed, version);
        var before = PeerTraceParent("01");
        var beforeResult = await SendPeerAsync(host, allowed, [before]);
        AssertContinued(host, beforeResult, before, recorded: true);
        peerAllowlist.TryRemove(PeerPki.Thumb(peerPki.Allowed), out _);
        try
        {
            var after = PeerTraceParent("01");
            var afterResult = await SendPeerAsync(host, allowed, [after]);
            AssertLocal(host, afterResult, after);
            Assert(host.Connections[beforeResult.Id.ToString()] == host.Connections[afterResult.Id.ToString()],
                "Removal was not checked on the same connection.");
        }
        finally { peerAllowlist[PeerPki.Thumb(peerPki.Allowed)] = 0; }
    }
});

await Check("trusted-peer-step-stops-its-activity-once-on-fault-and-client-abort", async () =>
{
    using var hosting = ListenHosting(ActivitySamplingResult.AllDataAndRecorded);
    var started = new ConcurrentDictionary<ActivitySpanId, byte>();
    var stops = new ConcurrentDictionary<ActivitySpanId, int>();
    using var counter = new ActivityListener
    {
        ShouldListenTo = source => source.Name == peerSourceName,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
        ActivityStarted = activity => started[activity.SpanId] = 0,
        ActivityStopped = activity => stops.AddOrUpdate(activity.SpanId, 1, (_, count) => count + 1),
    };
    ActivitySource.AddActivityListener(counter);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var host = await StartPeerHostAsync(async (input, token) =>
    {
        if (input.Id == 9001) throw new InvalidOperationException("private fixture fault");
        if (input.Id == 9002) { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); }
    });
    using var client = PeerClient(peerPki, peerPki.Allowed, HttpVersion.Version11);
    var ok = await SendPeerAsync(host, client, [PeerTraceParent("01")]);
    Assert(ok.Status == HttpStatusCode.OK, "Success status: " + ok.Status);
    using var fault = PeerRequest(host.Uri, 9001, PeerTraceParent("01"));
    using (var faultResponse = await client.SendAsync(fault))
        Assert(faultResponse.StatusCode == HttpStatusCode.InternalServerError, "Fault status: " + faultResponse.StatusCode);
    using var aborting = PeerClient(peerPki, peerPki.Allowed, HttpVersion.Version11);
    using var abort = PeerRequest(host.Uri, 9002, PeerTraceParent("01"));
    using var cancel = new CancellationTokenSource();
    var pending = aborting.SendAsync(abort, cancel.Token);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
    cancel.Cancel();
    try { using var _ = await pending; throw new InvalidOperationException("The aborted request completed."); }
    catch (OperationCanceledException) { }
    var deadline = DateTime.UtcNow.AddSeconds(10);
    string[] lifecycleIds = [ok.Id.ToString(), "9001", "9002"];
    while ((started.Count != 3 || stops.Count != 3 || !lifecycleIds.All(host.CurrentAfterStep.ContainsKey)) && DateTime.UtcNow < deadline)
        await Task.Delay(20);
    Assert(started.Count == 3, "Started step activities: " + started.Count);
    Assert(started.Keys.All(span => stops.TryGetValue(span, out var count) && count == 1), "Each step activity must give one stop notification.");
    Assert(lifecycleIds.All(id => host.CurrentAfterStep.TryGetValue(id, out var isHosting) && isHosting),
        "Middleware outside the step must see hosting's activity as current afterwards.");
});

await Check("trusted-peer-predicate-fault-keeps-local-root-and-status", async () =>
{
    using var hosting = ListenHosting(ActivitySamplingResult.AllDataAndRecorded);
    var calls = 0;
    await using var host = await StartPeerHostAsync(isAllowlistedPeer: _ =>
    {
        Interlocked.Increment(ref calls);
        throw new InvalidOperationException("private predicate fault");
    });
    using var allowed = PeerClient(peerPki, peerPki.Allowed, HttpVersion.Version11);
    // Without a valid value the predicate is not consulted at all.
    AssertLocal(host, await SendPeerAsync(host, allowed, null));
    Assert(Volatile.Read(ref calls) == 0, "The predicate ran for a request without a valid traceparent.");
    var value = PeerTraceParent("01");
    AssertLocal(host, await SendPeerAsync(host, allowed, [value]), value);
    Assert(Volatile.Read(ref calls) == 1, "The predicate did not run for a valid traceparent.");
});

await Check("trusted-peer-step-validates-arguments-and-passes-through-after-dispose", async () =>
{
    try { _ = new TrustedPeerTraceContinuation(" ", _ => true); throw new InvalidOperationException("Accepted a blank source name."); }
    catch (ArgumentException) { }
    try { _ = new TrustedPeerTraceContinuation("Cehpalon.Tests.TrustedPeer.Arguments", null!); throw new InvalidOperationException("Accepted a null allowlist."); }
    catch (ArgumentNullException) { }
    var continuation = new TrustedPeerTraceContinuation("Cehpalon.Tests.TrustedPeer.Disposed", _ => true);
    try { _ = ((IApplicationBuilder)null!).UseTrustedPeerTraceContinuation(continuation); throw new InvalidOperationException("Accepted a null builder."); }
    catch (ArgumentNullException) { }
    var context = new DefaultHttpContext();
    context.Connection.ClientCertificate = peerPki.Allowed;
    context.Request.Headers.TraceParent = PeerTraceParent("01");
    Activity? seen = null;
    await continuation.InvokeAsync(context, _ => { seen = Activity.Current; return Task.CompletedTask; });
    Assert(seen?.OperationName == TrustedPeerTraceContinuation.ActivityName, "The step did not start its activity.");
    continuation.Dispose();
    seen = null;
    await continuation.InvokeAsync(context, _ => { seen = Activity.Current; return Task.CompletedTask; });
    Assert(seen is null, "A disposed step must pass through unchanged.");
});

await Check("sentinel-request-input-stays-out-of-responses-completion-logs-and-engine-metric-tags", async () =>
{
    // Synthetic sentinels in the caller-controlled channels listed below. Engine-owned outputs are checked: response
    // status, headers and bodies, projected completion-log fields, and Engine metric tags.
    const string sentinel = "zq7sentinel";
    const string callerTrace = "5e471e1a5e471e1a5e471e1a5e471e1a";
    const string callerSpan = "5e471e1a5e471e1b";
    // The validator copies request input into its message; the adapter must not return it.
    var sentinelBinding = new OperationBinding<Input, Output>("catalog.sentinel",
        input => input.Id > 0 ? null : new OperationError("validation.custom", "rejected " + input.Tenant));
    var records = new ConcurrentQueue<OperationDispatchCompletionLogRecord?>();
    var received = new ConcurrentQueue<string>();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var registry = new OperationRegistryBuilder().Register<Input, Output>(sentinelBinding.OperationId, () => new SentinelHandler(started)).Build();
    // Hosting creates a recorded request activity, so completions carry IDs that must be local.
    using var hosting = ListenHosting(ActivitySamplingResult.AllDataAndRecorded);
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
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Services.AddSingleton<ITransportOperationDispatcher>(new CoreDispatchBridge(new OperationDispatcher(registry,
        completion => records.Enqueue(OperationDispatchCompletionLogRecord.ProjectOrNull(completion, DateTimeOffset.UtcNow, true)))));
    // The documented host configuration for untrusted callers: caller trace context never becomes the parent.
    builder.Services.AddSingleton<DistributedContextPropagator>(new LocalRootIngressPropagator());
    builder.Services.AddAuthorization();
    await using var app = builder.Build();
    // Receipt proof: the sentinel channels really reach the server.
    app.Use(async (http, next) =>
    {
        received.Enqueue(string.Join("\n", http.Request.Headers.Select(header => header.Key + ":" + header.Value))
            + "\nquery:" + http.Request.QueryString + "\nlength:" + http.Request.ContentLength);
        await next(http);
    });
    // Trusted fixture principal standing in for host authentication; its name is itself a sentinel.
    app.Use(async (http, next) =>
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sentinel + "-user")], "fixture"));
        await next(http);
    });
    app.UseAuthorization();
    app.MapOperation("/sentinel", sentinelBinding);
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await app.StartAsync(startup.Token);
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false, ActivityHeadersPropagator = null })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(15) };
    HttpRequestMessage Message(string body, string mediaType = "application/json", bool chunked = false)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/sentinel?q=" + sentinel + "-query")
            { Content = new StringContent(body, Encoding.UTF8) };
        message.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(mediaType);
        if (chunked) message.Headers.TransferEncodingChunked = true;
        void Add(string name, string value) => Assert(message.Headers.TryAddWithoutValidation(name, value), "Header not accepted: " + name);
        Add("traceparent", $"00-{callerTrace}-{callerSpan}-01");
        Add("tracestate", "vendor=" + sentinel + "-state");
        Add("baggage", "key=" + sentinel + "-baggage");
        Add("X-Private-Note", sentinel + "-header");
        Add("X-Forwarded-For", sentinel + "-forwarded");
        Add("Cookie", "session=" + sentinel + "-cookie");
        return message;
    }
    string Json(int id) => "{\"tenant\":\"" + sentinel + "-tenant\",\"id\":" + id + "}";
    var oversize = "{\"tenant\":\"" + sentinel + new string('x', OperationHttpAdapter.MaximumBodyBytes) + "\",\"id\":1}";
    var seen = new List<string>();
    async Task Expect(HttpStatusCode status, HttpRequestMessage message)
    {
        using (message)
        using (var response = await client.SendAsync(message))
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert(response.StatusCode == status, $"Expected {(int)status}, got {(int)response.StatusCode}: {body}");
            seen.Add((int)response.StatusCode + "|" + string.Join("|", response.Headers.Concat(response.Content.Headers)
                .Select(header => header.Key + ":" + string.Join(",", header.Value))) + "|" + body);
        }
    }
    await Expect(HttpStatusCode.OK, Message(Json(1)));
    await Expect(HttpStatusCode.Conflict, Message(Json(2)));
    await Expect(HttpStatusCode.InternalServerError, Message(Json(3)));
    await Expect(HttpStatusCode.BadRequest, Message(Json(0)));
    await Expect(HttpStatusCode.BadRequest, Message("{\"tenant\":\"" + sentinel + "-malformed\""));
    await Expect(HttpStatusCode.UnsupportedMediaType, Message(Json(1), "text/plain; profile=" + sentinel));
    // Oversize: rejected from the declared length, and from the read loop when no length is declared.
    await Expect(HttpStatusCode.RequestEntityTooLarge, Message(oversize));
    await Expect(HttpStatusCode.RequestEntityTooLarge, Message(oversize, chunked: true));
    // Client abort while the handler is running: the completion is canceled and no response is read.
    using (var abort = new CancellationTokenSource())
    {
        var pending = client.SendAsync(Message(Json(4)), abort.Token);
        try { await started.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { abort.Cancel(); }
        try { using var _ = await pending; throw new InvalidOperationException("The aborted request completed."); }
        catch (OperationCanceledException) { }
    }
    var arrived = string.Join("\n", received);
    Assert(received.Count == 9, $"Expected nine requests at the server; got {received.Count}.");
    foreach (var marker in new[] { "-query", "-state", "-baggage", "-header", "-forwarded", "-cookie" })
        Assert(received.All(request => request.Contains(sentinel + marker, StringComparison.Ordinal)), "Not every request carried " + marker);
    Assert(received.All(request => request.Contains(callerTrace, StringComparison.Ordinal)), "Not every request carried the caller trace.");
    Assert(received.Count(request => request.EndsWith("\nlength:", StringComparison.Ordinal)) == 1, "The chunked request declared a length: " + arrived);
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (records.Count < 4 && DateTime.UtcNow < deadline) await Task.Delay(20);
    var logged = records.ToArray();
    Assert(logged.Length == 4 && logged.All(record => record is not null), $"Expected four dispatch completions; got {logged.Length}.");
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

var report = new { suite = "Http.ContractTests", total = checks.Count, passed = checks.Count - failures, failed = failures, checks };
var reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine(reportJson);
var output = args.FirstOrDefault(arg => arg.StartsWith("--output=", StringComparison.Ordinal))?[9..];
if (output is null && args.Length == 2 && args[0] == "--output") output = args[1];
if (output is not null) await File.WriteAllTextAsync(output, reportJson);
return failures == 0 ? 0 : 1;

public sealed record Input(string Tenant, int Id);
public sealed record DictionaryInput(Dictionary<string, string> Values);
public sealed record RawInput(JsonElement Extra);
public sealed record Output(string Label);
public sealed record SchemaShape(string Name, string? Optional, SchemaLeaf[] Entries);
public sealed record SchemaLeaf(long Amount);
public sealed record SchemaRecursive(string Name, SchemaRecursive? Next);
public sealed class Probe : ITransportOperationDispatcher
{
    public bool NullResult { get; init; }
    public int Calls { get; private set; }
    public Input? LastInput { get; private set; }
    public string? LastOperation { get; private set; }
    public OperationContext? LastContext { get; private set; }
    public CancellationToken LastToken { get; private set; }
    public OperationError? ResultError { get; init; }
    public Exception? Fault { get; init; }
    public Action? DuringCall { get; init; }
    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext context, string operationId,
        TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
    {
        Calls++; LastInput = request as Input; LastOperation = operationId; LastContext = operationContext; LastToken = cancellationToken;
        DuringCall?.Invoke();
        if (Fault is not null) throw Fault;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ResultError is null
            ? OperationResult<TResponse>.Success(NullResult ? default! : (TResponse)(object)new Output("allowed"))
            : OperationResult<TResponse>.Failure(ResultError));
    }
}
sealed class LateSuccessDispatcher : ITransportOperationDispatcher
{
    private readonly TaskCompletionSource<OperationResult<Output>> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion => completion.Task;
    public int Calls { get; private set; }

    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext context, string operationId,
        TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
    {
        Calls++;
        // This fixture serves the Input/Output binding and deliberately does not observe cancellation.
        var pendingResult = (Task<OperationResult<TResponse>>)(object)completion.Task;
        Entered.TrySetResult(cancellationToken);
        return new(pendingResult);
    }

    public void Release() => completion.TrySetResult(OperationResult<Output>.Success(new Output("late success")));
}

sealed class ResponseWriteProbe(Action? onWrite = null) : MemoryStream
{
    private int writeAttempts;
    public int WriteAttempts => Volatile.Read(ref writeAttempts);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref writeAttempts);
        onWrite?.Invoke();
        return base.WriteAsync(buffer, cancellationToken);
    }
}

sealed class SentinelHandler(TaskCompletionSource started) : IOperationHandler<Input, Output>
{
    // Results and failures are fixed; the fault message copies request input, which the adapter must not return.
    public async ValueTask<OperationResult<Output>> HandleAsync(Input request, OperationContext context, CancellationToken cancellationToken)
    {
        switch (request.Id)
        {
            case 1: return OperationResult<Output>.Success(new Output("ok"));
            case 2: return OperationResult<Output>.Failure(new OperationError("resource.conflict", "Fixed conflict."));
            case 3: throw new InvalidOperationException("fault " + request.Tenant);
            default:
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return OperationResult<Output>.Success(new Output("late"));
        }
    }
}

sealed class CoreDispatchBridge(OperationDispatcher dispatcher) : ITransportOperationDispatcher
{
    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
        string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
        => dispatcher.DispatchAsync<TRequest, TResponse>(operationId, request, operationContext, cancellationToken);
}

sealed class HostCorrelationHandler(Action<Input, string> observe) : IOperationHandler<Input, Output>
{
    public ValueTask<OperationResult<Output>> HandleAsync(Input request, OperationContext context, CancellationToken cancellationToken)
    {
        observe(request, context.CorrelationId);
        return ValueTask.FromResult(OperationResult<Output>.Success(new Output("host correlation accepted")));
    }
}

sealed class CleanupFaultHandler(string successLabel, Func<ValueTask> dispose) : IOperationHandler<Input, Output>, IAsyncDisposable
{
    public ValueTask<OperationResult<Output>> HandleAsync(Input request, OperationContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(OperationResult<Output>.Success(new Output(successLabel)));

    public ValueTask DisposeAsync() => dispose();
}

sealed class DeadlineBridge(OperationDispatcher dispatcher, OperationDeadline deadline, OperationConcurrencyBudget? budget) : ITransportOperationDispatcher
{
    public ValueTask<OperationResult<TResponse>> DispatchAsync<TRequest, TResponse>(HttpContext httpContext,
        string operationId, TRequest request, OperationContext operationContext, CancellationToken cancellationToken)
        => budget is null
            ? deadline.DispatchAsync<TRequest, TResponse>(dispatcher, operationId, request, operationContext, cancellationToken)
            : deadline.ExecuteAsync(token => budget.DispatchAsync<TRequest, TResponse>(
                dispatcher, operationId, request, operationContext, token), cancellationToken);
}

sealed class CooperativeDeadlineProbe
{
    public TaskCompletionSource<(Input, OperationContext, CancellationToken)> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken ObservedCancellation { get; private set; }
    public (Input?, CancellationToken) FreshInvocation { get; private set; }
    private int creations;
    private int disposals;
    public int Creations => Volatile.Read(ref creations);
    public int Disposals => Volatile.Read(ref disposals);

    public IOperationHandler<Input, Output> CreateHandler() => new Handler(this, Interlocked.Increment(ref creations) == 1);

    private sealed class Handler(CooperativeDeadlineProbe probe, bool waitForCancellation) : IOperationHandler<Input, Output>, IAsyncDisposable
    {
        public async ValueTask<OperationResult<Output>> HandleAsync(Input request, OperationContext context, CancellationToken cancellationToken)
        {
            if (!waitForCancellation)
            {
                cancellationToken.ThrowIfCancellationRequested();
                probe.FreshInvocation = (request, cancellationToken);
                return OperationResult<Output>.Success(new Output("allowed"));
            }

            var cancellation = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            probe.Entered.SetResult((request, context, cancellationToken));
            try { await cancellation; }
            catch (OperationCanceledException error)
            {
                probe.ObservedCancellation = error.CancellationToken;
                throw new OperationCanceledException("private handler cancellation details", error.CancellationToken);
            }
            throw new InvalidOperationException("The cancellation wait completed without cancellation.");
        }

        public async ValueTask DisposeAsync()
        {
            if (waitForCancellation)
            {
                probe.Disposing.SetResult();
                await probe.ReleaseDisposal.Task;
            }
            Interlocked.Increment(ref probe.disposals);
        }
    }
}

sealed class GatedSuccessHandler(TimeSpan watchdog) : IOperationHandler<Input, Output>, IAsyncDisposable
{
    private CancellationToken operationToken;
    private int disposals;
    public TaskCompletionSource<CancellationToken> Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Disposals => Volatile.Read(ref disposals);

    public ValueTask<OperationResult<Output>> HandleAsync(Input request, OperationContext context, CancellationToken cancellationToken)
    {
        operationToken = cancellationToken;
        return ValueTask.FromResult(OperationResult<Output>.Success(new Output("success before expiry")));
    }

    public async ValueTask DisposeAsync()
    {
        Disposing.SetResult(operationToken);
        await ReleaseDisposal.Task.WaitAsync(watchdog);
        Interlocked.Increment(ref disposals);
    }
}

sealed class CleanupCheckedResponse(Func<bool> cleanupComplete) : MemoryStream
{
    private int writeAttempts;
    public int WriteAttempts => Volatile.Read(ref writeAttempts);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref writeAttempts);
        if (!cleanupComplete()) throw new InvalidOperationException("Response write before owned handler disposal.");
        return base.WriteAsync(buffer, cancellationToken);
    }
}

sealed class ManualDeadlineClock : TimeProvider
{
    private ManualTimer? timer;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => timer = new ManualTimer(callback, state);

    public void Expire() => (timer ?? throw new InvalidOperationException("No deadline timer was created.")).Fire();

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        private int disposed;
        public void Fire()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            callback(state);
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref disposed, 1);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

public sealed class FragmentedStream(byte[] bytes, int fragmentSize) : MemoryStream(bytes)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => base.ReadAsync(buffer[..Math.Min(fragmentSize, buffer.Length)], cancellationToken);
}
public sealed class CancelDuringReadStream(CancellationTokenSource source) : MemoryStream
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        source.Cancel();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(0);
    }
}

public sealed record IngressObservation(string TraceId, ActivitySpanId ParentSpanId, bool HasRemoteParent, string? TraceState,
    int BaggageCount, string? CompletionTraceId, bool Echoed);

sealed class IngressHandler(Action observe) : IOperationHandler<Input, Output>
{
    public ValueTask<OperationResult<Output>> HandleAsync(Input request, OperationContext context, CancellationToken cancellationToken)
    {
        observe();
        return ValueTask.FromResult(OperationResult<Output>.Success(new Output("traced")));
    }
}

public sealed record PeerObservation(string TraceId, ActivitySpanId SpanId, ActivitySpanId ParentSpanId, bool HasRemoteParent,
    bool Recorded, string Source, string OperationName, string? TraceState, int BaggageCount);
public sealed record PeerResult(int Id, HttpStatusCode Status, Version Version, PeerObservation? Observation, bool Echoed);

sealed class PeerHost : IAsyncDisposable
{
    public WebApplication App { get; set; } = null!;
    public Uri Uri { get; set; } = null!;
    public TrustedPeerTraceContinuation Continuation { get; set; } = null!;
    public ConcurrentQueue<OperationDispatchCompletion> Completions { get; } = new();
    public ConcurrentDictionary<int, PeerObservation> Observations { get; } = new();
    public ConcurrentDictionary<string, string> Connections { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, bool> CurrentAfterStep { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, bool> HostingActivityPresent { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> InFlightByConnection { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> PeakInFlightByConnection { get; } = new(StringComparer.Ordinal);

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Continuation.Dispose();
    }
}

sealed class PeerHandler(PeerHost host, Func<Input, CancellationToken, ValueTask>? during) : IOperationHandler<Input, Output>
{
    public async ValueTask<OperationResult<Output>> HandleAsync(Input request, OperationContext context, CancellationToken cancellationToken)
    {
        if (Activity.Current is { } activity)
            host.Observations[request.Id] = new(activity.TraceId.ToHexString(), activity.SpanId, activity.ParentSpanId,
                activity.HasRemoteParent, activity.Recorded, activity.Source.Name, activity.OperationName,
                activity.TraceStateString, activity.Baggage.Count());
        var connection = host.Connections.GetValueOrDefault(request.Id.ToString()) ?? "";
        var inFlight = host.InFlightByConnection.AddOrUpdate(connection, 1, (_, count) => count + 1);
        host.PeakInFlightByConnection.AddOrUpdate(connection, inFlight, (_, peak) => Math.Max(peak, inFlight));
        try { if (during is not null) await during(request, cancellationToken); }
        finally { host.InFlightByConnection.AddOrUpdate(connection, 0, (_, count) => count - 1); }
        return OperationResult<Output>.Success(new Output("peer"));
    }
}

/// <summary>Fixture PKI: a throwaway CA, a server leaf, two client leaves and a self-signed rogue client.</summary>
sealed record PeerPki(X509Certificate2 Ca, X509Certificate2 Server, X509Certificate2 Allowed, X509Certificate2 NotAllowed, X509Certificate2 Rogue)
{
    public static string Thumb(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public bool Validate(X509Certificate2 certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(Ca);
        // The fixture CA publishes no revocation data; a real host states its own revocation policy.
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2"));
        return chain.Build(certificate);
    }

    public static PeerPki Create()
    {
        var now = DateTimeOffset.UtcNow;
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest("CN=Cehpalon trusted-peer fixture CA", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var ca = Reload(caRequest.CreateSelfSigned(now.AddHours(-1), now.AddDays(1)));
        return new PeerPki(ca, Issue(ca, "localhost", server: true), Issue(ca, "allowlisted-peer", server: false),
            Issue(ca, "other-peer", server: false), SelfSigned("rogue-peer"));
    }

    private static X509Certificate2 Issue(X509Certificate2 ca, string commonName, bool server)
    {
        var now = DateTimeOffset.UtcNow;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var issued = Leaf(commonName, key, server).Create(ca, now.AddMinutes(-30), now.AddHours(12), RandomNumberGenerator.GetBytes(12));
        return Reload(issued.CopyWithPrivateKey(key));
    }

    private static X509Certificate2 SelfSigned(string commonName)
    {
        var now = DateTimeOffset.UtcNow;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Reload(Leaf(commonName, key, server: false).CreateSelfSigned(now.AddMinutes(-30), now.AddHours(12)));
    }

    private static CertificateRequest Leaf(string commonName, ECDsa key, bool server)
    {
        var request = new CertificateRequest("CN=" + commonName, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")], false));
        if (server)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
        }
        return request;
    }

    // Windows SChannel cannot use ephemeral keys; a PKCS#12 round trip gives the key a provider.
    private static X509Certificate2 Reload(X509Certificate2 certificate)
    {
        using (certificate) return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
    }
}
