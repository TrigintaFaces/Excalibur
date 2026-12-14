// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Inbox.Redis;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.Redis;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Store")]
public sealed class RedisInboxStoreShould
{
	private const string LegacyCodecDocumentJson =
		"""{"MessageId":"codec-message","HandlerType":"codec-handler","MessageType":"Codec.Message","Payload":"AAH/","Metadata":{"Case":null,"case":"lower","Large":9007199254740993,"Precise":1234567890.1234567890123456789,"Element":{"values":[1,[],{}]}},"ReceivedAt":"2026-01-02T03:04:05+00:00","ProcessedAt":null,"Status":0,"LastError":null,"RetryCount":0,"LastAttemptAt":null,"CorrelationId":null,"TenantId":"tenant-codec","Source":null,"LeaseExpiresAt":null}""";

	private const string CurrentCodecDocumentJson =
		"""{"MessageId":"codec-message","HandlerType":"codec-handler","MessageType":"Codec.Message","Payload":"AAH/","Metadata":{"Case":null,"case":"lower","Large":9007199254740993,"Precise":1234567890.1234567890123456789,"Element":{"values":[1,[],{}]}},"ReceivedAt":"2026-01-02T03:04:05+00:00","ProcessedAt":null,"Status":0,"RecoveryDisposition":0,"LastError":null,"RetryCount":0,"LastAttemptAt":null,"CorrelationId":null,"TenantId":"tenant-codec","Source":null,"LeaseExpiresAt":null}""";

	[Fact]
	public void KeepTheCurrentStoredFormatWithGeneratedMetadata()
	{
		var document = CodecDocument();

		// The recovery marker is additive; the legacy literal remains an independent read fixture below.
		// Lock both writers against the current literal so a shared representation change cannot pass unnoticed.
		JsonSerializer.Serialize(document).ShouldBe(CurrentCodecDocumentJson);
		JsonSerializer.Serialize(document, RedisInboxJsonContext.Default.RedisInboxDocument).ShouldBe(CurrentCodecDocumentJson);
	}

	[Fact]
	public void ReadTheExistingStoredFormatWithGeneratedMetadata()
	{
		var document = JsonSerializer.Deserialize(LegacyCodecDocumentJson, RedisInboxJsonContext.Default.RedisInboxDocument)
			.ShouldNotBeNull();

		document.RecoveryDisposition.ShouldBe((int)InboxRecoveryDisposition.None);
		document.MessageId.ShouldBe("codec-message");
		document.HandlerType.ShouldBe("codec-handler");
		document.MessageType.ShouldBe("Codec.Message");
		document.Payload.ShouldBe(new byte[] { 0, 1, 255 });
		document.TenantId.ShouldBe("tenant-codec");
		document.ProcessedAt.ShouldBeNull();
		document.LeaseExpiresAt.ShouldBeNull();
		var metadata = document.Metadata.ShouldNotBeNull();
		metadata.Count.ShouldBe(5);
		metadata["Case"].ShouldBeNull();
		metadata["case"].ShouldBeOfType<JsonElement>().GetString().ShouldBe("lower");
		metadata["Large"].ShouldBeOfType<JsonElement>().GetInt64().ShouldBe(9007199254740993L);
		metadata["Precise"].ShouldBeOfType<JsonElement>().GetDecimal().ShouldBe(1234567890.1234567890123456789m);
		metadata["Element"].ShouldBeOfType<JsonElement>().GetRawText().ShouldBe("""{"values":[1,[],{}]}""");
	}

	[Fact]
	public void RoundTripAnAcknowledgedRecoveryWithBothWritersAndGeneratedReads()
	{
		var document = CodecDocument();
		document.Status = (int)InboxStatus.Failed;
		document.RecoveryDisposition = (int)InboxRecoveryDisposition.DeadLetterAcknowledged;
		foreach (var json in new[]
		{
			JsonSerializer.Serialize(document),
			JsonSerializer.Serialize(document, RedisInboxJsonContext.Default.RedisInboxDocument),
		})
		{
			using var raw = JsonDocument.Parse(json);
			raw.RootElement.GetProperty("RecoveryDisposition").GetInt32().ShouldBe(1);
			var restored = JsonSerializer.Deserialize(json, RedisInboxJsonContext.Default.RedisInboxDocument).ShouldNotBeNull();
			restored.RecoveryDisposition.ShouldBe((int)InboxRecoveryDisposition.DeadLetterAcknowledged);
			restored.Status.ShouldBe((int)InboxStatus.Failed);
			restored.Payload.ShouldBe(document.Payload);
			var metadata = restored.Metadata.ShouldNotBeNull();
			metadata["Large"].ShouldBeOfType<JsonElement>().GetInt64().ShouldBe(9007199254740993L);
			metadata["Precise"].ShouldBeOfType<JsonElement>().GetDecimal().ShouldBe(1234567890.1234567890123456789m);
		}
	}

