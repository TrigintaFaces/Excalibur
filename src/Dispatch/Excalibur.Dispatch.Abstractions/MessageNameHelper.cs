// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Reflection;

namespace Excalibur.Dispatch;

/// <summary>
/// Reads the stable name a message declares through <see cref="MessageNameAttribute"/>.
/// </summary>
/// <remarks>
/// A message's stored identity is declared, never derived. Nothing here falls back to a name taken
/// from the type, because such a name embeds the namespace, assembly and assembly version -- so moving
/// the type, or shipping a new version, would change an identity the consumer never chose and make
/// everything already written unreadable.
/// </remarks>
public static class MessageNameHelper
{
	private static readonly ConcurrentDictionary<Type, string?> DeclaredNames = new();
	private static readonly ConcurrentDictionary<Type, string[]> DeclaredAliases = new();
	private static readonly ConcurrentDictionary<Type, string> DeduplicationNames = new();

	/// <summary>
	/// Gets the stable name <paramref name="type"/> declares.
	/// </summary>
	/// <param name="type">The message type.</param>
	/// <returns>The declared name.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
	/// <exception cref="InvalidOperationException"><paramref name="type"/> declares no name.</exception>
	public static string GetName(Type type)
	{
		ArgumentNullException.ThrowIfNull(type);

		return GetDeclaredName(type) ?? throw new InvalidOperationException(
			$"Message type '{type}' declares no [MessageName]. A message's stored identity must be "
			+ "declared rather than derived from the type, because a derived name changes when the "
			+ "type's namespace, assembly or assembly version changes and everything already stored "
			+ $"under the old one becomes unreadable. Add [MessageName(\"...\")] to '{type.Name}'. "
			+ "Choose the name once: it is permanent, and renaming the type later is done by keeping "
			+ "the old name with [MessageNameAlias].");
	}

	/// <summary>
	/// Gets the stable name <paramref name="type"/> declares, or <see langword="null"/> if it declares
	/// none.
	/// </summary>
	/// <param name="type">The message type.</param>
	/// <returns>The declared name, or <see langword="null"/>.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
	/// <remarks>
	/// <para>
	/// For a caller that must degrade rather than fail when a message is unnamed. A stored identity is
	/// not such a caller -- use <see cref="GetName(Type)"/> there.
	/// </para>
	/// <para>
	/// A closed generic composes its name from the name its open definition declares, so one declaration
	/// covers every construction and two constructions never claim one name. The composition follows the
	/// rule the data contract serializer has used for generic types since .NET 3.0 -- the declared name,
	/// the word <c>Of</c>, then the declared name of each type argument, falling back to the argument's
	/// type name where it declares none. <c>Drawing&lt;Square, RedBrush&gt;</c> is
	/// <c>DrawingOfSquareRedBrush</c> there and here alike.
	/// </para>
	/// <para>
	/// The hash of argument namespaces that the data contract serializer appends is deliberately not
	/// reproduced: it exists to separate two arguments sharing a name in different namespaces, which
	/// here is refused loudly at registration rather than accepted silently, and it would make every
	/// generic message name unreadable to buy that.
	/// </para>
	/// </remarks>
	public static string? GetDeclaredName(Type type)
	{
		ArgumentNullException.ThrowIfNull(type);

		return DeclaredNames.GetOrAdd(type, static t =>
		{
			// An attribute on the open definition is returned for every construction of it, so without
			// the composition below every construction would answer with one shared name -- and a name
			// two types claim is worse than no name at all: it resolves to neither.
			var declared = t.GetCustomAttribute<MessageNameAttribute>(inherit: false)?.Name;

			return declared is not null && t.IsConstructedGenericType
				? declared + "Of" + string.Concat(
					t.GetGenericArguments().Select(static a => GetDeclaredName(a) ?? a.Name))
				: declared;
		});
	}

	/// <summary>
	/// Gets the name used as the second term of a deduplication key for <paramref name="type"/>: the name
	/// it declares, or a separable fallback when it declares none.
	/// </summary>
	/// <param name="type">The message type.</param>
	/// <returns>A name that is equal for one type and never equal for two.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
	/// <remarks>
	/// <para>
	/// This exists so the derivation has ONE definition. A deduplication key's terms must agree across
	/// every component that composes or reads one — the stage that writes the entry, the drain that
	/// re-presents it, and any reader that looks an entry up — and each of those is a separate place the
	/// rule could drift. Two spellings of this rule means an entry written under one is unreachable under
	/// the other, which reads as "no entry" rather than as an error.
	/// </para>
	/// <para>
	/// Unlike <see cref="GetName(Type)"/> this never throws for an undeclared type, because a message
	/// that declares no name must still be deduplicated: refusing it would trade a weaker guarantee the
	/// consumer can see for a dropped message nobody can see. Such a type's key is stable only while its
	/// namespace, name and assembly are unchanged, which is why declaring a name is a documented
	/// obligation for any message a consumer deduplicates.
	/// </para>
	/// <para>
	/// <b>The fallback is separable by construction, and that is load-bearing rather than tidy.</b> A
	/// declared name may contain dots, so it can be spelled exactly like another type's fully-qualified
	/// name; under a bare <see cref="Type.FullName"/> fallback those two types would render one key and
	/// the second message would be dropped as a duplicate it is not. Appending the assembly after
	/// <c>", "</c> makes that inexpressible, because the accepted shape of a declared name admits neither
	/// a comma nor a space — so the two regimes are disjoint sets rather than merely unlikely to clash.
	/// </para>
	/// </remarks>
	public static string GetDeduplicationName(Type type)
	{
		ArgumentNullException.ThrowIfNull(type);

		// Cached because the fallback allocates: Assembly.GetName() builds a fresh AssemblyName on every
		// call, and this sits on the per-message path.
		return DeduplicationNames.GetOrAdd(type, static t =>
			GetDeclaredName(t) ?? $"{t.FullName ?? t.Name}, {t.Assembly.GetName().Name}");
	}

	/// <summary>
	/// Gets the names <paramref name="type"/> declares it was previously known by.
	/// </summary>
	/// <param name="type">The message type.</param>
	/// <returns>The declared aliases; empty if it declares none.</returns>
	internal static IReadOnlyList<string> GetDeclaredAliases(Type type) =>
		DeclaredAliases.GetOrAdd(type, static t =>
			[.. t.GetCustomAttributes<MessageNameAliasAttribute>(inherit: false)
				.Select(static a => a.Name)]);
}
