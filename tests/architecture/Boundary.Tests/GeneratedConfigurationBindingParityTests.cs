// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;

using Microsoft.Extensions.Configuration;

namespace Boundary.Tests;

/// <summary>
/// Every options type a shipped assembly binds with GENERATED configuration-binding code must end up with the
/// same values the reflection-based binder gives it.
/// </summary>
/// <remarks>
/// <para>
/// The configuration binding source generator and the reflection binder do not bind the same members. Bound
/// into an existing instance, which is what <c>OptionsBuilder.BindConfiguration</c> does, the generated code
/// assigns nothing to an <c>init</c>-only property and emits no diagnostic for it, while the reflection binder
/// sets it. A package that switches binders therefore stops applying a consumer's configured value, and where
/// the option has a default nothing reports it.
/// </para>
/// <para>
/// <b>How the population is derived.</b> Not from file or type names. The generator emits one
/// <c>BindCore(IConfiguration, ref T, bool, BinderOptions)</c> method per type it binds, into a type in its own
/// namespace inside the consuming assembly. Those methods are read from every shipped assembly, so the
/// population is exactly the set of types generated code binds, nested option types included.
/// </para>
/// <para>
/// <b>How a difference is found.</b> For each such type a configuration section is built that gives every
/// bindable member a value different from its default. Two fresh instances are bound from it: one through
/// <see cref="ConfigurationBinder"/> invoked by reflection, which generated code cannot intercept, and one
/// through the assembly's own generated method. Each public property is then compared.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Architecture")]
public sealed class GeneratedConfigurationBindingParityTests
{
	private const string GeneratorNamespace = "Microsoft.Extensions.Configuration.Binder.SourceGeneration";

	private static readonly MethodInfo ReflectionBind = typeof(ConfigurationBinder).GetMethod(
		nameof(ConfigurationBinder.Bind), [typeof(IConfiguration), typeof(object)])!;

	private static readonly Lazy<Census> Shipped = new(Measure);

	[Fact]
	public void Find_generated_binders_in_the_shipped_assemblies()
	{
		// Every arm below is vacuous if the generated methods were not discovered at all.
		Shipped.Value.Assemblies.ShouldBeGreaterThan(20, "generated configuration binders were not found in the shipped assemblies");
		Shipped.Value.Compared.Count.ShouldBeGreaterThan(50, "too few options types were bound to mean anything");
		Shipped.Value.MembersGivenAValue.ShouldBeGreaterThan(300);
	}

	[Fact]
	public void Detect_a_member_the_generated_binder_skips()
	{
		// The detector's own RED arm, independent of the framework: this test project binds with generated
		// code too, and the probe type below has one init-only member. It must be reported, and its settable
		// neighbour must not be.
		var difference = Compare(typeof(BindingParityProbeOptions), GeneratedBindCoreMethods(typeof(GeneratedConfigurationBindingParityTests).Assembly)
			.Single(method => method.GetParameters()[1].ParameterType.GetElementType() == typeof(BindingParityProbeOptions)));

		difference.Members.Select(member => member.Name).ShouldBe([nameof(BindingParityProbeOptions.InitOnly)]);
	}

	[Fact]
	public void Bind_every_member_the_reflection_binder_binds()
	{
		var differences = Shipped.Value.Compared
			.Where(result => result.Members.Any(member => member.ConfiguredValueLost) || result.Failure is not null)
			.Select(result => result with { Members = result.Members.Where(member => member.ConfiguredValueLost).ToList() })
			.ToList();

		differences.ShouldBeEmpty(
			"options bound by generated configuration-binding code do not receive the values the reflection binder "
			+ "gives them. A consumer's configured value for each member below is ignored. Give the member a public "
			+ "setter, or return the package to the reflection binder and declare that requirement:\n"
			+ Render(differences));
	}

	[Fact]
	public void Leave_no_bound_type_unexamined()
	{
		// A type the instrument could not construct was not compared, and silence about it would read as a pass.
		Shipped.Value.NotExamined.ShouldBeEmpty(
			"generated code binds these types and the parity check could not construct them:\n  "
			+ string.Join("\n  ", Shipped.Value.NotExamined));
	}

