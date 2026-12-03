// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Excalibur.Dispatch.Serialization.Avro;
using Excalibur.Dispatch.Serialization.MessagePack;

namespace Excalibur.Dispatch.Serialization.Tests;

/// <summary>
/// The MessagePack and Avro serializers reflect and generate code at run time. Their registration methods are what a
/// consumer calls, so the trimming and dynamic-code requirements must be declared there: the annotation is what makes
/// the consumer's own trimmed or Native AOT publish warn at the call site. A suppression on the registration method
/// hid it, so the publish succeeded and the serializer failed at run time.
/// </summary>
[Trait(TraitNames.Component, TestComponents.Serialization)]
[Trait(TraitNames.Category, TestCategories.Unit)]
public sealed class BinarySerializerRegistrationWarnsUnderAotShould
{
	public static TheoryData<Type> RegistrationTypes => new() { typeof(MessagePackSerializationExtensions), typeof(AvroSerializationExtensions) };

	[Theory]
	[MemberData(nameof(RegistrationTypes))]
	public void DeclareTheTrimmingAndDynamicCodeRequirementOnEveryRegistrationMethod(Type registration)
	{
		var methods = registration.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
		methods.ShouldNotBeEmpty("the registration type must expose its registration methods");

		foreach (var method in methods)
		{
			method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>()
				.ShouldNotBeNull($"{registration.Name}.{method.Name} must warn a trimmed consumer");
			method.GetCustomAttribute<RequiresDynamicCodeAttribute>()
				.ShouldNotBeNull($"{registration.Name}.{method.Name} must warn a Native AOT consumer");
			method.GetCustomAttributes<UnconditionalSuppressMessageAttribute>()
				.ShouldBeEmpty($"{registration.Name}.{method.Name} must not hide the requirement");
		}
	}
}
