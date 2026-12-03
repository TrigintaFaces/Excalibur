// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Excalibur.AuditLogging.Encryption;
using Excalibur.Compliance;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.AuditLogging.Tests.Encryption;

/// <summary>
/// Through the production registration, the encrypting decorator encrypts and decrypts an event that names no tenant
/// under the tenant the store records it under, whether or not the host registered a tenant context of its own.
/// </summary>
/// <remarks>
/// The decorator's tenant context is a required parameter; the registration supplies the framework default when the
/// host has none. RED input: a decorator built with no context encrypts under no tenant while the store records the
/// ambient one, so the encrypt context and the stored row disagree.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class EncryptingAuditEventStoreTenantBindingShould
{
	[Theory]
	[InlineData(null)]
	[InlineData("tenant-x")]
	public async Task Encrypt_under_the_tenant_the_store_records_with_and_without_a_registered_context(string? consumerTenant)
	{
		var contexts = new List<string?>();
		var encryption = A.Fake<IEncryptionProvider>();
		A.CallTo(() => encryption.EncryptAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
			.ReturnsLazily((byte[] plaintext, EncryptionContext context, CancellationToken _) =>
			{
				contexts.Add(context.TenantId);
				return Task.FromResult(new EncryptedData
				{
					Ciphertext = plaintext,
					KeyId = "key-1",
					KeyVersion = 1,
					Algorithm = EncryptionAlgorithm.Aes256Gcm,
					Iv = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12],
				});
			});
		A.CallTo(() => encryption.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, A<CancellationToken>._))
			.ReturnsLazily((EncryptedData data, EncryptionContext context, CancellationToken _) =>
			{
				contexts.Add(context.TenantId);
				return Task.FromResult(data.Ciphertext);
			});

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton<IOptions<AuditIntegrityOptions>>(Options.Create(
			new AuditIntegrityOptions { SigningKey = Encoding.UTF8.GetBytes("tenant-binding-test-signing-key-0123456789"), KeyId = "test" }));
		if (consumerTenant is not null)
		{
			_ = services.AddSingleton<ITenantContext>(new FixedTenantContext(consumerTenant));
		}

		_ = services.AddAuditLogging();
		_ = services.AddSingleton(encryption);
		_ = services.UseAuditLogEncryption();
		await using var provider = services.BuildServiceProvider();

		var store = provider.GetRequiredService<IAuditStore>();
		_ = store.ShouldBeOfType<EncryptingAuditEventStore>();
		var expected = TenantScope.FromContext(provider.GetRequiredService<ITenantContext>()).TenantId;
		if (consumerTenant is not null)
		{
			expected.ShouldBe(consumerTenant, "the premise: the host's own context is the one resolved");
		}

		_ = await store.StoreAsync(new AuditEvent
		{
			EventId = "tb-1",
			EventType = AuditEventType.DataAccess,
			Action = "read",
			Outcome = AuditOutcome.Success,
			Timestamp = DateTimeOffset.UtcNow,
			ActorId = "alice",
		}, CancellationToken.None);

		var read = await store.GetByIdAsync("tb-1", CancellationToken.None);
		read.ShouldNotBeNull("the record is stored in the partition the ambient tenant reads").ActorId.ShouldBe("alice");
		read.TenantId.ShouldBe(expected, "the row is recorded under the ambient tenant");
		contexts.ShouldNotBeEmpty();
		contexts.ShouldAllBe(t => t == expected, "encrypted and decrypted under the tenant the row is recorded under");
	}
}
