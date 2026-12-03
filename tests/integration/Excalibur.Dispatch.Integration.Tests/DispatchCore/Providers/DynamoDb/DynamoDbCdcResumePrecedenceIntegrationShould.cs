// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

using Excalibur.Cdc.DynamoDb;

using Microsoft.Extensions.Logging.Abstractions;

using Testcontainers.LocalStack;

using KeyType = Amazon.DynamoDBv2.KeyType;
using MsOptions = Microsoft.Extensions.Options.Options;
using StreamViewType = Amazon.DynamoDBv2.StreamViewType;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.DynamoDb;

/// <summary>
/// Real-DynamoDB-Streams (LocalStack) lock: a saved checkpoint decides where a restarted processor resumes, and a
/// configured <see cref="DynamoDbCdcOptions.StartPosition"/> applies only to a consumer with no checkpoint.
/// </summary>
/// <remarks>
/// The safety arm checkpoints one change, writes a second while the processor is down, and restarts with
/// <c>StartPosition = Now</c>. Resuming from the checkpoint delivers only the second change; letting the start
/// position win discards the checkpoint and re-reads the shard from TRIM_HORIZON, redelivering the first. The
/// liveness arm proves the start position still applies to a fresh consumer. Never skipped.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Data.DynamoDb")]
public sealed class DynamoDbCdcResumePrecedenceIntegrationShould
	: IClassFixture<DynamoDbCdcLocalStackFixture>
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

	private readonly DynamoDbCdcLocalStackFixture _fixture;

	public DynamoDbCdcResumePrecedenceIntegrationShould(DynamoDbCdcLocalStackFixture fixture)
	{
		_fixture = fixture;
	}

	[Fact]
	public async Task ResumeFromTheSavedCheckpoint_WhenAStartPositionIsConfigured()
	{
		var (table, streamArn) = await _fixture.CreateStreamTableAsync();
		var stateTable = await _fixture.CreateStateTableAsync();
		var processorName = $"resume-{Guid.NewGuid():N}";

		await _fixture.PutAsync(table, "first");
		var firstRun = new ConcurrentQueue<string>();
		await using (var first = _fixture.NewProcessor(table, processorName, stateTable, startPosition: null))
		{
			await DrainUntilAsync(first, firstRun, "first");
			await first.ConfirmPositionAsync(await first.GetCurrentPositionAsync(CancellationToken.None), CancellationToken.None);
		}

		await _fixture.PutAsync(table, "second");

		var secondRun = new ConcurrentQueue<string>();
		await using (var restarted = _fixture.NewProcessor(
			table, processorName, stateTable, startPosition: DynamoDbCdcPosition.Now(streamArn)))
		{
			await DrainUntilAsync(restarted, secondRun, "second");
		}

		firstRun.ShouldContain("first", "control: the first run must deliver the change it checkpoints");
		secondRun.ShouldContain("second", $"control: the restarted processor must have read the stream; saw [{string.Join(", ", secondRun)}]");
		secondRun.ShouldNotContain(
			"first",
			$"a checkpointed change was redelivered: the configured StartPosition overrode the saved checkpoint; saw [{string.Join(", ", secondRun)}]");
	}

	[Fact]
	public async Task ApplyTheStartPosition_ToAConsumerWithNoCheckpoint()
	{
		var (table, streamArn) = await _fixture.CreateStreamTableAsync();
		var stateTable = await _fixture.CreateStateTableAsync();

		await _fixture.PutAsync(table, "before-start");

		var seen = new ConcurrentQueue<string>();
		await using var fresh = _fixture.NewProcessor(
			table, $"fresh-{Guid.NewGuid():N}", stateTable, startPosition: DynamoDbCdcPosition.Now(streamArn));

		// The first batch opens the shard iterators at LATEST; only then is the next write behind them.
		_ = await fresh.ProcessBatchAsync(Collect(seen), CancellationToken.None);
		await _fixture.PutAsync(table, "after-start");
		await DrainUntilAsync(fresh, seen, "after-start");

		// CONTROL: the stream holds the earlier change, so its absence above is the start position at work.
		var fromBeginning = new ConcurrentQueue<string>();
		await using (var reader = _fixture.NewProcessor(table, $"control-{Guid.NewGuid():N}", stateTable, startPosition: null))
		{
			await DrainUntilAsync(reader, fromBeginning, "before-start");
		}

		fromBeginning.ShouldContain("before-start", "control: a consumer starting from the beginning must see the earlier change");
		seen.ShouldContain("after-start", "liveness: a fresh consumer still reads changes after its start position");
		seen.ShouldNotContain("before-start", "a fresh consumer must honour StartPosition = Now");
	}

	private static Func<DynamoDbDataChangeEvent, CancellationToken, Task> Collect(ConcurrentQueue<string> seen) =>
		(change, _) =>
		{
			if (change.Keys.TryGetValue("id", out var id) && id.S is { } value)
			{
				seen.Enqueue(value);
			}

			return Task.CompletedTask;
		};

	private static async Task DrainUntilAsync(DynamoDbCdcProcessor processor, ConcurrentQueue<string> seen, string expected)
	{
		var handler = Collect(seen);
		var until = DateTime.UtcNow + Deadline;
		while (!seen.Contains(expected) && DateTime.UtcNow < until)
		{
			_ = await processor.ProcessBatchAsync(handler, CancellationToken.None);
			await Task.Delay(200);
		}

		// Read once more so a redelivery sorted after the expected change in the same pass is observed too.
		_ = await processor.ProcessBatchAsync(handler, CancellationToken.None);
	}
}

