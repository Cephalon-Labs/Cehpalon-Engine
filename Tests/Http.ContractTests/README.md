# HTTP adapter contracts

Executable tests use `DefaultHttpContext` with a fixture authenticated principal and a probe dispatcher. They exercise typed contracts, protected direct invocation, lazy mapping/authorization metadata, strict and bounded streamed JSON, generic error mapping, infrastructure faults and cancellation propagation before/during dispatch. A loopback smoke test covers redaction of an already-returned deadline error.

`host-correlation-identifier-preserves-valid-and-repairs-invalid` uses fresh in-memory `DefaultHttpContext` instances and a typed bridge to a real Core-registered handler. Each request invokes the handler once and returns the exact typed `200` JSON response. A host-set `TraceIdentifier` of 256 characters reaches the handler unchanged; a 257-character or whitespace-only value is replaced with an identifier parseable as a GUID in `N` format. This check covers host correlation only, not caller headers or W3C `traceparent`, and opens no listener.

`registered-cleanup-fault-is-observed-before-http-problem` uses an owned `DefaultHttpContext` and forwards the typed request to a real Core `OperationDispatcher` with a completion observer. The registered handler returns a fixed success, then waits in `DisposeAsync` before throwing. While disposal is held there is neither a completion record nor a body write. After release, one factory call and one disposal attempt produce exactly one `Fault` completion after the disposal fault and before the first body write. HTTP returns only the standard `500` `internal.error` problem, without the success payload or exception details. This check uses no listener or deadline.

Without a deadline installed, a separate in-process check waits for a synthetic dispatcher to enter, cancels `RequestAborted`, and only then releases the dispatcher to return a fixed success without throwing. The adapter must propagate `OperationCanceledException` with the exact caller token, call the dispatcher once, and neither set a response content type nor attempt to write the body.

Separate in-process tests connect the same typed binding to `OperationDeadline` and a real Core-registered handler through `ITransportOperationDispatcher`. Once the handler is waiting asynchronously on its linked token, the test fires a manual deadline timer and holds async disposal open. The handler observes expiry without aborting the request, and HTTP writes a redacted `504` problem (`operation.deadline_exceeded`) only after disposal. A separate control cancels `RequestAborted` without firing the timer; it joins cleanup and propagates cancellation with the original caller token, without writing a response. The wall-clock watchdog only fails a hung test.

A third in-process case wraps registered dispatch in a shared one-slot `OperationConcurrencyBudget` under the opt-in deadline. After manual expiry reaches the first handler's disposal barrier, a second typed request receives the redacted `503` (`operation.capacity_exceeded`) without creating another handler. Releasing disposal allows the first request to finish with the redacted `504`. A fresh typed request through the same budget and deadline policy then succeeds with a new handler and a distinct, uncancelled linked token.

`operation-deadline-during-http-cleanup-preserves-success` instead returns a typed success before entering gated `DisposeAsync`. Firing only the private timer during disposal cancels the linked operation token, not `RequestAborted`. The adapter remains pending without setting a content type or attempting a body write. Once disposal is released and completes exactly once, HTTP returns `200` with the original JSON payload, not a deadline problem.

This is portable adapter evidence, not a hard timeout or JWT, tenant-provider, network abort, or deployment qualification. Small API consumer tests own real authenticated network invocation and cross-tenant business effects.

Run with the repository's pinned SDK:

```powershell
dotnet restore Tests/Http.ContractTests/Http.ContractTests.csproj --locked-mode
dotnet build Tests/Http.ContractTests/Http.ContractTests.csproj -c Release --no-restore
dotnet Tests/Http.ContractTests/bin/Release/net11.0/Http.ContractTests.dll --output result.json
```

The JSON report and process exit code retain each check and any failure.

Three rate-budget checks use ASP.NET Core's built-in limiter on a mapped operation:

- Mapping keeps the authorization metadata and adds only the limiter policy. A counting transient dispatcher registration shows that mapping and endpoint enumeration resolve no dispatcher.
- Over loopback, with an explicit 429 rejection code, a one-permit fixed window admits the first request. Invalid JSON is then rejected with 429 rather than 400, so the limiter runs before the adapter reads the body. A second valid request also receives 429. Its empty body is ASP.NET's default rejection. The dispatcher is resolved and called only once.
- A sample host policy, partitioned by the fixture-authenticated principal, gives `alice` and `bob` separate permits. Tenant, user and correlation headers neither create a new partition nor grant extra permits. This shows that the composition works; it is not Engine behavior.

