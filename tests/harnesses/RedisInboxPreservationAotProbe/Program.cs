// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Inbox.Redis;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

internal static class Program
{
	private static async Task<int> Main(string[] args)
	{
		if (args.Length != 1)
		{
			Console.Error.WriteLine("Pass the connection string for a local Redis instance.");
			return 2;
		}

		var checks = new ProbeChecks();
		checks.Check(!RuntimeFeature.IsDynamicCodeSupported, "the probe must execute as a native binary");
		checks.Check(!JsonSerializer.IsReflectionEnabledByDefault, "reflection-based JSON must remain disabled");
		var prefix = $"native-inbox-preservation-{Guid.NewGuid():N}";
		await using var connection = await ConnectionMultiplexer.ConnectAsync(args[0]);
		var database = connection.GetDatabase();
		await using var store = new RedisInboxStore(connection, Options.Create(new RedisInboxOptions
		{
			ConnectionString = args[0],
			KeyPrefix = prefix,
		}), NullLogger<RedisInboxStore>.Instance, new ProbeTenantContext());
		return await new RedisProbe(store, database, prefix, checks).RunAsync();
	}
}

internal sealed partial class RedisProbe(RedisInboxStore store, IDatabase database, string prefix, ProbeChecks checks)
{
	private const string MessageId = "message";
	private const string HandlerType = "handler";
	private const string Tenant = "native-tenant";
	private const string ExpectedMetadataJson =
		"""{"String":"a\u003Cb\u003E\u0026\u0022\u96EA","Bool":true,"Byte":7,"Short":-8,"Int":42,"Long":9007199254740993,"Float":1.5,"Double":2.25,"Decimal":1234567890.1234567890123456789,"Guid":"550e8400-e29b-41d4-a716-446655440000","DateTime":"2026-01-02T03:04:05Z","DateTimeOffset":"2026-01-02T03:04:05+02:00","Element":{"Nested":[1,"two",null],"EmptyArray":[],"EmptyObject":{}},"Null":null,"Case":"upper","case":"lower"}""";
	private readonly List<RedisKey> _ownedKeys = [];
	private readonly List<string> _codecFailures = [];
	private int _codecSteps;

	internal async Task<int> RunAsync()
	{
		RedisKey key = $"{prefix}:{Tenant}:{MessageId}:{HandlerType}";
		_ownedKeys.Add(key);
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		try
		{
			await PreserveExistingEntryAsync(key, deadline.Token);
			Console.WriteLine($"PASS: {checks.Count} existing-entry native Redis preservation checks");
			await RunCodecStepAsync("public Create, stored format and Get", CreateAndReadAsync);
			await RunCodecStepAsync("Get independently seeded legacy document", ReadLegacyAsync);
			await RunCodecStepAsync("missing-key ordinary lease acquisition and Get", AcquireMissingAsync);
			await RunCodecStepAsync("Complete independently seeded owned document", CompleteSeededAsync);
			await RunCodecStepAsync("unsupported metadata on absent key", RejectUnsupportedNewAsync);
			await RunCodecStepAsync("unsupported metadata preserves existing key", RejectUnsupportedExistingAsync);
			await RunCodecStepAsync("retry receipt admission and fenced failure", RetryReceiptAsync);
			await RunCodecStepAsync("exhausted legacy recovery and acknowledged exclusion", RecoveryAcknowledgementAsync);
			await RunCodecStepAsync("recovery fencing, expiry and ordinary lifecycle restart", RecoveryLifecycleAsync);
			await RunCodecStepAsync("administrative recovery and invalid request guards", RecoveryAdministrationAsync);

			if (_codecFailures.Count != 0)
			{
				Console.Error.WriteLine($"FAIL: {_codecFailures.Count} of {_codecSteps} native Redis codec and retry steps failed; {checks.Count} checks passed");
				return 1;
			}

			Console.WriteLine($"PASS: {checks.Count} native Redis preservation, codec and retry checks ({_codecSteps} codec and retry steps)");
			return 0;
		}
		finally
		{
			await database.KeyDeleteAsync(_ownedKeys.ToArray());
		}
	}

