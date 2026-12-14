// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.InboxProtocol;

/// <summary>
/// Binds what may BECOME a deduplication key, as distinct from which source the key is read from.
/// </summary>
/// <remarks>
/// <para>
/// A sibling suite binds the resolver's ORDERING — that a payload identity outranks the context, that a
/// correlation id is never adopted. These arms bind the step after it: the resolver's two untyped sources
/// carry <see cref="object" />, so something has to decide whether a given value is an identity at all,
/// and a wrong answer there defeats the ordering entirely.
/// </para>
/// <para>
/// Two ways a non-identity became a key, both of which rendered a value that LOOKS like one:
/// </para>
/// <list type="number">
/// <item>
/// <see cref="object.ToString" /> was called on whatever the untyped source held. It is defined on every
/// type and documented to return an implementation-specific description, so a type with no identity
/// semantics still produced text. A type that does not override it returns its own type NAME, which is
/// the same string for every instance — so every message of that type rendered ONE key and all but the
/// first were suppressed as duplicates of it.
/// </item>
/// <item>
/// No width bound, against a key column the shipped stores declare at 255 characters. A wider identity is
/// either rejected by the store — failing the delivery — or shortened into a value a different message
/// could also produce.
/// </item>
/// </list>
/// <para>
/// Both land on the SUCCESS path: a suppressed message is reported as handled, so nothing downstream ever
/// learns a message was dropped. These arms therefore assert the consumer-visible effect — whether the
/// handler ran — rather than the key text, because that is the fact a consumer is exposed to.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
public sealed class ADeduplicationKeyIsDerivedOnlyFromARealIdentityShould
{
	/// <summary>
	/// SAFETY: two distinct messages whose identity has no textual form must not collapse onto one key.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The headline, and the shape that discriminates. Both messages carry a DIFFERENT identity object of
	/// a type that does not override <see cref="object.ToString" />, so both rendered the same type name
	/// and the second was suppressed as a duplicate of a message it has nothing in common with.
	/// </para>
	/// <para>
	/// An arm that merely checks a key was produced passes against that defect: a key WAS produced, and
	/// it was the same one twice. Only constructing the collision and asserting the second message still
	/// reaches the handler can tell the two apart.
	/// </para>
	/// <para>
	/// Non-vacuity: restore the conversion to <c>value as string ?? value?.ToString()</c> and this arm
	/// goes RED with one handler invocation instead of two.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task NotCollapseTwoDistinctMessagesWhoseIdentityHasNoTextualForm()
	{
		var first = new ProbeOpaquelyIdentifiedCommand { MessageId = new OpaqueIdentity("first") };
		var second = new ProbeOpaquelyIdentifiedCommand { MessageId = new OpaqueIdentity("second") };

		// Guards the arm itself: if this type ever overrides ToString, the collision it is built on stops
		// existing and the arm would pass while measuring nothing.
		first.MessageId.ToString().ShouldBe(
			second.MessageId.ToString(),
			"this arm requires two DIFFERENT identity objects that render identical text. If they no "
			+ "longer do, the collision is gone and the arm below cannot fail.");

		var outcome = await DispatchAsync(() => new MessageContext(), first, second).ConfigureAwait(false);

		outcome.HandlerInvocations.ShouldBe(
			2,
			"these are two different messages. Rendering a type name as the key makes the second a "
			+ "duplicate of the first, so it is suppressed and reported as handled -- a dropped message "
			+ "on the success path, where nothing reports it.");
	}

