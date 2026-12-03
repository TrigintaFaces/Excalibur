// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;
using System.Net;
using System.Reflection;

using Excalibur.Compliance;
using Excalibur.Compliance.Vault;

using FakeItEasy;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

using VaultSharp;
using VaultSharp.Core;
using VaultSharp.V1;
using VaultSharp.V1.AuthMethods.Token;
using VaultSharp.V1.Commons;
using VaultSharp.V1.SecretsEngines;
using VaultSharp.V1.SecretsEngines.Transit;

namespace Excalibur.Compliance.Tests.Vault;

/// <summary>
/// A Vault key is reported as FIPS-compliant only when the host says the Vault server is a FIPS build.
/// </summary>
/// <remarks>
/// Nothing in a Transit response says whether the server is a FIPS 140 validated build, so the provider
/// cannot measure it. It used to report every key as compliant, which let a FIPS-required encryption pass
/// against a non-FIPS server and hand an auditor a false attestation.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class VaultFipsAttestationShould
{
	private const string KeyId = "orders";

	[Fact]
	public async Task NotReportAKeyAsFipsCompliant_ByDefault()
	{
		var provider = CreateProvider(OneVersion());

		var metadata = await provider.GetKeyVersionAsync(KeyId, 1, CancellationToken.None);

		metadata.ShouldNotBeNull();
		metadata!.IsFipsCompliant.ShouldBeFalse("nothing established that this Vault server is a FIPS build");
	}

	[Fact]
	public async Task ReportAKeyAsFipsCompliant_WhenTheHostDeclaresAFipsBuild()
	{
		var provider = CreateProvider(OneVersion(), static o => o.FipsMode = true);

		var metadata = await provider.GetKeyVersionAsync(KeyId, 1, CancellationToken.None);

		metadata.ShouldNotBeNull();
		metadata!.IsFipsCompliant.ShouldBeTrue();
	}

	private static EncryptionKeyInfo OneVersion() => new()
	{
		LatestVersion = 1,
		Type = TransitKeyType.aes256_gcm96,
		DeletionAllowed = false,
		Keys = new Dictionary<string, object>(StringComparer.Ordinal)
		{
			["1"] = new Dictionary<string, object>(StringComparer.Ordinal)
			{
				["creation_time"] = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture),
			},
		},
	};

	private static VaultKeyProvider CreateProvider(EncryptionKeyInfo keyInfo, Action<VaultOptions>? configure = null)
	{
		var options = new VaultOptions
		{
				VaultUri = new Uri("http://127.0.0.1:8200"),
				Keys = new() { KeyNamePrefix = "dispatch-" },
				Auth =
				{
					AuthMethod = VaultAuthMethod.Token,
					Token = "unit-token"
				}
		};
		configure?.Invoke(options);
		var provider = new VaultKeyProvider(
			Microsoft.Extensions.Options.Options.Create(options),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<VaultKeyProvider>.Instance);

		var transit = A.Fake<ITransitSecretsEngine>();
		_ = A.CallTo(() => transit.ReadEncryptionKeyAsync(A<string>._, A<string>._, A<string?>._))
			.Returns(Task.FromResult(new Secret<EncryptionKeyInfo> { Data = keyInfo }));

		var secrets = A.Fake<ISecretsEngine>();
		var v1 = A.Fake<IVaultClientV1>();
		_ = A.CallTo(() => v1.Secrets).Returns(secrets);
		_ = A.CallTo(() => secrets.Transit).Returns(transit);

		// The suspension marker lives in KV, and an unreachable mount must not be mistaken for "not
		// suspended" — so the read is answered as a plain absence rather than left to a dummy.
		var kv2 = A.Fake<VaultSharp.V1.SecretsEngines.KeyValue.V2.IKeyValueSecretsEngineV2>();
		var kv = A.Fake<VaultSharp.V1.SecretsEngines.KeyValue.IKeyValueSecretsEngine>();
		_ = A.CallTo(() => secrets.KeyValue).Returns(kv);
		_ = A.CallTo(() => kv.V2).Returns(kv2);
		A.CallTo(kv2)
			.Where(static call => call.Method.Name == "ReadSecretAsync")
			.WithReturnType<Task<Secret<SecretData>>>()
			.ReturnsLazily(static _ => throw new VaultApiException(HttpStatusCode.NotFound, "no such secret"));

		var client = new VaultClient(
			new VaultClientSettings("http://127.0.0.1:8200", new TokenAuthMethodInfo("unit-token")));

		SetPrivateField(client, "<V1>k__BackingField", v1);
		SetPrivateField(provider, "_vaultClient", client);

		return provider;
	}

	private static void SetPrivateField<T>(object instance, string fieldName, T value)
	{
		var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
		field.ShouldNotBeNull();
		field!.SetValue(instance, value);
	}
}
