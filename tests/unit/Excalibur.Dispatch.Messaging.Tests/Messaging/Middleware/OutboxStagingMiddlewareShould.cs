// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Middleware.Outbox;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
///     Tests for the <see cref="OutboxStagingMiddleware" /> class.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class OutboxStagingMiddlewareShould
{
	[Fact]
	public async Task PreserveEachOutboundIdentityInBothColumnAndHeader()
	{
		var rows = new List<OutboundMessage>();
		var store = A.Fake<IOutboxStore>();
		A.CallTo(() => store.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Invokes((OutboundMessage row, CancellationToken _) => rows.Add(row));
		var middleware = new OutboxStagingMiddleware(
			Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions()), store,
			new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);
		DispatchRequestDelegate next = (_, context, _) =>
		{
			var buffer = context.GetItem<OutboxContext>("OutboxContext")!;
			buffer.AddOutboundMessage(new NamedStagingMessage());
			buffer.AddOutboundMessage(new StagedTestMessage());
			return ValueTask.FromResult<IMessageResult>(MessageResult.Success());
		};

		await middleware.InvokeAsync(new SerializerEngageMessage(), new Excalibur.Dispatch.Messaging.MessageContext(), next, CancellationToken.None);

		rows.Count.ShouldBe(2);
		rows[0].MessageType.ShouldBe("tests.staging.declared-identity");
		rows[1].MessageType.ShouldBe($"{typeof(StagedTestMessage).FullName}, {typeof(StagedTestMessage).Assembly.GetName().Name}");
		foreach (var row in rows)
		{
			row.Headers["MessageType"].ShouldBe(row.MessageType);
			row.MessageType.ShouldNotContain("Version=");
		}
	}

	[Fact]
	public async Task RefuseAmbiguousDeclaredIdentityBeforeWritingItsRow()
	{
		Excalibur.Dispatch.Delivery.Registry.MessageTypeRegistry.RegisterType<FirstCollisionMessage>();
		var store = A.Fake<IOutboxStore>();
		var middleware = new OutboxStagingMiddleware(
			Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions()), store,
			new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);
		DispatchRequestDelegate next = (_, context, _) =>
		{
			context.GetItem<OutboxContext>("OutboxContext")!.AddOutboundMessage(new SecondCollisionMessage());
			return ValueTask.FromResult<IMessageResult>(MessageResult.Success());
		};

		await Should.ThrowAsync<InvalidOperationException>(async () =>
			await middleware.InvokeAsync(new StagedTestMessage(), new Excalibur.Dispatch.Messaging.MessageContext(), next, CancellationToken.None));
		A.CallTo(() => store.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	[MessageName("tests.staging.declared-identity")]
	private sealed class NamedStagingMessage : IDispatchMessage
	{
		public string Value { get; init; } = "named";
	}

	[MessageName("tests.staging.ambiguous-identity")]
	private sealed class FirstCollisionMessage : IDispatchMessage;

	[MessageName("tests.staging.ambiguous-identity")]
	private sealed class SecondCollisionMessage : IDispatchMessage;

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StageBufferedFollowUpOnlyAfterSuccessfulDownstreamResult(bool succeeded)
	{
		var store = A.Fake<IOutboxStore>();
		var middleware = new OutboxStagingMiddleware(
			Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions()), store,
			new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);
		var context = new Excalibur.Dispatch.Messaging.MessageContext();
		var outcome = succeeded ? MessageResult.Success() : MessageResult.Failed("CONTROLLED-BUSINESS-REFUSAL");
		DispatchRequestDelegate next = (message, current, token) =>
		{
			current.GetItem<OutboxContext>("OutboxContext")!.AddOutboundMessage(new StagedTestMessage());
			return ValueTask.FromResult(outcome);
		};
		var result = await middleware.InvokeAsync(new StagedTestMessage(), context, next, CancellationToken.None);
		result.ShouldBeSameAs(outcome);
		if (succeeded)
		{
			A.CallTo(() => store.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		}
		else
		{
			A.CallTo(() => store.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._)).MustNotHaveHappened();
		}
	}

	[Fact]
	public void ThrowForNullOptions() =>
		Should.Throw<ArgumentNullException>(() =>
			new OutboxStagingMiddleware(null!, null, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance));

	[Fact]
	public void ThrowForNullLogger() =>
		Should.Throw<ArgumentNullException>(() =>
			new OutboxStagingMiddleware(
				Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions()),
				null, new DispatchJsonSerializer(), null!));

	[Fact]
	public void ConstructWithoutAStore_SoTheDefaultPipelineCanSeatItInert()
	{
		// This arm ASSERTED THE OPPOSITE until the middleware moved onto the default pipeline, and the
		// inversion is deliberate rather than a relaxation. The constructor used to throw when enabled with
		// no store, which made the middleware unseatable by default: a zero-configuration host that never
		// asked for an outbox would have failed to dispatch. The constructor cannot tell a host that
		// deliberately called UseOutbox() from one that merely took the defaults, so it is the wrong place
		// to decide -- it punished the second population for the first one's mistake, and it fired per scope
		// on first dispatch rather than at startup.
		//
		// The check now lives in OutboxStagingWiringValidator, registered by UseOutbox() alone and refusing
		// to START. Nothing is unguarded: a host that asked for the outbox and registered no store fails at
		// startup, and a handler that writes with no store fails at the write naming IOutboxStore.
		var options = Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = true });

		var middleware = new OutboxStagingMiddleware(
			options, null, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);

		middleware.ShouldNotBeNull(
			"the default profile seats this middleware for every host, so construction without a store must "
			+ "succeed and stay inert rather than throw");
	}

	[Fact]
	public void CreateSuccessfullyWhenDisabled()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = false });

		var middleware = new OutboxStagingMiddleware(options, null, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);
		middleware.ShouldNotBeNull();
	}

	[Fact]
	public void CreateSuccessfullyWithOutboxStore()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = true });
		var store = A.Fake<IOutboxStore>();

		var middleware = new OutboxStagingMiddleware(options, store, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);
		middleware.ShouldNotBeNull();
	}

	// Sprint 683 T.17: IOutboxService deleted -- CreateSuccessfullyWithOutboxService test removed

	/// <summary>
	/// FR-B5 (r4nd4w) regression lock: when the producer context carries W3C baggage
	/// (captured as "baggage.{name}" items), the staged outbound message's headers MUST
	/// carry a single "baggage" header with the reconstructed, key-ordered value.
	/// </summary>
	/// <remarks>
	/// Structural RED argument: pre-fix, <c>CreateMessageHeaders</c> had no baggage parameter
	/// and never wrote a "baggage" key (only MessageType/SourceMessageType/CreatedAt/Correlation/
	/// Causation/Tenant/traceparent were emitted). The staged headers therefore would NOT contain
	/// "baggage", so <c>ShouldContainKey("baggage")</c> fails on the pre-fix code.
	/// </remarks>
	[Fact]
	public async Task StageBaggageHeaderWhenBaggageIsPresent()
	{
		// Arrange
		var options = Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = true });
		OutboundMessage? captured = null;
		var store = A.Fake<IOutboxStore>();
		A.CallTo(() => store.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Invokes((OutboundMessage m, CancellationToken _) => captured = m);

		var middleware = new OutboxStagingMiddleware(options, store, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);

		var context = new Excalibur.Dispatch.Messaging.MessageContext();
		// Baggage items as captured from the ambient Activity (keyed "baggage.{name}"); ordered by key.
		context.Items["baggage.tenant"] = "acme";
		context.Items["baggage.user"] = "alice";

		DispatchRequestDelegate next = (msg, ctx, ct) =>
		{
			var outboxContext = ctx.GetItem<OutboxContext>("OutboxContext")!;
			outboxContext.AddOutboundMessage(new StagedTestMessage());
			return new ValueTask<IMessageResult>(Excalibur.Dispatch.MessageResult.Success());
		};

		// Act
		_ = await middleware.InvokeAsync(new StagedTestMessage(), context, next, CancellationToken.None);

		// Assert
		captured.ShouldNotBeNull();
		captured!.Headers.ShouldContainKey("baggage");
		captured.Headers["baggage"].ShouldBe("tenant=acme,user=alice");
	}

	/// <summary>
	/// FR-B5 (r4nd4w) additive guard: when NO baggage is present in the producer context,
	/// the staged outbound message MUST NOT carry a "baggage" header (additive-only behavior).
	/// </summary>
	/// <remarks>
	/// Structural RED argument: this pins the additive half of the contract — the header is only
	/// written when baggage is non-empty. It fails any impl that unconditionally emits a (possibly
	/// empty) "baggage" header.
	/// </remarks>
	[Fact]
	public async Task NotStageBaggageHeaderWhenNoBaggageIsPresent()
	{
		// Arrange
		var options = Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = true });
		OutboundMessage? captured = null;
		var store = A.Fake<IOutboxStore>();
		A.CallTo(() => store.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Invokes((OutboundMessage m, CancellationToken _) => captured = m);

		var middleware = new OutboxStagingMiddleware(options, store, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);

		var context = new Excalibur.Dispatch.Messaging.MessageContext(); // no baggage.* items

		DispatchRequestDelegate next = (msg, ctx, ct) =>
		{
			var outboxContext = ctx.GetItem<OutboxContext>("OutboxContext")!;
			outboxContext.AddOutboundMessage(new StagedTestMessage());
			return new ValueTask<IMessageResult>(Excalibur.Dispatch.MessageResult.Success());
		};

		// Act
		_ = await middleware.InvokeAsync(new StagedTestMessage(), context, next, CancellationToken.None);

		// Assert
		captured.ShouldNotBeNull();
		captured!.Headers.ShouldNotContainKey("baggage");
	}

	/// <summary>
	/// 15sf7a engage-test (author≠impl): the outbox WRITE path MUST route through the injected
	/// <see cref="DispatchJsonSerializer"/> (camelCase property naming + <c>JsonStringEnumConverter</c>),
	/// symmetric with the READ path (OutboxProcessor) — NOT a raw default <c>JsonSerializer</c>.
	/// </summary>
	/// <remarks>
	/// Structural RED argument: pre-fix, <c>SerializeMessageToBytes</c> called
	/// <c>JsonSerializer.SerializeToUtf8Bytes(message, message.GetType())</c> with DEFAULT options,
	/// emitting PascalCase keys and NUMERIC enums. This pins the configured wire format on the persisted
	/// payload, so any raw-default write (PascalCase <c>"Status":1</c>) fails the assertions.
	/// </remarks>
	[Fact]
	public async Task StagePayloadUsingConfiguredSerializer_CamelCaseAndStringEnums()
	{
		// Arrange
		var options = Microsoft.Extensions.Options.Options.Create(new OutboxStagingOptions { Enabled = true });
		OutboundMessage? captured = null;
		var store = A.Fake<IOutboxStore>();
		A.CallTo(() => store.StageMessageAsync(A<OutboundMessage>._, A<CancellationToken>._))
			.Invokes((OutboundMessage m, CancellationToken _) => captured = m);

		// The DEFAULT DispatchJsonSerializer already applies camelCase naming + JsonStringEnumConverter
		// (DispatchJsonSerializer.cs:55-112) — the configured wire contract shared with the read path.
		var middleware = new OutboxStagingMiddleware(options, store, new DispatchJsonSerializer(), NullLogger<OutboxStagingMiddleware>.Instance);

		var context = new Excalibur.Dispatch.Messaging.MessageContext();

		DispatchRequestDelegate next = (msg, ctx, ct) =>
		{
			var outboxContext = ctx.GetItem<OutboxContext>("OutboxContext")!;
			outboxContext.AddOutboundMessage(new SerializerEngageMessage());
			return new ValueTask<IMessageResult>(Excalibur.Dispatch.MessageResult.Success());
		};

		// Act
		_ = await middleware.InvokeAsync(new SerializerEngageMessage(), context, next, CancellationToken.None);

		// Assert
		captured.ShouldNotBeNull();
		var json = System.Text.Encoding.UTF8.GetString(captured!.Payload);

		// String enum (configured JsonStringEnumConverter) — RED on the raw-default write which emits the
		// numeric enum value.
		json.ShouldContain("Active");
		json.ShouldNotContain("\"Status\":1");

		// camelCase property naming (configured) — RED on the raw-default PascalCase write.
		json.ShouldContain("\"status\"");
	}

	private enum EngageStatus
	{
		Pending = 0,
		Active = 1,
	}

	private sealed class SerializerEngageMessage : IDispatchMessage
	{
		public EngageStatus Status { get; init; } = EngageStatus.Active;
	}

	private sealed class StagedTestMessage : IDispatchMessage
	{
		public string Name { get; init; } = "staged";
	}

	/// <summary>
	/// SAFETY: a change-feed host that declared the staging capability starts.
	/// </summary>
	/// <remarks>
	/// <para>
	/// There are two outbox store contracts. A change-feed provider implements a PEER contract with
	/// different methods, not a subtype, so no <c>IOutboxStore</c> exists for the validator to resolve and
	/// no aliasing can invent one. The validator asked only for <c>IOutboxStore</c>, so a correctly
	/// configured Cosmos, DynamoDB or Firestore host calling <c>UseOutbox()</c> -- which our own docs
	/// instruct -- was refused startup and told to call <c>AddSqlServerOutbox()</c>. That advice is wrong
	/// for it and would make its configuration worse if followed.
	/// </para>
	/// <para>
	/// The validator cannot type-check the peer contract: it lives in a layer this one does not depend on,
	/// deliberately. So the provider declares the capability in terms this layer owns. Remove the
	/// declaration check from the validator and this arm reddens.
	/// </para>
	/// </remarks>
	[Fact]
	public void AcceptAHostThatDeclaredTheStagingCapabilityWithoutAnIOutboxStore()
	{
		var services = new ServiceCollection();

		// Exactly what a change-feed provider does: no IOutboxStore anywhere, capability declared.
		_ = services.DeclareOutboxStagingCapability();

		using var provider = services.BuildServiceProvider();

		provider.GetService<IOutboxStore>().ShouldBeNull(
			"control: this arm is only about the change-feed shape, so there must be no IOutboxStore. If one "
			+ "resolved, the validator would pass for the old reason and the arm would prove nothing.");

		new OutboxStagingWiringValidator(provider)
			.Validate(name: null, new OutboxStagingOptions { Enabled = true })
			.Succeeded.ShouldBeTrue(
				"a change-feed host that declared the staging capability has a store -- just not one of this "
				+ "contract. Refusing it told a correctly configured consumer to add a SQL registration they "
				+ "must not add.");
	}

	/// <summary>
	/// LIVENESS: a host with neither a store nor a declaration is still refused.
	/// </summary>
	/// <remarks>
	/// Without this arm the safety arm above is satisfied by a validator that accepts everything, which
	/// would let a host seat staging middleware with nowhere to stage -- the defect the validator exists
	/// to catch. That is the more damaging direction: the refusal is the whole point of the check.
	/// </remarks>
	[Fact]
	public void StillRefuseAHostWithNeitherAStoreNorADeclaration()
	{
		var services = new ServiceCollection();
		using var provider = services.BuildServiceProvider();

		var result = new OutboxStagingWiringValidator(provider)
			.Validate(name: null, new OutboxStagingOptions { Enabled = true });

		result.Failed.ShouldBeTrue(
			"a host that seated staging middleware with no store of either contract has nowhere to stage. "
			+ "Accepting it would make the validator inert, which is worse than the wrong message it had.");

		result.FailureMessage.ShouldNotContain(
			"AddSqlServerOutbox",
			Case.Sensitive,
			"and the refusal must no longer name a SQL registration as the remedy. A change-feed consumer "
			+ "reading that added a provider they do not use; the message now says to register the store "
			+ "their own provider has.");
	}
}
