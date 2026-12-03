// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers;
using System.Reflection;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Serialization;
using Excalibur.EventSourcing.Postgres;

using Microsoft.Extensions.Logging;

namespace Excalibur.EventSourcing.Tests.Postgres;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
public sealed class PostgresEventStoreBehaviorShould : UnitTestBase
{
	private const string InvalidConnectionString =
		"Host=127.0.0.1;Port=1;Database=events;Username=postgres;Password=invalid;Timeout=1;Command Timeout=1;Pooling=false";

	private static readonly ILogger<PostgresEventStore> Logger = NullLoggerFactory.CreateLogger<PostgresEventStore>();

	[Fact]
	public async Task AppendAsync_ReturnSuccess_WhenNoEvents()
	{
		var sut = new PostgresEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);

		var result = await sut.AppendAsync("agg-1", "Order", [], expectedVersion: 5, CancellationToken.None);

		result.Success.ShouldBeTrue();
		result.NextExpectedVersion.ShouldBe(5);
		result.FirstEventPosition.ShouldBeNull();
	}

	[Fact]
	public async Task AppendAsync_ReturnFailureResult_WhenConnectionCannotBeOpened()
	{
		var sut = new PostgresEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);
		var events = new IDomainEvent[] { new TestDomainEvent("evt-1") };

		var result = await sut.AppendAsync("agg-1", "Order", events, expectedVersion: 0, CancellationToken.None);

		result.Success.ShouldBeFalse();
		result.IsConcurrencyConflict.ShouldBeFalse();
		result.ErrorMessage!.ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public async Task LoadAsync_Throw_WhenConnectionCannotBeOpened()
	{
		var sut = new PostgresEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);

		await Should.ThrowAsync<Exception>(() =>
			sut.LoadAsync("agg-1", "Order", CancellationToken.None).AsTask());
	}

	[Fact]
	public async Task LoadAsync_FromVersion_Throw_WhenConnectionCannotBeOpened()
	{
		var sut = new PostgresEventStore(InvalidConnectionString, Logger, TestTenantContext.SingleTenantDefault);

		await Should.ThrowAsync<Exception>(() =>
			sut.LoadAsync("agg-1", "Order", 10, CancellationToken.None).AsTask());
	}

	[Fact]
	public void GetFullExceptionMessage_FlattenInnerExceptionChain()
	{
		var ex = new InvalidOperationException("outer", new Exception("middle", new Exception("inner")));
		var message = PostgresEventStore.DescribeAppendFailure(ex);

		message.ShouldContain("outer");
		message.ShouldContain("middle");
		message.ShouldContain("inner");
		message.ShouldContain(" -> ");
		message.ShouldBe("outer -> middle -> inner");
	}

	[MessageName("Test.Es.PostgresTestDomainEvent")]
	private sealed record TestDomainEvent(string EventId) : IDomainEvent
	{
		public string AggregateId => "agg-1";
		public long Version => 1;
		public DateTimeOffset OccurredAt => DateTimeOffset.UtcNow;
		public IDictionary<string, object>? Metadata => null;
	}

	private sealed class StubInternalSerializer(byte[] payload) : ISerializer
	{
		public string Name => "stub";
		public string Version => "1.0";
		public string ContentType => "application/octet-stream";

		public void Serialize<T>(T value, IBufferWriter<byte> bufferWriter) =>
			bufferWriter.Write(payload);

		public T Deserialize<T>(ReadOnlySpan<byte> data) =>
			throw new NotSupportedException();

		public byte[] SerializeObject(object value, Type type) => payload;

		public object DeserializeObject(ReadOnlySpan<byte> data, Type type) =>
			throw new NotSupportedException();
	}

	private static NamedEvent Named(IDomainEvent @event) =>
		new[] { @event }.AsNamedEvents()[0];
}
