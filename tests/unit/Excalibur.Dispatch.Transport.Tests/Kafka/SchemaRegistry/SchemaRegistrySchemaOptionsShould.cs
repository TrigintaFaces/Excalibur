// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.Kafka;

namespace Excalibur.Dispatch.Transport.Tests.Kafka.SchemaRegistry;

/// <summary>
/// Unit tests for <see cref="SchemaRegistrySchemaOptions"/>.
/// Verifies defaults and property assignment for schema-level settings.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class SchemaRegistrySchemaOptionsShould : UnitTestBase
{
	[Fact]
	public void HaveExpectedDefaults()
	{
		// Arrange & Act
		var options = new SchemaRegistrySchemaOptions();

		// Assert
		options.AutoRegisterSchemas.ShouldBeTrue();
		options.ValidateBeforeRegister.ShouldBeTrue();
		options.DefaultCompatibility.ShouldBe(CompatibilityMode.Backward);
		options.SubjectNameStrategy.ShouldBe(SubjectNameStrategy.TopicName);
		options.CustomSubjectNameStrategyFactory.ShouldBeNull();
	}

	[Fact]
	public void AllowDisablingAutoRegistration()
	{
		// Arrange & Act
		var options = new SchemaRegistrySchemaOptions
		{
			AutoRegisterSchemas = false,
			ValidateBeforeRegister = false
		};

		// Assert
		options.AutoRegisterSchemas.ShouldBeFalse();
		options.ValidateBeforeRegister.ShouldBeFalse();
	}

	[Fact]
	public void AllowCustomCompatibilityMode()
	{
		// Arrange & Act
		var options = new SchemaRegistrySchemaOptions
		{
			DefaultCompatibility = CompatibilityMode.Full
		};

		// Assert
		options.DefaultCompatibility.ShouldBe(CompatibilityMode.Full);
	}

	[Fact]
	public void AllowCustomSubjectNameStrategy()
	{
		// Arrange & Act
		var options = new SchemaRegistrySchemaOptions
		{
			SubjectNameStrategy = SubjectNameStrategy.RecordName
		};

		// Assert
		options.SubjectNameStrategy.ShouldBe(SubjectNameStrategy.RecordName);
	}

	[Fact]
	public void AllowCustomSubjectNameStrategyFactory()
	{
		// Arrange & Act
		Func<ISubjectNameStrategy> factory = static () => new TopicNameStrategy();
		var options = new SchemaRegistrySchemaOptions
		{
			CustomSubjectNameStrategyFactory = factory
		};

		// Assert
		options.CustomSubjectNameStrategyFactory.ShouldBeSameAs(factory);
	}
}