	private async Task PreserveExistingEntryAsync(RedisKey key, CancellationToken cancellationToken)
	{
		await database.StringSetAsync(key,
			"""
			{"MessageId":"message","HandlerType":"handler","MessageType":"NativeProbe.Message","Payload":"AAH/","Metadata":{"Large":9007199254740993,"Precise":1234567890.1234567890123456789,"EmptyArray":[],"Text":"native 雪"},"ReceivedAt":"2026-01-01T00:00:00+00:00","ProcessedAt":null,"Status":0,"RetryCount":0,"LastError":null,"LastAttemptAt":null,"TenantId":"native-tenant","CorrelationId":"native-correlation","Source":"native-source","Extension":{"future":9007199254740993,"empty":[]}}
			""");
		var first = await store.TryAcquireLeaseAsync(MessageId, HandlerType, TimeSpan.FromMinutes(5), cancellationToken)
			?? throw new InvalidOperationException("the existing Received entry must be admitted");
		checks.RecordSuccess();
		AssertMessagePreserved((string)(await database.StringGetAsync(key))!);
		Check(await store.TryAcquireLeaseAsync(MessageId, HandlerType, TimeSpan.FromMinutes(5), cancellationToken) is null,
			"a live claim must exclude a second claimant");
		Check(await store.FailAsync(MessageId, HandlerType, first, "transient", cancellationToken),
			"the owner must record failure");
		var failed = (string)(await database.StringGetAsync(key))!;
		AssertMessagePreserved(failed);
		using (var state = JsonDocument.Parse(failed))
		{
			Check(state.RootElement.GetProperty("Status").GetInt32() == (int)InboxStatus.Failed, "failure must be persisted");
			Check(state.RootElement.GetProperty("RetryCount").GetInt32() == 1, "failure must increment once");
		}

		Check(!await store.FailAsync(MessageId, HandlerType, first, "duplicate", cancellationToken),
			"a repeated failure cannot consume another attempt");
		Check((string)(await database.StringGetAsync(key))! == failed, "a refused failure must preserve the document");
		var retry = await store.TryAcquireLeaseAsync(MessageId, HandlerType, TimeSpan.FromMinutes(5), cancellationToken)
			?? throw new InvalidOperationException("a failed entry must be readmitted");
		checks.RecordSuccess();
		var readmitted = (string)(await database.StringGetAsync(key))!;
		AssertMessagePreserved(readmitted);
		using (var state = JsonDocument.Parse(readmitted))
		{
			Check(state.RootElement.GetProperty("Status").GetInt32() == (int)InboxStatus.Processing, "readmission must be persisted");
			Check(state.RootElement.GetProperty("RetryCount").GetInt32() == 1, "readmission must retain retry history");
		}

		using var cancelled = new CancellationTokenSource();
		cancelled.Cancel();
		var observedCancellation = false;
		try
		{
			await store.FailAsync(MessageId, HandlerType, retry, "cancelled", cancelled.Token);
		}
		catch (OperationCanceledException)
		{
			observedCancellation = true;
		}

		Check(observedCancellation, "pre-cancelled failure must observe cancellation");
		Check((string)(await database.StringGetAsync(key))! == readmitted, "pre-cancelled failure must not mutate storage");
	}

