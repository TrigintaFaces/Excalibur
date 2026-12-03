// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

using Excalibur.Compliance;
using Excalibur.Compliance.Azure;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// The client options a consumer sets on <see cref="AzureKeyVaultOptions"/> must configure the clients the
/// provider builds for itself -- the key client and every cryptography client -- because those options are
/// the only place a transport, proxy, audience or retry setting for them can be supplied.
/// </summary>
/// <remarks>
/// Each arm adds a pipeline policy through the options and requires a real provider call to pass through it.
/// The policy refuses the request after recording it, so nothing reaches the network; a provider that ignores
/// the options never invokes the policy and the recorded list stays empty.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AzureKeyVaultClientOptionsReachTheClientsShould
{
	private const string ConfiguredVault = "https://unit-tests.invalid/";

	[Fact]
	public async Task RouteKeyOperationsThroughTheConfiguredKeyClientOptions()
	{
		var policy = new RecordThenRefusePolicy();
		var keyClientOptions = new KeyClientOptions();
		keyClientOptions.AddPolicy(policy, HttpPipelinePosition.PerCall);
		using var sut = CreateProvider(o => o.KeyClientOptions = keyClientOptions);

		_ = await Should.ThrowAsync<Exception>(() => sut.GetKeyAsync("orders", CancellationToken.None));

		policy.Requests.ShouldHaveSingleItem().ShouldContain("/keys/dispatch-orders");
	}

	[Fact]
	public async Task RouteCryptoOperationsThroughTheConfiguredCryptographyClientOptions()
	{
		var policy = new RecordThenRefusePolicy();
		var cryptographyClientOptions = new CryptographyClientOptions();
		cryptographyClientOptions.AddPolicy(policy, HttpPipelinePosition.PerCall);
		using var sut = CreateProvider(o => o.CryptographyClientOptions = cryptographyClientOptions);

		_ = await Should.ThrowAsync<EncryptionException>(() => sut.UnwrapDataKeyAsync(
			"orders",
			1,
			new WrappedDataKey
			{
				CiphertextBlob = [1, 2, 3],
				WrappingKeyId = ConfiguredVault + "keys/dispatch-orders/v1",
				Algorithm = "RSA-OAEP-256",
			},
			CancellationToken.None));

		policy.Requests.ShouldNotBeEmpty("the cryptography client the provider built must carry the configured options");
		policy.Requests[0].ShouldContain("/keys/dispatch-orders/v1");
	}

	private static AzureKeyVaultProvider CreateProvider(Action<AzureKeyVaultOptions> configure)
	{
		var options = new AzureKeyVaultOptions
		{
			VaultUri = new Uri(ConfiguredVault),
			KeyNamePrefix = "dispatch-",
			Credential = new UnusedCredential(),
		};
		configure(options);

		return new AzureKeyVaultProvider(
			Microsoft.Extensions.Options.Options.Create(options),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<AzureKeyVaultProvider>.Instance);
	}

	/// <summary>Records the request it sees, then refuses it so nothing leaves the process.</summary>
	private sealed class RecordThenRefusePolicy : HttpPipelineSynchronousPolicy
	{
		public List<string> Requests { get; } = [];

		public override void OnSendingRequest(HttpMessage message)
		{
			Requests.Add(message.Request.Uri.ToString());
			throw new InvalidOperationException("Refused by the recording policy.");
		}
	}

	/// <summary>Never asked for a token: the per-call policy refuses before authentication runs.</summary>
	private sealed class UnusedCredential : TokenCredential
	{
		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("No token should be requested.");

		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("No token should be requested.");
	}
}
