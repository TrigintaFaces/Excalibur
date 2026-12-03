// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.AuditLogging;
using Excalibur.Compliance;
using Excalibur.Testing;
using Excalibur.Testing.Conformance;

using Shouldly;

using Xunit;

namespace Excalibur.Tests.Testing.Conformance;

/// <summary>
/// Proves that three arms of <see cref="AuditStoreConformanceTestKit"/> bind: each goes red against a store
/// that has the one defect the arm exists to find, and green against the same store without it.
/// </summary>
/// <remarks>
/// The store under the arms is the same class each time, built with one fault switched on. That is what
/// makes a red attributable: the two runs differ by a single behaviour, so the arm that reddens is reacting
/// to that behaviour and not to something incidental about a different fixture.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AuditStoreLiveVerificationArmsBindShould
{
	[Fact]
	public async Task Red_WhenTwoInstancesCanReadTheSameHeadAndBothAppendToIt()
	{
		var probe = new ArmProbe(new ChainStore(appendsAreOneStep: false));

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(probe.RunTwoInstancesArmAsync);

		thrown.Message.ShouldContain("two instances read the same head", Case.Sensitive);
	}

	[Fact]
	public async Task Green_WhenAnAppendIsOneStep()
	{
		var probe = new ArmProbe(new ChainStore());

		await probe.RunTwoInstancesArmAsync();
	}

	[Fact]
	public async Task Red_WhenTheRecordFollowingTheWindowIsNotChecked()
	{
		var probe = new ArmProbe(new ChainStore(checksTheRecordFollowingTheWindow: false));

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(probe.RunEndOfWindowArmAsync);

		thrown.Message.ShouldContain("does not check the record following the window", Case.Sensitive);
	}

	[Fact]
	public async Task Green_WhenTheRecordFollowingTheWindowIsChecked()
	{
		var probe = new ArmProbe(new ChainStore());

		await probe.RunEndOfWindowArmAsync();
	}

	[Fact]
	public async Task Red_WhenTheResultDoesNotSayWhatWasExamined()
	{
		var probe = new ArmProbe(new ChainStore(statesWhatItExamined: false));

		var thrown = await Should.ThrowAsync<TestFixtureAssertionException>(probe.RunExaminedRangeArmAsync);

		thrown.Message.ShouldContain("without stating what it covers", Case.Sensitive);
	}

	[Fact]
	public async Task Green_WhenTheResultSaysWhatWasExamined()
	{
		var probe = new ArmProbe(new ChainStore());

		await probe.RunExaminedRangeArmAsync();
	}

	/// <summary>Drives the real kit arms against a supplied store.</summary>
	private sealed class ArmProbe(ChainStore store) : AuditStoreConformanceTestKit
	{
		protected override IAuditStore CreateStore() => store;

		// The records live in the instance, so the second writer is the same instance entered again.
		protected override IAuditStore CreateAdditionalInstance(IAuditStore first) => first;

		public Task RunTwoInstancesArmAsync() =>
			VerifyChainIntegrityAsync_AppendsFromTwoInstancesAtOnce_ShouldReportVerified();

		public Task RunEndOfWindowArmAsync() =>
			VerifyChainIntegrityAsync_RecordsDeletedFromEndOfWindow_ShouldReportViolations();

		public Task RunExaminedRangeArmAsync() =>
			VerifyChainIntegrityAsync_ValidChain_ShouldReportTheExaminedRange();

		protected override Task DeleteRecordOutOfBandAsync(
			IAuditStore target,
			string eventId,
			CancellationToken cancellationToken)
		{
			((ChainStore)target).Remove(eventId);
			return Task.CompletedTask;
		}

		protected override Task RewriteRecordActionOutOfBandAsync(
			IAuditStore target,
			string eventId,
			string newAction,
			CancellationToken cancellationToken) =>
			throw new NotSupportedException("This probe runs no arm that rewrites a record.");
	}

	/// <summary>
	/// A single-chain audit store over the real integrity strategy and the real chain walk, in which each
	/// of three behaviours can be switched off.
	/// </summary>
	private sealed class ChainStore(
		bool appendsAreOneStep = true,
		bool checksTheRecordFollowingTheWindow = true,
		bool statesWhatItExamined = true) : IAuditStore
	{
		private readonly IAuditIntegrityStrategy _integrity = AuditIntegrityTestStrategy.Create();
		private readonly List<(long Position, AuditEvent Event)> _records = [];
		private TaskCompletionSource? _anAppendHasReadTheHead;
		private long _position;

		public async Task<AuditEventId> StoreAsync(AuditEvent auditEvent, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(auditEvent);

			while (true)
			{
				string? head;
				lock (_records)
				{
					head = _records.Count == 0 ? null : _records[^1].Event.EventHash;
				}

				if (!appendsAreOneStep)
				{
					// The fault, made certain rather than left to the scheduler: this append has read the
					// head and now waits until another append has read it too.
					await MeetAnotherAppendAsync();
				}

				var tag = await _integrity.ComputeTagAsync(
					AuditEventCanonicalizer.Canonicalize(auditEvent), head, cancellationToken);

				lock (_records)
				{
					var present = _records.Count == 0 ? null : _records[^1].Event.EventHash;
					if (appendsAreOneStep && !string.Equals(present, head, StringComparison.Ordinal))
					{
						// The chain moved since its head was read: sign again over the head that is there.
						continue;
					}

					_records.Add((++_position, auditEvent with { PreviousEventHash = head, EventHash = tag }));

					return new AuditEventId
					{
						EventId = auditEvent.EventId,
						EventHash = tag,
						SequenceNumber = _position,
						RecordedAt = DateTimeOffset.UtcNow,
					};
				}
			}
		}

		public void Remove(string eventId)
		{
			lock (_records)
			{
				_records.RemoveAll(r => string.Equals(r.Event.EventId, eventId, StringComparison.Ordinal))
					.ShouldBe(1, "the record must exist, or the arm tampered with nothing");
			}
		}

		public async Task<AuditIntegrityResult> VerifyChainIntegrityAsync(
			DateTimeOffset startDate,
			DateTimeOffset endDate,
			CancellationToken cancellationToken)
		{
			var coveredAsOf = DateTimeOffset.UtcNow;

			List<(long Position, AuditEvent Event)> snapshot;
			lock (_records)
			{
				snapshot = [.. _records];
			}

			var first = snapshot.FindIndex(r => r.Event.Timestamp >= startDate && r.Event.Timestamp <= endDate);
			var last = snapshot.FindLastIndex(r => r.Event.Timestamp >= startDate && r.Event.Timestamp <= endDate);
			if (first < 0)
			{
				return AuditIntegrityResult.NoEventsInScope(startDate, endDate);
			}

			var inRange = snapshot.GetRange(first, last - first + 1).ConvertAll(r => r.Event);
			var anchor = first > 0 ? snapshot[first - 1].Event.EventHash : null;
			var successor = checksTheRecordFollowingTheWindow && last + 1 < snapshot.Count
				? snapshot[last + 1].Event
				: null;

			var result = await AuditChainVerifier.VerifyAsync(
				_integrity,
				[AuditChainPartition.FromList(anchor, inRange, successor)],
				startDate,
				endDate,
				isHashChained: true,
				cancellationToken);

			return statesWhatItExamined
				? result.WithCoverage(snapshot[first].Position, snapshot[last].Position, coveredAsOf)
				: result;
		}

		private Task MeetAnotherAppendAsync()
		{
			TaskCompletionSource mine;
			lock (_records)
			{
				if (_anAppendHasReadTheHead is { } other)
				{
					_anAppendHasReadTheHead = null;
					other.SetResult();
					return Task.CompletedTask;
				}

				_anAppendHasReadTheHead = mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			}

			return mine.Task.WaitAsync(TimeSpan.FromSeconds(30));
		}

		public Task<AuditEvent?> GetByIdAsync(string eventId, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<AuditPage> QueryAsync(AuditQuery query, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<long> CountAsync(AuditQuery query, CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public Task<AuditEvent?> GetLastEventAsync(CancellationToken cancellationToken) =>
			throw new NotSupportedException();

		public object? GetService(Type serviceType) => null;
	}
}
