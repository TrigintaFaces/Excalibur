// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.DependencyInjection;
using Excalibur.Saga.Firestore;

using Shouldly;

using Tests.Shared.Conformance.Saga;

namespace Excalibur.Integration.Tests.Data.Saga;

/// <summary>Both Firestore timeout-store suites share one emulator.</summary>
[CollectionDefinition(Name)]
public sealed class FirestoreSagaTimeoutStoreCollection : ICollectionFixture<FirestoreSagaStoreContainerFixture>
{
	/// <summary>The collection name.</summary>
	public const string Name = "FirestoreSagaTimeoutStore";
}

/// <summary>
/// Binds the Firestore durable saga timeout store, resolved through <c>UseFirestore</c>, to the shared claim
/// kit against the Firestore emulator. Never skipped: an unavailable emulator fails the arm.
/// </summary>
[Collection(FirestoreSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Firestore")]
[Trait("Pattern", "STORE")]
public sealed class FirestoreSagaTimeoutStoreConformanceShould(FirestoreSagaStoreContainerFixture fixture) : SagaTimeoutStoreConformanceTestBase
{
	private readonly string _suffix = Guid.NewGuid().ToString("N");
	private ServiceProvider? _provider;

	/// <inheritdoc/>
	protected override Task<ISagaTimeoutStore> CreateStoreAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Firestore emulator must be available - real-infra conformance is never skipped.");
		var services = new ServiceCollection();
		FirestoreSagaTimeoutStoreDurableConformanceShould.Register(services, fixture, _suffix, 120, saga => saga.WithTimeouts());
		_provider = services.BuildServiceProvider();
		return Task.FromResult(_provider.GetRequiredService<ISagaTimeoutStore>());
	}

	/// <inheritdoc/>
	protected override async Task CleanupAsync()
	{
		if (_provider is not null) { await _provider.DisposeAsync().ConfigureAwait(false); }
	}
}

/// <summary>
/// Binds the Firestore durable saga timeout store to the durable kit (holds, timer recovery, leases judged on
/// the server's read time) against the Firestore emulator.
/// </summary>
[Collection(FirestoreSagaTimeoutStoreCollection.Name)]
[Trait("Category", "Integration")]
[Trait("Component", "Saga")]
[Trait("Database", "Firestore")]
[Trait("Pattern", "STORE")]
public sealed class FirestoreSagaTimeoutStoreDurableConformanceShould(FirestoreSagaStoreContainerFixture fixture)
	: SagaTimeoutDurableStoreConformanceTestBase
{
	// Private collections per arm: an arm can never start against another arm's data.
	private readonly string _suffix = Guid.NewGuid().ToString("N");

	internal static void Register(IServiceCollection services, FirestoreSagaStoreContainerFixture fixture, string suffix,
		int leaseSeconds, Action<ISagaBuilder> configureSaga)
	{
		services.AddLogging();
		services.AddExcalibur(x => x.AddSagas((ISagaBuilder saga) =>
		{
			saga.UseFirestore(firestore => firestore.ProjectId(fixture.ProjectId).EmulatorHost(fixture.EmulatorEndpoint)
				.CollectionName("sagas_" + suffix));
			configureSaga(saga);
		}));
		services.PostConfigure<FirestoreSagaOptions>(options =>
		{
			options.TimeoutCollectionName = "saga_timeouts_" + suffix;
			options.TimeoutLeaseSeconds = leaseSeconds;
		});
	}

	/// <inheritdoc/>
	protected override void ConfigureProvider(IServiceCollection services, int leaseSeconds, Action<ISagaBuilder> configureSaga) =>
		Register(services, fixture, _suffix, leaseSeconds, configureSaga);

	/// <inheritdoc/>
	protected override Task InitializeStorageAsync()
	{
		fixture.DockerAvailable.ShouldBeTrue("Firestore emulator must be available - real-infra conformance is never skipped.");
		return Task.CompletedTask;
	}

	/// <inheritdoc/>
	protected override Task CleanupAsync() => Task.CompletedTask;

	/// <inheritdoc/>
	protected override async Task CorruptScopeAsync(string tenantId, string sagaKey)
	{
		var id = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(tenantId)) + "."
			+ System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(sagaKey));
		_ = await fixture.Db.Collection("saga_timeouts_" + _suffix).Document(id)
			.UpdateAsync("doc", "{\"Timers\":5}").ConfigureAwait(false);
	}
}
