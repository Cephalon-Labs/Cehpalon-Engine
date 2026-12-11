# Experimental HTTP operation adapter

This net11.0 adapter maps explicit typed JSON POST bindings onto ASP.NET Core routing. It references Core and the shared ASP.NET Core framework, with no GraphQL package or runtime reference. The application calls `MapOperation` only when its validated composition plan enables API. No registration scanning, host construction, business factory or background task is performed by this library.

`OperationBinding<TRequest,TResponse>` provides a server-selected operation ID and pure typed validation shared with the GraphQL adapter. The host supplies `ITransportOperationDispatcher` in request services. For protected operations that bridge must use established protocol authentication and fresh identity/membership/resource/policy checks through `TenantOperationDispatcher`. An authenticated `ClaimsPrincipal`, caller headers, request tenant selection and Core correlation metadata do not independently establish tenant authority. Register authentication/authorization services and the authentication then authorization middleware; mapped endpoints require authorization and the execution method checks authentication again. No bearer parser, identity source or business operation is silently supplied.

Requests require POST, `application/json` with optional UTF-8 charset, no content encoding, and an object body of at most16384actual bytes. The reader counts streamed bytes even without Content-Length. JSON has depth32, strict property names/types, required constructor parameters, unknown-member rejection, no comments/trailing commas, no duplicate properties, and valid decoded Unicode. Typed validation runs before resolving the dispatcher. Invalid input returns generic `validation.failed`; validator/provider exceptions return generic `internal.error`. Response values serialize before any body is written.

Success is HTTP200 and a typed JSON value. Intentional failures use ProblemDetails-compatible objects with top-level `code`: `access.denied`403 with fixed generic message; `validation.failed`400; `resource.not_found`404; `resource.conflict`409; `operation.capacity_exceeded`503 and `operation.deadline_exceeded`504, each with a fixed generic message; `internal.error`500; other intentional business failures422. Business error messages other than denial must be safe for their audience, as required by Core. Protocol failures use401/405/413/415. Actual client cancellation propagates `RequestAborted` without writing an error payload; an unrelated `OperationCanceledException` is a safe server fault. GraphQL can preserve the same operation/error semantics while retaining its protocol's response/status rules.

Rate budgets use ASP.NET Core's built-in rate limiter; the adapter adds no limiter of its own. `MapOperation` returns the endpoint builder, so a host does three things:

- registers `AddRateLimiter`;
- calls `UseRateLimiter` after routing (implicit or explicit `UseRouting`), `UseAuthentication` and `UseAuthorization`;
- calls `RequireRateLimiting(policy)` on the mapped operation.

If `UseRateLimiter` runs before routing, the endpoint policy is not applied; only a `GlobalLimiter`, if configured, runs.

Set `RejectionStatusCode = 429` explicitly. The framework default is 503, which clients cannot tell apart from `operation.capacity_exceeded` by status code. The rejection is owned by the host and is not part of the adapter's problem-envelope contract. The body is empty unless host middleware, such as `OnRejected` or status-code pages, writes one.

A rejected request ends before the adapter reads the body, validates it or resolves the dispatcher. Placed after authorization, the limiter is not applied to unauthenticated requests, which the endpoint rejects anyway.

Partition by the authenticated principal or by a tenant claim validated during host authentication. Never partition by caller headers or the request body. Engine tenant authority is resolved later, inside the dispatcher bridge, so it is not available to the limiter.

This is a request-rate admission at the HTTP boundary. It is separate from `OperationConcurrencyBudget` (503), which holds capacity through handler cleanup. The contract tests use fixed one-permit windows; they make no throughput or fairness claim.

## Draining the budget on host stop (host recipe, M0)

The adapter registers no hosted service and never drains a budget itself. A host that owns an `OperationConcurrencyBudget` can tie its drain to host shutdown with one `IHostedLifecycleService`. `TenantOperationConcurrencyBudget.DrainAsync` has the same semantics, so a host can adapt the parameter type; that variant is not covered by the checks.

```csharp
sealed class DrainOnHostStop(OperationConcurrencyBudget budget) : IHostedLifecycleService
{
    private Task drained = Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) { drained = budget.DrainAsync(); return Task.CompletedTask; }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await drained.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { } // shutdown timeout reached
    }
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

builder.Services.AddHostedService(_ => new DrainOnHostStop(budget));
```

How it behaves on a `WebApplication` with the default sequential stop, as the ShutdownVisibility contract checks assert on .NET 11 GA:

