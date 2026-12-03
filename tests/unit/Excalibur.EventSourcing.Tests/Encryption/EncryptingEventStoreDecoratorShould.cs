// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Compliance;
using Excalibur.Compliance.Configuration;
using Excalibur.Compliance.CryptoShredding;
using Excalibur.Compliance.Encryption;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Encryption.Decorators;

using FakeItEasy;

using Microsoft.Extensions.Options;

using Shouldly;

using Xunit;

namespace Excalibur.EventSourcing.Tests.Encryption;

/// <summary>
/// Unit tests for <see cref="EncryptingEventStoreDecorator"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class EncryptingEventStoreDecoratorShould
{
	private readonly IEventStore _innerStore;
	private readonly IEncryptionProviderRegistry _registry;
	private readonly SubjectFieldCryptor _subjectCryptor;
	private readonly IEventSerializer _serializer;
	private readonly CancellationToken _ct = CancellationToken.None;

	public EncryptingEventStoreDecoratorShould()
	{
		_innerStore = A.Fake<IEventStore>();
		_registry = A.Fake<IEncryptionProviderRegistry>();
		_subjectCryptor = new SubjectFieldCryptor(A.Fake<IFieldEncryptor>());
		_serializer = A.Fake<IEventSerializer>();

		// These locks cover the LEGACY whole-blob decrypt path; their fixture payloads are raw bytes, not
		// serialized domain events. A real IEventSerializer throws when asked to deserialize them, which the
		// decorator catches and returns the event unchanged. An unconfigured fake instead returns a faked Type
		// and a faked IDomainEvent, so the per-subject field-decrypt step would re-serialize the event and
		// overwrite EventData with empty bytes. Model the real serializer's contract so the fallback branch,
		// not a fake artifact, is what these locks exercise.
		A.CallTo(() => _serializer.DeserializeEvent(A<byte[]>._, A<Type>._))
			.Throws<InvalidOperationException>();
	}

	private EncryptingEventStoreDecorator CreateDecorator(EncryptionMode mode = EncryptionMode.EncryptAndDecrypt)
	{
		var options = Options.Create(new EncryptionOptions
		{
			Mode = mode,
			DefaultPurpose = "test",
		});
		return new EncryptingEventStoreDecorator(_innerStore, _registry, _subjectCryptor, _serializer, options, global::Excalibur.Dispatch.UntenantedContext.Instance);
	}

	private static StoredEvent CreatePlaintextStoredEvent(string eventId, byte[] data, byte[]? metadata = null)
	{
		return new StoredEvent(eventId, "agg-1", "Order", "OrderCreated", data, metadata, 1, DateTimeOffset.UtcNow);
	}

	#region Constructor Tests

	[Fact]
	public void ThrowArgumentNullException_WhenInnerStoreIsNull()
	{
		var options = Options.Create(new EncryptionOptions());
		Should.Throw<ArgumentNullException>(() =>
			new EncryptingEventStoreDecorator(null!, _registry, _subjectCryptor, _serializer, options, global::Excalibur.Dispatch.UntenantedContext.Instance));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenRegistryIsNull()
	{
		var options = Options.Create(new EncryptionOptions());
		Should.Throw<ArgumentNullException>(() =>
			new EncryptingEventStoreDecorator(_innerStore, null!, _subjectCryptor, _serializer, options, global::Excalibur.Dispatch.UntenantedContext.Instance));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenOptionsIsNull()
	{
		Should.Throw<ArgumentNullException>(() =>
			new EncryptingEventStoreDecorator(_innerStore, _registry, _subjectCryptor, _serializer, null!, global::Excalibur.Dispatch.UntenantedContext.Instance));
	}

	#endregion

	#region LoadAsync (no fromVersion) Tests

	[Fact]
	public async Task LoadAsync_ShouldReturnEventsUnchanged_WhenModeIsDisabled()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.Disabled);
		var events = new List<StoredEvent>
		{
			CreatePlaintextStoredEvent("evt-1", new byte[] { 1, 2, 3 })
		};
		A.CallTo(() => _innerStore.LoadAsync("agg-1", "Order", _ct))
			.Returns(events);

		// Act
		var result = await decorator.LoadAsync("agg-1", "Order", _ct);

		// Assert
		result.Count.ShouldBe(1);
		result[0].EventData.ShouldBe(new byte[] { 1, 2, 3 });
	}

	[Fact]
	public async Task LoadAsync_ShouldPassAnErasedEventThroughUntouched()
	{
		// A GDPR-erased row is tombstoned by clearing its payload, and the decorator sits on the LOAD path
		// AHEAD of every tombstone check in the projection and replay hosts. It read the payload
		// unconditionally, so loading an aggregate whose stream contained an erased event dereferenced an
		// absent payload — the read path failed on data the erasure was supposed to make safely readable.
		var decorator = CreateDecorator(EncryptionMode.EncryptAndDecrypt);
		var tombstone = new StoredEvent(
			"evt-erased", "agg-1", "Order", ErasedEventMarker.EventType, null, null, 1, DateTimeOffset.UtcNow);
		A.CallTo(() => _innerStore.LoadAsync("agg-1", "Order", _ct))
			.Returns(new List<StoredEvent> { tombstone });

		var result = await decorator.LoadAsync("agg-1", "Order", _ct);

		result.Count.ShouldBe(1, "the tombstone stays in the stream — it is a real, permanent entry");
		result[0].EventData.ShouldBeNull("there is nothing to decrypt, so the tombstone passes through unchanged");
	}

	[Fact]
	public async Task LoadAsync_ShouldPassthroughPlaintextEvents_WhenNotEncrypted()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.EncryptAndDecrypt);
		var plainData = new byte[] { 10, 20, 30 }; // Not magic bytes
		var events = new List<StoredEvent>
		{
			CreatePlaintextStoredEvent("evt-1", plainData)
		};
		A.CallTo(() => _innerStore.LoadAsync("agg-1", "Order", _ct))
			.Returns(events);

		// Act
		var result = await decorator.LoadAsync("agg-1", "Order", _ct);

		// Assert
		result.Count.ShouldBe(1);
		result[0].EventData.ShouldBe(plainData);
	}

	#endregion

	#region LoadAsync (with fromVersion) Tests

	[Fact]
	public async Task LoadAsyncFromVersion_ShouldDelegateToInnerStore()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.Disabled);
		var events = new List<StoredEvent>
		{
			CreatePlaintextStoredEvent("evt-1", new byte[] { 1, 2, 3 })
		};
		A.CallTo(() => _innerStore.LoadAsync("agg-1", "Order", 5L, _ct))
			.Returns(events);

		// Act
		var result = await decorator.LoadAsync("agg-1", "Order", 5L, _ct);

		// Assert
		result.Count.ShouldBe(1);
		A.CallTo(() => _innerStore.LoadAsync("agg-1", "Order", 5L, _ct))
			.MustHaveHappenedOnceExactly();
	}

	#endregion

	#region AppendAsync Tests

	[Fact]
	public async Task AppendAsync_ShouldThrowInvalidOperation_WhenModeIsDecryptOnlyReadOnly()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.DecryptOnlyReadOnly);
		var events = new List<Excalibur.EventSourcing.EventData>();

		// Act & Assert
		await Should.ThrowAsync<InvalidOperationException>(async () =>
			await decorator.AppendAsync("agg-1", "Order", events, 0, _ct));
	}

	[Fact]
	public async Task AppendAsync_ShouldDelegateToInner_WhenModeIsDisabled()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.Disabled);
		var events = new List<Excalibur.EventSourcing.EventData>();
		var expectedResult = AppendResult.CreateSuccess(1, 0, 0);
		A.CallTo(() => _innerStore.AppendAsync("agg-1", "Order", events, 0, _ct))
			.Returns(expectedResult);

		// Act
		var result = await decorator.AppendAsync("agg-1", "Order", events, 0, _ct);

		// Assert
		result.ShouldBe(expectedResult);
	}

	[Fact]
	public async Task AppendAsync_ShouldDelegateToInner_WhenModeIsDecryptOnlyWritePlaintext()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.DecryptOnlyWritePlaintext);
		var events = new List<Excalibur.EventSourcing.EventData>();
		var expectedResult = AppendResult.CreateSuccess(1, 0, 0);
		A.CallTo(() => _innerStore.AppendAsync("agg-1", "Order", events, 0, _ct))
			.Returns(expectedResult);

		// Act
		var result = await decorator.AppendAsync("agg-1", "Order", events, 0, _ct);

		// Assert
		result.ShouldBe(expectedResult);
	}

	[Fact]
	public async Task AppendAsync_ShouldDelegateToInner_WhenModeIsEncryptAndDecrypt()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.EncryptAndDecrypt);
		var events = new List<Excalibur.EventSourcing.EventData>();
		var expectedResult = AppendResult.CreateSuccess(1, 0, 0);
		A.CallTo(() => _innerStore.AppendAsync("agg-1", "Order", events, 0, _ct))
			.Returns(expectedResult);

		// Act
		var result = await decorator.AppendAsync("agg-1", "Order", events, 0, _ct);

		// Assert
		result.ShouldBe(expectedResult);
	}

	[Fact]
	public async Task AppendAsync_ShouldDelegateToInner_WhenModeIsEncryptNewDecryptAll()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.EncryptNewDecryptAll);
		var events = new List<Excalibur.EventSourcing.EventData>();
		var expectedResult = AppendResult.CreateSuccess(2, 0, 0);
		A.CallTo(() => _innerStore.AppendAsync("agg-1", "Order", events, 0, _ct))
			.Returns(expectedResult);

		// Act
		var result = await decorator.AppendAsync("agg-1", "Order", events, 0, _ct);

		// Assert
		result.ShouldBe(expectedResult);
	}

	#endregion

	#region Decrypt with Null Metadata Tests

	[Fact]
	public async Task LoadAsync_ShouldHandleNullMetadata()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.EncryptAndDecrypt);
		var events = new List<StoredEvent>
		{
			new StoredEvent("evt-1", "agg-1", "Order", "OrderCreated", new byte[] { 1, 2, 3 }, null, 1, DateTimeOffset.UtcNow)
		};
		A.CallTo(() => _innerStore.LoadAsync("agg-1", "Order", _ct))
			.Returns(events);

		// Act
		var result = await decorator.LoadAsync("agg-1", "Order", _ct);

		// Assert
		result.Count.ShouldBe(1);
		result[0].Metadata.ShouldBeNull();
	}

	#endregion

	#region Multiple Events Test

	[Fact]
	public async Task LoadAsync_ShouldHandleMultiplePlaintextEvents()
	{
		// Arrange
		var decorator = CreateDecorator(EncryptionMode.EncryptAndDecrypt);
		var events = new List<StoredEvent>
		{
			CreatePlaintextStoredEvent("evt-1", new byte[] { 1, 2, 3 }),
			CreatePlaintextStoredEvent("evt-2", new byte[] { 4, 5, 6 }),
			CreatePlaintextStoredEvent("evt-3", new byte[] { 7, 8, 9 })
		};
		A.CallTo(() => _innerStore.LoadAsync("agg-1", "Order", _ct))
			.Returns(events);

		// Act
		var result = await decorator.LoadAsync("agg-1", "Order", _ct);

		// Assert
		result.Count.ShouldBe(3);
	}

	#endregion
}