	private async Task CreateAndReadAsync(CancellationToken ct)
	{
		const string Id = "codec-created";
		var createdKey = CodecKey(Id);
		_ = await store.CreateEntryAsync(Id, HandlerType, "NativeProbe.Codec", [0, 1, 255], SupportedMetadata(), ct);
		var raw = await database.StringGetAsync(createdKey);
		Check(!raw.IsNull, "public Create stores a document");
		using (var document = JsonDocument.Parse((string)raw!))
		{
			var root = document.RootElement;
			Check(root.GetProperty("MessageId").GetString() == Id && root.GetProperty("HandlerType").GetString() == HandlerType
				&& root.GetProperty("MessageType").GetString() == "NativeProbe.Codec", "stored identities retain their PascalCase fields");
			Check(!root.TryGetProperty("messageId", out _) && !root.TryGetProperty("metadata", out _), "the codec does not switch to camelCase");
			Check(root.GetProperty("Payload").GetString() == "AAH/", "payload retains its exact base64 representation");
			Check(root.GetProperty("TenantId").GetString() == Tenant, "public Create persists the selected tenant");
			Check(root.GetProperty("ReceivedAt").ValueKind == JsonValueKind.String, "receipt time retains its string representation");
			Check(root.GetProperty("ProcessedAt").ValueKind == JsonValueKind.Null
				&& root.GetProperty("LastError").ValueKind == JsonValueKind.Null
				&& root.GetProperty("LastAttemptAt").ValueKind == JsonValueKind.Null
				&& root.GetProperty("CorrelationId").ValueKind == JsonValueKind.Null
				&& root.GetProperty("Source").ValueKind == JsonValueKind.Null
				&& root.GetProperty("LeaseExpiresAt").ValueKind == JsonValueKind.Null, "nullable document properties remain present as null");
			Check(root.GetProperty("Status").GetInt32() == (int)InboxStatus.Received && root.GetProperty("RetryCount").GetInt32() == 0,
				"initial status and retry count retain their numeric representation");
			Check(root.GetProperty("Metadata").GetRawText() == ExpectedMetadataJson, "metadata preserves exact keys, escaping, shapes and numeric precision");
		}

		AssertCodecEntry(await store.GetEntryAsync(Id, HandlerType, ct), Id);
	}

	private async Task ReadLegacyAsync(CancellationToken ct)
	{
		const string Id = "codec-legacy";
		var legacyKey = CodecKey(Id);
		var legacy = $$"""
			{"MessageId":"{{Id}}","HandlerType":"handler","MessageType":"NativeProbe.Codec","Payload":"AAH/","Metadata":{{ExpectedMetadataJson}},"ReceivedAt":"2026-01-01T00:00:00+00:00","ProcessedAt":null,"Status":0,"LastError":null,"RetryCount":0,"LastAttemptAt":null,"CorrelationId":null,"TenantId":"native-tenant","Source":null,"LeaseExpiresAt":null}
			""";
		await database.StringSetAsync(legacyKey, legacy);
		AssertCodecEntry(await store.GetEntryAsync(Id, HandlerType, ct), Id);
		Check((string)(await database.StringGetAsync(legacyKey))! == legacy, "reading a legacy document does not rewrite it");
	}

	private async Task AcquireMissingAsync(CancellationToken ct)
	{
		const string Id = "codec-missing-lease";
		var missingKey = CodecKey(Id);
		Check(!await database.KeyExistsAsync(missingKey), "the ordinary lease creation starts with an absent key");
		var term = await store.TryAcquireLeaseAsync(Id, HandlerType, TimeSpan.FromMinutes(5), ct);
		Check(term is not null, "ordinary missing-key acquisition creates a lease without reflection");
		var entry = await store.GetEntryAsync(Id, HandlerType, ct);
		Check(entry is not null && entry.MessageId == Id && entry.HandlerType == HandlerType, "the missing-key lease reads back its identity");
		Check(entry is not null && entry.Status == InboxStatus.Processing && entry.TenantId == Tenant, "the missing-key lease reads back its state and tenant");
		Check(entry is not null && entry.MessageType == "Unknown" && entry.Payload.Length == 0 && entry.Metadata.Count == 0,
			"ordinary missing-key acquisition retains its existing placeholder semantics");
	}

