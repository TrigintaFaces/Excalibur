// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.InboxProtocol;

/// <summary>
/// Binds every TERM of the deduplication key, in both admission modes.
/// </summary>
/// <remarks>
/// <para>
/// The sibling suite <c>ADeduplicationKeyIsAPropertyOfTheMessageShould</c> binds which <em>message
/// identifier</em> the key is built from. It says nothing about the other two terms, and that is the gap
/// these arms close: light mode composed its entire key as a fixed prefix plus the bare message id, so
/// neither the message's own name nor the tenant reached the key at all.
/// </para>
/// <para>
/// Both omissions are silent and both drop a message on the SUCCESS path. A message id is chosen by the
/// PRODUCER and is unique only within the issuing system, so two different message types, and two
/// different tenants, routinely present distinct messages under one id. The second one claims nothing,
/// reads as already completed, and is acknowledged — which lets the transport delete a message no handler
/// ever saw.
/// </para>
/// <para>
/// The arms observe the key BEHAVIOURALLY — the string the middleware actually claims — rather than
/// calling the private composer, so they bind what a consumer gets rather than how it is spelled.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Inbox")]
public sealed class TheInboxDedupKeyCarriesEveryTermShould
{
	private const string SharedMessageId = "zz-producer-chosen-id-1";

	/// <summary>
	/// SAFETY (K1, light mode): two distinct message TYPES sharing one producer-chosen id must not
	/// render one key.
	/// </summary>
	/// <remarks>
	/// Non-vacuity: drop the message-name term from the composition in
	/// <c>InboxMiddleware.ComposeLightModeClaimKey</c> and this arm goes RED, because both types then
	/// render the same key and the second message is suppressed as a duplicate it is not.
	/// </remarks>
	[Fact]
	public async Task NotCollapseTwoMessageTypesThatShareAProducerChosenId_InLightMode()
	{
		var first = await LightModeKeyAsync(new NamedProbe { EventId = SharedMessageId }).ConfigureAwait(false);
		var second = await LightModeKeyAsync(new OtherNamedProbe { EventId = SharedMessageId }).ConfigureAwait(false);

		first.ShouldNotBeNull();
		second.ShouldNotBe(
			first,
			"a message id is the producer's and is unique only within the issuing system, so two message "
			+ "types sharing one id are two different messages. Collapsing them acknowledges the second "
			+ "without running a handler.");
	}

	/// <summary>
	/// SAFETY (T1, light mode): two tenants presenting one producer-chosen id must not render one key.
	/// </summary>
	/// <remarks>
	/// Non-vacuity: drop the tenant term from the composition and this arm goes RED — tenant B's message
	/// is then acknowledged and discarded because tenant A used that id first.
	/// </remarks>
	[Fact]
	public async Task NotCollapseTwoTenantsThatShareAProducerChosenId_InLightMode()
	{
		var message = new NamedProbe { EventId = SharedMessageId };

		var tenantA = await LightModeKeyAsync(message, tenant: "tenant-a").ConfigureAwait(false);
		var tenantB = await LightModeKeyAsync(message, tenant: "tenant-b").ConfigureAwait(false);

		tenantA.ShouldNotBeNull();
		tenantB.ShouldNotBe(
			tenantA,
			"two tenants sharing a message id must never deduplicate against each other; the loser's "
			+ "message is dropped on the success path and nothing reports it.");
	}

	/// <summary>
	/// LIVENESS (J1a, light mode): two deliveries of ONE message still render the SAME key.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the arm the two above are satisfied without. A composer that mixed anything per-delivery
	/// into the key — a minted context id, a timestamp, a counter — would make every pair of keys differ
	/// and pass both safety arms while deduplicating nothing at all.
	/// </para>
	/// <para>
	/// Non-vacuity: add any per-delivery value to the composition and this arm goes RED while the two
	/// safety arms stay green.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task ResolveOneKeyForTwoDeliveriesOfOneMessage_InLightMode()
	{
		var message = new NamedProbe { EventId = SharedMessageId };

		var first = await LightModeKeyAsync(message, tenant: "tenant-a").ConfigureAwait(false);
		var second = await LightModeKeyAsync(message, tenant: "tenant-a").ConfigureAwait(false);

		first.ShouldNotBeNull();
		second.ShouldBe(first);
	}

