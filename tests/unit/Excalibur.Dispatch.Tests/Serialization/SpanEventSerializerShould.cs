// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.TypeResolution;

using FakeItEasy;

namespace Excalibur.Dispatch.Tests.Serialization;

/// <summary>
/// Unit tests for <see cref="SpanEventSerializer"/> validating zero-allocation serialization,
/// Span-based operations, backward compatibility with byte[] APIs, type resolution, and error handling.
/// </summary>
/// <remarks>
/// Sprint 415 - Task T415.1: SpanEventSerializer tests (0% to 80%).
/// Tests critical infrastructure for event sourcing serialization.
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Serialization)]
[Collection(Excalibur.Dispatch.Tests.TypeResolution.TypeResolverRegistryCollection.Name)]
public sealed class SpanEventSerializerShould
{
	private readonly ISerializer _serializer;
	private readonly ISerializerRegistry _registry;

	public SpanEventSerializerShould()
	{
		_serializer = A.Fake<ISerializer>();
		_registry = A.Fake<ISerializerRegistry>();

		// Default setup for serializer
		_ = A.CallTo(() => _serializer.Name).Returns("FakeSerializer");
		_ = A.CallTo(() => _serializer.Version).Returns("1.0.0");
	}

	#region Constructor Tests - ISerializer

