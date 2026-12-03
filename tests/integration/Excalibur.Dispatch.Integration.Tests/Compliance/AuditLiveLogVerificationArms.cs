// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.AuditLogging;
using Excalibur.Compliance;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// Verification of an audit log that is being written while it is verified, against a real store, through
/// the public <see cref="IAuditStore"/> members only.
/// </summary>
/// <remarks>
/// <para>
/// <b>The property.</b> A log nobody tampered with verifies clean however its writers and its verifier
/// interleave, and a log somebody did tamper with is still reported, naming the record. Each half is asserted
/// here, because either one alone is satisfied by a verifier that is simply wrong in the other direction.
/// </para>
/// <para>
/// <b>Every interleaving is driven, not waited for.</b> A writer is held between reading the head of its chain
/// and inserting, by an integrity strategy that pauses where the store calls it; a verifier is held between
/// its statements by a gate its reads pass through. Nothing here sleeps to let a race happen.
/// </para>
/// <para>
/// A store built by <see cref="CreateInstance"/> is one application instance: each call returns a separate
/// store over the same table, sharing nothing in process with the others.
/// </para>
/// </remarks>
public abstract class AuditLiveLogVerificationArms : IAsyncLifetime
{
	protected const string TenantA = "tenant-a";
	protected const string TenantB = "tenant-b";

	protected static readonly TimeSpan Bound = TimeSpan.FromSeconds(90);

	/// <summary>Fixed instants for the arms that select a window by timestamp.</summary>
	private static readonly DateTimeOffset TrailStart = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

	/// <summary>Creates the table this class writes, or empties it.</summary>
	protected abstract Task ResetAsync();

	/// <summary>Creates one application instance: a separate store over the shared table.</summary>
	protected abstract IAuditStore CreateInstance(IAuditIntegrityStrategy integrity);

	/// <summary>Whether some append is, at this instant, waiting for another append to the same chain.</summary>
	protected abstract Task<bool> IsAnAppendWaitingForItsChainAsync();

	/// <summary>Rewrites one covered field of a stored record with the raw client.</summary>
	protected abstract Task AlterActionAsync(string eventId);

	/// <summary>Removes a stored record with the raw client.</summary>
	protected abstract Task DeleteAsync(string eventId);

	/// <summary>Exchanges the write positions of two stored records with the raw client.</summary>
	protected abstract Task SwapPositionsAsync(string firstEventId, string secondEventId);

	/// <summary>The event ids of one tenant's records, in the order the store holds them.</summary>
	protected abstract Task<IReadOnlyList<string>> EventIdsInWriteOrderAsync(string tenantId);

	/// <inheritdoc />
	public virtual async ValueTask InitializeAsync() => await ResetAsync().ConfigureAwait(false);

	/// <inheritdoc />
	public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

	// ------------------------------------------------------------------ liveness

	/// <summary>
	/// Two instances append to one chain, the second starting after the first has read the head and before
	/// it has inserted. Nobody tampered with anything, so the log verifies clean, on every iteration.
	/// </summary>
	[Fact]
	public async Task Verify_clean_when_two_instances_append_to_one_chain_at_once()
	{
		var verifier = CreateInstance(AuditIntegrityTestStrategy.Create());

		for (var iteration = 1; iteration <= 12; iteration++)
		{
			var application = "two-instances-" + iteration;
			var pausing = new PausingIntegrity(AuditIntegrityTestStrategy.Create());
			var first = CreateInstance(pausing);
			var second = CreateInstance(AuditIntegrityTestStrategy.Create());

			_ = await second.StoreAsync(NewEvent(TenantA, application), CancellationToken.None).ConfigureAwait(false);

			// The first instance has read the head of the chain and stopped before inserting.
			pausing.Arm();
			var held = first.StoreAsync(NewEvent(TenantA, application), CancellationToken.None);
			await pausing.Reached.WaitAsync(Bound).ConfigureAwait(false);

			// The second instance appends to the same chain now. Either it finishes, or it is made to wait
			// for the first: both are legal, and which one happens is the store's ordering decision.
			var racing = second.StoreAsync(NewEvent(TenantA, application), CancellationToken.None);
			await WaitUntilAsync(async () => racing.IsCompleted || await IsAnAppendWaitingForItsChainAsync().ConfigureAwait(false))
				.ConfigureAwait(false);

			pausing.Release();
			_ = await held.WaitAsync(Bound).ConfigureAwait(false);
			_ = await racing.WaitAsync(Bound).ConfigureAwait(false);

			var result = await VerifyUntilNowAsync(verifier).ConfigureAwait(false);

			result.Outcome.ShouldBe(
				AuditIntegrityOutcome.Verified,
				"iteration " + iteration + ": nobody altered this log; two instances wrote it. " + Describe(result));
			result.EventsVerified.ShouldBe(iteration * 3L, "every record written so far must have been examined");
		}
	}

