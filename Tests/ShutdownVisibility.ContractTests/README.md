# Shutdown visibility contract checks

This executable implements Lane S of the Docs ADR-0057 proposal (shutdown and
recovery visibility) as exact counts. It is experimental (M0). It runs in its
own process and serializes its checks, so the process-wide Core and Composition
histograms count only the current check's work. It needs no test framework,
provider, exporter or credentials; HTTP and GraphQL run over loopback.

```text
dotnet restore Tests/ShutdownVisibility.ContractTests/ShutdownVisibility.ContractTests.csproj --configfile NuGet.Config --locked-mode
dotnet build Tests/ShutdownVisibility.ContractTests/ShutdownVisibility.ContractTests.csproj -c Release --no-restore
dotnet Tests/ShutdownVisibility.ContractTests/bin/Release/net11.0/ShutdownVisibility.ContractTests.dll --output=.local/shutdown-visibility-results.json
```

## Fixture

- One loopback host maps the real HTTP adapter and `MapCehpalonGraphQL`. Both
  reach one Core `OperationDispatcher` through one `OperationConcurrencyBudget`.
- The dispatcher's completion callback projects each completion with
  `OperationDispatchCompletionLogRecord.ProjectOrNull(..., includeCorrelation: true)`
  and a fixed `TimeProvider` timestamp. It writes into a preallocated
  non-blocking sink that counts drops and null projections; either fails a check.
- A `MeterListener` enables the dispatch histogram on `Cehpalon.Engine.Core`, the
  lifecycle histogram on `Cehpalon.Engine.Composition`, and the gauges of a budget
  meter that the fixture names explicitly.
- One unit is one admitted, registered dispatch: one HTTP request or one
  resolved GraphQL field. No handler or callback starts a nested dispatch.
- Core publishes its dispatch histogram on the first registered dispatch, and
  dispatches that race that publication record no point, by design. The process
  therefore runs one unobserved dispatch before any check. Without it, the
  first check saw 4 or 5 histogram points for 6 completions.

## Checks

1. **Graceful drain.** Six units are held in handler cleanup: three HTTP
   requests (success, failure and fault), two fields of one GraphQL document,
   and the one admitted field of a two-alias document whose other field is
   rejected for capacity. Then `DrainAsync` is called and the units are released.
   - Before the drain, an unregistered operation ID is admitted and leaves no
     completion, no histogram point and an idle budget.
   - Held units produce nothing before cleanup ends.
   - Right after `DrainAsync` is called, the gauges read active 6 and closed 1.
   - A new HTTP request and GraphQL field are rejected with the generic capacity
     error and add nothing.
   - When the `DrainAsync` task completes, there are exactly 6 completions and 6
     histogram points, with the same outcome multiset. The gauges then read
     active 0 and closed 1.
2. **Forced deadline.** Three cooperative units (two HTTP and one GraphQL
   field) and one non-cooperative HTTP unit run. The `DrainAsync` wait is
   canceled after 2 s, then every in-flight request is aborted.
   - Each cooperative unit yields exactly one `canceled` or `fault` completion
     within 2 s of the abort.
   - The non-cooperative unit is released 10 s after the abort. Its single
     completion is reported with its delay and does not fail the check.
   - An `OperationDeadline` row of 250 ms, outside the budget, yields one
     `canceled` completion and a 504.
   - Completions and histogram points match, and the budget ends closed and
     empty.
3. **Recovery.** A three-module plan faults on its last activation. Its first
   module owns a budget and a callback-observed dispatcher.
   - The lifecycle histogram records the two activations, the fault and one
     rollback per activated module.
   - Rollback drains the first budget, which then rejects work without a
     completion.
   - A fresh activation in the same process records success and dispatches
     with a new dispatcher and budget, and its disposal is recorded.
4. **Failure isolation.** The graceful drain runs again with a callback and a
   measurement listener that both throw after recording. Its summary must equal
   the baseline run's summary.
5. **Controls.** Each item has a broken fixture that must fail with a named
   marker:
   - an undersized sink;
   - a dispatcher without the callback;
   - counting without awaiting the drain;
   - skipping the abort;
   - starting the lifecycle listener after the faulting activation;
   - a callback that throws before projecting.

## Limits

These checks prove visibility on fixture hosts and loopback only. They do not
prove export, durability, delivery to any backend, timing overhead or
production readiness. Drain is still not wired to host shutdown; the fixture
calls `DrainAsync` itself. The 10 s row makes one run take about 20 s.
