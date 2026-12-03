// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.KeyManagement;

/// <summary>
/// Boot-time refusal of the in-memory key escrow unless the host accepted it explicitly.
/// </summary>
/// <remarks>
/// Escrow exists for the day a key must be recovered. The in-memory escrow returns a receipt for every backup
/// and forgets every one of them when the process exits, so the failure is discovered exactly when recovery is
/// needed. This mirrors the key-durability gate the encryption composition already applies to a volatile key
/// provider, and resolves the escrow that actually won registration, so order and overrides do not matter.
/// </remarks>
internal sealed class KeyEscrowDurabilityValidator(IServiceProvider services) : IValidateOptions<KeyEscrowBackupOptions>
{
	/// <inheritdoc />
	public ValidateOptionsResult Validate(string? name, KeyEscrowBackupOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);

		if (options.AllowVolatileEscrow || services.GetService<IKeyEscrowService>() is not KeyEscrowBackupService)
		{
			return ValidateOptionsResult.Success;
		}

		return ValidateOptionsResult.Fail(
			"Key escrow is configured with the in-memory escrow, which loses every escrowed key when the process " +
			"exits while still returning a receipt for each backup. Register a durable escrow (for example " +
			"AddSqlServerKeyEscrow), or, for development and test hosts only, accept the volatile escrow by setting " +
			$"{nameof(KeyEscrowBackupOptions)}.{nameof(KeyEscrowBackupOptions.AllowVolatileEscrow)} to true.");
	}
}
