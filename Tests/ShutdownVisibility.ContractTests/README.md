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
  resolved GraphQL field. No handler or callback starts a nested dispatch;
  Core contract checks cover callback-nested dispatches.
- The sink records the budget's active count when each completion is accepted,
  and the listener records it at each histogram point. Sink records are read only once
  every accepted record is published.
- Each check marks its completion and point counts once it has asserted them.
  After the host stops, the fixture compares the counts again, and the check
  fails if anything arrived in between.
- The drain and recovery rows start after one unobserved dispatch publishes
  the Core dispatch histogram in the parent process.

## Cold-start HTTP publication

A fresh child starts the same loopback HTTP adapter, dispatcher and budget with
no initial dispatch. Its listener holds publication of the exact Core dispatch
histogram. A second registered request must return its expected body while the
owner is still held, with one successful completion and zero histogram points.
After release the owner's body and counts must match (two completions, one
point). A third registered request brings the totals to three completions and
two points. The child checks cleanup before emitting its result. A second fresh
child omits the overlapping request and must fail at `cold-overlap` after
cleanup. These checks characterize the cold HTTP path separately from the
primed drain rows.

## Checks

Each control names the marker its broken fixture must trip, and that marker
occurs once in the check it targets.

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
   - Every completion and every histogram point arrives while the budget still
     holds at least one admission (`slot-held`). So each one precedes the
     `DrainAsync` task's completion.
   - After the drain there are exactly 6 completions and 6 points with the same
     outcome multiset, and the gauges read active 0 and closed 1.
   - The response values form a summary that must equal a fixed expected string.
2. **Forced deadline.** The `DrainAsync` wait is canceled after 2 s, then every
   in-flight request is aborted.
   - Cooperative row: two HTTP units and one GraphQL field each yield exactly
     one `canceled` completion within 2 s of the abort. The ADR also allows
     `fault`; these handlers observe their own request token, so Core reports
     `canceled`, and the fixed summary pins that. A 250 ms
     `OperationDeadline` row outside the budget yields one `canceled`
     completion and a 504. The summary must equal a fixed expected string.
   - Separate non-cooperative row: one HTTP unit that ignores cancellation is
     released 10 s after the abort. It must complete exactly once. Its delay
     is reported as a note and does not fail the check.
3. **Recovery.** A three-module plan faults on its last activation. Its first
   module owns a budget and a callback-observed dispatcher.
   - The lifecycle histogram records the two activations, the fault and one
     rollback per activated module.
   - Rollback drains the first budget, which then rejects work without a
     completion.
   - A fresh activation in the same process records success and dispatches
     with a new dispatcher and budget, and its disposal is recorded.
   - This check dispatches in process without a transport, and it reads budget
     state by snapshot rather than gauges.
4. **Failure isolation.** Item 1, the cooperative row of item 2, and item 3 run
   again with a completion callback and
   a measurement listener that both throw after recording. Each summary must
   equal its baseline row's summary.
5. **Controls.** Each control is a broken fixture that must fail with its named
   marker:
   - an undersized sink (`sink-drop`);
   - a dispatcher without the callback (`missing-completions`);
   - a completion delivered after its slot is released (`slot-held`);
   - counting without awaiting the drain (`count-at-drain`);
   - skipping the abort (`abort-window`);
   - a duplicated non-cooperative completion (`noncooperative-once`);
   - counting before the last completion arrives (`late-completion`);
   - starting the lifecycle listener after the faulting activation (`lifecycle`);
   - a bridge that lets an observer failure change the transport result
     (`isolation`).

## Limits

These checks prove visibility on fixture hosts and loopback only. They do not
prove export, durability, delivery to any backend, timing overhead or
production readiness. Drain is still not wired to host shutdown; the fixture
calls `DrainAsync` itself. The 10 s row makes one run take about 30 s.
