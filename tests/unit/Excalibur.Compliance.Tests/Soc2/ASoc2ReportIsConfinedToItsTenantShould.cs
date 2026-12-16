// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Soc2;
using Excalibur.Dispatch;

using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Soc2;

/// <summary>
/// A SOC 2 report is auditor-facing evidence its owner is required to retain. The store is the only
/// <see cref="ISoc2ReportStore"/> in the framework, so there is no durable sibling whose correct
/// confinement a deployment could fall back on.
/// </summary>
/// <remarks>
/// <para>
/// Every safety arm here has a liveness twin in the same file. Without the twins a store that returned
/// nothing to anybody, or threw on every call, would satisfy the safety half completely.
/// </para>
/// <para>
/// The fixture is deliberately NOT a fresh store per tenant: both tenants share one store instance and
/// one ambient context that moves between them, which is the only arrangement in which a cross-tenant
/// read is expressible at all. A store-per-tenant fixture constructs the state where confined and
/// unconfined code agree.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ASoc2ReportIsConfinedToItsTenantShould
{
	private readonly MovingTenantContext _tenant = new();
	private readonly InMemorySoc2ReportStore _store;

	public ASoc2ReportIsConfinedToItsTenantShould() =>
		_store = new InMemorySoc2ReportStore(
			_tenant,
			Options.Create(new TenantContextOptions { RequireTenant = true }));

	[Fact]
	public async Task Not_resolve_another_tenants_report_by_its_identifier()
	{
		var reportId = await SaveFor("tenant-a").ConfigureAwait(false);

		_tenant.TenantId = "tenant-b";
		var read = await _store.GetReportAsync(reportId, CancellationToken.None).ConfigureAwait(false);

		read.ShouldBeNull();
	}

	[Fact]
	public async Task Still_resolve_the_owning_tenants_own_report_by_its_identifier()
	{
		var reportId = await SaveFor("tenant-a").ConfigureAwait(false);

		var read = await _store.GetReportAsync(reportId, CancellationToken.None).ConfigureAwait(false);

		read.ShouldNotBeNull();
		read.ReportId.ShouldBe(reportId);
	}

	[Fact]
	public async Task Not_delete_another_tenants_report_by_its_identifier()
	{
		var reportId = await SaveFor("tenant-a").ConfigureAwait(false);

		_tenant.TenantId = "tenant-b";
		var deleted = await _store.DeleteReportAsync(reportId, CancellationToken.None).ConfigureAwait(false);

		deleted.ShouldBeFalse();

		// The victim's evidence must still be there. Reporting false while removing the row would satisfy
		// the assertion above and still destroy the report.
		_tenant.TenantId = "tenant-a";
		var survivor = await _store.GetReportAsync(reportId, CancellationToken.None).ConfigureAwait(false);
		survivor.ShouldNotBeNull();
	}

	[Fact]
	public async Task Still_delete_the_owning_tenants_own_report()
	{
		var reportId = await SaveFor("tenant-a").ConfigureAwait(false);

		var deleted = await _store.DeleteReportAsync(reportId, CancellationToken.None).ConfigureAwait(false);

		deleted.ShouldBeTrue();
		(await _store.GetReportAsync(reportId, CancellationToken.None).ConfigureAwait(false)).ShouldBeNull();
	}

	[Fact]
	public async Task Not_list_another_tenants_reports_under_a_default_filter()
	{
		_ = await SaveFor("tenant-a").ConfigureAwait(false);

		_tenant.TenantId = "tenant-b";
		var listed = await _store.ListReportsAsync(new ReportFilter(), CancellationToken.None)
			.ConfigureAwait(false);

		listed.ShouldBeEmpty();
	}

	[Fact]
	public async Task Still_list_the_owning_tenants_own_reports_under_a_default_filter()
	{
		var reportId = await SaveFor("tenant-a").ConfigureAwait(false);

		var listed = await _store.ListReportsAsync(new ReportFilter(), CancellationToken.None)
			.ConfigureAwait(false);

		listed.Count.ShouldBe(1);
		listed[0].ReportId.ShouldBe(reportId);
	}

	[Fact]
	public async Task Not_let_a_caller_supplied_filter_widen_across_tenants()
	{
		// The filter names the OTHER tenant explicitly. A caller must not be able to reach across by
		// supplying someone else's term: the filter narrows within the ambient tenant, never widens.
		_ = await SaveFor("tenant-a").ConfigureAwait(false);

		_tenant.TenantId = "tenant-b";
		var filter = new ReportFilter { TenantId = "tenant-a" };

		var listed = await _store.ListReportsAsync(filter, CancellationToken.None).ConfigureAwait(false);
		var count = await _store.GetReportCountAsync(filter, CancellationToken.None).ConfigureAwait(false);

		listed.ShouldBeEmpty();
		count.ShouldBe(0);
	}

	[Fact]
	public async Task Not_count_another_tenants_reports_under_a_default_filter()
	{
		_ = await SaveFor("tenant-a").ConfigureAwait(false);

		_tenant.TenantId = "tenant-b";
		var count = await _store.GetReportCountAsync(new ReportFilter(), CancellationToken.None)
			.ConfigureAwait(false);

		count.ShouldBe(0);
	}

	[Fact]
	public async Task Still_count_the_owning_tenants_own_reports()
	{
		_ = await SaveFor("tenant-a").ConfigureAwait(false);

		var count = await _store.GetReportCountAsync(new ReportFilter(), CancellationToken.None)
			.ConfigureAwait(false);

		count.ShouldBe(1);
	}

	[Fact]
	public async Task Not_let_two_tenants_reports_collide_on_one_identifier()
	{
		// Two tenants legitimately holding the same report identifier must be two rows. Keyed on the
		// report id alone the second save overwrites the first, which is a silent loss of evidence.
		var reportId = Guid.NewGuid();

		_tenant.TenantId = "tenant-a";
		await _store.SaveReportAsync(CreateReport(reportId, "tenant-a"), CancellationToken.None)
			.ConfigureAwait(false);

		_tenant.TenantId = "tenant-b";
		await _store.SaveReportAsync(CreateReport(reportId, "tenant-b"), CancellationToken.None)
			.ConfigureAwait(false);

		_tenant.TenantId = "tenant-a";
		var aReport = await _store.GetReportAsync(reportId, CancellationToken.None).ConfigureAwait(false);
		aReport.ShouldNotBeNull();
		aReport.TenantId.ShouldBe("tenant-a");
	}

	private async Task<Guid> SaveFor(string tenantId)
	{
		_tenant.TenantId = tenantId;
		var report = CreateReport(Guid.NewGuid(), tenantId);
		await _store.SaveReportAsync(report, CancellationToken.None).ConfigureAwait(false);
		return report.ReportId;
	}

	private static Soc2Report CreateReport(Guid reportId, string tenantId) =>
		new()
		{
			ReportId = reportId,
			ReportType = Soc2ReportType.TypeII,
			Title = "Auditor evidence",
			PeriodStart = DateTimeOffset.UtcNow.AddDays(-30),
			PeriodEnd = DateTimeOffset.UtcNow,
			GeneratedAt = DateTimeOffset.UtcNow,
			OverallLevel = ComplianceLevel.FullyCompliant,
			ControlSections = [],
			Exceptions = [],
			CategoriesIncluded = [TrustServicesCategory.Security],
			TenantId = tenantId,
			System = new SystemDescription
			{
				Name = "Test System",
				Description = "Test system description",
				Services = ["TestService"],
				Infrastructure = ["TestInfra"],
				DataTypes = ["TestData"]
			}
		};

	/// <summary>An ambient tenant a test can move, standing in for a tenant resolver.</summary>
	private sealed class MovingTenantContext : ITenantContext
	{
		public string? TenantId { get; set; }

		public bool HasTenant => !string.IsNullOrEmpty(TenantId);
	}
}
