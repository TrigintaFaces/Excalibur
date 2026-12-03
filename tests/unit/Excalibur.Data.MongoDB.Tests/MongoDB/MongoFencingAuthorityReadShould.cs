// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.LeaderElection.MongoDB;

using FakeItEasy;

using Microsoft.Extensions.Options;

using MongoDB.Driver;

using Shouldly;

using Xunit;

using Lock = Excalibur.LeaderElection.MongoDB.MongoDbLeaderElectionDocument;

namespace Excalibur.Data.MongoDB.Tests.MongoDB;

/// <summary>
/// The MongoDB fencing reader consults the primary with linearizable read concern, bounded by the configured
/// timeout, and reads the counter carried on the election's lock document.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "LeaderElection")]
[Trait("Pattern", "Regression")]
public sealed class MongoFencingAuthorityReadShould
{
	[Fact]
	public async Task ReadTheLockDocumentCounterFromAPrimaryLinearizableBoundedHandle()
	{
		var client = A.Fake<IMongoClient>();
		var database = A.Fake<IMongoDatabase>();
		var original = A.Fake<IMongoCollection<Lock>>();
		var primary = A.Fake<IMongoCollection<Lock>>();
		var reader = A.Fake<IMongoCollection<Lock>>();
		string? collectionName = null;
		A.CallTo(() => client.GetDatabase(A<string>._, A<MongoDatabaseSettings>._)).Returns(database);
		A.CallTo(() => database.GetCollection<Lock>(A<string>._, A<MongoCollectionSettings>._))
			.ReturnsLazily((string name, MongoCollectionSettings _) => { collectionName = name; return original; });
		A.CallTo(() => original.WithReadPreference(ReadPreference.Primary)).Returns(primary);
		A.CallTo(() => primary.WithReadConcern(ReadConcern.Linearizable)).Returns(reader);
		IMongoCollection<Lock>? usedReader = null;
		TimeSpan? maxTime = null;
		using var cancellation = new CancellationTokenSource();
		IMongoCollection<Lock>[] handles = [original, primary, reader];
		foreach (var handle in handles)
		{
			A.CallTo(() => handle.FindAsync(A<FilterDefinition<Lock>>._, A<FindOptions<Lock, Lock>>._, A<CancellationToken>._))
				.ReturnsLazily((FilterDefinition<Lock> _, FindOptions<Lock, Lock> options, CancellationToken token) =>
				{
					token.ShouldBe(cancellation.Token);
					usedReader = handle;
					maxTime = options.MaxTime;
					var cursor = A.Fake<IAsyncCursor<Lock>>();
					A.CallTo(() => cursor.Current).Returns([new() { ResourceName = "resource", FencingToken = 10 }]);
					A.CallTo(() => cursor.MoveNextAsync(A<CancellationToken>._)).ReturnsNextFromSequence(true, false);
					return Task.FromResult(cursor);
				});
		}

		var store = new MongoDbFencingTokenProvider(client, Options.Create(new MongoDbLeaderElectionOptions
		{
			TimeoutInSeconds = 7,
			CollectionName = "locks",
		}));

		(await store.GetTokenAsync("resource", cancellation.Token)).ShouldBe(10L);
		usedReader.ShouldBeSameAs(reader, "reads must not fall back to a secondary or a non-linearizable handle");
		maxTime.ShouldBe(TimeSpan.FromSeconds(7));
		collectionName.ShouldBe("locks", "the counter lives on the election's own lock collection");
	}
}