	/// <summary>
	/// Writes the full table to <c>generated-binding-parity.txt</c> in the system temp directory; run this
	/// arm alone and read that file to see the population.
	/// </summary>
	/// <remarks>
	/// NOT <see cref="AppContext.BaseDirectory"/>, which is the test assembly's own output directory. The
	/// required-test-evidence gate hashes EVERY file under that directory before and after the run and
	/// refuses the invocation when the two differ -- a dependency/configuration bundle that changes
	/// mid-run means the thing that was measured is not the thing that was discovered. A diagnostic dump
	/// landing there is indistinguishable from that, so this arm alone turned the whole
	/// Boundary.Tests invocation into "Execution dependency/configuration/data bundle changed", a message
	/// that names the bundle and not the writer. Measured 2026-12-03: it refused all three unit legs.
	/// </remarks>
	[Fact]
	public void Report_the_population()
	{
		var census = Shipped.Value;
		var path = Path.Combine(Path.GetTempPath(), "generated-binding-parity.txt");
		File.WriteAllText(path,
			$"assemblies={census.Assemblies} types={census.Compared.Count} members-given-a-value={census.MembersGivenAValue} "
			+ $"types-with-a-difference={census.Compared.Count(result => result.Members.Count > 0 || result.Failure is not null)} "
			+ $"not-examined={census.NotExamined.Count}\n"
			+ Render(census.Compared.Where(result => result.Members.Count > 0 || result.Failure is not null))
			+ "NOT EXAMINED\n  " + string.Join("\n  ", census.NotExamined) + "\n"
			+ $"MEMBERS GIVEN NO VALUE ({census.MembersGivenNoValue.Count}): the instrument has no value for the member's type, so it cannot differ here\n  "
			+ string.Join("\n  ", census.MembersGivenNoValue) + "\n");
		File.Exists(path).ShouldBeTrue($"the population table should have been written to {path}");
	}

	private static string Render(IEnumerable<TypeResult> results)
	{
		var text = new StringBuilder();
		foreach (var result in results.OrderBy(result => result.Assembly, StringComparer.Ordinal).ThenBy(result => result.Type, StringComparer.Ordinal))
		{
			if (result.Failure is not null)
			{
				text.AppendLine(CultureInfo.InvariantCulture, $"{result.Assembly} | {result.Type} | (whole type) | {result.Failure}");
			}

			foreach (var member in result.Members)
			{
				text.AppendLine(CultureInfo.InvariantCulture,
					$"{result.Assembly} | {result.Type} | {member.Name} | {(member.ConfiguredValueLost ? "CONFIGURED VALUE LOST" : "only generated code binds it")} | {member.Why} | reflection={member.Reflection} generated={member.Generated}");
			}
		}

		return text.ToString();
	}

