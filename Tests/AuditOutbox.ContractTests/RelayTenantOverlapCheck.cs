using System.Text.Json;
using Cehpalon.Engine.Tenancy;

static class RelayTenantOverlapCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task Run(Func<TenantId, Guid, string, TenantChangeAuditRecord> row)
    {
        TenantId a = new("A"), b = new("B");
        var receipt = Guid.NewGuid();
        var rowA = row(a, receipt, "tenant A payload");
        var rowB = row(b, receipt, "tenant B payload");
        var fixtureA = new Fixture();
        var fixtureB = new Fixture();
        var ports = new Ports(fixtureA.Clock, rowA, rowB);
        var relay = TenantChangeAuditOutboxRelay.Activate(true, () => ports, () => ports,
            timeProvider: fixtureA.Clock)!;

        Task Drain(Fixture fixture, TenantId tenant) => fixture.Run(async context =>
        {
            Require(context.Tenant.Equals(tenant), "Dispatcher admitted the wrong tenant.");
            Require(await relay.RelayAsync(context) == 1, "Each relay must acknowledge exactly one row.");
        }, "outbox.relay", tenant: tenant.Value);

        var claimA = new Call("claim", a, ports.FenceA, receipt);
        var appendA = new Call("append", a, ports.FenceA, receipt);
        var attemptA = new Call("ack-attempt", a, ports.FenceA, receipt);
        var ackA = new Call("ack", a, ports.FenceA, receipt);
        var releaseA = new Call("release", a, ports.FenceA, receipt);
        var claimB = new Call("claim", b, ports.FenceB, receipt);
        var appendB = new Call("append", b, ports.FenceB, receipt);
        var attemptB = new Call("ack-attempt", b, ports.FenceB, receipt);
        var ackB = new Call("ack", b, ports.FenceB, receipt);
        var releaseB = new Call("release", b, ports.FenceB, receipt);

        var drainA = Drain(fixtureA, a);
        Task drainB = Task.CompletedTask;
        try
        {
            if (await Task.WhenAny(ports.AAtAck.Task, drainA).WaitAsync(Timeout) == drainA)
                await drainA;
            Require(ports.AAtAck.Task.IsCompletedSuccessfully && !drainA.IsCompleted,
                "A must stop inside acknowledgement.");
            var paused = ports.Snapshot();
            Require(paused.Calls.SequenceEqual([claimA, appendA, attemptA]),
                "A must claim and append its row before pausing.");
            Require(paused.Delivered.SequenceEqual([JsonSerializer.Serialize(rowA)]),
                "Only A's payload may be delivered before B begins.");

            drainB = Drain(fixtureB, b);
            await drainB.WaitAsync(Timeout);
            Require(!drainA.IsCompleted, "B must finish while A is still paused.");
            var overlap = ports.Snapshot();
            Require(overlap.Calls.SequenceEqual([claimA, appendA, attemptA, claimB, appendB, attemptB, ackB, releaseB]),
                "B must use only its own tenant, receipt and fence.");
            Require(overlap.Pending.SequenceEqual([rowA]) &&
                overlap.Fences.SequenceEqual([KeyValuePair.Create(a, ports.FenceA)]),
                "B must leave A's pending row and live fence intact.");
            Require(overlap.Delivered.SequenceEqual([JsonSerializer.Serialize(rowA), JsonSerializer.Serialize(rowB)]),
                "The shared sink must deliver both distinct payloads under the same receipt ID.");
        }
        finally
        {
            ports.ResumeA.TrySetResult();
            await Task.WhenAll(drainA, drainB).WaitAsync(Timeout);
        }

        var completed = ports.Snapshot();
        Require(completed.Calls.SequenceEqual([claimA, appendA, attemptA, claimB, appendB, attemptB, ackB, releaseB, ackA, releaseA]),
            "Resuming A must acknowledge and release only A's fence without another append.");
        Require(completed.Pending.Length == 0 && completed.Fences.Length == 0 && completed.Delivered.Length == 2,
            "Both rows must be delivered with no pending rows or live fences.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Call(string Operation, TenantId Tenant, Guid Fence, Guid Receipt);

    private sealed class Ports(Clock clock, TenantChangeAuditRecord rowA, TenantChangeAuditRecord rowB)
        : ITenantChangeAuditOutboxSource, ITenantChangeAuditIdempotentSink
    {
        private readonly object gate = new();
        private readonly List<TenantChangeAuditRecord> pending = [rowA, rowB];
        private readonly Dictionary<TenantId, Guid> fences = [];
        private readonly Dictionary<(TenantId, Guid), string> delivered = [];
        private readonly List<Call> calls = [];

        public Guid FenceA { get; } = Guid.NewGuid();
        public Guid FenceB { get; } = Guid.NewGuid();
        public TaskCompletionSource AAtAck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeA { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public (Call[] Calls, TenantChangeAuditRecord[] Pending, KeyValuePair<TenantId, Guid>[] Fences, string[] Delivered) Snapshot()
        {
            lock (gate)
                return ([.. calls], [.. pending], [.. fences], [.. delivered.Values]);
        }

        public ValueTask<TenantChangeAuditOutboxLease?> ClaimAsync(
            TenantId tenant, int maximum, TimeSpan leaseDuration, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                var selected = pending.Where(record => record.Receipt.Tenant.Equals(tenant)).Take(maximum).ToArray();
                Require(selected.Length == 1, "Claim must select one seeded tenant row.");
                var fence = tenant.Equals(rowA.Receipt.Tenant) ? FenceA : FenceB;
                fences.Add(tenant, fence);
                calls.Add(new("claim", tenant, fence, selected[0].Receipt.ReceiptId));
                return ValueTask.FromResult<TenantChangeAuditOutboxLease?>(
                    new(tenant, fence, clock.Now + leaseDuration, selected));
            }
        }

        public ValueTask AppendOnceAsync(TenantChangeAuditRecord record, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                var tenant = record.Receipt.Tenant;
                var receipt = record.Receipt.ReceiptId;
                calls.Add(new("append", tenant, fences[tenant], receipt));
                var payload = JsonSerializer.Serialize(record);
                if (!delivered.TryAdd((tenant, receipt), payload))
                    Require(delivered[(tenant, receipt)] == payload, "Conflicting payload for a tenant receipt.");
            }
            return ValueTask.CompletedTask;
        }

        public async ValueTask<bool> AcknowledgeAsync(
            TenantChangeAuditOutboxLease lease, Guid receiptId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
                calls.Add(new("ack-attempt", lease.Tenant, lease.LeaseId, receiptId));

            if (lease.Tenant.Equals(rowA.Receipt.Tenant))
            {
                AAtAck.TrySetResult();
                await ResumeA.Task.WaitAsync(ct);
            }

            lock (gate)
            {
                if (!HasFence(lease) || clock.Now >= lease.ExpiresAtUtc)
                    return false;

                var index = pending.FindIndex(record =>
                    record.Receipt.Tenant.Equals(lease.Tenant) && record.Receipt.ReceiptId == receiptId);
                if (index < 0)
                    return false;

                pending.RemoveAt(index);
                calls.Add(new("ack", lease.Tenant, lease.LeaseId, receiptId));
                return true;
            }
        }

        public ValueTask ReleaseAsync(TenantChangeAuditOutboxLease lease, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                calls.Add(new("release", lease.Tenant, lease.LeaseId, lease.Records.Single().Receipt.ReceiptId));
                Require(HasFence(lease), "Release must hold the exact live tenant fence.");
                fences.Remove(lease.Tenant);
            }
            return ValueTask.CompletedTask;
        }

        private bool HasFence(TenantChangeAuditOutboxLease lease)
            => fences.TryGetValue(lease.Tenant, out var fence) && fence == lease.LeaseId;
    }
}