	private async Task CompleteSeededAsync(CancellationToken ct)
	{
		const string Id = "codec-completed";
		var completedKey = CodecKey(Id);
		await database.StringSetAsync(completedKey,
			"""
			{"MessageId":"codec-completed","HandlerType":"handler","MessageType":"NativeProbe.Codec","Payload":"AAH/","Metadata":{},"ReceivedAt":"2026-01-01T00:00:00+00:00","Status":1,"RetryCount":0,"TenantId":"native-tenant","LeaseExpiresAt":4102444800000,"LeaseToken":"codec-owner"}
			""");
		// Completion is deliberately unfenced; the seed isolates its existing public codec path.
		Check(await store.CompleteAsync(Id, HandlerType, new LeaseToken("codec-owner"), ct), "public Complete records the terminal mark without reflection");
		var entry = await store.GetEntryAsync(Id, HandlerType, ct);
		Check(entry is not null && entry.MessageId == Id && entry.HandlerType == HandlerType, "completed entry reads back its identity");
		Check(entry is not null && entry.Status == InboxStatus.Processed && entry.ProcessedAt is not null && entry.TenantId == Tenant,
			"completed entry reads back its terminal state, time and tenant");
		Check(await store.IsProcessedAsync(Id, HandlerType, ct), "IsProcessed recognizes the completed native entry");
	}

	private async Task RejectUnsupportedNewAsync(CancellationToken ct)
	{
		const string Id = "codec-unsupported-new";
		var unsupportedKey = CodecKey(Id);
		Check(!await database.KeyExistsAsync(unsupportedKey), "unsupported-value creation starts with an absent key");
		var failure = await TryUnsupportedCreateAsync(Id, ct);
		Check(!await database.KeyExistsAsync(unsupportedKey), "unsupported native metadata cannot create a partial document");
		AssertUnsupportedType(failure);
	}

	private async Task RejectUnsupportedExistingAsync(CancellationToken ct)
	{
		const string Id = "codec-unsupported-existing";
		var unsupportedKey = CodecKey(Id);
		const string Existing = """{"MessageId":"codec-unsupported-existing","HandlerType":"handler","Status":2,"TenantId":"native-tenant","Extension":{"keep":9007199254740993}}""";
		await database.StringSetAsync(unsupportedKey, Existing);
		var failure = await TryUnsupportedCreateAsync(Id, ct);
		Check((string)(await database.StringGetAsync(unsupportedKey))! == Existing, "unsupported native metadata leaves an existing document byte-identical");
		AssertUnsupportedType(failure);
	}

