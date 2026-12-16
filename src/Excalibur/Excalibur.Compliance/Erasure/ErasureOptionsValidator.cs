// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance;

using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Validates <see cref="ErasureOptions"/> at startup via the <c>ValidateOnStart</c> pipeline.
/// Performs cross-property constraint checks beyond what <see cref="System.ComponentModel.DataAnnotations"/> can express.
/// </summary>
internal sealed class ErasureOptionsValidator : IValidateOptions<ErasureOptions>
{
	/// <summary>
	/// Every bit <see cref="VerificationMethod"/> declares AND something in this framework performs.
	/// </summary>
	/// <remarks>
	/// Those two conditions have to stay the same set, which is the whole point of naming it here. A bit
	/// that is declared but performed by nothing is worse than an undeclared one: it passes validation,
	/// runs no check, and leaves a certificate free to name it. Adding a member to the enum without a
	/// code path that performs it must therefore NOT add it here.
	/// </remarks>
	private const VerificationMethod AllDefinedVerificationMethods =
		VerificationMethod.AuditLog
		| VerificationMethod.KeyManagementSystem
		| VerificationMethod.DecryptionFailure;

	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, ErasureOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		var failures = new List<string>();

		if (options.MinimumGracePeriod < TimeSpan.Zero)
		{
			failures.Add($"{nameof(ErasureOptions.MinimumGracePeriod)} must not be negative (was {options.MinimumGracePeriod}).");
		}

		if (options.DefaultGracePeriod < options.MinimumGracePeriod)
		{
			failures.Add(
				$"{nameof(ErasureOptions.DefaultGracePeriod)} ({options.DefaultGracePeriod}) " +
				$"must be >= {nameof(ErasureOptions.MinimumGracePeriod)} ({options.MinimumGracePeriod}).");
		}

		if (options.DefaultGracePeriod > options.MaximumGracePeriod)
		{
			failures.Add(
				$"{nameof(ErasureOptions.DefaultGracePeriod)} ({options.DefaultGracePeriod}) " +
				$"must be <= {nameof(ErasureOptions.MaximumGracePeriod)} ({options.MaximumGracePeriod}).");
		}

		if (options.MaximumGracePeriod > TimeSpan.FromDays(30))
		{
			failures.Add(
				$"{nameof(ErasureOptions.MaximumGracePeriod)} ({options.MaximumGracePeriod}) " +
				$"must not exceed the 30-day GDPR deadline.");
		}

		if (options.Execution.BatchSize < 1)
		{
			failures.Add($"{nameof(ErasureExecutionOptions.BatchSize)} must be >= 1 (was {options.Execution.BatchSize}).");
		}

		// A claim of zero or less is a claim that has already lapsed when it is granted, so every poll
		// re-offers the request and two instances race on every cycle. Refused at startup rather than
		// producing a store that hands out dead claims forever.
		if (options.Execution.ClaimDuration <= TimeSpan.Zero)
		{
			failures.Add(
				$"{nameof(ErasureExecutionOptions.ClaimDuration)} must be greater than zero (was "
				+ $"{options.Execution.ClaimDuration}). It is how long an executing instance holds a "
				+ "request before another may take it over; a non-positive value is granted already "
				+ "lapsed, so every poll re-offers the request and instances race on every cycle.");
		}

		if (options.Execution.MaxRetryAttempts < 0)
		{
			failures.Add($"{nameof(ErasureExecutionOptions.MaxRetryAttempts)} must be >= 0 (was {options.Execution.MaxRetryAttempts}).");
		}

		// A verification method this framework does not define is refused at start-up rather than ignored
		// at run time. Silently dropping an unknown bit is the defect this check exists to prevent: the
		// consumer asked for a check, no check ran, and the certificate they hand an auditor would name
		// what it verified without the omission ever being reported to anyone.
		//
		// Bit 4 is the live case. It was HsmAttestation, and it is refused here rather than accepted
		// because nothing could perform it -- a consumer whose configuration still carries it must learn
		// that, not have it quietly discarded.
		if ((options.VerificationMethods & ~AllDefinedVerificationMethods) != 0)
		{
			failures.Add(
				$"{nameof(ErasureOptions.VerificationMethods)} is {(int)options.VerificationMethods}, which "
				+ "carries a bit this framework does not define, so a verification the consumer asked for "
				+ "would never run and nothing would say so. Defined methods are "
				+ $"{nameof(VerificationMethod.AuditLog)} (1), {nameof(VerificationMethod.KeyManagementSystem)} "
				+ $"(2) and {nameof(VerificationMethod.DecryptionFailure)} (8). Bit 4 was HSM attestation and "
				+ "is no longer defined: this framework has no HSM abstraction and could never perform it.");
		}

		return failures.Count > 0
			? ValidateOptionsResult.Fail(failures)
			: ValidateOptionsResult.Success;
	}
}
