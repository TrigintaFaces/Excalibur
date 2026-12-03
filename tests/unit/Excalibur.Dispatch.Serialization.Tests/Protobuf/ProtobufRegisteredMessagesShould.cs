// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Excalibur.Dispatch.Serialization.Protobuf;

using Google.Protobuf.WellKnownTypes;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Serialization.Tests.Protobuf;

/// <summary>
/// A Protobuf serializer built from registered message descriptors resolves every parser from the
/// descriptor rather than by reflection, so neither it nor its registration carries a trimming annotation.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Serialization)]
public sealed class ProtobufRegisteredMessagesShould
{
	[Fact]
	public void RoundTrip_ThroughTheTypeKeyedPath()
	{
		var serializer = new ProtobufSerializer(StringValue.Descriptor);

		var bytes = serializer.SerializeObject(new StringValue { Value = "hello" }, typeof(StringValue));
		var result = serializer.DeserializeObject(bytes, typeof(StringValue));

		result.ShouldBeOfType<StringValue>().Value.ShouldBe("hello");
	}

	[Fact]
	public void RoundTrip_ThroughTheGenericPath()
	{
		var serializer = new ProtobufSerializer(StringValue.Descriptor);
		var buffer = new System.Buffers.ArrayBufferWriter<byte>();

		serializer.Serialize(new StringValue { Value = "hi" }, buffer);

		serializer.Deserialize<StringValue>(buffer.WrittenSpan).Value.ShouldBe("hi");
	}

	/// <summary>
	/// SAFETY partner: a type that was not registered is refused, never resolved by reflection.
	/// </summary>
	[Fact]
	public void Refuse_AnUnregisteredType()
	{
		var serializer = new ProtobufSerializer(StringValue.Descriptor);
		var bytes = new Int32Value { Value = 7 }.ToByteArrayForTest();

		_ = Should.Throw<SerializationException>(() => serializer.DeserializeObject(bytes, typeof(Int32Value)));
	}

	[Fact]
	public void CarryNoTrimmingAnnotation_OnTheTypeOrTheDescriptorConstructor()
	{
		typeof(ProtobufSerializer).GetCustomAttribute<RequiresUnreferencedCodeAttribute>().ShouldBeNull();
		typeof(ProtobufSerializer).GetCustomAttribute<RequiresDynamicCodeAttribute>().ShouldBeNull();

		var ctor = typeof(ProtobufSerializer).GetConstructor([typeof(Google.Protobuf.Reflection.MessageDescriptor[])]);
		ctor.ShouldNotBeNull();
		ctor.GetCustomAttribute<RequiresUnreferencedCodeAttribute>().ShouldBeNull();
	}

	[Fact]
	public void Register_TheDescriptorSerializer_ThroughTheContainer()
	{
		var services = new ServiceCollection();
		_ = services.AddProtobufSerializer([StringValue.Descriptor]);

		using var provider = services.BuildServiceProvider();
		var registry = provider.GetRequiredService<ISerializerRegistry>();

		registry.GetCurrent().Serializer.ShouldBeOfType<ProtobufSerializer>();
	}
}

internal static class ProtobufTestExtensions
{
	public static byte[] ToByteArrayForTest(this Google.Protobuf.IMessage message) => Google.Protobuf.MessageExtensions.ToByteArray(message);
}
