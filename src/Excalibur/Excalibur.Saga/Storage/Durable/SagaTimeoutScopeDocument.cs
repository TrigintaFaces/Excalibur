// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Abstractions;

namespace Excalibur.Saga.Storage.Durable;

/// <summary>
/// Everything a durable timeout store keeps for one saga scope, (tenant, saga), as one document: the pending
/// timers with their claim, lease and failure-hold state, and the timer-recovery receiver authority.
/// </summary>
/// <remarks>
/// One document per scope is what lets every operation that must be atomic be a single conditional write:
/// a recovery batch that schedules and cancels several timers, a hold that must observe the receiver
/// authority it rests on, a claim that must observe the hold. The stores therefore need nothing beyond a
/// conditional replace of one record, which every supported database offers without a multi-document
/// transaction.
/// </remarks>
internal sealed class SagaTimeoutScopeDocument
{
	public string TenantId { get; set; } = string.Empty;

	public string SagaKey { get; set; } = string.Empty;

	public SagaTimeoutRecoveryDocument? Recovery { get; set; }

	public Dictionary<string, SagaTimeoutTimerDocument> Timers { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class SagaTimeoutTimerDocument
{
	public SagaTimeout Timeout { get; set; } = null!;

	public long Revision { get; set; }

	public string? ClaimToken { get; set; }

	public DateTimeOffset? LeaseExpiresAt { get; set; }

	public string SourceEpoch { get; set; } = string.Empty;

	public string DeliveryEpoch { get; set; } = string.Empty;

	public long FailureVersion { get; set; }

	public SagaTimeoutHoldState FailureState { get; set; } = SagaTimeoutHoldState.Resumed;

	public string? HoldToken { get; set; }

	public Guid HoldOperation { get; set; }

	public SagaTimeoutObservationDocument? Observation { get; set; }

	public SagaTimeoutClaimDocument? HoldClaim { get; set; }

	public Guid? ResumeCommand { get; set; }
}

internal sealed class SagaTimeoutClaimDocument
{
	public SagaTimeout Timeout { get; set; } = null!;

	public string ClaimToken { get; set; } = string.Empty;

	public string? SourceEpoch { get; set; }

	public string? DeliveryEpoch { get; set; }

	public SagaTimeoutOwnedDocument? Owned { get; set; }
}

internal sealed class SagaTimeoutOwnedDocument
{
	public string TenantId { get; set; } = string.Empty;

	public string StateType { get; set; } = string.Empty;

	public Guid SagaId { get; set; }

	public string TimeoutId { get; set; } = string.Empty;

	public Guid IncarnationId { get; set; }

	public long Generation { get; set; }
}

internal sealed class SagaTimeoutObservationDocument
{
	public SagaTimeoutClaimDocument Original { get; set; } = null!;

	public MessageFailureKind Kind { get; set; }

	public string Reason { get; set; } = string.Empty;
}

internal sealed class SagaTimeoutRecoveryDocument
{
	public Guid Token { get; set; } = Guid.NewGuid();

	public List<Guid> RetiredTokens { get; set; } = [];

	public Guid Incarnation { get; set; }

	public long Sequence { get; set; }

	public long Revision { get; set; }

	public string? StateType { get; set; }

	public Guid BatchId { get; set; }

	public Guid ExpectedFence { get; set; }

	public long ObservedRevision { get; set; }

	public byte[] Digest { get; set; } = [];

	public List<SagaTimeoutResultDocument> Results { get; set; } = [];

	public SagaTimeoutFenceDocument CancelAll { get; set; } = new() { Through = -1, Revision = 0 };

	public Dictionary<string, SagaTimeoutFenceDocument> Cancellations { get; set; } = new(StringComparer.Ordinal);

	public Dictionary<string, SagaTimeoutKnownDocument> Known { get; set; } = new(StringComparer.Ordinal);

	/// <summary>The incarnation the current fence token replaced; its timers' authority answers obsolete once pruned.</summary>
	public Guid RetiredIncarnation { get; set; }

	/// <summary>The highest batch of the current incarnation from which a dominated <see cref="Known"/> entry was removed.</summary>
	public long PrunedThrough { get; set; }
}

internal sealed class SagaTimeoutFenceDocument
{
	public long Through { get; set; }

	public long Revision { get; set; }
}

internal sealed class SagaTimeoutKnownDocument
{
	public Guid Incarnation { get; set; }

	public long Sequence { get; set; }

	public string StateType { get; set; } = string.Empty;

	public long CreatedRevision { get; set; }

	public bool Cancelled { get; set; }
}

internal sealed class SagaTimeoutResultDocument
{
	public int Ordinal { get; set; }

	public SagaPreparedTimerAction Action { get; set; }

	public string TimeoutId { get; set; } = string.Empty;

	public SagaTimerRecoveryIntentOutcome Outcome { get; set; }

	public long AuthorityRevision { get; set; }
}

/// <summary>
/// The fields a store indexes so it can find a scope without reading its document: derived from the
/// document on every write, never written independently of it.
/// </summary>
/// <param name="MinDue">The earliest due instant of any pending timer, held or not, for due reads.</param>
/// <param name="ClaimableDue">The earliest due instant of a pending timer that is neither held nor claimed.</param>
/// <param name="LeaseExpiry">The earliest lease expiry of a pending timer that is claimed and not held.</param>
/// <param name="HeldCount">How many timers are held after a failure.</param>
internal readonly record struct SagaTimeoutScopeIndex(
	DateTimeOffset? MinDue, DateTimeOffset? ClaimableDue, DateTimeOffset? LeaseExpiry, int HeldCount)
{
	internal static SagaTimeoutScopeIndex Of(SagaTimeoutScopeDocument document)
	{
		DateTimeOffset? minDue = null, claimable = null, lease = null;
		var held = 0;
		foreach (var timer in document.Timers.Values)
		{
			var due = timer.Timeout.DueAt;
			if (minDue is null || due < minDue) { minDue = due; }
			if (timer.FailureState == SagaTimeoutHoldState.Held) { held++; continue; }
			if (timer.ClaimToken is null)
			{
				if (claimable is null || due < claimable) { claimable = due; }
			}
			else if (timer.LeaseExpiresAt is { } expiry && (lease is null || expiry < lease))
			{
				lease = expiry;
			}
		}

		return new(minDue, claimable, lease, held);
	}
}

/// <summary>Source-generated JSON contract for the scope document, so no store reflects over it.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SagaTimeoutScopeDocument))]
internal sealed partial class SagaTimeoutScopeJsonContext : JsonSerializerContext
{
	internal static byte[] Serialize(SagaTimeoutScopeDocument document) =>
		JsonSerializer.SerializeToUtf8Bytes(document, Default.SagaTimeoutScopeDocument);

	internal static string SerializeToString(SagaTimeoutScopeDocument document) =>
		JsonSerializer.Serialize(document, Default.SagaTimeoutScopeDocument);

	internal static SagaTimeoutScopeDocument Deserialize(ReadOnlySpan<byte> json) =>
		JsonSerializer.Deserialize(json, Default.SagaTimeoutScopeDocument)
		?? throw new InvalidDataException("A stored saga timeout scope document is empty.");

	internal static SagaTimeoutScopeDocument Deserialize(string json) =>
		JsonSerializer.Deserialize(json, Default.SagaTimeoutScopeDocument)
		?? throw new InvalidDataException("A stored saga timeout scope document is empty.");
}