	/// <summary>
	/// Two tenants, each written by two instances at once, with no ordering imposed by the test. Each
	/// tenant's chain is its own, so neither load can break the other's verification.
	/// </summary>
	[Fact]
	public async Task Verify_clean_when_two_tenants_are_written_by_two_instances_at_once()
	{
		const int PerWriter = 15;
		var instances = new[]
		{
			CreateInstance(AuditIntegrityTestStrategy.Create()),
			CreateInstance(AuditIntegrityTestStrategy.Create()),
		};

		var writers = new List<Task>();
		foreach (var instance in instances)
		{
			foreach (var tenant in new[] { TenantA, TenantB })
			{
				writers.Add(Task.Run(async () =>
				{
					for (var i = 0; i < PerWriter; i++)
					{
						_ = await instance.StoreAsync(NewEvent(tenant, "shared"), CancellationToken.None).ConfigureAwait(false);
					}
				}));
			}
		}

		// Verified while the writers run, and again once they have stopped.
		var verifier = CreateInstance(AuditIntegrityTestStrategy.Create());
		var all = Task.WhenAll(writers);
		try
		{
			while (!all.IsCompleted)
			{
				var during = await VerifyUntilNowAsync(verifier).ConfigureAwait(false);
				during.Outcome.ShouldNotBe(
					AuditIntegrityOutcome.ViolationsDetected,
					"a verification that ran while the log was being written accused it. " + Describe(during));
			}
		}
		finally
		{
			// The writers finish before the arm does, whatever it concluded: a writer still running would
			// write into the next arm's table.
			await all.WaitAsync(Bound).ConfigureAwait(false);
		}

		var result = await VerifyUntilNowAsync(verifier).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, Describe(result));
		result.EventsVerified.ShouldBe(4L * PerWriter);

