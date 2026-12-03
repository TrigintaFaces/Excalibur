// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Options.Configuration;

namespace Excalibur.Dispatch.Tests.Options.Configuration;

/// <summary>
/// Unit tests for <see cref="InboxConfigurationOptions"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait(TraitNames.Component, TestComponents.Options)]
[Trait("Priority", "0")]
public sealed class InboxOptionsShould
{
	#region Default Value Tests

	[Fact]
	public void Default_Enabled_IsFalse()
	{
		// Arrange & Act
		var options = new InboxConfigurationOptions();

		// Assert
		options.Enabled.ShouldBeFalse();
	}

	[Fact]
	public void Default_DeduplicationExpiryHours_IsTwentyFour()
	{
		// Arrange & Act
		var options = new InboxConfigurationOptions();

		// Assert
		options.DeduplicationExpiryHours.ShouldBe(24);
	}

	[Fact]
	public void Default_AckAfterHandle_IsTrue()
	{
		// Arrange & Act
		var options = new InboxConfigurationOptions();

		// Assert
		options.AckAfterHandle.ShouldBeTrue();
	}

	[Fact]
	public void Default_MaxRetries_IsThree()
	{
		// Arrange & Act
		var options = new InboxConfigurationOptions();

		// Assert
		options.MaxRetries.ShouldBe(3);
	}

	[Fact]
	public void Default_RetryDelayMinutes_IsFive()
	{
		// Arrange & Act
		var options = new InboxConfigurationOptions();

		// Assert
		options.RetryDelayMinutes.ShouldBe(5);
	}

	#endregion

	#region Property Setter Tests

	[Fact]
	public void Enabled_CanBeSet()
	{
		// Arrange
		var options = new InboxConfigurationOptions();

		// Act
		options.Enabled = true;

		// Assert
		options.Enabled.ShouldBeTrue();
	}

	[Fact]
	public void DeduplicationExpiryHours_CanBeSet()
	{
		// Arrange
		var options = new InboxConfigurationOptions();

		// Act
		options.DeduplicationExpiryHours = 48;

		// Assert
		options.DeduplicationExpiryHours.ShouldBe(48);
	}

	[Fact]
	public void AckAfterHandle_CanBeSet()
	{
		// Arrange
		var options = new InboxConfigurationOptions();

		// Act
		options.AckAfterHandle = false;

		// Assert
		options.AckAfterHandle.ShouldBeFalse();
	}

	[Fact]
	public void MaxRetries_CanBeSet()
	{
		// Arrange
		var options = new InboxConfigurationOptions();

		// Act
		options.MaxRetries = 5;

		// Assert
		options.MaxRetries.ShouldBe(5);
	}

	[Fact]
	public void RetryDelayMinutes_CanBeSet()
	{
		// Arrange
		var options = new InboxConfigurationOptions();

		// Act
		options.RetryDelayMinutes = 10;

		// Assert
		options.RetryDelayMinutes.ShouldBe(10);
	}

	#endregion

	#region Object Initializer Tests

	[Fact]
	public void ObjectInitializer_SetsAllProperties()
	{
		// Act
		var options = new InboxConfigurationOptions
		{
			Enabled = true,
			DeduplicationExpiryHours = 12,
			AckAfterHandle = false,
			MaxRetries = 5,
			RetryDelayMinutes = 10,
		};

		// Assert
		options.Enabled.ShouldBeTrue();
		options.DeduplicationExpiryHours.ShouldBe(12);
		options.AckAfterHandle.ShouldBeFalse();
		options.MaxRetries.ShouldBe(5);
		options.RetryDelayMinutes.ShouldBe(10);
	}

	#endregion

	#region Real-World Scenario Tests

	[Fact]
	public void Options_ForProduction_HasInboxEnabled()
	{
		// Act
		var options = new InboxConfigurationOptions
		{
			Enabled = true,
			MaxRetries = 5,
		};

		// Assert
		options.Enabled.ShouldBeTrue();
		options.MaxRetries.ShouldBeGreaterThan(3);
	}

	[Fact]
	public void Options_ForLightMode_HasLongerDeduplicationExpiry()
	{
		// Act
		var options = new InboxConfigurationOptions
		{
			Enabled = false,
			DeduplicationExpiryHours = 48,
		};

		// Assert
		options.Enabled.ShouldBeFalse();
		options.DeduplicationExpiryHours.ShouldBeGreaterThan(24);
	}

	#endregion
}
