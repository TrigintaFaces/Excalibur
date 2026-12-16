// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Elastic.Clients.Elasticsearch;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Serialization;
using Excalibur.Inbox.DynamoDb;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Inbox.Firestore;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.InboxProtocol;

/// <summary>
/// The standard full-inbox path must select the self-expiring lease protocol only for stores that
/// actually implement it, and must select it for every shipped store that does.
/// </summary>
/// <remarks>
/// <para>
/// The crash is now structurally unreachable — the lease protocol lives on its own interface, so a store
/// that does not implement it has no lease method to call. What remains reachable, and is what these
/// facts bind, is the middleware selecting the lease branch for a store that cannot serve it.
/// </para>
/// <para>
/// The stores are constructed offline. No provider infrastructure is required: the facts assert which
/// protocol a store offers and which branch the middleware takes, never a round-trip.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class LeaseClaimProtocolSupportShould : UnitTestBase
{
	// Rows carry the provider NAME only, and the store is constructed inside the fact. A store is not
	// serializable, so a theory keyed on one collapses to a single unnamed row in the runner instead of
	// one row per provider -- and a provider that stopped being covered would not show in the results.
	private static readonly Dictionary<string, Func<IInboxStore>> StoreFactories = new(StringComparer.Ordinal)
	{
		{ "DynamoDb", CreateDynamoDbStore },
		{ "Elasticsearch", CreateElasticsearchStore },
		{ "Firestore", CreateFirestoreStore },
	};

	public static TheoryData<string> DocumentStores() => [.. StoreFactories.Keys];

	/// <summary>
	/// These three stores once offered only the caller-governed claim, which never expires, so an entry
	/// left in flight by a crashed holder was refused forever. They now offer the self-expiring lease, and
	/// the middleware reaches them through it; the real-infrastructure arms prove the lease behaviour.
	/// </summary>
	[Theory]
	[MemberData(nameof(DocumentStores))]
	public void OfferTheLeaseProtocol(string provider)
	{
		var store = StoreFactories[provider]();
		store.ShouldBeAssignableTo<IClaimableInboxStore>(
			$"{provider} still offers the caller-governed claim.");

		store.ShouldBeAssignableTo<ILeasedInboxStore>(
			$"{provider} must offer the lease protocol: without it a crashed holder's entry is never re-admitted.");
	}

	/// <summary>
	/// A store offering the claim protocol and no lease must be driven down the non-lease path.
	/// </summary>
	[Fact]
	public async Task NotTakeTheLeasePath_ForAClaimOnlyStore()
	{
		var store = new ClaimOnlyStore();

		_ = await ProcessOneMessageAsync(store).ConfigureAwait(false);

		store.LeaseAttempted.ShouldBeFalse(
			"a store with no lease path must never be asked for a lease.");
	}

	/// <summary>
	/// The gate reads the effective capability, not the declared interface. A decorator declares the
	/// capability interfaces so it can forward them, so a type check alone passes for a decorator whose
	/// inner store cannot serve the protocol — and the forward then fails at the first message.
	/// </summary>
	[Fact]
	public async Task NotTakeTheLeasePath_ForADeclaredLeaseOverANonLeasingInner()
	{
		var store = new LeaseDeclaringStore(effectivelyLeased: false);

		_ = await ProcessOneMessageAsync(store).ConfigureAwait(false);

		store.LeaseAttempted.ShouldBeFalse(
			"the store declares ILeasedInboxStore but reports SupportsLeasedClaim false, so the effective "
			+ "capability is absent. Gating on the declared interface alone selects it and forwards a "
			+ "lease into a store that cannot serve one.");
	}

	/// <summary>
	/// The liveness half: a store that genuinely leases MUST still be driven down the lease path, so the
	/// facts above cannot be satisfied by a gate that simply never selects a lease.
	/// </summary>
	[Fact]
	public async Task TakeTheLeasePath_ForAGenuinelyLeasingStore()
	{
		var store = new LeaseDeclaringStore(effectivelyLeased: true);

		_ = await ProcessOneMessageAsync(store).ConfigureAwait(false);

		store.LeaseAttempted.ShouldBeTrue(
			"a store that reports the lease capability must be admitted through the single atomic "
			+ "lease acquisition, not the check-then-act fallback.");
	}

	private static async Task<IMessageResult> ProcessOneMessageAsync(IInboxStore store)
	{
		var middleware = new InboxMiddleware(
			Options.Create(new InboxConfigurationOptions { Enabled = true }),
			store,
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.Items).Returns(new Dictionary<string, object>(StringComparer.Ordinal));
		_ = A.CallTo(() => context.Features).Returns(new Dictionary<Type, object>());
		// The identifier is deliberate setup, so the fixture must also say it was SUPPLIED rather than
		// minted. A context that states no provenance offers no deduplication identity, which would make
		// the message unkeyable and bypass the inbox before any store protocol is selected -- so both
		// arms would read LeaseAttempted false and the safety arm would pass for the wrong reason.
		_ = A.CallTo(() => context.MessageId).Returns("lease-protocol-msg");
		_ = A.CallTo(() => context.MessageIdWasAssigned).Returns(true);

		return await middleware
			.InvokeAsync(A.Fake<IDispatchMessage>(), context, (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
				CancellationToken.None)
			.ConfigureAwait(false);
	}

	private static DynamoDbInboxStore CreateDynamoDbStore() =>
		new(
			Options.Create(new DynamoDbInboxOptions
			{
				TableName = "inbox",
				Connection = { ServiceUrl = "http://localhost:8000" },
			}),
			NullLogger<DynamoDbInboxStore>.Instance,
			UntenantedContext.Instance);

	private static ElasticsearchInboxStore CreateElasticsearchStore() =>
		new(
			new ElasticsearchClient(new Uri("http://localhost:9200")),
			Options.Create(new ElasticsearchInboxOptions()),
			NullLogger<ElasticsearchInboxStore>.Instance,
			UntenantedContext.Instance);

	private static FirestoreInboxStore CreateFirestoreStore() =>
		new(
			Options.Create(new FirestoreInboxOptions
			{
				ProjectId = "excalibur-repro",
				CollectionName = "inbox",
			}),
			NullLogger<FirestoreInboxStore>.Instance,
			UntenantedContext.Instance);
}
