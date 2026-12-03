// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

using Elastic.Clients.Elasticsearch;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.Data.ElasticSearch.Security;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.ElasticSearch;

/// <summary>
/// The serialization the package applies to the documents it stores for itself, on the paths a host without
/// reflection-based serialization takes.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed partial class FrameworkDocumentSerializationShould
{
	[Fact]
	public void WriteADeadLetterPayload_FromTheSuppliedMetadata_InCamelCaseWithNullsOmitted()
	{
		var handler = Handler(CoveredJson.Default);

		handler.SerializePayloadGenerated(new Covered { OrderId = "o-1", Attempt = 2 }).GetRawText()
			.ShouldBe("""{"orderId":"o-1","attempt":2}""");
	}

	[Fact]
	public void RefuseADeadLetterPayload_TheSuppliedMetadataDoesNotCover_NamingTheTypeAndTheOption()
	{
		var withoutMetadata = Should.Throw<NotSupportedException>(() => Handler(null).SerializePayloadGenerated(new Covered()));
		withoutMetadata.Message.ShouldContain(typeof(Covered).FullName!);
		withoutMetadata.Message.ShouldContain(nameof(ElasticsearchDeadLetterOptions.PayloadTypeInfoResolver));

		Should.Throw<NotSupportedException>(() => Handler(CoveredJson.Default).SerializePayloadGenerated(new Uncovered()))
			.Message.ShouldContain(typeof(Uncovered).FullName!);
	}

	[Theory]
	[InlineData(100d, "100.0")]
	[InlineData(0d, "0.0")]
	[InlineData(-3d, "-3.0")]
	[InlineData(0.9d, "0.9")]
	[InlineData(12.5d, "12.5")]
	[InlineData(1e20d, "1E+20")]
	public void WriteAFloatingPointValue_WithAFractionalPart_AsStoredDocumentsHaveIt(double value, string expected) =>
		JsonSerializer.Serialize(value, FrameworkDocumentJson.For<double>()).ShouldBe(expected);

	[Fact]
	public void ReadAFloatingPointValue_FromANumberOrAString()
	{
		JsonSerializer.Deserialize("100.0", FrameworkDocumentJson.For<double>()).ShouldBe(100d);
		JsonSerializer.Deserialize("\"2.5\"", FrameworkDocumentJson.For<double>()).ShouldBe(2.5d);
	}

	[Fact]
	public void WriteAFreeFormDictionary_OfPrimitiveNestedAndJsonValues_FromGeneratedMetadataAlone()
	{
		// The generated context by itself, which is all a host without reflection has.
		using var json = JsonDocument.Parse("""{"k":[1,"two"]}""");
		var record = new ProjectionErrorRecord
		{
			Id = "id-1",
			Timestamp = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
			ProjectionType = "Orders",
			OperationType = "index",
			IndexName = "orders",
			ErrorMessage = "boom",
			Metadata = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["text"] = "s",
				["flag"] = true,
				["count"] = 2,
				["big"] = 3L,
				["ratio"] = 1d,
				["when"] = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
				["nested"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["inner"] = "v" },
				["list"] = new List<object> { 1, "x" },
				["json"] = json.RootElement.Clone(),
			},
		};

		JsonSerializer.Serialize(record, FrameworkDocumentJsonContext.Default.ProjectionErrorRecord).ShouldBe(
			"""{"id":"id-1","timestamp":"2026-01-02T03:04:05+00:00","projectionType":"Orders","operationType":"index","indexName":"orders","errorMessage":"boom","attemptCount":0,"isResolved":false,"metadata":{"text":"s","flag":true,"count":2,"big":3,"ratio":1.0,"when":"2026-01-02T03:04:05+00:00","nested":{"inner":"v"},"list":[1,"x"],"json":{"k":[1,"two"]}}}""");
	}

	[Fact]
	public void RefuseAFreeFormValue_GeneratedMetadataDoesNotCover_NamingItsType()
	{
		var record = new ProjectionErrorRecord
		{
			Id = "id-1",
			Timestamp = DateTimeOffset.UnixEpoch,
			ProjectionType = "Orders",
			OperationType = "index",
			IndexName = "orders",
			ErrorMessage = "boom",
			Metadata = new Dictionary<string, object>(StringComparer.Ordinal) { ["custom"] = new Uncovered() },
		};

		Should.Throw<NotSupportedException>(() => JsonSerializer.Serialize(record, FrameworkDocumentJsonContext.Default.ProjectionErrorRecord))
			.Message.ShouldContain(typeof(Uncovered).FullName!);
	}

	[Fact]
	public void ReadAStoredSecurityAuditEvent_WithNamedEnumerationsAndItsDetails()
	{
		var read = JsonSerializer.Deserialize(
			"""{"eventId":"e-1","timestamp":"2026-01-02T03:04:05.678+00:00","eventType":"Authentication","severity":"Medium","source":"s","details":{"Result":"Success","Success":true,"Context":{"k":"v"}},"integrityHash":"tag"}""",
			FrameworkDocumentJsonContext.Default.SecurityAuditEvent);

		read.ShouldNotBeNull();
		read.EventType.ShouldBe(SecurityAuditEventType.Authentication);
		read.Severity.ShouldBe(SecurityEventSeverity.Medium);
		read.Details["Result"].ShouldBeOfType<JsonElement>().GetString().ShouldBe("Success");
		read.Details["Context"].ShouldBeOfType<JsonElement>().GetProperty("k").GetString().ShouldBe("v");

		// Archival writes the event it read back, whose detail values are JSON elements.
		JsonSerializer.Serialize(read, SecurityAuditEventSerializerContext.Default.SecurityAuditEvent)
			.ShouldContain("""{"Result":"Success","Success":true,"Context":{"k":"v"}}""");
	}

	[Fact]
	public async Task ReportAMonitoringEventElasticsearchDidNotAccept_AsAFailure()
	{
		// Nothing listens on this port, so the write is not accepted.
		var client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://127.0.0.1:1"))
			.DefaultIndex("monitor")
			.MaximumRetries(0)
			.RequestTimeout(TimeSpan.FromSeconds(5)));
		var monitor = new SecurityMonitor(
			Microsoft.Extensions.Options.Options.Create(new SecurityMonitoringOptions()),
			client,
			NullLogger<SecurityMonitor>.Instance);

		var failure = await Should.ThrowAsync<InvalidOperationException>(() =>
			monitor.MonitorSecurityEventAsync(new SecurityMonitoringEvent { EventType = "login", Timestamp = DateTimeOffset.UtcNow }, CancellationToken.None));
		failure.Message.ShouldContain("was not stored");
	}

	[Fact]
	public async Task ReportASearchElasticsearchDidNotAnswer_AsAFailure_NotAsAnEmptyResult()
	{
		// Nothing listens on this port, so no search is answered.
		var monitor = new SecurityMonitor(
			Microsoft.Extensions.Options.Options.Create(new SecurityMonitoringOptions()),
			new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://127.0.0.1:1"))
				.DefaultIndex("monitor")
				.MaximumRetries(0)
				.RequestTimeout(TimeSpan.FromSeconds(5))),
			NullLogger<SecurityMonitor>.Instance);

		(await Should.ThrowAsync<InvalidOperationException>(() =>
			monitor.GenerateSecurityAlertsAsync(new SecurityAlertRequest(), CancellationToken.None))).Message.ShouldContain("stored threats");
		(await Should.ThrowAsync<InvalidOperationException>(() =>
			monitor.CalculateSecurityRiskAsync(new RiskCalculationRequest(), CancellationToken.None))).Message.ShouldContain("stored security events");

		var analysis = await monitor.AnalyzeAuthenticationEventAsync(
			new AuthenticationEvent("a", DateTimeOffset.UtcNow, "user", "password", AuthenticationResult.InvalidCredentials),
			CancellationToken.None);
		analysis.HasError.ShouldBeTrue();
		analysis.ErrorMessage.ShouldContain("failed sign-in was not stored");

		_ = await Should.ThrowAsync<InvalidOperationException>(() => monitor.ProcessSecurityAlertsAsync(CancellationToken.None));
	}

	[Fact]
	public async Task NameItsOwnIndex_WhenTheClientResolvesNoneForTheDocument()
	{
		// No default index and no mapping on the client. The monitor names the index its options give it, so the
		// request is sent (and fails here only because nothing listens), instead of being refused for want of an index.
		var monitor = new SecurityMonitor(
			Microsoft.Extensions.Options.Options.Create(new SecurityMonitoringOptions()),
			new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://127.0.0.1:1")).MaximumRetries(0).RequestTimeout(TimeSpan.FromSeconds(5))),
			NullLogger<SecurityMonitor>.Instance);

		var failure = await Should.ThrowAsync<InvalidOperationException>(() =>
			monitor.GenerateSecurityAlertsAsync(new SecurityAlertRequest(), CancellationToken.None));
		failure.Message.ShouldContain("excalibur-security-threats");
	}

	private static ElasticsearchDeadLetterHandler Handler(JsonSerializerContext? metadata) => new(
		new ElasticsearchClient(new ElasticsearchClientSettings(new Uri("http://127.0.0.1:1"))),
		Microsoft.Extensions.Options.Options.Create(new ElasticsearchDeadLetterOptions { PayloadTypeInfoResolver = metadata }),
		NullLogger<ElasticsearchDeadLetterHandler>.Instance);

	internal sealed class Covered
	{
		public string OrderId { get; set; } = string.Empty;

		public int Attempt { get; set; }

		public string? Note { get; set; }
	}

	internal sealed class Uncovered
	{
		public string Value { get; set; } = "v";
	}

	[JsonSerializable(typeof(Covered))]
	internal sealed partial class CoveredJson : JsonSerializerContext;
}