	/// <summary>
	/// SAFETY (J1a): the key's name term is the DECLARED message name, never the CLR type name.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A CLR type name embeds the namespace and the assembly, so moving the type or renaming the class
	/// changes the key of every message in flight: a message handled before a deployment and redelivered
	/// after it misses its own entry and runs again. The declared name is chosen once by the consumer and
	/// survives a refactor, which is why every other stored identity in the framework — the event store's
	/// type names, the CloudEvents <c>type</c> attribute — already keys on it.
	/// </para>
	/// <para>
	/// Non-vacuity: restore <c>messageType.FullName</c> as the name term and this arm goes RED in both
	/// modes.
	/// </para>
	/// </remarks>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task KeyOnTheDeclaredMessageNameRatherThanTheClrTypeName(bool lightMode)
	{
		var message = new NamedProbe { EventId = SharedMessageId };

		var key = lightMode
			? await LightModeKeyAsync(message).ConfigureAwait(false)
			: await FullModeHandlerTermAsync(message).ConfigureAwait(false);

		key.ShouldNotBeNull();
		key.ShouldContain(
			NamedProbeName,
			Case.Sensitive,
			"the name term must be the name the message DECLARES, so that it survives a namespace move.");
		key.ShouldNotContain(
			typeof(NamedProbe).FullName!,
			Case.Sensitive,
			"a CLR type name embeds the namespace and the assembly, so a refactor would re-open the "
			+ "duplicate window for every message of this type that is in flight.");
	}

	/// <summary>
	/// SAFETY (K1): the declared-name and undeclared-name regimes can never collide.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A message declaring no name must still get a key, so the name term falls back to the CLR type
	/// name — which puts TWO regimes in one key space. A declared name is permitted to contain dots
	/// (<c>Contoso.Sales.CustomerCreated</c> is the documented good name), so a declared name can be
	/// spelled exactly like another type's fully-qualified name. Under a bare <c>?? type.FullName</c>
	/// fallback those two render one key, and the second message is dropped as a duplicate it is not.
	/// </para>
	/// <para>
	/// The two regimes are kept disjoint STRUCTURALLY rather than by inspection: the fallback always
	/// carries the assembly after a comma and a space, and the accepted shape of a declared name admits
	/// neither a comma nor a space. So a collision is not merely unlikely, it is inexpressible.
	/// </para>
	/// <para>
	/// Non-vacuity: spell the fallback as a bare <c>type.FullName</c> and this arm goes RED, because the
	/// declaring type and the type it impersonates then render one key.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task NotCollideADeclaredNameWithAnotherTypesClrName()
	{
		// ImpersonatingProbe DECLARES the name that UndeclaredProbe's CLR full name already has.
		MessageNameHelper.GetDeclaredName(typeof(ImpersonatingProbe)).ShouldBe(
			typeof(UndeclaredProbe).FullName,
			"the fixture is only load-bearing while the declared name and the CLR name are the same "
			+ "string; if this assertion fails the arm below has stopped discriminating.");
		MessageNameHelper.GetDeclaredName(typeof(UndeclaredProbe)).ShouldBeNull();

		var declaring = await LightModeKeyAsync(new ImpersonatingProbe { EventId = SharedMessageId })
			.ConfigureAwait(false);
		var undeclared = await LightModeKeyAsync(new UndeclaredProbe { EventId = SharedMessageId })
			.ConfigureAwait(false);

		declaring.ShouldNotBeNull();
		undeclared.ShouldNotBe(
			declaring,
			"a declared name may be spelled like another type's CLR name, so the undeclared regime must "
			+ "be structurally separable from the declared one rather than merely unlikely to clash.");
	}

	/// <summary>
	/// LIVENESS (J1b): a message declaring no name is still deduplicated.
	/// </summary>
	/// <remarks>
	/// The alternative — refusing to deduplicate a message the inbox cannot name — converts a weaker
	/// guarantee a consumer can see into a dropped message nobody can see, which is the direction this
	/// subsystem refuses. Non-vacuity: make the name term throw when no name is declared and this arm
	/// goes RED while every safety arm above stays green.
	/// </remarks>
	[Fact]
	public async Task StillDeduplicateAMessageThatDeclaresNoName()
	{
		var key = await LightModeKeyAsync(new UndeclaredProbe { EventId = SharedMessageId })
			.ConfigureAwait(false);

		key.ShouldNotBeNull(
			"a message with no declared name must still be claimed. Refusing it would trade a visible "
			+ "weaker guarantee for a silently dropped message.");
	}

	// ---- harness -------------------------------------------------------------------------------------

	private const string NamedProbeName = "zz.probe.named";
	private const string OtherNamedProbeName = "zz.probe.other";

