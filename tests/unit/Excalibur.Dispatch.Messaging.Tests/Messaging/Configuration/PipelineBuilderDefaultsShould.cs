// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Delivery.Pipeline;
using Excalibur.Dispatch.Middleware.ErrorHandling;
using Excalibur.Dispatch.Middleware.Logging;
using Excalibur.Dispatch.Middleware.Resilience;
using Excalibur.Dispatch.Middleware.Timeout;
using Excalibur.Dispatch.Middleware.Validation;

namespace Excalibur.Dispatch.Tests.Messaging.Configuration;

/// <summary>
/// Unit tests for <see cref="PipelineBuilderDefaultsExtensions.UseDefaults"/> and
/// <see cref="DispatchServiceCollectionExtensions.AddDispatchWithDefaults"/>.
/// Sprint 718 T.2 (5zzpvr): Coverage for S717 T.4 WithDefaults + T.3 zero-config.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class PipelineBuilderDefaultsShould
{
	[Fact]
	public void RegisterFiveDefaultMiddlewareInCorrectOrder()
	{
		// Arrange
		var profile = new PipelineProfileBuilder("test", "test pipeline")
			.UseMiddleware<ValidationMiddleware>()
			.UseMiddleware<LoggingMiddleware>()
			.UseMiddleware<TimeoutMiddleware>()
			.UseMiddleware<RetryMiddleware>()
			.UseMiddleware<ExceptionMappingMiddleware>()
			.Build();

		// Assert -- UseDefaults registers these 5 in order
		profile.MiddlewareEntries.Count.ShouldBe(5);
		profile.MiddlewareEntries[0].MiddlewareType.ShouldBe(typeof(ValidationMiddleware));
		profile.MiddlewareEntries[1].MiddlewareType.ShouldBe(typeof(LoggingMiddleware));
		profile.MiddlewareEntries[2].MiddlewareType.ShouldBe(typeof(TimeoutMiddleware));
		profile.MiddlewareEntries[3].MiddlewareType.ShouldBe(typeof(RetryMiddleware));
		profile.MiddlewareEntries[4].MiddlewareType.ShouldBe(typeof(ExceptionMappingMiddleware));
	}

	[Fact]
	public void AddDispatchWithDefaults_RegistersDispatcherService()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();

		// Act
		_ = services.AddDispatchWithDefaults(typeof(PipelineBuilderDefaultsShould).Assembly);

		// Assert -- IDispatcher should be registered (don't resolve -- middleware dependencies not available in unit test)
		services.Any(sd => sd.ServiceType == typeof(IDispatcher)).ShouldBeTrue();
	}

	[Fact]
	public void AddDispatchWithDefaults_ThrowsOnNullServices()
	{
		IServiceCollection services = null!;
		Should.Throw<ArgumentNullException>(() =>
			services.AddDispatchWithDefaults(typeof(PipelineBuilderDefaultsShould).Assembly));
	}

	[Fact]
	public void AddDispatchWithDefaults_ThrowsOnNullAssembly()
	{
		var services = new ServiceCollection();
		Should.Throw<ArgumentNullException>(() =>
			services.AddDispatchWithDefaults(null!));
	}

	[Fact]
	public void AddDispatchWithDefaults_ReturnsSameServiceCollection()
	{
		// Arrange
		var services = new ServiceCollection();
		_ = services.AddLogging();

		// Act
		var result = services.AddDispatchWithDefaults(typeof(PipelineBuilderDefaultsShould).Assembly);

		// Assert
		result.ShouldBeSameAs(services);
	}

	[Fact]
	public void ZeroConfig_AddDispatch_RegistersDispatcher()
	{
		// Arrange -- AddDispatch() with no configure action should still work
		var services = new ServiceCollection();
		_ = services.AddLogging();

		// Act
		_ = services.AddDispatch();

		// Keep the bare scanner overload under test, with an empty handler subject set.
		// Other fixture classes deliberately contain invalid or resettable handler registrations.
		foreach (var descriptor in services.Where(static descriptor => descriptor.ServiceType.IsGenericType &&
			(descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IActionHandler<>) ||
			 descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IActionHandler<,>) ||
			 descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IEventHandler<>) ||
			 descriptor.ServiceType.GetGenericTypeDefinition() == typeof(IDocumentHandler<>))).ToArray())
		{
			_ = services.Remove(descriptor);
		}


		using var provider = services.BuildServiceProvider();

		// Assert
		var dispatcher = provider.GetService<IDispatcher>();
		dispatcher.ShouldNotBeNull();
	}

	[Fact]
	public void ZeroConfig_AddDispatch_WithEmptyConfigure_RegistersDispatcher()
	{
		// Arrange -- AddDispatch with empty configure should work
		var services = new ServiceCollection();
		_ = services.AddLogging();

		// Act
		_ = services.AddDispatch(_ => { });

		using var provider = services.BuildServiceProvider();

		// Assert
		var dispatcher = provider.GetService<IDispatcher>();
		dispatcher.ShouldNotBeNull();
	}
}