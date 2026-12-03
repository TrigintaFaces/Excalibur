// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Azure;
using Azure.Security.KeyVault.Keys;

using Excalibur.Compliance.Azure;

using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Azure;

/// <summary>
/// Azure Key Vault versions are opaque identifiers with no ordinal, so this provider derives an integer from
/// each one — and that derivation is not injective. When two of a key's versions derive the same number, the
/// lookup must refuse rather than resolve one of them.
/// </summary>
/// <remarks>
/// <para>
/// <b>What resolving one of them costs.</b> The metadata returned carries the REQUESTED number while naming a
/// different version's material. A decrypt then fetches the wrong key, and because the number is bound into
/// the AES-GCM associated data the tag fails to verify — so the consumer sees a corrupt-ciphertext error for a
/// value whose key is present and perfectly healthy, with nothing anywhere naming the collision.
/// </para>
/// <para>
/// <b>Why the derivation is still there rather than deleted.</b> The number it produces is written onto every
/// envelope encrypted under an Azure-backed key, is what a decrypt uses to find the key again, and is bound
/// into the authentication tag. Changing it — to an ordering-based index, a wider hash, or a constant — makes
/// every value already encrypted under an Azure key undecryptable twice over. So the collision is guarded
/// rather than removed, and these arms are that guard.
/// </para>
/// <para>
/// <b>The colliding pair is FOUND, not hardcoded.</b> A pinned pair would stop being a collision the moment
/// the derivation changed, and the arm would then pass while proving nothing. Searching for a real pair
/// through the provider's own derivation keeps the arm bound to whatever the derivation currently is.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnAmbiguousAzureVersionNumberIsRefusedShould
{
	private const string KeyId = "dispatch-orders";
	private const string VaultUri = "https://unit-tests.vault.azure.net/";

	/// <summary>
	/// The premise, measured rather than asserted: the derivation maps two distinct Azure versions to one
	/// number.
	/// </summary>
	/// <remarks>
	/// If this ever fails because no collision can be found, the derivation has become injective and the
	/// refusal below is no longer reachable — at which point the guard should be revisited, not deleted
	/// silently. That is why the premise has its own arm.
	/// </remarks>
	[Fact]
	public void ShowThatTwoDistinctVersionsCanDeriveTheSameNumber()
	{
		var (first, second, number) = FindCollidingVersions();

		first.ShouldNotBe(second, "the two Azure version identifiers must be genuinely different.");
		DeriveVersionNumber(first).ShouldBe(number);
		DeriveVersionNumber(second).ShouldBe(number);
	}

	/// <summary>
	/// SAFETY, and the RED arm. A version number two of the key's versions map to is refused, not resolved.
	/// </summary>
	/// <remarks>
	/// RED input: a key whose versions include a colliding pair, looked up by the number they share. Before the
	/// guard, the first match in enumeration order was returned and stamped with the requested number.
	/// </remarks>
	[Fact]
	public async Task RefuseToResolveANumberThatTwoVersionsShare()
	{
		var (first, second, number) = FindCollidingVersions();

		using var sut = CreateProvider(VersionsOf(first, second));

		var ex = await Should.ThrowAsync<EncryptionException>(
			() => sut.GetKeyVersionAsync(KeyId, number, TestContext.Current.CancellationToken))
			.ConfigureAwait(true);

		ex.Message.ShouldContain(
			first,
			customMessage: "the refusal must name the ambiguous versions, or an operator cannot act on it.");
		ex.Message.ShouldContain(second);
	}

	/// <summary>
	/// LIVENESS. A number exactly one version maps to still resolves.
	/// </summary>
	/// <remarks>
	/// Without this, a lookup that refused EVERY version number would satisfy the arm above — which is the
	/// cheapest way never to answer about the wrong version and the most expensive way to be wrong.
	/// </remarks>
	[Fact]
	public async Task StillResolveANumberOnlyOneVersionMapsTo()
	{
		var (first, second, _) = FindCollidingVersions();

		// Only the first of the colliding pair is present, so its number is unambiguous.
		using var sut = CreateProvider(VersionsOf(first));

		var metadata = await sut.GetKeyVersionAsync(KeyId, DeriveVersionNumber(first), TestContext.Current.CancellationToken)
			.ConfigureAwait(true);

		metadata.ShouldNotBeNull(
			"an unambiguous version must still resolve; refusing everything is not a fix.");
		metadata.Version.ShouldBe(DeriveVersionNumber(first));
		_ = second;
	}

	/// <summary>
	/// LIVENESS. A number no version maps to is still reported absent rather than refused.
	/// </summary>
	/// <remarks>
	/// "Not found" and "ambiguous" are different answers and must stay different: a caller that cannot tell
	/// them apart cannot tell a version that never existed from one this provider declines to identify.
	/// </remarks>
	[Fact]
	public async Task StillReportANumberNoVersionMapsToAsAbsent()
	{
		var (first, _, _) = FindCollidingVersions();

		using var sut = CreateProvider(VersionsOf(first));

		var absent = DeriveVersionNumber(first) == 1 ? 2 : 1;

		var metadata = await sut.GetKeyVersionAsync(KeyId, absent, TestContext.Current.CancellationToken)
			.ConfigureAwait(true);

		metadata.ShouldBeNull();
	}

	/// <summary>
	/// A wrapped envelope records its version's URI, and that resolves exactly the version that wrapped it even
	/// when its number is shared, so the value is readable rather than refused.
	/// </summary>
	/// <remarks>
	/// RED input: the provider answered only by number, so a decrypt of a value wrapped under either colliding
	/// version was refused by the arm above although the envelope named its version exactly.
	/// </remarks>
	[Fact]
	public async Task ResolveTheRecordedWrappingVersionEvenWhenItsNumberIsShared()
	{
		var (first, second, _) = FindCollidingVersions();
		var keyClient = CreateKeyClient(VersionsOf(first, second));
		using var sut = CreateProvider(keyClient);

		var metadata = await sut.GetWrappingKeyVersionAsync(
				KeyId,
				new WrappedDataKey { CiphertextBlob = [1], WrappingKeyId = $"{VaultUri}keys/{KeyId}/{second}" },
				TestContext.Current.CancellationToken)
			.ConfigureAwait(true);

		_ = metadata.ShouldNotBeNull();
		A.CallTo(() => keyClient.GetKeyAsync(KeyId, second, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => keyClient.GetKeyAsync(KeyId, first, A<CancellationToken>._)).MustNotHaveHappened();
	}

	/// <summary>SAFETY. A recorded URI that names another key is refused, not resolved.</summary>
	[Fact]
	public async Task RefuseARecordedWrappingVersionOfAnotherKey()
	{
		var (first, _, _) = FindCollidingVersions();
		using var sut = CreateProvider(CreateKeyClient(VersionsOf(first)));

		var ex = await Should.ThrowAsync<EncryptionException>(() => sut.GetWrappingKeyVersionAsync(
				KeyId,
				new WrappedDataKey { CiphertextBlob = [1], WrappingKeyId = $"{VaultUri}keys/payroll/{first}" },
				TestContext.Current.CancellationToken))
			.ConfigureAwait(true);

		ex.ErrorCode.ShouldBe(EncryptionErrorCode.AccessDenied);
	}

	/// <summary>
	/// A wrap happens under the version the caller resolved, so the envelope's number and its recorded URI name
	/// the same version.
	/// </summary>
	/// <remarks>
	/// RED input: the wrap fetched whichever version was current, so an envelope carrying an older version's
	/// number recorded the newest version's URI.
	/// </remarks>
	[Fact]
	public async Task WrapUnderTheVersionTheCallerResolvedRatherThanTheCurrentOne()
	{
		var (first, _, number) = FindCollidingVersions();
		var newer = $"{first}-newer";
		DeriveVersionNumber(newer).ShouldNotBe(number, "the premise: the two versions must have distinct numbers");
		var keyClient = CreateKeyClient(VersionsOf(first, newer));
		using var sut = CreateProvider(keyClient);

		// The vault the wrap would then call does not exist; what is asserted is which version was fetched.
		_ = await Should.ThrowAsync<EncryptionException>(() => sut.WrapDataKeyAsync(
				KeyId, number, new byte[32], TestContext.Current.CancellationToken))
			.ConfigureAwait(true);

		A.CallTo(() => keyClient.GetKeyAsync(KeyId, first, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => keyClient.GetKeyAsync(KeyId, A<string>.That.Not.IsEqualTo(first), A<CancellationToken>._)).MustNotHaveHappened();
	}

	/// <summary>
	/// COST. Every encrypt wraps, and a wrap resolves its version by number. Repeated wraps under one version
	/// list the key's versions once, not once per wrap. RED input: no memory of a resolved number.
	/// </summary>
	[Fact]
	public async Task ListTheKeysVersionsOnceForRepeatedWrapsUnderOneVersion()
	{
		const string Version = "0123456789abcdef0123456789abcdef";
		var keyClient = CreateKeyClient(VersionsOf(Version));
		using var sut = CreateProvider(keyClient);

		for (var i = 0; i < 3; i++)
		{
			// The vault the wrap would then call does not exist; what is counted is the listing before it.
			_ = await Should.ThrowAsync<EncryptionException>(() => sut.WrapDataKeyAsync(
					KeyId, DeriveVersionNumber(Version), new byte[32], TestContext.Current.CancellationToken))
				.ConfigureAwait(true);
		}

		A.CallTo(() => keyClient.GetPropertiesOfKeyVersionsAsync(KeyId, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
		A.CallTo(() => keyClient.GetKeyAsync(KeyId, Version, A<CancellationToken>._)).MustHaveHappened(3, Times.Exactly);
	}

	/// <summary>SAFETY. An ambiguity is refused on every call: it is never remembered as resolved.</summary>
	[Fact]
	public async Task RefuseAnAmbiguousNumberEveryTimeItIsAsked()
	{
		var (first, second, number) = FindCollidingVersions();
		var keyClient = CreateKeyClient(VersionsOf(first, second));
		using var sut = CreateProvider(keyClient);

		for (var i = 0; i < 2; i++)
		{
			_ = await Should.ThrowAsync<EncryptionException>(() => sut.WrapDataKeyAsync(
					KeyId, number, new byte[32], TestContext.Current.CancellationToken))
				.ConfigureAwait(true);
		}

		A.CallTo(() => keyClient.GetKeyAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	/// <summary>SAFETY. A number two versions share is refused for a wrap too, and names both.</summary>
	[Fact]
	public async Task RefuseToWrapUnderANumberTwoVersionsShare()
	{
		var (first, second, number) = FindCollidingVersions();
		var keyClient = CreateKeyClient(VersionsOf(first, second));
		using var sut = CreateProvider(keyClient);

		var ex = await Should.ThrowAsync<EncryptionException>(() => sut.WrapDataKeyAsync(
				KeyId, number, new byte[32], TestContext.Current.CancellationToken))
			.ConfigureAwait(true);

		ex.Message.ShouldContain(first);
		ex.Message.ShouldContain(second);
		A.CallTo(() => keyClient.GetKeyAsync(A<string>._, A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
	}

	// Searches the provider's OWN derivation for two distinct version identifiers that share a number. The
	// codomain is 100000 buckets, so a pair appears well inside this bound; the loop is deterministic because
	// the candidates and the derivation both are.
	private static (string First, string Second, int Number) FindCollidingVersions()
	{
		var seen = new Dictionary<int, string>();

		for (var i = 0; i < 2_000_000; i++)
		{
			var candidate = $"v{i:x8}";
			var number = DeriveVersionNumber(candidate);

			if (seen.TryGetValue(number, out var earlier))
			{
				return (earlier, candidate, number);
			}

			seen[number] = candidate;
		}

		throw new InvalidOperationException(
			"No colliding pair was found in 2000000 candidates. The derivation may have become injective, in "
			+ "which case the ambiguity guard is unreachable and should be revisited deliberately rather than "
			+ "left as an untested branch.");
	}

	private static int DeriveVersionNumber(string version) =>
		InvokeExtractVersionNumber(PropertiesFor(version));

	private static int InvokeExtractVersionNumber(KeyProperties properties)
	{
		var method = typeof(AzureKeyVaultProvider).GetMethod(
			"ExtractVersionNumber",
			BindingFlags.NonPublic | BindingFlags.Static);

		method.ShouldNotBeNull();

		return (int)method!.Invoke(null, [properties])!;
	}

	private static KeyProperties PropertiesFor(string version) =>
		KeyModelFactory.KeyProperties(
			id: new Uri($"{VaultUri}keys/{KeyId}/{version}"),
			vaultUri: new Uri(VaultUri),
			name: KeyId,
			version: version,
			managed: false,
			createdOn: DateTimeOffset.UtcNow.AddDays(-2),
			updatedOn: DateTimeOffset.UtcNow.AddDays(-1),
			recoveryLevel: "Recoverable");

	private static KeyProperties[] VersionsOf(params string[] versions) =>
		[.. versions.Select(PropertiesFor)];

	private static AzureKeyVaultProvider CreateProvider(KeyProperties[] versions) =>
		CreateProvider(CreateKeyClient(versions));

	private static KeyClient CreateKeyClient(KeyProperties[] versions)
	{


		var keyClient = A.Fake<global::Azure.Security.KeyVault.Keys.KeyClient>(o => o.WithArgumentsForConstructor(() =>
			new KeyClient(new Uri(VaultUri), new global::Azure.Identity.DefaultAzureCredential())));

		A.CallTo(() => keyClient.GetPropertiesOfKeyVersionsAsync(KeyId, A<CancellationToken>._))
			.Returns(AsyncPageable<KeyProperties>.FromPages(
				[Page<KeyProperties>.FromValues(versions, continuationToken: null, A.Fake<Response>())]));

		foreach (var properties in versions)
		{
			var key = KeyModelFactory.KeyVaultKey(properties, new JsonWebKey(System.Security.Cryptography.RSA.Create(2048), includePrivateParameters: false));

			A.CallTo(() => keyClient.GetKeyAsync(KeyId, properties.Version, A<CancellationToken>._))
				.Returns(Task.FromResult(Response.FromValue(key, A.Fake<Response>())));
		}

		return keyClient;
	}

	private static AzureKeyVaultProvider CreateProvider(KeyClient keyClient) =>
		new AzureKeyVaultProvider(
			Options.Create(new AzureKeyVaultOptions
			{
				VaultUri = new Uri(VaultUri),
				KeyNamePrefix = string.Empty,
				Credential = new NoTokenCredential(),
			}),
			new MemoryCache(new MemoryCacheOptions()),
			NullLogger<AzureKeyVaultProvider>.Instance,
			keyClient);

	/// <summary>A credential that refuses every token request, so no arm here reaches the network for one.</summary>
	private sealed class NoTokenCredential : global::Azure.Core.TokenCredential
	{
		public override global::Azure.Core.AccessToken GetToken(
			global::Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("No token is issued in a unit test.");

		public override ValueTask<global::Azure.Core.AccessToken> GetTokenAsync(
			global::Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
			throw new InvalidOperationException("No token is issued in a unit test.");
	}
}
