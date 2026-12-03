// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Orchestration;

namespace Excalibur.Saga.Storage.Durable;

/// <summary>
/// The timeout-store protocol — claim and lease, failure holds, and the timer-recovery receiver — expressed
/// as pure operations over one <see cref="SagaTimeoutScopeDocument"/>.
/// </summary>
/// <remarks>
/// <para>
/// This is the same protocol the in-memory store implements, transcribed from its process-wide maps onto one
/// saga scope. Each operation reads only the document it is given and reports whether it changed it; the
/// durable store persists the change with a conditional write, so an operation either lands whole or is
/// re-run against the newer document. Nothing here reads a clock: the store supplies <c>now</c> from the
/// database where the database offers one, which is what judges a lease on one clock for every host.
/// </para>
/// <para>
/// Timeout identifiers are unique within their saga scope, which is how every caller addresses them:
/// cancellation, retirement, renewal and holds all carry the saga identifier alongside the timeout identifier.
/// </para>
/// </remarks>
/// <param name="target">A stable identity for the physical storage target, bound into every failure epoch and
/// hold cursor so neither is accepted by a different table or container.</param>
/// <param name="lease">How long a claim is held before another processor may take it over.</param>
internal sealed class SagaTimeoutScopeEngine(string target, TimeSpan lease)
{
	private readonly string _target = target ?? throw new ArgumentNullException(nameof(target));

	internal TimeSpan Lease { get; } = lease > TimeSpan.Zero ? lease : throw new ArgumentOutOfRangeException(nameof(lease));

	/// <summary>The identity of the physical storage target this engine binds epochs and cursors to.</summary>
	internal string Target => _target;

	/// <summary>The scope key of a saga identifier: a GUID in its canonical form, anything else verbatim.</summary>
	internal static string SagaKey(string sagaId) => Guid.TryParse(sagaId, out var id) ? id.ToString("D") : sagaId;

	internal static SagaTimeoutScopeDocument NewScope(string tenantId, string sagaKey) => new()
	{
		TenantId = tenantId,
		SagaKey = sagaKey,
		Recovery = Guid.TryParse(sagaKey, out _) ? new SagaTimeoutRecoveryDocument() : null,
	};

	// ------------------------------------------------------------------ ordinary timer surface

	internal void Schedule(SagaTimeoutScopeDocument scope, SagaTimeout stamped)
	{
		long revision = 0;
		if (scope.Recovery is { } recovery)
		{
			if (recovery.Known.ContainsKey(stamped.TimeoutId) || recovery.Cancellations.ContainsKey(stamped.TimeoutId))
			{ throw new InvalidOperationException("Public Schedule cannot overwrite a recovery-tracked timer ID; use conditional recovery authority."); }
			recovery.Revision = checked(recovery.Revision + 1);
			revision = recovery.Revision;
		}

		scope.Timers[stamped.TimeoutId] = NewTimer(scope, stamped, revision);
	}

	internal void Cancel(SagaTimeoutScopeDocument scope, string? timeoutId)
	{
		if (scope.Recovery is { } recovery)
		{
			var cancellation = new SagaTimeoutFenceDocument { Through = recovery.Revision, Revision = checked(recovery.Revision + 1) };
			recovery.Revision = cancellation.Revision;
			if (timeoutId is null) { recovery.CancelAll = Later(recovery.CancelAll, cancellation); }
			else { recovery.Cancellations[timeoutId] = Later(recovery.Cancellations.GetValueOrDefault(timeoutId), cancellation); }
		}

		if (timeoutId is null) { scope.Timers.Clear(); }
		else { _ = scope.Timers.Remove(timeoutId); }
	}

	internal List<ClaimedSagaTimeout> Claim(SagaTimeoutScopeDocument scope, DateTimeOffset asOf, DateTimeOffset now, int max)
	{
		var claimed = new List<ClaimedSagaTimeout>();
		foreach (var timer in scope.Timers.Values.Where(t => t.Timeout.DueAt <= asOf && t.FailureState != SagaTimeoutHoldState.Held
			&& (t.ClaimToken is null || t.LeaseExpiresAt <= now)).OrderBy(t => t.Timeout.DueAt).Take(max).ToArray())
		{
			// A token per CLAIM: re-claiming after a lease expiry must produce a different token, because that
			// difference is the only thing that lets retirement tell a stale holder from the live one.
			timer.ClaimToken = Guid.NewGuid().ToString("N");
			timer.LeaseExpiresAt = now + Lease;
			claimed.Add(Project(scope, timer, timer.ClaimToken));
		}

		return claimed;
	}

