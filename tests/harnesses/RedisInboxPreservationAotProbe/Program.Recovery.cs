// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;

using Excalibur.Dispatch;

using StackExchange.Redis;

internal sealed partial class RedisProbe
{
	private async Task RecoveryAcknowledgementAsync(CancellationToken ct)
	{
		const string Id = "recovery-legacy-exhausted";
		var key = CodecKey(Id);
		await database.StringSetAsync(key,
			"""
			{"MessageId":"recovery-legacy-exhausted","HandlerType":"handler","MessageType":"NativeProbe.Recovery","Payload":"AAH/","Metadata":{"Long":9007199254740993,"Decimal":1234567890.1234567890123456789,"Array":[]},"ReceivedAt":"2026-01-01T00:00:00+00:00","ProcessedAt":null,"Status":3,"RetryCount":2147483647,"LastError":"legacy failure","LastAttemptAt":"2026-01-02T00:00:00+00:00","TenantId":"native-tenant","Extension":{"number":9007199254740993,"empty":[]}}
			""");
		var entry = await store.GetEntryAsync(Id, HandlerType, ct) ?? throw new InvalidOperationException("legacy recovery entry missing");
		Check(entry.RecoveryDisposition == InboxRecoveryDisposition.None, "missing legacy marker means unfinished recovery");
		Check((await store.GetAllTenantsRecoveryEntriesAsync(null, 100, ct)).Any(value => value.MessageId == Id), "recovery inventory includes the Int32.MaxValue failure count");
		Check(await store.TryAcquireRetryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), int.MaxValue, DateTimeOffset.MaxValue, ct) is null,
			"old retry admission retains its exclusive count ceiling");
		Check(await store.TryAcquireRecoveryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), entry.LastAttemptAt!.Value, ct) is null,
			"recovery admission enforces its strict floor");
		var receipt = await store.TryAcquireRecoveryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), DateTimeOffset.MaxValue, ct)
			?? throw new InvalidOperationException("exhausted entry must receive a recovery receipt");
		Check(receipt.RetryCount == int.MaxValue, "native recovery returns the authoritative maximum count");
		Check(await store.TryAcquireRecoveryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), DateTimeOffset.MaxValue, ct) is null,
			"a live recovery lease excludes a second owner");
		var before = await database.StringGetAsync(key);
		Check(!await store.RecordRecoveryDispositionAsync(Id, HandlerType, receipt with { RetryCount = int.MaxValue - 1 },
			InboxRecoveryDisposition.DeadLetterAcknowledged, false, "wrong count", ct), "recovery rejects a mismatched count");
		Check(await database.StringGetAsync(key) == before, "count refusal preserves exact native JSON bytes");
		Check(!await store.RecordRecoveryDispositionAsync(Id, HandlerType, receipt with { Token = new LeaseToken("foreign") },
			InboxRecoveryDisposition.DeadLetterAcknowledged, false, "wrong owner", ct), "recovery rejects a foreign term");
		Check(await database.StringGetAsync(key) == before, "term refusal preserves exact native JSON bytes");
		Check(await store.RecordRecoveryDispositionAsync(Id, HandlerType, receipt, InboxRecoveryDisposition.DeadLetterAcknowledged,
			false, "acknowledged", ct), "DLQ-only settlement succeeds at the maximum count without overflow");
		var after = await database.StringGetAsync(key);
		using var previous = JsonDocument.Parse((string)before!);
		using var current = JsonDocument.Parse((string)after!);
		AssertRecoveryContent(previous.RootElement, current.RootElement);
		Check(current.RootElement.GetProperty("RetryCount").GetInt32() == int.MaxValue
			&& current.RootElement.GetProperty("LastAttemptAt").GetString() == previous.RootElement.GetProperty("LastAttemptAt").GetString(),
			"DLQ-only recovery preserves count and timestamp");
		Check(current.RootElement.GetProperty("RecoveryDisposition").GetInt32() == 1
			&& current.RootElement.GetProperty("Status").GetInt32() == (int)InboxStatus.Failed, "acknowledgement is distinct from successful processing");
		Check((await store.GetEntryAsync(Id, HandlerType, ct))!.RecoveryDisposition == InboxRecoveryDisposition.DeadLetterAcknowledged,
			"generated native read maps the recovery disposition");
		Check(!(await store.GetAllTenantsRecoveryEntriesAsync(null, 100, ct)).Any(value => value.MessageId == Id), "acknowledged recovery leaves new inventory");
		Check(await store.TryAcquireRecoveryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), DateTimeOffset.MaxValue, ct) is null,
			"acknowledged recovery cannot be readmitted by the recovery API");
		Check(!await store.RecordRecoveryDispositionAsync(Id, HandlerType, receipt, InboxRecoveryDisposition.Discarded,
			false, "replayed", ct), "acknowledged receipt cannot be reused");
		Check(await database.StringGetAsync(key) == after, "replayed acknowledgement preserves exact JSON bytes");
		Check(await database.KeyTimeToLiveAsync(key) is null, "recovery acknowledgement introduces no TTL");
	}

	private async Task RecoveryLifecycleAsync(CancellationToken ct)
	{
		const string Id = "recovery-lifecycle";
		var key = CodecKey(Id);
		_ = await store.CreateEntryAsync(Id, HandlerType, "NativeProbe.Recovery", [0, 1, 255], SupportedMetadata(), ct);
		Check(await store.TryAcquireRecoveryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), DateTimeOffset.MaxValue, ct) is null,
			"recovery does not admit Received entries");
		_ = CodecKey("absent-recovery");
		Check(await store.TryAcquireRecoveryLeaseAsync("absent-recovery", HandlerType, TimeSpan.FromMinutes(1), DateTimeOffset.MaxValue, ct) is null
			&& await store.GetEntryAsync("absent-recovery", HandlerType, ct) is null, "recovery never recreates an absent entry");
		var term = await store.TryAcquireLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), ct)
			?? throw new InvalidOperationException("ordinary native admission failed");
		Check(await store.FailAsync(Id, HandlerType, term, "ordinary failure", ct), "ordinary native failure stages recovery");
		var first = await store.TryAcquireRecoveryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), DateTimeOffset.MaxValue, ct)
			?? throw new InvalidOperationException("first native recovery admission failed");
		var liveSnapshot = await database.StringGetAsync(key);
		Check(!(await store.GetAllTenantsRecoveryEntriesAsync(null, 100, ct)).Any(value => value.MessageId == Id),
			"server-side recovery inventory excludes live Processing ownership");
		Check(await database.StringGetAsync(key) == liveSnapshot, "recovery inventory does not mutate the checked document");
		await ExpireRecoveryLeaseAsync(key);
		Check((await store.GetAllTenantsRecoveryEntriesAsync(null, 100, ct)).Any(value => value.MessageId == Id),
			"expired Processing ownership returns to recovery inventory");
		var second = await store.TryAcquireRecoveryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), DateTimeOffset.MaxValue, ct)
			?? throw new InvalidOperationException("expired native recovery could not be reclaimed");
		Check(second.Token != first.Token && second.RetryCount == first.RetryCount, "reclaimed ownership changes term without consuming a failure");
		var owned = await database.StringGetAsync(key);
		Check(!await store.RecordRecoveryDispositionAsync(Id, HandlerType, first, InboxRecoveryDisposition.Discarded, true, "stale", ct),
			"a delayed predecessor cannot finalize its successor's recovery");
		Check(await database.StringGetAsync(key) == owned, "stale recovery leaves successor storage byte-identical");
		await ExpireRecoveryLeaseAsync(key);
		Check(await store.RecordRecoveryDispositionAsync(Id, HandlerType, second, InboxRecoveryDisposition.DeadLetterAcknowledged, true, "final failed handler", ct),
			"an expired but unreplaced recovery holder may settle");
		var acknowledged = await store.GetEntryAsync(Id, HandlerType, ct) ?? throw new InvalidOperationException("acknowledged native entry vanished");
		Check(acknowledged.RetryCount == 2 && acknowledged.LastAttemptAt is not null, "recordFailure charges exactly one native failure");
		Check((await store.GetAllTenantsFailedEntriesAsync(3, null, 100, ct)).Any(value => value.MessageId == Id),
			"old max-filtered inventory retains its marker-independent predicate");
		var ordinary = await store.TryAcquireRetryLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), 3, DateTimeOffset.MaxValue, ct)
			?? throw new InvalidOperationException("old native retry admission rejected explicit restart");
		Check((await store.GetEntryAsync(Id, HandlerType, ct))!.RecoveryDisposition == InboxRecoveryDisposition.None,
			"old retry admission clears the previous lifecycle's recovery marker");
		Check(await store.RecordRecoveryDispositionAsync(Id, HandlerType, ordinary, InboxRecoveryDisposition.Discarded, false, "discard", ct),
			"restarted native lifecycle can record its own disposition");
		term = await store.TryAcquireLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(1), ct)
			?? throw new InvalidOperationException("ordinary admission rejected explicit restart");
		Check((await store.GetEntryAsync(Id, HandlerType, ct))!.RecoveryDisposition == InboxRecoveryDisposition.None,
			"ordinary admission also clears recovery disposition");
		Check(await store.CompleteAsync(Id, HandlerType, first.Token, ct), "late unfenced native success remains dominant");
		var completed = await database.StringGetAsync(key);
		Check(!await store.RecordRecoveryDispositionAsync(Id, HandlerType, new InboxRetryLease(term, 2), InboxRecoveryDisposition.Discarded, false, "too late", ct),
			"recovery cannot demote native successful completion");
		Check(await database.StringGetAsync(key) == completed, "rejected recovery preserves the retained completion marker");
	}

	private async Task RecoveryAdministrationAsync(CancellationToken ct)
	{
		const string Id = "recovery-admin";
		var key = CodecKey(Id);
		_ = await store.CreateEntryAsync(Id, HandlerType, "NativeProbe.Recovery", [0, 1, 255], SupportedMetadata(), ct);
		_ = await store.MarkFailedAsync(Id, HandlerType, "failed", ct);
		var before = await database.StringGetAsync(key);
		Check(!await store.RecordRecoveryDispositionAsync(KeyedTenantPartition.Scoped("other-tenant"), Id, HandlerType, 1,
			InboxRecoveryDisposition.Discarded, false, "wrong tenant", ct), "native admin recovery binds its explicit tenant");
		Check(await database.StringGetAsync(key) == before, "wrong-tenant admin recovery leaves exact bytes unchanged");
		foreach (var (count, disposition, increment) in new[]
		{
			(-1, InboxRecoveryDisposition.Discarded, false),
			(1, InboxRecoveryDisposition.None, false),
			(1, (InboxRecoveryDisposition)99, false),
			(int.MaxValue, InboxRecoveryDisposition.Discarded, true),
		})
		{
			var rejected = false;
			try
			{
				_ = await store.RecordRecoveryDispositionAsync(KeyedTenantPartition.Scoped(Tenant), Id, HandlerType, count, disposition, increment, "invalid", ct);
			}
			catch (ArgumentOutOfRangeException)
			{
				rejected = true;
			}

			Check(rejected, "invalid native recovery input is rejected");
			Check(await database.StringGetAsync(key) == before, "invalid native recovery input leaves exact bytes unchanged");
		}

		using var cancelled = new CancellationTokenSource();
		await cancelled.CancelAsync();
		var cancellationObserved = false;
		try
		{
			_ = await store.RecordRecoveryDispositionAsync(KeyedTenantPartition.Scoped(Tenant), Id, HandlerType, 1,
				InboxRecoveryDisposition.Discarded, false, "cancelled", cancelled.Token);
		}
		catch (OperationCanceledException)
		{
			cancellationObserved = true;
		}

		Check(cancellationObserved && await database.StringGetAsync(key) == before, "pre-cancelled admin recovery observes cancellation without a write");
		Check(await store.RecordRecoveryDispositionAsync(KeyedTenantPartition.Scoped(Tenant), Id, HandlerType, 1,
			InboxRecoveryDisposition.Discarded, true, "discarded", ct), "native admin recovery records a final handler failure");
		Check((await store.GetEntryAsync(Id, HandlerType, ct)) is { RetryCount: 2, RecoveryDisposition: InboxRecoveryDisposition.Discarded },
			"native admin recovery persists count and disposition together");
		await store.MarkProcessingAsync(Id, HandlerType, ct);
		Check((await store.GetEntryAsync(Id, HandlerType, ct))!.RecoveryDisposition == InboxRecoveryDisposition.None, "ordinary MarkProcessing clears recovery disposition");
		_ = await store.MarkFailedAsync(KeyedTenantPartition.Scoped(Tenant), Id, HandlerType, "new failure", 2, ct);
		Check(await store.RecordRecoveryDispositionAsync(KeyedTenantPartition.Scoped(Tenant), Id, HandlerType, 2,
			InboxRecoveryDisposition.Discarded, false, "discarded again", ct), "native admin settlement permits an ordinary lifecycle restart");
		_ = await store.MarkFailedAsync(Id, HandlerType, "ordinary failure after discard", ct);
		Check((await store.GetEntryAsync(Id, HandlerType, ct)) is { RetryCount: 3, RecoveryDisposition: InboxRecoveryDisposition.None },
			"ordinary MarkFailed clears recovery disposition and charges its new failure");
	}

	private async Task ExpireRecoveryLeaseAsync(RedisKey key)
	{
		// Deterministic fixture intervention changes only the existing lease deadline, never the failure
		// count, term or message. Production recovery still decides reclaimability in its real Lua CAS.
		using var document = JsonDocument.Parse((string)(await database.StringGetAsync(key))!);
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			foreach (var property in document.RootElement.EnumerateObject())
			{
				if (!property.NameEquals("LeaseExpiresAt")) property.WriteTo(writer);
			}

			writer.WriteNumber("LeaseExpiresAt", 0);
			writer.WriteEndObject();
		}

		await database.StringSetAsync(key, buffer.WrittenSpan.ToArray());
	}

	private void AssertRecoveryContent(JsonElement before, JsonElement after)
	{
		foreach (var name in new[] { "MessageId", "HandlerType", "MessageType", "Payload", "Metadata", "TenantId", "ReceivedAt", "Extension" })
		{
			Check(JsonElement.DeepEquals(before.GetProperty(name), after.GetProperty(name)), $"native recovery preserves {name}");
		}
	}
}
