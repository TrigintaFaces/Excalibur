// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Microsoft.CodeAnalysis;

namespace Excalibur.Dispatch.SourceGenerators;

internal static class GeneratorTypeNaming
{
	/// <summary>
	///     Whether a generated compilation unit in the same assembly can write this type's name. Every
	///     emitter that puts a type into a <c>typeof(...)</c>, a cast or a type argument must ask this
	///     first: a name the generated file cannot see is an accessibility error (CS0122) in generated
	///     source the consumer did not write and cannot fix without widening a type for a reason the
	///     compiler does not explain. Skipping the type instead leaves the consumer's build succeeding.
	/// </summary>
	/// <param name="type">The type an emitter is about to name.</param>
	/// <param name="compilation">The compilation the generated file will be added to.</param>
	/// <returns><see langword="true" /> when the type can be named at a generated call site.</returns>
	internal static bool CanNameType(ITypeSymbol type, Compilation compilation)
	{
		if (type is IArrayTypeSymbol array)
		{
			return CanNameType(array.ElementType, compilation);
		}

		if (type is not INamedTypeSymbol named || named.IsAnonymousType || named.IsUnboundGenericType
			|| named.IsFileLocal || named.TypeKind == TypeKind.Error
			|| !compilation.IsSymbolAccessibleWithin(named, compilation.Assembly))
		{
			return false;
		}

		return (named.ContainingType is null || CanNameType(named.ContainingType, compilation))
			&& named.TypeArguments.All(argument => CanNameType(argument, compilation));
	}
}
