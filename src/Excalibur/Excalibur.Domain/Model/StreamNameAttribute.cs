// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Reflection;

namespace Excalibur.Domain.Model;

/// <summary>
/// Declares the stable name under which an aggregate's events are stored.
/// </summary>
/// <remarks>
/// <para>
/// <b>This names a CATEGORY, not a stream.</b> A stream is addressed by the category together with the
/// aggregate's own key, so two instances of one aggregate type already occupy different streams. Declaring
/// <c>[StreamName("order")]</c> on an <c>Order</c> aggregate does not put all orders in one stream; it
/// says that every order's stream is addressed under the <c>order</c> category.
/// </para>
/// <para>
/// <b>The name must never change once events exist under it.</b> It is the address of stored history, so
/// it is declared here rather than derived from the CLR type name, which moves when a class is renamed or
/// relocated. Renaming a class is a refactor; renaming its stream orphans every event already written.
/// </para>
/// <para>
/// <b>Why this is not <c>[MessageName]</c>.</b> That attribute names a <i>message</i> — the stable identity
/// a dispatched, serialized, transported payload is known by, drawn from a global namespace whose
/// uniqueness is enforced at registration. An aggregate is none of those things: it is never dispatched and
/// never serialized as itself, and it does not join the message-type registry, so it never received that
/// uniqueness guarantee even while using the attribute that advertises it. The two names also answer to
/// different owners — a message name is a messaging concern and a stream name is a persistence one — which
/// is why this attribute lives beside the aggregate model rather than in the messaging abstractions.
/// </para>
/// <para>
/// <b>Separating customer data from government data, or any similar split, is NOT what this attribute is
/// for.</b> Three different wishes get confused here, and only one of them is a category concern:
/// </para>
/// <list type="bullet">
/// <item>
/// A separate consistency and concurrency boundary per order: you already have it. Each aggregate instance
/// is its own stream, and optimistic concurrency is scoped to that stream.
/// </item>
/// <item>
/// A separate category, so the two sets can be subscribed to or projected independently: that is a
/// category concern, and the honest test is whether the two enforce <i>different invariants</i>. If a
/// government order must satisfy a rule a customer order need not, they are different aggregates and each
/// declares its own name. If they enforce identical rules and differ by a classification value, they are
/// one aggregate and the value is data.
/// </item>
/// <item>
/// Separate physical placement — a different database, retention schedule, residency or audit regime: that
/// is a store concern, decided where the store is registered, and it must not be expressed by cloning an
/// aggregate type. Compliance placement and domain modelling are different axes and coupling them makes
/// both harder to change.
/// </item>
/// </list>
/// <para>
/// <b>Validation is owned here and is deliberately independent of message-name validation.</b> The two
/// rules happen to coincide today. They are not the same rule: tightening what a message may be called is
/// a free change, while tightening what a stream may be called would reject names that stored history is
/// already addressed by. Keeping the checks separate means the second can never happen as a side effect of
/// the first.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [StreamName("order")]
/// public sealed class Order : AggregateRoot&lt;string&gt;
/// {
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class StreamNameAttribute : Attribute
{
	/// <summary>
	/// The greatest number of characters a stream name may contain.
	/// </summary>
	public const int MaxLength = 256;

	/// <summary>
	/// One resolved name per aggregate type, for the life of the process.
	/// </summary>
	/// <remarks>
	/// A declared attribute cannot change for a type that is already loaded, so this is a pure memo rather
	/// than a cache with an invalidation story. It exists because the resolution sits on a per-operation
	/// path, not to make a slow lookup faster.
	/// </remarks>
	private static readonly ConcurrentDictionary<Type, string?> DeclaredNames = new();

	/// <summary>
	/// Initializes a new instance of the <see cref="StreamNameAttribute"/> class.
	/// </summary>
	/// <param name="name">The stable category name for the aggregate's stored events.</param>
	/// <exception cref="ArgumentException">
	/// <paramref name="name"/> is empty or whitespace, exceeds <see cref="MaxLength"/> characters, or
	/// contains a character outside the permitted set. A name must begin and end with an ASCII letter or
	/// digit, and may contain letters, digits, <c>.</c>, <c>_</c>, <c>:</c> and <c>-</c> between them.
	/// </exception>
	public StreamNameAttribute(string name) => Name = Validate(name);

	/// <summary>
	/// Gets the stable category name for the aggregate's stored events.
	/// </summary>
	public string Name { get; }

	/// <summary>
	/// Gets the stream category <paramref name="aggregateType"/> declares, or <see langword="null"/> when
	/// it declares none.
	/// </summary>
	/// <param name="aggregateType">The aggregate type.</param>
	/// <returns>The declared category name, or <see langword="null"/>.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="aggregateType"/> is <see langword="null"/>.</exception>
	/// <exception cref="InvalidOperationException">
	/// <paramref name="aggregateType"/> is a constructed generic type declaring a stream name.
	/// </exception>
	/// <remarks>
	/// <para>
	/// Public because resolving an aggregate type to its category is a legitimate consumer need — a
	/// projection, an administrative tool or a migration script has to perform the same lookup the
	/// repository does, and reimplementing it against the attribute invites the two to drift.
	/// </para>
	/// <para>
	/// <b>A CONSTRUCTED GENERIC AGGREGATE IS REFUSED RATHER THAN COMPOSED, and this is the one place the
	/// behaviour deliberately differs from how a message name resolves.</b> For a message, composing the
	/// declared name with its type arguments is correct: the construction is a distinct message type and
	/// the composed name is a stable identity for it. For an aggregate the name is part of a STORAGE
	/// ADDRESS, so a composed name would change when a type argument is renamed — a refactor — and
	/// changing a stream name orphans every event already written under the old one. The whole reason the
	/// name is declared rather than derived is that it must survive refactors.
	/// </para>
	/// <para>
	/// Silently sharing the open definition's single name across every construction would be worse:
	/// <c>Order&lt;Customer&gt;</c> and <c>Order&lt;Government&gt;</c> would address one category, which is
	/// the exact collision a caller reaching for a generic aggregate is usually trying to avoid. Declaring
	/// a concrete aggregate per category is the answer, and the refusal message says so.
	/// </para>
	/// </remarks>
	public static string? GetDeclaredName(Type aggregateType)
	{
		ArgumentNullException.ThrowIfNull(aggregateType);

		// Cached because AggregateRoot.AggregateType reads this on EVERY load and EVERY save -- the
		// repository asks for it once per operation -- so an uncached GetCustomAttribute would put a
		// reflection lookup on a per-operation path. The attribute cannot change for a loaded type, so one
		// lookup per type for the life of the process is the whole cost. A refusal is not cached: it is a
		// startup-shaped programming error, raised every time it is asked for rather than memoised.
		var cached = DeclaredNames.GetOrAdd(
			aggregateType,
			static type => type.GetCustomAttribute<StreamNameAttribute>(inherit: false)?.Name);

		return cached is not null && aggregateType.IsConstructedGenericType
			? throw new InvalidOperationException(GenericAggregateMessage(aggregateType, cached))
			: cached;
	}

	/// <summary>
	/// Builds the refusal text for a constructed generic aggregate.
	/// </summary>
	/// <param name="aggregateType">The offending type.</param>
	/// <param name="declaredName">The name it declared.</param>
	/// <returns>The message.</returns>
	internal static string GenericAggregateMessage(Type aggregateType, string declaredName) =>
		$"Aggregate type '{aggregateType}' is a constructed generic type and declares "
		+ $"[StreamName(\"{declaredName}\")]. A generic aggregate cannot address a stream: every "
		+ "construction would share that one category, so two constructions would write to the same "
		+ "stream. Composing the name from the type arguments is not offered either, because the composed "
		+ "name would change when an argument type is renamed and every event stored under the old name "
		+ "would be orphaned. Declare a concrete aggregate per category, each with its own [StreamName].";

	/// <summary>
	/// Throws when <paramref name="name"/> cannot address a stream.
	/// </summary>
	/// <param name="name">The candidate name.</param>
	/// <param name="paramName">The name of the caller's parameter or member, for the exception.</param>
	/// <exception cref="ArgumentException">The name cannot address a stream.</exception>
	/// <remarks>
	/// <para>
	/// Public because a type implementing <see cref="IAggregateSnapshotSupport"/> DIRECTLY supplies its own
	/// category and is therefore responsible for these guarantees, as that interface states. Without a
	/// public check the requirement was advice rather than a contract: the obligation was documented and
	/// there was no supported way to discharge it. This is that way, for a consumer validating in its own
	/// constructor and for the framework validating a value it is about to use as a storage address.
	/// </para>
	/// <para>
	/// <paramref name="name"/> is nullable deliberately. The category is declared non-nullable, and a
	/// nullable-reference violation is a WARNING rather than an error, so a null does reach here in
	/// practice. Accepting a non-nullable parameter would make a caller holding a possibly-null value
	/// suppress a warning and bypass the check, which is the opposite of what the check is for. Refusing
	/// null is this method's job.
	/// </para>
	/// <para>
	/// <b>The rule lives here, in this assembly, and must not be moved.</b> Consolidating it into
	/// <c>StreamIdentity</c> is the natural-looking tidy-up and is wrong: that type lives in the
	/// event-sourcing abstractions, which this assembly does not reference and must not, since the
	/// dependency runs the other way. This attribute's own constructor could then no longer call it, and
	/// there would be two definitions of one rule, free to drift. This assembly is the only one both
	/// callers can see.
	/// </para>
	/// <para>
	/// It throws rather than offering a <c>Try</c> shape, and that is a contract statement: a category is a
	/// constant of its type, so an invalid one is a programming error rather than an outcome a caller can
	/// recover from. A <c>Try</c> would advertise a recovery that does not exist. The shape matches the
	/// framework's own <c>ThrowIfSurroundingWhitespace</c> and the runtime's <c>ThrowIfNull</c> family.
	/// </para>
	/// <para>
	/// No regular expression, so this stays trimming- and Native-AOT-clean with no generated code. The
	/// permitted set excludes whitespace and every character a provider is likely to treat as a separator
	/// in a composed document id or a table name, because a stream name reaches storage verbatim.
	/// </para>
	/// </remarks>
	public static void ThrowIfNotAddressable(string? name, string paramName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);

		if (name.Length > MaxLength)
		{
			throw new ArgumentException(
				$"The stream name '{name}' is {name.Length} characters; the maximum is {MaxLength}. The name "
				+ "addresses stored history, so it must fit every provider's key without being shortened.",
				paramName);
		}

		if (!IsBoundaryCharacter(name[0]) || !IsBoundaryCharacter(name[^1]))
		{
			throw new ArgumentException(
				$"The stream name '{name}' must begin and end with an ASCII letter or digit. A leading or "
				+ "trailing separator reads as an empty segment to a provider that composes document ids.",
				paramName);
		}

		foreach (var character in name)
		{
			if (!IsBoundaryCharacter(character) && !IsInteriorCharacter(character))
			{
				throw new ArgumentException(
					$"The stream name '{name}' contains '{character}', which cannot address a stream. "
					+ "Permitted characters are ASCII letters, digits, and '.', '_', ':' or '-' between them.",
					paramName);
			}
		}
	}

	/// <summary>
	/// Returns <paramref name="name"/> when it can address a stream, and throws when it cannot.
	/// </summary>
	/// <param name="name">The candidate name.</param>
	/// <returns>The validated name.</returns>
	/// <exception cref="ArgumentException">The name cannot address a stream.</exception>
	internal static string Validate(string name)
	{
		ThrowIfNotAddressable(name, nameof(name));
		return name;
	}

	private static bool IsBoundaryCharacter(char character) => char.IsAsciiLetterOrDigit(character);

	private static bool IsInteriorCharacter(char character) =>
		character is '.' or '_' or ':' or '-';
}