- **Admission closes first.** `StoppingAsync` runs before any service stops, so admission closes while the server is still waiting for in-flight requests. Nothing new is admitted after that. A worker-style dispatch receives `operation.capacity_exceeded`. A request sent during stop is either refused or reset by the server, or, if it arrives before the server stops accepting, rejected by the budget with `operation.capacity_exceeded` (503). Clients can see either outcome.
- **The server stops before the recipe.** `WebApplicationBuilder` appends the web server's hosted service in `Build()`, after user hosted services, and the host stops services in reverse order. So the server's graceful stop waits for in-flight HTTP requests first, and only then does `StopAsync` above wait for admitted work that outlived its request or never had one, such as a worker dispatch. A host built with `ConfigureWebHostDefaults` stops in its own registration order, and `HostOptions.ServicesStopConcurrently` stops them together. Completion records and histogram points are recorded before an admission is released, so they exist when the wait ends.
- **The shutdown timeout bounds the wait.** `StopAsync` receives the host's shutdown token (`HostOptions.ShutdownTimeout`). The token is created once for the whole stop, so the server's graceful wait uses the same budget and the recipe gets what is left. When it fires, the wait ends without faulting host stop. Admitted work keeps running, admission stays closed, and each unit still completes exactly once. On .NET 11 GA, a recipe that awaits without the token blocks host stop until the work ends.

The recipe proves no exporter delivery, durability, Worker or GraphQL behavior during stop, timing, or production readiness.

## Trusted-peer trace continuation (experimental, M0)

`TrustedPeerTraceContinuation` is the opt-in trusted-peer branch of the draft #18 rule, ADR-0056 mechanism B. A host registers `LocalRootIngressPropagator` for every request and adds the step with `UseTrustedPeerTraceContinuation`. Place it after exception handling and authentication, and before authorization and endpoints. The GraphQL endpoint runs behind the same pipeline.

- **Who qualifies.** Only a connection whose TLS client certificate the host's predicate allowlists. The predicate sees only the certificate and should compare an explicit identity, such as a SHA-256 thumbprint or SPKI pin. It runs on every request with a valid value, so removing a peer takes effect on its next request. If it throws, the request stays on the local root and the fault is not reported; a host that needs to notice a broken allowlist handles faults inside its predicate.
- **Handshake certificate only.** The step reads `HttpContext.Connection.ClientCertificate`. That is the handshake certificate only while nothing replaces the TLS connection feature. Never run the step behind `UseCertificateForwarding`, or any middleware that sets a certificate from a header: a forwarded public certificate proves no private-key possession. The host owns `ClientCertificateMode`, the chain and revocation policy, and the connection-age exposure. The step requests no certificate and never triggers renegotiation. Allowlist only peers that start the trace or strip and replace `traceparent`; a gateway that multiplexes other callers' traffic must not be allowlisted.
- **What continues.** Exactly one value accepted by `TraceParent.ParseOrNull`. The step starts one server activity from the host-named `Source`. Its parent is the caller's trace and span ID, marked remote. Its flags are the local recording decision for hosting's request activity, read from `IHttpActivityFeature`, never the caller's flags. Listeners the host adds to `Source` may still record more. The step's own listener never samples below `PropagationData`, so continuity does not depend on sampling. `tracestate`, `baggage` and other headers are never applied.
- **What never changes.** Every other request keeps hosting's local root. No response header is written, and no status, error or business result changes. IP addresses, ports, forwarded headers, end-user claims and tenant selection are never read. The step is not a tenant, authorization or authentication authority.
- **Shape.** Hosting's local root stays as an outer activity with a different trace ID, with no link between the two. Logs written before the step carry local IDs.
- **Other instrumentation.** OpenTelemetry's ASP.NET Core instrumentation and `OnActivityImport` subscribers can re-parent requests on their own. The Engine does not detect them; the host must disable or align them.

The host disposes the step after the server has stopped. Service credentials are out of scope. The contract tests below make no qualification, overhead or production claim.

These bounded contracts do not establish production authentication, reverse-proxy/body-decompression safety, AOT, transport/provider throughput, deployment or supported-Windows qualification. Host-level tenant, disabled-module and real-network behavior require separate consumer evidence.

`ExportJsonSchema<TContract>()` returns a detached BCL structural schema using a copy
of the actual adapter serializer policy. `ExportErrorJsonSchema()` derives the
actual problem-envelope payload shape. Neither method exposes mutable transport
options, runs a validator/handler or grants authority. Nullable successful response
roots remain allowed; request object-only rules must be applied by the export
wrapper. Structural schemas do not encode duplicate-name/Unicode/byte parsing,
all numeric parser bounds, arbitrary validators or tenant policy. The generated
Small API's offline contract exporter supplies that bounded wrapper and shared
typed route catalog; no HTTP schema/introspection endpoint is added here.