	internal static bool Retire(SagaTimeoutScopeDocument scope, ClaimedSagaTimeout claim)
	{
		// An unclaimed or held timer stores no token; presenting none must not match it.
		if (!scope.Timers.TryGetValue(claim.Timeout.TimeoutId, out var timer)
			|| timer.ClaimToken is null
			|| !string.Equals(timer.ClaimToken, claim.ClaimToken, StringComparison.Ordinal))
		{ return false; }
		return scope.Timers.Remove(claim.Timeout.TimeoutId);
	}

	internal bool Renew(SagaTimeoutScopeDocument scope, ClaimedSagaTimeout claim, DateTimeOffset now)
	{
		if (!scope.Timers.TryGetValue(claim.Timeout.TimeoutId, out var timer)
			|| timer.FailureState == SagaTimeoutHoldState.Held
			|| timer.ClaimToken is null
			|| !string.Equals(timer.ClaimToken, claim.ClaimToken, StringComparison.Ordinal))
		{ return false; }
		timer.LeaseExpiresAt = now + Lease;
		return true;
	}

	internal static IEnumerable<SagaTimeout> Due(SagaTimeoutScopeDocument scope, DateTimeOffset asOf) =>
		scope.Timers.Values.Where(t => t.Timeout.DueAt <= asOf).Select(t => Copy(t.Timeout));

	// ------------------------------------------------------------------ failure holds

	internal SagaTimeoutHoldAttempt Hold(SagaTimeoutScopeDocument scope, string tenantId,
		SagaTimeoutFailureObservation observation, ClaimedSagaTimeout claim, Guid operationId, out bool changed)
	{
		changed = false;
		var original = observation.OriginalClaim;
		var current = SagaTimeoutFailureObservation.CopyClaim(claim);
		// Establish same selected target AND raw identity before absence can prove anything.
		if (!Owned(original.Timeout, tenantId) || !Owned(current.Timeout, tenantId)
			|| !ValidEpoch(original) || !ValidEpoch(current) || !SameAddress(original.Timeout, current.Timeout))
		{ return Attempt(SagaTimeoutHoldOutcome.Rejected); }
		scope.Timers.TryGetValue(original.Timeout.TimeoutId, out var timer);
		// Same operation's conflicting inputs are rejected BEFORE observing another current hold.
		if (timer is not null && timer.SourceEpoch == original.SourceEpoch && timer.HoldOperation == operationId)
		{
			if (timer.Observation is null || !SameObservation(timer.Observation, observation)
				|| timer.HoldClaim is null || !SameClaim(ToClaim(timer.HoldClaim), current))
			{ return Attempt(SagaTimeoutHoldOutcome.Rejected); }
			return timer.FailureState == SagaTimeoutHoldState.Held
				? Attempt(SagaTimeoutHoldOutcome.Held, Receipt(timer))
				: Attempt(SagaTimeoutHoldOutcome.ObservationEnded, Receipt(timer));
		}
		if (timer is null || timer.SourceEpoch != original.SourceEpoch || timer.DeliveryEpoch != original.DeliveryEpoch)
		{ return Attempt(SagaTimeoutHoldOutcome.ObservationEnded); }
		if (!SameTimeout(original.Timeout, timer.Timeout) || !SameTimeout(current.Timeout, timer.Timeout)
			|| current.SourceEpoch != timer.SourceEpoch || current.DeliveryEpoch != timer.DeliveryEpoch)
		{ return Attempt(SagaTimeoutHoldOutcome.Rejected); }
		var owned = Project(scope, timer, current.ClaimToken).OwnedDelivery;
		if (!SameAuthority(original.OwnedDelivery, owned) || !SameAuthority(current.OwnedDelivery, owned))
		{ return Attempt(SagaTimeoutHoldOutcome.Rejected); }
		if (!ReceiverCurrent(scope, timer)) { return Attempt(SagaTimeoutHoldOutcome.ObservationEnded); }
		// Another operation may already hold the SAME source/cycle: observed exclusion, nothing mutated.
		if (timer.FailureState == SagaTimeoutHoldState.Held) { return Attempt(SagaTimeoutHoldOutcome.Held, Receipt(timer)); }
		if (!string.Equals(timer.ClaimToken, current.ClaimToken, StringComparison.Ordinal))
		{ return Attempt(SagaTimeoutHoldOutcome.RetryWithFreshClaim); }
		timer.FailureVersion = checked(timer.FailureVersion + 1);
		timer.HoldToken = HoldToken(scope);
		timer.FailureState = SagaTimeoutHoldState.Held;
		timer.HoldOperation = operationId;
		timer.Observation = new SagaTimeoutObservationDocument { Original = ToDocument(original), Kind = observation.Kind, Reason = observation.Reason };
		timer.HoldClaim = ToDocument(current);
		timer.ResumeCommand = null;
		timer.ClaimToken = null;
		timer.LeaseExpiresAt = null;
		changed = true;
		return Attempt(SagaTimeoutHoldOutcome.Held, Receipt(timer));
	}