	private async Task RetryReceiptAsync(CancellationToken ct)
	{
		const string MissingId = "retry-missing";
		const string Id = "retry-receipt";
		var missingKey = CodecKey(MissingId);
		var retryKey = CodecKey(Id);
		var cutoff = DateTimeOffset.UtcNow.AddDays(1);
		var duration = TimeSpan.FromMinutes(5);
		Check(!await database.KeyExistsAsync(missingKey), "retry admission starts with an absent key");
		Check(await store.TryAcquireRetryLeaseAsync(MissingId, HandlerType, duration, 3, cutoff, ct) is null,
			"retry admission refuses a missing message");
		Check(!await database.KeyExistsAsync(missingKey), "retry admission does not create a placeholder");
		_ = await store.CreateEntryAsync(Id, HandlerType, "NativeProbe.Retry", [0, 1, 255], SupportedMetadata(), ct);
		_ = await store.MarkFailedAsync(Id, HandlerType, "first failure", ct);
		using var staged = JsonDocument.Parse((string)(await database.StringGetAsync(retryKey))!);
		Check(staged.RootElement.GetProperty("Status").GetInt32() == (int)InboxStatus.Failed
			&& staged.RootElement.GetProperty("RetryCount").GetInt32() == 1, "staging records the first failure");
		var receipt = await store.TryAcquireRetryLeaseAsync(Id, HandlerType, duration, 3, cutoff, ct)
			?? throw new InvalidOperationException("a failed entry below its budget must receive a retry receipt");
		checks.RecordSuccess();
		Check(receipt.RetryCount == 1, "the receipt carries the admitted failure count");
		var acquired = await database.StringGetAsync(retryKey);
		var mismatched = receipt with { RetryCount = receipt.RetryCount + 1 };
		Check(!await store.FailRetryAsync(Id, HandlerType, mismatched, "wrong count", null, ct),
			"a receipt with the right token and wrong count is refused");
		Check(await database.StringGetAsync(retryKey) == acquired, "a mismatched receipt leaves the document byte-identical");
		Check(await store.FailRetryAsync(Id, HandlerType, receipt, "second failure", null, ct),
			"the rightful receipt records failure");
		var failed = await database.StringGetAsync(retryKey);
		using var final = JsonDocument.Parse((string)failed!);
		Check(final.RootElement.GetProperty("Status").GetInt32() == (int)InboxStatus.Failed
			&& final.RootElement.GetProperty("RetryCount").GetInt32() == 2
			&& final.RootElement.GetProperty("LastError").GetString() == "second failure", "rightful failure increments the count exactly once");
		var changedFields = staged.RootElement.EnumerateObject()
			.Where(property => property.Name is not ("Status" or "RetryCount" or "LastError" or "LastAttemptAt" or "LeaseExpiresAt" or "LeaseToken"))
			.Where(property => !final.RootElement.TryGetProperty(property.Name, out var value) || !JsonElement.DeepEquals(value, property.Value))
			.Select(property => $"{property.Name}: before={property.Value.GetRawText()}, after={(final.RootElement.TryGetProperty(property.Name, out var value) ? value.GetRawText() : "<missing>")}")
			.ToArray();
		Check(changedFields.Length == 0,
			"retry failure preserves every staged content field, metadata precision and tenant; " + string.Join("; ", changedFields));
		Check(final.RootElement.GetProperty("Metadata").GetProperty("Long").GetInt64() == 9007199254740993L,
			"retry failure preserves integer precision beyond the exact double range");
		Check(final.RootElement.GetProperty("Metadata").GetProperty("Decimal").GetDecimal() == 1234567890.1234567890123456789m,
			"retry failure preserves the exact decimal metadata value");
		Check(!await store.FailRetryAsync(Id, HandlerType, receipt, "replayed failure", null, ct), "a replayed retry receipt is refused");
		Check(await database.StringGetAsync(retryKey) == failed, "a replayed retry receipt leaves the document byte-identical");
		Check(await store.TryAcquireRetryLeaseAsync(Id, HandlerType, duration, 2, cutoff, ct) is null,
			"retry admission refuses a message at its failure budget");
		Check(await database.StringGetAsync(retryKey) == failed, "budget refusal leaves the document byte-identical");
	}

	private RedisKey CodecKey(string messageId)
	{
		RedisKey codecKey = $"{prefix}:{Tenant}:{messageId}:{HandlerType}";
		_ownedKeys.Add(codecKey);
		return codecKey;
	}

	private async Task RunCodecStepAsync(string name, Func<CancellationToken, Task> step)
	{
		_codecSteps++;
		using var stepDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		try
		{
			await step(stepDeadline.Token);
			Console.WriteLine($"ok: native step {name}");
		}
		catch (Exception exception)
		{
			var failure = $"{name}: {exception.GetType().FullName}: {exception.Message}";
			_codecFailures.Add(failure);
			Console.Error.WriteLine("NOT OK: native step " + failure);
		}
	}

