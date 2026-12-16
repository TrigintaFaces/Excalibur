// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.DynamoDb;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Time.Testing;

using Shouldly;

using Tests.Shared.Conformance.Saga;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>Both DynamoDB timeout-store suites share one LocalStack container.</summary>
[CollectionDefinition(Name)]
public sealed class DynamoDbSagaTimeoutStoreCollection : ICollectionFixture<DynamoDbSagaStoreContainerFixture>
{
	/// <summary>The collection name.</summary>
	public const string Name = "DynamoDbSagaTimeoutStore";
}

/// <summary>
/// Binds the DynamoDB durable saga timeout store, resolved through <c>UseDynamoDb</c>, to the shared claim kit
/// against LocalStack's DynamoDB. Never skipped: an unavailable container fails the arm.
/// </summary>
[Collection(DynamoDbSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "DynamoDb")]
[Trait("Pattern", "STORE")]
public sealed class DynamoDbSagaTimeoutStoreConformanceShould(DynamoDbSagaStoreContainerFixture fixture)
	: SagaTimeoutStoreConformanceTestKit, IAsyncLifetime
{
	private readonly string _suffix = Guid.NewGuid().ToString("N");
	private ServiceProvider? _provider;

	/// <inheritdoc/>
	protected override Task<ISagaTimeoutStore> CreateStoreAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("LocalStack must be available - real-infra conformance is never skipped.");
		var services = new ServiceCollection();
		DynamoDbSagaTimeoutStoreDurableConformanceShould.Register(services, fixture, _suffix, 120, saga => saga.WithTimeouts());
		_provider = services.BuildServiceProvider();
		return Task.FromResult(_provider.GetRequiredService<ISagaTimeoutStore>());
	}

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		if (_provider is not null) { await _provider.DisposeAsync().ConfigureAwait(false); }
	}

	#region Kit arms — one attributed wrapper per arm; the kit itself carries no test attributes.

	/// <summary>SAFETY: the store never returns more than the batch size it was given.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue_Test() =>
		ClaimDueTimeoutsAsync_ReturnsAtMostBatchSize_WhenMoreTimeoutsAreDue();

	/// <summary>LIVENESS: the store fills the batch when at least that many timeouts are due.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue_Test() =>
		ClaimDueTimeoutsAsync_ReturnsExactlyBatchSize_WhenAtLeastThatManyAreDue();

	/// <summary>A claim is a lease: a second claimer never receives an already-claimed timeout.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout_Test() =>
		ClaimDueTimeoutsAsync_DoesNotReturnAnAlreadyClaimedTimeout();

	/// <summary>The lease holds under concurrency: each due timeout is claimed exactly once.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce_Test() =>
		ClaimDueTimeoutsAsync_UnderConcurrentClaimers_ClaimsEachDueTimeoutExactlyOnce();

	/// <summary>A non-positive batch size is refused, not read as an unbounded drain.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize_Test() =>
		ClaimDueTimeoutsAsync_RejectsNonPositiveBatchSize();

	/// <summary>A timeout that is not yet due is never claimed.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue_Test() =>
		ClaimDueTimeoutsAsync_DoesNotClaimTimeoutsThatAreNotYetDue();

	/// <summary>A future timeout stays unclaimable whatever offset expressed it.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset_Test() =>
		ClaimDueTimeoutsAsync_DoesNotClaimAFutureTimeout_ExpressedInAWesternOffset();

	/// <summary>An overdue timeout stays claimable whatever offset expressed it.</summary>
	[Fact]
	public Task ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset_Test() =>
		ClaimDueTimeoutsAsync_ClaimsAnOverdueTimeout_ExpressedInAnEasternOffset();

	/// <summary>Renewing the current claim leaves it leased and retirable by that same claim.</summary>
	[Fact]
	public Task TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable_Test() =>
		TryRenewClaimAsync_RenewsTheCurrentClaim_AndLeavesItRetirable();

	/// <summary>Renewal is conditional on the claim token, and refused once the timeout is retired.</summary>
	[Fact]
	public Task TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne_Test() =>
		TryRenewClaimAsync_RefusesAClaimThatIsNotTheCurrentOne();

	/// <summary>Fails if this suite leaves a kit arm unwired, so an arm added later cannot silently never run.</summary>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();

	#endregion
}

