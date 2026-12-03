// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Excalibur.Dispatch.Integration.Tests.Compliance;

/// <summary>
/// The erasure service schedules a request from the registered <see cref="TimeProvider"/>, so the durable
/// stores must decide whether it is due from that same clock. Resolved through the real registration path,
/// against real engines.
/// </summary>
[IntegrationTest]
[Collection(ContainerCollections.SqlServer)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.SqlServer)]
public sealed class SqlServerErasureStoreDecidesDueOnTheInjectedClockShould(SqlServerFixture fixture)
{
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	[Fact]
	public Task Offer_and_grant_a_request_due_by_the_injected_clock() =>
		ErasureClockArms.OfferAndGrantWhenDueAsync(clock => ErasureClockArms.Build(clock, s => s.AddSqlServerErasureStore(o =>
		{
			o.ConnectionString = fixture.ConnectionString;
			o.SchemaName = "compliance";
			o.RequestsTableName = $"ErasureRequests_{_suffix}";
			o.CertificatesTableName = $"ErasureCertificates_{_suffix}";
			o.DestroyedKeysTableName = $"ErasureDestroyedKeys_{_suffix}";
			o.DestructionIntentsTableName = $"ErasureDestructionIntents_{_suffix}";
			o.MintedKeysTableName = $"ErasureMintedKeys_{_suffix}";
			o.TokenFingerprintTableName = $"ErasureTokenFingerprint_{_suffix}";
			o.RetentionDeclarationsTableName = $"ErasureRetentionDeclarations_{_suffix}";
			o.AutoCreateSchema = true;
		})));
}

/// <inheritdoc cref="SqlServerErasureStoreDecidesDueOnTheInjectedClockShould"/>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
public sealed class PostgresErasureStoreDecidesDueOnTheInjectedClockShould(PostgresFixture fixture)
{
	private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

	[Fact]
	public Task Offer_and_grant_a_request_due_by_the_injected_clock() =>
		ErasureClockArms.OfferAndGrantWhenDueAsync(clock => ErasureClockArms.Build(clock, s => s.AddPostgresErasureStore(o =>
		{
			o.ConnectionString = fixture.ConnectionString;
			o.RequestsTableName = $"erasure_requests_{_suffix}";
			o.CertificatesTableName = $"erasure_certificates_{_suffix}";
			o.DestroyedKeysTableName = $"erasure_destroyed_keys_{_suffix}";
			o.DestructionIntentsTableName = $"erasure_destruction_intents_{_suffix}";
			o.MintedKeysTableName = $"erasure_minted_keys_{_suffix}";
			o.TokenFingerprintTableName = $"erasure_token_fingerprint_{_suffix}";
			o.RetentionDeclarationsTableName = $"erasure_retention_declarations_{_suffix}";
			o.AutoCreateSchema = true;
		})));
}

internal static class ErasureClockArms
{
	private const string Pepper = "test-pepper-0123456789abcdef0123456789ab";

	public static ServiceProvider Build(TimeProvider clock, Action<IServiceCollection> addStore)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(clock);
		_ = services.Configure<DataSubjectHashingOptions>(o => o.Pepper = Pepper);
		addStore(services);
		return services.BuildServiceProvider();
	}

	/// <summary>
	/// SAFETY and LIVENESS on one store. A request scheduled seven days out is not due on a clock at "now" and
	/// is due on a clock ten days ahead — on that injected clock, not the wall clock.
	/// </summary>
	public static async Task OfferAndGrantWhenDueAsync(Func<TimeProvider, ServiceProvider> build)
	{
		var wallNow = DateTimeOffset.UtcNow;
		var clock = new FakeTimeProvider(wallNow);
		await using var provider = build(clock);
		var store = provider.GetRequiredService<IErasureStore>();
		var query = provider.GetRequiredService<IErasureQueryStore>();

		var request = new ErasureRequest
		{
			DataSubjectId = "subject-" + Guid.NewGuid().ToString("N"),
			IdType = DataSubjectIdType.UserId,
			LegalBasis = ErasureLegalBasis.DataSubjectRequest,
			RequestedBy = "test",
		};
		await store.SaveRequestAsync(request, wallNow.AddDays(7), CancellationToken.None);

		// Not due on a clock at now: neither offered nor claimable.
		(await query.GetScheduledRequestsAsync(100, CancellationToken.None)).ShouldNotContain(r => r.RequestId == request.RequestId);
		(await store.ClaimForExecutionAsync(request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None))
			.Outcome.ShouldBe(ErasureClaimOutcome.NotDue);

		// Due once the INJECTED clock passes the scheduled instant, although the wall clock has not.
		clock.Advance(TimeSpan.FromDays(10));
		(await query.GetScheduledRequestsAsync(100, CancellationToken.None)).ShouldContain(r => r.RequestId == request.RequestId);
		(await store.ClaimForExecutionAsync(request.RequestId, ErasureRequestStatus.Scheduled, TimeSpan.FromMinutes(5), CancellationToken.None))
			.Outcome.ShouldBe(ErasureClaimOutcome.Granted);
	}
}
