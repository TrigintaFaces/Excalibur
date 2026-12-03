// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport.Kafka;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Transport.Tests.Aot;

/// <summary>
/// The schema registry is wired only when the consumer opts in through the annotated builder extension,
/// and a custom subject name strategy reaches the container through its factory.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Transport.AOT")]
public sealed class KafkaSchemaRegistryOptInWiringShould
{
	private sealed class CustomStrategy : ISubjectNameStrategy
	{
		public string GetValueSubject(string topic, Type messageType) => "custom-value";

		public string GetKeySubject(string topic, Type keyType) => "custom-key";
	}

	[Fact]
	public void ResolveTheCustomStrategy_WhenTheSchemaRegistryIsEnabled()
	{
		var services = new ServiceCollection().AddLogging();
		_ = services.AddKafkaTransport(kafka => kafka
			.BootstrapServers("localhost:9092")
			.UseConfluentSchemaRegistry(registry => registry.SubjectNameStrategy<CustomStrategy>()));

		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<ISubjectNameStrategy>().ShouldBeOfType<CustomStrategy>();
	}

	[Fact]
	public void RegisterNoSchemaRegistryServices_WhenNotEnabled()
	{
		var services = new ServiceCollection().AddLogging();
		_ = services.AddKafkaTransport(kafka => kafka.BootstrapServers("localhost:9092"));

		using var provider = services.BuildServiceProvider();

		provider.GetService<ISubjectNameStrategy>().ShouldBeNull();
	}
}
