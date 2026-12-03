// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Data.ElasticSearch.Security;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.ElasticSearch.Security;

/// <summary>
/// What the monitor advertises it can detect has to match what it can actually raise. A consumer reads
/// this collection to decide which threats it still has to cover elsewhere, so an entry the monitor
/// never produces leaves a gap the consumer believes is closed.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class SecurityMonitorAdvertisedCapabilitiesShould
{
	private static SecurityMonitor BuildMonitor() =>
		new(
			Options.Create(new SecurityMonitoringOptions()),
			new ElasticsearchClient(),
			NullLogger<SecurityMonitor>.Instance);

	[Fact]
	public void AdvertiseOnlyTheThreatTypesItCanRaise()
	{
		var monitor = BuildMonitor();

		// The failed-login threshold is the only detection this monitor performs; it raises
		// ThreatType.UnauthorizedAccess and nothing else.
		monitor.SupportedThreatTypes.ShouldBe([ThreatType.UnauthorizedAccess]);
	}

	/// <summary>
	/// A criterion the caller sets must reach the query the monitor actually runs.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The threat query was built from the time range alone. Every other criterion — the event types, the
	/// target systems — was settable, validated by nothing, and interpolated into a log line, so a caller
	/// asking for one event type on one system received every threat in the window instead. On a security
	/// surface that is a disclosure, not a missing convenience.
	/// </para>
	/// <para>
	/// This reads the request body the monitor writes. That the body is what Elasticsearch receives, and
	/// selects what it says, is proven against a real Elasticsearch by the integration arms.
	/// </para>
	/// </remarks>
	[Fact]
	public void NarrowTheThreatQueryByTheCriteriaTheCallerSet()
	{
		var request = new SecurityAlertRequest
		{
			StartTime = DateTimeOffset.UtcNow.AddHours(-1),
			EndTime = DateTimeOffset.UtcNow,
			Criteria = new SecurityAlertRequest.AlertCriteria
			{
				EventTypes = { "BruteForce" },
				TargetSystems = { "payments-api" },
			},
		};

		var clauses = FilterClauses(request);
		clauses.Count.ShouldBe(
			4,
			"the threat marker, the time range and both criteria the caller set must reach the query; a query "
			+ "carrying only the time range returns every threat in the window regardless of what was asked for");
		clauses.Single(static c => c.Contains("threatType", StringComparison.Ordinal)).ShouldBe("""{"terms":{"threatType":["BruteForce"]}}""");
		clauses.Single(static c => c.Contains("source", StringComparison.Ordinal)).ShouldBe("""{"terms":{"source":["payments-api"]}}""");

		// Each criterion is proven to reach the query INDEPENDENTLY. The combined count above would still
		// pass if one criterion contributed two clauses and the other none, so the arms below pin each.
		FilterClauses(WithCriteria(eventTypes: ["BruteForce"])).Count.ShouldBe(
			3, "an event-type criterion on its own must add exactly one clause");
		FilterClauses(WithCriteria(targetSystems: ["payments-api"])).Count.ShouldBe(
			3, "a target-system criterion on its own must add exactly one clause");
	}

	private static SecurityAlertRequest WithCriteria(
		List<string>? eventTypes = null,
		List<string>? targetSystems = null) =>
		new()
		{
			StartTime = DateTimeOffset.UtcNow.AddHours(-1),
			EndTime = DateTimeOffset.UtcNow,
			Criteria = new SecurityAlertRequest.AlertCriteria
			{
				EventTypes = eventTypes ?? [],
				TargetSystems = targetSystems ?? [],
			},
		};

	/// <summary>
	/// LIVENESS: a request that sets no criteria must still search, not return an unsatisfiable query.
	/// </summary>
	[Fact]
	public void StillSearchTheTimeRangeWhenNoCriteriaAreSet()
	{
		var request = new SecurityAlertRequest
		{
			StartTime = DateTimeOffset.UtcNow.AddHours(-1),
			EndTime = DateTimeOffset.UtcNow,
		};

		var clauses = FilterClauses(request);

		clauses.Count.ShouldBe(
			2,
			"with no criteria the query is the threat marker and the time range and nothing else; an empty "
			+ "criteria list must not become a terms clause that matches nothing");
	}

	/// <summary>
	/// The window searched is the instants the request names, not a window of the same length ending now.
	/// </summary>
	[Fact]
	public void SearchFromTheStartToTheEndTheRequestNames()
	{
		var request = new SecurityAlertRequest
		{
			StartTime = new DateTimeOffset(2026, 1, 2, 3, 0, 0, TimeSpan.Zero),
			EndTime = new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.Zero),
		};

		FilterClauses(request).ShouldContain(
			"""{"range":{"detectedAt":{"gte":"2026-01-02T03:00:00.0000000\u002B00:00","lte":"2026-01-02T04:00:00.0000000\u002B00:00"}}}""");
	}

	/// <summary>Reads the filter clauses of the search body the monitor writes for a request.</summary>
	private static List<string> FilterClauses(SecurityAlertRequest request)
	{
		using var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream))
		{
			writer.WriteStartObject();
			SecurityMonitor.WriteThreatQuery(writer, request);
			writer.WriteEndObject();
		}

		using var body = JsonDocument.Parse(stream.ToArray());
		return [.. body.RootElement.GetProperty("query").GetProperty("bool").GetProperty("filter").EnumerateArray().Select(static c => c.GetRawText())];
	}

	/// <summary>
	/// The alerting contract must not offer automated-response configuration: nothing in the package ever
	/// read a stored configuration back, so setting one could not change what happened on an alert.
	/// </summary>
	[Fact]
	public void NotOfferAutomatedResponseConfiguration()
	{
		var members = typeof(IElasticsearchSecurityAlerting)
			.GetMembers()
			.Select(static m => m.Name)
			.Where(static n => n.Contains("ConfigureAutomatedResponse", StringComparison.Ordinal))
			.ToList();

		members.ShouldBeEmpty();
	}
}
