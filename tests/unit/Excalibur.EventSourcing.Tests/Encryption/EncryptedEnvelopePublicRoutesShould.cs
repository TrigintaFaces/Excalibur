// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Encryption.Decorators;
using Excalibur.EventSourcing.Snapshots.Security;

using Microsoft.Extensions.Options;

namespace Excalibur.EventSourcing.Tests.Encryption;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Decorator")]
public sealed class EncryptedEnvelopePublicRoutesShould
{
	private const string Body = "{\"Ciphertext\":\"cGF5bG9hZA==\",\"KeyId\":\"frame-key\",\"KeyVersion\":7,\"Algorithm\":0,\"Iv\":\"AAAAAAAAAAAAAAAA\",\"FormatVersion\":2}";
	private static readonly byte[] Plaintext = "payload"u8.ToArray();

	[Theory]
	[InlineData("Event")]
	[InlineData("Projection")]
	[InlineData("Snapshot")]
	public async Task RefuseMalformedAndUnknownFramesBeforeProviderAccess(string route)
	{
		byte[][] refused =
		[
			"EXCR"u8.ToArray(),
			[69, 88, 67, 82, 0],
			[69, 88, 67, 82, 0, 1],
			[69, 88, 67, 82, 0, 2, .. Encoding.UTF8.GetBytes(Body)],
			[69, 88, 67, 82, 0, 255, 123],
		];
		foreach (var frame in refused)
		{
			var harness = new Harness();
			await Should.ThrowAsync<EncryptionException>(() => harness.ReadAsync(route, frame));
			harness.ResolutionCalls.ShouldBe(0);
			harness.DecryptCalls.ShouldBe(0);
			harness.EncryptCalls.ShouldBe(0);
		}
	}

	[Theory]
	[InlineData("Event")]
	[InlineData("Projection")]
	[InlineData("Snapshot")]
	public async Task ReadLiteralLegacyAndCurrentFrames(string route)
	{
		byte[][] frames =
		[
			[.. "EXCR \t\r\n"u8, .. Encoding.UTF8.GetBytes(Body)],
			[69, 88, 67, 82, 0, 1, .. Encoding.UTF8.GetBytes(Body)],
		];
		foreach (var frame in frames)
		{
			var harness = new Harness();
			(await harness.ReadAsync(route, frame)).ShouldBe(Plaintext);
			harness.DecryptCalls.ShouldBe(1);
			harness.ResolutionCalls.ShouldBe(1);
		}
	}

	[Theory]
	[InlineData("Event")]
	[InlineData("Projection")]
	[InlineData("Snapshot")]
	public async Task PreserveTheReaderSpecificDuplicatePropertyPolicy(string route)
	{
		var duplicated = Encoding.UTF8.GetBytes(Body.Replace(
			"\"KeyId\":\"frame-key\"", "\"KeyId\":\"frame-key\",\"KeyId\":\"another-key\"", StringComparison.Ordinal));
		byte[][] frames = [[.. "EXCR"u8, .. duplicated], [69, 88, 67, 82, 0, 1, .. duplicated]];
		foreach (var frame in frames)
		{
			// The public metadata parser intentionally has a different JSON policy from these readers.
			EncryptedData.TryParse(frame, out _).ShouldBeTrue();
			var harness = new Harness();
			await Should.ThrowAsync<JsonException>(() => harness.ReadAsync(route, frame));
			harness.ResolutionCalls.ShouldBe(0);
			harness.DecryptCalls.ShouldBe(0);
		}
	}

	[Theory]
	[InlineData("Projection")]
	[InlineData("Snapshot")]
	public async Task PersistTheVersionedFrameFromEachWriter(string route)
	{
		var harness = new Harness();
		var framed = await harness.WriteAsync(route);
		framed.Take(6).ShouldBe(new byte[] { 69, 88, 67, 82, 0, 1 });
		using var body = JsonDocument.Parse(framed.AsMemory(6));
		body.RootElement.GetProperty("Ciphertext").GetBytesFromBase64().ShouldBe(Plaintext);
		body.RootElement.GetProperty("KeyId").GetString().ShouldBe("frame-key");
		body.RootElement.GetProperty("FormatVersion").GetInt32().ShouldBe(2);
		harness.EncryptCalls.ShouldBe(1);
	}

	[Fact]
	public async Task PreserveTheExplicitDisabledEventStoreBypass()
	{
		var harness = new Harness();
		var frame = new byte[] { 69, 88, 67, 82, 0, 9, 123 };
		(await harness.ReadEventAsync(frame, EncryptionMode.Disabled)).ShouldBeSameAs(frame);
		harness.ResolutionCalls.ShouldBe(0);
		harness.DecryptCalls.ShouldBe(0);
		EncryptedData.IsFieldEncrypted(frame).ShouldBeTrue();
	}

	private static IOptions<EncryptionOptions> EncryptionOptions(EncryptionMode mode = EncryptionMode.EncryptAndDecrypt) =>
		Options.Create(new EncryptionOptions { Mode = mode, DefaultPurpose = "frame-test" });