	private static Census Measure()
	{
		var compared = new List<TypeResult>();
		var unconstructible = new List<(string Assembly, Type Type)>();
		var reached = new HashSet<Type>();
		var unsupplied = new SortedSet<string>(StringComparer.Ordinal);
		var assemblies = 0;
		var membersGivenAValue = 0;

		foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "Excalibur*.dll").Order(StringComparer.Ordinal))
		{
			if (Path.GetFileName(path).Contains(".Tests", StringComparison.Ordinal))
			{
				continue;
			}

			Assembly assembly;
			try
			{
				assembly = Assembly.LoadFrom(path);
			}
			catch (BadImageFormatException)
			{
				continue;
			}

			var binders = GeneratedBindCoreMethods(assembly);
			if (binders.Count == 0)
			{
				continue;
			}

			assemblies++;
			foreach (var binder in binders)
			{
				var type = binder.GetParameters()[1].ParameterType.GetElementType()!;
				if (!IsFrameworkOptionsShape(type))
				{
					continue;
				}

				if (type.IsAbstract || type.GetConstructor(Type.EmptyTypes) is null)
				{
					unconstructible.Add((assembly.GetName().Name!, type));
					continue;
				}

				var result = Compare(type, binder, reached, unsupplied);
				membersGivenAValue += result.ValuesSupplied;
				compared.Add(result);
			}
		}

		// A type bound through its constructor cannot be bound on its own into an existing instance. It is
		// examined where it occurs, as a member or an element of a type that was compared, or not at all.
		var notExamined = unconstructible
			.Where(entry => !reached.Contains(entry.Type))
			.Select(entry => $"{entry.Assembly} | {entry.Type.FullName} | no public parameterless constructor, and not reached through a compared type")
			.ToList();

		return new Census(assemblies, compared, notExamined, membersGivenAValue, unsupplied);
	}

	private static List<MethodInfo> GeneratedBindCoreMethods(Assembly assembly)
	{
		Type?[] types;
		try
		{
			types = assembly.GetTypes();
		}
		catch (ReflectionTypeLoadException exception)
		{
			types = exception.Types;
		}

		return types
			.Where(type => type is not null && type.Namespace == GeneratorNamespace)
			.SelectMany(type => type!.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
			.Where(method => method.Name == "BindCore" && method.GetParameters() is { Length: 4 } parameters
				&& parameters[0].ParameterType == typeof(IConfiguration) && parameters[1].ParameterType.IsByRef)
			.ToList();
	}

	/// <summary>A class of ours with properties; the generator also emits binders for collections and BCL types.</summary>
	private static bool IsFrameworkOptionsShape(Type type) =>
		type.IsClass && !type.IsGenericType && !typeof(IEnumerable).IsAssignableFrom(type)
		&& (type.Namespace?.StartsWith("Excalibur", StringComparison.Ordinal) == true || type == typeof(BindingParityProbeOptions));

	private static TypeResult Compare(Type type, MethodInfo generatedBindCore, HashSet<Type>? reached = null, SortedSet<string>? unsupplied = null)
	{
		reached ??= [];
		unsupplied ??= new SortedSet<string>(StringComparer.Ordinal);
		var assemblyName = generatedBindCore.DeclaringType!.Assembly.GetName().Name!;
		var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
		object defaults;
		try
		{
			defaults = Activator.CreateInstance(type)!;
			Supply(type, defaults, prefix: string.Empty, values, depth: 0, reached, unsupplied);
		}
		catch (Exception exception) when (exception is TargetInvocationException or MissingMethodException or InvalidOperationException)
		{
			return new TypeResult(assemblyName, type.FullName!, [], $"could not construct or describe the type: {Unwrap(exception).Message}", 0);
		}

		var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
		var byReflection = Activator.CreateInstance(type)!;
		var byGenerated = Activator.CreateInstance(type)!;
		var reflectionFailure = Try(() => ReflectionBind.Invoke(null, [configuration, byReflection]));
		var arguments = new object?[] { configuration, byGenerated, false, null };
		var generatedFailure = Try(() => generatedBindCore.Invoke(null, arguments));
		byGenerated = arguments[1]!;

		if (reflectionFailure is not null || generatedFailure is not null)
		{
			// Both refusing the same input is not a difference between the binders.
			return reflectionFailure is not null && generatedFailure is not null
				? new TypeResult(assemblyName, type.FullName!, [], null, values.Count)
				: new TypeResult(assemblyName, type.FullName!, [],
					$"only one binder threw: reflection={reflectionFailure ?? "ok"} generated={generatedFailure ?? "ok"}", values.Count);
		}

		var members = new List<MemberDifference>();
		foreach (var property in PublicReadableProperties(type))
		{
			string reflected;
			string generated;
			string unbound;
			try
			{
				reflected = Describe(property.GetValue(byReflection), 0);
				generated = Describe(property.GetValue(byGenerated), 0);
				unbound = Describe(property.GetValue(defaults), 0);
			}
			catch (TargetInvocationException)
			{
				continue;
			}

			if (!string.Equals(reflected, generated, StringComparison.Ordinal))
			{
				// The harmful direction is a value the reflection binder applied and generated code did not.
				// Where the reflection binder left the default and only generated code applied the value, no
				// configured value is lost; that is reported in the table and does not fail the guard.
				var lost = !string.Equals(reflected, unbound, StringComparison.Ordinal);
				members.Add(new MemberDifference(property.Name, Explain(property), Shorten(reflected), Shorten(generated), lost));
			}
		}

		return new TypeResult(assemblyName, type.FullName!, members, null, values.Count);
	}

	private static string Explain(PropertyInfo property)
	{
		var setter = property.SetMethod;
		if (setter is null)
		{
			return "no setter: the reflection binder fills the existing instance, generated code does not";
		}

		if (setter.ReturnParameter.GetRequiredCustomModifiers().Any(modifier => modifier.FullName == "System.Runtime.CompilerServices.IsExternalInit"))
		{
			return "init-only setter: generated code assigns nothing when binding an existing instance";
		}

		return setter.IsPublic
			? $"settable member of type {property.PropertyType.Name} that generated code binds differently"
			: "non-public setter";
	}

	private static string? Try(Action action)
	{
		try
		{
			action();
			return null;
		}
		catch (Exception exception)
		{
			var inner = Unwrap(exception);
			return $"{inner.GetType().Name}: {Shorten(inner.Message)}";
		}
	}

	private static Exception Unwrap(Exception exception) =>
		exception is TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : exception;

	private static string Shorten(string text) => text.Length <= 90 ? text : text[..90] + "...";

	private static IEnumerable<PropertyInfo> PublicReadableProperties(Type type) =>
		type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(property => property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0);

	/// <summary>Adds, for every member whose type is understood, a configuration value different from its default.</summary>
	private static void Supply(
		Type type, object? instance, string prefix, Dictionary<string, string?> values, int depth,
		HashSet<Type> reached, SortedSet<string> unsupplied)
	{
		_ = reached.Add(type);
		foreach (var property in PublicReadableProperties(type))
		{
			object? current = null;
			try
			{
				current = instance is null ? null : property.GetValue(instance);
			}
			catch (TargetInvocationException)
			{
				// A getter that throws on an unconfigured instance still gets a value below.
			}

			var key = prefix + property.Name;
			var memberType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

			if (Scalar(memberType, current, property.Name, 0) is { } scalar)
			{
				values[key] = scalar;
			}
			else if (ElementType(memberType) is { } element)
			{
				var slots = element.Key is null ? ["0", "1"] : element.Key == typeof(string) ? new[] { "first", "second" } : [];
				for (var index = 0; index < slots.Length; index++)
				{
					if (Scalar(element.Value, null, property.Name, index) is { } item)
					{
						values[$"{key}:{slots[index]}"] = item;
					}
					else if (depth < 3 && IsComplex(element.Value))
					{
						// An element bound member by member, including one bound through its constructor.
						Supply(element.Value, null, $"{key}:{slots[index]}:", values, depth + 1, reached, unsupplied);
					}
					else
					{
						_ = unsupplied.Add($"{type.FullName}.{property.Name} : {property.PropertyType.Name}");
					}
				}
			}
			else if (depth < 3 && IsComplex(memberType))
			{
				var nested = current ?? (memberType.GetConstructor(Type.EmptyTypes) is null ? null : Activator.CreateInstance(memberType));
				Supply(memberType, nested, key + ":", values, depth + 1, reached, unsupplied);
			}
			else
			{
				_ = unsupplied.Add($"{type.FullName}.{property.Name} : {property.PropertyType.Name}");
			}
		}
	}

	/// <summary>
	/// A type bound member by member: one of our classes, or any struct that is not a scalar the binders
	/// convert from one string (a hash algorithm name, a version pair).
	/// </summary>
	private static bool IsComplex(Type type) =>
		(type.IsClass && !type.IsAbstract && !typeof(Delegate).IsAssignableFrom(type)
			&& type.Namespace?.StartsWith("Excalibur", StringComparison.Ordinal) == true)
		|| (type.IsValueType && !type.IsPrimitive && !type.IsEnum);

	private static (Type? Key, Type Value)? ElementType(Type type)
	{
		if (type == typeof(string))
		{
			return null;
		}

		if (type == typeof(byte[]))
		{
			return null;
		}

		if (type.IsArray)
		{
			return (null, type.GetElementType()!);
		}

		foreach (var candidate in type.GetInterfaces().Append(type).Where(candidate => candidate.IsGenericType))
		{
			var definition = candidate.GetGenericTypeDefinition();
			if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>))
			{
				return (candidate.GetGenericArguments()[0], candidate.GetGenericArguments()[1]);
			}
		}

		foreach (var candidate in type.GetInterfaces().Append(type).Where(candidate => candidate.IsGenericType))
		{
			if (candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
			{
				return (null, candidate.GetGenericArguments()[0]);
			}
		}

		return null;
	}

	private static string? Scalar(Type type, object? current, string name, int variant)
	{
		type = Nullable.GetUnderlyingType(type) ?? type;
		// A dictionary of object values receives the configured text as it is.
		if (type == typeof(string) || type == typeof(object))
		{
			return $"configured-{name}-{variant}";
		}

		// Both binders read a byte array from one base64 value, not from indexed elements.
		if (type == typeof(byte[]))
		{
			return Convert.ToBase64String([7, (byte)(8 + variant), 9]);
		}

		// A type named in configuration. Neither binder is documented to convert one; supplying it shows
		// whether they at least agree on refusing or ignoring it.
		if (type == typeof(Type))
		{
			return variant == 0 ? "System.String" : "System.Int32";
		}

		if (type == typeof(Version))
		{
			return $"4.3.2.{variant + 1}";
		}

		if (type == typeof(CultureInfo))
		{
			return variant == 0 ? "fr-FR" : "de-DE";
		}

		if (type == typeof(DateOnly))
		{
			return $"2031-02-0{variant + 3}";
		}

		if (type == typeof(TimeOnly))
		{
			return $"04:05:0{variant + 6}";
		}

		if (type == typeof(bool))
		{
			return current is true ? "false" : "true";
		}

		if (type.IsEnum)
		{
			var names = Enum.GetNames(type);
			var other = names.Where(candidate => !string.Equals(candidate, current?.ToString(), StringComparison.Ordinal)).Skip(variant).FirstOrDefault()
				?? names.FirstOrDefault(candidate => !string.Equals(candidate, current?.ToString(), StringComparison.Ordinal));
			return other;
		}

		if (type == typeof(TimeSpan))
		{
			return ((current as TimeSpan? ?? TimeSpan.Zero) + TimeSpan.FromSeconds(83 + variant)).ToString("c", CultureInfo.InvariantCulture);
		}

		if (type == typeof(Uri))
		{
			return $"https://configured.example/{name}/{variant}";
		}

		if (type == typeof(Guid))
		{
			return $"0f8fad5b-d9cb-469f-a165-70867728950{variant}";
		}

		if (type == typeof(DateTimeOffset) || type == typeof(DateTime))
		{
			return $"2031-02-0{variant + 3}T04:05:06Z";
		}

		if (type == typeof(char))
		{
			return current is 'q' ? "r" : "q";
		}

		if (type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) || type == typeof(int)
			|| type == typeof(uint) || type == typeof(long) || type == typeof(ulong) || type == typeof(float) || type == typeof(double)
			|| type == typeof(decimal))
		{
			var now = current is null ? 0m : Convert.ToDecimal(current, CultureInfo.InvariantCulture);
			var next = now is >= 0 and < 100 ? now + 7 + variant : 7 + variant;
			return next.ToString(CultureInfo.InvariantCulture);
		}

		return null;
	}

	/// <summary>A canonical, order-preserving text form of a bound value, deep enough to compare nested options.</summary>
	private static string Describe(object? value, int depth)
	{
		switch (value)
		{
			case null:
				return "null";
			case string text:
				return "\"" + text + "\"";
			case IFormattable formattable:
				return formattable.ToString(null, CultureInfo.InvariantCulture);
			case IDictionary dictionary:
				return "{" + string.Join(",", dictionary.Keys.Cast<object>().Select(key => key + "=" + Describe(dictionary[key], depth + 1)).Order(StringComparer.Ordinal)) + "}";
			case IEnumerable sequence:
				return "[" + string.Join(",", sequence.Cast<object?>().Select(item => Describe(item, depth + 1))) + "]";
		}

		var type = value.GetType();
		if (depth >= 4 || type.Namespace?.StartsWith("Excalibur", StringComparison.Ordinal) != true)
		{
			return value is Uri or Type or bool or Enum || type.IsValueType ? value.ToString()! : type.Name;
		}

		var parts = new List<string>();
		foreach (var property in PublicReadableProperties(type))
		{
			try
			{
				parts.Add(property.Name + ":" + Describe(property.GetValue(value), depth + 1));
			}
			catch (TargetInvocationException)
			{
				parts.Add(property.Name + ":<throws>");
			}
		}

		return "{" + string.Join(";", parts) + "}";
	}

	private sealed record MemberDifference(string Name, string Why, string Reflection, string Generated, bool ConfiguredValueLost);

	private sealed record TypeResult(string Assembly, string Type, IReadOnlyList<MemberDifference> Members, string? Failure, int ValuesSupplied);

	private sealed record Census(
		int Assemblies, IReadOnlyList<TypeResult> Compared, IReadOnlyList<string> NotExamined, int MembersGivenAValue,
		IReadOnlyCollection<string> MembersGivenNoValue);
}

/// <summary>
/// Detector probe, not a framework type: one member generated binding code assigns and one it does not.
/// </summary>
public sealed class BindingParityProbeOptions
{
	/// <summary>Bound by both binders.</summary>
	public string? Settable { get; set; }

	/// <summary>Bound by the reflection binder only.</summary>
	public string? InitOnly { get; init; }
}

/// <summary>Detector probe: the call that makes this test project's own generated binder cover the probe type.</summary>
public static class BindingParityProbeBinding
{
	/// <summary>Binds the probe options the way a registration builder binds its options.</summary>
	/// <param name="configuration">The section to bind from.</param>
	/// <param name="options">The existing instance to bind into.</param>
	public static void Bind(IConfiguration configuration, BindingParityProbeOptions options) => configuration.Bind(options);
}
