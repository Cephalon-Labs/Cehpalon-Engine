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

        var drainA = Drain(fixtureA, a);
        Task drainB = Task.CompletedTask;
        Call[] expected = [];
        try
        {
            if (await Task.WhenAny(ports.AAtAck.Task, drainA).WaitAsync(Timeout) == drainA)
                await drainA;
            Require(ports.AAtAck.Task.IsCompletedSuccessfully && !drainA.IsCompleted,
                "A must stop inside acknowledgement.");
            var paused = ports.Snapshot();
            var leaseA = paused.Fences.Single().Value;
            var claimA = new Call("claim", a, leaseA, receipt);
            var appendA = new Call("append", a, leaseA, receipt);
            var attemptA = new Call("ack-attempt", a, leaseA, receipt);
            var ackA = new Call("ack", a, leaseA, receipt);
            var releaseA = new Call("release", a, leaseA, receipt);
            Require(paused.Calls.SequenceEqual([claimA, appendA, attemptA]),
                "A must claim and append its row before pausing.");
            Require(paused.Delivered.SequenceEqual([JsonSerializer.Serialize(rowA)]),
                "Only A's payload may be delivered before B begins.");

            drainB = Drain(fixtureB, b);
            await drainB.WaitAsync(Timeout);
            Require(!drainA.IsCompleted, "B must finish while A is still paused.");
            var overlap = ports.Snapshot();
            var leaseB = overlap.Calls.Single(call => call.Operation == "claim" && call.Tenant.Equals(b)).Fence;
            Require(leaseB != leaseA, "The two claims must have distinct fences.");
            var claimB = new Call("claim", b, leaseB, receipt);
            var appendB = new Call("append", b, leaseB, receipt);
            var attemptB = new Call("ack-attempt", b, leaseB, receipt);
            var ackB = new Call("ack", b, leaseB, receipt);
            var releaseB = new Call("release", b, leaseB, receipt);

            expected = [claimA, appendA, attemptA, claimB, appendB, attemptB, ackB, releaseB, ackA, releaseA];
            Require(overlap.Calls.SequenceEqual([claimA, appendA, attemptA, claimB, appendB, attemptB, ackB, releaseB]),
                "B must use only its own tenant, receipt and fence.");
            Require(overlap.Pending.SequenceEqual([rowA]) &&
                overlap.Fences.SequenceEqual([KeyValuePair.Create(a, leaseA)]),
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
        Require(completed.Calls.SequenceEqual(expected),
            "Resuming A must acknowledge and release only A's fence without another append.");
        Require(completed.Pending.Length == 0 && completed.Fences.Length == 0 && completed.Delivered.Length == 2,
            "Both rows must be delivered with no pending rows or live fences.");
    }

    public static async Task RunCancellationAndReplay(Func<TenantId, Guid, string, TenantChangeAuditRecord> row)
    {
        TenantId a = new("A"), b = new("B");
        var receipt = Guid.NewGuid();
        var rowA = row(a, receipt, "tenant A payload");
        var rowB = row(b, receipt, "tenant B payload");
        var fixtureA = new Fixture();
        var fixtureB = new Fixture();
        var ports = new Ports(fixtureA.Clock, rowA, rowB, pauseB: true);
        var relay = TenantChangeAuditOutboxRelay.Activate(true, () => ports, () => ports,
            timeProvider: fixtureA.Clock)!;
        using var cancelA = new CancellationTokenSource();
        using var retryToken = new CancellationTokenSource();

        var drainA = fixtureA.Run(async context =>
        {
            Require(context.Tenant.Equals(a), "Dispatcher must admit tenant A.");
            try
            {
                await relay.RelayAsync(context, cancellationToken: cancelA.Token);
                throw new InvalidOperationException("Tenant A must fail when its caller cancels.");
            }
            catch (TenantChangeAuditOutboxRelayException error)
            {
                Require(error.AcknowledgedCount == 0 && error.MayHaveDelivered &&
                    error.PrimaryFailure is OperationCanceledException cancellation &&
                    cancellation.CancellationToken == cancelA.Token && cancelA.IsCancellationRequested &&
                    error.ReleaseFailure is null,
                    "A must report cancellation after possible delivery and successful cleanup.");
            }
        }, "outbox.relay", tenant: a.Value);

        var drainB = Task.CompletedTask;
        var replayA = Task.CompletedTask;
        Call[] expected = [];
        var payloads = new[] { JsonSerializer.Serialize(rowA), JsonSerializer.Serialize(rowB) };

        try
        {
            await ports.AAtAck.Task.WaitAsync(Timeout);
            drainB = fixtureB.Run(async context =>
            {
                Require(context.Tenant.Equals(b), "Dispatcher must admit tenant B.");
                Require(await relay.RelayAsync(context) == 1, "B must acknowledge exactly one row.");
            }, "outbox.relay", tenant: b.Value);
            await ports.BAtAck.Task.WaitAsync(Timeout);
            Require(!drainA.IsCompleted && !drainB.IsCompleted, "Both acknowledgements must be pending.");
            var paused = ports.Snapshot();
            var leaseA = paused.Fences.Single(fence => fence.Key.Equals(a)).Value;
            var leaseB = paused.Fences.Single(fence => fence.Key.Equals(b)).Value;
            Require(leaseA != leaseB, "The original claims must have distinct fences.");
            var beforeCancellation = new Call[]
            {
                new("claim", a, leaseA, receipt),
                new("append", a, leaseA, receipt),
                new("ack-attempt", a, leaseA, receipt),
                new("claim", b, leaseB, receipt),
                new("append", b, leaseB, receipt),
                new("ack-attempt", b, leaseB, receipt)
            };
            var releaseA = new Call("release", a, leaseA, receipt);
            var fenceA = KeyValuePair.Create(a, leaseA);
            var fenceB = KeyValuePair.Create(b, leaseB);
            Require(paused.Calls.SequenceEqual(beforeCancellation) &&
                paused.Pending.SequenceEqual([rowA, rowB]) && paused.Fences.SequenceEqual([fenceA, fenceB]) &&
                paused.Delivered.SequenceEqual(payloads),
                "Both deliveries must retain their own pending row and live fence before cancellation.");

            cancelA.Cancel();
            await drainA.WaitAsync(Timeout);
            Require(!drainB.IsCompleted, "A must finish cleanup while B is still waiting.");
            var cancelled = ports.Snapshot();
            Require(cancelled.Calls.SequenceEqual([.. beforeCancellation, releaseA]) &&
                cancelled.Pending.SequenceEqual([rowA, rowB]) && cancelled.Fences.SequenceEqual([fenceB]) &&
                cancelled.Delivered.SequenceEqual(payloads),
                "A must release only its own fence without acknowledging either row or changing either payload.");

            replayA = fixtureA.Run(async context =>
            {
                Require(context.Tenant.Equals(a), "Dispatcher must admit tenant A for replay.");
                Require(await relay.RelayAsync(context, cancellationToken: retryToken.Token) == 1,
                    "A must acknowledge exactly one row on replay.");
            }, "outbox.relay", tenant: a.Value);

            await ports.ReplayAtAck.Task.WaitAsync(Timeout);
            Require(!replayA.IsCompleted && !drainB.IsCompleted,
                "Both replay A and original B must be waiting for acknowledgement.");
            var replayPaused = ports.Snapshot();
            var replayLease = replayPaused.Fences.Single(fence => fence.Key.Equals(a)).Value;
            Require(replayLease != leaseA && replayLease != leaseB, "Replay must acquire a new fence.");
            Call[] beforeReplayAck = [.. beforeCancellation, releaseA,
                new("claim", a, replayLease, receipt), new("append", a, replayLease, receipt),
                new("ack-attempt", a, replayLease, receipt)];
            Require(replayPaused.Calls.SequenceEqual(beforeReplayAck) &&
                replayPaused.Pending.SequenceEqual([rowA, rowB]) &&
                replayPaused.Fences.Contains(fenceB) && replayPaused.Fences.Length == 2 &&
                replayPaused.Delivered.SequenceEqual(payloads),
                "A's second append must keep one stored A payload and preserve B's pending row and fence.");

            ports.ResumeReplay.TrySetResult();
            await replayA.WaitAsync(Timeout);
            Require(!drainB.IsCompleted, "Replay A must finish while B is still waiting.");
            Call[] afterReplay = [.. beforeReplayAck, new("ack", a, replayLease, receipt),
                new("release", a, replayLease, receipt)];
            var replayed = ports.Snapshot();
            Require(replayed.Calls.SequenceEqual(afterReplay) &&
                replayed.Pending.SequenceEqual([rowB]) && replayed.Fences.SequenceEqual([fenceB]) &&
                replayed.Delivered.SequenceEqual(payloads),
                "Replay must acknowledge and release only A's new lease while B retains its original state.");

            expected = [.. afterReplay, new("ack", b, leaseB, receipt), new("release", b, leaseB, receipt)];
            ports.ResumeB.TrySetResult();
            await drainB.WaitAsync(Timeout);
        }
        finally
        {
            ports.ResumeA.TrySetResult();
            ports.ResumeB.TrySetResult();
            ports.ResumeReplay.TrySetResult();
            await Task.WhenAll(drainA, drainB, replayA).WaitAsync(Timeout);
        }

        var completed = ports.Snapshot();
        Require(completed.Calls.SequenceEqual(expected) &&
            completed.Pending.Length == 0 && completed.Fences.Length == 0 &&
            completed.Delivered.SequenceEqual(payloads),
            "B must acknowledge and release its original fence, leaving only the two original payloads.");
    }

    public static Task RunSinkFaultIsolation(Func<TenantId, Guid, string, TenantChangeAuditRecord> row)
        => RunSinkFault(row, recover: false);

    public static Task RunSinkFaultRecovery(Func<TenantId, Guid, string, TenantChangeAuditRecord> row)
        => RunSinkFault(row, recover: true);

    private static async Task RunSinkFault(
        Func<TenantId, Guid, string, TenantChangeAuditRecord> row, bool recover)
    {
        TenantId a = new("A"), b = new("B");
        var receipt = Guid.NewGuid();
        var rowA = row(a, receipt, "tenant A payload");
        var rowB = row(b, receipt, "tenant B payload");
        var fixtureA = new Fixture();
        var fixtureB = new Fixture();
        var sinkFailure = new InvalidOperationException("Sink failed after storing tenant A's record.");
        var ports = new Ports(fixtureA.Clock, rowA, rowB, pauseB: true, faultAfterStoreA: sinkFailure);
        var relay = TenantChangeAuditOutboxRelay.Activate(true, () => ports, () => ports,
            timeProvider: fixtureA.Clock)!;
        var payloadA = JsonSerializer.Serialize(rowA);
        var payloadB = JsonSerializer.Serialize(rowB);

        var drainB = fixtureB.Run(async context =>
        {
            Require(context.Tenant.Equals(b), "Dispatcher must admit tenant B.");
            Require(await relay.RelayAsync(context) == 1, "B must acknowledge exactly one row.");
        }, "outbox.relay", tenant: b.Value);
        var drainA = Task.CompletedTask;
        Call[] expected = [];

        try
        {
            if (await Task.WhenAny(ports.BAtAck.Task, drainB).WaitAsync(Timeout) == drainB)
                await drainB;
            Require(ports.BAtAck.Task.IsCompletedSuccessfully && !drainB.IsCompleted,
                "B must stop inside acknowledgement before A starts.");
            var paused = ports.Snapshot();
            var fenceB = paused.Fences.Single();
            var leaseB = fenceB.Value;
            Call[] beforeFault = [new("claim", b, leaseB, receipt), new("append", b, leaseB, receipt),
                new("ack-attempt", b, leaseB, receipt)];
            Require(fenceB.Key.Equals(b) && paused.Calls.SequenceEqual(beforeFault) &&
                paused.Pending.SequenceEqual([rowA, rowB]) && paused.Delivered.SequenceEqual([payloadB]),
                "B must retain its pending row, live fence and stored payload while paused.");

            drainA = fixtureA.Run(async context =>
            {
                Require(context.Tenant.Equals(a), "Dispatcher must admit tenant A.");
                try
                {
                    await relay.RelayAsync(context);
                    throw new InvalidOperationException("A's sink must fail after storing its payload.");
                }
                catch (TenantChangeAuditOutboxRelayException error)
                {
                    Require(ReferenceEquals(error.PrimaryFailure, sinkFailure) && error.AcknowledgedCount == 0 &&
                        error.MayHaveDelivered && error.ReleaseFailure is null,
                        "A must report the original sink failure, possible delivery and successful cleanup.");
                }
            }, "outbox.relay", tenant: a.Value);
            await drainA.WaitAsync(Timeout);
            Require(!drainB.IsCompleted && !ports.ResumeB.Task.IsCompleted,
                "B must remain paused through A's failure and cleanup.");

            var faulted = ports.Snapshot();
            var leaseA = faulted.Calls.Single(call => call.Operation == "claim" && call.Tenant.Equals(a)).Fence;
            Call[] afterFault = [.. beforeFault, new("claim", a, leaseA, receipt),
                new("append", a, leaseA, receipt), new("release", a, leaseA, receipt)];
            Require(leaseA != leaseB && faulted.Calls.SequenceEqual(afterFault) &&
                faulted.Pending.SequenceEqual([rowA, rowB]) && faulted.Fences.SequenceEqual([fenceB]) &&
                faulted.Delivered.SequenceEqual([payloadB, payloadA]),
                "A must store its payload once and release only its own fence without attempting acknowledgement.");

            expected = [.. afterFault, new("ack", b, leaseB, receipt), new("release", b, leaseB, receipt)];
        }
        finally
        {
            ports.ResumeA.TrySetResult();
            ports.ResumeB.TrySetResult();
            await Task.WhenAll(drainA, drainB).WaitAsync(Timeout);
        }

        var completed = ports.Snapshot();
        Require(completed.Calls.SequenceEqual(expected) && completed.Pending.SequenceEqual([rowA]) &&
            completed.Fences.Length == 0 && completed.Delivered.SequenceEqual([payloadB, payloadA]),
            "B must acknowledge and release its original fence while A remains pending and both payloads remain stored.");

        if (recover)
            await VerifySinkFaultRecovery(ports, relay, a, b, receipt, payloadA, payloadB, completed.Calls);
    }

    private static async Task VerifySinkFaultRecovery(Ports ports, TenantChangeAuditOutboxRelay relay,
        TenantId a, TenantId b, Guid receipt, string payloadA, string payloadB, Call[] beforeRetry)
    {
        AppendAttempt[] initialAttempts = [new(b, receipt, payloadB), new(a, receipt, payloadA)];
        Require(ports.Snapshot().Attempts.SequenceEqual(initialAttempts),
            "Each tenant must have attempted to append its original payload once before retry.");

        var retry = new Fixture().Run(async context =>
        {
            Require(context.Tenant.Equals(a), "Dispatcher must freshly admit tenant A for retry.");
            Require(await relay.RelayAsync(context) == 1, "A's retry must acknowledge exactly one row.");
        }, "outbox.relay", tenant: a.Value);

        Call[] expected;
        AppendAttempt[] expectedAttempts = [.. initialAttempts, new(a, receipt, payloadA)];
        try
        {
            if (await Task.WhenAny(ports.ReplayAtAck.Task, retry).WaitAsync(Timeout) == retry)
                await retry;
            var paused = ports.Snapshot();
            var newFence = paused.Fences.Single();
            var originalFence = beforeRetry.Single(call => call.Operation == "claim" && call.Tenant.Equals(a)).Fence;
            Call[] retryCalls = [.. beforeRetry, new("claim", a, newFence.Value, receipt),
                new("append", a, newFence.Value, receipt), new("ack-attempt", a, newFence.Value, receipt)];
            Require(ports.ReplayAtAck.Task.IsCompletedSuccessfully && !retry.IsCompleted &&
                newFence.Key.Equals(a) && newFence.Value != originalFence &&
                paused.Calls.SequenceEqual(retryCalls) && paused.Attempts.SequenceEqual(expectedAttempts) &&
                paused.Delivered.SequenceEqual([payloadB, payloadA]),
                "Only A may retry its original payload under a new fence, with no new stored record.");
            expected = [.. retryCalls, new("ack", a, newFence.Value, receipt),
                new("release", a, newFence.Value, receipt)];
        }
        finally
        {
            ports.ResumeReplay.TrySetResult();
            await retry.WaitAsync(Timeout);
        }

        var recovered = ports.Snapshot();
        Require(recovered.Calls.SequenceEqual(expected) && recovered.Attempts.SequenceEqual(expectedAttempts) &&
            recovered.Pending.Length == 0 && recovered.Fences.Length == 0 &&
            recovered.Delivered.SequenceEqual([payloadB, payloadA]),
            "Only A may acknowledge and release on retry, leaving one stored payload per tenant and no pending work.");
    }

    public static async Task RunStaleRelease(Func<TenantId, Guid, string, TenantChangeAuditRecord> row)
    {
        TenantId a = new("A"), b = new("B");
        var receipt = Guid.NewGuid();
        var rowA = row(a, receipt, "tenant A payload");
        var rowB = row(b, receipt, "tenant B payload");
        var clock = new Clock();
        var sinkFailure = new InvalidOperationException("Sink failed after storing tenant A's record.");
        var ports = new Ports(clock, rowA, rowB, pauseB: true, faultAfterStoreA: sinkFailure,
            pauseFirstReleaseA: true);
        var currentRelay = TenantChangeAuditOutboxRelay.Activate(true, () => ports, () => ports,
            leaseDuration: TimeSpan.FromSeconds(15), timeProvider: clock)!;
        var oldRelay = TenantChangeAuditOutboxRelay.Activate(true, () => ports, () => ports,
            leaseDuration: TimeSpan.FromSeconds(1), timeProvider: clock)!;
        var payloadA = JsonSerializer.Serialize(rowA);
        var payloadB = JsonSerializer.Serialize(rowB);
        AppendAttempt[] expectedAppends = [new(b, receipt, payloadB), new(a, receipt, payloadA),
            new(a, receipt, payloadA)];

        Task StartCurrent(TenantId tenant) => new Fixture().Run(async context =>
        {
            Require(context.Tenant.Equals(tenant), "The dispatcher must admit the requested tenant.");
            Require(await currentRelay.RelayAsync(context) == 1, "The current claim must acknowledge one row.");
        }, "outbox.relay", tenant: tenant.Value);

        var drainB = StartCurrent(b);
        Task oldA = Task.CompletedTask;
        Task newA = Task.CompletedTask;
        try
        {
            await RequirePaused(ports.BAtAck.Task, drainB, Timeout);
            var leaseB = ports.Snapshot().Claims.Single();
            Call[] beforeA = [new("claim", b, leaseB.LeaseId, receipt),
                new("append", b, leaseB.LeaseId, receipt), new("ack-attempt", b, leaseB.LeaseId, receipt)];
            Require(leaseB.Tenant.Equals(b), "B must hold the first claim.");

            oldA = new Fixture().Run(async context =>
            {
                Require(context.Tenant.Equals(a), "The dispatcher must admit tenant A.");
                try
                {
                    await oldRelay.RelayAsync(context);
                    throw new InvalidOperationException("The first A append must fail after storage.");
                }
                catch (TenantChangeAuditOutboxRelayException error)
                {
                    Require(ReferenceEquals(error.PrimaryFailure, sinkFailure) && error.AcknowledgedCount == 0 &&
                        error.MayHaveDelivered && error.ReleaseFailure is null,
                        "The old relay must retain its sink failure after the stale release completes.");
                }
            }, "outbox.relay", tenant: a.Value);

            var releaseWindow = TimeSpan.FromSeconds(4);
            await RequirePaused(ports.OldAAtRelease.Task, oldA, releaseWindow);
            var beforeExpiry = ports.Snapshot();
            var oldLease = beforeExpiry.Claims.Single(claim => claim.Tenant.Equals(a));
            Call[] beforeReclaim = [.. beforeA, new("claim", a, oldLease.LeaseId, receipt),
                new("append", a, oldLease.LeaseId, receipt)];
            Require(beforeExpiry.Calls.SequenceEqual(beforeReclaim) &&
                beforeExpiry.Pending.SequenceEqual([rowA, rowB]) &&
                beforeExpiry.Attempts.SequenceEqual(expectedAppends.Take(2)) && clock.Now < oldLease.ExpiresAtUtc,
                "Old A must reach cleanup with its initial claim and both rows still pending.");

            clock.Advance(TimeSpan.FromSeconds(2));
            Require(clock.Now >= oldLease.ExpiresAtUtc && clock.Now < leaseB.ExpiresAtUtc,
                "Only the old A claim must expire.");
            newA = StartCurrent(a);
            await RequirePaused(ports.ReplayAtAck.Task, newA, releaseWindow);
            var beforeRelease = ports.Snapshot();
            var newLease = beforeRelease.Claims.Single(claim => claim.Tenant.Equals(a));
            Call[] beforeCleanup = [.. beforeReclaim, new("claim", a, newLease.LeaseId, receipt),
                new("append", a, newLease.LeaseId, receipt), new("ack-attempt", a, newLease.LeaseId, receipt)];
            Require(!oldA.IsCompleted && !drainB.IsCompleted &&
                newLease.LeaseId != oldLease.LeaseId && newLease.LeaseId != leaseB.LeaseId &&
                clock.Now < newLease.ExpiresAtUtc && beforeRelease.Claims.Length == 2 &&
                beforeRelease.Claims.Contains(leaseB) && beforeRelease.Pending.SequenceEqual([rowA, rowB]) &&
                beforeRelease.Calls.SequenceEqual(beforeCleanup) &&
                beforeRelease.Attempts.SequenceEqual(expectedAppends),
                "Both current claims and both rows must be intact while old A cleanup is paused.");

            ports.ResumeOldARelease.TrySetResult();
            await oldA.WaitAsync(releaseWindow);
            var afterRelease = ports.Snapshot();
            Call[] afterCleanup = [.. beforeCleanup, new("release-attempt", a, oldLease.LeaseId, receipt)];
            Require(!newA.IsCompleted && !drainB.IsCompleted &&
                afterRelease.Calls.SequenceEqual(afterCleanup) &&
                afterRelease.Pending.SequenceEqual(beforeRelease.Pending) &&
                afterRelease.Claims.SequenceEqual(beforeRelease.Claims) &&
                afterRelease.Stored.SequenceEqual(beforeRelease.Stored) &&
                afterRelease.Attempts.SequenceEqual(expectedAppends),
                "Stale cleanup must use the original fence and change neither current claim nor pending row.");

            ports.ResumeReplay.TrySetResult();
            await newA.WaitAsync(Timeout);
            var afterNewA = ports.Snapshot();
            Require(!drainB.IsCompleted && afterNewA.Pending.SequenceEqual([rowB]) &&
                afterNewA.Claims.SequenceEqual([leaseB]),
                "Completing new A must leave only B's original row and claim.");

            ports.ResumeB.TrySetResult();
            await drainB.WaitAsync(Timeout);
            var completed = ports.Snapshot();
            Call[] expectedCalls = [.. afterCleanup, new("ack", a, newLease.LeaseId, receipt),
                new("release-attempt", a, newLease.LeaseId, receipt), new("release", a, newLease.LeaseId, receipt),
                new("ack", b, leaseB.LeaseId, receipt), new("release-attempt", b, leaseB.LeaseId, receipt),
                new("release", b, leaseB.LeaseId, receipt)];
            Require(completed.Calls.SequenceEqual(expectedCalls) && completed.Pending.Length == 0 &&
                completed.Claims.Length == 0 && completed.Attempts.SequenceEqual(expectedAppends) &&
                completed.Stored.Length == 2 &&
                completed.Stored.Contains(new((a, receipt), payloadA)) &&
                completed.Stored.Contains(new((b, receipt), payloadB)),
                "Each current claim must acknowledge and release once with one stored payload per tenant receipt.");
        }
        finally
        {
            ports.ResumeOldARelease.TrySetResult();
            ports.ResumeA.TrySetResult();
            ports.ResumeReplay.TrySetResult();
            ports.ResumeB.TrySetResult();
            await Task.WhenAll(oldA, newA, drainB).WaitAsync(Timeout);
        }
    }

    private static async Task RequirePaused(Task signal, Task operation, TimeSpan timeout)
    {
        if (await Task.WhenAny(signal, operation).WaitAsync(timeout) == operation)
            await operation;
        Require(signal.IsCompletedSuccessfully && !operation.IsCompleted,
            "The relay must reach the expected barrier and stay pending.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record Call(string Operation, TenantId Tenant, Guid Fence, Guid Receipt);

    private sealed record AppendAttempt(TenantId Tenant, Guid Receipt, string Payload);

    private sealed class Ports(Clock clock, TenantChangeAuditRecord rowA, TenantChangeAuditRecord rowB,
        bool pauseB = false, Exception? faultAfterStoreA = null, bool pauseFirstReleaseA = false)
        : ITenantChangeAuditOutboxSource, ITenantChangeAuditIdempotentSink
    {
        private readonly object gate = new();
        private readonly List<TenantChangeAuditRecord> pending = [rowA, rowB];
        private readonly Dictionary<TenantId, TenantChangeAuditOutboxLease> fences = [];
        private readonly Dictionary<(TenantId, Guid), string> delivered = [];
        private readonly List<Call> calls = [];
        private readonly List<AppendAttempt> appendAttempts = [];

        public TaskCompletionSource AAtAck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeA { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReplayAtAck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeReplay { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BAtAck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource OldAAtRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeOldARelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public (Call[] Calls, TenantChangeAuditRecord[] Pending, KeyValuePair<TenantId, Guid>[] Fences,
            string[] Delivered, AppendAttempt[] Attempts, TenantChangeAuditOutboxLease[] Claims,
            KeyValuePair<(TenantId, Guid), string>[] Stored) Snapshot()
        {
            lock (gate)
                return ([.. calls], [.. pending], [.. fences.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.LeaseId))],
                    [.. delivered.Values], [.. appendAttempts], [.. fences.Values], [.. delivered]);
        }

        public ValueTask<TenantChangeAuditOutboxLease?> ClaimAsync(
            TenantId tenant, int maximum, TimeSpan leaseDuration, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                var selected = pending.Where(record => record.Receipt.Tenant.Equals(tenant)).Take(maximum).ToArray();
                Require(selected.Length == 1, "Claim must select one seeded tenant row.");
                if (fences.TryGetValue(tenant, out var previous))
                    Require(pauseFirstReleaseA && clock.Now >= previous.ExpiresAtUtc,
                        "Only an expired provider claim may be replaced.");
                var lease = new TenantChangeAuditOutboxLease(tenant, Guid.NewGuid(), clock.Now + leaseDuration, selected);
                fences[tenant] = lease;
                calls.Add(new("claim", tenant, lease.LeaseId, selected[0].Receipt.ReceiptId));
                return ValueTask.FromResult<TenantChangeAuditOutboxLease?>(lease);
            }
        }

        public ValueTask AppendOnceAsync(TenantChangeAuditRecord record, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                var tenant = record.Receipt.Tenant;
                var receipt = record.Receipt.ReceiptId;
                calls.Add(new("append", tenant, fences[tenant].LeaseId, receipt));
                var payload = JsonSerializer.Serialize(record);
                appendAttempts.Add(new(tenant, receipt, payload));
                var inserted = delivered.TryAdd((tenant, receipt), payload);
                if (!inserted)
                    Require(delivered[(tenant, receipt)] == payload, "Conflicting payload for a tenant receipt.");
                if (inserted && faultAfterStoreA is not null && tenant.Equals(rowA.Receipt.Tenant))
                    return ValueTask.FromException(faultAfterStoreA);
            }
            return ValueTask.CompletedTask;
        }

        public async ValueTask<bool> AcknowledgeAsync(
            TenantChangeAuditOutboxLease lease, Guid receiptId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var isA = lease.Tenant.Equals(rowA.Receipt.Tenant);
            bool isReplay;
            lock (gate)
            {
                isReplay = isA && calls.First(call => call.Operation == "claim" &&
                    call.Tenant.Equals(lease.Tenant)).Fence != lease.LeaseId;
                calls.Add(new("ack-attempt", lease.Tenant, lease.LeaseId, receiptId));
            }

            if (isReplay)
            {
                ReplayAtAck.TrySetResult();
                await ResumeReplay.Task.WaitAsync(ct);
            }
            else if (isA)
            {
                AAtAck.TrySetResult();
                await ResumeA.Task.WaitAsync(ct);
            }
            else if (pauseB)
            {
                BAtAck.TrySetResult();
                await ResumeB.Task.WaitAsync(ct);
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

        public async ValueTask ReleaseAsync(TenantChangeAuditOutboxLease lease, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Require(ct.CanBeCanceled, "Release must have a bounded cleanup token.");
            var tenant = lease.Tenant;
            var receipt = lease.Records.Single().Receipt.ReceiptId;
            if (pauseFirstReleaseA && tenant.Equals(rowA.Receipt.Tenant) &&
                OldAAtRelease.TrySetResult())
            {
                await ResumeOldARelease.Task.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
            }

            lock (gate)
            {
                if (pauseFirstReleaseA)
                    calls.Add(new("release-attempt", tenant, lease.LeaseId, receipt));
                if (!HasFence(lease))
                {
                    Require(pauseFirstReleaseA, "Release must hold the exact live tenant fence.");
                    return;
                }

                fences.Remove(tenant);
                calls.Add(new("release", tenant, lease.LeaseId, receipt));
            }
        }

        private bool HasFence(TenantChangeAuditOutboxLease lease)
            => fences.TryGetValue(lease.Tenant, out var current) && current.LeaseId == lease.LeaseId;
    }
}
