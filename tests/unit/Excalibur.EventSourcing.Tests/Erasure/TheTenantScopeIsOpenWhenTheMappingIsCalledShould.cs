// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Erasure;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.EventSourcing.Tests.Erasure;

/// <summary>
/// Pins that the data subject's tenant scope is already ambient when the consumer-implemented aggregate
/// mapping is invoked.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS MATTERS. <c>IAggregateDataSubjectMapping</c> is a contract a CONSUMER implements, and the
/// natural implementation resolves a data subject's aggregates by querying a store. If that store is
/// tenant-scoped — any of this framework's are — the implementation needs the scope open. Erasure runs
/// from a background scheduler with NO ambient tenant, so an implementation called before the scope was
/// established either failed closed with a tenant-required exception or resolved the wrong tenant.
/// </para>
/// <para>
/// WHAT THIS ARM BINDS. It does not assert an ordering of statements; it asserts the OBSERVABLE the
/// consumer actually depends on — the value of the ambient tenant at the moment their method runs. A fake
/// mapping records what it saw. That survives a refactor that moves the scope somewhere else entirely, as
/// long as the property still holds.
/// </para>
/// <para>
/// The liveness half is the second arm: the scope must carry the REQUEST's tenant, not merely be
/// non-empty. An implementation that opened a scope on some other value would satisfy a
/// "something is ambient" assertion and still resolve the wrong tenant's aggregates.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class TheTenantScopeIsOpenWhenTheMappingIsCalledShould
{
	private const string SubjectHash = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

	[Fact]
	public async Task HaveTheRequestsTenantAmbientWhenTheMappingRuns()
	{
		var mapping = new RecordingMapping();
		var contributor = NewContributor(mapping);

		await contributor.EraseAsync(
			new ErasureContributorContext
			{
				RequestId = Guid.NewGuid(),
				DataSubjectIdHash = SubjectHash,
				IdType = DataSubjectIdType.Email,
				TenantId = "tenant-alpha",
				TenantPartition = KeyedTenantPartition.Scoped("tenant-alpha"),
				Scope = ErasureScope.User,
			},
			CancellationToken.None);

		mapping.Called.ShouldBeTrue("the contributor must consult the mapping at all, or this arm proves nothing.");

		mapping.AmbientTenantWhenCalled.ShouldBe(
			"tenant-alpha",
			"the data subject's tenant must already be ambient when the consumer's mapping runs. A mapping "
			+ "that resolves aggregates by querying a tenant-scoped store cannot work otherwise: erasure "
			+ "runs from a background scheduler with no ambient tenant, so it would either fail closed with "
			+ "a tenant-required exception or resolve the wrong tenant's aggregates.");
	}

	[Fact]
	public async Task NotMerelyOpenSomeScopeButTheRequestsOwn()
	{
		// LIVENESS. The arm above is satisfied by opening a scope on any non-empty value. This one fails if
		// the scope carries anything other than the request's tenant -- which is the case that would
		// resolve another tenant's aggregates while looking correctly scoped.
		var mapping = new RecordingMapping();
		var contributor = NewContributor(mapping);

		await contributor.EraseAsync(
			new ErasureContributorContext
			{
				RequestId = Guid.NewGuid(),
				DataSubjectIdHash = SubjectHash,
				IdType = DataSubjectIdType.Email,
				TenantId = "tenant-beta",
				TenantPartition = KeyedTenantPartition.Scoped("tenant-beta"),
				Scope = ErasureScope.User,
			},
			CancellationToken.None);

		mapping.AmbientTenantWhenCalled.ShouldBe(
			"tenant-beta",
			"the ambient tenant must be the one the erasure request named, not a default and not another "
			+ "request's.");

		mapping.TenantIdArgument.ShouldBe(
			"tenant-beta",
			"and the parameter must agree with the ambient scope. If the two could differ, an "
			+ "implementation would have two sources of truth for one fact and no way to know which the "
			+ "framework meant.");
	}

	private static EventStoreErasureContributor NewContributor(IAggregateDataSubjectMapping mapping) =>
		new(
			A.Fake<IEventStoreErasure>(),
			mapping,
			NullLogger<EventStoreErasureContributor>.Instance,
			snapshotStore: null,
			serviceProvider: null,
			retentions: null);

	/// <summary>
	/// A consumer's mapping, hand-written rather than a mocking-library fake: it has to OBSERVE ambient
	/// state at the moment it is called, which a configured return value cannot do.
	/// </summary>
	private sealed class RecordingMapping : IAggregateDataSubjectMapping
	{
		public bool Called { get; private set; }

		public string? AmbientTenantWhenCalled { get; private set; }

		public string? TenantIdArgument { get; private set; }

		public Task<IReadOnlyList<AggregateReference>> GetAggregatesForDataSubjectAsync(
			string dataSubjectIdHash,
			string? tenantId,
			CancellationToken cancellationToken)
		{
			Called = true;
			AmbientTenantWhenCalled = TenantContextHolder.Current;
			TenantIdArgument = tenantId;

			// Empty on purpose: this arm is about what was ambient when the call happened, and returning
			// no aggregates lets the contributor take its early return without needing a real event store.
			return Task.FromResult<IReadOnlyList<AggregateReference>>([]);
		}
	}
}
