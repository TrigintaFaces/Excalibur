// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;

using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Compliance.Encryption;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Encryption.Decorators;

using FakeItEasy;

using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Encryption;

/// <summary>
/// Locks on what the <see cref="EncryptingEventStoreDecorator"/> LOAD path does to the bytes it was handed,
/// and on which failures it is allowed to swallow.
/// </summary>
/// <remarks>
/// <para>
/// Two properties are pinned here, and each has both arms.
/// </para>
/// <para>
/// <b>Byte fidelity.</b> An event type carrying no personal data must come back byte-identical to what the
/// inner store returned (SAFETY): a deserialize-then-reserialize round trip produces bytes that are only
/// EQUIVALENT, and a consumer that hashes, signs or diffs the payload reads the difference as tampering. The
/// arm cannot be satisfied by disabling the decorator, because an event type that DOES carry personal data
/// must still be decrypted on load (LIVENESS).
/// </para>
/// <para>
/// <b>Which faults are swallowed.</b> An event whose type name is not registered was not written through the
/// field-encryption path and is returned unchanged (SAFETY). A genuine deserialization fault on a KNOWN type
/// must surface instead of being handed back as untouched data (LIVENESS) — without that arm a decorator that
/// returns everything unchanged, forever, passes the whole file.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
[Trait("Pattern", "Decorator")]
public sealed class EncryptingEventStoreDecoratorLoadPathShould
{
	private static readonly CancellationToken Ct = CancellationToken.None;

