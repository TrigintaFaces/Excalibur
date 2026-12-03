// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.SqlServer;

using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.SqlServer;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class SqlServerEventStoreBehaviorShould : UnitTestBase
{
	private const string InvalidConnectionString =
		"Server=127.0.0.1,1;Database=master;User Id=sa;Password=invalid;Connect Timeout=1;Encrypt=False;TrustServerCertificate=True";

	private static readonly ILogger<SqlServerEventStore> Logger = NullLoggerFactory.CreateLogger<SqlServerEventStore>();

	[Fact]
	public async Task AppendAsync_ReturnSuccess_WhenNoEvents()
	{
		var sut = new SqlServerEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);

		var result = await sut.AppendAsync("agg-1", "Order", [], expectedVersion: 5, CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.NextExpectedVersion.ShouldBe(5);
		result.FirstEventPosition.ShouldBeNull();
	}

	[Fact]
	public async Task AppendAsync_ReturnFailureResult_WhenConnectionCannotBeOpened()
	{
		var sut = new SqlServerEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);
		var events = new IDomainEvent[] { new TestDomainEvent("evt-1") };

		var result = await sut.AppendAsync("agg-1", "Order", events, expectedVersion: 0, CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.IsConcurrencyConflict.ShouldBeFalse();
		result.ErrorMessage!.ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public async Task LoadAsync_Throw_WhenConnectionCannotBeOpened()
	{
		var sut = new SqlServerEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);

		await Should.ThrowAsync<Exception>(() =>
			sut.LoadAsync("agg-1", "Order", CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task LoadAsync_FromVersion_Throw_WhenConnectionCannotBeOpened()
	{
		var sut = new SqlServerEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);

		await Should.ThrowAsync<Exception>(() =>
			sut.LoadAsync("agg-1", "Order", 10, CancellationToken.None).AsTask());
	}

	// Serialization now happens above the store, in EventDataEncoder; these arms bind the bytes the encoder
	// produces, which are the bytes this store persists verbatim.

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void PreserveResolverAdmissionWhenPersistenceCodecOwnsEncoding(bool declared)
	{
		var codec = A.Fake<IEventSerializer>();
		A.CallTo(() => codec.SerializeEvent(A<IDomainEvent>._)).Returns([0, 255, 37]);
		var resolver = A.Fake<System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver>();
		A.CallTo(() => resolver.GetTypeInfo(A<Type>._, A<JsonSerializerOptions>._))
			.ReturnsLazily((Type type, JsonSerializerOptions options) => declared
				? new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver().GetTypeInfo(type, options)
				: null);
		var encoder = new EventDataEncoder(codec, resolver);

		if (declared)
		{
			encoder.Encode(new TestDomainEvent("evt-codec"), "agg-1", "Order").Data.ToArray().ShouldBe([0, 255, 37]);
			A.CallTo(() => codec.SerializeEvent(A<IDomainEvent>._)).MustHaveHappenedOnceExactly();
		}
		else
		{
			_ = Should.Throw<EventTypeNotDeclaredException>(() => encoder.Encode(new TestDomainEvent("evt-codec"), "agg-1", "Order"));
			A.CallTo(() => codec.SerializeEvent(A<IDomainEvent>._)).MustNotHaveHappened();
		}
	}

	[Fact]
	public void SerializeMetadata_ReturnJsonPayload()
	{
		var encoded = DomainEventAppendExtensions.DefaultEncoder.Encode(
			new TestDomainEvent("evt-1", new Dictionary<string, object> { ["k"] = "v" }), "agg-1", "Order");

		encoded.Metadata.ShouldNotBeNull().Length.ShouldBeGreaterThan(0);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public void SerializeEvent_PreserveCanonicalBytesForDerivedEventEnumsAndNulls()
	{
		IDomainEvent domainEvent = new DerivedWireFormatEvent("wire-event", DayOfWeek.Friday, null);
		var expected = JsonSerializer.SerializeToUtf8Bytes(domainEvent, domainEvent.GetType(), EventSerializationDefaults.CreateCanonicalOptions());
		var actual = DomainEventAppendExtensions.DefaultEncoder.Encode(domainEvent, "agg-1", "Order").Data.ToArray();

		actual.ShouldBe(expected);
		using var json = JsonDocument.Parse(actual);
		json.RootElement.GetProperty("status").GetString().ShouldBe("Friday");
		json.RootElement.TryGetProperty("optional", out _).ShouldBeFalse();
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public void SerializeMetadata_PreserveCanonicalBytesForHeterogeneousValues()
	{
		IDictionary<string, object> metadata = new Dictionary<string, object>
		{
			["MixedCaseKey"] = new MetadataValue(DayOfWeek.Friday, "<quoted>\"", null),
			["explicitNull"] = null!,
			["amount"] = 12.50m,
			["numbers"] = new[] { 1, 2, 3 },
		};
		var expected = JsonSerializer.SerializeToUtf8Bytes(metadata, EventSerializationDefaults.CreateCanonicalOptions());
		var actual = DomainEventAppendExtensions.DefaultEncoder.Encode(new TestDomainEvent("evt-m", metadata), "agg-1", "Order")
			.Metadata.ShouldNotBeNull().ToArray();

		actual.ShouldBe(expected);
		using var json = JsonDocument.Parse(actual);
		json.RootElement.GetProperty("MixedCaseKey").GetProperty("status").GetString().ShouldBe("Friday");
		json.RootElement.GetProperty("explicitNull").ValueKind.ShouldBe(JsonValueKind.Null);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public void SerializationFallback_RequiresResolverWhenReflectionIsDisabled()
	{
		var expectedReflection = bool.Parse(Environment.GetEnvironmentVariable("EXCALIBUR_TEST_JSON_REFLECTION") ?? "true");
		JsonSerializer.IsReflectionEnabledByDefault.ShouldBe(expectedReflection);
		var codec = A.Fake<IEventSerializer>();
		A.CallTo(() => codec.SerializeEvent(A<IDomainEvent>._)).Returns([1]);
		var encoder = new EventDataEncoder(codec);
		var withMetadata = new TestDomainEvent("guard-event", new Dictionary<string, object> { ["key"] = "value" });

		if (!expectedReflection)
		{
			// Refused before any store is reached, naming the registration that fixes it.
			var error = Should.Throw<InvalidOperationException>(() => encoder.Encode(withMetadata, "agg-1", "Order"));
			error.Message.ShouldContain("AddAotEventSerializer");
			return;
		}

		encoder.Encode(withMetadata, "agg-1", "Order").Metadata.ShouldNotBeNull().Length.ShouldBeGreaterThan(0);
	}

	[Fact]
	[Trait("Pattern", "Regression")]
	public void GeneratedSerialization_PreservesEventAndMetadataWithoutReflection()
	{
		var expectedReflection = bool.Parse(Environment.GetEnvironmentVariable("EXCALIBUR_TEST_JSON_REFLECTION") ?? "true");
		JsonSerializer.IsReflectionEnabledByDefault.ShouldBe(expectedReflection);
		var encoder = new EventDataEncoder(
			new AotJsonEventSerializer(SqlWireJsonContext.Default, typeof(SqlWireEvent)), SqlWireJsonContext.Default);
		var domainEvent = new SqlWireEvent("generated-event")
		{
			Metadata = new Dictionary<string, object> { ["MixedKey"] = "value", ["count"] = 42, ["enabled"] = true },
		};

		var encoded = encoder.Encode(domainEvent, "agg-1", "Order");

		using var eventJson = JsonDocument.Parse(encoded.Data);
		eventJson.RootElement.GetProperty("eventId").GetString().ShouldBe("generated-event");
		using var metadataJson = JsonDocument.Parse(encoded.Metadata.ShouldNotBeNull());
		metadataJson.RootElement.GetProperty("MixedKey").GetString().ShouldBe("value");
		metadataJson.RootElement.GetProperty("count").GetInt32().ShouldBe(42);
		metadataJson.RootElement.GetProperty("enabled").GetBoolean().ShouldBeTrue();
	}

	[Fact]
	public void GetFullExceptionMessage_FlattenInnerExceptionChain()
	{
		var method = typeof(SqlServerEventStore).GetMethod("GetFullExceptionMessage", BindingFlags.Static | BindingFlags.NonPublic);
		method.ShouldNotBeNull();

		var ex = new InvalidOperationException("outer", new Exception("middle", new Exception("inner")));
		var message = (string)method!.Invoke(null, [ex])!;

		message.ShouldContain("outer");
		message.ShouldContain("middle");
		message.ShouldContain("inner");
		message.ShouldContain(" -> ");
	}

	[Fact]
	public void GetFullExceptionMessage_ReturnSingleMessage_WhenNoInnerException()
	{
		var method = typeof(SqlServerEventStore).GetMethod("GetFullExceptionMessage", BindingFlags.Static | BindingFlags.NonPublic);
		method.ShouldNotBeNull();

		var message = (string)method!.Invoke(null, [new InvalidOperationException("only")])!;
		message.ShouldBe("only");
	}

	[Fact]
	public void CreateConnectionFactory_ValidateNullAndCreateConnection()
	{
		var method = typeof(SqlServerEventStore).GetMethod("CreateConnectionFactory", BindingFlags.Static | BindingFlags.NonPublic);
		method.ShouldNotBeNull();

		var ex = Should.Throw<TargetInvocationException>(() => method!.Invoke(null, [null]));
		ex.InnerException!.ShouldBeOfType<ArgumentNullException>();

		var factory = (Func<Microsoft.Data.SqlClient.SqlConnection>)method.Invoke(null, [InvalidConnectionString])!;
		var connection = factory();
		connection.ShouldNotBeNull();
		connection.ConnectionString.ShouldContain("127.0.0.1");
	}

	[MessageName("Test.Es.SqlServerTestDomainEvent")]
	private sealed record TestDomainEvent(string EventId, IDictionary<string, object>? Metadata = null) : IDomainEvent
	{
		public string AggregateId => "agg-1";
		public long Version => 1;
		public DateTimeOffset OccurredAt => DateTimeOffset.UtcNow;
	}

	private abstract record WireFormatEvent(string EventId) : IDomainEvent
	{
		public string AggregateId => "agg-1";
		public long Version => 1;
		public DateTimeOffset OccurredAt => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
		public IDictionary<string, object>? Metadata => null;
	}

	[MessageName("Test.Es.SqlServerWireFormatEvent")]
	private sealed record DerivedWireFormatEvent(string EventId, DayOfWeek Status, string? Optional) : WireFormatEvent(EventId);
	private sealed record MetadataValue(DayOfWeek Status, string Text, string? Optional);

	private static NamedEvent Named(IDomainEvent @event) =>
		new[] { @event }.AsNamedEvents()[0];
}

[MessageName("Test.Es.SqlWireEvent")]
internal sealed record SqlWireEvent(string EventId) : IDomainEvent
{
	public string AggregateId => "agg-1";
	public long Version => 1;
	public DateTimeOffset OccurredAt => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
	public IDictionary<string, object>? Metadata { get; init; }
}

[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SqlWireEvent))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
internal sealed partial class SqlWireJsonContext : JsonSerializerContext;
