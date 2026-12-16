// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.Testing.Conformance;

/// <summary>
/// Conformance arms for the type-name round-trip identity every <see cref="IEventSerializer"/> owes,
/// derived once per serializer.
/// </summary>
/// <remarks>
/// <para>
/// THE IDENTITY IS WHAT MAKES A STORED EVENT READABLE AGAIN. A store writes an event under the name
/// <see cref="IEventSerializer.GetTypeName"/> produced, and rebuilds it later by handing that name back to
/// <see cref="IEventSerializer.ResolveType"/>. So <c>ResolveType(GetTypeName(t))</c> must be <c>t</c> for
/// every type the serializer can resolve. A serializer that names a type one way and resolves it another
/// returns the wrong type on replay, or refuses the name outright — and the names were written when the
/// events were stored, so the defect surfaces on read, against data that can no longer be rewritten.
/// </para>
/// <para>
/// THE POSTCONDITION, NOT A NAMING SCHEME. These arms assert the property, never a particular token. An
/// implementation is free to use a declared name, a registry short name, an assembly-qualified name, or any
/// other stable string, provided its own <see cref="IEventSerializer.ResolveType"/> inverts its own
/// <see cref="IEventSerializer.GetTypeName"/>. Agreement on the token across serializers is a separate
/// concern; what is pinned here is the per-serializer identity, which is what lets one serializer be
/// substituted for another behind the interface.
/// </para>
/// <para>
/// THE DERIVER SUPPLIES BOTH HALVES, AND THAT IS DELIBERATE. A serializer whose resolution is
/// source-generated, or held in a static map, cannot accept a type map handed to it at test time — which is
/// precisely the shape an ahead-of-time-compiled application needs. So the kit asks for the serializer and
/// the set of types it can resolve as two separate questions, and asserts the identity over the deriver's
/// own types. A kit that instead configured the serializer for the deriver would exclude every
/// reflection-free implementation from its own conformance suite.
/// </para>
/// <para>
/// To bind a serializer: derive, implement <see cref="CreateSerializer"/> and <see cref="ResolvableTypes"/>,
/// and declare an attributed member per arm for your test runner — including
/// <see cref="ConformanceTestKit.ConformanceSuite_ShouldWireEveryArm"/>, which names any arm left unwired.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test method naming convention")]
public abstract class EventSerializerTypeNameRoundTripConformanceTestKit : ConformanceTestKit
{
	/// <summary>
	/// Builds the serializer under test, already able to resolve every type in <see cref="ResolvableTypes"/>.
	/// </summary>
	/// <returns>The serializer every arm in this kit asserts against.</returns>
	/// <remarks>
	/// Whatever registration the serializer's resolution path needs — a type map, an allow-list, a
	/// source-generated context, a process-wide registry — is the deriver's to perform, here or before. A
	/// serializer that cannot resolve a name it has just produced is the violation these arms forbid, so the
	/// kit must not be the thing that arranges the resolution.
	/// </remarks>
	protected abstract IEventSerializer CreateSerializer();

	/// <summary>Gets the event types whose names the serializer under test is able to resolve.</summary>
	/// <value>
	/// At least one type. Two or more is better: a serializer that collapses distinct types onto one name
	/// cannot invert both, so the second type is what detects it.
	/// </value>
	/// <remarks>
	/// An empty list is refused rather than passed over. Every arm here iterates this set, so an empty one
	/// would make the suite assert nothing at all while reporting green — and a suite that certifies nothing
	/// is worse than an absent one, because it reads as coverage.
	/// </remarks>
	protected abstract IReadOnlyList<Type> ResolvableTypes { get; }

	/// <summary>
	/// Requires that the name the serializer produces for a type resolve back to that same type.
	/// </summary>
	/// <remarks>
	/// <para>
	/// SAFETY: the name never resolves to a different type. LIVENESS: a usable name is produced and does
	/// resolve — a serializer that returned nothing, or refused every name, would fail here rather than pass
	/// for having done nothing.
	/// </para>
	/// <para>
	/// RED on mutant: leave every type in place and have <see cref="IEventSerializer.GetTypeName"/> return a
	/// name the serializer's own resolution path does not hold — a different case, a prefix, another type's
	/// name. The serialized payload is unaffected and the stored name no longer identifies what wrote it.
	/// </para>
	/// </remarks>
	public virtual void ResolveType_OfGetTypeName_ReturnsTheSameType()
	{
		RecordArmExecuted(nameof(ResolveType_OfGetTypeName_ReturnsTheSameType));

		var types = ResolvableTypes;
		Require(
			types is { Count: > 0 },
			"the suite declared no resolvable types, so this arm would assert nothing while reporting that the "
			+ "serializer conforms; declare at least one event type whose name the serializer can resolve");

		var serializer = CreateSerializer();
		Require(serializer is not null, "the suite's serializer factory returned null");

		foreach (var type in types!)
		{
			Require(type is not null, "the declared resolvable types contain a null entry");

			var name = serializer!.GetTypeName(type!);
			Require(
				!string.IsNullOrEmpty(name),
				$"the serializer produced no name for '{type!.FullName}'; a store persists an event under this "
				+ "name, so a serializer that cannot name a type it is given cannot store one either");

			var resolved = serializer.ResolveType(name);
			Require(
				resolved == type,
				$"the serializer named '{type.FullName}' as '{name}' and resolved that name back to "
				+ $"'{resolved?.FullName ?? "null"}'; a stored event is rebuilt from the name it was written "
				+ "under, so a name that does not invert loads the wrong type on replay, or none");
		}
	}

	private static void Require(bool condition, string because)
	{
		if (!condition)
		{
			throw new TestFixtureAssertionException(because);
		}
	}
}
