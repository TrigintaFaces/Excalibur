// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Options.Middleware;

/// <summary>
/// Refuses a <see cref="TenantIdentityOptions.DefaultTenantId"/> that carries leading or trailing whitespace.
/// </summary>
/// <remarks>
/// A padded default is a configuration error, so it is reported when the options are first read rather
/// than as a refused message on every dispatch that falls back to it.
/// </remarks>
internal sealed class TenantIdentityOptionsValidator : IValidateOptions<TenantIdentityOptions>
{
	/// <summary>Registers this validator and start-up validation. Idempotent.</summary>
	internal static void Register(IServiceCollection services)
	{
		// ValidateOnStart appends a registration on every call, so it is made once, with the validator.
		if (services.Any(static d => d.GetImplementationType() == typeof(TenantIdentityOptionsValidator)))
		{
			return;
		}

		services.TryAddEnumerable(
			ServiceDescriptor.Singleton<IValidateOptions<TenantIdentityOptions>, TenantIdentityOptionsValidator>());
		_ = services.AddOptions<TenantIdentityOptions>().ValidateOnStart();
	}

	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, TenantIdentityOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		return TenantId.HasSurroundingWhitespace(options.DefaultTenantId)
			? ValidateOptionsResult.Fail(
				$"{nameof(TenantIdentityOptions)}.{nameof(TenantIdentityOptions.DefaultTenantId)} has leading or trailing "
				+ "whitespace. A tenant identifier is refused rather than trimmed: stores compare padded values, so "
				+ "the padded default would collide with its trimmed form. Configure it without the whitespace.")
			: ValidateOptionsResult.Success;
	}
}
