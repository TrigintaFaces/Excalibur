// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Transport;

/// <summary>
/// Validates <see cref="TransportConsumerOptions"/> at startup.
/// </summary>
internal sealed class TransportConsumerOptionsValidator : IValidateOptions<TransportConsumerOptions>
{
	public ValidateOptionsResult Validate(string? name, TransportConsumerOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);
		var failures = new List<string>();
		if (options.MaxConcurrentMessages is < 1 or > 10_000)
		{
			failures.Add($"{nameof(TransportConsumerOptions.MaxConcurrentMessages)} must be between 1 and 10000.");
		}

		if (options.MaxDeliveryAttempts is < 1 or > 1_000)
		{
			failures.Add($"{nameof(TransportConsumerOptions.MaxDeliveryAttempts)} must be between 1 and 1000.");
		}

		if (options.ProcessingTimeout <= TimeSpan.Zero)
		{
			failures.Add($"{nameof(TransportConsumerOptions.ProcessingTimeout)} must be positive.");
		}

		if (options.Tenancy == EndpointTenancy.PerEndpoint && string.IsNullOrWhiteSpace(options.TenantId))
		{
			failures.Add($"{nameof(TransportConsumerOptions.TenantId)} is required when {nameof(TransportConsumerOptions.Tenancy)} is {nameof(EndpointTenancy.PerEndpoint)}.");
		}

		if (TenantId.HasSurroundingWhitespace(options.TenantId))
		{
			failures.Add(
				$"{nameof(TransportConsumerOptions.TenantId)} has leading or trailing whitespace. A tenant identifier is "
				+ "refused rather than trimmed: stores compare padded values, so the padded identifier would collide "
				+ "with its trimmed form. Configure it without the whitespace.");
		}

		return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
	}
}