	private static Dictionary<string, object> SupportedMetadata()
	{
		using var element = JsonDocument.Parse("""{"Nested":[1,"two",null],"EmptyArray":[],"EmptyObject":{}}""");
		return new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["String"] = "a<b>&\"雪",
			["Bool"] = true,
			["Byte"] = (byte)7,
			["Short"] = (short)-8,
			["Int"] = 42,
			["Long"] = 9007199254740993L,
			["Float"] = 1.5f,
			["Double"] = 2.25d,
			["Decimal"] = 1234567890.1234567890123456789m,
			["Guid"] = Guid.Parse("550e8400-e29b-41d4-a716-446655440000"),
			["DateTime"] = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
			["DateTimeOffset"] = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)),
			["Element"] = element.RootElement.Clone(),
			["Null"] = null!,
			["Case"] = "upper",
			["case"] = "lower",
		};
	}

	private void AssertCodecEntry(InboxEntry? entry, string messageId)
	{
		var actual = entry ?? throw new InvalidOperationException("the codec entry must read back");
		checks.RecordSuccess();
		Check(actual.MessageId == messageId && actual.HandlerType == HandlerType && actual.MessageType == "NativeProbe.Codec", "Get preserves the staged identities");
		Check(actual.Payload.AsSpan().SequenceEqual(new byte[] { 0, 1, 255 }), "Get preserves the payload bytes");
		Check(actual.Status == InboxStatus.Received && actual.TenantId == Tenant, "Get preserves the staged status and tenant");
		using var expected = JsonDocument.Parse(ExpectedMetadataJson);
		Check(actual.Metadata.Count == 16, "Get preserves every metadata key, including case-distinct keys");
		Check(actual.Metadata["Null"] is null, "Get preserves a null metadata value as null");
		Check(actual.Metadata.All(pair => pair.Value is null or JsonElement), "Get exposes non-null metadata values as JsonElement");
		Check(actual.Metadata.All(pair => pair.Value is null
			? expected.RootElement.GetProperty(pair.Key).ValueKind == JsonValueKind.Null
			: pair.Value is JsonElement value && value.GetRawText() == expected.RootElement.GetProperty(pair.Key).GetRawText()),
			"Get preserves metadata shapes, scalar values and numeric precision");
	}

	private async Task<Exception?> TryUnsupportedCreateAsync(string messageId, CancellationToken cancellationToken)
	{
		try
		{
			_ = await store.CreateEntryAsync(messageId, HandlerType, "NativeProbe.Unsupported", [0, 1, 255],
				new Dictionary<string, object> { ["Unsupported"] = new UnsupportedMetadataValue("retain-or-reject") }, cancellationToken);
			return null;
		}
		catch (Exception exception)
		{
			return exception;
		}
	}

	private void AssertUnsupportedType(Exception? failure)
	{
		Check(failure is NotSupportedException, $"unsupported native metadata must throw NotSupportedException, observed {failure?.GetType().FullName ?? "success"}");
		Check(failure!.Message.Contains(typeof(UnsupportedMetadataValue).FullName!, StringComparison.Ordinal), "unsupported-value failure names the application type");
	}

	private void AssertMessagePreserved(string json)
	{
		using var document = JsonDocument.Parse(json);
		var root = document.RootElement;
		Check(root.GetProperty("MessageId").GetString() == MessageId, "message identity");
		Check(root.GetProperty("HandlerType").GetString() == HandlerType, "handler identity");
		Check(root.GetProperty("MessageType").GetString() == "NativeProbe.Message", "message type");
		Check(root.GetProperty("Payload").GetString() == "AAH/", "payload");
		Check(root.GetProperty("TenantId").GetString() == Tenant, "tenant");
		Check(root.GetProperty("CorrelationId").GetString() == "native-correlation", "correlation");
		Check(root.GetProperty("Source").GetString() == "native-source", "source");
		var metadata = root.GetProperty("Metadata");
		Check(metadata.GetProperty("Large").GetInt64() == 9007199254740993L, "large integer precision");
		Check(metadata.GetProperty("Precise").GetDecimal() == 1234567890.1234567890123456789m, "decimal precision");
		Check(metadata.GetProperty("EmptyArray").ValueKind == JsonValueKind.Array, "empty array shape");
		Check(metadata.GetProperty("EmptyArray").GetArrayLength() == 0, "empty array content");
		Check(metadata.GetProperty("Text").GetString() == "native 雪", "Unicode metadata");
		Check(root.GetProperty("Extension").GetProperty("future").GetInt64() == 9007199254740993L, "unknown property");
		Check(root.GetProperty("Extension").GetProperty("empty").ValueKind == JsonValueKind.Array, "unknown array shape");
	}

	private void Check(bool condition, string assertion) => checks.Check(condition, assertion);
}

internal sealed class ProbeChecks
{
	internal int Count { get; private set; }

	internal void RecordSuccess() => Count++;

	internal void Check(bool condition, string assertion)
	{
		if (!condition)
		{
			throw new InvalidOperationException(assertion);
		}

		RecordSuccess();
	}
}

internal sealed class ProbeTenantContext : ITenantContext
{
	public string TenantId => "native-tenant";
	public bool HasTenant => true;
}

internal sealed record UnsupportedMetadataValue(string Value);
