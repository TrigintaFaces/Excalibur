// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.ElasticSearch.IndexManagement;

namespace Excalibur.Data.Tests.ElasticSearch.IndexManagement;

/// <summary>
/// Unit tests for the <see cref="TemplateMigrationOptions"/> class.
/// </summary>
/// <remarks>
/// Sprint 514 (S514.2): IndexManagement unit tests.
/// Tests verify migration options defaults and configurations.
/// </remarks>
[Trait("Category", TestCategories.Unit)]
[Trait("Component", "Elasticsearch")]
[Trait("Feature", "IndexManagement")]
public sealed class TemplateMigrationOptionsShould
{
	#region Default Value Tests

	[Fact]
	public void ValidateBeforeMigration_DefaultsToTrue()
	{
		// Arrange & Act
		var options = new TemplateMigrationOptions();

		// Assert
		options.ValidateBeforeMigration.ShouldBeTrue();
	}

	[Fact]
	public void CreateBackup_DefaultsToTrue()
	{
		// Arrange & Act
		var options = new TemplateMigrationOptions();

		// Assert
		options.CreateBackup.ShouldBeTrue();
	}

	#endregion

	#region Property Initialization Tests

	[Fact]
	public void AllProperties_CanBeInitialized()
	{
		// Arrange & Act
		var options = new TemplateMigrationOptions
		{
			ValidateBeforeMigration = false,
			CreateBackup = false
		};

		// Assert
		options.ValidateBeforeMigration.ShouldBeFalse();
		options.CreateBackup.ShouldBeFalse();
	}

	#endregion

	#region Validation Option Tests

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ValidateBeforeMigration_CanBeSetExplicitly(bool validate)
	{
		// Arrange & Act
		var options = new TemplateMigrationOptions
		{
			ValidateBeforeMigration = validate
		};

		// Assert
		options.ValidateBeforeMigration.ShouldBe(validate);
	}

	#endregion

	#region Backup Option Tests

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void CreateBackup_CanBeSetExplicitly(bool backup)
	{
		// Arrange & Act
		var options = new TemplateMigrationOptions
		{
			CreateBackup = backup
		};

		// Assert
		options.CreateBackup.ShouldBe(backup);
	}

	#endregion

	#region Safe Migration Configuration Tests

	[Fact]
	public void SafeMigration_HasDefaultSafeSettings()
	{
		// Arrange & Act - Default settings are safe
		var options = new TemplateMigrationOptions();

		// Assert
		options.ValidateBeforeMigration.ShouldBeTrue(); // Validate first
		options.CreateBackup.ShouldBeTrue(); // Create backup
	}

	#endregion

	#region Fast Migration Configuration Tests

	[Fact]
	public void FastMigration_SkipsValidationAndBackup()
	{
		// Arrange & Act - Fast but less safe configuration
		var options = new TemplateMigrationOptions
		{
			ValidateBeforeMigration = false,
			CreateBackup = false
		};

		// Assert
		options.ValidateBeforeMigration.ShouldBeFalse();
		options.CreateBackup.ShouldBeFalse();
	}

	#endregion
}