	[Theory]
	[InlineData(EncryptionMode.Disabled)]
	[InlineData(EncryptionMode.EncryptAndDecrypt)]
	[InlineData(EncryptionMode.EncryptNewDecryptAll)]
	[InlineData(EncryptionMode.DecryptOnlyReadOnly)]
	[InlineData(EncryptionMode.DecryptOnlyWritePlaintext)]
	public async Task PreserveBoundedPlaintextAndTombstonesInEveryMode(EncryptionMode mode)
	{
		var tenant = KeyedTenantPartition.FromContext(UntenantedContext.Instance);
		var plain = Event("PlainOrderPlaced", "{  \"Quantity\": 1 }"u8.ToArray()) with { TenantId = tenant.TenantId };
		var tombstone = plain with { Version = 2, EventType = ErasedEventMarker.EventType, EventData = "EXCRbroken"u8.ToArray(), Metadata = "EXCRbroken"u8.ToArray() };
		var inner = A.Fake<IEventStore>();
		var capability = A.Fake<IEventStoreStreamReader>();
		A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(capability);
		A.CallTo(() => capability.LoadPageAsync(tenant, "agg-1", "Order", 0, 2, Ct)).Returns(new[] { plain, tombstone });
		A.CallTo(() => capability.GetHeadAsync(tenant, "agg-1", "Order", Ct)).Returns(2L);
		var serializer = new TestEventSerializer();
		var decorator = new EncryptingEventStoreDecorator(inner, A.Fake<IEncryptionProviderRegistry>(),
			new SubjectFieldCryptor(new ReversibleFieldEncryptor()), serializer,
			Options.Create(new EncryptionOptions { Mode = mode }), UntenantedContext.Instance);
		var reader = decorator.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();
		var page = await reader.LoadPageAsync(tenant, "agg-1", "Order", 0, 2, Ct);
		page.Count.ShouldBe(2);
		page[0].ShouldBeSameAs(plain);
		page[1].ShouldBeSameAs(tombstone);
		serializer.DeserializeCalls.ShouldBe(0);
		(await reader.GetHeadAsync(tenant, "agg-1", "Order", Ct)).ShouldBe(2);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task HonorPreCancellationBeforeAnyStorageCall(bool head)
	{
		var inner = A.Fake<IEventStore>();
		var capability = A.Fake<IEventStoreStreamReader>();
		A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(capability);
		var reader = CreateDecorator(inner, new TestEventSerializer(), out _)
			.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();
		var tenant = KeyedTenantPartition.FromContext(UntenantedContext.Instance);
		using var cancellation = new CancellationTokenSource();
		await cancellation.CancelAsync();
		await Should.ThrowAsync<OperationCanceledException>(async () =>
		{
			if (head) { await reader.GetHeadAsync(tenant, "agg-1", "Order", cancellation.Token); }
			else { await reader.LoadPageAsync(tenant, "agg-1", "Order", -1, 1, cancellation.Token); }
		});
		Fake.GetCalls(capability).ShouldBeEmpty();
	}

	[Fact]
	public void DenyTheCapabilityWhenTheInnerStoreCannotBoundReads()
	{
		var inner = A.Fake<IEventStore>();
		A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(null);
		CreateDecorator(inner, new TestEventSerializer(), out _).GetService(typeof(IEventStoreStreamReader)).ShouldBeNull();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AuthorizeEachBoundedOperationBeforeStorage(bool head)
	{
		var inner = A.Fake<IEventStore>();
		var capability = A.Fake<IEventStoreStreamReader>();
		A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(capability);
		var decorator = CreateDecorator(inner, new TestEventSerializer(), out _);
		var reader = decorator.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();
		var other = KeyedTenantPartition.Scoped("other");
		await Should.ThrowAsync<InvalidOperationException>(async () =>
		{
			if (head) { await reader.GetHeadAsync(other, "agg-1", "Order", Ct); }
			else { await reader.LoadPageAsync(other, "agg-1", "Order", 0, 1, Ct); }
		});
		Fake.GetCalls(capability).ShouldBeEmpty();
	}

	[Fact]
	public async Task PinLegacyDecryptionContextBeforeStorageAndProviderCallbacks()
	{
		var context = A.Fake<ITenantContext>();
		var currentTenant = "tenant-a";
		A.CallTo(() => context.TenantId).ReturnsLazily(() => currentTenant);
		var tenant = KeyedTenantPartition.Scoped(currentTenant);
		var configuration = new EncryptionOptions { Mode = EncryptionMode.EncryptAndDecrypt, DefaultPurpose = "original" };
		var envelope = new EncryptedData { Ciphertext = [1], KeyId = "key", KeyVersion = 1, Algorithm = EncryptionAlgorithm.Aes256Gcm, Iv = [1] };
		byte[] encrypted = [0x45, 0x58, 0x43, 0x52, .. JsonSerializer.SerializeToUtf8Bytes(envelope)];
		var stored = Event("PlainOrderPlaced", encrypted) with { TenantId = tenant.TenantId, Metadata = encrypted };
		var inner = A.Fake<IEventStore>();
		var capability = A.Fake<IEventStoreStreamReader>();
		A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(capability);
		A.CallTo(() => capability.LoadPageAsync(tenant, "agg-1", "Order", 0, 1, Ct)).ReturnsLazily(() =>
		{
			currentTenant = "tenant-b";
			configuration.Mode = EncryptionMode.Disabled;
			configuration.DefaultPurpose = "changed";
			return new ValueTask<IReadOnlyList<StoredEvent>>(new[] { stored });
		});
		var registry = A.Fake<IEncryptionProviderRegistry>();
		var provider = A.Fake<IEncryptionProvider>();
		A.CallTo(() => registry.FindDecryptionProvider(A<EncryptedData>._)).Returns(provider);
		var contexts = new List<(string? Tenant, string? Purpose)>();
		A.CallTo(() => provider.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, Ct))
			.ReturnsLazily((EncryptedData _, EncryptionContext captured, CancellationToken _) =>
			{
				contexts.Add((captured.TenantId, captured.Purpose));
				return Task.FromResult("{}"u8.ToArray());
			});
		var decorator = new EncryptingEventStoreDecorator(inner, registry,
			new SubjectFieldCryptor(new ReversibleFieldEncryptor()), new TestEventSerializer(), Options.Create(configuration), context);
		var reader = decorator.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();

		var page = await reader.LoadPageAsync(tenant, "agg-1", "Order", 0, 1, Ct);

		page.ShouldHaveSingleItem().EventData.ShouldBe("{}"u8.ToArray());
		page[0].Metadata.ShouldBe("{}"u8.ToArray());
		contexts.Count.ShouldBe(2);
		contexts.ShouldAllBe(value => value.Tenant == "tenant-a" && value.Purpose == "original");
	}

	[Fact]
	public async Task DecryptBoundedPagesWithoutUsingTheUnboundedLoadPath()
	{
		var fieldEncryptor = new ReversibleFieldEncryptor();
		var cryptor = new SubjectFieldCryptor(fieldEncryptor);
		var atRest = new PersonalOrderPlaced { SubjectId = "subject-1", CustomerName = "Ada" };
		await cryptor.EncryptFieldsAsync(atRest, aggregateType: null, Ct);
		var serializer = new TestEventSerializer();
		var tenant = KeyedTenantPartition.FromContext(UntenantedContext.Instance);
		var stored = Event("PersonalOrderPlaced", serializer.SerializeEvent(atRest)) with { TenantId = tenant.TenantId };
		var inner = A.Fake<IEventStore>();
		var capability = A.Fake<IEventStoreStreamReader>();
		A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(capability);
		StoredEvent[] storedPage = [stored, stored with { Version = 2 }];
		fieldEncryptor.OnDecrypt = () => storedPage[1] = storedPage[1] with { TenantId = "unauthorized-replacement" };
		A.CallTo(() => capability.LoadPageAsync(tenant, "agg-1", "Order", 0, 2, Ct)).Returns(storedPage);
		var decorator = CreateDecorator(inner, serializer, out _, cryptor);
		var reader = decorator.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();

		var page = await reader.LoadPageAsync(tenant, "agg-1", "Order", 0, 2, Ct);

		page.Count.ShouldBe(2);
		var plaintext = (PersonalOrderPlaced)serializer.DeserializeEvent(page[0].EventData!, typeof(PersonalOrderPlaced));
		plaintext.CustomerName.ShouldBe("Ada");
		fieldEncryptor.LastExpectedTenantId.ShouldBe(tenant.TenantId);
		page[0].Version.ShouldBe(stored.Version);
		page[0].TenantId.ShouldBe(stored.TenantId);
		page[1].TenantId.ShouldBe(stored.TenantId);
		storedPage[1].TenantId.ShouldBe("unauthorized-replacement");
		A.CallTo(() => inner.LoadAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Theory]
	[InlineData("tenant")]
	[InlineData("id")]
	[InlineData("type")]
	[InlineData("gap")]
	[InlineData("bound")]
	public async Task RejectTheWholeMalformedPageBeforeDecryptingAnyRow(string fault)
	{
		var serializer = new TestEventSerializer();
		var tenant = KeyedTenantPartition.FromContext(UntenantedContext.Instance);
		var first = Event("PersonalOrderPlaced", "invalid json"u8.ToArray()) with { TenantId = tenant.TenantId };
		var second = first with { Version = 2 };
		second = fault switch
		{
			"tenant" => second with { TenantId = "another-tenant" },
			"id" => second with { AggregateId = "another-id" },
			"type" => second with { AggregateType = "order" },
			"gap" => second with { Version = 3 },
			_ => second,
		};
		var bound = fault == "bound" ? 1 : 2;
		var inner = A.Fake<IEventStore>();
		var capability = A.Fake<IEventStoreStreamReader>();
		A.CallTo(() => inner.GetService(typeof(IEventStoreStreamReader))).Returns(capability);
		A.CallTo(() => capability.LoadPageAsync(tenant, "agg-1", "Order", 0, bound, Ct)).Returns(new[] { first, second });
		var decorator = CreateDecorator(inner, serializer, out _);
		var reader = decorator.GetService(typeof(IEventStoreStreamReader)).ShouldBeAssignableTo<IEventStoreStreamReader>();

		await Should.ThrowAsync<InvalidOperationException>(async () => await reader.LoadPageAsync(tenant, "agg-1", "Order", 0, bound, Ct));
		serializer.DeserializeCalls.ShouldBe(0);
	}

	[Fact]
	public async Task ReturnAZeroPersonalDataEventByteIdentically()
	{
		// Deliberately non-canonical JSON: extra spacing and a property order no serializer would re-emit.
		// A round trip through the model normalizes all of it, which is exactly the drift under test.
		var stored = Encoding.UTF8.GetBytes("""{  "Quantity" : 7,   "Sku":"ABC-1" }""");
		var serializer = new TestEventSerializer();
		var decorator = CreateDecorator(StoreReturning(Event("PlainOrderPlaced", stored)), serializer, out _);

		var loaded = await decorator.LoadAsync("agg-1", "Order", Ct);

		loaded.ShouldHaveSingleItem().EventData.ShouldBe(stored,
			"an event type with no [PersonalData] members has nothing to decrypt, so the decorator must hand "
			+ "back the stored bytes rather than a re-serialization of them");
		serializer.DeserializeCalls.ShouldBe(0,
			"the per-type decision is taken from the resolved type, so a zero-personal-data event is never "
			+ "materialized at all");
	}

	[Fact]
	public async Task DecideOncePerTypeRatherThanOncePerEvent()
	{
		var serializer = new TestEventSerializer();
		var events = Enumerable.Range(0, 25)
			.Select(i => Event("PlainOrderPlaced", Encoding.UTF8.GetBytes($$"""{"Quantity":{{i}}}""")))
			.ToList();
		var decorator = CreateDecorator(StoreReturning([.. events]), serializer, out _);

		var loaded = await decorator.LoadAsync("agg-1", "Order", Ct);

		loaded.Count.ShouldBe(25);
		for (var i = 0; i < 25; i++)
		{
			loaded[i].EventData.ShouldBe(events[i].EventData);
		}

		// The plan behind the decision is cached per type, so twenty-five events cost one resolution's worth
		// of reflection and no materialization at all.
		serializer.DeserializeCalls.ShouldBe(0);
		serializer.SerializeCalls.ShouldBe(0);
	}

	[Fact]
	public async Task StillDecryptAnEventThatCarriesPersonalData()
	{
		// LIVENESS for the byte-fidelity arm: a decorator short-circuited to a pure passthrough would satisfy
		// every assertion above and disable field encryption entirely.
		var fieldEncryptor = new ReversibleFieldEncryptor();
		var cryptor = new SubjectFieldCryptor(fieldEncryptor);

		var atRest = new PersonalOrderPlaced { SubjectId = "subject-1", CustomerName = "Ada Lovelace" };
		await cryptor.EncryptFieldsAsync(atRest, aggregateType: null, Ct);
		atRest.CustomerName.ShouldNotBe("Ada Lovelace", "the fixture must actually put ciphertext at rest");

		var serializer = new TestEventSerializer();
		var storedBytes = serializer.SerializeEvent(atRest);
		var decorator = CreateDecorator(
			StoreReturning(Event("PersonalOrderPlaced", storedBytes) with { TenantId = "tenant-from-store" }),
			serializer, out _, cryptor);

		var loaded = await decorator.LoadAsync("agg-1", "Order", Ct);

		var plaintext = (PersonalOrderPlaced)serializer.DeserializeEvent(
			loaded.ShouldHaveSingleItem().EventData!, typeof(PersonalOrderPlaced));
		plaintext.CustomerName.ShouldBe("Ada Lovelace",
			"a type declaring [PersonalData] must still be materialized and decrypted on load");
		fieldEncryptor.LastExpectedTenantId.ShouldBe("tenant-from-store",
			"ambientless replay must forward the store's owner, never derive authority from the ciphertext");
	}

	[Fact]
	public async Task ReturnAnEventWhoseTypeIsNotRegisteredUnchanged()
	{
		var stored = Encoding.UTF8.GetBytes("""{"anything":1}""");
		var serializer = new TestEventSerializer();
		var decorator = CreateDecorator(StoreReturning(Event("Some.Retired.Event", stored)), serializer, out _);

		var loaded = await decorator.LoadAsync("agg-1", "Order", Ct);

		loaded.ShouldHaveSingleItem().EventData.ShouldBe(stored,
			"an event whose type name is no longer registered was not written through this decorator's "
			+ "field-encryption path, so there is nothing here to decrypt and the load must not fail");
	}

	[Fact]
	public async Task SurfaceADeserializationFaultOnAKnownType()
	{
		// The fault that must NOT be swallowed. Before this lock the broad catch turned a corrupt payload
		// into "returned unchanged", which is indistinguishable from an unregistered type and hands the
		// caller undecrypted bytes with no diagnostic anywhere.
		var serializer = new TestEventSerializer();
		var decorator = CreateDecorator(
			StoreReturning(Event("PersonalOrderPlaced", Encoding.UTF8.GetBytes("not json at all"))),
			serializer,
			out _);

		_ = await Should.ThrowAsync<JsonException>(async () => await decorator.LoadAsync("agg-1", "Order", Ct));
	}

	private static EncryptingEventStoreDecorator CreateDecorator(
		IEventStore inner,
		IEventSerializer serializer,
		out IEncryptionProviderRegistry registry,
		SubjectFieldCryptor? cryptor = null)
	{
		registry = A.Fake<IEncryptionProviderRegistry>();
		var options = Options.Create(new EncryptionOptions
		{
			Mode = EncryptionMode.EncryptAndDecrypt,
			DefaultPurpose = "test",
		});

		return new EncryptingEventStoreDecorator(
			inner, registry, cryptor ?? new SubjectFieldCryptor(new ReversibleFieldEncryptor()), serializer, options, global::Excalibur.Dispatch.UntenantedContext.Instance);
	}

	private static IEventStore StoreReturning(params StoredEvent[] events)
	{
		var store = A.Fake<IEventStore>();
		A.CallTo(() => store.LoadAsync("agg-1", "Order", Ct)).Returns(events);
		return store;
	}

	private static StoredEvent Event(string eventType, byte[] data) =>
		new("evt-1", "agg-1", "Order", eventType, data, null, 1, DateTimeOffset.UtcNow);

	/// <summary>
	/// A real serializer over the two fixture events. Implements <see cref="IEventSerializer"/> directly so
	/// the locks bind the interface's contract — in particular that <c>ResolveType</c> THROWS on an
	/// unregistered name rather than returning null — instead of a fake's defaults.
	/// </summary>
	private sealed class TestEventSerializer : IEventSerializer
	{
		public int DeserializeCalls { get; private set; }

		public int SerializeCalls { get; private set; }

		public byte[] SerializeEvent(IDomainEvent domainEvent)
		{
			SerializeCalls++;
			return JsonSerializer.SerializeToUtf8Bytes(domainEvent, domainEvent.GetType());
		}

		public IDomainEvent DeserializeEvent(byte[] data, Type eventType)
		{
			DeserializeCalls++;
			return (IDomainEvent)JsonSerializer.Deserialize(data, eventType)!;
		}

		public string GetTypeName(Type type) => type.Name;

		public Type ResolveType(string typeName) => typeName switch
		{
			"PlainOrderPlaced" => typeof(PlainOrderPlaced),
			"PersonalOrderPlaced" => typeof(PersonalOrderPlaced),
			_ => throw new UnknownEventTypeException($"Cannot resolve event type '{typeName}'."),
		};
	}

	/// <summary>A field encryptor whose ciphertext is recoverable, so a round trip is observable in a unit test.</summary>
	private sealed class ReversibleFieldEncryptor : IFieldEncryptor
	{
		public Action? OnDecrypt { get; set; }
		public string? LastExpectedTenantId { get; private set; }

		public ValueTask<EncryptedData> EncryptAsync(string subjectId, RetentionScope retentionScope, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken) =>
			ValueTask.FromResult(new EncryptedData
			{
				Ciphertext = [.. plaintext.ToArray().Select(static b => (byte)(b ^ 0x5A))],
				KeyId = subjectId,
				KeyVersion = 1,
				Algorithm = EncryptionAlgorithm.Aes256Gcm,
				Iv = [1, 2, 3, 4],
			});

		public ValueTask<byte[]?> DecryptAsync(EncryptedData envelope, string expectedTenantId, CancellationToken cancellationToken)
		{
			OnDecrypt?.Invoke();
			LastExpectedTenantId = expectedTenantId;
			return ValueTask.FromResult<byte[]?>([.. envelope.Ciphertext.Select(static b => (byte)(b ^ 0x5A))]);
		}
	}

	[MessageName("Test.EncryptingDecoratorLoadPath.PlainOrderPlaced")]
	private sealed class PlainOrderPlaced : IDomainEvent
	{
		public string Sku { get; set; } = string.Empty;

		public int Quantity { get; set; }

		public string EventId { get; set; } = "evt-1";

		public DateTimeOffset OccurredAt { get; set; }

		[System.Text.Json.Serialization.JsonIgnore]
		public IDictionary<string, object>? Metadata { get; set; }
	}

	[MessageName("Test.EncryptingDecoratorLoadPath.PersonalOrderPlaced")]
	private sealed class PersonalOrderPlaced : IDomainEvent
	{
		[DataSubjectId]
		public string SubjectId { get; set; } = string.Empty;

		[PersonalData]
		public string? CustomerName { get; set; }

		public string EventId { get; set; } = "evt-1";

		public DateTimeOffset OccurredAt { get; set; }

		[System.Text.Json.Serialization.JsonIgnore]
		public IDictionary<string, object>? Metadata { get; set; }
	}
}
