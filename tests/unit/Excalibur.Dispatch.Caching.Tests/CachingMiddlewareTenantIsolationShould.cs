// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

#pragma warning disable IL2026, IL3050 // Suppress for test - RequiresUnreferencedCode/RequiresDynamicCode

using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Caching;
using Excalibur.Dispatch.Features;

using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// A multi-tenant host must never cache a result when no tenant was resolved.
/// </summary>
/// <remarks>
/// The key builder folds a missing tenant into one shared segment. In a host that requires a tenant,
/// a message that reaches the cache stage without one (stage ordering, a background dispatch) would
/// otherwise share that entry with every other tenant in the same position. The single-tenant and
/// tenant-present arms are the liveness half: the guard must not switch caching off for everyone.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
[Trait("Feature", "Caching")]
public sealed class CachingMiddlewareTenantIsolationShould : IDisposable
{
	private readonly IMeterFactory _meterFactory = new TestMeterFactory();
	private readonly HybridCache _cache = A.Fake<HybridCache>();
	private readonly ICacheKeyBuilder _keyBuilder = A.Fake<ICacheKeyBuilder>();

	public CachingMiddlewareTenantIsolationShould() =>
		A.CallTo(() => _keyBuilder.CreateKey(A<IDispatchAction>._, A<IMessageContext>._)).Returns("key");

	public void Dispose() => (_meterFactory as IDisposable)?.Dispose();

	[Fact]
	public async Task SkipTheCacheWhenATenantIsRequiredAndNoneWasResolved()
	{
		var handlerRan = await InvokeAsync(requireTenant: true, tenantId: null);

		handlerRan.ShouldBeTrue("skipping the cache must still run the handler");
		CacheCalls().MustNotHaveHappened();
	}

	[Fact]
	public async Task UseTheCacheWhenATenantIsRequiredAndOneWasResolved()
	{
		_ = await InvokeAsync(requireTenant: true, tenantId: "tenant-a");

		CacheCalls().MustHaveHappened();
	}

	[Fact]
	public async Task UseTheCacheInASingleTenantHostWithNoTenant()
	{
		_ = await InvokeAsync(requireTenant: false, tenantId: null);

		CacheCalls().MustHaveHappened();
	}

	private FakeItEasy.Configuration.IAnyCallConfigurationWithNoReturnTypeSpecified CacheCalls() =>
		A.CallTo(_cache).Where(call => call.Method.Name == nameof(HybridCache.GetOrCreateAsync));

	private async Task<bool> InvokeAsync(bool requireTenant, string? tenantId)
	{
		var services = A.Fake<IServiceProvider>();
		A.CallTo(() => services.GetService(typeof(IOptions<TenantContextOptions>)))
			.Returns(MsOptions.Create(new TenantContextOptions { RequireTenant = requireTenant }));

		var logger = A.Fake<ILogger<CachingMiddleware>>();
		var middleware = new CachingMiddleware(
			_meterFactory, _cache, _keyBuilder, services,
			MsOptions.Create(new CacheOptions { Enabled = true, CacheMode = CacheMode.Distributed }), logger);

		var features = new Dictionary<Type, object>();
		if (tenantId is not null)
		{
			features[typeof(IMessageIdentityFeature)] = new MessageIdentityFeature { TenantId = tenantId };
		}

		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.Items).Returns(new Dictionary<string, object>());
		A.CallTo(() => context.Features).Returns(features);

		var handlerRan = false;
		DispatchRequestDelegate next = (_, _, _) =>
		{
			handlerRan = true;
			return new ValueTask<IMessageResult>(MessageResult.Success());
		};

		_ = await middleware.InvokeAsync(new CacheableMessage(), context, next, CancellationToken.None);
		return handlerRan;
	}

	private sealed class CacheableMessage : ICacheable<string>
	{
		public string GetCacheKey() => "tenant-isolation:1";

		public bool ShouldCache(object? result) => true;
	}

	private sealed class TestMeterFactory : IMeterFactory
	{
		private readonly List<Meter> _meters = [];

		public Meter Create(MeterOptions options)
		{
			var meter = new Meter(options);
			_meters.Add(meter);
			return meter;
		}

		public void Dispose()
		{
			foreach (var meter in _meters)
			{
				meter.Dispose();
			}
		}
	}
}
