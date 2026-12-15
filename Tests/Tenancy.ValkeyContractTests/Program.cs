using System.Diagnostics;
using System.Text.Json;
using Cehpalon.Engine.Core;
using Cehpalon.Engine.Identity;
using Cehpalon.Engine.Tenancy;

if (args is not [var output] || !output.StartsWith("--output=", StringComparison.Ordinal))
    throw new ArgumentException("Specify one fresh result path with --output=.");
var resultPath = Path.GetFullPath(output["--output=".Length..]);
if (File.Exists(resultPath))
    throw new IOException("Retain previous output.");

var docker = new DockerFixture();
var cases = new List<string>();
var cacheCalls = new List<(string Command, string Key)>();
var errors = new List<string>();
try
{
    var image = await docker.RunAsync(default, "image", "inspect", "--format",
        "{{.Id}} {{.Os}} {{.Architecture}}", DockerFixture.Image);
    Require(image == $"{DockerFixture.ConfigDigest} linux amd64", "Expected the pinned Linux amd64 image config.");
    var container = await docker.RunAsync(default, "create", "--pull=never", "--network=none",
        "--tmpfs", "/data", "--label", docker.OwnerLabel, "--name", docker.Name, DockerFixture.Image,
        "valkey-server", "--save", "", "--appendonly", "no");
    await docker.RunAsync(default, "start", container);

    var configuration = await docker.RunAsync(default, "container", "inspect", "--format",
        "{{.Image}} {{.HostConfig.NetworkMode}} {{len .HostConfig.PortBindings}} {{len .HostConfig.Tmpfs}}", container);
    Require(configuration == $"{DockerFixture.ConfigDigest} none 0 1", "The container must use the pinned image with no network or ports and one tmpfs.");
    using var mounts = JsonDocument.Parse(await docker.RunAsync(default, "container", "inspect",
        "--format", "{{json .Mounts}}", container));
    Require(mounts.RootElement.ValueKind is JsonValueKind.Null ||
        mounts.RootElement.EnumerateArray().All(mount => mount.GetProperty("Type").GetString() == "tmpfs"),
        "The fixture must not create or attach any persistent volume or host mount.");
    using var readiness = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (true)
    {
        var status = await docker.InvokeAsync(readiness.Token, "exec", container, "valkey-cli", "--raw", "PING");
        if (status.ExitCode == 0 && status.Output == "PONG")
            break;
        await Task.Delay(TimeSpan.FromMilliseconds(100), readiness.Token);
    }
    var server = await docker.RunAsync(default, "exec", container, "valkey-cli", "--raw", "INFO", "server");
    Require(server.Split('\n', StringSplitOptions.TrimEntries).Contains("valkey_version:9.1.3"),
        "Expected Valkey 9.1.3.");
    cases.Add("pinned Valkey 9.1.3 starts with no external network or published ports");

    var a = new TenantId("A");
    var b = new TenantId("B");
    const string localId = "shared-item";
    const string kind = "catalog";
    var requestA = new CatalogRequest(a, localId);
    var requestB = new CatalogRequest(b, localId);
    var factories = 0;
    var registry = new TenantOperationRegistryBuilder()
        .Register<CatalogRequest, string?>("catalog.write", "write", kind, request => request,
            request => new(request.Tenant, request.LocalId), NewHandler)
        .Register<CatalogRequest, string?>("catalog.read", "read", kind, request => request,
            request => new(request.Tenant, request.LocalId), NewHandler)
        .Register<CatalogRequest, string?>("catalog.invalidate", "invalidate", kind, request => request,
            request => new(request.Tenant, request.LocalId), NewHandler)
        .Build();

    CatalogHandler NewHandler()
    {
        factories++;
        return new CatalogHandler(docker, container, cacheCalls);
    }

    TenantOperationDispatcher Dispatcher(FixtureAuthority authority) =>
        new(registry, new(authority, new([FixtureAuthority.Issuer], ["fixture"]),
            authority, authority, TimeSpan.FromMinutes(1), authority));

    var memberA = new FixtureAuthority(a, "member-A");
    var dispatcherA = Dispatcher(memberA);
    var dispatcherB = Dispatcher(new FixtureAuthority(b, "member-B"));
    async Task<string?> Authorized(TenantOperationDispatcher dispatcher, string action, CatalogRequest request)
    {
        var response = await dispatcher.DispatchAsync<CatalogRequest, string?>("catalog." + action, request,
            new("local-valkey-fixture"));
        Require(response.IsSuccess, "Expected a successful checked invocation.");
        return response.Value;
    }

    Require(await Authorized(dispatcherA, "write", requestA with { Value = "alpha" }) == "OK", "A write failed.");
    Require(await Authorized(dispatcherB, "write", requestB with { Value = "beta" }) == "OK", "B write failed.");
    Require(await Authorized(dispatcherA, "read", requestA) == "alpha", "A must read its own value.");
    Require(await Authorized(dispatcherB, "read", requestB) == "beta", "B must read its own value.");
    cases.Add("same local ID retains different values for A and B");

    async Task DeniedActions(TenantOperationDispatcher dispatcher, CatalogRequest target, string reason)
    {
        foreach (var action in new[] { "read", "write", "invalidate" })
        {
            var callsBefore = cacheCalls.Count;
            var factoriesBefore = factories;
            var request = action == "write" ? target with { Value = "unexpected-overwrite" } : target;
            var denied = await dispatcher.DispatchAsync<CatalogRequest, string?>("catalog." + action, request,
                new("local-valkey-fixture"));
            Require(!denied.IsSuccess && denied.Error.Code == "access.denied",
                $"Expected access.denied for {reason} during {action}.");
            Require(cacheCalls.Count == callsBefore && factories == factoriesBefore,
                $"Expected {reason} to stop before handler creation or cache access during {action}.");
            cases.Add($"{reason} denied before {action}");
        }
    }

    await DeniedActions(dispatcherA, requestB, "A targeting B");
    await DeniedActions(dispatcherB, requestA, "B targeting A");

    // Reuse the same dispatcher after revocation, with A's cached value still present.
    memberA.Revoke();
    await DeniedActions(dispatcherA, requestA, "revoked A membership targeting A");
    Require(memberA.InactiveLookups == 3, "Each action must observe inactive membership afresh.");

    var secondA = Dispatcher(new FixtureAuthority(a, "another-member-A"));
    Require(await Authorized(secondA, "read", requestA) == "alpha", "A changed during the denied calls.");
    Require(await Authorized(dispatcherB, "read", requestB) == "beta", "B changed during the denied calls.");
    cases.Add("both values survive all denied operations");

    Require(await Authorized(secondA, "invalidate", requestA) == "1", "A must remove exactly one key.");
    Require(await Authorized(secondA, "read", requestA) is null, "A must observe its own invalidation.");
    Require(await Authorized(dispatcherB, "read", requestB) == "beta", "B must retain its unchanged value.");
    Require(cacheCalls.SequenceEqual(new (string, string)[]
    {
        ("SET", "catalog:A:shared-item"), ("SET", "catalog:B:shared-item"),
        ("GET", "catalog:A:shared-item"), ("GET", "catalog:B:shared-item"),
        ("GET", "catalog:A:shared-item"), ("GET", "catalog:B:shared-item"),
        ("DEL", "catalog:A:shared-item"), ("GET", "catalog:A:shared-item"), ("GET", "catalog:B:shared-item"),
    }), "Only allowed commands for the actual checked keys may reach Valkey.");
    cases.Add("A invalidation removes one key while B retains its value");
}
catch (Exception error)
{
    errors.Add(error.ToString());
}
finally
{
    try
    {
        await docker.CleanAsync();
        cases.Add("the owned container is absent after cleanup");
    }
    catch (Exception cleanupError)
    {
        errors.Add(cleanupError.ToString());
    }
}

Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
await using var outputStream = new FileStream(resultPath, FileMode.CreateNew, FileAccess.Write);
await JsonSerializer.SerializeAsync(outputStream, new
{
    image = DockerFixture.Image,
    container = docker.Name,
    passed = cases,
    errors,
    cacheCalls = cacheCalls.Select(call => new { call.Command, call.Key }),
    docker.Commands,
}, new JsonSerializerOptions { WriteIndented = true });
return errors.Count == 0 ? 0 : 1;

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed record CatalogRequest(TenantId Tenant, string LocalId, string? Value = null);

