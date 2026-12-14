// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;

using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Soc2;

/// <summary>
/// In-memory implementation of <see cref="ISoc2ReportStore"/> for development and testing.
/// </summary>
/// <remarks>
/// <para>
/// This implementation stores all reports in memory and is NOT suitable for production use.
/// Data is lost when the application restarts.
/// </para>
/// <para>
/// Every read and write is confined to the caller's tenant, matching the sibling in-memory compliance
/// stores. A SOC 2 report is auditor-facing evidence its owner is required to retain, so a store that
/// scoped differently from the store it stands in for would let a consumer validate against one
/// isolation semantic and deploy onto another.
/// </para>
/// </remarks>
internal sealed class InMemorySoc2ReportStore : ISoc2ReportStore
{
	// The tenant term is part of the KEY, not merely a stored field: an identity-addressed read or delete
	// keyed on the report id alone resolves another tenant's row, and a delete destroys evidence its owner
	// is required to retain and will not know is gone.
	private readonly ConcurrentDictionary<(string TenantId, Guid ReportId), Soc2Report> _reports = new();
	private readonly ITenantContext _tenantContext;

	// Deployment MODE, read from TenantContextOptions.RequireTenant (set by AddMultiTenancy()). This is NOT
	// "is an ITenantContext present": the framework always registers a single-tenant default, so presence
	// would report every deployment as multi-tenant.
	private readonly bool _requireTenant;

	/// <summary>
	/// Initializes a new instance of the <see cref="InMemorySoc2ReportStore"/> class.
	/// </summary>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: the store resolves its partition from here in multi-tenant
	/// mode, and a single-tenant host receives the framework default context, so there is no state in
	/// which the partition is undecided.
	/// </param>
	/// <param name="tenantContextOptions">
	/// The tenant-context options. Its <see cref="TenantContextOptions.RequireTenant"/> (set by
	/// <c>AddMultiTenancy()</c>) selects the deployment mode. Required, and required for the reason the
	/// mode must not be inferred: an omitted binding would be indistinguishable from a deliberate
	/// declaration of single-tenancy, and the two get different data.
	/// </param>
	public InMemorySoc2ReportStore(
		ITenantContext tenantContext,
		IOptions<TenantContextOptions> tenantContextOptions)
	{
		ArgumentNullException.ThrowIfNull(tenantContext);
		ArgumentNullException.ThrowIfNull(tenantContextOptions);

		_tenantContext = tenantContext;
		_requireTenant = tenantContextOptions.Value.RequireTenant;
	}

	/// <summary>
	/// Gets the count of reports in the store that belong to the caller's tenant.
	/// </summary>
	/// <remarks>
	/// Scoped for the same reason every read is: an estate-wide count is an observation about other
	/// tenants' evidence, and this property reads as a store size to anyone who calls it.
	/// </remarks>
	public int ReportCount
	{
		get
		{
			var tenantTerm = CurrentTenantTerm;
			return _reports.Keys.Count(k => string.Equals(k.TenantId, tenantTerm, StringComparison.Ordinal));
		}
	}

	/// <summary>
	/// Resolves the tenant term every read and write of this store is confined to.
	/// </summary>
	/// <remarks>
	/// Resolved from ambient context per call rather than fixed at construction: the store is registered as
	/// a singleton and a construction-time capture would bind every caller to whichever tenant happened to
	/// be current when the container built it.
	/// </remarks>
	private string CurrentTenantTerm =>
		(_requireTenant ? KeyedTenantPartition.FromContext(_tenantContext) : KeyedTenantPartition.Untenanted)
			.TenantId;

	/// <inheritdoc />
	public Task SaveReportAsync(
		Soc2Report report,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(report);

		_reports[(CurrentTenantTerm, report.ReportId)] = report;
		return Task.CompletedTask;
	}

	/// <inheritdoc />
	public Task<Soc2Report?> GetReportAsync(
		Guid reportId,
		CancellationToken cancellationToken)
	{
		_ = _reports.TryGetValue((CurrentTenantTerm, reportId), out var report);
		return Task.FromResult(report);
	}

