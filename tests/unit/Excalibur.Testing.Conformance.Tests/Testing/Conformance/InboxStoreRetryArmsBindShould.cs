// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Inbox.InMemory;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using Shouldly;

using Xunit;

namespace Excalibur.Tests.Testing.Conformance;

/// <summary>Checks that the shared retry arms reject individual faults in otherwise real store transitions.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Pattern", "STORE")]
public sealed class InboxStoreRetryArmsBindShould
{
	[Theory]
	[InlineData("admission", "None")]
	[InlineData("state", "None")]
	[InlineData("failure", "None")]
	[InlineData("schedule", "None")]
	[InlineData("failure", "TerminalStub")]
	[InlineData("recovery-inventory", "None")]
	[InlineData("recovery-admin", "None")]
	[InlineData("recovery-admission", "None")]
	[InlineData("recovery-settlement", "None")]
	[InlineData("recovery-validation", "None")]
	public async Task AcceptConformingTransitions(string arm, string retention)
	{
		var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
		using var store = new RetryStore(Enum.Parse<Fault>(retention), clock);
		var probe = new Probe(store, clock);
		await RunArmAsync(probe, arm);
		probe.Skips.ShouldBeEmpty();
	}

	[Theory]
	[InlineData("RecreateMissing", "admission")]
	[InlineData("NeverAdmit", "state")]
	[InlineData("IgnoreFloor", "state")]
	[InlineData("IgnoreBudget", "state")]
	[InlineData("WrongCount", "state")]
	[InlineData("IgnoreExpectedCount", "failure")]
	[InlineData("IgnoreTerm", "failure")]
	[InlineData("NoIncrement", "failure")]
	[InlineData("MutatePayload", "failure")]
	[InlineData("MutateMetadata", "failure")]
	[InlineData("MutateRejected", "failure")]
	[InlineData("MutateTerminalRejection", "failure")]
	[InlineData("IgnoreSchedule", "schedule")]
	[InlineData("RecoveryHideExhausted", "recovery-inventory")]
	[InlineData("RecoveryKeepAcknowledged", "recovery-inventory")]
	[InlineData("RecoveryWrongTenant", "recovery-admin")]
	[InlineData("RecoveryIgnoreCount", "recovery-admin")]
	[InlineData("RecoveryNoIncrement", "recovery-admin")]
	[InlineData("RecoveryMutatePayload", "recovery-inventory")]
	[InlineData("RecoveryIgnoreFloor", "recovery-admission")]
	[InlineData("RecoveryIgnoreMarker", "recovery-admission")]
	[InlineData("RecoveryWrongReceipt", "recovery-admission")]
	[InlineData("RecoveryIgnoreTerm", "recovery-settlement")]
	[InlineData("RecoveryIgnoreCount", "recovery-settlement")]
	[InlineData("RecoveryRejectExpired", "recovery-settlement")]
	[InlineData("RecoveryKeepMarkerOnOldAdmission", "recovery-settlement")]
	[InlineData("RecoveryAcceptInvalid", "recovery-validation")]
	[InlineData("RecoveryIgnoreCancellation", "recovery-validation")]
	public async Task RejectTheFaultNamedByTheArm(string fault, string arm)
	{
		var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
		using var store = new RetryStore(Enum.Parse<Fault>(fault), clock);
		var probe = new Probe(store, clock);
		await Should.ThrowAsync<TestFixtureAssertionException>(() => RunArmAsync(probe, arm));
		probe.Skips.ShouldBeEmpty();
	}

	[Theory]
	[InlineData("admission")]
	[InlineData("state")]
	[InlineData("failure")]
	[InlineData("schedule")]
	[InlineData("recovery-admission")]
	[InlineData("recovery-settlement")]
	public async Task RecordUnsupportedLeaseProtocolInsteadOfCertifyingIt(string arm)
	{
		var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
		using var store = new MessageStore(clock);
		var probe = new Probe(store, clock);
		await RunArmAsync(probe, arm);
		probe.Skips.Count.ShouldBe(1);
		probe.Skips[0].Capability.ShouldBe(typeof(ILeasedInboxStore));
		probe.Skips[0].Reason.ShouldContain("not verified");
	}

