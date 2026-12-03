// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.DependencyInjection;

/// <summary>
/// <c>AddOutbox&lt;TStore&gt;()</c> and <c>AddInbox&lt;TStore&gt;()</c> hand the store type to the container to
/// construct. A public type whose constructors are all non-public compiles as the type argument and then fails
/// at first resolve, from inside the container, with a message that does not name the registration at fault.
/// These arms pin the refusal to the registration call, and that a constructible store is still accepted.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class AStoreTheContainerCannotActivateIsRefusedAtRegistrationShould
{
	[Fact]
	public void RefuseAnOutboxStoreWithNoPublicConstructor()
	{
		var services = new ServiceCollection();

		var refusal = Should.Throw<ArgumentException>(() => services.AddOutbox<OutboxStoreWithNoPublicConstructor>());

		refusal.Message.ShouldContain(typeof(OutboxStoreWithNoPublicConstructor).FullName!);
		refusal.Message.ShouldContain("public constructor");
		refusal.Message.ShouldContain("registration method");
		services.ShouldBeEmpty("a refused registration must leave nothing behind for a later resolve to trip over");
	}

	[Fact]
	public void RefuseAnInboxStoreWithNoPublicConstructor()
	{
		var services = new ServiceCollection();

		var refusal = Should.Throw<ArgumentException>(() => services.AddInbox<InboxStoreWithNoPublicConstructor>());

		refusal.Message.ShouldContain(typeof(InboxStoreWithNoPublicConstructor).FullName!);
		services.ShouldBeEmpty();
	}

	[Fact]
	public void RefuseThroughTheExactlyOnceRegistrationThatRoutesHere()
	{
		var services = new ServiceCollection();

		_ = Should.Throw<ArgumentException>(
			() => services.AddExactlyOnceMessaging<OutboxStoreWithNoPublicConstructor, ConstructibleInboxStore>());
	}

	// Liveness: the guard must not refuse what the container can build.
	[Fact]
	public void RegisterAndResolveAnOutboxStoreWithAPublicConstructor()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddOutbox<ConstructibleOutboxStore>();

		using var provider = services.BuildServiceProvider();
		provider.GetRequiredKeyedService<IOutboxStore>("default").ShouldBeOfType<ConstructibleOutboxStore>();
	}

	[Fact]
	public void RegisterAndResolveAnInboxStoreWithAPublicConstructor()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();

		_ = services.AddInbox<ConstructibleInboxStore>();

		using var provider = services.BuildServiceProvider();
		provider.GetRequiredKeyedService<IInboxStore>("default").ShouldBeOfType<ConstructibleInboxStore>();
	}

	internal class ConstructibleOutboxStore : IOutboxStore
	{
		public ValueTask StageMessageAsync(OutboundMessage message, CancellationToken cancellationToken) => default;

		public ValueTask EnqueueAsync(IDispatchMessage message, IMessageContext context, CancellationToken cancellationToken) => default;

		public ValueTask<IEnumerable<OutboundMessage>> GetUnsentMessagesAsync(int batchSize, CancellationToken cancellationToken) =>
			new([]);

		public ValueTask MarkSentAsync(string messageId, CancellationToken cancellationToken) => default;

		public ValueTask MarkFailedAsync(string messageId, string errorMessage, int retryCount, CancellationToken cancellationToken) =>
			default;
	}

	// The shape of the shipped in-memory store: a public type the consumer can name, constructed only by its
	// own registration method.
	internal sealed class OutboxStoreWithNoPublicConstructor : ConstructibleOutboxStore
	{
		internal OutboxStoreWithNoPublicConstructor()
		{
		}
	}

	internal class ConstructibleInboxStore : IInboxStore
	{
		public ValueTask<InboxEntry> CreateEntryAsync(
			string messageId, string handlerType, string messageType, byte[] payload, IDictionary<string, object> metadata,
			CancellationToken cancellationToken) => throw new NotSupportedException();

		public ValueTask MarkProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) => default;

		public ValueTask<bool> TryMarkAsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			new(true);

		public ValueTask<bool> IsProcessedAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			new(false);

		public ValueTask<InboxEntry?> GetEntryAsync(string messageId, string handlerType, CancellationToken cancellationToken) =>
			new((InboxEntry?)null);

		public ValueTask<InboxMarkFailedOutcome> MarkFailedAsync(
			string messageId, string handlerType, string errorMessage, CancellationToken cancellationToken) => default;
	}

	internal sealed class InboxStoreWithNoPublicConstructor : ConstructibleInboxStore
	{
		internal InboxStoreWithNoPublicConstructor()
		{
		}
	}
}