	/// <inheritdoc />
	public Task<IReadOnlyList<ReportSummary>> ListReportsAsync(
		ReportFilter filter,
		CancellationToken cancellationToken)
	{
		var query = ApplyFilters(ScopedReports(), filter);

		// Apply sort order
		query = filter.SortOrder switch
		{
			ReportSortOrder.GeneratedAtDescending => query.OrderByDescending(r => r.GeneratedAt),
			ReportSortOrder.GeneratedAtAscending => query.OrderBy(r => r.GeneratedAt),
			ReportSortOrder.PeriodEndDescending => query.OrderByDescending(r => r.PeriodEnd),
			ReportSortOrder.PeriodEndAscending => query.OrderBy(r => r.PeriodEnd),
			_ => query.OrderByDescending(r => r.GeneratedAt)
		};

		// Apply pagination
		if (filter.Skip.HasValue)
		{
			query = query.Skip(filter.Skip.Value);
		}

		if (filter.MaxResults.HasValue)
		{
			query = query.Take(filter.MaxResults.Value);
		}

		// Project to summaries
		var summaries = query.Select(ToSummary).ToList();

		return Task.FromResult<IReadOnlyList<ReportSummary>>(summaries);
	}

	/// <inheritdoc />
	public Task<bool> DeleteReportAsync(
		Guid reportId,
		CancellationToken cancellationToken)
	{
		return Task.FromResult(_reports.TryRemove((CurrentTenantTerm, reportId), out _));
	}

	/// <inheritdoc />
	public Task<int> GetReportCountAsync(
		ReportFilter filter,
		CancellationToken cancellationToken)
	{
		return Task.FromResult(ApplyFilters(ScopedReports(), filter).Count());
	}

	/// <summary>
	/// Clears the caller's tenant's reports from the store.
	/// </summary>
	public void Clear()
	{
		var tenantTerm = CurrentTenantTerm;
		foreach (var key in _reports.Keys.Where(
			k => string.Equals(k.TenantId, tenantTerm, StringComparison.Ordinal)).ToList())
		{
			_ = _reports.TryRemove(key, out _);
		}
	}

	/// <summary>
	/// The reports visible to the caller. Confinement is unconditional and happens before any
	/// caller-supplied filter, so <see cref="ReportFilter.TenantId"/> can only narrow within the ambient
	/// tenant and can never widen across tenants.
	/// </summary>
	private IEnumerable<Soc2Report> ScopedReports()
	{
		var tenantTerm = CurrentTenantTerm;
		return _reports
			.Where(kvp => string.Equals(kvp.Key.TenantId, tenantTerm, StringComparison.Ordinal))
			.Select(kvp => kvp.Value);
	}

	private static IEnumerable<Soc2Report> ApplyFilters(IEnumerable<Soc2Report> query, ReportFilter filter)
	{
		if (filter.ReportType.HasValue)
		{
			query = query.Where(r => r.ReportType == filter.ReportType.Value);
		}

		if (!string.IsNullOrEmpty(filter.TenantId))
		{
			query = query.Where(r => r.TenantId == filter.TenantId);
		}

		if (filter.GeneratedAfter.HasValue)
		{
			query = query.Where(r => r.GeneratedAt >= filter.GeneratedAfter.Value);
		}

		if (filter.GeneratedBefore.HasValue)
		{
			query = query.Where(r => r.GeneratedAt <= filter.GeneratedBefore.Value);
		}

		if (filter.PeriodStartAfter.HasValue)
		{
			query = query.Where(r => r.PeriodStart >= filter.PeriodStartAfter.Value);
		}

		if (filter.PeriodEndBefore.HasValue)
		{
			query = query.Where(r => r.PeriodEnd <= filter.PeriodEndBefore.Value);
		}

		if (filter.OverallLevel.HasValue)
		{
			query = query.Where(r => r.OverallLevel == filter.OverallLevel.Value);
		}

		return query;
	}

	private static ReportSummary ToSummary(Soc2Report report) =>
		new()
		{
			ReportId = report.ReportId,
			ReportType = report.ReportType,
			Title = report.Title,
			PeriodStart = report.PeriodStart,
			PeriodEnd = report.PeriodEnd,
			GeneratedAt = report.GeneratedAt,
			OverallLevel = report.OverallLevel,
			ExceptionCount = report.Exceptions.Count,
			CategoriesIncluded = report.CategoriesIncluded,
			TenantId = report.TenantId
		};
}
