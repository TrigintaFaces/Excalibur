// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

namespace Excalibur.EventSourcing;

/// <summary>
/// The rule every value that forms part of a stream's key obeys: no leading or trailing whitespace.
/// </summary>
/// <remarks>
/// <para>
/// This is the single definition of the rule, applied to the aggregate identifier, the aggregate type and
/// the event identifier. Keeping one definition is deliberate: the same question answered in two places
/// eventually gets two answers.
/// </para>
/// <para>
/// <strong>Why a padded identifier is refused rather than trimmed.</strong> SQL comparison pads the shorter
/// operand with blanks — that is ANSI comparison semantics, and a binary collation does not change it — so
/// a store asked for <c>order-1</c> with a bare equality also matches a row written under <c>order-1 </c>.
/// The shipped SQL Server schema therefore carries a persisted byte length beside each key column, which
/// makes the two identifiers DISTINCT streams. Both outcomes are wrong for a caller who did not mean to
/// pad: distinct streams lose the events silently, and merged streams would join two callers' histories.
/// Trimming the value would pick the second of those on the caller's behalf, so the value is refused and
/// the caller is told at the point the mistake was made.
/// </para>
/// <para>
/// <strong>Cost.</strong> For a well-formed identifier this inspects two characters and allocates nothing,
/// so it is safe on an append or load path.
/// </para>
/// <para>
/// <strong>The event TYPE is guarded for a different reason, and the difference matters.</strong>
/// <c>EventType</c> sits in no unique key and has no length column beside it, so there is no
/// padded-comparison collision for it — it is the payload discriminator, not part of stream identity.
/// Its harm is that a reader resolves it to a CLR type, so <c>"OrderPlaced "</c> matches no type and the
/// read fails outright. That failure is loud rather than silent, which makes it the lesser defect of the
/// two; it is guarded here because it is one line in the same constructor. Recorded explicitly so that
/// nobody removes the guard on the correct observation that the padded-comparison argument does not
/// apply to it.
/// </para>
/// <para>
/// Interior whitespace is not inspected: <c>order 1</c> is a legitimate identifier that round-trips
/// unchanged. Only the surrounding kind is ambiguous under padded comparison.
/// </para>
/// <para>
/// <strong>Scope, so this is not over-read.</strong> A padded aggregate identifier yields a second
/// stream of the caller's OWN, inside their own tenant — silent partial history. It is not the
/// cross-tenant collision a padded tenant term would be, and every provider already agrees on it:
/// SQL Server disambiguates padding on the read path as well as in the key, and Postgres, Oracle and
/// the document stores do not blank-pad at all. So this closes a consumer footgun; it is not repairing
/// a divergence between implementations.
/// </para>
/// </remarks>
public static class StreamIdentity
{
	/// <summary>
	/// The one refusal wording for a padded stream identifier.
	/// </summary>
	private const string SurroundingWhitespaceMessage =
		"Stream identifier has leading or trailing whitespace. It is refused rather than trimmed: SQL " +
		"comparison pads the shorter operand, so a padded identifier either addresses a different stream " +
		"than the caller intended or merges two of them, and trimming it would choose one of those " +
		"silently. Pass the identifier without the whitespace.";

	/// <summary>
	/// Determines whether a stream identifier carries leading or trailing whitespace.
	/// </summary>
	/// <param name="value"> The identifier to inspect. </param>
	/// <returns>
	/// <see langword="true" /> when <paramref name="value" /> names something and its first or last
	/// character is whitespace; <see langword="false" /> otherwise, including for <see langword="null" />,
	/// the empty string and a value made only of whitespace. Those name no stream at all and are judged by
	/// each caller's own missing-value rule.
	/// </returns>
	public static bool HasSurroundingWhitespace([NotNullWhen(true)] string? value)
		=> value is { Length: > 0 }
			&& (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
			&& !string.IsNullOrWhiteSpace(value);

	/// <summary>
	/// Throws when a stream identifier carries leading or trailing whitespace.
	/// </summary>
	/// <param name="value"> The identifier to inspect. </param>
	/// <param name="paramName"> The name of the parameter that supplied <paramref name="value" />. </param>
	/// <exception cref="ArgumentException">
	/// <paramref name="value" /> has leading or trailing whitespace.
	/// </exception>
	/// <remarks>
	/// <see langword="null" />, the empty string and a value made only of whitespace pass: whether a
	/// missing identifier is acceptable is a separate decision each entry point makes for itself.
	/// </remarks>
	public static void ThrowIfSurroundingWhitespace(string? value, string paramName)
	{
		if (HasSurroundingWhitespace(value))
		{
			throw new ArgumentException(SurroundingWhitespaceMessage, paramName);
		}
	}
}
