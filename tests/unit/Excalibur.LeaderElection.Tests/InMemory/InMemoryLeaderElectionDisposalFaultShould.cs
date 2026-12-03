// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.LeaderElection.Tests.InMemory;

/// <summary>
/// Subscriber failures settle on NotificationsCompleted independently of joined resource disposal.
/// This prevents a queued subscriber failure from replacing a consumer exception during using cleanup,
/// while preserving the exact subscriber failure for explicit terminal observation.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class InMemoryLeaderElectionDisposalFaultShould
{
	private const string SubscriberFault = "subscriber threw from the leadership-loss handler";
	private const string ConsumerFault = "the fault that actually brought the consumer's code down";

	[Fact]
	public async Task NotPropagateASubscriberFault_WhenDisposeRunsItsCleanup()
	{
		var election = await CreateLeadingElectionAsync();
		var subscriberFailure = new InvalidOperationException(SubscriberFault);
        election.LostLeadership += (_, _) => throw subscriberFailure;

		Should.NotThrow(election.Dispose);
        var notification = await Record.ExceptionAsync(() => election.NotificationsCompleted.WaitAsync(TimeSpan.FromSeconds(5)));
        notification.ShouldBeSameAs(subscriberFailure, "notification faults are observable separately from resource disposal");

	}

	[Fact]
	public async Task NotPropagateASubscriberFault_WhenDisposeAsyncRunsItsCleanup()
	{
		var election = await CreateLeadingElectionAsync();
		var subscriberFailure = new InvalidOperationException(SubscriberFault);
        election.LostLeadership += (_, _) => throw subscriberFailure;

		await Should.NotThrowAsync(async () => await election.DisposeAsync());
        var notification = await Record.ExceptionAsync(() => election.NotificationsCompleted.WaitAsync(TimeSpan.FromSeconds(5)));
        notification.ShouldBeSameAs(subscriberFailure, "notification faults are observable separately from resource disposal");

	}

	[Fact]
	public async Task ThrowObjectDisposed_WhenHealthIsReportedAfterDisposal()
	{
		// THE MUTANT, named so the next reader re-runs it instead of trusting this comment: delete
		// `ObjectDisposedException.ThrowIf(_disposed, this);` from the top of
		// InMemoryLeaderElection.UpdateHealthAsync and this arm goes RED. The call then returns a
		// COMPLETED TASK rather than throwing -- because disposal is what SEALS the producer gate, so the
		// method returns success at its `_producers.TryEnter` line and never reaches a disposed check at
		// all. That is why the guard has to sit above the gate and not beside the `_state` check below it.
		//
		// Why this provider needed it most: Consul, Kubernetes and the SQL Server / PostgreSQL pair all
		// throw when disposed, so returning success made this the one implementation that could not
		// substitute for its siblings -- and it is the implementation a consumer reaches for to exercise
		// their own health-probe loop locally. A loop written as `catch (ObjectDisposedException) { break; }`
		// had an unreachable exit arm here, so it would spin after disposal while the consumer's own test
		// went green. The test they wrote to protect themselves was the one that could not fail.
		var election = await CreateLeadingElectionAsync();
		await election.DisposeAsync();

		_ = await Should.ThrowAsync<ObjectDisposedException>(
			() => election.UpdateHealthAsync(isHealthy: true, metadata: null, CancellationToken.None));
	}

	[Fact]
	public async Task PreserveTheExceptionAlreadyInFlight_WhenAUsingBlockExitsAndDisposalCleanupFaults()
	{
		var election = await CreateLeadingElectionAsync();
		var subscriberFailure = new InvalidOperationException(SubscriberFault);
        election.LostLeadership += (_, _) => throw subscriberFailure;

		// The liveness arm: the consumer's own exception must reach the consumer, not the cleanup fault.
		var observed = Should.Throw<TimeoutException>(() =>
		{
			using (election)
			{
				throw new TimeoutException(ConsumerFault);
			}
		});

		observed.Message.ShouldBe(ConsumerFault);
        var notification = await Record.ExceptionAsync(() => election.NotificationsCompleted.WaitAsync(TimeSpan.FromSeconds(5)));
        notification.ShouldBeSameAs(subscriberFailure, "notification faults are observable separately from resource disposal");

	}

	[Fact]
	public async Task PreserveTheExceptionAlreadyInFlight_WhenAnAwaitUsingBlockExitsAndDisposalCleanupFaults()
	{
		var election = await CreateLeadingElectionAsync();
		var subscriberFailure = new InvalidOperationException(SubscriberFault);
        election.LostLeadership += (_, _) => throw subscriberFailure;

		var observed = await Should.ThrowAsync<TimeoutException>(async () =>
		{
			await using (election)
			{
				throw new TimeoutException(ConsumerFault);
			}
		});

		observed.Message.ShouldBe(ConsumerFault);
        var notification = await Record.ExceptionAsync(() => election.NotificationsCompleted.WaitAsync(TimeSpan.FromSeconds(5)));
        notification.ShouldBeSameAs(subscriberFailure, "notification faults are observable separately from resource disposal");

	}

	private static async Task<InMemoryLeaderElection> CreateLeadingElectionAsync()
	{
		var options = Options.Create(new LeaderElectionOptions
		{
			InstanceId = "disposal-fault-candidate",
			LeaseDuration = TimeSpan.FromSeconds(15),
			RenewInterval = TimeSpan.FromMinutes(5),
		});

		// A private shared state per arm, so the arms cannot contend for one resource name.
		var election = new InMemoryLeaderElection(
			$"disposal-fault-resource-{Guid.NewGuid():N}",
			options,
			logger: null,
			sharedState: new InMemoryLeaderElectionSharedState());

		await election.StartAsync(CancellationToken.None);

		// Leadership is the precondition: disposal only raises LostLeadership for a candidate that holds
		// the resource, so an arm against a non-leader would pass without ever reaching the handler.
		election.IsLeader.ShouldBeTrue();
		return election;
	}
}