	/// <summary>
	/// LIVENESS: an identity whose textual form IS an identity must still deduplicate a redelivery.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The other side of the guard, and the side that gets skipped. Refusing every untyped value also
	/// satisfies the arm above — an inbox that keys nothing never collides — and it would ship an inbox
	/// that deduplicates nothing while every safety arm stayed green.
	/// </para>
	/// <para>
	/// A GUID is the discriminating case rather than a string: a string reached the store under the old
	/// conversion too, so only a non-string identity proves the accepted set is non-empty.
	/// </para>
	/// <para>
	/// Non-vacuity: drop the <see cref="Guid" /> arm from the conversion and this arm goes RED with two
	/// handler invocations instead of one.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task StillDeduplicateARedeliveryWhoseIdentityIsNotAString()
	{
		var identity = Guid.NewGuid();
		var delivery = new ProbeOpaquelyIdentifiedCommand { MessageId = identity };
		var redelivery = new ProbeOpaquelyIdentifiedCommand { MessageId = identity };

		var outcome = await DispatchAsync(() => new MessageContext(), delivery, redelivery)
			.ConfigureAwait(false);

		outcome.HandlerInvocations.ShouldBe(
			1,
			"this is one message delivered twice, so the second delivery must be deduplicated. An inbox "
			+ "that refuses every untyped identity passes every safety arm and deduplicates nothing.");

		outcome.KeysAsked[0].ShouldBe(
			identity.ToString("D", System.Globalization.CultureInfo.InvariantCulture),
			"the key must be the identity's canonical invariant form, so a key written on one host is "
			+ "the same key when read back on a host with a different culture.");
	}

	/// <summary>
	/// SAFETY and LIVENESS: the width bound refuses what a store cannot hold and admits what it can.
	/// </summary>
	/// <remarks>
	/// Both sides in one arm because the boundary is the property: at the limit the identity is a key, one
	/// character past it there is none. Truncating instead would produce a key two different messages can
	/// share, which is the collision above arriving by a different route.
	/// </remarks>
	[Fact]
	public async Task RefuseAnIdentityWiderThanAStoreCanHoldRatherThanShortenIt()
	{
		var atTheLimit = new string('a', 255);
		var pastTheLimit = new string('b', 256);

		var admitted = await DispatchAsync(
				() => new MessageContext(),
				new ProbeOpaquelyIdentifiedCommand { MessageId = atTheLimit })
			.ConfigureAwait(false);

		admitted.KeysAsked.ShouldBe(
			[atTheLimit],
			"an identity the store can hold must still be a key. A bound that refuses the limit itself "
			+ "would silently stop deduplicating the widest legitimate identities.");

		var refused = await DispatchAsync(
				() => new MessageContext(),
				new ProbeOpaquelyIdentifiedCommand { MessageId = pastTheLimit })
			.ConfigureAwait(false);

		refused.KeysAsked.ShouldBeEmpty(
			"an identity wider than the key column must yield NO key. Shortening it to fit produces a "
			+ "key another message could also produce, so the other message would be suppressed as a "
			+ "duplicate of this one.");
		refused.HandlerInvocations.ShouldBe(1, "the message still has to be handled, undeduplicated.");
	}

	/// <summary>
	/// SAFETY: an identifier a context does not attest the provenance of is not an identity.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="MessageEnvelope" /> is a shipped, consumer-constructible
	/// <see cref="IMessageContext" /> whose constructor mints an identifier into its
	/// <c>MessageId</c>. It states no provenance, so it answers the interface's default — not
	/// consumer-assigned — and its identifier must not become a deduplication key. Reading it as one
	/// presents a PER-DELIVERY value as the message's identity: every redelivery resolves a different
	/// key, no duplicate is ever detected, and the handler runs again while the dispatch reports success.
	/// </para>
	/// <para>
	/// The two deliveries here are of ONE message, so a correct resolver either resolves the same key
	/// twice or resolves none. It cannot resolve two different ones.
	/// </para>
	/// <para>
	/// Non-vacuity: change the interface's default to report an assigned identifier, or drop the check in
	/// the resolver, and this arm goes RED with two distinct keys.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task NotUseAnIdentifierFromAContextThatDoesNotAttestItsProvenance()
	{
		var message = new ProbeCommand();

		var outcome = await DispatchAsync(() => new MessageEnvelope(), message, message)
			.ConfigureAwait(false);

		outcome.KeysAsked.ShouldBeEmpty(
			"the only candidate was an identifier the context minted in its own constructor, which "
			+ "describes this delivery rather than this message. It must never reach the store as a "
			+ "deduplication key.");
	}

