// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection.Fencing;
using Excalibur.LeaderElection.MongoDB;

using MongoDB.Bson;
using MongoDB.Driver;

using Excalibur.Testing.Conformance;
using Tests.Shared.Fixtures;

namespace Excalibur.Integration.Tests.LeaderElection;

/// <summary>
/// Runs the fencing-contract conformance arms against the MongoDB provider on a real server.
/// </summary>
/// <remarks>
/// <para>
/// THIS PROVIDER DOES NOT MINT. It reads the fencing counter carried on the election's lock document, which
/// the election advances inside the same atomic <c>findOneAndUpdate</c> that grants a claim. So the marks
/// these arms need are established by writing the lock document directly, and the value returned is the
/// value WRITTEN, never the provider's own read -- otherwise the read-back arm would compare a read with
/// itself. That the election advances the counter correctly on a real handover, including under
/// concurrent contention, is covered by <see cref="MongoDbLeaderElectionFencingShould"/> against the same
/// fixture, which is the concurrency arm the base's read-native gate says this suite owes.
/// </para>
/// <para>
/// The lock document can exist while carrying no counter: earlier versions' documents, a document written
/// by another tool, or one created by the upgrade seed before any acquisition. So this suite declares the
/// unadvanced-mark state and constructs it. Each test-class instance gets its own database.
/// </para>
/// </remarks>
[Trait("Category", "Conformance")]
[Trait("Category", "Integration")]
[Trait("Component", "LeaderElection")]
[Trait("Database", "MongoDB")]
public sealed class MongoDbFencingTokenProviderConformanceShould
	: FencingTokenProviderConformanceTestKit, IAsyncLifetime, IClassFixture<MongoDbContainerFixture>
{
	/// <inheritdoc/>
	protected override CancellationToken TestCancellationToken => TestContext.Current.CancellationToken;

	[Fact]
	public override Task GetTokenAsync_ReturnsNull_WhenNoTokenWasEverIssued() => base.GetTokenAsync_ReturnsNull_WhenNoTokenWasEverIssued();

	[Theory]
	[InlineData(long.MinValue)]
	[InlineData(-1L)]
	[InlineData(0L)]
	[InlineData(1L)]
	[InlineData(2L)]
	[InlineData(long.MaxValue)]
	public override Task ValidateTokenAsync_RefusesEveryToken_WhenNoTokenWasEverIssued(long presented) => base.ValidateTokenAsync_RefusesEveryToken_WhenNoTokenWasEverIssued(presented);

	[Fact]
	public override Task UnadvancedMark_IsReportedAsNoTokenAndRefusesEveryToken() => base.UnadvancedMark_IsReportedAsNoTokenAndRefusesEveryToken();

	[Fact]
	public override Task EstablishedToken_IsStrictlyPositive() => base.EstablishedToken_IsStrictlyPositive();

	[Fact]
	public override Task GetTokenAsync_ReturnsTheEstablishedToken() => base.GetTokenAsync_ReturnsTheEstablishedToken();

	[Fact]
	public override Task EstablishToken_IsStrictlyMonotonicAcrossHandovers() => base.EstablishToken_IsStrictlyMonotonicAcrossHandovers();

	[Fact]
	public override Task ValidateTokenAsync_AdmitsThePinnedIncumbentToken() => base.ValidateTokenAsync_AdmitsThePinnedIncumbentToken();

	[Fact]
	public override Task ValidateTokenAsync_RefusesTheSupersededToken_AfterAHandover() => base.ValidateTokenAsync_RefusesTheSupersededToken_AfterAHandover();

	[Fact]
	public override Task ConcurrentEstablishes_YieldDistinctTokens() => base.ConcurrentEstablishes_YieldDistinctTokens();

	[Fact]
	public override Task ConformanceSuite_ShouldWireEveryArm() => base.ConformanceSuite_ShouldWireEveryArm();

	private readonly MongoDbContainerFixture _fixture;
	private readonly string _databaseName = "fenceconf_" + Guid.NewGuid().ToString("N");
	private ServiceProvider? _services;

	public MongoDbFencingTokenProviderConformanceShould(MongoDbContainerFixture fixture) => _fixture = fixture;

	/// <inheritdoc/>
	protected override Task<IFencingTokenProvider> CreateProviderAsync()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"the fencing contract is a split-brain safety control, so its conformance arms must never be "
			+ "skipped for want of a container");

		var services = new ServiceCollection();
		_ = services.AddSingleton<IMongoClient>(new MongoClient(_fixture.ConnectionString));
		_ = services.Configure<MongoDbLeaderElectionOptions>(o =>
		{
			o.ConnectionString = _fixture.ConnectionString;
			o.DatabaseName = _databaseName;
			o.CollectionName = "leader_elections";
		});
		_ = services.AddMongoDbFencingTokenProvider();
		_services = services.BuildServiceProvider();

		return Task.FromResult(_services.GetRequiredService<IFencingTokenProvider>());
	}

	/// <inheritdoc/>
	protected override bool ProviderMintsItsOwnTokens => false;

	/// <inheritdoc/>
	protected override bool StoreCanHoldAnUnadvancedMark => true;

	/// <inheritdoc/>
	protected override async Task<long> EstablishTokenAsync(string resourceId)
	{
		// The same increment the acquisition pipeline performs on a takeover, written to the real document.
		var written = await Locks().FindOneAndUpdateAsync(
				Builders<BsonDocument>.Filter.Eq("_id", resourceId),
				Builders<BsonDocument>.Update.Inc("fencingToken", 1L).Set("candidateId", "conformance-" + Guid.NewGuid().ToString("N")),
				new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
				TestCancellationToken)
			.ConfigureAwait(false);
		return written["fencingToken"].ToInt64();
	}

	/// <inheritdoc/>
	protected override Task CreateUnadvancedMarkAsync(string resourceId) =>
		Locks().InsertOneAsync(
			new BsonDocument { { "_id", resourceId }, { "candidateId", "someone" }, { "expiresAt", DateTime.UtcNow.AddMinutes(5) } },
			cancellationToken: TestCancellationToken);

	private IMongoCollection<BsonDocument> Locks() =>
		new MongoClient(_fixture.ConnectionString).GetDatabase(_databaseName).GetCollection<BsonDocument>("leader_elections");

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		if (_services is not null)
		{
			await _services.DisposeAsync().ConfigureAwait(false);
			_services = null;
		}
	}
}
