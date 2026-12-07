# Telemetry contract checks

This executable takes an in-process census of the metric instruments that the
referenced Engine assemblies publish under its workload. It checks them against
the label budget in the draft #18 observability contract. A source scan of
`src/` adds a backstop for instruments that the workload cannot publish.
It needs no test framework, listener port, provider, exporter or credentials.

```text
dotnet restore Tests/Telemetry.ContractTests/Telemetry.ContractTests.csproj --configfile NuGet.Config --locked-mode
dotnet build Tests/Telemetry.ContractTests/Telemetry.ContractTests.csproj -c Release --no-restore
dotnet Tests/Telemetry.ContractTests/bin/Release/net11.0/Telemetry.ContractTests.dll --output=.local/telemetry-results.json
```

A `MeterListener` enables instruments on `Cehpalon.*` meters and any
instrument named `cehpalon.*`. The workload then drives:

- every Core dispatch outcome, including one nested and one budgeted invocation;
- every reachable Composition activation, rollback and disposal outcome;
- both budgets on their default meters, collected while one Core admission is
  held open.

The checks pin the following:

- The published set is exactly two histograms and the budget gauges, with
  their units.
- Dispatch measurements carry only the native `outcome` tag.
- Lifecycle measurements carry only the native `phase` and `outcome` tags, with
  one record per module attempt.
- Gauges have empty label sets and report the held admission and capacities.
- The `src/` declarations are exactly the 10 censused instruments.
- No tag value contains a tenant, context, operation, module or error value.
- A host-selected budget meter name keeps the same instrument names.

The workload produces 19 series: 4 dispatch outcomes, 7 lifecycle pairs and 8
gauges on the default meters. With all 9 declared lifecycle pairs, the default
meters allow 21 series. The draft's 23 is the worst case under its two-meter rule,
for example two tenant budgets on two meters. All of these stay under the
proposed 42-series ceiling.

These are local in-process observations. They do not cover exporters, backends,
histogram bucket expansion, overhead, hosted CI or production qualification.
Maturity stays M0.
