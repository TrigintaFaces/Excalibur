// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Dispatch.Options.Configuration;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.Tests.Messaging.Configuration;

/// <summary>
/// Every settable <see cref="DispatchOptions"/> value set through the dispatch builder must reach the
/// resolved <see cref="IOptions{TOptions}"/>. The property list is enumerated, not written by hand, so a
/// property added to the options graph without being carried by the builder fails here by name.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch")]
[Trait(TraitNames.Feature, TestFeatures.Configuration)]
public sealed class DispatchBuilderOptionsPropagationShould
{
	public static TheoryData<string> LeafPaths()
	{
		var data = new TheoryData<string>();
		foreach (var path in EnumerateLeaves(typeof(DispatchOptions), prefix: string.Empty))
		{
			data.Add(path);
		}

		return data;
	}

	[Fact]
	public void EnumerateTheFlagsThatWereSilentlyDropped()
	{
		// Control: the enumeration must reach the nested feature flags, or every theory row below is vacuous.
		var paths = EnumerateLeaves(typeof(DispatchOptions), string.Empty).ToList();
		paths.ShouldContain("Features.RunEventHandlersConcurrently");
		paths.ShouldContain("Features.AllowStreamingWithoutPipelineSecurity");
		paths.ShouldContain("Features.EnableAuthorization");
	}

	[Theory]
	[MemberData(nameof(LeafPaths))]
	public void CarryAValueSetThroughConfigureOptions(string path)
	{
		var expected = NonDefault(path);
		var services = new ServiceCollection();
		_ = services.AddDispatch(dispatch => dispatch.ConfigureOptions<DispatchOptions>(o => Set(o, path, expected)));

		using var provider = services.BuildServiceProvider();
		var actual = Get(provider.GetRequiredService<IOptions<DispatchOptions>>().Value, path);

		actual.ShouldBe(expected, $"DispatchOptions.{path} set through the builder was not carried to IOptions<DispatchOptions>");
	}

	[Theory]
	[MemberData(nameof(LeafPaths))]
	public void CarryAValueSetThroughWithOptions(string path)
	{
		var expected = NonDefault(path);
		var services = new ServiceCollection();
		_ = services.AddDispatch(dispatch => dispatch.WithOptions(o => Set(o, path, expected)));

		using var provider = services.BuildServiceProvider();
		var actual = Get(provider.GetRequiredService<IOptions<DispatchOptions>>().Value, path);

		actual.ShouldBe(expected, $"DispatchOptions.{path} set through WithOptions was not carried to IOptions<DispatchOptions>");
	}

	[Fact]
	public void KeepTheDefaultWhenTheBuilderDoesNotSetTheFlag()
	{
		// Liveness partner: carrying a value must not invent one.
		var services = new ServiceCollection();
		_ = services.AddDispatch(_ => { });

		using var provider = services.BuildServiceProvider();
		var features = provider.GetRequiredService<IOptions<DispatchOptions>>().Value.Features;

		features.RunEventHandlersConcurrently.ShouldBeFalse();
		features.AllowStreamingWithoutPipelineSecurity.ShouldBeFalse();
	}

	private static IEnumerable<string> EnumerateLeaves(Type type, string prefix)
	{
		foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
		{
			if (property.GetSetMethod() is null)
			{
				continue;
			}

			var path = prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}";
			if (IsLeaf(property.PropertyType))
			{
				yield return path;
			}
			else
			{
				foreach (var nested in EnumerateLeaves(property.PropertyType, path))
				{
					yield return nested;
				}
			}
		}
	}

	private static bool IsLeaf(Type type) =>
		type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(TimeSpan) ||
		Nullable.GetUnderlyingType(type) is not null;

	private static (object Owner, PropertyInfo Property) Resolve(object root, string path)
	{
		var segments = path.Split('.');
		var owner = root;
		for (var i = 0; i < segments.Length - 1; i++)
		{
			owner = owner.GetType().GetProperty(segments[i])!.GetValue(owner)!;
		}

		return (owner, owner.GetType().GetProperty(segments[^1])!);
	}

	private static object? Get(object root, string path)
	{
		var (owner, property) = Resolve(root, path);
		return property.GetValue(owner);
	}

	private static void Set(object root, string path, object? value)
	{
		var (owner, property) = Resolve(root, path);
		property.SetValue(owner, value);
	}

	private static object? NonDefault(string path)
	{
		var current = Get(new DispatchOptions(), path);
		return current switch
		{
			bool b => !b,
			int i => i + 7,
			long l => l + 7,
			TimeSpan t => t + TimeSpan.FromSeconds(13),
			string s => s + "-changed",
			Enum e => Enum.GetValues(e.GetType()).Cast<object>().First(v => !v.Equals(e)),
			_ => throw new InvalidOperationException($"No non-default value rule for DispatchOptions.{path} ({current?.GetType()})"),
		};
	}
}
