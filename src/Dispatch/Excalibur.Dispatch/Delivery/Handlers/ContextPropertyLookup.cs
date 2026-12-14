// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Excalibur.Dispatch.Delivery.Handlers;

/// <summary>
/// Finds a preserved context property without generating code or exposing hidden base properties.
/// </summary>
internal static class ContextPropertyLookup
{
	internal static PropertyInfo? Find(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type handlerType)
	{
		foreach (var property in handlerType.GetProperties())
		{
			if (property.PropertyType != typeof(IMessageContext) || property.GetIndexParameters().Length != 0)
			{
				continue;
			}

			if (property.SetMethod is { } setter)
			{
				if (!setter.IsStatic)
				{
					return property;
				}

				continue;
			}

			// Reflection omits an inherited property's private setter when the reflected type is derived.
			// Walk from the annotated type: BaseType propagates PublicProperties, while DeclaringType
			// does not carry that annotation. Recover only this visible property's exact definition.
			for (var baseType = handlerType.BaseType; baseType is not null; baseType = baseType.BaseType)
			{
				if (baseType != property.DeclaringType)
				{
					continue;
				}

				foreach (var declaredProperty in baseType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
				{
					if (declaredProperty.HasSameMetadataDefinitionAs(property) && declaredProperty.SetMethod is { IsStatic: false })
					{
						return declaredProperty;
					}
				}

				break;
			}
		}

		return null;
	}
}
