# Telemetry contract checks

This executable takes an in-process census of every Engine metric instrument
and checks it against the label budget in the draft #18 observability contract.
It needs no test framework, listener port, provider, exporter or credentials.

```text
dotnet restore Tests/Telemetry.ContractTests/Telemetry.ContractTests.csproj --configfile NuGet.Config --locked-mode
dotnet build Tests/Telemetry.ContractTests/Telemetry.ContractTests.csproj -c Release --no-restore
dotnet Tests/Telemetry.ContractTests/bin/Release/net11.0/Telemetry.ContractTests.dll --output=.local/telemetry-results.json
```

A `MeterListener` starts before the first Engine instrument is published. The
workload then drives:

- every Core dispatch outcome, including one nested and one budgeted invocation;
- every reachable Composition activation, rollback and disposal outcome;
- both budgets on their default meters.

The checks pin the following:

- The published set is exactly two histograms and the budget gauges, with
  their units.
- Dispatch measurements carry only the native `outcome` tag.
- Lifecycle measurements carry only the native `phase` and `outcome` tags.
- Gauges have empty label sets.
- No tag value contains a tenant, context, operation, module or error value.
- A host-selected budget meter name keeps the same instrument names.

The native series bound is 21: 4 Core outcomes, 9 phase/outcome pairs, 3 Core
gauges and 5 tenant gauges. The draft states 23, because it reserves 5 gauge
names on each of 2 meters. Both stay under its proposed 42-series ceiling.

These are local in-process observations. They do not cover exporters, backends,
histogram bucket expansion, overhead, hosted CI or production qualification.
Maturity stays M0.
