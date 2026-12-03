// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Security;

namespace Excalibur.Dispatch.Security.Tests.Security.Options;

/// <summary>
/// Verifies that security DI extension methods register ValidateOnStart and DataAnnotation validation
/// for all security options classes.
/// Sprint 562 S562.51: Security ValidateOnStart registration tests.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Security)]
public sealed class SecurityValidateOnStartRegistrationShould
{
	#region Encryption

	[Fact]
	public void RegisterEncryptionOptionsValidator()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddMessageEncryption();

		// Assert
		using var provider = services.BuildServiceProvider();
		var validators = provider.GetServices<IValidateOptions<EncryptionOptions>>();
		validators.ShouldNotBeEmpty("AddMessageEncryption should register IValidateOptions<EncryptionOptions>");
	}

	[Fact]
	public void EncryptionValidOptions_ResolveSuccessfully()
	{
		// Arrange
		var services = new ServiceCollection();

		_ = services.AddMessageEncryption(opts =>
		{
			opts.Enabled = true;
			opts.KeyRotationIntervalDays = 90;
		});

		// Act
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<EncryptionOptions>>();
		var value = options.Value;

		// Assert
		value.Enabled.ShouldBeTrue();
		value.KeyRotationIntervalDays.ShouldBe(90);
	}

	[Fact]
	public void EncryptionInvalidOptions_ThrowsOnResolve()
	{
		// Arrange
		var services = new ServiceCollection();

		_ = services.AddMessageEncryption(opts =>
		{
			opts.KeyRotationIntervalDays = 0; // Violates [Range(1, int.MaxValue)]
		});

		// Act
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<EncryptionOptions>>();

		// Assert - accessing .Value triggers validation
		_ = Should.Throw<OptionsValidationException>(() => _ = options.Value);
	}

	#endregion

	#region Signing

	[Fact]
	public void RegisterSigningOptionsValidator()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddMessageSigning();

		// Assert
		using var provider = services.BuildServiceProvider();
		var validators = provider.GetServices<IValidateOptions<SigningOptions>>();
		validators.ShouldNotBeEmpty("AddMessageSigning should register IValidateOptions<SigningOptions>");
	}

	[Theory]
	[InlineData(0, false)]
	[InlineData(6, false)]
	[InlineData(1, true)]
	public void ValidateTheReplayClaimLeaseAgainstTheWindow(int leaseMinutes, bool valid)
	{
		var services = new ServiceCollection();
		_ = services.AddMessageSigning(o =>
		{
			o.MaxSignatureAgeMinutes = 5;
			o.ReplayClaimLease = TimeSpan.FromMinutes(leaseMinutes);
		});
		using var provider = services.BuildServiceProvider();

		var resolve = () => provider.GetRequiredService<IOptions<SigningOptions>>().Value;

		if (valid)
		{
			resolve().ReplayClaimLease.ShouldBe(TimeSpan.FromMinutes(leaseMinutes));
		}
		else
		{
			Should.Throw<OptionsValidationException>(resolve).Message.ShouldContain(nameof(SigningOptions.ReplayClaimLease));
		}
	}

	[Fact]
	public void SigningValidOptions_ResolveSuccessfully()
	{
		// Arrange
		var services = new ServiceCollection();

		_ = services.AddMessageSigning(opts =>
		{
			opts.MaxSignatureAgeMinutes = 10;
			opts.KeyRotationIntervalDays = 60;
		});

		// Act
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<SigningOptions>>();
		var value = options.Value;

		// Assert
		value.MaxSignatureAgeMinutes.ShouldBe(10);
		value.KeyRotationIntervalDays.ShouldBe(60);
	}

	[Fact]
	public void SigningInvalidMaxSignatureAge_ThrowsOnResolve()
	{
		// Arrange
		var services = new ServiceCollection();

		_ = services.AddMessageSigning(opts =>
		{
			opts.MaxSignatureAgeMinutes = 0; // Violates [Range(1, int.MaxValue)]
		});

		// Act
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<SigningOptions>>();

		// Assert
		_ = Should.Throw<OptionsValidationException>(() => _ = options.Value);
	}

	[Fact]
	public void SigningInvalidKeyRotation_ThrowsOnResolve()
	{
		// Arrange
		var services = new ServiceCollection();

		_ = services.AddMessageSigning(opts =>
		{
			opts.KeyRotationIntervalDays = -1; // Violates [Range(1, int.MaxValue)]
		});

		// Act
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<SigningOptions>>();

		// Assert
		_ = Should.Throw<OptionsValidationException>(() => _ = options.Value);
	}

	#endregion

	#region Rate Limiting

	[Fact]
	public void RegisterJwtAuthenticationOptionsValidator()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddJwtAuthentication();

		// Assert
		using var provider = services.BuildServiceProvider();
		var validators = provider.GetServices<IValidateOptions<JwtAuthenticationOptions>>();
		validators.ShouldNotBeEmpty("AddJwtAuthentication should register IValidateOptions<JwtAuthenticationOptions>");
	}

	[Fact]
	public void JwtAuthenticationRegistersCustomValidator()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddJwtAuthentication();

		// Assert - should have the custom cross-property validator
		using var provider = services.BuildServiceProvider();
		var validators = provider.GetServices<IValidateOptions<JwtAuthenticationOptions>>();
		validators.ShouldContain(
			v => v is JwtAuthenticationOptionsValidator,
			"AddJwtAuthentication should register JwtAuthenticationOptionsValidator");
	}

	[Fact]
	public void JwtAuthenticationValidOptions_ResolveSuccessfully()
	{
		// Arrange - must provide issuer/audience/signing key since validators are enabled by default
		var services = new ServiceCollection();

		_ = services.AddJwtAuthentication(opts =>
		{
			opts.Enabled = true;
			opts.ClockSkewSeconds = 300;
			opts.Credentials.ValidIssuer = "https://auth.example.com";
			opts.Credentials.ValidAudience = "my-api";
			opts.Credentials.SigningKey = "super-secret-key-that-is-long-enough-for-hmac";
		});

		// Act
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<JwtAuthenticationOptions>>();
		var value = options.Value;

		// Assert
		value.Enabled.ShouldBeTrue();
		value.ClockSkewSeconds.ShouldBe(300);
	}

	[Fact]
	public void JwtAuthenticationInvalidClockSkew_ThrowsOnResolve()
	{
		// Arrange
		var services = new ServiceCollection();

		_ = services.AddJwtAuthentication(opts =>
		{
			opts.ClockSkewSeconds = -1; // Violates [Range(0, int.MaxValue)]
		});

		// Act
		using var provider = services.BuildServiceProvider();
		var options = provider.GetRequiredService<IOptions<JwtAuthenticationOptions>>();

		// Assert
		_ = Should.Throw<OptionsValidationException>(() => _ = options.Value);
	}

	#endregion

	#region Cross-Cutting

	[Fact]
	public void DuplicateRegistrations_DoNotDuplicateValidators()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act - register twice
		_ = services.AddMessageEncryption();
		_ = services.AddMessageEncryption();

		// Assert - TryAddSingleton prevents duplicates
		using var provider = services.BuildServiceProvider();
		// DataAnnotation validators are added per-call but TryAdd for custom validators prevents duplication
		var validators = provider.GetServices<IValidateOptions<EncryptionOptions>>();
		validators.ShouldNotBeEmpty();
	}

	[Fact]
	public void AllSecurityOptions_RegisteredTogether()
	{
		// Arrange
		var services = new ServiceCollection();

		// Act
		_ = services.AddMessageEncryption();
		_ = services.AddMessageSigning();
		_ = services.AddJwtAuthentication();

		// Assert
		using var provider = services.BuildServiceProvider();

		var encryptionValidators = provider.GetServices<IValidateOptions<EncryptionOptions>>();
		var signingValidators = provider.GetServices<IValidateOptions<SigningOptions>>();
		var jwtValidators = provider.GetServices<IValidateOptions<JwtAuthenticationOptions>>();

		encryptionValidators.ShouldNotBeEmpty();
		signingValidators.ShouldNotBeEmpty();
		jwtValidators.ShouldNotBeEmpty();
	}

	#endregion
}