	private static Task RunArmAsync(Probe probe, string arm) => arm switch
	{
		"admission" => probe.RetryAdmission_MustNotRecreateAnAbsentEntry(),
		"state" => probe.RetryAdmission_MustUseCurrentRetryState(),
		"failure" => probe.RetryFailure_MustPreserveTheMessageAndRejectObsoleteReceipts(),
		"schedule" => probe.RetryFailure_MustRespectBackoffCapability(),
		"recovery-inventory" => probe.RecoveryInventory_MustIncludeExhaustedEntriesUntilAcknowledged(),
		"recovery-admin" => probe.RecoveryDisposition_MustBindAdministrativeTenantAndCount(),
		"recovery-admission" => probe.RecoveryAdmission_MustRecheckStateFloorAndExpiredOwnership(),
		"recovery-settlement" => probe.RecoveryDisposition_MustFenceReceiptsAndPermitOrdinaryRestart(),
		"recovery-validation" => probe.RecoveryDisposition_MustRejectInvalidRequestsWithoutMutation(),
		_ => throw new ArgumentOutOfRangeException(nameof(arm)),
	};

	private enum Fault
	{
		None, RecreateMissing, NeverAdmit, IgnoreFloor, IgnoreBudget, WrongCount,
		IgnoreExpectedCount, IgnoreTerm, NoIncrement, MutatePayload, MutateMetadata,
		MutateRejected, MutateTerminalRejection, IgnoreSchedule, TerminalStub,
		RecoveryHideExhausted, RecoveryKeepAcknowledged, RecoveryWrongTenant, RecoveryIgnoreCount,
		RecoveryNoIncrement, RecoveryMutatePayload, RecoveryIgnoreFloor, RecoveryIgnoreMarker,
		RecoveryWrongReceipt, RecoveryIgnoreTerm, RecoveryRejectExpired, RecoveryKeepMarkerOnOldAdmission,
		RecoveryAcceptInvalid, RecoveryIgnoreCancellation,
	}

	private sealed class Probe(IInboxStore store, FakeTimeProvider clock) : InboxStoreConformanceTestKit
	{
		public List<ConformanceArmSkip> Skips { get; } = [];
		protected override IInboxStore CreateStore() => store;
		protected override void OnArmSkipped(ConformanceArmSkip skip) => Skips.Add(skip);
		protected override TimeSpan LeaseReclaimDeadline => TimeSpan.Zero;
		protected override Task ExpireLeaseAsync(TimeSpan leaseDuration, CancellationToken cancellationToken)
		{
			clock.Advance(leaseDuration + TimeSpan.FromMilliseconds(1));
			return Task.CompletedTask;
		}
	}

	private class MessageStore(TimeProvider clock) : IInboxStore, IDisposable
	{
		protected TimeProvider Clock { get; } = clock;
		protected InMemoryInboxStore Inner { get; } = new(
			Options.Create(new InMemoryInboxOptions { EnableAutomaticCleanup = false }),
			NullLogger<InMemoryInboxStore>.Instance, new ConformanceAmbientTenantContext(), clock);

