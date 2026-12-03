// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization.Metadata;

using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.EventSourcing;

/// <summary>
/// The startup check an event store's options carry: a store with no type-info resolver is refused only where
/// reflection-based serialization is unavailable, and a store with one is always admitted.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Abstractions")]
[Trait("Feature", "AOT")]
public sealed class EventStoreTypeInfoResolverStartupCheckShould
{
	[Fact]
	public void RefuseAStoreWithNoResolverWhenReflectionIsUnavailable() =>
		EventSerializationDefaults.HasUsableTypeInfoResolver(null, reflectionEnabled: false).ShouldBeFalse();

	[Fact]
	public void AdmitAStoreWithAResolverWhenReflectionIsUnavailable() =>
		EventSerializationDefaults.HasUsableTypeInfoResolver(new DefaultJsonTypeInfoResolver(), reflectionEnabled: false)
			.ShouldBeTrue();

	[Fact]
	public void AdmitAStoreWithNoResolverWhenReflectionIsAvailable() =>
		EventSerializationDefaults.HasUsableTypeInfoResolver(null, reflectionEnabled: true).ShouldBeTrue();

	[Fact]
	public void TakeTheRegisteredResolverOnlyWhenTheStoreHasNone()
	{
		var registered = new DefaultJsonTypeInfoResolver();
		var configured = new DefaultJsonTypeInfoResolver();
		var services = new ServiceCollection();
		_ = services.AddKeyedSingleton<IJsonTypeInfoResolver>(EventSerializationDefaults.TypeInfoResolverServiceKey, registered);
		_ = services.AddOptions<StoreOptions>("unset")
			.UseRegisteredEventTypeInfoResolver(static o => o.Resolver, static (o, r) => o.Resolver = r);
		_ = services.AddOptions<StoreOptions>("set")
			.Configure(o => o.Resolver = configured)
			.UseRegisteredEventTypeInfoResolver(static o => o.Resolver, static (o, r) => o.Resolver = r);
		using var provider = services.BuildServiceProvider();

		var monitor = provider.GetRequiredService<IOptionsMonitor<StoreOptions>>();
		monitor.Get("unset").Resolver.ShouldBeSameAs(registered);
		monitor.Get("set").Resolver.ShouldBeSameAs(configured);
	}

	private sealed class StoreOptions
	{
		public IJsonTypeInfoResolver? Resolver { get; set; }
	}
}
