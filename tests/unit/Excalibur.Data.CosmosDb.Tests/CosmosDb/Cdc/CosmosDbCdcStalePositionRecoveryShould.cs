// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Net;
using System.Text.Json;

using Excalibur.Cdc;
using Excalibur.Dispatch;

using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Data.Tests.CosmosDb.Cdc;

/// <summary>
/// The configured <see cref="StalePositionRecoveryStrategy"/> decides what the processor does when the change
/// feed rejects its saved continuation token.
/// </summary>
/// <remarks>
/// The rejection is simulated: the feed iterator is faked to throw a <see cref="CosmosException"/> with 410
/// Gone. Which status a real account returns for a stale token is the vendor's behaviour and is not observed
/// here; the emulator cannot be made to retire a token.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "CDC")]
[Trait("Pattern", "Recovery")]
public sealed class CosmosDbCdcStalePositionRecoveryShould
{
	[Fact]
	public async Task ResetToTheBeginningAndCheckpointItWhenTheStrategyIsFallbackToEarliest()
	{
		var (client, state, saved) = Arrange(CosmosDbCdcPosition.FromContinuationToken("stale"));
		await using var processor = Create(client, state, new CdcOptions { RecoveryStrategy = StalePositionRecoveryStrategy.FallbackToEarliest });

		_ = await processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None);

		saved.ShouldHaveSingleItem().IsBeginning.ShouldBeTrue();
	}

	[Fact]
	public async Task ResetToNowWhenTheStrategyIsFallbackToLatest()
	{
		var (client, state, saved) = Arrange(CosmosDbCdcPosition.FromContinuationToken("stale"));
		await using var processor = Create(client, state, new CdcOptions { RecoveryStrategy = StalePositionRecoveryStrategy.FallbackToLatest });

		_ = await processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None);

		var reset = saved.ShouldHaveSingleItem();
		reset.ContinuationToken.ShouldBeNull();
		_ = reset.Timestamp.ShouldNotBeNull();
	}

	[Fact]
	public async Task ReportTheResetWhenTheStrategyIsInvokeCallback()
	{
		var (client, state, saved) = Arrange(CosmosDbCdcPosition.FromContinuationToken("stale"));
		CdcPositionResetEventArgs? reported = null;
		await using var processor = Create(client, state, new CdcOptions
		{
			RecoveryStrategy = StalePositionRecoveryStrategy.InvokeCallback,
			OnPositionReset = (args, _) => { reported = args; return Task.CompletedTask; },
		});

		_ = await processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None);

		_ = reported.ShouldNotBeNull();
		reported.ProcessorId.ShouldBe("poll");
		saved.ShouldHaveSingleItem().IsBeginning.ShouldBeTrue();
	}

	[Fact]
	public async Task StopWhenTheStrategyIsThrow()
	{
		var (client, state, saved) = Arrange(CosmosDbCdcPosition.FromContinuationToken("stale"));
		await using var processor = Create(client, state, new CdcOptions { RecoveryStrategy = StalePositionRecoveryStrategy.Throw });

		_ = await Should.ThrowAsync<CosmosException>(() => processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None));
		saved.ShouldBeEmpty();
	}

	[Fact]
	public async Task StopWhenThePositionIsAlreadyTheBeginningBecauseThereIsNoTokenToRecover()
	{
		var (client, state, saved) = Arrange(CosmosDbCdcPosition.Beginning());
		await using var processor = Create(client, state, new CdcOptions { RecoveryStrategy = StalePositionRecoveryStrategy.FallbackToEarliest });

		_ = await Should.ThrowAsync<CosmosException>(() => processor.ProcessBatchAsync((_, _) => Task.CompletedTask, CancellationToken.None));
		saved.ShouldBeEmpty();
	}

	private static (CosmosClient Client, ICosmosDbCdcStateStore State, List<CosmosDbCdcPosition> Saved) Arrange(CosmosDbCdcPosition stored)
	{
		var client = A.Fake<CosmosClient>();
		var database = A.Fake<Database>();
		var container = A.Fake<Container>();
		var iterator = A.Fake<FeedIterator<JsonDocument>>();
		A.CallTo(() => client.GetDatabase("db")).Returns(database);
		A.CallTo(() => database.GetContainer("source")).Returns(container);
		A.CallTo(() => container.GetChangeFeedIterator<JsonDocument>(A<ChangeFeedStartFrom>._, A<ChangeFeedMode>._, A<ChangeFeedRequestOptions>._))
			.Returns(iterator);
		A.CallTo(() => iterator.HasMoreResults).Returns(true);
		A.CallTo(() => iterator.ReadNextAsync(A<CancellationToken>._))
			.ThrowsAsync(new CosmosException("continuation token no longer valid", HttpStatusCode.Gone, 0, string.Empty, 0));

		var saved = new List<CosmosDbCdcPosition>();
		var state = A.Fake<ICosmosDbCdcStateStore>();
		A.CallTo(() => state.GetPositionAsync("poll", A<CancellationToken>._)).Returns(Task.FromResult<CosmosDbCdcPosition?>(stored));
		A.CallTo(() => state.SavePositionAsync("poll", A<CosmosDbCdcPosition>._, A<CancellationToken>._))
			.Invokes((string _, CosmosDbCdcPosition p, CancellationToken _) => saved.Add(p))
			.Returns(CdcPositionSaveOutcome.Advanced);

		return (client, state, saved);
	}

	private static CosmosDbCdcProcessor Create(CosmosClient client, ICosmosDbCdcStateStore state, CdcOptions recovery) => new(
		client,
		state,
		Microsoft.Extensions.Options.Options.Create(new CosmosDbCdcOptions
		{
			ConnectionString = "AccountEndpoint=https://unused.documents.azure.com:443/;AccountKey=dGVzdA==;",
			ProcessorName = "poll",
			DatabaseId = "db",
			ContainerId = "source",
		}),
		NullLogger<CosmosDbCdcProcessor>.Instance,
		cdcOptions: Microsoft.Extensions.Options.Options.Create(recovery));
}
