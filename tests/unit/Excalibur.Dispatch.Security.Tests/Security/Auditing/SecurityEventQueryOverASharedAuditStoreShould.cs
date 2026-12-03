// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.AuditLogging;
using Excalibur.Dispatch.Security;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Security.Tests.Security.Auditing;

/// <summary>
/// A security event query returns security events only, even when the audit store also holds other records.
/// </summary>
/// <remarks>
/// The audit store is shared with every other audit writer. A query with no event type asks the store for
/// every record in range, and a record the bridge did not write used to come back as a fabricated
/// low-severity authentication success with an empty identifier.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Security")]
public sealed class SecurityEventQueryOverASharedAuditStoreShould
{
	[Fact]
	public async Task ReturnOnlyRecordsThatAreSecurityEvents()
	{
		var securityRow = new AuditEvent
		{
			EventId = Guid.NewGuid().ToString(),
			EventType = AuditEventType.Authentication,
			Action = nameof(SecurityEventType.AuthenticationFailure),
			Outcome = AuditOutcome.Failure,
			Timestamp = DateTimeOffset.UtcNow,
			ActorId = "user-1",
			Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["security.severity"] = nameof(SecuritySeverity.High) },
		};
		var ordinaryRow = new AuditEvent
		{
			EventId = "order-42-read",
			EventType = AuditEventType.DataAccess,
			Action = "Order.Read",
			Outcome = AuditOutcome.Success,
			Timestamp = DateTimeOffset.UtcNow,
			ActorId = "user-1",
		};
		var store = A.Fake<IAuditStore>();
		_ = A.CallTo(() => store.QueryAsync(A<AuditQuery>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new AuditPage([ordinaryRow, securityRow], null)));
		var services = new ServiceCollection();
		_ = services.AddSingleton(store);
		_ = services.AddSqlSecurityEventStore();
		var export = services.BuildServiceProvider().GetRequiredService<ISecurityEventStore>();

		var events = (await export.QueryEventsAsync(new SecurityEventQuery { MaxResults = 50 }, CancellationToken.None)).ToList();

		// Liveness: the real security event is still returned.
		events.ShouldContain(e => e.EventType == SecurityEventType.AuthenticationFailure && e.Severity == SecuritySeverity.High);
		// Safety: the ordinary audit record is not turned into one.
		events.Count.ShouldBe(1, "an audit record the bridge did not write is not a security event");
	}
}
