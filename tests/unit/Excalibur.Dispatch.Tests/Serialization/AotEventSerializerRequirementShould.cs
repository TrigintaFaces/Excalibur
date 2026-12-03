// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Serialization;

using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.Serialization;

/// <summary>
/// An application without runtime code generation gets no default event serializer. That must cost nothing to an
/// application that never uses one, and must still name the fix to the code that does.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class AotEventSerializerRequirementShould
{
	[Fact]
	public void LetACompositionThatUsesNoEventSerializerStart()
	{
		using var provider = Compose();

		// Dispatch's own options validation is what ValidateOnStart runs at host start.
		var refusal = Record.Exception(() => provider.GetRequiredService<IOptions<DispatchOptions>>().Value);
		refusal.ShouldBeNull(refusal?.Message);
	}

	[Fact]
	public void StillNameTheFixWhenSomethingResolvesTheSerializer()
	{
		using var provider = Compose();

		var refused = Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IEventSerializer>());
		refused.Message.ShouldBe(AotEventSerializerRequirement.Message);
	}

	[Fact]
	public void YieldToTheConsumersSerializerInEitherOrder()
	{
		var services = new ServiceCollection();
		var mine = A.Fake<IEventSerializer>();
		_ = services.AddSingleton(mine);
		AotEventSerializerRequirement.Register(services);
		using var provider = services.BuildServiceProvider();

		provider.GetRequiredService<IEventSerializer>().ShouldBeSameAs(mine);
	}

	private static ServiceProvider Compose()
	{
		var services = new ServiceCollection();
		_ = services.AddOptions<DispatchOptions>();
		AotEventSerializerRequirement.Register(services);
		return services.BuildServiceProvider();
	}
}