	/// <summary>
	/// LIVENESS: a producer-assigned identifier on the wire envelope IS a deduplication identity.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The arm above refuses the identifier <see cref="MessageEnvelope" /> invents for itself. This one
	/// is its other half, and it is the half a fix can silently drop: the envelope's <c>MessageId</c> is
	/// a settable property, so a producer can state the message's real identity on it, and that value
	/// must still be keyed. Refusing both cases makes the type undeduplicatable — which passes the arm
	/// above, because an envelope that is never keyed never keys a per-delivery value either.
	/// </para>
	/// <para>
	/// Distinguishing the two is the whole point of the provenance bit: before it existed, the invented
	/// identifier and the assigned one were the same string to any reader, so trusting one meant
	/// trusting both and refusing one meant refusing both.
	/// </para>
	/// <para>
	/// Non-vacuity: drop the flag assignment from the envelope's <c>MessageId</c> setter — so the
	/// envelope reports no producer identity whatever a producer assigns — and this arm goes RED with no
	/// key asked about at all.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task UseAProducerAssignedIdentifierOnTheWireEnvelope()
	{
		const string ProducerIdentity = "zz-producer-assigned-envelope-id";
		var message = new ProbeCommand();

		var outcome = await DispatchAsync(
				() => new MessageEnvelope { MessageId = ProducerIdentity },
				message,
				message)
			.ConfigureAwait(false);

		outcome.KeysAsked[0].ShouldBe(
			ProducerIdentity,
			"a producer stated this message's identity on the envelope, so it must be the deduplication "
			+ "key. Resolving nothing here leaves the envelope undeduplicatable on every route, since "
			+ "it implements no envelope-identity contract and nothing places it in Items.");

		outcome.HandlerInvocations.ShouldBe(
			1,
			"one message delivered twice, so the redelivery must be deduplicated rather than handled "
			+ "again.");
	}

	/// <summary>
	/// LIVENESS: a context that DOES attest its identifier is trusted, whatever type it is.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The other side of the provenance guard. Without it, the arm above is satisfied by a resolver that
	/// ignores the attestation entirely and refuses every context — which would remove deduplication
	/// from every consumer whose context is their own type while every safety arm stayed green.
	/// </para>
	/// <para>
	/// The fixture implements <see cref="IMessageContext" /> DIRECTLY and inherits no first-party base,
	/// which is load-bearing: exercising this through the framework's own context class would re-test
	/// that class rather than the interface's contract, and would pass even if the resolver read the
	/// concrete type instead of the interface member.
	/// </para>
	/// <para>
	/// Non-vacuity: have the resolver read the framework's concrete context type rather than the
	/// interface member and this arm goes RED, because this fixture is not that type.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task UseAnIdentifierFromACustomContextThatDoesAttestIt()
	{
		const string ProducerIdentity = "zz-attested-producer-identity";
		var message = new ProbeCommand();

		var outcome = await DispatchAsync(
				() => new AttestingContext { MessageId = ProducerIdentity },
				message,
				message)
			.ConfigureAwait(false);

		outcome.KeysAsked[0].ShouldBe(ProducerIdentity);
		outcome.HandlerInvocations.ShouldBe(
			1,
			"a context that states its identifier was supplied by a producer must be trusted, so the "
			+ "redelivery is deduplicated. Refusing every context deduplicates nothing.");
	}

	/// <summary>
	/// LIVENESS: a context that is not the concrete type can still supply an identity, through Items.
	/// </summary>
	/// <remarks>
	/// An identity stated in <c>Items</c> outranks the context's own identifier and carries one
	/// unambiguous meaning, so it is the route that holds whatever type the context is. This arm exists
	/// because the ranking above it is only worth having if the higher-ranked route actually works.
	/// </remarks>
	[Fact]
	public async Task StillDeduplicateWhenACustomContextSuppliesTheIdentityThroughItems()
	{
		const string ProducerIdentity = "zz-producer-supplied-identity";
		var message = new ProbeCommand();

		var outcome = await DispatchAsync(
				() =>
				{
					var context = new MessageEnvelope();
					context.SetItem("MessageId", ProducerIdentity);
					return context;
				},
				message,
				message)
			.ConfigureAwait(false);

		outcome.KeysAsked[0].ShouldBe(ProducerIdentity);
		outcome.HandlerInvocations.ShouldBe(
			1,
			"an identity stated unambiguously in Items must still deduplicate a redelivery, whatever "
			+ "type the context is.");
	}

