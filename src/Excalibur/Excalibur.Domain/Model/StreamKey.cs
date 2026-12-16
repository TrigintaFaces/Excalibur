// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Globalization;


namespace Excalibur.Domain.Model;

/// <summary>
/// Formats an aggregate key into the string that addresses its stream, and names the rules a declared stream
/// identity must meet.
/// </summary>
internal static class StreamKey
{
	/// <summary>Formats a key with the invariant culture.</summary>
	/// <typeparam name="TKey">The aggregate key type.</typeparam>
	/// <param name="key">The key; a null key formats as the empty string.</param>
	/// <returns>The stream key.</returns>
	/// <exception cref="InvalidOperationException">The key type is neither a string nor <see cref="IFormattable"/>.</exception>
	internal static string Format<TKey>(TKey key) => key switch
	{
		null => string.Empty,
		string text => text,
		IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
		_ => throw new InvalidOperationException(UnsupportedKeyMessage(typeof(TKey))),
	};

	internal static string UnsupportedKeyMessage(Type keyType) =>
		$"Aggregate key type '{keyType}' cannot address a stream: it is neither a string nor IFormattable. "
		+ "A key's default ToString is not used, because a record prints its type name, so renaming the key "
		+ $"type would orphan every stored stream. Implement IFormattable on '{keyType.Name}' and return the "
		+ "key's stable text from ToString(format, formatProvider).";

	internal static string MissingNameMessage(Type aggregateType) =>
		$"Aggregate type '{aggregateType}' declares no stream name. Add [StreamName(\"...\")] to "
		+ $"'{aggregateType.Name}'. The name addresses the aggregate's stream in "
		+ "the event store, so it must not change when the class is renamed or moved; an existing stream "
		+ $"was written under the class name, so declare [StreamName(\"{aggregateType.Name}\")] to keep "
		+ "reading it. [MessageName] no longer names a stream: it names a MESSAGE, and an aggregate is "
		+ "never dispatched or serialized as itself. If this type previously relied on [MessageName] for "
		+ "its stream, carry the SAME value across to [StreamName] so the existing stream stays readable.";
}
