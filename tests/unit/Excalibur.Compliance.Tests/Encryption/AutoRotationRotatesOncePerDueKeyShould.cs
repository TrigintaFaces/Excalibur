// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.Encryption;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Compliance.Tests.Encryption;

/// <summary>
/// With <see cref="RotatingEncryptionOptions.AutoRotateBeforeEncryption"/>, a key past its maximum age is rotated
/// once — not once per concurrent encrypt, and not on every encrypt when the backend cannot date its keys.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AutoRotationRotatesOncePerDueKeyShould
{
	private readonly IEncryptionProvider _inner = A.Fake<IEncryptionProvider>();
	private readonly IKeyManagementProvider _keys = A.Fake<IKeyManagementProvider>();

	public AutoRotationRotatesOncePerDueKeyShould() =>
		A.CallTo(() => _inner.EncryptAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new EncryptedData
			{
				Ciphertext = [1],
				Iv = new byte[12],
				KeyId = "k1",
				KeyVersion = 1,
				Algorithm = EncryptionAlgorithm.Aes256Gcm,
			}));

	/// <summary>Concurrent encrypts past the maximum age produce exactly one rotation.</summary>
	[Fact]
	public async Task Rotate_once_when_many_encrypts_find_the_key_overdue_at_once()
	{
		var rotated = 0;
		A.CallTo(() => _keys.GetActiveKeyAsync(A<string?>._, A<CancellationToken>._))
			.ReturnsLazily(() => Task.FromResult<KeyMetadata?>(Key(
				Volatile.Read(ref rotated) == 0 ? DateTimeOffset.UtcNow.AddDays(-120) : DateTimeOffset.UtcNow)));
		A.CallTo(() => _keys.RotateKeyAsync(A<string>._, A<EncryptionAlgorithm>._, A<string?>._, A<DateTimeOffset?>._, A<CancellationToken>._))
			.ReturnsLazily(async () =>
			{
				await Task.Delay(50).ConfigureAwait(false);
				_ = Interlocked.Increment(ref rotated);
				return new KeyRotationResult { Success = true };
			});

		var sut = Sut();
		await Task.WhenAll(Enumerable.Range(0, 10)
			.Select(_ => sut.EncryptAsync([1], new EncryptionContext(), CancellationToken.None)));

		A.CallTo(() => _keys.RotateKeyAsync(A<string>._, A<EncryptionAlgorithm>._, A<string?>._, A<DateTimeOffset?>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	/// <summary>
	/// A backend that never reports a creation instant is rotated once, then dated by this process, rather than
	/// rotated on every encrypt.
	/// </summary>
	[Fact]
	public async Task Rotate_an_undated_key_once_rather_than_on_every_encrypt()
	{
		A.CallTo(() => _keys.GetActiveKeyAsync(A<string?>._, A<CancellationToken>._))
			.Returns(Task.FromResult<KeyMetadata?>(Key(createdAt: null)));
		A.CallTo(() => _keys.RotateKeyAsync(A<string>._, A<EncryptionAlgorithm>._, A<string?>._, A<DateTimeOffset?>._, A<CancellationToken>._))
			.Returns(Task.FromResult(new KeyRotationResult { Success = true }));

		var sut = Sut();
		for (var i = 0; i < 5; i++)
		{
			_ = await sut.EncryptAsync([1], new EncryptionContext(), CancellationToken.None);
		}

		A.CallTo(() => _keys.RotateKeyAsync(A<string>._, A<EncryptionAlgorithm>._, A<string?>._, A<DateTimeOffset?>._, A<CancellationToken>._))
			.MustHaveHappenedOnceExactly();
	}

	private RotatingEncryptionProvider Sut() => new(
		_inner,
		_keys,
		NullLogger<RotatingEncryptionProvider>.Instance,
		new RotatingEncryptionOptions { AutoRotateBeforeEncryption = true, MaxKeyAge = TimeSpan.FromDays(90) });

	private static KeyMetadata Key(DateTimeOffset? createdAt) => new()
	{
		KeyId = "k1",
		Version = 1,
		Status = KeyStatus.Active,
		Algorithm = EncryptionAlgorithm.Aes256Gcm,
		CreatedAt = createdAt,
	};
}