/// <summary>
/// Binds the DynamoDB durable saga timeout store to the durable kit against LocalStack's DynamoDB, and pins
/// the host-clock skew bound that DynamoDB's lack of a server clock imposes.
/// </summary>
[Collection(DynamoDbSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "DynamoDb")]
[Trait("Pattern", "STORE")]
public sealed class DynamoDbSagaTimeoutStoreDurableConformanceShould(DynamoDbSagaStoreContainerFixture fixture)
	: SagaTimeoutDurableStoreConformanceTestBase
{
	// A private pair of tables per arm: the arm can never start against another arm's data.
	private readonly string _suffix = Guid.NewGuid().ToString("N");

	internal static void Register(IServiceCollection services, DynamoDbSagaStoreContainerFixture fixture, string suffix,
		int leaseSeconds, Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();

		// LocalStack accepts any credentials; the SDK refuses to send none.
		services.Configure<DynamoDbSagaOptions>(options =>
		{
			options.Connection.AccessKey = "test";
			options.Connection.SecretKey = "test";
		});
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UseDynamoDb(dynamo => dynamo.ServiceUrl(fixture.ServiceUrl).TableName("sagas_" + suffix));
			configureSaga(saga);
		}));
		services.PostConfigure<DynamoDbSagaOptions>(options =>
		{
			options.TimeoutTableName = "saga_timeouts_" + suffix;
			options.TimeoutLeaseSeconds = leaseSeconds;
		});
	}

	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga) =>
		Register(services, fixture, _suffix, leaseSeconds, configureSaga);

	/// <inheritdoc/>
	protected override Task InitializeStorageAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("LocalStack must be available - real-infra conformance is never skipped.");
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => Task.CompletedTask;

	/// <inheritdoc/>
	protected override async Task CorruptScopeAsync(string tenantId, string sagaKey)
	{
		using var client = new Amazon.DynamoDBv2.AmazonDynamoDBClient(new Amazon.Runtime.BasicAWSCredentials("test", "test"),
			new Amazon.DynamoDBv2.AmazonDynamoDBConfig { ServiceURL = fixture.ServiceUrl });
		_ = await client.UpdateItemAsync(new Amazon.DynamoDBv2.Model.UpdateItemRequest
		{
			TableName = "saga_timeouts_" + _suffix,
			Key = new Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>
			{
				["id"] = new() { S = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(tenantId)) + "|" + sagaKey },
			},
			UpdateExpression = "SET #d = :d",
			ConditionExpression = "attribute_exists(id)",
			ExpressionAttributeNames = new Dictionary<string, string> { ["#d"] = "doc" },
			ExpressionAttributeValues = new Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue> { [":d"] = new() { S = "{\"Timers\":5}" } },
		}).ConfigureAwait(false);
	}

	/// <summary>
	/// DynamoDB has no server clock, so a lease is judged on each host's clock. A host running ahead of the
	/// claimer by LESS than the lease still sees the lease held; one running ahead by MORE than the lease sees
	/// it expired and takes the timeout over. This pins the documented skew bound in both directions.
	/// </summary>
	[Fact]
	public async Task HoldTheLeaseAgainstAHostSkewedBelowTheLease_AndLoseItToOneSkewedBeyondIt()
	{
		var start = DateTimeOffset.UtcNow;
		var claimer = StoreAt(start);
		await claimer.ScheduleTimeoutAsync(new SagaTimeout(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "Saga", "Timeout",
			null, start.AddMinutes(-1), start.AddMinutes(-2)), CancellationToken.None);
		var claim = (await claimer.ClaimDueTimeoutsAsync(start, 1, CancellationToken.None)).ShouldHaveSingleItem();

		var withinBound = StoreAt(start.AddSeconds(30));
		(await WaitForIndexedClaimAsync(withinBound, start.AddSeconds(30), expectClaim: false)).ShouldBeNull(
			"a host 30s ahead of the claimer must still see a 60s lease as held");

		var beyondBound = StoreAt(start.AddSeconds(61));
		var stolen = (await WaitForIndexedClaimAsync(beyondBound, start.AddSeconds(61), expectClaim: true)).ShouldNotBeNull(
			"a host more than one lease ahead of the claimer sees the lease as expired: that is the documented skew bound");
		stolen.ClaimToken.ShouldNotBe(claim.ClaimToken);
		(await claimer.MarkDeliveredAsync(claim, CancellationToken.None)).ShouldBe(SagaTimeoutRetirementOutcome.Superseded);
	}

	private ISagaTimeoutStore StoreAt(DateTimeOffset now)
	{
		var services = new ServiceCollection();
		services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
		services.AddSingleton<Excalibur.Dispatch.ITenantContext>(new SingleTenant());
		Register(services, fixture, _suffix, 60, _ => { });
		return services.BuildServiceProvider().GetRequiredService<ISagaTimeoutStore>();
	}

	// The lease index is eventually consistent, so a positive answer is polled for; a negative one is
	// sampled over the same window, which is what makes "never claimed" mean more than "not yet indexed".
	private static async Task<ClaimedSagaTimeout?> WaitForIndexedClaimAsync(ISagaTimeoutStore store, DateTimeOffset asOf, bool expectClaim)
	{
		for (var attempt = 0; attempt < 20; attempt++)
		{
			if ((await store.ClaimDueTimeoutsAsync(asOf, 1, CancellationToken.None)).SingleOrDefault() is { } claim) { return claim; }
			await Task.Delay(TimeSpan.FromMilliseconds(expectClaim ? 100 : 50)); // delay-ok: index propagation window on LocalStack
		}

		return null;
	}

	private sealed class SingleTenant : Excalibur.Dispatch.ITenantContext
	{
		public string? TenantId => Excalibur.Dispatch.TenantDefaults.DefaultTenantId;

		public bool HasTenant => true;
	}
}
