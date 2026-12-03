// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;
using System.Runtime.CompilerServices;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace Boundary.Tests;

/// <summary>
/// A consumer reaches the everyday surface without hunting for namespaces: handler interfaces sit beside the
/// message interfaces in <c>Excalibur.Dispatch</c>, and every extension on a framework builder is declared in
/// <c>Microsoft.Extensions.DependencyInjection</c> (where the registration call that hands out the builder
/// already is) or in the builder's own namespace.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class OneUsingReachesTheSurfaceShould
{
	private const string DependencyInjection = "Microsoft.Extensions.DependencyInjection";

	[Theory]
	[InlineData(typeof(IActionHandler<>))]
	[InlineData(typeof(IActionHandler<,>))]
	[InlineData(typeof(IEventHandler<>))]
	[InlineData(typeof(IDocumentHandler<>))]
	[InlineData(typeof(IStreamingDocumentHandler<,>))]
	[InlineData(typeof(IStreamConsumerHandler<>))]
	[InlineData(typeof(IStreamTransformHandler<,>))]
	[InlineData(typeof(IProgressDocumentHandler<>))]
	public void DeclareHandlerInterfacesBesideTheMessageInterfaces(Type handler) =>
		handler.Namespace.ShouldBe(typeof(IDispatchAction).Namespace);

	[Fact]
	public void DeclareFrameworkBuilderExtensionsWhereTheBuilderIsReachable()
	{
		var checkedMethods = 0;
		var misplaced = new List<string>();
		foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()
			.Where(static a => a.GetName().Name?.StartsWith("Excalibur", StringComparison.Ordinal) == true))
		{
			foreach (var type in SafeExportedTypes(assembly))
			{
				if (!type.IsAbstract || !type.IsSealed || !type.IsDefined(typeof(ExtensionAttribute), false))
				{
					continue;
				}

				foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
				{
					if (!method.IsDefined(typeof(ExtensionAttribute), false))
					{
						continue;
					}

					var target = method.GetParameters()[0].ParameterType;
					if (target.IsGenericType)
					{
						target = target.GetGenericTypeDefinition();
					}

					if (target.Namespace?.StartsWith("Excalibur", StringComparison.Ordinal) != true
						|| !target.Name.Split('`')[0].EndsWith("Builder", StringComparison.Ordinal))
					{
						continue;
					}

					checkedMethods++;
					if (type.Namespace != DependencyInjection && type.Namespace != target.Namespace)
					{
						misplaced.Add($"{type.FullName}.{method.Name}(this {target.Name}) in {assembly.GetName().Name}");
					}
				}
			}
		}

		checkedMethods.ShouldBeGreaterThan(100, "the scan must reach the framework's builder extensions to mean anything");
		misplaced.Distinct().Order(StringComparer.Ordinal).ShouldBeEmpty();
	}

	private static IEnumerable<Type> SafeExportedTypes(Assembly assembly)
	{
		try
		{
			return assembly.GetExportedTypes();
		}
		catch (ReflectionTypeLoadException ex)
		{
			return ex.Types.Where(static t => t is { IsPublic: true })!;
		}
	}
}
