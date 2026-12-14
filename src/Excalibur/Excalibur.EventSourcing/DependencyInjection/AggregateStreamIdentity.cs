// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Domain.Model;

namespace Excalibur.EventSourcing.DependencyInjection;

/// <summary>
/// Refuses, when a repository is registered, an aggregate whose stream identity would be derived from the CLR
/// type name or a key's default <see cref="object.ToString"/>.
/// </summary>
internal static class AggregateStreamIdentity
{
	/// <summary>Validates the aggregate and key types of a repository registration.</summary>
	/// <exception cref="InvalidOperationException">The aggregate declares no name, or the key has no invariant formatting.</exception>
	internal static void Require<TAggregate, TKey>()
		where TKey : notnull
	{
		// An aggregate implementing IAggregateRoot itself supplies its own AggregateType and Id; only the
		// framework base derives them, so only it is checked.
		if (!DerivesFromAggregateRoot(typeof(TAggregate)))
		{
			return;
		}

		if (StreamNameAttribute.GetDeclaredName(typeof(TAggregate)) is null)
		{
			throw new InvalidOperationException(
				$"Aggregate type '{typeof(TAggregate)}' declares no stream name. Add [StreamName(\"...\")] to "
				+ $"'{typeof(TAggregate).Name}'. The name addresses the aggregate's stream in the event store, so it "
				+ "must not change when the class is renamed or moved. [MessageName] does not name a stream: it "
				+ "names a MESSAGE, and an aggregate is never dispatched or serialized as itself. If this type "
				+ $"previously relied on [MessageName], carry the same value to [StreamName(\"...\")] so any stream "
				+ "already written stays readable.");
		}

		if (typeof(TKey) != typeof(string) && !typeof(IFormattable).IsAssignableFrom(typeof(TKey)))
		{
			throw new InvalidOperationException(
				$"Aggregate key type '{typeof(TKey)}' cannot address a stream: it is neither a string nor IFormattable. "
				+ "A key's default ToString is not used, because a record prints its type name, so renaming the key "
				+ $"type would orphan every stored stream. Implement IFormattable on '{typeof(TKey).Name}' and return "
				+ "the key's stable text from ToString(format, formatProvider).");
		}
	}

	/// <summary>
	/// Reports whether a type takes its stream category from the framework's aggregate base.
	/// </summary>
	/// <param name="type">The aggregate type.</param>
	/// <returns>
	/// <see langword="true"/> when the category comes from a declared attribute, so it is knowable from the
	/// type alone; otherwise <see langword="false"/>, meaning the type implements the aggregate contracts
	/// directly and supplies its own value per instance.
	/// </returns>
	/// <remarks>
	/// Exposed so the repository applies the SAME rule this gate does. Two copies of "does the category
	/// come from the attribute" would be free to drift, and the drift would be silent: the gate exempting a
	/// type the repository then refused is exactly the contradiction this predicate exists to prevent.
	/// </remarks>
	internal static bool TakesCategoryFromAttribute(Type type) => DerivesFromAggregateRoot(type);

	private static bool DerivesFromAggregateRoot(Type type)
	{
		for (var current = type.BaseType; current is not null; current = current.BaseType)
		{
			if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(AggregateRoot<>))
			{
				return true;
			}
		}

		return false;
	}
}
