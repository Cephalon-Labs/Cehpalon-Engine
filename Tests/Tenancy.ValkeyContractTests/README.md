# Tenant-scoped Valkey catalog fixture

This optional M0 fixture for [Engine #7](https://github.com/Cephalon-Labs/Cehpalon-Engine/issues/7) exercises the tenant dispatcher against Valkey 9.1.3. It keeps the cache outside stock, identity and authorization decisions. It uses synthetic in-process authority and a disposable Linux amd64 container with no external network, published ports or persistent storage.

## Run from the Engine root

Use the SDK selected by `global.json` and an owned local Linux Docker daemon. Pull the pinned image before running. The fixture checks the config digest, server version and container configuration. Choose a fresh absolute report path for each attempt.

```bash
project=Tests/Tenancy.ValkeyContractTests/Tenancy.ValkeyContractTests.csproj
docker pull --platform linux/amd64 registry-1.docker.io/valkey/valkey@sha256:b94f4063db6015ab2fd39a764c241a107aa176c5e7801742af81f4f8f3cb532a
dotnet restore "$project" --configfile NuGet.Config --locked-mode
dotnet build "$project" -c Release --no-restore -warnaserror
dotnet run --project "$project" -c Release --no-build -- "--output=$PWD/.local/valkey/attempt-01.json"
```

The [dedicated Ubuntu workflow](../../.github/workflows/valkey-tenant-contracts.yml) runs separately from portable W1. Keep the full report private because it contains Docker diagnostics. The hosted summary includes only the pinned image, passed case names and synthetic key trace.

## Acceptance checks

1. A and B write and read distinct values for the same local item ID. The handler checks the operation scope and builds each key from the checked tenant and item ID.
2. Attempt all three actions (read, write with a real replacement value, invalidate) in both directions across tenants. Each call must return `access.denied` before handler creation or cache access.
3. Revoke A's membership with both keys still populated. Repeat the three actions against A through the original dispatcher. Each call must observe inactive membership afresh and deny before the factory and cache.
4. A different authorized member of A and the original member of B read the unchanged values. A invalidates exactly one key, then sees a miss while B still reads its original value.
5. Require exactly two SETs, four GETs, one DEL and two final GETs on the expected keys in order. Verify removal of the owned container. A passing report contains 14 cases and no errors.

The test covers dispatch-time membership checks and catalog-key isolation. It leaves external identity, expiry, distributed failover, concurrent cache fills, invalidation races and performance qualification open.
