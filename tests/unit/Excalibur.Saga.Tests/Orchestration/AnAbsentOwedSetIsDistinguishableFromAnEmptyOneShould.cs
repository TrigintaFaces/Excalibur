// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch.Serialization;

namespace Excalibur.Saga.Tests.Orchestration;

/// <summary>
/// A nullable collection that was never written must come back as <see langword="null"/>, not as an empty
/// collection, through the serializer every durable saga store persists through.
/// </summary>
/// <remarks>
/// <para>
/// The completion guard needs to tell three states apart: no compensation pass has begun, a pass ran and
/// discharged everything, and a pass ran and left work owed. The second and third are a collection's
/// count. The first is the one a row written by an earlier version cannot answer, and reading it as the
/// second is the dangerous direction: it reports "a pass ran and discharged everything" about a row where
/// a pass ran and failed, which is precisely the state completion must be refused in.
/// </para>
/// <para>
/// So the distinction has to survive persistence rather than merely exist in memory. These arms establish
/// that it does, on the real serializer rather than a hand-configured imitation of it: a null collection
/// is OMITTED from the payload, and an absent property deserializes back to null while an explicitly
/// empty one deserializes to an empty-but-present collection.
/// </para>
/// <para>
/// SCOPE, stated because it bounds what these arms prove. The subject is the serializer's treatment of a
/// nullable collection whose accessors follow the copy-on-init shape the saga state uses for its other
/// collections. It is deliberately a local type: these arms are the PREMISE a three-state owed set would
/// rest on, so they must be able to fail independently of whether that property exists yet. They say
/// nothing about any guard's predicate.
/// </para>
/// </remarks>
public sealed class AnAbsentOwedSetIsDistinguishableFromAnEmptyOneShould
{
	// The copy-on-init accessor shape the saga state's own collections use, made nullable. A null value
	// has to be preserved rather than coerced to an empty list, which is what makes the third state
	// expressible at all.
	private sealed class OwedSetCarrier
	{
		private List<string>? _owed;

		public int Version { get; set; }

		public IList<string>? Owed
		{
			get => _owed;
			init => _owed = value is null ? null : [.. value];
		}
	}

	[Fact]
	public void OmitTheCollectionFromThePayloadWhenNothingHasBeenWritten()
	{
		var serializer = new DispatchJsonSerializer();

		var json = serializer.Serialize(new OwedSetCarrier { Version = 7, Owed = null });

		// CONTROL, asserted first: a plain settable property must be in the payload. If it is not, the
		// writer is not producing what we think and the absence asserted below means nothing.
		using var document = JsonDocument.Parse(json);
		document.RootElement.TryGetProperty("version", out _).ShouldBeTrue(
			"the serializer did not write a plain property, so this arm is measuring the wrong thing");

		document.RootElement.TryGetProperty("owed", out _).ShouldBeFalse(
			"a null collection must be omitted rather than written as null or as [], because an omitted "
			+ "property is what a row persisted by an earlier version looks like");
	}

	[Fact]
	public void ReadAnAbsentCollectionBackAsNullRatherThanEmpty()
	{
		// SAFETY. Reading absent as empty is what lets a row whose compensation pass failed look like a
		// row whose pass discharged everything.
		var serializer = new DispatchJsonSerializer();

		// Round-tripped rather than hand-written, so the input is what our own writer actually produces
		// for a state that has never recorded an owed set.
		var json = serializer.Serialize(new OwedSetCarrier { Version = 7, Owed = null });
		var restored = serializer.Deserialize<OwedSetCarrier>(json);

		restored.ShouldNotBeNull();
		restored!.Version.ShouldBe(7, "the round trip itself is broken; this arm proves nothing");

		restored.Owed.ShouldBeNull(
			"an absent collection must stay distinguishable from an empty one after a reload: null means "
			+ "nobody has written it, and empty means something wrote it and it holds nothing");
	}

	[Fact]
	public void ReadAnExplicitlyEmptyCollectionBackAsPresentAndEmpty()
	{
		// LIVENESS. If every reload produced null, the state could never say "a pass ran and discharged
		// everything" and a saga that owes nothing would be refused completion forever. The permitted
		// case is asserted too, because an always-null reader satisfies the arm above while deadlocking
		// every saga that ever compensated.
		var serializer = new DispatchJsonSerializer();

		var json = serializer.Serialize(new OwedSetCarrier { Version = 7, Owed = [] });
		var restored = serializer.Deserialize<OwedSetCarrier>(json);

		restored.ShouldNotBeNull();
		restored!.Owed.ShouldNotBeNull(
			"an empty collection that was written must come back present, otherwise a discharged pass is "
			+ "indistinguishable from one that never ran");
		restored.Owed!.ShouldBeEmpty();
	}

	[Fact]
	public void KeepTheEntriesOfACollectionThatHoldsWork()
	{
		// The third state, round-tripped in order: the entries are what a later pass must run.
		var serializer = new DispatchJsonSerializer();

		var json = serializer.Serialize(new OwedSetCarrier { Version = 7, Owed = ["Leg1", "Leg2"] });
		var restored = serializer.Deserialize<OwedSetCarrier>(json);

		restored!.Owed.ShouldBe(["Leg1", "Leg2"],
			"order is load-bearing: a later step's work frequently depends on an earlier step's, so the "
			+ "owed entries have to come back in the order the undo must run");
	}
}
