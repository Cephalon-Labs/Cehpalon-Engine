# Core component contract checks

Run with the repository's pinned .NET SDK. These executable checks require no test
framework package, network listener, provider, Docker service or credentials.

```text
dotnet restore Tests/Core.ContractTests/Core.ContractTests.csproj --configfile Tests/PlatformQualification/NuGet.Config --locked-mode
dotnet build Tests/Core.ContractTests/Core.ContractTests.csproj -c Release --no-restore
dotnet Tests/Core.ContractTests/bin/Release/net11.0/Core.ContractTests.dll --output=.local/core-results.json
```

Checks cover canonical IDs, result/context snapshots and guards, lazy immutable
registration, cancellation, synchronous and asynchronous disposal, preservation
of execution and cleanup failures, concurrent dispatch, shared handlers, and the
BCL-only assembly boundary. Dispatch telemetry cases exercise first publication,
bounded outcomes, trace capture and overlap, async cleanup, and callback reentry.
Completion log projection cases pin the native outcome set, the fixed fields and
severities, ID pairing and the host's correlation choice, invalid-record rejection,
and a live W3C dispatch whose projected fields omit private context and baggage.
Local-root ingress propagator cases compare it with the runtime default on one
carrier holding `traceparent`, `tracestate`, `baggage`, `Request-Id` and
`Correlation-Context`. The default extracts the parent; the propagator extracts
nothing and never calls the getter. Injection must equal the egress propagator's.
Shared operation deadline cases hold two calls open on one policy with owned fake
timers and signals. Only the targeted call expires; the other returns its original
success result or propagates its own caller cancellation. Each timer is disposed
exactly once. A watchdog only guards against hangs.

These are local component proofs. Windows26H2 is an observational host, not the
listed supported Windows evidence required by #3. They do not establish tenant or
identity enforcement, transport/provider integration, hosted CI, benchmarks, HA or
production maturity. The independent callers in this harness are in-process calls,
not HTTP/GraphQL/Worker transports. Raw initial restore/build failures and prior
results are retained by the integrator alongside the final source-bound evidence.
