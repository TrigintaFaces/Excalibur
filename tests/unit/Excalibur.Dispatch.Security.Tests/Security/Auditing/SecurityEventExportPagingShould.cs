// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Security;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Security.Tests.Security.Auditing;

/// <summary>
/// A security event export reads as many pages of the audit store as it needs to fill the caller's limit, and
/// no more; and it keeps reading past pages the severity filter emptied.
/// </summary>
/// <remarks>
/// The defect: the export drained EVERY page into memory and only then applied the limit, so asking for fifty
/// rows over a wide range materialised the whole matching set. The first arm is red against that. The second
/// is its counterweight: stopping at the first page would bring back the short-page defect the drain was
/// written to fix. Resolved through the production registration, over a faked audit store.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class SecurityEventExportPagingShould
{
	[Fact]
	public async Task StopReadingOnceTheCallersLimitIsHeld()
	{
		var audit = new PagedAudit(Enumerable.Range(0, 10).Select(_ => Page(5, SecuritySeverity.Low)));

		var events = (await Export(audit).QueryEventsAsync(
			new SecurityEventQuery { MaxResults = 5 }, CancellationToken.None)).ToList();

		events.Count.ShouldBe(5);
		audit.PagesRead.ShouldBe(1, "five rows were asked for and the first page held five");
	}

	[Fact]
	public async Task KeepReadingPastPagesTheSeverityFilterEmptied()
	{
		var audit = new PagedAudit(
		[
			Page(5, SecuritySeverity.Low), Page(5, SecuritySeverity.Low), Page(5, SecuritySeverity.Low),
			Page(5, SecuritySeverity.High), Page(5, SecuritySeverity.High),
		]);

		var events = (await Export(audit).QueryEventsAsync(
			new SecurityEventQuery { MaxResults = 5, MinimumSeverity = SecuritySeverity.High }, CancellationToken.None)).ToList();

		events.Count.ShouldBe(5, "matching rows exist behind three pages the filter emptied");
		events.ShouldAllBe(e => e.Severity == SecuritySeverity.High);
		audit.PagesRead.ShouldBe(4, "it stops at the page that filled the limit, not before and not after");
	}

	[Fact]
	public async Task ReturnEveryMatchWhenTheStoreHoldsFewerThanTheLimit()
	{
		var audit = new PagedAudit([Page(2, SecuritySeverity.High), Page(0, SecuritySeverity.Low), Page(1, SecuritySeverity.High)]);

		var events = (await Export(audit).QueryEventsAsync(
			new SecurityEventQuery { MaxResults = 50 }, CancellationToken.None)).ToList();

		events.Count.ShouldBe(3, "an empty page with a continuation is not the end");
		audit.PagesRead.ShouldBe(3);
	}

	private static ISecurityEventStore Export(PagedAudit audit)
	{
		var services = new ServiceCollection();
		_ = services.AddSingleton(audit.Store);
		_ = services.AddSqlSecurityEventStore();
		return services.BuildServiceProvider().GetRequiredService<ISecurityEventStore>();
	}

	private static List<AuditEvent> Page(int rows, SecuritySeverity severity) =>
		[.. Enumerable.Range(0, rows).Select(_ => new AuditEvent
		{
			EventId = Guid.NewGuid().ToString(),
			EventType = AuditEventType.Authentication,
			Action = nameof(SecurityEventType.AuthenticationFailure),
			Outcome = AuditOutcome.Failure,
			Timestamp = DateTimeOffset.UtcNow,
			ActorId = "user-1",
			Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["security.severity"] = severity.ToString() },
		})];

	private sealed class PagedAudit
	{
		private readonly List<List<AuditEvent>> _pages;

		internal PagedAudit(IEnumerable<List<AuditEvent>> pages)
		{
			_pages = [.. pages];
			Store = A.Fake<IAuditStore>();
			_ = A.CallTo(() => Store.QueryAsync(A<AuditQuery>._, A<CancellationToken>._))
				.ReturnsLazily((AuditQuery query, CancellationToken _) =>
				{
					PagesRead++;
					var index = query.PageToken is null ? 0 : int.Parse(query.PageToken, System.Globalization.CultureInfo.InvariantCulture);
					return Task.FromResult(new AuditPage(
						_pages[index],
						index + 1 < _pages.Count ? (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
				});
		}

		internal IAuditStore Store { get; }

		internal int PagesRead { get; private set; }
	}
}
