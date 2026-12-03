// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Amazon.DynamoDBStreams;
using Amazon.DynamoDBStreams.Model;
using Amazon.DynamoDBv2;

using Excalibur.Cdc;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.DynamoDb.Cdc;

/// <summary>
/// The configured <see cref="StalePositionRecoveryStrategy"/> decides where a shard reopens when its saved
/// sequence number has been trimmed from the stream.
/// </summary>
/// <remarks>
/// The trimmed signal is simulated: the Streams client is faked to throw the SDK's own
/// <see cref="TrimmedDataAccessException"/> for an AFTER_SEQUENCE_NUMBER request. That DynamoDB Streams
/// raises exactly this for a trimmed sequence number is the vendor's documented behaviour, not something
/// these tests observe; no emulator here can trim a stream.
/// </remarks>
[Trait("Category", TestCategories.Unit)]
[Trait("Component", "DynamoDb")]
[Trait(TraitNames.Feature, TestFeatures.CDC)]
public sealed class DynamoDbCdcStalePositionRecoveryShould
{
	private const string StreamArn = "arn:aws:dynamodb:us-east-1:000000000000:table/T/stream/2026-01-01T00:00:00.000";
	private const string ShardId = "shardId-00000001700000000000-a1b2c3d4";

	[Theory]
	[InlineData(StalePositionRecoveryStrategy.FallbackToEarliest, "TRIM_HORIZON")]
	[InlineData(StalePositionRecoveryStrategy.FallbackToLatest, "LATEST")]
	public async Task ReopenATrimmedShardWhereTheStrategySays(StalePositionRecoveryStrategy strategy, string expected)
	{
		var fixture = new Fixture();
		await using var processor = fixture.Build(new CdcOptions { RecoveryStrategy = strategy });

		_ = await processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None);

		fixture.Requests.Select(r => r.ShardIteratorType.Value).ShouldBe(["AFTER_SEQUENCE_NUMBER", expected]);
	}

	[Fact]
	public async Task StopOnATrimmedShardWhenTheStrategyIsThrow()
	{
		var fixture = new Fixture();
		await using var processor = fixture.Build(new CdcOptions { RecoveryStrategy = StalePositionRecoveryStrategy.Throw });

		_ = await Should.ThrowAsync<TrimmedDataAccessException>(
			() => processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None));
	}

	[Fact]
	public async Task StopOnATrimmedShardWhenNoCdcOptionsAreSupplied()
	{
		var fixture = new Fixture();
		await using var processor = fixture.Build(null);

		_ = await Should.ThrowAsync<TrimmedDataAccessException>(
			() => processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None));
	}

	[Fact]
	public async Task ReportTheResetAndReopenAtTheEarliestWhenTheStrategyIsInvokeCallback()
	{
		var fixture = new Fixture();
		CdcPositionResetEventArgs? reported = null;
		await using var processor = fixture.Build(new CdcOptions
		{
			RecoveryStrategy = StalePositionRecoveryStrategy.InvokeCallback,
			OnPositionReset = (args, _) => { reported = args; return Task.CompletedTask; },
		});

		_ = await processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None);

		_ = reported.ShouldNotBeNull();
		reported.ProviderType.ShouldBe("DynamoDB");
		reported.AdditionalContext!["ShardId"].ShouldBe(ShardId);
		fixture.Requests[^1].ShardIteratorType.Value.ShouldBe("TRIM_HORIZON");
	}

	[Fact]
	public async Task TakeTheStrategyFromTheSharedCdcOptionsRegisteredInTheContainer()
	{
		var fixture = new Fixture();
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddOptions<CdcOptions>().Configure(o => o.RecoveryStrategy = StalePositionRecoveryStrategy.FallbackToLatest);
		_ = services.AddSingleton(A.Fake<IAmazonDynamoDB>());
		_ = services.AddSingleton(fixture.Streams);
		_ = services.AddSingleton(fixture.StateStore);
		_ = services.AddDynamoDbCdc(fixture.ConfigureOptions);
		await using var provider = services.BuildServiceProvider();

		var processor = provider.GetRequiredService<IDynamoDbCdcProcessor>();
		_ = await processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None);

		fixture.Requests[^1].ShardIteratorType.Value.ShouldBe("LATEST");
	}

	private sealed class Fixture
	{
		public Fixture()
		{
			Streams = A.Fake<IAmazonDynamoDBStreams>();
			A.CallTo(() => Streams.DescribeStreamAsync(A<DescribeStreamRequest>._, A<CancellationToken>._))
				.Returns(new DescribeStreamResponse
				{
					StreamDescription = new StreamDescription
					{
						Shards = [new Shard { ShardId = ShardId, SequenceNumberRange = new SequenceNumberRange { StartingSequenceNumber = "000000000000000000001" } }],
					},
				});
			A.CallTo(() => Streams.GetShardIteratorAsync(A<GetShardIteratorRequest>._, A<CancellationToken>._))
				.ReturnsLazily((GetShardIteratorRequest request, CancellationToken _) =>
				{
					Requests.Add(new GetShardIteratorRequest { ShardIteratorType = request.ShardIteratorType });
					if (request.ShardIteratorType == ShardIteratorType.AFTER_SEQUENCE_NUMBER)
					{
						throw new TrimmedDataAccessException("The requested sequence number is beyond the trim horizon.");
					}

					return new GetShardIteratorResponse { ShardIterator = "it-" + request.ShardIteratorType.Value };
				});
			A.CallTo(() => Streams.GetRecordsAsync(A<GetRecordsRequest>._, A<CancellationToken>._))
				.Returns(new GetRecordsResponse { Records = [], NextShardIterator = "it-next" });

			StateStore = A.Fake<IDynamoDbCdcStateStore>();
			A.CallTo(() => StateStore.GetPositionAsync(A<string>._, A<CancellationToken>._))
				.Returns(Task.FromResult<DynamoDbCdcPosition?>(DynamoDbCdcPosition.FromShardPositions(
					StreamArn,
					new Dictionary<string, string>(StringComparer.Ordinal) { [ShardId] = "000000000000000000100" })));
		}

		public IAmazonDynamoDBStreams Streams { get; }

		public IDynamoDbCdcStateStore StateStore { get; }

		public List<GetShardIteratorRequest> Requests { get; } = [];

		public void ConfigureOptions(DynamoDbCdcOptions options)
		{
			options.StreamArn = StreamArn;
			options.TableName = "T";
			options.ProcessorName = "stale-recovery";
			options.AutoDiscoverShards = false;
		}

		public DynamoDbCdcProcessor Build(CdcOptions? cdcOptions)
		{
			var options = new DynamoDbCdcOptions();
			ConfigureOptions(options);
			return new DynamoDbCdcProcessor(
				A.Fake<IAmazonDynamoDB>(),
				Streams,
				StateStore,
				Microsoft.Extensions.Options.Options.Create(options),
				NullLogger<DynamoDbCdcProcessor>.Instance,
				cdcOptions: cdcOptions is null ? null : Microsoft.Extensions.Options.Options.Create(cdcOptions));
		}
	}
}
