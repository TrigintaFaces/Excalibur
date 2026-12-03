// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.Compliance;
using Excalibur.Security;

using FakeItEasy;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Security.Tests.Security.Encryption;

/// <summary>
/// The Data Protection key ring versions keys itself and every protected payload names the key that produced
/// it. Folding the logical key id into the protector purpose made a rotation — which changes that id — strand
/// every payload protected before it.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Security)]
[Trait(TraitNames.Feature, TestFeatures.Encryption)]
public sealed class DataProtectionRotationKeepsEarlierCiphertextReadableShould : IDisposable
{
	private readonly EphemeralDataProtectionProvider _protection = new();
	private readonly DataProtectionMessageEncryptionService _sut;

	public DataProtectionRotationKeepsEarlierCiphertextReadableShould() =>
		_sut = new DataProtectionMessageEncryptionService(
			_protection,
			A.Fake<IKeyManager>(),
			Microsoft.Extensions.Options.Options.Create(new EncryptionOptions { IncludeMetadataHeader = false }),
			NullLogger<DataProtectionMessageEncryptionService>.Instance);

	public void Dispose() => _sut.Dispose();

	/// <summary>A payload protected under the key id current before a rotation decrypts after it.</summary>
	[Fact]
	public async Task Decrypt_a_payload_protected_before_the_current_key_id_changed()
	{
		var encrypted = await _sut.EncryptMessageAsync(
			Encoding.UTF8.GetBytes("secret"), Context(keyId: "key-before-rotation"), CancellationToken.None);

		var decrypted = await _sut.DecryptMessageAsync(
			encrypted, Context(keyId: "key-after-rotation"), CancellationToken.None);

		Encoding.UTF8.GetString(decrypted).ShouldBe("secret");
	}

	/// <summary>A payload written by an earlier version, whose purpose carried the key id, still decrypts.</summary>
	[Fact]
	public async Task Decrypt_a_payload_written_under_the_earlier_key_scoped_purpose()
	{
		var legacy = _protection
			.CreateProtector("Excalibur.Security.MessageEncryption.Tenant:tenant-a.Key:key-1")
			.Protect(Encoding.UTF8.GetBytes("legacy"));

		var decrypted = await _sut.DecryptMessageAsync(legacy, Context(keyId: "key-1"), CancellationToken.None);

		Encoding.UTF8.GetString(decrypted).ShouldBe("legacy");
	}

	/// <summary>SAFETY. Dropping the key id from the purpose does not merge tenants: another tenant cannot decrypt.</summary>
	[Fact]
	public async Task Still_refuse_a_payload_protected_for_another_tenant()
	{
		var encrypted = await _sut.EncryptMessageAsync(
			Encoding.UTF8.GetBytes("secret"), Context(keyId: "k"), CancellationToken.None);

		_ = await Should.ThrowAsync<DecryptionException>(() => _sut.DecryptMessageAsync(
			encrypted, Context(keyId: "k", tenantId: "tenant-b"), CancellationToken.None));
	}

	private static EncryptionContext Context(string keyId, string tenantId = "tenant-a") =>
		new() { KeyId = keyId, TenantId = tenantId };
}