The one-hour window removes any timing dependence. The fixture principal is not a protocol authentication proof.

`local-root-ingress-propagator-ignores-caller-trace-context-on-mapped-operation` sends a valid caller `traceparent`, `tracestate`, `baggage`, `Request-Id` and `Correlation-Context` to two loopback hosts with a recording ASP.NET activity listener. Each host dispatches through a real Core dispatcher with a completion callback. The control host keeps the default propagator, adopts the caller's trace as a remote parent, and reports it in the completion. That shows the check can detect adoption. The guarded host registers `LocalRootIngressPropagator` as its `DistributedContextPropagator` service. Its request activity is a new local root: a different trace ID, no parent span, no remote parent, no trace state and no baggage. The completion reports that local trace ID. Neither host echoes trace headers in the response; that assertion is only a regression guard. This shows only the default branch of the draft. It proves no trusted-peer continuation, span export or egress policy.

The `trusted-peer-*` checks cover ADR-0056 mechanism B, `TrustedPeerTraceContinuation`. They use loopback HTTPS (HTTP/1.1 and HTTP/2) with real client certificates from an in-process fixture CA, `AllowCertificate`, the local-root propagator and a real Core dispatcher with a completion callback. The fixture CA has no revocation data, so the chain is checked with revocation off.

- An allowlisted peer is continued as a remote parent, and the completion carries the continued trace. Caller flags `00` and `01` are both recorded when hosting records. Both are continued but unrecorded under `PropagationData`, and when hosting creates no activity, which the check confirms. `tracestate` and `baggage` are not applied.
- These stay local roots with local completion IDs: no certificate; a valid-chain certificate that is not allowlisted, with or without forwarded and client-certificate headers; and, from an allowlisted peer, a missing, malformed, version-`ff`, oversize, uppercase or comma-joined value, or two separate header fields sent over a raw TLS connection.
- A self-signed certificate is refused at the handshake, and nothing is dispatched.
- Over HTTP/2, 8 allowlisted streams share one connection and overlap on it, measured per connection, while 8 streams run on a non-allowlisted connection. Each continues only its own value or stays local.
- Removing the peer from the allowlist takes effect on the next request on the same HTTP/1.1 or HTTP/2 connection.
- On success, a dispatcher fault (500) and a client abort, each step activity gives exactly one stop notification. Middleware outside the step sees hosting's activity as current afterwards. That is only a regression guard: an async step's `AsyncLocal` writes cannot reach it. The restore inside the step is not observed by these checks.
- A predicate that throws leaves the request on the local root with status 200, and is not consulted without a valid value.
- Argument checks, and pass-through after the step is disposed.

The fixture principal stands in for host authentication; it is not a JWT or IdP proof. Only Windows has been run locally.

`sentinel-request-input-stays-out-of-responses-completion-logs-and-engine-metric-tags` sends synthetic sentinels through these caller-controlled channels: body values, query string, a custom header, `X-Forwarded-For`, a cookie, `tracestate`, `baggage`, a sentinel caller trace and span ID, and the fixture principal's name. A receipt middleware proves that every header, query and cookie sentinel and the caller trace reached the server on all nine requests. The host uses the local-root propagator, a recorded hosting activity, a real Core dispatcher and the completion-log projection with IDs permitted. The validator copies the request tenant into its message, and the handler fault copies it into the exception message, so both paths can show a leak. The paths are success (200), handler failure (409), handler fault (500), validator rejection and malformed JSON (400), an unsupported media type (415), an oversize body with a declared length and an oversize chunked body read by the adapter (413), and a client abort during dispatch.

- The four dispatches log `success`, `failure`, `fault` and `canceled` with local trace IDs, and the dispatch histogram records each outcome.
- No response status, header or body, projected completion-log field or `Cehpalon.Engine*` metric tag (double, long or int measurements) contains a sentinel, the caller's trace or span ID, or the operation ID.
- The completion-log fields and the dispatch tag have fixed vocabularies, so their sentinel scans are regression guards. For those outputs the live assertion is that trace IDs are local.
- Observed locally on this branch, not kept as evidence: a handler echoing the tenant into its result, and a host without the local-root propagator, were each caught.
- Only Engine-owned outputs are checked. Handler-authored failures with non-reserved codes reach clients with their code and message as written (`TransportErrors.ForClient` replaces only reserved codes), so the failure path uses a fixed message. Hosting's own activity tags, ASP.NET logging and any exporter are out of scope, and the anonymous 401 path is covered by the earlier in-process checks.
