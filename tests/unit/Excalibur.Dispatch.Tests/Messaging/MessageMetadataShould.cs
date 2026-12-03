using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Tests.Messaging;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class MessageMetadataShould
{
	[Fact]
	public void CreateWithAllParameters()
	{
		var metadata = new MessageMetadata(
			MessageId: "msg-1",
			CorrelationId: "corr-1",
			CausationId: "cause-1",
			TraceParent: "00-trace-1",
			TenantId: "tenant-1",
			UserId: "user-1",
			ContentType: "application/json",
			SerializerVersion: "2.0.0",
			MessageVersion: "1.0.0",
			ContractVersion: "1.1.0");

		metadata.MessageId.ShouldBe("msg-1");
		metadata.CorrelationId.ShouldBe("corr-1");
		metadata.CausationId.ShouldBe("cause-1");
		metadata.TraceParent.ShouldBe("00-trace-1");
		metadata.TenantId.ShouldBe("tenant-1");
		metadata.UserId.ShouldBe("user-1");
		metadata.ContentType.ShouldBe("application/json");
		metadata.SerializerVersion.ShouldBe("2.0.0");
		metadata.MessageVersion.ShouldBe("1.0.0");
		metadata.ContractVersion.ShouldBe("1.1.0");
	}

	[Fact]
	public void DefaultContractVersionToOneZero()
	{
		var metadata = new MessageMetadata(
			"msg-1", "corr-1", null, null, null, null,
			"application/json", "1.0.0", "1.0.0");

		metadata.ContractVersion.ShouldBe("1.0.0");
	}

	[Fact]
	public void CreateFromContext()
	{
		var message = A.Fake<IDispatchMessage>();
		var sp = A.Fake<IServiceProvider>();
		var context = new MessageContext(message, sp);
		context.MessageId = "msg-ctx";
		context.CorrelationId = "corr-ctx";
		context.CausationId = "cause-ctx";

		// Identity features
		var identity = context.GetOrCreateIdentityFeature();
		identity.TraceParent = "trace-ctx";
		identity.TenantId = "tenant-ctx";
		identity.UserId = "user-ctx";

		// Items-based properties
		context.SetContentType("text/plain");
		context.SerializerVersion("2.0.0");
		context.MessageVersion("3.0.0");
		context.ContractVersion("4.0.0");

		var metadata = MessageMetadata.FromContext(context);

		metadata.MessageId.ShouldBe("msg-ctx");
		metadata.CorrelationId.ShouldBe("corr-ctx");
		metadata.CausationId.ShouldBe("cause-ctx");
		metadata.TenantId.ShouldBe("tenant-ctx");
		metadata.UserId.ShouldBe("user-ctx");
		metadata.ContentType.ShouldBe("text/plain");
		metadata.SerializerVersion.ShouldBe("2.0.0");
		metadata.MessageVersion.ShouldBe("3.0.0");
		metadata.ContractVersion.ShouldBe("4.0.0");
	}

	[Fact]
	public void FromContext_GeneratesIdsWhenNull()
	{
		var message = A.Fake<IDispatchMessage>();
		var sp = A.Fake<IServiceProvider>();
		var context = new MessageContext(message, sp);
		// MessageId and CorrelationId are auto-generated in MessageContext
		// ContentType defaults to null, SerializerVersion/MessageVersion/ContractVersion unset

		var metadata = MessageMetadata.FromContext(context);

		metadata.MessageId.ShouldNotBeNullOrWhiteSpace();
		metadata.CorrelationId.ShouldNotBeNullOrWhiteSpace();
		metadata.ContentType.ShouldBe("application/json");
		metadata.SerializerVersion.ShouldBe("1.0.0");
		metadata.MessageVersion.ShouldBe("1.0.0");
		metadata.ContractVersion.ShouldBe("1.0.0");
	}

	[Fact]
	public void FromContext_ThrowsOnNull()
	{
		Should.Throw<ArgumentNullException>(() => MessageMetadata.FromContext(null!));
	}

	[Fact]
	public void SupportRecordEquality()
	{
		var m1 = new MessageMetadata("a", "b", null, null, null, null, "json", "1", "1");
		var m2 = new MessageMetadata("a", "b", null, null, null, null, "json", "1", "1");

		m1.ShouldBe(m2);
	}

	[Fact]
	public void SupportWithExpression()
	{
		var original = new MessageMetadata("a", "b", null, null, null, null, "json", "1", "1");
		var modified = original with { MessageId = "c" };

		modified.MessageId.ShouldBe("c");
		modified.CorrelationId.ShouldBe("b");
		original.MessageId.ShouldBe("a");
	}

	/// <summary>
	/// THE PROPERTY THAT MATTERS: the same message identity always yields the same metadata identity.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>CreateDefault</c> used to take no parameters and mint a GUID for both the message id and the
	/// correlation id. Deduplication keys on the message identity, and what it needs is a property of the
	/// VALUE -- invariance across deliveries -- not a property of the write. A minted value satisfies
	/// "somebody set this" and fails "the same message presents the same value", so a redelivery arrived
	/// under a fresh key, no duplicate was recognised, the handler ran twice and the dispatch reported
	/// success. Nothing downstream could learn otherwise.
	/// </para>
	/// <para>
	/// This arm asserts INVARIANCE rather than non-emptiness, because non-emptiness is exactly what the
	/// minting version satisfied. Restore the mint and this reddens; a blank-check arm would not.
	/// </para>
	/// </remarks>
	[Fact]
	public void CreateDefaultYieldTheSameIdentityForTheSameMessage()
	{
		var first = Excalibur.Dispatch.Metadata.MessageMetadata.CreateDefault("order-42");
		var second = Excalibur.Dispatch.Metadata.MessageMetadata.CreateDefault("order-42");

		first.MessageId.ShouldBe(
			second.MessageId,
			"two deliveries of one message must present the same identity, or deduplication cannot "
			+ "recognise the second as a duplicate. A minted identity passes every non-emptiness check and "
			+ "fails this one, which is the whole defect.");
		first.MessageId.ShouldBe("order-42", "the caller's identity must be used verbatim, not derived.");
	}

	/// <summary>
	/// A blank identity is refused rather than defaulted, because a blank cannot be told from an absent one.
	/// </summary>
	[Fact]
	public void CreateDefaultRefuseABlankIdentity()
	{
		_ = Should.Throw<ArgumentException>(() => Excalibur.Dispatch.Metadata.MessageMetadata.CreateDefault(null!));
		_ = Should.Throw<ArgumentException>(() => Excalibur.Dispatch.Metadata.MessageMetadata.CreateDefault(""));
		_ = Should.Throw<ArgumentException>(() => Excalibur.Dispatch.Metadata.MessageMetadata.CreateDefault("   "));
	}

	/// <summary>
	/// LIVENESS: the correlation scope still defaults to the message's own identity.
	/// </summary>
	/// <remarks>
	/// The aliasing was never the defect -- a message that originates work is the root of its own trace,
	/// which is what W3C trace context does too. What was wrong is that the shared value was INVENTED, so
	/// the two fields were indistinguishable from each other AND from a single delivery. Rooted at a real
	/// identity the aliasing is meaningful, so this arm keeps it rather than letting a fix remove it.
	/// </remarks>
	[Fact]
	public void CreateDefaultRootTheCorrelationScopeAtTheMessageWhenNoneIsGiven() =>
		Excalibur.Dispatch.Metadata.MessageMetadata.CreateDefault("order-42").CorrelationId.ShouldBe(
			"order-42",
			"a message that originates work is the root of its own correlation scope. Defaulting it to the "
			+ "message identity is correct once that identity is real.");

	/// <summary>
	/// LIVENESS: an explicit correlation scope is honoured, so a message joining an existing trace can.
	/// </summary>
	[Fact]
	public void CreateDefaultHonourAnExplicitCorrelationScope()
	{
		var metadata = Excalibur.Dispatch.Metadata.MessageMetadata.CreateDefault("order-42", "checkout-session-7");

		metadata.CorrelationId.ShouldBe(
			"checkout-session-7",
			"a message that joins an existing trace must be able to say so, or the override is inert and "
			+ "the parameter is decoration.");
		metadata.MessageId.ShouldBe(
			"order-42", "and the correlation scope must not overwrite the message's own identity.");
	}
}