/// <summary>A LocalStack container with DynamoDB and DynamoDB Streams.</summary>
public sealed class DynamoDbCdcLocalStackFixture : IAsyncLifetime
{
	private readonly LocalStackContainer _container = new LocalStackBuilder()
		.WithImage("localstack/localstack:4")
		.WithEnvironment("SERVICES", "dynamodb")
		.WithCleanUp(true)
		.Build();

	private AmazonDynamoDBClient? _client;
	private AmazonDynamoDBStreamsClient? _streams;

	public async ValueTask InitializeAsync()
	{
		await _container.StartAsync();
		_client = new AmazonDynamoDBClient("test", "test", new AmazonDynamoDBConfig { ServiceURL = _container.GetConnectionString() });
		_streams = new AmazonDynamoDBStreamsClient(
			"test", "test", new AmazonDynamoDBStreamsConfig { ServiceURL = _container.GetConnectionString() });
	}

	public async ValueTask DisposeAsync()
	{
		_client?.Dispose();
		_streams?.Dispose();
		await _container.DisposeAsync();
	}

	public async Task<(string Table, string StreamArn)> CreateStreamTableAsync()
	{
		var table = $"cdc_{Guid.NewGuid():N}";
		var response = await _client!.CreateTableAsync(new CreateTableRequest
		{
			TableName = table,
			KeySchema = [new KeySchemaElement("id", KeyType.HASH)],
			AttributeDefinitions = [new AttributeDefinition("id", ScalarAttributeType.S)],
			BillingMode = BillingMode.PAY_PER_REQUEST,
			StreamSpecification = new StreamSpecification { StreamEnabled = true, StreamViewType = StreamViewType.NEW_AND_OLD_IMAGES },
		});
		var streamArn = response.TableDescription.LatestStreamArn;

		// A write made before the table and its stream are active is not captured, so an arm that wrote
		// then would assert about a record the stream never held.
		for (var i = 0; i < 100; i++)
		{
			var description = await _client.DescribeTableAsync(table);
			var stream = await _streams!.DescribeStreamAsync(
				new Amazon.DynamoDBStreams.Model.DescribeStreamRequest { StreamArn = streamArn });
			if (description.Table.TableStatus == TableStatus.ACTIVE
				&& stream.StreamDescription.StreamStatus == Amazon.DynamoDBStreams.StreamStatus.ENABLED
				&& stream.StreamDescription.Shards.Count > 0)
			{
				return (table, streamArn);
			}

			await Task.Delay(100);
		}

		throw new InvalidOperationException($"the stream of table '{table}' never became enabled");
	}

	public async Task<string> CreateStateTableAsync()
	{
		var table = $"cdc_state_{Guid.NewGuid():N}";
		_ = await _client!.CreateTableAsync(new CreateTableRequest
		{
			TableName = table,
			KeySchema = [new KeySchemaElement("pk", KeyType.HASH)],
			AttributeDefinitions = [new AttributeDefinition("pk", ScalarAttributeType.S)],
			BillingMode = BillingMode.PAY_PER_REQUEST,
		});
		return table;
	}

	public Task PutAsync(string table, string id) =>
		_client!.PutItemAsync(table, new Dictionary<string, AttributeValue> { ["id"] = new() { S = id } });

	public DynamoDbCdcProcessor NewProcessor(
		string table, string processorName, string stateTable, DynamoDbCdcPosition? startPosition) =>
		new(
			_client!,
			_streams!,
			// The processor disposes the store it is given, so each processor gets its own over the same table.
			new DynamoDbCdcStateStore(_client!, stateTable, NullLogger<DynamoDbCdcStateStore>.Instance),
			MsOptions.Create(new DynamoDbCdcOptions
			{
				TableName = table,
				ProcessorName = processorName,
				StartPosition = startPosition,
				PollInterval = TimeSpan.FromMilliseconds(100),
			}),
			NullLogger<DynamoDbCdcProcessor>.Instance);
}
