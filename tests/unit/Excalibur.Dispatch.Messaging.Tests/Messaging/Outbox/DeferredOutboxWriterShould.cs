// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Outbox;
using Excalibur.Dispatch.Middleware.Outbox;

namespace Excalibur.Dispatch.Messaging.Tests.Messaging.Outbox;

/// <summary>
/// Unit tests for <see cref="DeferredOutboxWriter"/>.
/// Validates buffering behavior, error paths, and scheduled delivery.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class DeferredOutboxWriterShould : UnitTestBase
{
	private readonly IMessageContext _messageContext = A.Fake<IMessageContext>();
	private readonly DeferredOutboxWriter _sut;

	public DeferredOutboxWriterShould()
	{
		// Set up Items dictionary so GetItem<T> extension works
		var items = new Dictionary<string, object>();
		A.CallTo(() => _messageContext.Items).Returns(items);
		_sut = new DeferredOutboxWriter();
	}

	[Fact]
	public async Task BufferMessageInOutboxContext()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var outboxContext = new OutboxContext("corr-1", "cause-1", "tenant-1", "TestMessage");
		_messageContext.Items["OutboxContext"] = outboxContext;

		// Act
		await _sut.WriteAsync(message, "orders-topic", _messageContext, CancellationToken.None);

		// Assert
		outboxContext.OutboundMessages.Count.ShouldBe(1);
		outboxContext.OutboundMessages[0].Message.ShouldBe(message);
		outboxContext.OutboundMessages[0].Destination.ShouldBe("orders-topic");
		outboxContext.OutboundMessages[0].ScheduledAt.ShouldBeNull();
	}

	[Fact]
	public async Task BufferMultipleMessagesInOutboxContext()
	{
		// Arrange
		var message1 = A.Fake<IDispatchMessage>();
		var message2 = A.Fake<IDispatchMessage>();
		var outboxContext = new OutboxContext("corr-1", null, null, "TestMessage");
		_messageContext.Items["OutboxContext"] = outboxContext;

		// Act
		await _sut.WriteAsync(message1, "topic-a", _messageContext, CancellationToken.None);
		await _sut.WriteAsync(message2, "topic-b", _messageContext, CancellationToken.None);

		// Assert
		outboxContext.OutboundMessages.Count.ShouldBe(2);
		outboxContext.OutboundMessages[0].Destination.ShouldBe("topic-a");
		outboxContext.OutboundMessages[1].Destination.ShouldBe("topic-b");
	}

	[Fact]
	public async Task AcceptNullDestination()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var outboxContext = new OutboxContext(null, null, null, "TestMessage");
		_messageContext.Items["OutboxContext"] = outboxContext;

		// Act
		await _sut.WriteAsync(message, null, _messageContext, CancellationToken.None);

		// Assert
		outboxContext.OutboundMessages.Count.ShouldBe(1);
		outboxContext.OutboundMessages[0].Destination.ShouldBeNull();
	}

	[Fact]
	public async Task ThrowWhenTheContextIsNull()
	{
		// The writer is handed the context of the dispatch it writes for; it has no other way to find one.
		var message = A.Fake<IDispatchMessage>();

		var ex = await Should.ThrowAsync<ArgumentNullException>(
			() => _sut.WriteAsync(message, "dest", null!, CancellationToken.None).AsTask());
		ex.ParamName.ShouldBe("context");
	}

	[Fact]
	public async Task ThrowWhenNoOutboxContextInItems()
	{
		// Arrange -- MessageContext exists but no OutboxContext key
		var message = A.Fake<IDispatchMessage>();

		// Act & Assert
		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => _sut.WriteAsync(message, "dest", _messageContext, CancellationToken.None).AsTask());
		// Asserts the message names IOutboxStore -- the registration the consumer is missing -- rather than
		// the old text, which named OutboxStagingMiddleware. A consumer reading that could not act on it:
		// the middleware is a composition detail they never chose and cannot find in their own code, whereas
		// the store registration is theirs to add. The assertion is on the actionable noun for that reason.
		ex.Message.ShouldContain("IOutboxStore");
	}

	[Fact]
	public async Task ThrowWhenMessageIsNull()
	{
		// Act & Assert
		await Should.ThrowAsync<ArgumentNullException>(
			() => _sut.WriteAsync(null!, "dest", _messageContext, CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ReturnCompletedValueTask()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var outboxContext = new OutboxContext(null, null, null, "TestMessage");
		_messageContext.Items["OutboxContext"] = outboxContext;

		// Act
		var task = _sut.WriteAsync(message, null, _messageContext, CancellationToken.None);

		// Assert -- DeferredOutboxWriter is synchronous
		task.IsCompletedSuccessfully.ShouldBeTrue();
		await task;
	}

	[Fact]
	public async Task BufferScheduledDeliveryViaWriteScheduledAsync()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var outboxContext = new OutboxContext(null, null, null, "TestMessage");
		_messageContext.Items["OutboxContext"] = outboxContext;
		var scheduledAt = new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);

		// Act -- use the public WriteScheduledAsync extension which sets the scope
		await _sut.WriteScheduledAsync(message, "dest", scheduledAt, _messageContext, CancellationToken.None);

		// Assert
		outboxContext.OutboundMessages.Count.ShouldBe(1);
		outboxContext.OutboundMessages[0].ScheduledAt.ShouldBe(scheduledAt);
	}

	[Fact]
	public async Task NotSetScheduledAtForPlainWriteAsync()
	{
		// Arrange
		var message = A.Fake<IDispatchMessage>();
		var outboxContext = new OutboxContext(null, null, null, "TestMessage");
		_messageContext.Items["OutboxContext"] = outboxContext;

		// Act -- plain WriteAsync without scheduled delivery scope
		await _sut.WriteAsync(message, "dest", _messageContext, CancellationToken.None);

		// Assert
		outboxContext.OutboundMessages[0].ScheduledAt.ShouldBeNull();
	}
}
