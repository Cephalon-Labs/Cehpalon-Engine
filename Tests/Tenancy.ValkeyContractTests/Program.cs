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
    var imageId = await docker.RunAsync(default, "image", "inspect", "--format", "{{.Id}}", DockerFixture.Image);
    var container = await docker.RunAsync(default, "create", "--pull=never", "--network=none",
        "--tmpfs", "/data", "--label", docker.OwnerLabel, "--name", docker.Name, DockerFixture.Image,
        "valkey-server", "--save", "", "--appendonly", "no");
    await docker.RunAsync(default, "start", container);

    var configuration = await docker.RunAsync(default, "container", "inspect", "--format",
        "{{.Image}} {{.HostConfig.NetworkMode}} {{len .HostConfig.PortBindings}} {{len .HostConfig.Tmpfs}}", container);
    Require(configuration == $"{imageId} none 0 1", "The container must use the pinned image with no network or ports and one tmpfs.");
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
    cases.Add("pinned local image starts with no external network or published ports");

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

    TenantOperationDispatcher Dispatcher(TenantId member)
    {
        var authority = new FixtureAuthority(member);
        return new(registry, new(authority, new([FixtureAuthority.Issuer], ["fixture"]),
            authority, authority, TimeSpan.FromMinutes(1), authority));
    }

    var dispatcherA = Dispatcher(a);
    var dispatcherB = Dispatcher(b);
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

    var callsBeforeDenial = cacheCalls.Count;
    var factoriesBeforeDenial = factories;
    foreach (var action in new[] { "read", "invalidate" })
    {
        var denied = await dispatcherA.DispatchAsync<CatalogRequest, string?>("catalog." + action, requestB,
            new("local-valkey-fixture"));
        Require(!denied.IsSuccess && denied.Error.Code == "access.denied",
            "An A-only fixture identity must be denied for B.");
        Require(cacheCalls.Count == callsBeforeDenial && factories == factoriesBeforeDenial,
            "Denied operations must stop before handler factory and cache calls.");
        cases.Add("A-only authority targeting B is denied before " + action);
    }

    Require(await Authorized(dispatcherA, "invalidate", requestA) == "1", "A must remove exactly one key.");
    Require(await Authorized(dispatcherA, "read", requestA) is null, "A must observe its own invalidation.");
    Require(await Authorized(dispatcherB, "read", requestB) == "beta", "B must retain its unchanged value.");
    Require(cacheCalls.SequenceEqual(new (string, string)[]
    {
        ("SET", "catalog:A:shared-item"), ("SET", "catalog:B:shared-item"),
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

sealed class FixtureAuthority(TenantId member)
    : IIdentitySource, ITenantMembershipSource, IResourceScopeSource, ITenantAccessPolicy
{
    public const string Issuer = "urn:fixture";
    private readonly PrincipalId principal = new(Issuer, "member-" + member.Value);
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    public ValueTask<IdentitySnapshot?> ResolveAsync(CancellationToken token)
        => ValueTask.FromResult<IdentitySnapshot?>(new(principal, "fixture", now.AddMinutes(-1), now.AddMinutes(10)));

    public ValueTask<TenantMembershipSnapshot?> ResolveAsync(IdentitySnapshot identity, TenantId tenant,
        CancellationToken token)
        => ValueTask.FromResult<TenantMembershipSnapshot?>(tenant.Equals(member) && identity.Principal.Equals(principal)
            ? new(principal, member, true, now.AddMinutes(-1), now.AddMinutes(10), "m1")
            : null);

    public ValueTask<ResourceScopeSnapshot?> ResolveAsync(TenantId tenant, string kind, string id, CancellationToken token)
        => ValueTask.FromResult<ResourceScopeSnapshot?>(new(tenant, kind, id, "r1"));

    public ValueTask<bool> IsAllowedAsync(TenantAccessRequest request, CancellationToken token)
        => ValueTask.FromResult(request.Tenant.Equals(member) && request.Resource.Kind == "catalog");
}

sealed class DockerFixture
{
    public const string Image = "registry-1.docker.io/valkey/valkey@sha256:b94f4063db6015ab2fd39a764c241a107aa176c5e7801742af81f4f8f3cb532a";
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
