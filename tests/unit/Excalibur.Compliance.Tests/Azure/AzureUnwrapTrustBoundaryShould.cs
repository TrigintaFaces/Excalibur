// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Azure;
using Excalibur.Compliance;

using Azure.Core;

using FakeItEasy;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// The wrapping-key URI an unwrap uses comes from the stored row, so it is data, not configuration: an unwrap
/// may only be aimed at the configured vault and at the key the caller named.
/// </summary>
/// <remarks>
/// Before the fix, the row's URI was used as given, so anyone able to write the row could point the unwrap
/// at any vault the host identity can reach. Every arm here runs before or without a reachable vault: the
/// configured vault is under <c>.invalid</c>, so a request that does go out fails as unreachable, which is
/// how the liveness arm shows that a matching URI is admitted.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AzureUnwrapTrustBoundaryShould
{
	private const string ConfiguredVault = "https://unit-tests.invalid/";

	[Fact]
	public async Task RefuseAWrappingKeyInAnotherVault()
	{
		using var sut = CreateProvider();

		var ex = await Should.ThrowAsync<EncryptionException>(() => sut.UnwrapDataKeyAsync(
			"orders", 1, Wrapped("https://attacker.invalid/keys/dispatch-orders/v1"), CancellationToken.None));

		ex.ErrorCode.ShouldBe(EncryptionErrorCode.AccessDenied, "the stored URI names a vault this provider is not configured for");
	}

	[Fact]
	public async Task RefuseAWrappingKeyThatIsNotTheNamedKey()
	{
		using var sut = CreateProvider();

		var ex = await Should.ThrowAsync<EncryptionException>(() => sut.UnwrapDataKeyAsync(
			"orders", 1, Wrapped(ConfiguredVault + "keys/dispatch-payroll/v1"), CancellationToken.None));

		ex.ErrorCode.ShouldBe(EncryptionErrorCode.AccessDenied, "the stored URI names a different key than the caller asked for");
	}

	[Fact]
	public async Task AdmitTheConfiguredVaultsVersionOfTheNamedKey()
	{
		using var sut = CreateProvider();

		var ex = await Should.ThrowAsync<EncryptionException>(() => sut.UnwrapDataKeyAsync(
			"orders", 1, Wrapped(ConfiguredVault + "keys/dispatch-orders/v1"), CancellationToken.None));

		// The request was admitted and went out; it fails only because the configured vault does not exist.
		ex.ErrorCode.ShouldBe(EncryptionErrorCode.ServiceUnavailable);
	}

	private static WrappedDataKey Wrapped(string wrappingKeyId) => new()
	{
		CiphertextBlob = [1, 2, 3],
		WrappingKeyId = wrappingKeyId,
		Algorithm = "RSA-OAEP-256",
	};

	private static AzureKeyVaultProvider CreateProvider() =>
		new(
			Microsoft.Extensions.Options.Options.Create(new AzureKeyVaultOptions
			{
				VaultUri = new Uri(ConfiguredVault),
				KeyNamePrefix = "dispatch-",
				Credential = new UnusedCredential(),
			}),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<AzureKeyVaultProvider>.Instance);

	/// <summary>
	/// A credential that is never asked for a token: these arms refuse before any call reaches the vault.
	/// Hand-written over the SDK's abstract members rather than faked.
	/// </summary>
	private sealed class UnusedCredential : TokenCredential
	{
		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("No token should be requested by an arm that refuses before the vault is called.");

		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("No token should be requested by an arm that refuses before the vault is called.");
	}
}