	/// <summary>
	/// Runs one message through light mode and returns the claim key the middleware composed.
	/// </summary>
	private static async Task<string?> LightModeKeyAsync(IDispatchMessage message, string? tenant = null)
	{
		var deduplicator = new CapturingDeduplicator();

		var middleware = new InboxMiddleware(
			Options.Create(new InboxConfigurationOptions { Enabled = true }),
			deduplicator,
			NullLogger<InboxMiddleware>.Instance,
			// The helper's `tenant is null` means UNTENANTED, which is now expressed as the deployment
			// MODE rather than as an absent context: RequireTenant false yields Untenanted.TenantId,
			// which is exactly what a null context produced before. A tenant value means multi-tenant
			// mode, yielding FromContext(...) as before. The mapping is semantics-preserving in both
			// directions, which matters because this suite is what proves the term reaches the key.
			tenantContext: tenant is null ? UntenantedContext.Instance : new FixedTenantContext(tenant),
			tenantContextOptions: Options.Create(new TenantContextOptions { RequireTenant = tenant is not null }),
			meterFactory: null);

		_ = await middleware
			.InvokeAsync(
				message,
				new MessageContext(),
				(_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
				CancellationToken.None)
			.ConfigureAwait(false);

		return deduplicator.ClaimedKey;
	}

	/// <summary>
	/// Runs one message through full mode and returns the handler term the middleware presented to the
	/// store. Full mode keeps a composite column key, so the store — not the middleware — supplies the
	/// tenant; the term under test here is the name.
	/// </summary>
	private static async Task<string?> FullModeHandlerTermAsync(IDispatchMessage message)
	{
		string? handlerTerm = null;

		var store = A.Fake<IInboxStore>(o => o.Implements<IClaimableInboxStore>());
		_ = A.CallTo(() => ((IClaimableInboxStore)store).TryClaimAsync(A<string>._, A<string>._, A<CancellationToken>._))
			.Invokes((string _, string handler, CancellationToken _) => handlerTerm = handler)
			.Returns(new ValueTask<bool>(true));

		var middleware = new InboxMiddleware(
			Options.Create(new InboxConfigurationOptions { Enabled = true }),
			store,
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			UntenantedContext.Instance,
			Options.Create(new TenantContextOptions()));

		_ = await middleware
			.InvokeAsync(
				message,
				new MessageContext(),
				(_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
				CancellationToken.None)
			.ConfigureAwait(false);

		return handlerTerm;
	}

	// Records the key light mode claimed. A fake would do, but the claim/complete pair has to behave
	// consistently or the middleware's own duplicate branch answers instead of the claim branch.
	private sealed class CapturingDeduplicator : IInMemoryDeduplicator, IClaimableDeduplicator
	{
		internal string? ClaimedKey { get; private set; }

		public Task<LeaseToken?> TryClaimAsync(string messageId, TimeSpan expiry, CancellationToken cancellationToken)
		{
			ClaimedKey = messageId;
			return Task.FromResult<LeaseToken?>(new LeaseToken("zz-claim"));
		}

		public Task<bool> ReleaseAsync(string messageId, LeaseToken claim, CancellationToken cancellationToken) =>
			Task.FromResult(true);

		public Task<bool> CompleteAsync(string messageId, LeaseToken claim, CancellationToken cancellationToken) =>
			Task.FromResult(true);

		public Task<bool> IsCompletedAsync(string messageId, CancellationToken cancellationToken) =>
			Task.FromResult(false);

		public Task<bool> IsDuplicateAsync(string messageId, TimeSpan expiry, CancellationToken cancellationToken) =>
			Task.FromResult(false);

		public Task MarkProcessedAsync(string messageId, TimeSpan expiry, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public Task<int> CleanupExpiredEntriesAsync(CancellationToken cancellationToken) => Task.FromResult(0);

		public Task ClearAsync(CancellationToken cancellationToken) => Task.CompletedTask;

		public DeduplicationStatistics GetStatistics() => new();
	}

	private sealed class FixedTenantContext(string tenantId) : ITenantContext
	{
		public string? TenantId => tenantId;

		public bool HasTenant => true;
	}

	[MessageName(NamedProbeName)]
	private sealed record NamedProbe : DomainEvent;

	[MessageName(OtherNamedProbeName)]
	private sealed record OtherNamedProbe : DomainEvent;
}

// The two fixtures below are TOP-LEVEL deliberately. The collision they exist to construct needs one
// type's DECLARED name to equal another type's CLR full name, and a nested type's full name carries a
// '+' that the accepted shape of a declared name refuses — so a nested pair cannot express the
// collision at all, and the arm would pass for the wrong reason.

/// <summary>
/// Declares the name that <see cref="UndeclaredProbe"/>'s CLR full name already spells. A declared name
/// is allowed to contain dots, so this is a legal declaration rather than a contrivance.
/// </summary>
[MessageName("Excalibur.Data.Tests.InboxProtocol.UndeclaredProbe")]
internal sealed record ImpersonatingProbe : DomainEvent;

/// <summary>
/// Declares no name, so its key term falls back to its CLR name — the other half of the collision.
/// </summary>
internal sealed record UndeclaredProbe : DomainEvent;
