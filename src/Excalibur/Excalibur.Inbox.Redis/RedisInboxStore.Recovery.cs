// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text.Json;

using Excalibur.Dispatch;

using StackExchange.Redis;

namespace Excalibur.Inbox.Redis;

public sealed partial class RedisInboxStore
{
	// Inventory takes no ownership. Evaluate expiry on the server responsible for this explicit key,
	// and return exactly the snapshot checked there; a separate GET could observe another lifecycle.
	private const string ExpiredRecoveryCandidateScript =
		"""
		local v = redis.call('GET', KEYS[1])
		if not v then return false end
		local ok, doc = pcall(cjson.decode, v)
		if not ok or not doc then return false end
		if tonumber(doc.Status) ~= tonumber(ARGV[1]) then return false end
		if (tonumber(doc.RecoveryDisposition) or 0) ~= 0 then return false end
		local expiry = tonumber(doc.LeaseExpiresAt)
		if not expiry then return false end
		local t = redis.call('TIME')
		local now_ms = (tonumber(t[1]) * 1000) + math.floor(tonumber(t[2]) / 1000)
		if expiry >= now_ms then return false end
		return v
		""";

	// All predicates and the exact snapshot compare are decided in one Redis operation. CJSON reads
	// control fields only; the prepared replacement copies payload/metadata/unknown JSON without rounding.
	private const string RecoveryDispositionScript =
		"""
		local v = redis.call('GET', KEYS[1])
		if not v then return 0 end
		local ok, doc = pcall(cjson.decode, v)
		if not ok or not doc then return 0 end
		local status = tonumber(doc.Status)
		if ARGV[1] == '1' then
			if status ~= tonumber(ARGV[5]) or doc.LeaseToken ~= ARGV[2] then return 0 end
		elseif status ~= tonumber(ARGV[5]) and status ~= tonumber(ARGV[6]) then
			return 0
		end
		if (tonumber(doc.RetryCount) or 0) ~= tonumber(ARGV[3]) then return 0 end
		if (tonumber(doc.RecoveryDisposition) or 0) ~= 0 then return 0 end
		if v ~= ARGV[4] then return 2 end
		redis.call('SET', KEYS[1], ARGV[7])
		return 1
		""";

	/// <inheritdoc/>
	public ValueTask<InboxRetryLease?> TryAcquireRecoveryLeaseAsync(
		string messageId, string handlerType, TimeSpan leaseDuration, DateTimeOffset lastAttemptBefore,
		CancellationToken cancellationToken) =>
		AcquireLeaseCoreAsync(messageId, handlerType, leaseDuration, null, lastAttemptBefore, cancellationToken, recovery: true);

	/// <inheritdoc/>
	public async ValueTask<IEnumerable<InboxEntry>> GetAllTenantsRecoveryEntriesAsync(
		DateTimeOffset? olderThan, int batchSize, CancellationToken cancellationToken)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
		cancellationToken.ThrowIfCancellationRequested();
		var db = await GetDatabaseAsync().ConfigureAwait(false);
		var entries = new List<InboxEntry>();
		foreach (var (entry, leaseExpiresAt) in await ReadAllDocumentsAsync(db, $"{_options.KeyPrefix}:*", cancellationToken).ConfigureAwait(false))
		{
			cancellationToken.ThrowIfCancellationRequested();
			var candidate = entry;
			if (entry.Status == InboxStatus.Processing && leaseExpiresAt.HasValue)
			{
				var tenant = KeyedTenantPartition.FromStoredValue(entry.TenantId);
				var snapshot = await db.ScriptEvaluateAsync(ExpiredRecoveryCandidateScript,
					[GetKey(tenant.TenantId, entry.MessageId, entry.HandlerType)], [(int)InboxStatus.Processing]).ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
				if (snapshot.IsNull)
				{
					continue;
				}

				(candidate, _) = DeserializeDocument(((string?)snapshot)!);
			}
			else if (entry.Status != InboxStatus.Failed)
			{
				continue;
			}

			if (candidate.RecoveryDisposition == InboxRecoveryDisposition.None
				&& (!olderThan.HasValue || candidate.LastAttemptAt is null || candidate.LastAttemptAt < olderThan))
			{
				entries.Add(candidate);
				if (entries.Count >= batchSize)
				{
					break;
				}
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		return entries;
	}

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		string messageId, string handlerType, InboxRetryLease lease, InboxRecoveryDisposition disposition,
		bool recordFailure, string errorMessage, CancellationToken cancellationToken) =>
		RecordRecoveryDispositionCoreAsync(CurrentTenantScope.TenantId, messageId, handlerType,
			lease.RetryCount, lease.Token, disposition, recordFailure, errorMessage, cancellationToken);

