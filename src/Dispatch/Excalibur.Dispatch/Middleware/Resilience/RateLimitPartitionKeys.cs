// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Cryptography;
using System.Text;

using Excalibur.Dispatch.Features;

namespace Excalibur.Dispatch.Middleware.Resilience;

/// <summary>
/// Built-in partition keys for <see cref="Options.Middleware.RateLimitingOptions.PartitionKeySelector"/>.
/// </summary>
/// <remarks>
/// Each key returns <see langword="null"/> when the message carries no value for it, which charges the message to
/// the default partition, which is keyed by tenant (when enabled) and message type. Keys are prefixed (<c>tenant:</c>,
/// <c>user:</c>, <c>apikey:</c>, <c>ip:</c>) so that <see cref="Options.Middleware.RateLimitingOptions.PartitionLimits"/> can name them.
/// </remarks>
public static class RateLimitPartitionKeys
{
	/// <summary>Partitions by the tenant identity, as <c>tenant:{id}</c>.</summary>
	public static Func<IDispatchMessage, IMessageContext, string?> Tenant { get; } =
		static (_, context) => Prefixed("tenant:", context.GetTenantId());

	/// <summary>Partitions by the user identity, as <c>user:{id}</c>.</summary>
	public static Func<IDispatchMessage, IMessageContext, string?> User { get; } =
		static (_, context) => Prefixed("user:", context.GetUserId());

	/// <summary>
	/// Partitions by the <c>ApiKey</c> context item, as <c>apikey:{hash}</c>. The key is hashed with SHA-256, so the
	/// credential itself never becomes a partition name, a log value or a trace tag.
	/// </summary>
	public static Func<IDispatchMessage, IMessageContext, string?> ApiKey { get; } =
		static (_, context) => context.GetItem<string>("ApiKey") is { Length: > 0 } apiKey
			? "apikey:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)), 0, 8)
			: null;

	/// <summary>Partitions by the <c>ClientIp</c> context item, as <c>ip:{address}</c>.</summary>
	public static Func<IDispatchMessage, IMessageContext, string?> ClientIp { get; } =
		static (_, context) => Prefixed("ip:", context.GetItem<string>("ClientIp"));

	/// <summary>Uses the first of <paramref name="selectors"/> that finds a key.</summary>
	/// <param name="selectors">The keys to try, in order.</param>
	/// <returns>A selector returning the first non-null key, or <see langword="null"/> when none applies.</returns>
	public static Func<IDispatchMessage, IMessageContext, string?> FirstOf(
		params Func<IDispatchMessage, IMessageContext, string?>[] selectors)
	{
		ArgumentNullException.ThrowIfNull(selectors);
		var chain = selectors.ToArray();
		return (message, context) =>
		{
			foreach (var selector in chain)
			{
				if (selector(message, context) is { } key)
				{
					return key;
				}
			}

			return null;
		};
	}

	private static string? Prefixed(string prefix, string? value) =>
		string.IsNullOrEmpty(value) ? null : prefix + value;
}
