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

		if (MessageNameHelper.GetDeclaredName(typeof(TAggregate)) is null)
		{
			throw new InvalidOperationException(
				$"Aggregate type '{typeof(TAggregate)}' declares no stream name. Add [MessageName(\"...\")] to "
				+ $"'{typeof(TAggregate).Name}'. The name addresses the aggregate's stream in the event store, so it "
				+ "must not change when the class is renamed or moved. Streams written before the name was required "
				+ $"used the class name, so declare [MessageName(\"{typeof(TAggregate).Name}\")] to keep reading them.");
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