	/// <inheritdoc/>
	public ValueTask<bool> RecordRecoveryDispositionAsync(
		KeyedTenantPartition tenant, string messageId, string handlerType, int expectedRetryCount,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(tenant);
		return RecordRecoveryDispositionCoreAsync(tenant.TenantId, messageId, handlerType,
			expectedRetryCount, null, disposition, recordFailure, errorMessage, cancellationToken);
	}

	private async ValueTask<bool> RecordRecoveryDispositionCoreAsync(
		string tenantId, string messageId, string handlerType, int expectedRetryCount, LeaseToken? lease,
		InboxRecoveryDisposition disposition, bool recordFailure, string errorMessage, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
		ArgumentException.ThrowIfNullOrWhiteSpace(handlerType);
		ArgumentNullException.ThrowIfNull(errorMessage);
		ArgumentOutOfRangeException.ThrowIfNegative(expectedRetryCount);
		if (disposition is not (InboxRecoveryDisposition.DeadLetterAcknowledged or InboxRecoveryDisposition.Discarded))
		{
			throw new ArgumentOutOfRangeException(nameof(disposition));
		}

		if (recordFailure && expectedRetryCount == int.MaxValue)
		{
			throw new ArgumentOutOfRangeException(nameof(expectedRetryCount), "The failure count cannot be incremented beyond Int32.MaxValue.");
		}

		cancellationToken.ThrowIfCancellationRequested();
		if (lease is { } term && string.IsNullOrEmpty(term.Value))
		{
			return false;
		}

		var key = GetKey(tenantId, messageId, handlerType);
		var db = await GetDatabaseAsync().ConfigureAwait(false);
		while (true)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var snapshot = await db.StringGetAsync(key).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			if (snapshot.IsNull)
			{
				return false;
			}

			byte[] replacement;
			using (var document = JsonDocument.Parse((byte[])snapshot!))
			{
				var root = document.RootElement;
				var status = (InboxStatus)root.GetProperty("Status").GetInt32();
				var count = root.TryGetProperty("RetryCount", out var retry) && retry.ValueKind != JsonValueKind.Null ? retry.GetInt32() : 0;
				if (ReadRecoveryDisposition(root) != InboxRecoveryDisposition.None || count != expectedRetryCount
					|| (status != InboxStatus.Processing && (lease.HasValue || status != InboxStatus.Failed))
					|| (lease is { } held && (!root.TryGetProperty("LeaseToken", out var token)
						|| token.ValueKind != JsonValueKind.String || token.GetString() != held.Value)))
				{
					return false;
				}

				replacement = PatchRecoveryDisposition(root, disposition, recordFailure, expectedRetryCount, errorMessage);
			}

			cancellationToken.ThrowIfCancellationRequested();
			var result = (long)await db.ScriptEvaluateAsync(RecoveryDispositionScript, [key],
				[lease.HasValue ? 1 : 0, lease?.Value ?? string.Empty, expectedRetryCount, snapshot,
					(int)InboxStatus.Processing, (int)InboxStatus.Failed, replacement]).ConfigureAwait(false);
			if (result != 2)
			{
				return result == 1;
			}
		}
	}

	private static InboxRecoveryDisposition ReadRecoveryDisposition(JsonElement document) =>
		document.TryGetProperty("RecoveryDisposition", out var disposition) && disposition.ValueKind != JsonValueKind.Null
			? (InboxRecoveryDisposition)disposition.GetInt32() : InboxRecoveryDisposition.None;

	private static byte[] PatchRecoveryDisposition(JsonElement document, InboxRecoveryDisposition disposition,
		bool recordFailure, int expectedRetryCount, string errorMessage)
	{
		var buffer = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(buffer))
		{
			writer.WriteStartObject();
			foreach (var property in document.EnumerateObject())
			{
				if (property.NameEquals("Status") || property.NameEquals("RecoveryDisposition")
					|| property.NameEquals("LeaseExpiresAt") || property.NameEquals("LeaseToken")
					|| property.NameEquals("NextAttemptAt") || property.NameEquals("LastError")
					|| (recordFailure && (property.NameEquals("RetryCount") || property.NameEquals("LastAttemptAt"))))
				{
					continue;
				}

				property.WriteTo(writer);
			}

			writer.WriteNumber("Status", (int)InboxStatus.Failed);
			writer.WriteNumber("RecoveryDisposition", (int)disposition);
			writer.WriteString("LastError", errorMessage);
			if (recordFailure)
			{
				writer.WriteNumber("RetryCount", checked(expectedRetryCount + 1));
				// Match the provider's existing failure timestamp clock. Lease expiry alone uses Redis TIME.
				writer.WriteString("LastAttemptAt", DateTimeOffset.UtcNow);
			}

			writer.WriteEndObject();
		}

		return buffer.WrittenSpan.ToArray();
	}
}