sealed class CatalogHandler(DockerFixture docker, string container, List<(string Command, string Key)> calls)
    : ITenantOperationHandler<CatalogRequest, string?>
{
    public async ValueTask<OperationResult<string?>> HandleAsync(CatalogRequest request, TenantOperationContext context,
        CancellationToken token)
    {
        context.DemandAccess(context.Tenant, "catalog", request.LocalId, context.Action);
        var key = $"catalog:{context.Tenant.Value}:{request.LocalId}";
        var command = context.Action switch
        {
            "write" => "SET",
            "read" => "GET",
            "invalidate" => "DEL",
            _ => throw new InvalidOperationException("Unexpected fixture operation."),
        };
        calls.Add((command, key));
        string[] arguments = ["exec", container, "valkey-cli", "--json", command, key];
        if (command == "SET")
            arguments = [.. arguments, request.Value ?? throw new InvalidOperationException("A write requires a value.")];
        using var response = JsonDocument.Parse(await docker.RunAsync(token, arguments));
        var value = response.RootElement;
        return OperationResult<string?>.Success(command == "DEL"
            ? value.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)
            : value.GetString());
    }
}

sealed class FixtureAuthority(TenantId member, string subject)
    : IIdentitySource, ITenantMembershipSource, IResourceScopeSource, ITenantAccessPolicy
{
    public const string Issuer = "urn:fixture";
    private readonly PrincipalId principal = new(Issuer, subject);
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private bool active = true;
    public int InactiveLookups { get; private set; }
    public void Revoke() => active = false;

    public ValueTask<IdentitySnapshot?> ResolveAsync(CancellationToken token)
        => ValueTask.FromResult<IdentitySnapshot?>(new(principal, "fixture", now.AddMinutes(-1), now.AddMinutes(10)));

    public ValueTask<TenantMembershipSnapshot?> ResolveAsync(IdentitySnapshot identity, TenantId tenant,
        CancellationToken token)
    {
        if (!tenant.Equals(member) || !identity.Principal.Equals(principal))
            return ValueTask.FromResult<TenantMembershipSnapshot?>(null);
        if (!active) InactiveLookups++;
        return ValueTask.FromResult<TenantMembershipSnapshot?>(new(principal, member, active,
            now.AddMinutes(-1), now.AddMinutes(10), active ? "m1" : "m2"));
    }

    public ValueTask<ResourceScopeSnapshot?> ResolveAsync(TenantId tenant, string kind, string id, CancellationToken token)
        => ValueTask.FromResult<ResourceScopeSnapshot?>(new(tenant, kind, id, "r1"));

    public ValueTask<bool> IsAllowedAsync(TenantAccessRequest request, CancellationToken token)
        => ValueTask.FromResult(request.Tenant.Equals(member) && request.Resource.Kind == "catalog");
}

