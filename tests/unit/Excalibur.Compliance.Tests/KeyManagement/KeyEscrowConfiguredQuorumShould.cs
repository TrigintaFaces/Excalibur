// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Compliance.KeyManagement;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.KeyManagement;

/// <summary>
/// The configured quorum is the quorum recovery tokens are generated with when the caller names none.
/// A threshold a host configures and the escrow ignores is a security claim the framework does not keep.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class KeyEscrowConfiguredQuorumShould
{
	private static readonly byte[] KeyMaterial = [10, 20, 30, 40, 50, 60, 70, 80];

	/// <summary>
	/// SAFETY and LIVENESS at the default and at a non-default quorum: exactly the configured threshold of
	/// shares recovers the key, and one fewer does not.
	/// </summary>
	[Theory]
	[InlineData(3, 5)]
	[InlineData(4, 7)]
	[InlineData(2, 2)]
	public async Task Split_with_the_configured_quorum_when_the_caller_names_none(int threshold, int totalShares)
	{
		await using var provider = Build(services => services.AddKeyEscrow(o =>
		{
			o.AllowVolatileEscrow = true;
			o.SplitThreshold = threshold;
			o.TotalShares = totalShares;
		}));
		var escrow = provider.GetRequiredService<IKeyEscrowService>();
		_ = await escrow.BackupKeyAsync("key-1", KeyMaterial, null, CancellationToken.None);

		var tokens = await escrow.GenerateRecoveryTokensAsync("key-1", null, null, null, CancellationToken.None);

		tokens.Length.ShouldBe(totalShares);
		tokens.ShouldAllBe(t => t.Threshold == threshold && t.TotalShares == totalShares);

		// One fewer than the threshold cannot even be combined into a quorum, and nothing is released.
		_ = Should.Throw<ArgumentException>(() => RecoveryToken.Combine(tokens.Take(threshold - 1)));

		var recovered = await escrow.RecoverKeyAsync(
			"key-1", RecoveryToken.Combine(tokens.Take(threshold)), CancellationToken.None);
		recovered.ToArray().ShouldBe(KeyMaterial);
	}

	/// <summary>The configured quorum is a default, not a floor: an explicit argument is used as given.</summary>
	[Fact]
	public async Task Use_an_explicit_quorum_as_given()
	{
		await using var provider = Build(services => services.AddKeyEscrow(o =>
		{
			o.AllowVolatileEscrow = true;
			o.SplitThreshold = 4;
			o.TotalShares = 7;
		}));
		var escrow = provider.GetRequiredService<IKeyEscrowService>();
		_ = await escrow.BackupKeyAsync("key-1", KeyMaterial, null, CancellationToken.None);

		var tokens = await escrow.GenerateRecoveryTokensAsync("key-1", 3, 2, null, CancellationToken.None);

		tokens.Length.ShouldBe(3);
		tokens.ShouldAllBe(t => t.Threshold == 2 && t.TotalShares == 3);
	}

	/// <summary>
	/// SAFETY. An explicit custodian count below the configured threshold is refused; it must never lower
	/// the threshold silently to fit.
	/// </summary>
	[Fact]
	public async Task Refuse_an_explicit_count_that_cannot_hold_the_configured_threshold()
	{
		await using var provider = Build(services => services.AddKeyEscrow(o =>
		{
			o.AllowVolatileEscrow = true;
			o.SplitThreshold = 4;
			o.TotalShares = 7;
		}));
		var escrow = provider.GetRequiredService<IKeyEscrowService>();
		_ = await escrow.BackupKeyAsync("key-1", KeyMaterial, null, CancellationToken.None);

		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => escrow.GenerateRecoveryTokensAsync("key-1", 3, null, null, CancellationToken.None));

		// The refusal sealed nothing: the configured quorum still applies afterwards.
		var tokens = await escrow.GenerateRecoveryTokensAsync("key-1", null, null, null, CancellationToken.None);
		tokens.Length.ShouldBe(7);
	}

	/// <summary>More than 255 shares cannot be produced, and the refusal precedes any change to the escrow.</summary>
	[Fact]
	public async Task Refuse_more_shares_than_the_scheme_can_produce()
	{
		await using var provider = Build(services => services.AddKeyEscrow(o => o.AllowVolatileEscrow = true));
		var escrow = provider.GetRequiredService<IKeyEscrowService>();
		_ = await escrow.BackupKeyAsync("key-1", KeyMaterial, null, CancellationToken.None);

		_ = await Should.ThrowAsync<ArgumentOutOfRangeException>(
			() => escrow.GenerateRecoveryTokensAsync("key-1", 256, 3, null, CancellationToken.None));
	}

	/// <summary>The quorum binds from configuration, and the bound values are the ones tokens are split with.</summary>
	[Fact]
	public async Task Bind_the_quorum_from_configuration()
	{
		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?>
			{
				["AllowVolatileEscrow"] = "true",
				["SplitThreshold"] = "4",
				["TotalShares"] = "6",
			})
			.Build();
		await using var provider = Build(services => services.AddKeyEscrow(configuration));
		var escrow = provider.GetRequiredService<IKeyEscrowService>();
		_ = await escrow.BackupKeyAsync("key-1", KeyMaterial, null, CancellationToken.None);

		var tokens = await escrow.GenerateRecoveryTokensAsync("key-1", null, null, null, CancellationToken.None);

		tokens.Length.ShouldBe(6);
		tokens[0].Threshold.ShouldBe(4);
	}

	/// <summary>A quorum the scheme cannot produce is refused when the host starts.</summary>
	[Theory]
	[InlineData(1, 5)]
	[InlineData(4, 3)]
	[InlineData(3, 256)]
	public void Refuse_an_impossible_configured_quorum_at_start_up(int threshold, int totalShares)
	{
		using var provider = Build(services => services.AddKeyEscrow(o =>
		{
			o.AllowVolatileEscrow = true;
			o.SplitThreshold = threshold;
			o.TotalShares = totalShares;
		}));

		_ = Should.Throw<OptionsValidationException>(
			() => provider.GetRequiredService<IOptions<KeyEscrowBackupOptions>>().Value);
	}

	private static ServiceProvider Build(Action<IServiceCollection> configure)
	{
		var encryption = A.Fake<IEncryptionProvider>();

		// Fresh copies on both sides: the escrow zeroes its transient buffers, so aliasing would corrupt them.
		A.CallTo(() => encryption.EncryptAsync(A<byte[]>._, A<EncryptionContext>._, A<CancellationToken>._))
			.ReturnsLazily((byte[] plaintext, EncryptionContext _, CancellationToken _) => new EncryptedData
			{
				Ciphertext = plaintext.ToArray(),
				KeyId = "escrow-master-key",
				KeyVersion = 1,
				Algorithm = EncryptionAlgorithm.Aes256Gcm,
				Iv = [4, 5, 6],
			});
		A.CallTo(() => encryption.DecryptAsync(A<EncryptedData>._, A<EncryptionContext>._, A<CancellationToken>._))
			.ReturnsLazily((EncryptedData ed, EncryptionContext _, CancellationToken _) => ed.Ciphertext.ToArray());

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddSingleton(encryption);
		configure(services);
		return services.BuildServiceProvider();
	}
}