	internal SagaTimeoutHoldReceipt? Resume(SagaTimeoutScopeDocument scope, SagaTimeoutHoldToken token, Guid commandId, out bool changed)
	{
		changed = false;
		var timer = scope.Timers.Values.FirstOrDefault(t => string.Equals(t.HoldToken, token.Value, StringComparison.Ordinal));
		if (timer is null) { return null; }
		if (timer.ResumeCommand == commandId) { return Receipt(timer); }
		if (timer.FailureState != SagaTimeoutHoldState.Held || !ReceiverCurrent(scope, timer)) { return null; }
		timer.FailureVersion = checked(timer.FailureVersion + 1);
		timer.DeliveryEpoch = Guid.NewGuid().ToString("N");
		timer.FailureState = SagaTimeoutHoldState.Resumed;
		timer.ResumeCommand = commandId;
		changed = true;
		return Receipt(timer);
	}

	internal static IEnumerable<(string TimeoutId, string SagaKey, SagaTimeoutHoldReceipt Receipt)> Held(SagaTimeoutScopeDocument scope, string? sagaId) =>
		scope.Timers.Values.Where(t => t.FailureState == SagaTimeoutHoldState.Held
				&& (sagaId is null || string.Equals(t.Timeout.SagaId, sagaId, StringComparison.Ordinal)))
			.Select(t => (t.Timeout.TimeoutId, scope.SagaKey, Receipt(t)!));