	[Fact]
	public void RefuseApplicationMetadataWithoutGeneratedTypeInformation()
	{
		var document = CodecDocument();
		document.Metadata!["Application"] = new CodecMetadata("managed-only");

		Should.Throw<NotSupportedException>(() => JsonSerializer.Serialize(document, RedisInboxJsonContext.Default.RedisInboxDocument))
			.Message.ShouldContain(typeof(CodecMetadata).FullName!);
	}

	[Fact]
	public void ThrowWhenOptionsIsNull()
	{
		var logger = NullLogger<RedisInboxStore>.Instance;

		Should.Throw<ArgumentNullException>(
			() => new RedisInboxStore(null!, logger, tenantContext: new TestTenantContext()));
	}

	[Fact]
	public void ThrowWhenLoggerIsNull()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});

		Should.Throw<ArgumentNullException>(
			() => new RedisInboxStore(options, null!, tenantContext: new TestTenantContext()));
	}

	[Fact]
	public void ThrowWhenConnectionIsNullInOverload()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;

		Should.Throw<ArgumentNullException>(
			() => new RedisInboxStore(null!, options, logger, tenantContext: new TestTenantContext()));
	}

	[Fact]
	public void ThrowWhenOptionsIsNullInOverload()
	{
		var logger = NullLogger<RedisInboxStore>.Instance;

		// Cannot test the connection overload without a real ConnectionMultiplexer,
		// but we can verify the options-only constructor validates
		Should.Throw<ArgumentNullException>(
			() => new RedisInboxStore(null!, logger, tenantContext: new TestTenantContext()));
	}

	[Fact]
	public async Task CreateEntryAsync_ThrowsForNullMessageId()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		await using var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await Should.ThrowAsync<ArgumentException>(
			() => store.CreateEntryAsync(null!, "handler", "type", [], new Dictionary<string, object>(), CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task CreateEntryAsync_ThrowsForEmptyHandlerType()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		await using var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await Should.ThrowAsync<ArgumentException>(
			() => store.CreateEntryAsync("msg-1", string.Empty, "type", [], new Dictionary<string, object>(), CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task MarkProcessedAsync_ThrowsForNullMessageId()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		await using var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await Should.ThrowAsync<ArgumentException>(
			() => store.MarkProcessedAsync(null!, "handler", CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task IsProcessedAsync_ThrowsForNullMessageId()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		await using var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await Should.ThrowAsync<ArgumentException>(
			() => store.IsProcessedAsync(null!, "handler", CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task GetEntryAsync_ThrowsForNullMessageId()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		await using var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await Should.ThrowAsync<ArgumentException>(
			() => store.GetEntryAsync(null!, "handler", CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task MarkFailedAsync_ThrowsForNullMessageId()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		await using var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await Should.ThrowAsync<ArgumentException>(
			() => store.MarkFailedAsync(null!, "handler", "error", CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task DisposeAsync_DoesNotThrow()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await Should.NotThrowAsync(() => store.DisposeAsync().AsTask());
	}

	[Fact]
	public async Task DisposeAsync_CanBeCalledMultipleTimes()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new RedisInboxOptions
		{
			ConnectionString = "localhost:6379"
		});
		var logger = NullLogger<RedisInboxStore>.Instance;
		var store = new RedisInboxStore(options, logger, tenantContext: new TestTenantContext());

		await store.DisposeAsync();
		await Should.NotThrowAsync(() => store.DisposeAsync().AsTask());
	}

	private static RedisInboxDocument CodecDocument()
	{
		using var element = JsonDocument.Parse("""{"values":[1,[],{}]}""");
		return new RedisInboxDocument
		{
			MessageId = "codec-message",
			HandlerType = "codec-handler",
			MessageType = "Codec.Message",
			Payload = [0, 1, 255],
			Metadata = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["Case"] = null!,
				["case"] = "lower",
				["Large"] = 9007199254740993L,
				["Precise"] = 1234567890.1234567890123456789m,
				["Element"] = element.RootElement.Clone(),
			},
			ReceivedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
			TenantId = "tenant-codec",
		};
	}

	private sealed record CodecMetadata(string Name);
}
