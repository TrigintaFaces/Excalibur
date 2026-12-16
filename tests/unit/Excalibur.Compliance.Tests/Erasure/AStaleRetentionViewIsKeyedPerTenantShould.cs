// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Erasure;

/// <summary>
/// Binds the TENANT AXIS of the staleness predicate: that a declaration belonging to one tenant can
/// neither satisfy nor provoke another tenant's refusal.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is a separate file from the containment arms.</b> The sibling arms bind the SET
/// relationship — what happens when the record holds a type the instance lacks — and they all pass a
/// null tenant, which <see cref="ErasureRetentionStalenessGate.TenantKeyOf"/> folds onto the untenanted
/// sentinel. Every key in those fixtures therefore agrees by construction, so the tenant term in the
/// predicate is NOT load-bearing in any of them: deleting it leaves all eight green. These arms exist
/// to make that term load-bearing.
/// </para>
/// <para>
/// <b>The fake ledger here HONOURS THE KEY IT IS HANDED, and that is the whole point.</b> A fake that
/// returns its rows for every tenant silently discharges a provider obligation on production's behalf —
/// the contract requires the slice be filtered to the requesting tenant
/// (<c>IErasureRetentionDeclarationLedger.ListDeclaredRetentionsAsync</c>), and the gate does NOT
/// re-verify that filter: its <c>missing</c> computation is a pure type-name set difference with no
/// tenant term. So an unconformant fake makes a wrong read key invisible, which is how a suite can be
/// green while the production read is keyed on the wrong value entirely.
/// </para>
/// <para>
/// <b>Mutants these arms are written against.</b> Deleting the tenant filter on the HELD set makes
/// <see cref="WithholdWhenAnotherTenantsRecordHoldsATypeThisInstanceDoesNotDeclareForThatTenant"/> go
/// red while the sibling containment arms stay green, because those fixtures hold a single declaration
/// and the filter cannot change a one-element set. Making the fake ignore its key makes
/// <see cref="ProceedWhenThisTenantsRecordIsCurrentEvenWhileAnotherTenantIsBehind"/> red.
/// </para>
/// </remarks>
public sealed class AStaleRetentionViewIsKeyedPerTenantShould
{
	private const string Acme = "acme";
	private const string Beta = "beta";
	private const string SalesRecord = "SalesRecord";
	private const string TaxFiling = "TaxFiling";

	/// <summary>
	/// A declaration recorded for ANOTHER tenant must not satisfy this tenant's containment check.
	/// </summary>
	/// <remarks>
	/// The instance declares SalesRecord for acme only. The record holds SalesRecord for beta, live. An
	/// erasure at beta must WITHHOLD: the deployment-wide record holds a live declaration for beta that
	/// this instance's own registry does not hold for beta, which is the guarantee verbatim. Without the
	/// tenant filter on the held set, acme's declaration answers beta's question and the erasure
	/// proceeds — destroying a key covering a type beta declared retained.
	/// </remarks>
	[Fact]
	public async Task WithholdWhenAnotherTenantsRecordHoldsATypeThisInstanceDoesNotDeclareForThatTenant()
	{
		var gate = new ErasureRetentionStalenessGate(
			RegistryDeclaring((Acme, SalesRecord)),
			KeyedRecord.Holding((Beta, SalesRecord)),
			NullLogger.Instance);

		var refusal = await gate.DescribeRefusalAsync(
				KeyedTenantPartition.Scoped(Beta), TestContext.Current.CancellationToken)
			.ConfigureAwait(false);

		refusal.Outcome.ShouldBe(
			RetentionViewOutcome.WithholdStale,
			"beta's record holds a live SalesRecord declaration this instance does not hold FOR BETA, so " +
			"the destruction must be withheld. Reading acme's declaration as beta's is the cross-tenant " +
			"failure this arm exists to detect.");
	}