	/// <summary>Reads the scope a hold token addresses, without trusting it: the token must still be stored there.</summary>
	internal static bool TryReadHoldToken(string token, out string tenantId, out string sagaKey)
	{
		tenantId = sagaKey = string.Empty;
		var parts = token.Split('.');
		if (parts.Length != 3) { return false; }
		try
		{
			tenantId = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[0]));
			sagaKey = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1]));
		}
		catch (FormatException) { return false; }
		return tenantId.Length != 0 && sagaKey.Length != 0;
	}

	internal string CursorPrefix(string tenantId, string? sagaId) =>
		string.Join('|', _target, Part(tenantId), sagaId is null ? "-" : Part(sagaId)) + "|";

	internal static string Cursor(string prefix, string timeoutId, string sagaKey) => prefix + Part(timeoutId) + "~" + Part(sagaKey);

	internal static (string TimeoutId, string SagaKey)? ReadCursor(string? cursor, string prefix)
	{
		if (cursor is null) { return null; }
		if (!cursor.StartsWith(prefix, StringComparison.Ordinal)) { throw new ArgumentException("Cursor belongs to another target or exact partition/filter.", nameof(cursor)); }
		var parts = cursor[prefix.Length..].Split('~');
		if (parts.Length != 2) { throw new ArgumentException("Invalid held timer cursor.", nameof(cursor)); }
		return (Unpart(parts[0]), Unpart(parts[1]));
	}

	// ------------------------------------------------------------------ timer recovery receiver

	internal static SagaTimerRecoveryFence Fence(SagaTimeoutScopeDocument scope)
	{
		var r = Require(scope);
		return new(r.Token, r.Incarnation, r.Sequence, r.Revision);
	}

	internal SagaTimerRecoveryApplyResult Apply(SagaTimeoutScopeDocument scope, SagaTimerRecoveryJournal journal, string tenantId, out bool changed)
	{
		changed = false;
		var intents = SagaTimerRecoveryCodec.Decode(journal);
		var digest = journal.GetIntentDigest();
		var r = scope.Recovery ?? throw new InvalidOperationException("A persisted timer journal has no retained receiver authority.");
		if (r.Incarnation == journal.IncarnationId && r.Sequence == journal.Sequence)
		{
			if (r.BatchId != journal.BatchId || r.ExpectedFence != journal.ExpectedFence
				|| r.ObservedRevision != journal.ObservedRevision || r.StateType != journal.Scope.StateType
				|| !r.Digest.AsSpan().SequenceEqual(digest))
			{ throw new InvalidOperationException("Timer journal identity conflicts with the retained exact receipt."); }
			return new(SagaTimerRecoveryApplyOutcome.AlreadyApplied, Fence(scope), r.Results.Select(ToResult).ToArray());
		}
		if (r.Token != journal.ExpectedFence)
		{
			if (!r.RetiredTokens.Contains(journal.ExpectedFence))
			{ throw new InvalidOperationException("The original timer journal fence is unknown to this receiver domain."); }
			return new(SagaTimerRecoveryApplyOutcome.Superseded, Fence(scope), []);
		}
		if (r.Incarnation == journal.IncarnationId && journal.Sequence < r.Sequence)
		{ return new(SagaTimerRecoveryApplyOutcome.Superseded, Fence(scope), []); }
		if (r.Incarnation == journal.IncarnationId)
		{
			if (r.StateType != journal.Scope.StateType || journal.Sequence != checked(r.Sequence + 1))
			{ throw new InvalidOperationException("Timer journal state type or sequence is not the next original batch."); }
		}
		else if (journal.Sequence != 1)
		{ throw new InvalidOperationException("A fresh state incarnation starts with its first original timer batch."); }
		if (journal.ObservedRevision > r.Revision)
		{ throw new InvalidDataException("A journal cannot claim a future receiver observation."); }
		// Every journal a saga can produce observed the receiver after the batch it follows was applied. Pruning
		// relies on that floor, so a journal below it is refused rather than admitted past a dropped cancellation.
		if (journal.ObservedRevision < r.ObservedRevision)
		{ throw new InvalidDataException("A journal cannot observe the receiver before the batch it follows was applied."); }

		var revision = checked(r.Revision + 1);
		var rows = new Dictionary<string, SagaTimeout?>(StringComparer.Ordinal);
		var known = new Dictionary<string, SagaTimeoutKnownDocument>(StringComparer.Ordinal);
		var cancellations = new Dictionary<string, SagaTimeoutFenceDocument>(StringComparer.Ordinal);
		var results = new List<SagaTimeoutResultDocument>(intents.Length);
		var scheduledIds = new HashSet<string>(StringComparer.Ordinal);
		var cancelAll = r.CancelAll;
		for (var ordinal = 0; ordinal < intents.Length; ordinal++)
		{
			var intent = intents[ordinal];
			var outcome = SagaTimerRecoveryIntentOutcome.Applied;
			var authorityRevision = revision;
			switch (intent.Action)
			{
				case SagaTimerAction.Schedule:
					if (!scheduledIds.Add(intent.TimeoutId)) { throw new InvalidDataException("A batch cannot allocate one timer ID twice."); }
					if (r.Known.ContainsKey(intent.TimeoutId) || scope.Timers.ContainsKey(intent.TimeoutId))
					{ throw new InvalidOperationException("A fresh timer intent cannot overwrite an existing or retired timer identity."); }
					var blocked = r.CancelAll;
					if (r.Cancellations.TryGetValue(intent.TimeoutId, out var one) && one.Through > blocked.Through) { blocked = one; }
					var isCancelled = journal.ObservedRevision <= blocked.Through;
					if (isCancelled) { outcome = SagaTimerRecoveryIntentOutcome.Cancelled; authorityRevision = blocked.Revision; }
					else { rows[intent.TimeoutId] = intent.Timeout! with { TenantId = tenantId }; }
					known[intent.TimeoutId] = new SagaTimeoutKnownDocument
					{
						Incarnation = journal.IncarnationId, Sequence = journal.Sequence, StateType = journal.Scope.StateType,
						CreatedRevision = revision, Cancelled = isCancelled,
					};
					break;
				case SagaTimerAction.Cancel:
					if (rows.ContainsKey(intent.TimeoutId))
					{
						rows[intent.TimeoutId] = null;
						if (known.TryGetValue(intent.TimeoutId, out var own)) { own.Cancelled = true; }
					}
					else if (scope.Timers.TryGetValue(intent.TimeoutId, out var target))
					{
						if (target.Revision > journal.ObservedRevision) { outcome = SagaTimerRecoveryIntentOutcome.ProtectedNewerTimer; }
						else { rows[intent.TimeoutId] = null; }
					}
					cancellations[intent.TimeoutId] = Later(r.Cancellations.GetValueOrDefault(intent.TimeoutId),
						new SagaTimeoutFenceDocument { Through = journal.ObservedRevision, Revision = revision });
					break;
				case SagaTimerAction.CancelAll:
					foreach (var ownId in rows.Keys.ToArray())
					{
						if (rows[ownId] is not null)
						{
							rows[ownId] = null;
							if (known.TryGetValue(ownId, out var own)) { own.Cancelled = true; }
						}
					}
					foreach (var pair in scope.Timers)
					{
						if (rows.ContainsKey(pair.Key)) { continue; }
						if (pair.Value.Revision > journal.ObservedRevision) { outcome = SagaTimerRecoveryIntentOutcome.ProtectedNewerTimer; }
						else { rows[pair.Key] = null; }
					}
					cancelAll = Later(cancelAll, new SagaTimeoutFenceDocument { Through = journal.ObservedRevision, Revision = revision });
					break;
				default: throw new InvalidDataException("Unknown timer action.");
			}
			var action = intent.Action switch
			{
				SagaTimerAction.Schedule => SagaPreparedTimerAction.Schedule,
				SagaTimerAction.Cancel => SagaPreparedTimerAction.Cancel,
				_ => SagaPreparedTimerAction.CancelAll,
			};
			results.Add(new SagaTimeoutResultDocument
			{
				Ordinal = ordinal, Action = action, TimeoutId = intent.TimeoutId, Outcome = outcome, AuthorityRevision = authorityRevision,
			});
		}

		var token = r.Token;
		if (r.Incarnation != journal.IncarnationId)
		{
			do { token = Guid.NewGuid(); }
			while (token == Guid.Empty || token == r.Token || r.RetiredTokens.Contains(token));
		}
		foreach (var pair in rows)
		{
			if (pair.Value is null) { _ = scope.Timers.Remove(pair.Key); }
			else { scope.Timers[pair.Key] = NewTimer(scope, pair.Value, revision); }
		}
		foreach (var pair in known) { r.Known[pair.Key] = pair.Value; }
		foreach (var pair in cancellations) { r.Cancellations[pair.Key] = pair.Value; }
		r.CancelAll = cancelAll;
		if (token != r.Token)
		{
			// Retain exactly the tokens a journal of the incarnation being replaced can present: its own, and the one
			// its first journal observed before rotating. A journal presenting an older one is refused as unknown,
			// which admits nothing, instead of being told it was superseded.
			r.RetiredTokens = r.RetiredTokens.Count == 0 ? [r.Token] : [r.RetiredTokens[^1], r.Token];
			r.RetiredIncarnation = r.Incarnation;
			r.PrunedThrough = 0;
		}
		r.Token = token; r.Incarnation = journal.IncarnationId; r.Sequence = journal.Sequence;
		r.Revision = revision; r.BatchId = journal.BatchId; r.ExpectedFence = journal.ExpectedFence;
		r.ObservedRevision = journal.ObservedRevision; r.StateType = journal.Scope.StateType;
		r.Digest = digest; r.Results = results;
		Prune(scope, r);
		changed = true;
		return new(SagaTimerRecoveryApplyOutcome.Applied, Fence(scope), results.Select(ToResult).ToArray());
	}

	internal static bool IsDeliveryCurrent(SagaTimeoutScopeDocument? scope, SagaTimeoutDeliveryIdentity delivery)
	{
		if (scope?.Recovery is not { } r) { throw new InvalidOperationException("Original tracked timer authority is missing."); }
		if (!r.Known.TryGetValue(delivery.TimeoutId, out var timer))
		{
			// Pruning removes only authority that answered obsolete forever, and records where it pruned. Inside that
			// record an absent entry is a positively cancelled or superseded delivery; outside it, authority is missing.
			if ((delivery.IncarnationId == r.Incarnation && delivery.Generation <= r.PrunedThrough)
				|| (r.RetiredIncarnation != Guid.Empty && delivery.IncarnationId == r.RetiredIncarnation))
			{ return false; }
			throw new InvalidOperationException("Original tracked timer authority is missing.");
		}
		var cancelledThrough = r.CancelAll.Through;
		if (r.Cancellations.TryGetValue(delivery.TimeoutId, out var one)) { cancelledThrough = Math.Max(cancelledThrough, one.Through); }
		return r.Incarnation == delivery.IncarnationId && timer.Incarnation == delivery.IncarnationId
			&& timer.Sequence == delivery.Generation && timer.StateType == delivery.Scope.StateType
			&& !timer.Cancelled && timer.CreatedRevision > cancelledThrough;
	}

	/// <summary>
	/// Removes receiver authority the recovery fence dominates, so a long-lived scope's document stays bounded by
	/// its live timers, its current batch and the timers a later delivery may still validate.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Pruning is invisible: every delivery-current answer, and every decision on a Schedule intent, is the one
	/// the unpruned document would give. A <see cref="SagaTimeoutRecoveryDocument.Known"/> entry is removed only
	/// when no row references it and its answer is obsolete forever: it belongs to the incarnation the fence
	/// replaced, or to an earlier batch of the current incarnation and was cancelled. A retired timer that was
	/// never cancelled is KEPT: its delivery may still be validated by a handler after retirement.
	/// </para>
	/// <para>
	/// A cancellation is removed once it is below the observed revision of the batch just applied, because every
	/// journal still admissible observed at or above that floor (the floor refusal in <see cref="Apply"/>), and
	/// once no retained entry's answer depends on it.
	/// </para>
	/// <para>The state space of this rule is checked by <c>spec/tla/SagaTimeoutScopePruning.tla</c>.</para>
	/// </remarks>
	private static void Prune(SagaTimeoutScopeDocument scope, SagaTimeoutRecoveryDocument r)
	{
		List<string>? dropped = null;
		foreach (var (timeoutId, known) in r.Known)
		{
			if (scope.Timers.ContainsKey(timeoutId)) { continue; }
			var dominated = known.Incarnation == r.Incarnation
				? known.Sequence < r.Sequence && (known.Cancelled || known.CreatedRevision <= CancelledThrough(r, timeoutId))
				: r.RetiredIncarnation != Guid.Empty && known.Incarnation == r.RetiredIncarnation;
			if (!dominated) { continue; }
			(dropped ??= []).Add(timeoutId);
			if (known.Incarnation == r.Incarnation) { r.PrunedThrough = Math.Max(r.PrunedThrough, known.Sequence); }
		}
		if (dropped is not null) { foreach (var timeoutId in dropped) { _ = r.Known.Remove(timeoutId); } }

		dropped = null;
		foreach (var (timeoutId, cancellation) in r.Cancellations)
		{
			if (cancellation.Through < r.ObservedRevision
				&& (!r.Known.TryGetValue(timeoutId, out var known) || known.CreatedRevision > cancellation.Through))
			{ (dropped ??= []).Add(timeoutId); }
		}
		if (dropped is not null) { foreach (var timeoutId in dropped) { _ = r.Cancellations.Remove(timeoutId); } }
	}

	private static long CancelledThrough(SagaTimeoutRecoveryDocument r, string timeoutId) =>
		r.Cancellations.TryGetValue(timeoutId, out var one) ? Math.Max(r.CancelAll.Through, one.Through) : r.CancelAll.Through;

	// ------------------------------------------------------------------ helpers

	private SagaTimeoutTimerDocument NewTimer(SagaTimeoutScopeDocument scope, SagaTimeout timeout, long revision) => new()
	{
		Timeout = Copy(timeout),
		Revision = revision,
		SourceEpoch = Binding(scope.TenantId, timeout.SagaId, timeout.TimeoutId) + ":" + Guid.NewGuid().ToString("N"),
		DeliveryEpoch = Guid.NewGuid().ToString("N"),
	};

	private static SagaTimeoutRecoveryDocument Require(SagaTimeoutScopeDocument scope) =>
		scope.Recovery ?? throw new InvalidOperationException("A tracked saga identity must be a GUID.");

	private static ClaimedSagaTimeout Project(SagaTimeoutScopeDocument scope, SagaTimeoutTimerDocument timer, string claimToken)
	{
		var timeout = Copy(timer.Timeout);
		var claim = scope.Recovery is { } r && r.Known.TryGetValue(timeout.TimeoutId, out var known) && Guid.TryParse(timeout.SagaId, out var sagaId)
			? new ClaimedSagaTimeout(timeout, claimToken, new SagaTimeoutDeliveryIdentity(
				new SagaScopeIdentity(KeyedTenantPartition.FromStoredValue(timeout.TenantId).TenantId, known.StateType, sagaId),
				timeout.TimeoutId, known.Incarnation, known.Sequence))
			: new ClaimedSagaTimeout(timeout, claimToken);
		return claim with { SourceEpoch = timer.SourceEpoch, DeliveryEpoch = timer.DeliveryEpoch };
	}

	private static bool ReceiverCurrent(SagaTimeoutScopeDocument scope, SagaTimeoutTimerDocument timer) =>
		Project(scope, timer, "authority-observation").OwnedDelivery is not { } authority || IsDeliveryCurrent(scope, authority);

	private string HoldToken(SagaTimeoutScopeDocument scope) =>
		Base64Url.EncodeToString(Encoding.UTF8.GetBytes(scope.TenantId)) + "."
		+ Base64Url.EncodeToString(Encoding.UTF8.GetBytes(scope.SagaKey)) + "." + Guid.NewGuid().ToString("N");

	private string Binding(string tenantId, string sagaId, string timeoutId)
	{
		// Framed primitive identity, not authentication: binds an epoch to this target and this timer address.
		var framed = string.Join('|', _target, Part(tenantId), Part(sagaId), Part(timeoutId));
		return Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(framed.AsSpan())));
	}

	private bool ValidEpoch(ClaimedSagaTimeout claim)
	{
		var prefix = Binding(claim.Timeout.TenantId, claim.Timeout.SagaId, claim.Timeout.TimeoutId) + ":";
		return claim.SourceEpoch is { } epoch && epoch.Length == prefix.Length + 32
			&& epoch.StartsWith(prefix, StringComparison.Ordinal)
			&& CanonicalGuid(epoch[prefix.Length..]) && CanonicalGuid(claim.DeliveryEpoch);
	}

	private static bool CanonicalGuid(string? value) =>
		Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty
		&& string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

	private static bool Owned(SagaTimeout timeout, string tenantId) => string.Equals(timeout.TenantId, tenantId, StringComparison.Ordinal);

	private static SagaTimeoutFenceDocument Later(SagaTimeoutFenceDocument? left, SagaTimeoutFenceDocument right) =>
		left is not null && left.Through > right.Through ? left : right;

	private static SagaTimeoutHoldAttempt Attempt(SagaTimeoutHoldOutcome outcome, SagaTimeoutHoldReceipt? receipt = null) => new(outcome, receipt);

	private static SagaTimeoutHoldReceipt? Receipt(SagaTimeoutTimerDocument timer) =>
		timer.HoldToken is null || timer.Observation is null ? null
			: new(new(timer.HoldToken), timer.FailureState, timer.Timeout, timer.Observation.Kind, timer.Observation.Reason);

	private static SagaTimerRecoveryIntentResult ToResult(SagaTimeoutResultDocument r) =>
		new(r.Ordinal, r.Action, r.TimeoutId, r.Outcome, r.AuthorityRevision);

	private static SagaTimeoutClaimDocument ToDocument(ClaimedSagaTimeout claim) => new()
	{
		Timeout = Copy(claim.Timeout),
		ClaimToken = claim.ClaimToken,
		SourceEpoch = claim.SourceEpoch,
		DeliveryEpoch = claim.DeliveryEpoch,
		Owned = claim.OwnedDelivery is not { } o ? null : new SagaTimeoutOwnedDocument
		{
			TenantId = o.Scope.TenantId, StateType = o.Scope.StateType, SagaId = o.Scope.SagaId,
			TimeoutId = o.TimeoutId, IncarnationId = o.IncarnationId, Generation = o.Generation,
		},
	};

	private static ClaimedSagaTimeout ToClaim(SagaTimeoutClaimDocument d)
	{
		var claim = d.Owned is not { } o ? new ClaimedSagaTimeout(Copy(d.Timeout), d.ClaimToken)
			: new ClaimedSagaTimeout(Copy(d.Timeout), d.ClaimToken, new SagaTimeoutDeliveryIdentity(
				new SagaScopeIdentity(o.TenantId, o.StateType, o.SagaId), o.TimeoutId, o.IncarnationId, o.Generation));
		return claim with { SourceEpoch = d.SourceEpoch, DeliveryEpoch = d.DeliveryEpoch };
	}

	private static SagaTimeout Copy(SagaTimeout timeout) => timeout with { TimeoutData = timeout.TimeoutData?.ToArray() };

	private static bool SameAuthority(SagaTimeoutDeliveryIdentity? left, SagaTimeoutDeliveryIdentity? right) =>
		left is null ? right is null : right is not null && left.TimeoutId == right.TimeoutId
			&& left.Scope.TenantId == right.Scope.TenantId && left.Scope.StateType == right.Scope.StateType
			&& left.Scope.SagaId == right.Scope.SagaId && left.IncarnationId == right.IncarnationId && left.Generation == right.Generation;

	private static bool SameAddress(SagaTimeout left, SagaTimeout right) =>
		left.TimeoutId == right.TimeoutId && left.TenantId == right.TenantId && left.SagaId == right.SagaId;

	private static bool SameTimeout(SagaTimeout left, SagaTimeout right) =>
		left.TimeoutId == right.TimeoutId && left.TenantId == right.TenantId && left.SagaId == right.SagaId
		&& left.SagaType == right.SagaType && left.TimeoutType == right.TimeoutType
		&& left.DueAt.EqualsExact(right.DueAt) && left.ScheduledAt.EqualsExact(right.ScheduledAt)
		&& (left.TimeoutData is null ? right.TimeoutData is null : right.TimeoutData is not null && left.TimeoutData.AsSpan().SequenceEqual(right.TimeoutData));

	private static bool SameClaim(ClaimedSagaTimeout left, ClaimedSagaTimeout right) =>
		left.ClaimToken == right.ClaimToken && left.SourceEpoch == right.SourceEpoch && left.DeliveryEpoch == right.DeliveryEpoch
		&& SameTimeout(left.Timeout, right.Timeout) && SameAuthority(left.OwnedDelivery, right.OwnedDelivery);

	private static bool SameObservation(SagaTimeoutObservationDocument stored, SagaTimeoutFailureObservation offered) =>
		stored.Kind == offered.Kind && stored.Reason == offered.Reason && SameClaim(ToClaim(stored.Original), offered.OriginalClaim);

	private static string Part(string value) => Convert.ToBase64String(MemoryMarshal.AsBytes(value.AsSpan()));

	private static string Unpart(string cursor)
	{
		try
		{
			var bytes = Convert.FromBase64String(cursor);
			if ((bytes.Length & 1) != 0) { throw new FormatException("Invalid cursor code-unit count."); }
			return new string(MemoryMarshal.Cast<byte, char>(bytes.AsSpan()));
		}
		catch (FormatException error) { throw new ArgumentException("Invalid held timer cursor.", nameof(cursor), error); }
	}
}
