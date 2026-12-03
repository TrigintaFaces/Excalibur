// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Security;
using Excalibur.Security.Redis;

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the Redis signature replay store.
/// </summary>
public static class RedisSignatureReplayStoreServiceCollectionExtensions
{
	/// <summary>
	/// Records accepted signatures in Redis, so a replay is refused by every instance connected to the same
	/// server, not only by the one that accepted the original.
	/// </summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configure">Optional configuration of the store's options.</param>
	/// <returns>The service collection for chaining.</returns>
	/// <remarks>
	/// The store uses the <see cref="IConnectionMultiplexer"/> registered in the container, which the host
	/// registers itself. It replaces the per-process default whether it is called before or after
	/// <c>AddMessageSigning</c>. Redis replicates asynchronously, so the guarantee is best effort across a
	/// failover.
	/// </remarks>
	public static IServiceCollection AddRedisSignatureReplayStore(
		this IServiceCollection services,
		Action<RedisSignatureReplayStoreOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(services);

		var options = services.AddOptions<RedisSignatureReplayStoreOptions>();
		if (configure is not null)
		{
			_ = options.Configure(configure);
		}

		_ = options.ValidateOnStart();
		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<RedisSignatureReplayStoreOptions>, RedisSignatureReplayStoreOptionsValidator>());

		_ = services.RemoveAll<ISignatureReplayStore>();
		_ = services.AddSingleton<ISignatureReplayStore>(static sp => new RedisSignatureReplayStore(
			sp.GetRequiredService<IConnectionMultiplexer>(),
			sp.GetRequiredService<IOptions<RedisSignatureReplayStoreOptions>>()));

		return services;
	}
}
