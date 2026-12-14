// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Caching.DependencyInjection;

/// <summary>
/// Startup-time prerequisite validator that fails loud at <see cref="IHost.StartAsync" /> when the
/// configured <see cref="CacheMode" /> requires a distributed cache and no
/// <see cref="IDistributedCache" /> can be resolved.
/// </summary>
/// <remarks>
/// <para>
/// Caching fails open at RUN time: a key that cannot be derived, or a cache read or write fault,
/// skips the cache rather than failing the operation. This validator is the other phase. A consumer
/// who asks for a distributed cache and silently receives an in-process one is not degraded, they
/// are wrong in a way they cannot see: every instance holds its own copy, so reads go stale across
/// instances in exactly the deployment a distributed cache is chosen for, and nothing is logged.
/// Composition time is the only moment that misconfiguration is still cheap to fix.
/// </para>
/// <para>
/// Setting <see cref="CacheMode.Memory" /> is the opt-out, and it needs no separate marker: the mode
/// states the intent. Registering any <see cref="IDistributedCache" /> implementation also satisfies
/// this, including the in-memory one, so a test host that calls
/// <c>AddDistributedMemoryCache()</c> is unaffected.
/// </para>
/// <para>
/// AOT-safe: the probe uses <c>IServiceProvider.GetService&lt;T&gt;()</c> with concrete type
/// arguments — no reflection and no assembly scanning. Resolution happens at
/// <see cref="StartAsync" /> rather than during registration, so the order in which a consumer calls
/// <c>AddDispatchCaching</c> and their provider's own registration does not matter.
/// </para>
/// </remarks>
internal sealed class CachingPrerequisiteValidator : IHostedService, IStartupPrerequisiteValidator
{
	private readonly IServiceProvider _services;

	public CachingPrerequisiteValidator(IServiceProvider services)
	{
		_services = services ?? throw new ArgumentNullException(nameof(services));
	}

	public Task StartAsync(CancellationToken cancellationToken)
	{
		Validate();
		return Task.CompletedTask;
	}

	public void Validate()
	{
		var options = _services.GetService<IOptions<CacheOptions>>()?.Value;

		if (options is null || !options.Enabled)
		{
			// Nothing configured, or caching switched off: there is no promise to keep.
			return;
		}

		if (options.CacheMode is not (CacheMode.Distributed or CacheMode.Hybrid))
		{
			// Memory mode makes no distributed promise.
			return;
		}

		if (_services.GetService<IDistributedCache>() is not null)
		{
			return;
		}

		throw new InvalidOperationException(
			$"Caching is configured with CacheMode.{options.CacheMode}, which requires a distributed cache, but no " +
			"IDistributedCache is registered. Entries would be held in process only, so every instance would keep its " +
			"own copy and reads would go stale across instances with nothing reported. Either register a distributed " +
			"cache provider — AddDispatchCaching(IConfiguration) does this for you from the cache configuration " +
			"section, or call a provider's own registration such as AddStackExchangeRedisCache or " +
			"AddDistributedMemoryCache before building the host — or set CacheMode.Memory if an in-process cache is " +
			"what you want.");
	}

	public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
