// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch.Serialization;

using Shouldly;

namespace Excalibur.Dispatch.Tests.Serialization;

/// <summary>
/// Pins the one consumer obligation that comes with adopting a source-generated payload serializer: an
/// enum must declare <c>JsonStringEnumConverter&lt;TEnum&gt;</c> itself, or values already stored as
/// strings become unreadable.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is asserted rather than fixed.</b> The reflection path gets its string representation from
/// the non-generic <c>JsonStringEnumConverter</c>, which the ahead-of-time compiler rejects by name
/// (<c>IL3050</c>, "use the generic JsonStringEnumConverter&lt;TEnum&gt; instead"). So a generated path
/// cannot carry that converter, and the representation has to come from the type's own declaration. The
/// generic converter is per-enum by construction, so there is no single registration that covers a
/// consumer's enums — the obligation is irreducible and belongs in documentation, not in a remedy.
/// </para>
/// <para>
/// <b>This arm asserts a DIVERGENCE, which is unusual and deliberate.</b> It pins the gap in both
/// directions with one comparison: if the two paths ever agree, either the generated path has regained the
/// dynamic converter — which breaks the ahead-of-time publish it exists for — or the reflection path has
/// lost it, which changes the format of data already stored. Neither regression has any other detector.
/// </para>
/// <para>
/// Measured on a JIT host and under a real Native AOT publish; both agree.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Dispatch")]
[Trait("Pattern", "Serialization")]
public sealed class GeneratedPayloadEnumRepresentationShould
{
	/// <summary>
	/// An enum that declares the generic converter stores the same string the reflection path stores, so
	/// adopting a generated serializer changes nothing for it.
	/// </summary>
	[Fact]
	public void StoreADeclaredEnumAsTheSameStringTheReflectionPathStores()
	{
		var generated = SystemTextJsonSerializer.Create(PayloadEnumContext.Default);

		var payload = new DeclaredEnumPayload { Kind = DeclaredKind.Second };
		var json = System.Text.Encoding.UTF8.GetString(
			generated.SerializeObject(payload, payload.GetType()));

		json.ShouldContain("Second", Case.Sensitive,
			"a declared generic string-enum converter must survive the generated path, or adopting it "
			+ "silently rewrites the stored representation.");
	}

	/// <summary>
	/// THE OBLIGATION: an enum that declares nothing stores a NUMBER on the generated path, and a value
	/// already stored as a string can no longer be read back.
	/// </summary>
	/// <remarks>
	/// The second assertion is the consequential half. A consumer reading this arm should understand that
	/// the cost of skipping the declaration is not cosmetic — it is that existing rows stop loading.
	/// </remarks>
	[Fact]
	public void StoreAnUndeclaredEnumAsANumber_AndFailToReadAStringAlreadyStored()
	{
		var generated = SystemTextJsonSerializer.Create(PayloadEnumContext.Default);

		var payload = new UndeclaredEnumPayload { Kind = UndeclaredKind.Second };
		var json = System.Text.Encoding.UTF8.GetString(
			generated.SerializeObject(payload, payload.GetType()));

		json.ShouldNotContain("Second", Case.Sensitive,
			"without its own converter an enum is stored numerically on a generated path; if this ever "
			+ "stores a string, the dynamic converter has returned and the ahead-of-time publish is broken.");

		// The control that makes the failure below about the REPRESENTATION rather than about coverage or
		// the resolver: the same type reads its OWN output without complaint. Round-tripped rather than
		// hand-written, because the property name comes from the generated context's own naming policy and
		// a hand-written body binds nothing if that policy differs -- which is how this arm first failed.
		var numeric = generated.Deserialize<UndeclaredEnumPayload>(
			System.Text.Encoding.UTF8.GetBytes(json));
		numeric.Kind.ShouldBe(UndeclaredKind.Second);

		// THE CONSEQUENCE. A row the reflection path wrote carries the enum as a STRING. Built from this
		// serializer's own output so only the value form differs, nothing else.
		var storedAsString = json.Replace(":1}", """:"Second"}""", StringComparison.Ordinal);
		storedAsString.ShouldNotBe(json, "the arm must actually have produced the string form to read back");

		_ = Should.Throw<Exception>(() => generated.Deserialize<UndeclaredEnumPayload>(
			System.Text.Encoding.UTF8.GetBytes(storedAsString)));
	}
}

[JsonConverter(typeof(JsonStringEnumConverter<DeclaredKind>))]
internal enum DeclaredKind
{
	First = 0,
	Second = 1,
}

internal enum UndeclaredKind
{
	First = 0,
	Second = 1,
}

internal sealed class DeclaredEnumPayload
{
	public DeclaredKind Kind { get; set; }
}

internal sealed class UndeclaredEnumPayload
{
	public UndeclaredKind Kind { get; set; }
}

[JsonSerializable(typeof(DeclaredEnumPayload))]
[JsonSerializable(typeof(UndeclaredEnumPayload))]
internal sealed partial class PayloadEnumContext : JsonSerializerContext;