	[Fact]
	public void ThrowArgumentNullException_WhenPluggableSerializerIsNull()
	{
		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new SpanEventSerializer((ISerializer)null!));
	}

	[Fact]
	public void CreateInstance_WithValidPluggableSerializer()
	{
		// Act
		var serializer = new SpanEventSerializer(_serializer);

		// Assert
		_ = serializer.ShouldNotBeNull();
	}

	#endregion

	#region Constructor Tests - ISerializerRegistry

	[Fact]
	public void ThrowArgumentNullException_WhenRegistryIsNull()
	{
		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new SpanEventSerializer((ISerializerRegistry)null!));
	}

	[Fact]
	public void UseMemoryPackFromRegistry_WhenAvailableByName()
	{
		// Arrange
		var memoryPackSerializer = A.Fake<ISerializer>();
		_ = A.CallTo(() => memoryPackSerializer.Name).Returns("MemoryPack");
		_ = A.CallTo(() => _registry.GetAll()).Returns(
			[(SerializerIds.MemoryPack, "MemoryPack", memoryPackSerializer)]);

		// Act
		var serializer = new SpanEventSerializer(_registry);

		// Assert
		_ = serializer.ShouldNotBeNull();
	}

	[Fact]
	public void UseMemoryPackFromRegistry_WhenAvailableById()
	{
		// Arrange
		var memoryPackSerializer = A.Fake<ISerializer>();
		_ = A.CallTo(() => _registry.GetAll())
			.Returns(Array.Empty<(byte, string, ISerializer)>());
		_ = A.CallTo(() => _registry.GetById(SerializerIds.MemoryPack)).Returns(memoryPackSerializer);

		// Act
		var serializer = new SpanEventSerializer(_registry);

		// Assert
		_ = serializer.ShouldNotBeNull();
	}

	[Fact]
	public void FallBackToCurrentSerializer_WhenMemoryPackNotAvailable()
	{
		// Arrange
		var currentSerializer = A.Fake<ISerializer>();
		_ = A.CallTo(() => _registry.GetAll())
			.Returns(Array.Empty<(byte, string, ISerializer)>());
		_ = A.CallTo(() => _registry.GetById(SerializerIds.MemoryPack)).Returns(null);
		_ = A.CallTo(() => _registry.GetCurrent()).Returns((SerializerIds.SystemTextJson, currentSerializer));

		// Act
		var serializer = new SpanEventSerializer(_registry);

		// Assert
		_ = serializer.ShouldNotBeNull();
	}

	[Fact]
	public void ThrowInvalidOperationException_WhenNoSerializerAvailable()
	{
		// Arrange
		_ = A.CallTo(() => _registry.GetAll())
			.Returns(Array.Empty<(byte, string, ISerializer)>());
		_ = A.CallTo(() => _registry.GetById(SerializerIds.MemoryPack)).Returns(null);
		_ = A.CallTo(() => _registry.GetCurrent()).Returns((SerializerIds.Unknown, (ISerializer)null!));

		// Act & Assert
		var ex = Should.Throw<InvalidOperationException>(() =>
			new SpanEventSerializer(_registry));
		ex.Message.ShouldContain("No serializer available");
	}

	[Fact]
	public void PreferCurrentSerializer_OverMemoryPack_WhenBothAvailable()
	{
		// Arrange - both current and MemoryPack are available
		var currentSerializer = A.Fake<ISerializer>();
		_ = A.CallTo(() => currentSerializer.Name).Returns("SystemTextJson");

		var memoryPackSerializer = A.Fake<ISerializer>();
		_ = A.CallTo(() => memoryPackSerializer.Name).Returns("MemoryPack");

		// GetCurrent returns the JSON serializer; GetAll/GetById also have MemoryPack
		_ = A.CallTo(() => _registry.GetCurrent()).Returns((SerializerIds.SystemTextJson, currentSerializer));
		_ = A.CallTo(() => _registry.GetAll()).Returns(
			[(SerializerIds.MemoryPack, "MemoryPack", memoryPackSerializer)]);
		_ = A.CallTo(() => _registry.GetById(SerializerIds.MemoryPack)).Returns(memoryPackSerializer);

		// Act
		var serializer = new SpanEventSerializer(_registry);

		// Assert - serializer uses the current serializer (JSON), not MemoryPack
		var testEvent = A.Fake<IDomainEvent>();
		_ = A.CallTo(() => currentSerializer.SerializeObject(A<object>._, A<Type>._))
			.Returns(new byte[] { 1, 2, 3 });
		serializer.SerializeEvent(testEvent);

		A.CallTo(() => currentSerializer.SerializeObject(testEvent, A<Type>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => memoryPackSerializer.SerializeObject(A<object>._, A<Type>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public void FallBackToMemoryPack_WhenCurrentSerializerIsNull()
	{
		// Arrange - current serializer is null, MemoryPack available via GetAll (for GetByName)
		var memoryPackSerializer = A.Fake<ISerializer>();
		_ = A.CallTo(() => memoryPackSerializer.Name).Returns("MemoryPack");

		_ = A.CallTo(() => _registry.GetCurrent()).Returns((SerializerIds.Unknown, (ISerializer)null!));
		_ = A.CallTo(() => _registry.GetAll()).Returns(
			[(SerializerIds.MemoryPack, "MemoryPack", memoryPackSerializer)]);

		// Act
		var serializer = new SpanEventSerializer(_registry);

		// Assert - serializer uses MemoryPack as fallback
		var testEvent = A.Fake<IDomainEvent>();
		_ = A.CallTo(() => memoryPackSerializer.SerializeObject(A<object>._, A<Type>._))
			.Returns(new byte[] { 4, 5, 6 });
		serializer.SerializeEvent(testEvent);

		A.CallTo(() => memoryPackSerializer.SerializeObject(testEvent, A<Type>._))
			.MustHaveHappenedOnceExactly();
	}

	#endregion


	#region DeserializeEvent Span Tests

	[Fact]
	public void ThrowArgumentNullException_WhenDeserializeEventCalledWithNullType()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		var ex = Should.Throw<ArgumentNullException>(() =>
		{
			var data = new byte[] { 1, 2, 3 };
			_ = serializer.DeserializeEvent(data.AsSpan(), null!);
		});
		_ = ex.ParamName.ShouldNotBeNull();
	}

	[Fact]
	public void DeserializeEvent_FromSpan_ReturnsEvent()
	{
		// Arrange - Use real serializer for Span-based deserialization
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);

		var testEvent = new TestDomainEvent("agg-123", 1);
		var serializedData = realSerializer.SerializeObject(testEvent, typeof(TestDomainEvent));

		// Act
		var result = serializer.DeserializeEvent(serializedData.AsSpan(), typeof(TestDomainEvent));

		// Assert
		_ = result.ShouldBeOfType<TestDomainEvent>();
		var resultEvent = (TestDomainEvent)result;
		resultEvent.AggregateId.ShouldBe("agg-123");
	}

	[Fact]
	public void ThrowSerializationException_WhenDeserializedObjectIsNotIDomainEvent()
	{
		// Arrange - Use real serializer
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);

		// Serialize a non-event object
		var notAnEvent = new TestSnapshot("state", 42);
		var serializedData = realSerializer.SerializeObject(notAnEvent, typeof(TestSnapshot));

		// Act & Assert - Try to deserialize as TestDomainEvent but it's actually TestSnapshot
		// This will fail with SerializationException because TestSnapshot is not IDomainEvent
		var ex = Should.Throw<SerializationException>(() =>
		{
			_ = serializer.DeserializeEvent(serializedData.AsSpan(), typeof(TestSnapshot));
		});
		ex.Message.ShouldContain("not an IDomainEvent");
	}

	#endregion


	#region SerializeSnapshot Span Tests

	[Fact]
	public void ThrowArgumentNullException_WhenSerializeSnapshotCalledWithNullSnapshot()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		var ex = Should.Throw<ArgumentNullException>(() =>
		{
			var buffer = new byte[256];
			_ = serializer.SerializeSnapshot(null!, buffer.AsSpan());
		});
		_ = ex.ParamName.ShouldNotBeNull();
	}

	[Fact]
	public void SerializeSnapshot_WithSpan_ReturnsWrittenByteCount()
	{
		// Arrange
		var snapshot = new TestSnapshot("state-data", 42);
		var expectedBytes = new byte[] { 10, 20, 30, 40, 50 };

		_ = A.CallTo(() => _serializer.SerializeObject(snapshot, A<Type>._))
			.Returns(expectedBytes);

		var serializer = new SpanEventSerializer(_serializer);
		var buffer = new byte[256];

		// Act
		var bytesWritten = serializer.SerializeSnapshot(snapshot, buffer.AsSpan());

		// Assert
		bytesWritten.ShouldBe(expectedBytes.Length);
	}

	[Fact]
	public void ThrowArgumentException_WhenSnapshotBufferTooSmall()
	{
		// Arrange
		var snapshot = new TestSnapshot("state-data", 42);
		var largeData = new byte[200];

		_ = A.CallTo(() => _serializer.SerializeObject(snapshot, A<Type>._))
			.Returns(largeData);

		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		var ex = Should.Throw<ArgumentException>(() =>
		{
			var smallBuffer = new byte[50];
			_ = serializer.SerializeSnapshot(snapshot, smallBuffer.AsSpan());
		});
		ex.Message.ShouldContain("Buffer too small");
		ex.Message.ShouldContain("GetSnapshotSize()");
	}

	#endregion

	#region DeserializeSnapshot Span Tests

	[Fact]
	public void ThrowArgumentNullException_WhenDeserializeSnapshotCalledWithNullType()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		var ex = Should.Throw<ArgumentNullException>(() =>
		{
			var data = new byte[] { 1, 2, 3 };
			_ = serializer.DeserializeSnapshot(data.AsSpan(), null!);
		});
		_ = ex.ParamName.ShouldNotBeNull();
	}

	[Fact]
	public void DeserializeSnapshot_FromSpan_ReturnsSnapshot()
	{
		// Arrange - Use real serializer
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);

		var expectedSnapshot = new TestSnapshot("state-data", 42);
		var serializedData = realSerializer.SerializeObject(expectedSnapshot, typeof(TestSnapshot));

		// Act
		var result = serializer.DeserializeSnapshot(serializedData.AsSpan(), typeof(TestSnapshot));

		// Assert
		var resultSnapshot = result.ShouldBeOfType<TestSnapshot>();
		resultSnapshot.State.ShouldBe("state-data");
		resultSnapshot.Counter.ShouldBe(42);
	}

	#endregion

	#region GetSnapshotSize Tests

	[Fact]
	public void ThrowArgumentNullException_WhenGetSnapshotSizeCalledWithNullSnapshot()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			serializer.GetSnapshotSize(null!));
	}

	[Fact]
	public void GetSnapshotSize_ReturnsSerializedSizePlusMargin()
	{
		// Arrange
		var snapshot = new TestSnapshot("state-data", 42);
		var serializedBytes = new byte[80];

		_ = A.CallTo(() => _serializer.SerializeObject(snapshot, A<Type>._))
			.Returns(serializedBytes);

		var serializer = new SpanEventSerializer(_serializer);

		// Act
		var size = serializer.GetSnapshotSize(snapshot);

		// Assert - Should be serialized size (80) + SizeMargin (64)
		size.ShouldBe(144);
	}

	#endregion

	#region byte[] Backward Compatibility - SerializeEvent

	[Fact]
	public void ThrowArgumentNullException_WhenByteArraySerializeEventCalledWithNullEvent()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			serializer.SerializeEvent((IDomainEvent)null!));
	}

	[Fact]
	public void SerializeEvent_ByteArray_ReturnsSerializedBytes()
	{
		// Arrange
		var testEvent = new TestDomainEvent("agg-123", 1);
		var expectedBytes = new byte[] { 1, 2, 3, 4, 5 };

		_ = A.CallTo(() => _serializer.SerializeObject(testEvent, A<Type>._))
			.Returns(expectedBytes);

		var serializer = new SpanEventSerializer(_serializer);

		// Act
		var result = serializer.SerializeEvent(testEvent);

		// Assert
		result.ShouldBe(expectedBytes);
	}

	#endregion

	#region byte[] Backward Compatibility - DeserializeEvent

	[Fact]
	public void ThrowArgumentNullException_WhenByteArrayDeserializeEventCalledWithNullData()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			serializer.DeserializeEvent((byte[])null!, typeof(TestDomainEvent)));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenByteArrayDeserializeEventCalledWithNullType()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			serializer.DeserializeEvent(new byte[] { 1, 2, 3 }, null!));
	}

	[Fact]
	public void DeserializeEvent_ByteArray_ReturnsEvent()
	{
		// Arrange - Use real serializer to avoid FakeItEasy byte[] issues
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);

		var testEvent = new TestDomainEvent("agg-123", 1);
		var data = realSerializer.SerializeObject(testEvent, typeof(TestDomainEvent));

		// Act
		var result = serializer.DeserializeEvent(data, typeof(TestDomainEvent));

		// Assert
		var resultEvent = result.ShouldBeOfType<TestDomainEvent>();
		resultEvent.AggregateId.ShouldBe("agg-123");
		resultEvent.Version.ShouldBe(1);
	}

	[Fact]
	public void ThrowSerializationException_WhenByteArrayDeserializedObjectIsNotIDomainEvent()
	{
		// Arrange - Use real serializer
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);

		// Serialize a non-event object
		var notAnEvent = new TestSnapshot("state", 42);
		var data = realSerializer.SerializeObject(notAnEvent, typeof(TestSnapshot));

		// Act & Assert - Try to deserialize as TestSnapshot (which is not IDomainEvent)
		var ex = Should.Throw<SerializationException>(() =>
			serializer.DeserializeEvent(data, typeof(TestSnapshot)));
		ex.Message.ShouldContain("not an IDomainEvent");
	}

	#endregion

	#region Type Resolution Tests

	[Fact]
	public void ThrowArgumentNullException_WhenGetTypeNameCalledWithNullType()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			serializer.GetTypeName(null!));
	}

	[Fact]
	public void GetTypeName_ReturnsTheDeclaredName()
	{
		// This used to return the assembly-qualified name, so a namespace move or an assembly
		// version bump rewrote the identity of everything already stored.
		var serializer = new SpanEventSerializer(_serializer);
		var type = typeof(TestDomainEvent);

		var result = serializer.GetTypeName(type);

		result.ShouldBe("Test.SpanEventSerializer.TestDomainEvent");
		result.ShouldNotBe(type.AssemblyQualifiedName);
		result.ShouldNotContain("Version=", Case.Insensitive);
	}

	[Fact]
	public void GetTypeName_AgreesWithEveryOtherImplementationOfTheContract()
	{
		// One contract, one answer. Two implementations returning different identities for the
		// same type is invisible until a consumer swaps serializers and cannot read their data.
		var span = new SpanEventSerializer(_serializer);
		var json = new JsonEventSerializer(allowAssemblyScan: false);

		span.GetTypeName(typeof(TestDomainEvent))
			.ShouldBe(json.GetTypeName(typeof(TestDomainEvent)));
	}

	[Fact]
	public void RegisterTheDeclaredNameSoAWrittenNameCanBeReadBack()
	{
		// The liveness arm for the change above. The serializers now write the declared name, so a
		// type not claimed under it would be unreadable -- asserting the new write name alone would
		// not show that. Asserted against the registry rather than through the resolver, because the
		// resolver lives in global static state another test class clears.
		MessageTypeRegistry.RegisterType<TestDomainEvent>();

		MessageTypeRegistry.TryGetType("Test.SpanEventSerializer.TestDomainEvent", out var byDeclaredName)
			.ShouldBeTrue("the name the serializer writes must be a name the registry knows");
		byDeclaredName.ShouldBe(typeof(TestDomainEvent));

		// And the CLR-derived forms still resolve, so data written before a type declared a name
		// is not orphaned by the change.
		MessageTypeRegistry.TryGetType(typeof(TestDomainEvent).AssemblyQualifiedName!, out var byAqn)
			.ShouldBeTrue();
		byAqn.ShouldBe(typeof(TestDomainEvent));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenResolveTypeCalledWithNullTypeName()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			serializer.ResolveType(null!));
	}

	// wpynky / SA 15828 + Backend 15829 steer: the positive registry-resolve case is intentionally
	// NOT unit-tested here — SpanEventSerializer resolves via the process-global static
	// TypeResolverRegistry, and registering into it (even with Clear-in-finally) risks cross-class
	// parallel-test pollution (the determinism rule: no process-global mutable state in tests). The
	// registered-name resolve path is exercised at the integration level; the unit lock here is the
	// secure-default rejection (below), which is what wpynky hardens.

	[Fact]
	public void ResolveType_RejectsScannableUnregisteredType_SecureByDefault()
	{
		// A real, loaded, scannable type (typeof(string)) that is NOT registered MUST be rejected --
		// SpanEventSerializer never falls back to an assembly scan. Non-vacuous: if a scan/Type.GetType
		// fallback were reintroduced this name would resolve -> RED.
		//
		// The resolver registration is what makes this the rejection path rather than the empty-registry
		// path: with no resolver at all every name is refused, so the arm would pass without proving the
		// allow-list refused anything.
		var serializer = new SpanEventSerializer(_serializer);

		WithBuiltInResolver(() => Should.Throw<UnknownEventTypeException>(
			() => serializer.ResolveType(typeof(string).AssemblyQualifiedName!)));
	}

	[Fact]
	public void ThrowUnknownEventTypeException_WhenResolveTypeCannotResolve()
	{
		// Arrange
		var serializer = new SpanEventSerializer(_serializer);

		// Act & Assert
		WithBuiltInResolver(() =>
		{
			var ex = Should.Throw<UnknownEventTypeException>(() =>
				serializer.ResolveType("NonExistent.Type.Name, FakeAssembly"));
			ex.Message.ShouldContain("not registered");
		});
	}

	[Fact]
	public void ResolveType_NamesTheMissingRegistration_WhenNoResolverIsRegistered()
	{
		// A consumer who constructs this serializer without configuring the framework gets one that names
		// types correctly on write and refuses every name on read. Reporting that as an unknown event type
		// points at the type, which is fine -- the missing registration is the fault.
		var serializer = new SpanEventSerializer(_serializer);

		TypeResolverRegistry.Clear();
		try
		{
			var ex = Should.Throw<UnknownEventTypeException>(() =>
				serializer.ResolveType("Test.SpanEventSerializer.TestDomainEvent"));

			ex.Message.ShouldContain(
				"no type resolver has been registered",
				Case.Insensitive,
				"the failure must name the empty registry, not the event type, as the cause");
			ex.Message.ShouldContain(
				"AddDispatch",
				Case.Insensitive,
				"naming the cause is only actionable if it also names what registers a resolver");
		}
		finally
		{
			TypeResolverRegistry.Clear();
		}
	}

	[Fact]
	public void ResolveType_BlamesTheTypeNotTheRegistry_WhenAResolverIsRegistered()
	{
		// The liveness half of the arm above: the empty-registry message must NOT be what a genuinely
		// unregistered type reports, or the discriminator is inert and both faults read the same again.
		var serializer = new SpanEventSerializer(_serializer);

		WithBuiltInResolver(() =>
		{
			var ex = Should.Throw<UnknownEventTypeException>(() =>
				serializer.ResolveType("Test.SpanEventSerializer.NeverRegistered"));

			ex.Message.ShouldNotContain("no type resolver has been registered", Case.Insensitive);
			ex.Message.ShouldContain("Test.SpanEventSerializer.NeverRegistered");
		});
	}

	/// <summary>
	/// Runs <paramref name="assert"/> against a registry holding the built-in resolver, then empties it.
	/// </summary>
	/// <remarks>
	/// The registry is process-wide static state, so an arm that leaves a registration behind changes what
	/// its neighbours measure. Classes that mutate it share a test collection to keep them serialised; this
	/// restores the empty state the arms here assume on entry.
	/// </remarks>
	private static void WithBuiltInResolver(Action assert)
	{
		TypeResolverRegistry.Clear();
		TypeResolverRegistry.Register(MessageTypeResolver.Instance);
		try
		{
			assert();
		}
		finally
		{
			TypeResolverRegistry.Clear();
		}
	}

	#endregion

	#region Round-Trip Tests with Real Serializer

	[Fact]
	public void RoundTrip_Snapshot_WithSystemTextJson()
	{
		// Arrange
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);

		var originalSnapshot = new TestSnapshot("snapshot-state", 999);

		// Act - Serialize
		var size = serializer.GetSnapshotSize(originalSnapshot);
		var buffer = new byte[size];
		var bytesWritten = serializer.SerializeSnapshot(originalSnapshot, buffer.AsSpan());

		// Act - Deserialize
		var result = serializer.DeserializeSnapshot(buffer.AsSpan(0, bytesWritten), typeof(TestSnapshot));

		// Assert
		var roundTripped = result.ShouldBeOfType<TestSnapshot>();
		roundTripped.State.ShouldBe(originalSnapshot.State);
		roundTripped.Counter.ShouldBe(originalSnapshot.Counter);
	}

	[Fact]
	public void RoundTrip_ByteArray_PreservesData()
	{
		// Arrange
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);

		var originalEvent = new TestDomainEvent("agg-bytearray", 7);

		// Act - Serialize with byte[] API
		var bytes = serializer.SerializeEvent(originalEvent);

		// Act - Deserialize with byte[] API
		var result = serializer.DeserializeEvent(bytes, typeof(TestDomainEvent));

		// Assert
		var roundTripped = result.ShouldBeOfType<TestDomainEvent>();
		roundTripped.AggregateId.ShouldBe(originalEvent.AggregateId);
		roundTripped.Version.ShouldBe(originalEvent.Version);
	}

	#endregion

	#region ArrayPool Integration Tests

	[Fact]
	public void GetSnapshotSize_AllowsArrayPoolUsage()
	{
		// Arrange
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);
		var snapshot = new TestSnapshot("pool-state", 200);

		// Act - Use ArrayPool pattern
		var size = serializer.GetSnapshotSize(snapshot);
		var buffer = ArrayPool<byte>.Shared.Rent(size);
		try
		{
			var written = serializer.SerializeSnapshot(snapshot, buffer.AsSpan());

			// Assert
			written.ShouldBeGreaterThan(0);
			written.ShouldBeLessThanOrEqualTo(size);
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}

	#endregion

	#region Concurrent Serialization Tests

	[Fact]
	public async Task ConcurrentSerialization_AllSucceed()
	{
		// Arrange
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);
		var events = Enumerable.Range(0, 100)
			.Select(i => new TestDomainEvent($"agg-{i}", i))
			.ToList();

		// Act
		var tasks = events.Select(async evt =>
		{
			await Task.Yield(); // Force async execution
			return serializer.SerializeEvent(evt).Length;
		});

		var results = await Task.WhenAll(tasks);

		// Assert
		results.Length.ShouldBe(100);
		results.All(r => r > 0).ShouldBeTrue();
	}

	[Fact]
	public async Task ConcurrentDeserialization_AllSucceed()
	{
		// Arrange
		var realSerializer = new SystemTextJsonSerializer();
		var serializer = new SpanEventSerializer(realSerializer);
		var events = Enumerable.Range(0, 100)
			.Select(i => new TestDomainEvent($"agg-{i}", i))
			.ToList();

		var serializedEvents = events.Select(evt => serializer.SerializeEvent(evt)).ToList();

		// Act
		var tasks = serializedEvents.Select(async (bytes, index) =>
		{
			await Task.Yield();
			return serializer.DeserializeEvent(bytes, typeof(TestDomainEvent));
		});

		var results = await Task.WhenAll(tasks);

		// Assert
		results.Length.ShouldBe(100);
		for (var i = 0; i < results.Length; i++)
		{
			var evt = results[i].ShouldBeOfType<TestDomainEvent>();
			evt.AggregateId.ShouldBe($"agg-{i}");
			evt.Version.ShouldBe(i);
		}
	}

	#endregion

	#region Test Fixtures

	/// <summary>
	/// Test domain event implementation for serialization testing.
	/// </summary>
	[MessageName("Test.SpanEventSerializer.TestDomainEvent")]
	private sealed class TestDomainEvent : IDomainEvent
	{
		public TestDomainEvent() { }

		public TestDomainEvent(string aggregateId, long version)
		{
			EventId = Guid.NewGuid().ToString();
			AggregateId = aggregateId;
			Version = version;
			OccurredAt = DateTimeOffset.UtcNow;
		}

		public string EventId { get; init; } = Guid.NewGuid().ToString();
		public string AggregateId { get; init; } = string.Empty;
		public long Version { get; init; }
		public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata { get; init; }
	}

	/// <summary>
	/// Test snapshot implementation for snapshot serialization testing.
	/// </summary>
	private sealed class TestSnapshot
	{
		public TestSnapshot() { }

		public TestSnapshot(string state, int counter)
		{
			State = state;
			Counter = counter;
		}

		public string State { get; init; } = string.Empty;
		public int Counter { get; init; }
	}

	#endregion
}