	/// <summary>
	/// Dispatches each message through the middleware against a store that claims first-writer-wins, and
	/// reports the keys the store was asked about and how many times the handler ran.
	/// </summary>
	/// <remarks>
	/// One store across all deliveries is what makes suppression observable: a fresh store per delivery
	/// admits every one of them, so a colliding key and a correct key look identical. The handler count
	/// is the consumer-visible fact — the middleware reaches the handler when it admits a message AND
	/// when it cannot key one, and never when a claim is refused.
	/// </remarks>
	private static async Task<DispatchOutcome> DispatchAsync(
		Func<IMessageContext> contextFactory,
		params IDispatchMessage[] messages)
	{
		var keysAsked = new List<string>();
		var claimed = new HashSet<string>(StringComparer.Ordinal);
		var handlerInvocations = 0;

		var store = A.Fake<IInboxStore>(o => o.Implements<IClaimableInboxStore>());
		_ = A.CallTo(() => ((IClaimableInboxStore)store).TryClaimAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.ReturnsLazily((string id, string _, CancellationToken _) =>
			{
				keysAsked.Add(id);
				return new ValueTask<bool>(claimed.Add(id));
			});

		var middleware = new InboxMiddleware(
			Options.Create(new InboxConfigurationOptions { Enabled = true }),
			store,
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()),
			meterFactory: null);

		foreach (var message in messages)
		{
			var context = contextFactory();

			_ = await middleware
				.InvokeAsync(
					message,
					context,
					(_, _, _) =>
					{
						handlerInvocations++;
						return new ValueTask<IMessageResult>(MessageResult.Success());
					},
					CancellationToken.None)
				.ConfigureAwait(false);

			if (context is IDisposable disposable)
			{
				disposable.Dispose();
			}
		}

		return new DispatchOutcome(keysAsked, handlerInvocations);
	}

	private sealed record DispatchOutcome(List<string> KeysAsked, int HandlerInvocations);

	// Reaches the reflective MessageId lookup carrying an UNTYPED identity, which is the seam these arms
	// bind. A string-typed property cannot reach the conversion's non-string arms at all.
	private sealed record ProbeOpaquelyIdentifiedCommand : IDispatchMessage
	{
		public object MessageId { get; init; } = new();
	}

	private sealed record ProbeCommand : IDispatchMessage;

	// Implements IMessageContext from scratch, inheriting no first-party base, and attests that its
	// identifier was supplied rather than minted. A fixture built on the framework's own context class
	// would re-test that class instead of the interface's contract.
	private sealed class AttestingContext : IMessageContext
	{
		public string? MessageId { get; set; }

		public bool MessageIdWasAssigned => true;

		public string? CorrelationId { get; set; }

		public string? CausationId { get; set; }

		public IDispatchMessage? Message { get; set; }

		public IServiceProvider RequestServices { get; set; } = EmptyServiceProvider.Instance;

		public IDictionary<string, object> Items { get; } = new Dictionary<string, object>(StringComparer.Ordinal);

		public IDictionary<Type, object> Features { get; } = new Dictionary<Type, object>();

		private sealed class EmptyServiceProvider : IServiceProvider
		{
			internal static readonly EmptyServiceProvider Instance = new();

			public object? GetService(Type serviceType) => null;
		}
	}

	// Deliberately does NOT override ToString: two distinct instances therefore render the same type
	// name, which is the collision the headline arm is built on.
	private sealed class OpaqueIdentity(string discriminator)
	{
		internal string Discriminator { get; } = discriminator;
	}
}
