// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Saga.Orchestration;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Saga.Tests.Orchestration;

/// <summary>
/// Unit tests for <see cref="DispatchOrchestrationExtensions"/>.
/// Verifies service registration behavior.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Saga")]
public sealed class DispatchOrchestrationExtensionsShould
{
	#region AddExcaliburOrchestration Tests

	[Fact]
	public void ReturnServiceCollection_ForChaining()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		var result = services.AddExcaliburOrchestration();

		// Assert
		result.ShouldBeSameAs(services);
	}

	[Fact]
	public void NotRegisterSagaStoreImplicitly()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddExcaliburOrchestration();

		// Assert (iuv3s1) - the in-memory store is NOT registered implicitly. RED on the pre-fix code,
		// which registered a keyed ISagaStore "default" + InMemorySagaStore here (the silent unsafe default).
		services.ShouldNotContain(d => d.ServiceType == typeof(ISagaStore) && d.IsKeyedService);
		services.ShouldNotContain(d => d.ServiceType == typeof(InMemorySagaStore));
	}

	[Fact]
	public void RegisterPrerequisiteValidatorThatFailsFastWithoutAStore()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddExcaliburOrchestration();

		// Assert (iuv3s1) - a startup IHostedService prerequisite validator is registered so a missing
		// saga store fails loud at host start instead of silently binding in-memory.
		services.ShouldContain(d =>
			d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
			d.ImplementationType != null &&
			d.ImplementationType.Name == "SagaPrerequisiteValidator");
	}

	[Fact]
	public void RegisterSagaCoordinator()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddExcaliburOrchestration();

		// Assert - the coordinator is the one a host resolves once a store has been chosen
		services.AddLogging();
		services.AddInMemorySagaStore();
		using var provider = services.BuildServiceProvider();
		provider.GetRequiredService<ISagaCoordinator>().ShouldBeOfType<SagaCoordinator>();
	}

	[Fact]
	public void RegisterSagaHandlingMiddleware()
	{
		// Arrange
		var services = new ServiceCollection();
		services.AddLogging();

		// Act
		services.AddExcaliburOrchestration();

		// Assert - verify the middleware is registered in the service collection
		var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IDispatchMiddleware));
		descriptor.ShouldNotBeNull();
		descriptor.ImplementationType.ShouldBe(typeof(SagaHandlingMiddleware));
	}

	[Fact]
	public void RegisterCoordinatorAsSingleton()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddExcaliburOrchestration();

		// Assert - the coordinator is a singleton. (The store is no longer registered here — iuv3s1;
		// its lifetime is asserted in SagaDefaultStoreRegistrationShould for the explicit opt-in.)
		var coordinatorDescriptor = services.FirstOrDefault(d => d.ServiceType == typeof(ISagaCoordinator));
		coordinatorDescriptor.ShouldNotBeNull();
		coordinatorDescriptor.Lifetime.ShouldBe(ServiceLifetime.Singleton);
	}

	[Fact]
	public void BeStoreNeutral_NeitherRegisteringNorOverridingASagaStore()
	{
		// Arrange — a consumer-supplied persistent "default" store.
		var services = new ServiceCollection();
		var fakeSagaStore = A.Fake<ISagaStore>();
		services.AddKeyedSingleton<ISagaStore>("default", fakeSagaStore);

		// Act
		services.AddExcaliburOrchestration();

		// Assert (iuv3s1) - orchestration is store-neutral: it neither registers its own InMemory default
		// nor adds a competing "default", so the consumer's persistent store remains the sole "default".
		var defaultDescriptors = services.Where(d =>
			d.ServiceType == typeof(ISagaStore) &&
			d.IsKeyedService &&
			Equals(d.ServiceKey, "default")).ToList();
		defaultDescriptors.Count.ShouldBe(1);
		defaultDescriptors[0].KeyedImplementationInstance.ShouldBeSameAs(fakeSagaStore);
		services.ShouldNotContain(d => d.ServiceType == typeof(InMemorySagaStore));
	}

	[Fact]
	public void NotOverrideExistingSagaCoordinator()
	{
		// Arrange
		var services = new ServiceCollection();
		var fakeCoordinator = A.Fake<ISagaCoordinator>();
		services.AddSingleton(fakeCoordinator);

		// Act
		services.AddExcaliburOrchestration();

		// Assert - should only have one registration (the original fake)
		var descriptors = services.Where(d => d.ServiceType == typeof(ISagaCoordinator)).ToList();
		descriptors.Count.ShouldBe(1);
		descriptors[0].ImplementationInstance.ShouldBeSameAs(fakeCoordinator);
	}

	[Fact]
	public void NotThrow_WhenCalledMultipleTimes()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act & Assert - should not throw
		Should.NotThrow(() =>
		{
			services.AddExcaliburOrchestration();
			services.AddExcaliburOrchestration();
			services.AddExcaliburOrchestration();
		});
	}

	[Fact]
	public void NotDuplicateMiddleware_WhenCalledMultipleTimes()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		services.AddExcaliburOrchestration();
		services.AddExcaliburOrchestration();

		// Assert - verify only one middleware registration
		var middlewareDescriptors = services.Where(d =>
			d.ServiceType == typeof(IDispatchMiddleware) &&
			d.ImplementationType == typeof(SagaHandlingMiddleware)).ToList();
		middlewareDescriptors.Count.ShouldBe(1);
	}

	#endregion
}