		(await EventIdsInWriteOrderAsync(TenantA).ConfigureAwait(false)).Count.ShouldBe(2 * PerWriter);
		(await EventIdsInWriteOrderAsync(TenantB).ConfigureAwait(false)).Count.ShouldBe(2 * PerWriter);
	}

	/// <summary>
	/// Two applications whose names differ only by letter case, or only by a trailing space, are two
	/// chains. Written alternately under one tenant, each verifies as its own.
	/// </summary>
	[Fact]
	public async Task Verify_clean_when_two_application_names_differ_only_by_case_or_a_trailing_space()
	{
		var store = CreateInstance(AuditIntegrityTestStrategy.Create());

		for (var i = 0; i < 3; i++)
		{
			foreach (var application in new[] { "Orders", "orders", "orders " })
			{
				_ = await store.StoreAsync(NewEvent(TenantA, application), CancellationToken.None).ConfigureAwait(false);
			}
		}

		var result = await VerifyUntilNowAsync(store).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, Describe(result));
		result.EventsVerified.ShouldBe(9L);
	}

	/// <summary>
	/// An append that fails leaves its chain open to the next one: the refused duplicate holds nothing
	/// back, and the log still verifies.
	/// </summary>
	[Fact]
	public async Task Keep_appending_to_a_chain_after_an_append_to_it_was_refused()
	{
		var first = CreateInstance(AuditIntegrityTestStrategy.Create());
		var second = CreateInstance(AuditIntegrityTestStrategy.Create());

		var stored = NewEvent(TenantA, "refused");
		_ = await first.StoreAsync(stored, CancellationToken.None).ConfigureAwait(false);

		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => first.StoreAsync(stored, CancellationToken.None)).ConfigureAwait(false);

		_ = await second.StoreAsync(NewEvent(TenantA, "refused"), CancellationToken.None).WaitAsync(Bound).ConfigureAwait(false);
		_ = await first.StoreAsync(NewEvent(TenantA, "refused"), CancellationToken.None).WaitAsync(Bound).ConfigureAwait(false);

		var result = await VerifyUntilNowAsync(second).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, Describe(result));
		result.EventsVerified.ShouldBe(3L);
	}

	/// <summary>
	/// A clean result says which records it examined: the positions of the first and last, and the instant
	/// the verification began. A record appended afterwards lies beyond the position it states.
	/// </summary>
	[Fact]
	public async Task State_the_positions_it_examined_and_as_of_when()
	{
		var store = CreateInstance(AuditIntegrityTestStrategy.Create());

		var first = await store.StoreAsync(NewEvent(TenantA, "range"), CancellationToken.None).ConfigureAwait(false);
		_ = await store.StoreAsync(NewEvent(TenantB, "range"), CancellationToken.None).ConfigureAwait(false);
		var last = await store.StoreAsync(NewEvent(TenantA, "range"), CancellationToken.None).ConfigureAwait(false);

		var begun = DateTimeOffset.UtcNow;
		var result = await VerifyUntilNowAsync(store).ConfigureAwait(false);
		var later = await store.StoreAsync(NewEvent(TenantA, "range"), CancellationToken.None).ConfigureAwait(false);

		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, Describe(result));
		result.FirstSequenceNumber.ShouldBe(first.SequenceNumber);
		result.LastSequenceNumber.ShouldBe(last.SequenceNumber);
		result.CoveredAsOf.ShouldNotBeNull();
		result.CoveredAsOf!.Value.ShouldBeGreaterThanOrEqualTo(begun.AddSeconds(-1));
		later.SequenceNumber.ShouldBeGreaterThan(last.SequenceNumber, "a record appended afterwards lies beyond the stated range");
	}

	// -------------------------------------------------------------------- safety

	/// <summary>A covered field rewritten in the store is reported, naming the rewritten record.</summary>
	[Fact]
	public async Task Report_a_record_whose_content_was_altered_naming_it()
	{
		var (store, ids) = await WriteTrailFromTwoInstancesAsync().ConfigureAwait(false);

		await AlterActionAsync(ids[2]).ConfigureAwait(false);

		var result = await VerifyTrailAsync(store, 1, ids.Count).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.ViolationsDetected);
		result.FirstViolationEventId.ShouldBe(ids[2]);
	}

	/// <summary>A record removed from the store is reported, naming the record that followed it.</summary>
	[Fact]
	public async Task Report_a_removed_record_naming_the_record_that_followed_it()
	{
		var (store, ids) = await WriteTrailFromTwoInstancesAsync().ConfigureAwait(false);

		await DeleteAsync(ids[2]).ConfigureAwait(false);

		var result = await VerifyTrailAsync(store, 1, ids.Count).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.ViolationsDetected);
		result.FirstViolationEventId.ShouldBe(ids[3]);
	}

	/// <summary>Two records exchanged in write order are reported, naming the first one out of place.</summary>
	[Fact]
	public async Task Report_two_reordered_records_naming_the_first_one_out_of_place()
	{
		var (store, ids) = await WriteTrailFromTwoInstancesAsync().ConfigureAwait(false);

		await SwapPositionsAsync(ids[2], ids[3]).ConfigureAwait(false);

		var result = await VerifyTrailAsync(store, 1, ids.Count).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.ViolationsDetected);
		result.FirstViolationEventId.ShouldBe(ids[3], "the record now standing third was written to follow the fourth");
	}

	/// <summary>
	/// The last records of the verified window are removed while a later record survives: that record was
	/// written to follow what is gone, and it is the one reported.
	/// </summary>
	[Fact]
	public async Task Report_a_truncated_tail_naming_the_record_that_follows_the_gap()
	{
		var (store, ids) = await WriteTrailFromTwoInstancesAsync().ConfigureAwait(false);

		// The window is records one to four; five and six lie after it.
		await DeleteAsync(ids[2]).ConfigureAwait(false);
		await DeleteAsync(ids[3]).ConfigureAwait(false);

		var result = await VerifyTrailAsync(store, 1, 4).ConfigureAwait(false);
		result.Outcome.ShouldBe(AuditIntegrityOutcome.ViolationsDetected);
		result.FirstViolationEventId.ShouldBe(ids[4]);
	}

	// ------------------------------------------------------------------- helpers

	/// <summary>Six records in one chain, written alternately by two instances, at fixed instants.</summary>
	private async Task<(IAuditStore Store, IReadOnlyList<string> Ids)> WriteTrailFromTwoInstancesAsync()
	{
		var first = CreateInstance(AuditIntegrityTestStrategy.Create());
		var second = CreateInstance(AuditIntegrityTestStrategy.Create());

		for (var minute = 1; minute <= 6; minute++)
		{
			var instance = minute % 2 == 0 ? second : first;
			_ = await instance
				.StoreAsync(NewEvent(TenantA, "trail") with { Timestamp = TrailStart.AddMinutes(minute) }, CancellationToken.None)
				.ConfigureAwait(false);
		}

		var ids = await EventIdsInWriteOrderAsync(TenantA).ConfigureAwait(false);
		ids.Count.ShouldBe(6);

		// The safety arms prove nothing unless the trail verified before it was tampered with.
		var before = await VerifyTrailAsync(first, 1, 6).ConfigureAwait(false);
		before.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, "the trail must verify before it is tampered with. " + Describe(before));

		return (first, ids);
	}

	private static Task<AuditIntegrityResult> VerifyTrailAsync(IAuditStore store, int fromMinute, int toMinute) =>
		store.VerifyChainIntegrityAsync(
			TrailStart.AddMinutes(fromMinute), TrailStart.AddMinutes(toMinute), CancellationToken.None);

	/// <summary>The call a scheduled compliance job makes: a window that ends at the present instant.</summary>
	protected static Task<AuditIntegrityResult> VerifyUntilNowAsync(IAuditStore store)
	{
		var now = DateTimeOffset.UtcNow;
		return store.VerifyChainIntegrityAsync(now.AddDays(-1), now, CancellationToken.None);
	}

	protected static AuditEvent NewEvent(string tenantId, string application) =>
		new()
		{
			EventId = Guid.NewGuid().ToString("N"),
			EventType = AuditEventType.DataAccess,
			Action = "read",
			Outcome = AuditOutcome.Success,
			Timestamp = DateTimeOffset.UtcNow,
			ActorId = "actor-1",
			TenantId = tenantId,
			ApplicationName = application,
		};

	protected static string Describe(AuditIntegrityResult result) =>
		"Outcome: " + result.Outcome + "; examined: " + result.EventsVerified
		+ "; first violation: " + (result.FirstViolationEventId ?? "<none>")
		+ "; description: " + (result.ViolationDescription ?? "<none>");

	/// <summary>Polls a condition until it holds. Bounded; never a fixed wait.</summary>
	protected static async Task WaitUntilAsync(Func<Task<bool>> condition)
	{
		var deadline = DateTime.UtcNow + Bound;
		while (!await condition().ConfigureAwait(false))
		{
			(DateTime.UtcNow < deadline).ShouldBeTrue("the condition was not reached within the bound");
			await Task.Delay(15).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// An integrity strategy that, when armed, stops inside the next tag computation: the point at which a
	/// store has read the head of its chain and has not yet inserted.
	/// </summary>
	private sealed class PausingIntegrity(IAuditIntegrityStrategy inner) : IAuditIntegrityStrategy
	{
		private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _armed;

		public Task Reached => _reached.Task;

		public void Arm() => Volatile.Write(ref _armed, 1);

		public void Release() => _release.TrySetResult();

		public async ValueTask<string> ComputeTagAsync(
			ReadOnlyMemory<byte> canonicalContent, string? priorTag, CancellationToken cancellationToken)
		{
			if (Interlocked.Exchange(ref _armed, 0) == 1)
			{
				_ = _reached.TrySetResult();
				await _release.Task.ConfigureAwait(false);
			}

			return await inner.ComputeTagAsync(canonicalContent, priorTag, cancellationToken).ConfigureAwait(false);
		}

		public ValueTask<bool> VerifyAsync(
			ReadOnlyMemory<byte> canonicalContent, string? priorTag, string tag, CancellationToken cancellationToken) =>
			inner.VerifyAsync(canonicalContent, priorTag, tag, cancellationToken);

		public ValueTask<AuditChainVerificationResult> VerifyChainAsync(
			IAsyncEnumerable<AuditChainLink> chain,
			string? anchorPriorTag,
			AuditChainLink? successor,
			CancellationToken cancellationToken) =>
			inner.VerifyChainAsync(chain, anchorPriorTag, successor, cancellationToken);
	}
}