	/// <summary>
	/// This tenant proceeding must not be blocked by another tenant's record being ahead of us.
	/// </summary>
	/// <remarks>
	/// The liveness half, and it is what keeps the arm above from being satisfied by a gate that refuses
	/// everything. The instance declares SalesRecord for acme; the record holds SalesRecord for acme AND
	/// TaxFiling for beta. An erasure at acme must PROCEED: beta's extra declaration is outside acme's
	/// slice and says nothing about acme. A gate that ignored the tenant term on the RECORDED set would
	/// see TaxFiling as missing and refuse.
	/// </remarks>
	[Fact]
	public async Task ProceedWhenThisTenantsRecordIsCurrentEvenWhileAnotherTenantIsBehind()
	{
		var gate = new ErasureRetentionStalenessGate(
			RegistryDeclaring((Acme, SalesRecord)),
			KeyedRecord.Holding((Acme, SalesRecord), (Beta, TaxFiling)),
			NullLogger.Instance);

		var refusal = await gate.DescribeRefusalAsync(
				KeyedTenantPartition.Scoped(Acme), TestContext.Current.CancellationToken)
			.ConfigureAwait(false);

		refusal.MayProceed.ShouldBeTrue(
			"acme's slice is current. beta being behind is beta's problem and must not withhold acme's " +
			"erasure, or one tenant's lagging deploy halts every other tenant's right to erasure.");
	}

	/// <summary>
	/// The untenanted sentinel is a tenant like any other and must not match a scoped partition.
	/// </summary>
	/// <remarks>
	/// A single-tenant deployment writes <see cref="KeyedTenantPartition.Untenanted"/>, whose term is a
	/// real value rather than a wildcard. This arm binds that: a record holding a declaration under the
	/// sentinel must not satisfy a scoped tenant's check, and must not be read as absent either.
	/// </remarks>
	[Fact]
	public async Task TreatTheUntenantedSentinelAsATenantRatherThanAWildcard()
	{
		var sentinel = KeyedTenantPartition.Untenanted.TenantId;

		var gate = new ErasureRetentionStalenessGate(
			RegistryDeclaring((sentinel, SalesRecord)),
			KeyedRecord.Holding((Acme, SalesRecord)),
			NullLogger.Instance);

		var refusal = await gate.DescribeRefusalAsync(
				KeyedTenantPartition.Scoped(Acme), TestContext.Current.CancellationToken)
			.ConfigureAwait(false);

		refusal.Outcome.ShouldBe(
			RetentionViewOutcome.WithholdStale,
			"the sentinel declaration is held for the untenanted partition, not for acme, so acme's " +
			"record holds a declaration this instance does not hold for acme.");
	}

	/// <summary>A registry whose declarations carry the tenant each was declared for.</summary>
	private static ErasureRetentionRegistry RegistryDeclaring(params (string Tenant, string AggregateType)[] declarations)
	{
		var options = new AggregateRetentionOptions();
		foreach (var (tenant, aggregateType) in declarations)
		{
			options.Aggregates.Add(new ErasureRetention
			{
				AggregateType = aggregateType,
				Tenant = string.Equals(tenant, KeyedTenantPartition.Untenanted.TenantId, StringComparison.Ordinal)
					? KeyedTenantPartition.Untenanted
					: KeyedTenantPartition.Scoped(tenant),
				Basis = LegalHoldBasis.LegalObligation,
				Justification = "statutory record-keeping",
				RetentionPeriod = TimeSpan.FromDays(3650),
			});
		}

		return new ErasureRetentionRegistry(Options.Create(options));
	}

	/// <summary>
	/// A record that FILTERS to the requesting tenant, as the ledger contract requires of a provider.
	/// </summary>
	/// <remarks>
	/// A fake that returned every row regardless of the key would discharge the provider's filtering
	/// obligation on production's behalf, and the gate does not re-verify it — so the read key could be
	/// wrong and no arm here could see it.
	/// </remarks>
	private sealed class KeyedRecord : IErasureRetentionDeclarationLedger
	{
		private readonly List<RecordedRetentionDeclaration> _rows = [];

		public static KeyedRecord Holding(params (string Tenant, string AggregateType)[] live)
		{
			var record = new KeyedRecord();
			foreach (var (tenant, aggregateType) in live)
			{
				record._rows.Add(new RecordedRetentionDeclaration(
					new DeclaredRetentionKey(tenant, aggregateType), IsWithdrawn: false));
			}

			return record;
		}

		public Task RecordDeclaredRetentionsAsync(
			IReadOnlyCollection<DeclaredRetentionKey> declarations,
			CancellationToken cancellationToken) => Task.CompletedTask;

		public Task<IReadOnlyCollection<RecordedRetentionDeclaration>> ListDeclaredRetentionsAsync(
			string tenantId,
			CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyCollection<RecordedRetentionDeclaration>>(
				[.. _rows.Where(r => string.Equals(r.Declaration.TenantId, tenantId, StringComparison.Ordinal))]);
	}
}
