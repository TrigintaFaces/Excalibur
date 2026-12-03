// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Middleware.Outbox;

using Xunit;

namespace Excalibur.Dispatch.Tests.Functional;

/// <summary>
/// The staging middleware the default pipeline builds takes the store a registration published. Every shipped
/// store registration publishes a keyed <c>"default"</c> store; staging must see that store, or it is inert
/// with no error.
/// </summary>
[Trait("Category", "Functional")]
[Trait("Component", "Dispatch.Core")]
[Trait("Feature", "DefaultPipelineWiring")]
public sealed class OutboxStagingStoreResolutionShould
{
	[Fact]
	public void SeeTheStoreRegisteredThroughAddOutbox()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		_ = services.AddExcalibur(static x => x.AddOutbox(static o => o.UseInMemory()));
		_ = services.AddDispatch();

		using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();

		StoreOf(scope.ServiceProvider.GetRequiredService<OutboxStagingMiddleware>())
			.ShouldBeSameAs(provider.GetRequiredKeyedService<IOutboxStore>("default"));
	}

	[Fact]
	public void SeeAStoreRegisteredOnlyUnderTheDefaultKey()
	{
		var store = A.Fake<IOutboxStore>();
		var services = new ServiceCollection();
		services.AddLogging();
		_ = services.AddKeyedSingleton("default", store);
		_ = services.AddDispatch();

		using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();

		StoreOf(scope.ServiceProvider.GetRequiredService<OutboxStagingMiddleware>()).ShouldBeSameAs(store);
	}

	[Fact]
	public void SeeTheStoreRegisteredThroughAddOutboxOfTStore()
	{
		// The shipped Dispatch entry point AddOutbox<TStore>() registers the store under the "default" key only.
		var services = new ServiceCollection();
		services.AddLogging();
		_ = services.AddOutbox<ObservableOutboxStore>();
		_ = services.AddDispatch();

		using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();

		StoreOf(scope.ServiceProvider.GetRequiredService<OutboxStagingMiddleware>())
			.ShouldBeSameAs(provider.GetRequiredKeyedService<IOutboxStore>("default"));
	}

	[Fact]
	public void StayWithoutAStoreWhenNoneIsRegistered()
	{
		// Liveness of the no-outbox host: staging resolves and holds nothing rather than failing to build.
		var services = new ServiceCollection();
		services.AddLogging();
		_ = services.AddDispatch();

		using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();

		StoreOf(scope.ServiceProvider.GetRequiredService<OutboxStagingMiddleware>()).ShouldBeNull();
	}

	private static object? StoreOf(OutboxStagingMiddleware middleware) =>
		typeof(OutboxStagingMiddleware)
			.GetField("_outboxStore", BindingFlags.Instance | BindingFlags.NonPublic)!
			.GetValue(middleware);
}