	private sealed class Harness
	{
		private readonly IEncryptionProviderRegistry _registry = A.Fake<IEncryptionProviderRegistry>();
		private readonly IEncryptionProvider _provider = A.Fake<IEncryptionProvider>();

		public Harness()
		{
			A.CallTo(() => _registry.GetPrimary()).ReturnsLazily(() =>
			{
				ResolutionCalls++;
				return _provider;
			});
			A.CallTo(() => _registry.FindDecryptionProvider(A<EncryptedData>._)).ReturnsLazily(() =>
			{
				ResolutionCalls++;
				return _provider;
			});
			A.CallTo(() => _provider.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, A<CancellationToken>._))
				.ReturnsLazily((EncryptedData envelope, EncryptionContext _, CancellationToken _) =>
				{
					DecryptCalls++;
					return Task.FromResult(envelope.Ciphertext.ToArray());
				});
			A.CallTo(() => _provider.EncryptAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
				.ReturnsLazily((byte[] plaintext, EncryptionContext _, CancellationToken _) =>
				{
					EncryptCalls++;
					return Task.FromResult(new EncryptedData
					{
						Ciphertext = plaintext.ToArray(), KeyId = "frame-key", KeyVersion = 8,
						Algorithm = EncryptionAlgorithm.Aes256Gcm, Iv = new byte[12],
					});
				});
		}

		public int ResolutionCalls { get; private set; }
		public int EncryptCalls { get; private set; }
		public int DecryptCalls { get; private set; }

		public async Task<byte[]> ReadAsync(string route, byte[] frame)
		{
			switch (route)
			{
				case "Event":
					return await ReadEventAsync(frame);
				case "Projection":
					var inner = A.Fake<IProjectionStore<EnvelopeFrameProjection>>();
					A.CallTo(() => inner.GetByIdAsync("id", CancellationToken.None))
						.Returns(new EnvelopeFrameProjection { Payload = frame });
					var projection = await ProjectionStore(inner).GetByIdAsync("id", CancellationToken.None);
					return projection.ShouldNotBeNull().Payload;
				case "Snapshot":
					using (var services = SnapshotServices())
					{
						return await services.GetRequiredService<ISnapshotEncryptor>().DecryptAsync(frame, CancellationToken.None);
					}
				default:
					throw new ArgumentOutOfRangeException(nameof(route));
			}
		}

		public async Task<byte[]> ReadEventAsync(byte[] frame, EncryptionMode mode = EncryptionMode.EncryptAndDecrypt)
		{
			var inner = A.Fake<IEventStore>();
			A.CallTo(() => inner.LoadAsync("id", "aggregate", CancellationToken.None))
				.ReturnsLazily(() => new ValueTask<IReadOnlyList<StoredEvent>>(
					[new StoredEvent("event", "id", "aggregate", "plain", frame, null, 1, DateTimeOffset.UnixEpoch)]));
			var serializer = A.Fake<IEventSerializer>();
			A.CallTo(() => serializer.ResolveType("plain")).Returns(typeof(PlainEvent));
			var store = new EncryptingEventStoreDecorator(inner, _registry,
				new SubjectFieldCryptor(A.Fake<IFieldEncryptor>()), serializer, EncryptionOptions(mode), UntenantedContext.Instance);
			return (await store.LoadAsync("id", "aggregate", CancellationToken.None)).Single().EventData.ShouldNotBeNull();
		}

		public async Task<byte[]> WriteAsync(string route)
		{
			switch (route)
			{
				case "Projection":
					byte[]? persisted = null;
					var inner = A.Fake<IProjectionStore<EnvelopeFrameProjection>>();
					A.CallTo(() => inner.UpsertAsync("id", A<EnvelopeFrameProjection>._, CancellationToken.None))
						.Invokes((string _, EnvelopeFrameProjection projection, CancellationToken _) => persisted = projection.Payload.ToArray());
					await ProjectionStore(inner).UpsertAsync("id", new EnvelopeFrameProjection { Payload = Plaintext }, CancellationToken.None);
					return persisted.ShouldNotBeNull();
				case "Snapshot":
					using (var services = SnapshotServices())
					{
						return await services.GetRequiredService<ISnapshotEncryptor>().EncryptAsync(Plaintext, CancellationToken.None);
					}
				default:
					throw new ArgumentOutOfRangeException(nameof(route));
			}
		}

		private EncryptingProjectionStoreDecorator<EnvelopeFrameProjection> ProjectionStore(IProjectionStore<EnvelopeFrameProjection> inner) =>
			new(inner, _registry, EncryptionOptions(), UntenantedContext.Instance);

		private ServiceProvider SnapshotServices()
		{
			var services = new ServiceCollection();
			services.AddSingleton(_registry);
			services.AddSingleton(EncryptionOptions());
			services.AddEventSourcingCryptoShredding();
			return services.BuildServiceProvider();
		}
	}

	private sealed class PlainEvent;
}

public sealed class EnvelopeFrameProjection
{
	[EncryptedField]
	public byte[] Payload { get; set; } = [];
}
