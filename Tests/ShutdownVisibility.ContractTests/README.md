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

## Cold-start HTTP and GraphQL publication

A fresh child starts the same loopback HTTP adapter, dispatcher and budget with
no initial dispatch. Its listener holds publication of the exact Core dispatch
histogram. A second registered request must return its expected body while the
owner is still held, with one successful completion and zero histogram points.
After release the owner's body and counts must match (two completions, one
point). A third registered request brings the totals to three completions and
two points. The child checks cleanup before emitting its result. A second fresh
child omits the overlapping request and must fail at `cold-overlap` after
cleanup. A second pair of fresh children repeats the probe and its control with
single-field GraphQL documents over the same host, dispatcher and budget, and
must give the same counts. These checks characterize the cold HTTP and GraphQL
paths separately from the primed drain rows.

## Host-stop recipe

Five rows run the host recipe documented in the HTTP adapter README
(`DrainOnHostStop` in `HostStop.cs`) on a loopback `WebApplication`, each with a
fresh host, budget, sink and listener.

- **Admission at stopping.** While a non-cooperative HTTP unit is held, the host
  starts to stop. The budget closes. A request sent during stop is not admitted:
  it gets no response from the server (refused or reset; seen in every local
  run) or a budget 503, and only a budget answer may reach the bridge. A
  worker-style dispatch receives `operation.capacity_exceeded`. Host stop does
  not complete, and the recipe's `StopAsync` has not begun, while the server
  still waits for the held request. After release the unit returns 200, with
  exactly one success completion and one point.
- **GraphQL at stopping.** One loopback GraphQL field remains admitted at
  capacity two when `ApplicationStopping` fires. The recipe rejects a direct
  probe with `operation.capacity_exceeded` before handler entry. After release,
  the field returns the expected GraphQL data and adds one success completion
  and one dispatch histogram point. The ending budget has zero active
  operations and the sink has zero drops. With the recipe disabled, the probe
  reaches its handler and adds its own observations before the field is
  released. The same admission assertion then fails at `graphql-stop-closed`.
- **GraphQL dispatch after web shutdown.** A separate single-field request
  enters a non-cooperative handler. Once admission closes, the fixture aborts
  the request. Its opt-in bridge passes cancellation to the handler and ends
  the resolver's wait while retaining the actual dispatch task. When the
  server has stopped and the recipe reaches its wait, the request is gone,
  one slot remains active, and completions and points are both zero. The
  recipe must still be pending. Releasing the handler yields one success
  completion, one point and zero active slots or drops. The skip-wait
  control instead records zero completions and points at recipe return.
  Both paths release and join the dispatch and check for late observations
  before evaluating the recorded return counts.
- **Worker unit visible before stop returns.** With no request in flight, a
  worker-style unit is admitted and held, and the host starts to stop. The
  recipe must return only after one completion and one histogram point exist.
  In the skip-wait control the recipe returns with 0 completions, so only the
  recipe's own wait covers such work.
- **Shutdown timeout.** With a 1 s `HostOptions.ShutdownTimeout`, host stop
  returns without fault while the unit is still held. The recipe's wait ended at
  the timeout with nothing recorded, admission stays closed with one admission,
  and after release the unit completes exactly once.

Finding, asserted by the first row (`server-first`): `WebApplicationBuilder`
appends the web server's hosted service in `Build()`, after user services, so
with the default sequential stop the server's graceful wait runs before the
recipe's `StopAsync`. Closing admission in `StoppingAsync` is what stops new
work; the wait in `StopAsync` matters for admitted work the server does not
track. Other host builders, or `ServicesStopConcurrently`, change the order.

## Generic Host Worker stop

A separate M0 row starts an actual test-owned hosted service through
`Host.CreateApplicationBuilder` without a server, broker or provider. Its
dispatch holds one admission while the drain recipe closes the shared budget.
A new dispatch is rejected before handler entry. With sequential stop and
the Worker registered before the drain recipe, the recipe waits first and
Worker `StopAsync` observes exactly one successful completion and one dispatch
point. Both were published while an admission was still active. Reversing the
registrations is the negative control: the Worker stop hook runs before the
drain wait and sees neither observation, failing `generic-host-worker-stop-order`.
Both paths release and join their work. This test does not qualify a production
Worker, broker acknowledgement, concurrent stop, or timing.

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
   - **Over HTTP** (`TransportRecovery.cs`): the same plan, but its middle
     module is a loopback HTTP host serving the first module's budget and
     dispatcher, and it serves one request during activation. Rollback stops
     that host while the core budget is still open (`transport-order`), and
     the lifecycle sequence matches the in-process row. A request to the stopped host
     gets no response and adds no completion or point. A fresh activation
     starts a new host that serves again. After lease disposal that host gives
     no response either and its budget is closed. In all, 3 served requests
     leave exactly 3 success completions and 3 histogram points. Budget state
     is read by snapshot. "No response" means a connection error only; a
     timeout fails the row. This sub-row is not rerun under item 4 and has no
     late-listener control.
   - **Over GraphQL**: the same row sends single-field GraphQL documents to
     the module host's `/graphql` endpoint instead, with exact bodies and the
     same counts. It has no `transport-order` control of its own (the HTTP
     control covers the same disposal path), is not rerun under item 4, and
     has no late-listener control.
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
     (`isolation`);
   - a host without the recipe (`stop-closed` for HTTP, `graphql-stop-closed`
     for the GraphQL fixture after verifying the direct probe reached its handler);
   - concurrent service stop (`server-first`);
   - a rollback that leaves the first HTTP host serving (`transport-rollback`),
     and the same over GraphQL. Each control first requires the leaked host's
     own answer through the selected transport: 503 with
     `operation.capacity_exceeded` over HTTP, and 200 with that code as a
     GraphQL error;
   - an HTTP module that drains the core budget before its host stops
     (`transport-order`);
   - a recipe that skips the drain wait for a worker or a GraphQL dispatch
     that outlives its aborted request (`drain-before-stop` in each case);
   - a recipe that awaits the drain without the shutdown token
     (`timeout-stop`, after a 10 s bound).

## Limits

These checks prove visibility on fixture hosts and loopback only. They do not
prove export, durability, delivery to any backend, timing overhead or
production readiness. The Lane S drain rows still call `DrainAsync` themselves;
the host-stop rows cover the documented recipe on a loopback `WebApplication`
only. The successful GraphQL response covers transport and admission during
stop. Ordering after an abort depends on the test bridge retaining the
dispatch. The default bridge continues to await its dispatch. The separate
worker-style row uses direct dispatch (Engine PR #81).
Other hosts and Worker hosting are outside this fixture. The
10 s rows make one run take about 45 s.
