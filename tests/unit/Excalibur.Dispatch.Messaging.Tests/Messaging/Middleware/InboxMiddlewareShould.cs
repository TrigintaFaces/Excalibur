// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Serialization;
using Tests.Shared.TestFakes;

using FakeMessageResult = Tests.Shared.TestFakes.MessageResult;

using Microsoft.Extensions.Logging.Abstractions;

using InboxOptions = Excalibur.Dispatch.Options.Configuration.InboxConfigurationOptions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// Unit tests for the <see cref="InboxMiddleware"/> class.
/// Validates inbox deduplication, full inbox mode, light mode, and error handling.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class InboxMiddlewareShould
{
	private readonly IInboxStore _inboxStore;
	private readonly IInMemoryDeduplicator _deduplicator;
	private readonly IClaimableDeduplicator _claim;
	private readonly ILogger<InboxMiddleware> _logger;

	// Untenanted mode, shared by every construction below. RequireTenant defaults false, so the dedup key
	// carries the untenanted sentinel exactly as a null context produced before these became required
	// parameters. Named once rather than repeated at each call site.
	private static readonly Excalibur.Dispatch.ITenantContext Untenanted =
		Excalibur.Dispatch.UntenantedContext.Instance;

	private static readonly Microsoft.Extensions.Options.IOptions<Excalibur.Dispatch.TenantContextOptions> TenantOpts =
		MsOptions.Create(new Excalibur.Dispatch.TenantContextOptions());

	public InboxMiddlewareShould()
	{
		_inboxStore = A.Fake<IInboxStore>(o => o.Implements<IClaimableInboxStore>());
		// Inbox light mode requires an atomic claim primitive. The registered deduplicator MUST implement
		// IClaimableDeduplicator (the default InMemoryDeduplicator does); the light-mode arms below assert
		// the claim CONTRACT -- a successful claim IS the processed-marker, kept on success and released on
		// failure.
		//
		// They deliberately do NOT pin the claim key's spelling. The key is the whole (layer, tenant,
		// message id, declared message name) triple, and binding its exact bytes here would either
		// duplicate the composition in this file -- making the assertion pass under any composition,
		// including a broken one -- or make every behavioural arm fail whenever a TERM is added. The key's
		// terms are owned by one suite instead: Excalibur.Data.Tests' TheInboxDedupKeyCarriesEveryTermShould.
		_deduplicator = A.Fake<IInMemoryDeduplicator>(o => o.Implements<IClaimableDeduplicator>());
		_claim = (IClaimableDeduplicator)_deduplicator;
		_logger = NullLoggerFactory.Instance.CreateLogger<InboxMiddleware>();
	}

	private InboxMiddleware CreateMiddleware(
		InboxOptions? options = null,
		IInboxStore? inboxStore = null,
		IInMemoryDeduplicator? deduplicator = null,
		bool omitInboxStore = false,
		bool omitDeduplicator = false)
	{
		var opts = options ?? new InboxOptions { Enabled = true };
		return new InboxMiddleware(
			MsOptions.Create(opts),
			omitInboxStore ? null : (inboxStore ?? _inboxStore),
			omitDeduplicator ? null : (deduplicator ?? _deduplicator),
			_logger,
			Untenanted,
			TenantOpts);
	}

	private static DispatchRequestDelegate SuccessDelegate()
	{
		return (msg, ctx, ct) =>
			new ValueTask<IMessageResult>(FakeMessageResult.Success());
	}

	private static DispatchRequestDelegate TrackingSuccessDelegate(bool[] wasCalled)
	{
		return (msg, ctx, ct) =>
		{
			wasCalled[0] = true;
			return new ValueTask<IMessageResult>(FakeMessageResult.Success());
		};
	}

	private static DispatchRequestDelegate FailureDelegate(string errorMessage)
	{
		return (msg, ctx, ct) =>
			new ValueTask<IMessageResult>(FakeMessageResult.Failure(errorMessage));
	}

	#region Constructor Tests

	[Fact]
	public void ThrowArgumentNullException_WhenOptionsIsNull()
	{
		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new InboxMiddleware(null!, _inboxStore, _deduplicator, _logger, Untenanted, TenantOpts));
	}

	[Fact]
	public void ThrowArgumentNullException_WhenLoggerIsNull()
	{
		// Arrange
		var options = MsOptions.Create(new InboxOptions());

		// Act & Assert
		_ = Should.Throw<ArgumentNullException>(() =>
			new InboxMiddleware(options, _inboxStore, _deduplicator, null!, Untenanted, TenantOpts));
	}

	[Fact]
	public void ThrowInvalidOperationException_WhenEnabledButNoStoreOrDeduplicator()
	{
		// Arrange
		var options = MsOptions.Create(new InboxOptions { Enabled = true });

		// Act & Assert
		_ = Should.Throw<InvalidOperationException>(() =>
			new InboxMiddleware(options, inboxStore: null, deduplicator: null, _logger, Untenanted, TenantOpts));
	}

	[Fact]
	public void ConstructSuccessfully_WhenDisabledWithoutStoreOrDeduplicator()
	{
		// Arrange
		var options = MsOptions.Create(new InboxOptions { Enabled = false });

		// Act
		var middleware = new InboxMiddleware(options, inboxStore: null, deduplicator: null, _logger, Untenanted, TenantOpts);

		// Assert
		_ = middleware.ShouldNotBeNull();
	}

	[Fact]
	public void ConstructSuccessfully_WhenEnabledWithInboxStore()
	{
		// Arrange
		var options = MsOptions.Create(new InboxOptions { Enabled = true });

		// Act
		var middleware = new InboxMiddleware(options, _inboxStore, deduplicator: null, _logger, Untenanted, TenantOpts);

		// Assert
		_ = middleware.ShouldNotBeNull();
	}

	[Fact]
	public void ConstructSuccessfully_WhenEnabledWithDeduplicator()
	{
		// Arrange
		var options = MsOptions.Create(new InboxOptions { Enabled = true });

		// Act
		var middleware = new InboxMiddleware(options, inboxStore: null, _deduplicator, _logger, Untenanted, TenantOpts);

		// Assert
		_ = middleware.ShouldNotBeNull();
	}

	#endregion

	#region Stage and ApplicableMessageKinds Tests

	[Fact]
	public void HavePreProcessingStage()
	{
		// Arrange
		var middleware = CreateMiddleware();

		// Assert
		middleware.Stage.ShouldBe(DispatchMiddlewareStage.PreProcessing);
	}

	[Fact]
	public void ApplyToAllMessageKinds()
	{
		// Arrange
		var middleware = CreateMiddleware();

		// Assert
		middleware.ApplicableMessageKinds.ShouldBe(MessageKinds.All);
	}

	#endregion

	#region InvokeAsync Parameter Validation Tests

	[Fact]
	public async Task ThrowArgumentNullException_WhenMessageIsNull()
	{
		// Arrange
		var middleware = CreateMiddleware();
		var context = new FakeMessageContext { MessageId = "test-123" };

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(null!, context, SuccessDelegate(), CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenContextIsNull()
	{
		// Arrange
		var middleware = CreateMiddleware();
		var message = new FakeDispatchMessage();

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(message, null!, SuccessDelegate(), CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task ThrowArgumentNullException_WhenNextDelegateIsNull()
	{
		// Arrange
		var middleware = CreateMiddleware();
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext { MessageId = "test-123" };

		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(
			middleware.InvokeAsync(message, context, null!, CancellationToken.None).AsTask());
	}

	#endregion

	#region Disabled Mode Tests

	[Fact]
	public async Task PassThroughDirectly_WhenDisabled()
	{
		// Arrange
		var middleware = CreateMiddleware(new InboxOptions { Enabled = false });
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext { MessageId = "test-123" };
		var wasCalled = new[] { false };

		// Act
		var result = await middleware.InvokeAsync(
			message, context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		// Assert
		wasCalled[0].ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
	}

	#endregion

	#region Message ID Extraction Tests

	[Fact]
	public async Task PassThroughDirectly_WhenNoMessageIdCanBeExtracted()
	{
		// Arrange - InboxMiddleware looks for context.MessageId, then context items "MessageId"
		// and "MessageEnvelope", then reflection on message type. Here we ensure none of those are set.
		var middleware = CreateMiddleware();
		var message = A.Fake<IDispatchMessage>();
		var context = A.Fake<IMessageContext>();

		// GetItem is an extension method reading from Items dictionary -- set up an empty Items dict
		var items = new Dictionary<string, object>();
		_ = A.CallTo(() => context.Items).Returns(items);
		// MessageId on the interface is null by default on a fake
		var wasCalled = new[] { false };

		// Act
		var result = await middleware.InvokeAsync(
			message, context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		// Assert - should pass through without inbox processing
		wasCalled[0].ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task ExtractMessageIdFromContextItems()
	{
		// Arrange
		var middleware = CreateMiddleware(omitInboxStore: true);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "context-msg-id-123");

		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(Task.FromResult<LeaseToken?>(new LeaseToken("test-lease")));

		var wasCalled = new[] { false };

		// Act
		var result = await middleware.InvokeAsync(
			message, context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		// Assert
		wasCalled[0].ShouldBeTrue();
		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	#endregion

	#region Light Mode (In-Memory Deduplicator) Tests

	[Fact]
	public async Task CallNextDelegate_WhenMessageIsNotDuplicate_LightMode()
	{
		// Arrange
		var middleware = CreateMiddleware(omitInboxStore: true);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "new-msg-123");

		// Claim succeeds (true = first writer) -> not a duplicate -> handler runs.
		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(Task.FromResult<LeaseToken?>(new LeaseToken("test-lease")));

		var wasCalled = new[] { false };

		// Act
		var result = await middleware.InvokeAsync(
			message, context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		// Assert
		wasCalled[0].ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task SkipProcessing_WhenMessageIsDuplicate_LightMode()
	{
		// Arrange
		var middleware = CreateMiddleware(omitInboxStore: true);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "duplicate-msg-123");

		// Claim refused and the holder completed -> settled duplicate -> handler skipped.
		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(Task.FromResult<LeaseToken?>(null));
		_ = A.CallTo(() => _claim.IsCompletedAsync(A<string>._, A<CancellationToken>._))
			.Returns(Task.FromResult(true));

		var wasCalled = new[] { false };

		// Act
		var result = await middleware.InvokeAsync(
			message, context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		// Assert
		wasCalled[0].ShouldBeFalse();
		result.Succeeded.ShouldBeTrue();
	}

	[Fact]
	public async Task MarkAsProcessed_AfterSuccessfulHandling_LightMode()
	{
		// Arrange
		var middleware = CreateMiddleware(omitInboxStore: true);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "new-msg-456");

		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(Task.FromResult<LeaseToken?>(new LeaseToken("test-lease")));

		// Act
		var result = await middleware.InvokeAsync(
			message, context, SuccessDelegate(), CancellationToken.None);

		// Assert - on success the claim is completed, NOT released, so a redelivery sees a settled duplicate.
		result.Succeeded.ShouldBeTrue();
		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		_ = A.CallTo(() => _claim.CompleteAsync(A<string>._, new LeaseToken("test-lease"), A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => _claim.ReleaseAsync(A<string>._, A<LeaseToken>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task NotMarkAsProcessed_WhenHandlerFails_LightMode()
	{
		// Arrange
		var middleware = CreateMiddleware(omitInboxStore: true);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "fail-msg-789");

		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(Task.FromResult<LeaseToken?>(new LeaseToken("test-lease")));

		// Act
		var result = await middleware.InvokeAsync(
			message, context, FailureDelegate("Processing failed"), CancellationToken.None);

		// Assert - on handler failure the claim MUST be released so a redelivery can re-admit the message.
		result.Succeeded.ShouldBeFalse();
		_ = A.CallTo(() => _claim.ReleaseAsync(
			A<string>._, A<LeaseToken>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task RethrowException_WhenHandlerThrows_LightMode()
	{
		// Arrange
		var middleware = CreateMiddleware(omitInboxStore: true);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "throw-msg-101");

		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.Returns(Task.FromResult<LeaseToken?>(new LeaseToken("test-lease")));

		ValueTask<IMessageResult> ThrowingDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
			=> throw new InvalidOperationException("Handler exploded");

		// Act & Assert
		_ = await Should.ThrowAsync<InvalidOperationException>(
			middleware.InvokeAsync(message, context, ThrowingDelegate, CancellationToken.None).AsTask());

		// On a thrown handler the claim MUST be released so the message stays retryable on redelivery.
		_ = A.CallTo(() => _claim.ReleaseAsync(
			A<string>._, A<LeaseToken>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	[Fact]
	public async Task UseConfiguredDeduplicationExpiry_LightMode()
	{
		// Arrange
		var options = new InboxOptions { Enabled = true, DeduplicationExpiryHours = 12 };
		var middleware = CreateMiddleware(options, omitInboxStore: true);
		var message = new FakeDispatchMessage();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "expiry-msg-202");

		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, TimeSpan.FromHours(12), A<CancellationToken>._))
			.Returns(Task.FromResult<LeaseToken?>(new LeaseToken("test-lease")));

		// Act
		_ = await middleware.InvokeAsync(
			message, context, SuccessDelegate(), CancellationToken.None);

		// Assert - verify the claim carried the correct expiry TimeSpan (DeduplicationExpiryHours = 12).
		_ = A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, TimeSpan.FromHours(12), A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	#endregion

	#region Full Inbox Mode (IInboxStore, claim protocol) Tests

	private IClaimableInboxStore Claimable => (IClaimableInboxStore)_inboxStore;

	private void ClaimSucceeds(string messageId, bool succeeds) =>
		_ = A.CallTo(() => Claimable.TryClaimAsync(messageId, A<string>._, A<CancellationToken>._))
			.Returns(new ValueTask<bool>(succeeds));

	private void EntryIs(string messageId, InboxStatus status) =>
		_ = A.CallTo(() => _inboxStore.GetEntryAsync(messageId, A<string>._, A<CancellationToken>._))
			.Returns(new ValueTask<InboxEntry?>(new InboxEntry { MessageId = messageId, Status = status }));

	[Fact]
	public async Task SkipProcessing_WhenAlreadyProcessed_FullInboxMode()
	{
		var middleware = CreateMiddleware(omitDeduplicator: true);
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "processed-msg-301");
		ClaimSucceeds("processed-msg-301", succeeds: false);
		EntryIs("processed-msg-301", InboxStatus.Processed);
		var wasCalled = new[] { false };

		var result = await middleware.InvokeAsync(
			new FakeDispatchMessage(), context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		wasCalled[0].ShouldBeFalse();
		result.Succeeded.ShouldBeTrue();
		result.Disposition.ShouldBe(MessageDisposition.SuppressedAsDuplicate);
	}

	[Fact]
	public async Task ReturnARetryableFailure_WhenEntryIsInProcessingState_FullInboxMode()
	{
		var middleware = CreateMiddleware(omitDeduplicator: true);
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "in-progress-msg-302");
		ClaimSucceeds("in-progress-msg-302", succeeds: false);
		EntryIs("in-progress-msg-302", InboxStatus.Processing);
		var wasCalled = new[] { false };

		var result = await middleware.InvokeAsync(
			new FakeDispatchMessage(), context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		wasCalled[0].ShouldBeFalse();
		result.Succeeded.ShouldBeFalse("an entry another processor holds has not been handled");
		result.Disposition.ShouldBe(MessageDisposition.InFlightElsewhere);
	}

	[Fact]
	public async Task NotReadmitAFailedEntry_ThatTheClaimRefuses_FullInboxMode()
	{
		// On the claim protocol a Failed entry belongs to the retry drain; a redelivery is not admitted over it.
		var middleware = CreateMiddleware(omitDeduplicator: true);
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "failed-msg-303");
		ClaimSucceeds("failed-msg-303", succeeds: false);
		EntryIs("failed-msg-303", InboxStatus.Failed);
		var wasCalled = new[] { false };

		var result = await middleware.InvokeAsync(
			new FakeDispatchMessage(), context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		wasCalled[0].ShouldBeFalse();
		result.Succeeded.ShouldBeFalse();
	}

	[Fact]
	public async Task ClaimBeforeHandling_AndWriteNoEntryOfItsOwn_FullInboxMode()
	{
		var middleware = CreateMiddleware(omitDeduplicator: true);
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "new-msg-304");
		ClaimSucceeds("new-msg-304", succeeds: true);
		var wasCalled = new[] { false };

		var result = await middleware.InvokeAsync(
			new FakeDispatchMessage(), context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		wasCalled[0].ShouldBeTrue();
		result.Succeeded.ShouldBeTrue();
		_ = A.CallTo(() => Claimable.TryClaimAsync("new-msg-304", A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => _inboxStore.CreateEntryAsync(
				A<string>._, A<string>._, A<string>._, A<byte[]>._, A<IDictionary<string, object>>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	[Fact]
	public async Task MarkAsProcessed_AfterSuccessfulHandling_FullInboxMode()
	{
		var middleware = CreateMiddleware(omitDeduplicator: true);
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "success-msg-305");
		ClaimSucceeds("success-msg-305", succeeds: true);

		var result = await middleware.InvokeAsync(
			new FakeDispatchMessage(), context, SuccessDelegate(), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		_ = A.CallTo(() => _inboxStore.MarkProcessedAsync("success-msg-305", A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => Claimable.ReleaseAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task ReleaseTheClaim_WhenHandlerReturnsFailure_FullInboxMode()
	{
		var middleware = CreateMiddleware(omitDeduplicator: true);
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "fail-msg-306");
		ClaimSucceeds("fail-msg-306", succeeds: true);

		var result = await middleware.InvokeAsync(
			new FakeDispatchMessage(), context, FailureDelegate("Processing failed"), CancellationToken.None);

		result.Succeeded.ShouldBeFalse();
		_ = A.CallTo(() => Claimable.ReleaseAsync("fail-msg-306", A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
		A.CallTo(() => _inboxStore.MarkProcessedAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[Fact]
	public async Task ReleaseTheClaim_WhenHandlerThrowsException_FullInboxMode()
	{
		var middleware = CreateMiddleware(omitDeduplicator: true);
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "throw-msg-307");
		ClaimSucceeds("throw-msg-307", succeeds: true);

		ValueTask<IMessageResult> ThrowingDelegate(IDispatchMessage msg, IMessageContext ctx, CancellationToken ct)
			=> throw new InvalidOperationException("Handler exploded");

		_ = await Should.ThrowAsync<InvalidOperationException>(
			middleware.InvokeAsync(new FakeDispatchMessage(), context, ThrowingDelegate, CancellationToken.None).AsTask());

		_ = A.CallTo(() => Claimable.ReleaseAsync("throw-msg-307", A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	#endregion

	#region Priority Resolution Tests (Full Inbox over Light Mode)

	[Fact]
	public async Task PreferFullInboxMode_WhenBothStoreAndDeduplicatorAvailable()
	{
		var middleware = CreateMiddleware();
		var context = new FakeMessageContext();
		context.SetItem<object>("MessageId", "priority-msg-401");
		ClaimSucceeds("priority-msg-401", succeeds: false);
		EntryIs("priority-msg-401", InboxStatus.Processed);
		var wasCalled = new[] { false };

		var result = await middleware.InvokeAsync(
			new FakeDispatchMessage(), context, TrackingSuccessDelegate(wasCalled), CancellationToken.None);

		result.Succeeded.ShouldBeTrue();
		_ = A.CallTo(() => Claimable.TryClaimAsync("priority-msg-401", A<string>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();

		// Deduplicator claim path should NOT have been taken (full inbox mode wins)
		A.CallTo(() => _claim.TryClaimAsync(
			A<string>._, A<TimeSpan>._, A<CancellationToken>._))
			.MustNotHaveHappened();
	}

	#endregion
}
