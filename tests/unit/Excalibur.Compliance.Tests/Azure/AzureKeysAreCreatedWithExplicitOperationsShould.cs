// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// Every key version this provider mints is given its permitted operations in the request, rather than left
/// to whatever the vault assigns when none are named: wrapping and unwrapping, which the provider performs,
/// and encrypting and decrypting, which a vault may require before it will wrap or unwrap.
/// </summary>
/// <remarks>
/// Each arm reads the body of the request the real Azure SDK client sent to a stub vault. A provider that
/// names no operations sends no <c>key_ops</c> member at all, and the arm fails on its absence.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AzureKeysAreCreatedWithExplicitOperationsShould
{
	private static readonly string[] MintedOperations = ["wrapKey", "unwrapKey", "encrypt", "decrypt"];

	[Fact]
	public async Task NameTheOperationsWhenProvisioningAnAbsentKey()
	{
		using var vault = new StubVault();
		using var sut = vault.CreateProvider();

		_ = await sut.CreateKeyIfAbsentAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, CancellationToken.None);

		OperationsSent(vault, "POST", "/create").ShouldBe(MintedOperations);
	}

	[Fact]
	public async Task NameTheOperationsWhenRotationCreatesTheKey()
	{
		using var vault = new StubVault();
		using var sut = vault.CreateProvider();

		var result = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		OperationsSent(vault, "POST", "/create").ShouldBe(MintedOperations);
	}

	[Fact]
	public async Task NameTheOperationsOnTheVersionARotationMints()
	{
		using var vault = new StubVault();
		_ = vault.AddVersion();
		using var sut = vault.CreateProvider();

		var result = await sut.RotateKeyAsync(StubVault.KeyId, EncryptionAlgorithm.Aes256Gcm, null, null, CancellationToken.None);

		result.Success.ShouldBeTrue(result.ErrorMessage);
		// A rotation adds its version with one create request, and that request names the operations.
		OperationsSent(vault, "POST", "/create").ShouldBe(MintedOperations);
	}

	private static string[] OperationsSent(StubVault vault, string method, string pathSuffix)
	{
		var request = vault.Requests
			.Where(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal))
			.ShouldHaveSingleItem();

		using var body = JsonDocument.Parse(request.Body);
		body.RootElement.TryGetProperty("key_ops", out var operations).ShouldBeTrue(
			$"the {method} request named no key operations; its body was {request.Body}");

		return [.. operations.EnumerateArray().Select(static o => o.GetString()!)];
	}
}
