// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Serialization;

using MessagePack;
using MessagePack.Resolvers;

namespace Excalibur.Dispatch.Serialization.Tests.MessagePack;

/// <summary>
/// A consumer can register MessagePack with a resolver built only from the formatters MessagePack-CSharp's source
/// generator emits for their <c>[MessagePackObject]</c> types, so those types are serialized without the dynamic
/// resolvers. The registration must use exactly the resolver it was given: the refusal arm proves the dynamic fallback
/// is absent, and would pass for any registration that silently substituted the standard resolver.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Serialization)]
public sealed class MessagePackGeneratedResolverRegistrationShould
{
	private static ISerializer Resolve()
	{
		var options = new MessagePackSerializerOptions(
				CompositeResolver.Create(BuiltinResolver.Instance, GeneratedMessagePackResolver.Instance))
			.WithSecurity(MessagePackSecurity.UntrustedData);
		var services = new ServiceCollection();
		_ = services.AddMessagePackSerializer(options);
		return services.BuildServiceProvider().GetRequiredService<ISerializer>();
	}

	[Fact]
	public void RoundTripAGeneratedTypeThroughTheRegisteredSerializer()
	{
		var serializer = Resolve();

		var back = serializer.Deserialize<TestMessage>(serializer.SerializeToBytes(new TestMessage { Id = 7, Name = "generated" }));

		back.Id.ShouldBe(7);
		back.Name.ShouldBe("generated");
	}

	[Fact]
	public void RefuseATypeOnlyTheDynamicResolversCanFormat()
	{
		var serializer = Resolve();

		_ = Should.Throw<SerializationException>(() => serializer.SerializeToBytes(new Dictionary<string, int> { ["a"] = 1 }));
	}
}
