// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

using Excalibur.Compliance.Azure;

using Tests.Shared.Fixtures;

namespace Excalibur.Dispatch.Integration.Tests.KeyManagement.Fixtures;

/// <summary>
/// Fixture for the Lowkey Vault emulator, which implements the Azure Key Vault keys REST API including the
/// soft-delete recovery window (a deleted key is not found by name, is listed under deleted keys, and blocks
/// re-creation of its name until purged or recovered).
/// </summary>
/// <remarks>
/// The emulator serves HTTPS with a self-signed certificate and accepts any bearer token. Trust for that
/// certificate is confined to the one <see cref="HttpClient"/> this fixture owns and hands to the Azure SDK
/// clients through <see cref="AzureKeyVaultOptions.KeyClientOptions"/> and
/// <see cref="AzureKeyVaultOptions.CryptographyClientOptions"/>; nothing process-wide is changed.
/// </remarks>
public sealed class LowkeyVaultContainerFixture : ContainerFixtureBase
{
	private const int HttpsPort = 8443;

	private readonly HttpClient _httpClient = new(new HttpClientHandler
	{
		CheckCertificateRevocationList = true,
		ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
	});
	private IContainer? _container;

	/// <inheritdoc/>
	/// <remarks>
	/// Degrades rather than throwing so that a missing Docker does not take down the test host; every consumer
	/// asserts <see cref="ContainerFixtureBase.DockerAvailable"/> and FAILS (never skips) when it is false.
	/// </remarks>
	protected override bool AllowGracefulDegradation => true;

	// Refuses rather than falling back to a fixed localhost port: a default address would point a test at
	// whatever else is listening there and let it pass against a server nobody provisioned.
	private IContainer Container => _container ?? throw new InvalidOperationException(
		"The Lowkey Vault container did not start, so this fixture has no address to hand out. "
		+ "Assert DockerAvailable before using this fixture.");

	/// <summary>
	/// Gets the vault URI. The emulator registers its default vault under the host name <c>localhost</c>, and
	/// relaxed-ports mode makes it answer on whichever host port Docker mapped.
	/// </summary>
	/// <exception cref="InvalidOperationException">The container did not start.</exception>
	public Uri VaultUri => new($"https://localhost:{Container.GetMappedPublicPort(HttpsPort)}/");

	/// <summary>
	/// Builds provider options aimed at the emulator: a dummy credential, challenge-resource verification off
	/// (the emulator's host is not a Key Vault domain), and the fixture's certificate-trusting transport on
	/// both the key client and the cryptography clients.
	/// </summary>
	/// <param name="keyNamePrefix">The key name prefix scoping the provider's view of the shared vault.</param>
	/// <returns>Options for a real <see cref="AzureKeyVaultProvider"/> against the emulator.</returns>
	public AzureKeyVaultOptions CreateProviderOptions(string keyNamePrefix) => new()
	{
		VaultUri = VaultUri,
		Credential = new DummyTokenCredential(),
		KeyNamePrefix = keyNamePrefix,
		KeyClientOptions = new KeyClientOptions
		{
			DisableChallengeResourceVerification = true,
			Transport = new HttpClientTransport(_httpClient),
		},
		CryptographyClientOptions = new CryptographyClientOptions
		{
			DisableChallengeResourceVerification = true,
			Transport = new HttpClientTransport(_httpClient),
		},
	};

	/// <inheritdoc/>
	protected override async Task InitializeContainerAsync(CancellationToken cancellationToken)
	{
		_container = new ContainerBuilder()
			// Pinned exactly: a floating tag would let an emulator behaviour change move these arms.
			.WithImage("nagyesta/lowkey-vault:7.4.0")
			.WithName($"lowkey-vault-test-{Guid.NewGuid():N}")
			.WithPortBinding(HttpsPort, true)
			// Without relaxed ports the emulator matches a vault by host AND port, so a request arriving on
			// the mapped host port is answered "Unable to find active vault".
			.WithEnvironment("LOWKEY_ARGS", "--LOWKEY_VAULT_RELAXED_PORTS=true")
			.WithWaitStrategy(Wait.ForUnixContainer()
				.UntilHttpRequestIsSucceeded(r => r
					.ForPath("/ping")
					.ForPort(HttpsPort)
					.UsingTls()
					.UsingHttpMessageHandler(NewEmulatorCertificateTrustingHandler())
					.ForStatusCode(System.Net.HttpStatusCode.OK)))
			.Build();

		await _container.StartAsync(cancellationToken);
	}

	/// <inheritdoc/>
	protected override async Task DisposeContainerAsync(CancellationToken cancellationToken)
	{
		_httpClient.Dispose();

		if (_container is not null)
		{
			await _container.DisposeAsync();
		}
	}

	// Accepts the emulator's self-signed certificate. Scoped to the handler it is set on, never
	// ServicePointManager or any process-wide default.
	private static HttpClientHandler NewEmulatorCertificateTrustingHandler() => new()
	{
		ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
	};

	/// <summary>The emulator accepts any bearer token, so this returns a fixed dummy one.</summary>
	private sealed class DummyTokenCredential : TokenCredential
	{
		private static AccessToken Token => new("lowkey-vault-dummy-token", DateTimeOffset.UtcNow.AddHours(1));

		public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token;

		public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			new(Token);
	}
}

/// <summary>
/// Collection definition for tests sharing the Lowkey Vault (Azure Key Vault emulator) container.
/// </summary>
[CollectionDefinition(Name)]
public sealed class LowkeyVaultTestCollection : ICollectionFixture<LowkeyVaultContainerFixture>
{
	public const string Name = "LowkeyVault";
}