		public ValueTask<InboxEntry> CreateEntryAsync(string messageId, string handlerType, string messageType,
			byte[] payload, IDictionary<string, object> metadata, CancellationToken cancellationToken) =>
			Inner.CreateEntryAsync(messageId, handlerType, messageType, payload, metadata, cancellationToken);
		public ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			Inner.GetEntryAsync(messageId, handlerType, cancellationToken);
		public ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			Inner.MarkProcessedAsync(messageId, handlerType, cancellationToken);
		public ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			Inner.TryMarkAsProcessedAsync(messageId, handlerType, cancellationToken);
		public ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			Inner.IsProcessedAsync(messageId, handlerType, cancellationToken);
		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken) =>
			Inner.MarkFailedAsync(messageId, handlerType, errorMessage, cancellationToken);
		public void Dispose() => Inner.Dispose();
	}

	private sealed class RetryStore(Fault fault, TimeProvider clock) : MessageStore(clock), ILeasedInboxStore, IInboxStoreAdmin
	{
		private InboxRetryLease? _current;
		private DateTimeOffset? _recoveryDeadline;

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsFailedEntriesAsync(int maxRetries, DateTimeOffset? olderThan,
			int batchSize, CancellationToken cancellationToken) => Inner.GetAllTenantsFailedEntriesAsync(maxRetries, olderThan, batchSize, cancellationToken);
		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(KeyedTenantPartition tenant, string messageId, string handlerType,
			string errorMessage, int retryCount, CancellationToken cancellationToken) =>
			Inner.MarkFailedAsync(tenant, messageId, handlerType, errorMessage, retryCount, cancellationToken);
		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsEntriesAsync(CancellationToken cancellationToken) => Inner.GetAllTenantsEntriesAsync(cancellationToken);
		public ValueTask<InboxStatistics> GetAllTenantsStatisticsAsync(CancellationToken cancellationToken) => Inner.GetAllTenantsStatisticsAsync(cancellationToken);
		public ValueTask<int> CleanupAllTenantsProcessedEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken) =>
			Inner.CleanupAllTenantsProcessedEntriesAsync(olderThan, cancellationToken);

		public ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken) =>
			fault switch
			{
				Fault.RecoveryHideExhausted => Inner.GetAllTenantsFailedEntriesAsync(3, olderThan, batchSize, cancellationToken),
				Fault.RecoveryKeepAcknowledged => Inner.GetAllTenantsEntriesAsync(cancellationToken),
				_ => Inner.GetAllTenantsRecoveryEntriesAsync(olderThan, batchSize, cancellationToken),
			};

		public async ValueTask<bool> RecordRecoveryDispositionAsync(KeyedTenantPartition tenant, string messageId, string handlerType,
			int expectedRetryCount, InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
		{
			if (fault == Fault.RecoveryAcceptInvalid && (expectedRetryCount < 0 || disposition == InboxRecoveryDisposition.None))
			{
				return false;
			}

			if (fault == Fault.RecoveryIgnoreCancellation)
			{
				cancellationToken = CancellationToken.None;
			}

			if (fault == Fault.RecoveryWrongTenant)
			{
				tenant = KeyedTenantPartition.FromScope(TenantScope.FromContext(new ConformanceAmbientTenantContext()));
			}

			using var scope = TenantContextHolder.BeginScope(tenant.TenantId);
			var entry = await Inner.GetEntryAsync(messageId, handlerType, cancellationToken);
			var applied = await Inner.RecordRecoveryDispositionAsync(tenant, messageId, handlerType,
				fault == Fault.RecoveryIgnoreCount && entry is not null ? entry.RetryCount : expectedRetryCount,
				disposition, recordFailure && fault != Fault.RecoveryNoIncrement, errorMessage, cancellationToken);
			if (applied && fault == Fault.RecoveryMutatePayload)
			{
				entry!.Payload[0] ^= 0xff;
			}

			return applied;
		}

		public async ValueTask<InboxRetryLease?> TryAcquireRecoveryLeaseAsync(string messageId, string handlerType,
			TimeSpan leaseDuration, DateTimeOffset lastAttemptBefore, CancellationToken cancellationToken)
		{
			if (fault == Fault.RecoveryIgnoreMarker && await Inner.GetEntryAsync(messageId, handlerType, cancellationToken) is { } entry)
			{
				entry.RecoveryDisposition = InboxRecoveryDisposition.None;
			}

			var receipt = await Inner.TryAcquireRecoveryLeaseAsync(messageId, handlerType, leaseDuration,
				fault == Fault.RecoveryIgnoreFloor ? DateTimeOffset.MaxValue : lastAttemptBefore, cancellationToken);
			_current = receipt ?? _current;
			if (receipt is not null)
			{
				_recoveryDeadline = Clock.GetUtcNow() + leaseDuration;
			}

			return receipt is { } current && fault == Fault.RecoveryWrongReceipt
				? new InboxRetryLease(current.Token, current.RetryCount == 0 ? 1 : current.RetryCount - 1) : receipt;
		}

		public async ValueTask<bool> RecordRecoveryDispositionAsync(string messageId, string handlerType, InboxRetryLease lease,
			InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
		{
			if (fault == Fault.RecoveryRejectExpired && _recoveryDeadline is { } deadline && Clock.GetUtcNow() > deadline)
			{
				return false;
			}

			if (fault == Fault.RecoveryIgnoreCount && await Inner.GetEntryAsync(messageId, handlerType, cancellationToken) is { } entry)
			{
				lease = new InboxRetryLease(lease.Token, entry.RetryCount);
			}
			else if (fault == Fault.RecoveryIgnoreTerm && _current is { } current)
			{
				lease = new InboxRetryLease(current.Token, lease.RetryCount);
			}

			return await Inner.RecordRecoveryDispositionAsync(messageId, handlerType, lease, disposition, recordFailure, errorMessage, cancellationToken);
		}

		public ValueTask<LeaseToken?> TryAcquireLeaseAsync(string messageId, string handlerType,
			TimeSpan leaseDuration, CancellationToken cancellationToken) =>
			Inner.TryAcquireLeaseAsync(messageId, handlerType, leaseDuration, cancellationToken);
		public async ValueTask<bool> CompleteAsync(string messageId, string handlerType, LeaseToken lease, CancellationToken cancellationToken)
		{
			var applied = await Inner.CompleteAsync(messageId, handlerType, lease, cancellationToken);
			if (applied && fault == Fault.TerminalStub)
			{
				var entry = (await Inner.GetEntryAsync(messageId, handlerType, cancellationToken)).ShouldNotBeNull();
				entry.Payload = [];
				entry.Metadata.Clear();
				entry.MessageType = string.Empty;
				entry.RetryCount = 0;
				entry.LastError = null;
			}

			return applied;
		}
		public ValueTask<bool> FailAsync(string messageId, string handlerType, LeaseToken lease,
			string errorMessage, CancellationToken cancellationToken) =>
			Inner.FailAsync(messageId, handlerType, lease, errorMessage, cancellationToken);

		public async ValueTask<InboxRetryLease?> TryAcquireRetryLeaseAsync(string messageId, string handlerType,
			TimeSpan leaseDuration, int maxAttempts, DateTimeOffset lastAttemptBefore, CancellationToken cancellationToken)
		{
			if (fault == Fault.NeverAdmit)
			{
				return null;
			}

			if (fault == Fault.RecreateMissing && await Inner.GetEntryAsync(messageId, handlerType, cancellationToken) is null)
			{
				var term = await Inner.TryAcquireLeaseAsync(messageId, handlerType, leaseDuration, cancellationToken);
				return new InboxRetryLease(term!.Value, 0);
			}

			var previousMarker = fault == Fault.RecoveryKeepMarkerOnOldAdmission
				? (await Inner.GetEntryAsync(messageId, handlerType, cancellationToken))?.RecoveryDisposition : null;
			var receipt = await Inner.TryAcquireRetryLeaseAsync(messageId, handlerType, leaseDuration,
				fault == Fault.IgnoreBudget ? int.MaxValue : maxAttempts,
				fault == Fault.IgnoreFloor ? DateTimeOffset.MaxValue : lastAttemptBefore, cancellationToken);
			_current = receipt ?? _current;
			if (receipt.HasValue && previousMarker.HasValue)
			{
				(await Inner.GetEntryAsync(messageId, handlerType, cancellationToken)).ShouldNotBeNull().RecoveryDisposition = previousMarker.Value;
			}
			return receipt is { } acquired && fault == Fault.WrongCount
				? new InboxRetryLease(acquired.Token, acquired.RetryCount + 1) : receipt;
		}

		public async ValueTask<bool> FailRetryAsync(string messageId, string handlerType, InboxRetryLease lease,
			string errorMessage, DateTimeOffset? nextAttemptAt, CancellationToken cancellationToken)
		{
			var entry = (await Inner.GetEntryAsync(messageId, handlerType, cancellationToken)).ShouldNotBeNull();
			if (fault == Fault.IgnoreExpectedCount)
			{
				lease = new InboxRetryLease(lease.Token, entry.RetryCount);
			}
			else if (fault == Fault.IgnoreTerm && _current is { } current)
			{
				lease = new InboxRetryLease(current.Token, lease.RetryCount);
			}

			var applied = await Inner.FailRetryAsync(messageId, handlerType, lease, errorMessage,
				fault == Fault.IgnoreSchedule ? null : nextAttemptAt, cancellationToken);
			if (applied)
			{
				switch (fault)
				{
					case Fault.NoIncrement:
						entry.RetryCount--;
						break;
					case Fault.MutatePayload:
						entry.Payload[0] ^= 0xff;
						break;
					case Fault.MutateMetadata:
						entry.Metadata.Clear();
						break;
				}
			}
			else if (fault == Fault.MutateRejected || (fault == Fault.MutateTerminalRejection && entry.Status == InboxStatus.Processed))
			{
				entry.LastError = "rejected write escaped its guard";
			}

			return applied;
		}
	}
}