sealed class DockerFixture
{
    public const string Image = "registry-1.docker.io/valkey/valkey@sha256:b94f4063db6015ab2fd39a764c241a107aa176c5e7801742af81f4f8f3cb532a";
    public const string ConfigDigest = "sha256:73c18bbc52a293133732c020f09e16aed862ee30885cb1dba5ad52c1b973d5ac";
    public string Name { get; } = "cehpalon-7-valkey-" + Guid.NewGuid().ToString("N");
    public string OwnerLabel => "cehpalon.fixture.owner=" + Name;
    public List<object> Commands { get; } = [];

    public async Task CleanAsync()
    {
        var owned = await FindOwnedAsync();
        if (owned.Length > 0)
        {
            var id = owned.Single();
            var name = await RunAsync(default, "container", "inspect", "--format", "{{.Name}}", id);
            if (name != "/" + Name)
                throw new InvalidOperationException("Refusing to remove a container with a different name.");
            await RunAsync(default, "container", "rm", "--force", "--volumes", id);
        }
        if ((await FindOwnedAsync()).Length != 0)
            throw new InvalidOperationException("The owned container is still present.");
    }

    private async Task<string[]> FindOwnedAsync()
    {
        var result = await RunAsync(default, "container", "ls", "-aq", "--no-trunc", "--filter", "label=" + OwnerLabel);
        return result.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<string> RunAsync(CancellationToken token, params string[] args)
    {
        var result = await InvokeAsync(token, args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Docker CLI exited with {result.ExitCode}: {result.Error}");
        return result.Output;
    }

    public async Task<(int ExitCode, string Output, string Error)> InvokeAsync(CancellationToken token, params string[] args)
    {
        Commands.Add(new { executable = "docker", args });
        var start = new ProcessStartInfo("docker")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in args)
            start.ArgumentList.Add(argument);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        deadline.Token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Docker CLI did not start.");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!child.HasExited)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { }
            }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            throw;
        }
        var output = (await stdout).TrimEnd();
        var error = (await stderr).TrimEnd();
        Commands.Add(new { child.ExitCode, output, error });
        return (child.ExitCode, output, error);
    }
}
