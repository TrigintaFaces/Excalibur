// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Registry;
using Excalibur.Dispatch.Serialization;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.Dispatch.Tests.EventSourcing;

/// <summary>
/// The representative event types every deriver below binds the round-trip identity over. Two distinct
/// <see cref="IDomainEvent"/> types rather than one: a serializer that collapses two types onto a single
/// name cannot invert both, and the second type is what detects it.
/// </summary>
internal static class EventSerializerConformanceTypes
{
	public static IReadOnlyList<Type> RoundTrip { get; } =
	[
		typeof(ConformanceOrderPlaced),
		typeof(ConformancePaymentReceived),
	];
}

/// <summary>
/// Binds the shipped <see cref="AotJsonEventSerializer"/> to the published type-name round-trip conformance
/// kit: GetTypeName writes the registry name, ResolveType looks it up.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Abstractions")]
public sealed class AotJsonEventSerializerTypeNameRoundTripShould : EventSerializerTypeNameRoundTripConformanceTestKit
{
	/// <inheritdoc/>
	protected override IReadOnlyList<Type> ResolvableTypes => EventSerializerConformanceTypes.RoundTrip;

	/// <inheritdoc/>
	protected override IEventSerializer CreateSerializer()
	{
		var registry = new ConformanceTypeRegistry();
		foreach (var type in ResolvableTypes)
		{
			// Register under the canonical persisted name so GetTypeName and ResolveType agree. That name
			// is the type's DECLARED name, not its CLR full name -- the whole point of declared identity
			// is that the persisted name owes nothing to where the class lives.
			registry.Register(MessageNameHelper.GetName(type), type);
		}

		return new AotJsonEventSerializer(registry, ConformanceJsonContext.Default);
	}

	/// <summary>The stored name inverts to the type that produced it.</summary>
	[Fact]
	public void ResolveType_OfGetTypeName_ReturnsTheSameType_Test() => ResolveType_OfGetTypeName_ReturnsTheSameType();

	/// <summary>Fails if this suite leaves a kit arm unwired, so an arm added later cannot silently never run.</summary>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();
}

/// <summary>
/// Binds the shipped <see cref="JsonEventSerializer"/> to the same kit. Its resolution path is a
/// per-instance allow-list consulted ahead of the opt-in assembly scan, so the scan stays off here and the
/// registry alone has to carry the identity.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Abstractions")]
public sealed class JsonEventSerializerTypeNameRoundTripShould : EventSerializerTypeNameRoundTripConformanceTestKit
{
	/// <inheritdoc/>
	protected override IReadOnlyList<Type> ResolvableTypes => EventSerializerConformanceTypes.RoundTrip;

	/// <inheritdoc/>
	protected override IEventSerializer CreateSerializer()
	{
		var registry = new ConformanceTypeRegistry();
		foreach (var type in ResolvableTypes)
		{
			registry.Register(MessageNameHelper.GetName(type), type);
		}

		// allowAssemblyScan stays false: the scan matches CLR type names, so a declared name that resolved
		// only through it would prove nothing about the registry path a secure deployment actually uses.
		return new JsonEventSerializer(registry, options: null, allowAssemblyScan: false);
	}

	/// <summary>The stored name inverts to the type that produced it.</summary>
	[Fact]
	public void ResolveType_OfGetTypeName_ReturnsTheSameType_Test() => ResolveType_OfGetTypeName_ReturnsTheSameType();

	/// <summary>Fails if this suite leaves a kit arm unwired, so an arm added later cannot silently never run.</summary>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();
}

/// <summary>
/// Binds the shipped <see cref="SpanEventSerializer"/> to the same kit. Unlike its two siblings this one
/// resolves through a process-wide message-type registry rather than an instance the caller hands it, so
/// the registration here is a process-global act and the identity has to hold across it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Abstractions")]
public sealed class SpanEventSerializerTypeNameRoundTripShould : EventSerializerTypeNameRoundTripConformanceTestKit
{
	/// <inheritdoc/>
	protected override IReadOnlyList<Type> ResolvableTypes => EventSerializerConformanceTypes.RoundTrip;

	/// <inheritdoc/>
	protected override IEventSerializer CreateSerializer()
	{
		// Registering the types is necessary and NOT sufficient. This serializer reads the process-wide
		// resolver list, and the only public API that populates that list is the dispatcher registration
		// below -- so a serializer built by hand in a process that never called it resolves nothing at all,
		// however completely the types are registered. Measured: without this registration the arm fails on
		// the first name. The ServiceCollection is discarded; it is called for that process-wide effect.
		_ = new ServiceCollection().AddDispatch();

		// Additive, and keyed on names unique to this suite, so it disturbs no type already claimed here.
		foreach (var type in ResolvableTypes)
		{
			MessageTypeRegistry.RegisterType(type);
		}

		return new SpanEventSerializer(new SystemTextJsonSerializer());
	}

	/// <summary>The stored name inverts to the type that produced it.</summary>
	[Fact]
	public void ResolveType_OfGetTypeName_ReturnsTheSameType_Test() => ResolveType_OfGetTypeName_ReturnsTheSameType();

	/// <summary>Fails if this suite leaves a kit arm unwired, so an arm added later cannot silently never run.</summary>
	[Fact]
	public Task ConformanceSuite_ShouldWireEveryArm_Test() => ConformanceSuite_ShouldWireEveryArm();
}

/// <summary>
/// Proves the L9 round-trip-identity postcondition is NON-VACUOUS: it RED-fails against a direct-interface
/// implementor whose GetTypeName / ResolveType disagree, and GREEN-passes against a correct one. Both
/// fixtures implement <see cref="IEventSerializer"/> from scratch (no first-party base), so the lock binds
/// the interface contract, not an inherited convenience.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Abstractions")]
public sealed class EventSerializerTypeNameRoundTripNonVacuityShould
{
	[Fact]
	public void RoundTripIdentity_IsViolated_ByACasingCorruptingSerializer()
	{
		// Arrange — a serializer whose GetTypeName upper-cases the name but whose ResolveType only knows the
		// exact-cased registered name (the AOT-casing divergence L9 targets). This is the shape of a real
		// implementor that names types one way and resolves them another.
		var corrupting = new CasingCorruptingEventSerializer();
		var type = typeof(ConformanceOrderPlaced);

		var name = corrupting.GetTypeName(type);

		// The postcondition (ResolveType(GetTypeName(t)) == t) MUST fail here — the corrupted name cannot be
		// inverted. Proven RED: resolution throws because the upper-cased name is not in the allow-list.
		_ = Should.Throw<UnknownEventTypeException>(() => corrupting.ResolveType(name));
	}

	[Fact]
	public void RoundTripIdentity_Holds_ForACorrectDirectSerializer()
	{
		// Arrange — a minimal correct implementor: GetTypeName and ResolveType use the SAME canonical token.
		var correct = new IdentityEventSerializer();
		var type = typeof(ConformancePaymentReceived);

		// Act
		var resolved = correct.ResolveType(correct.GetTypeName(type));

		// Assert — GREEN: the correct implementor round-trips.
		resolved.ShouldBe(type);
	}
}

/// <summary>Minimal in-memory <see cref="IEventTypeRegistry"/> for the conformance derivers.</summary>
internal sealed class ConformanceTypeRegistry : IEventTypeRegistry
{
	private readonly Dictionary<string, Type> _nameToType = new(StringComparer.Ordinal);
	private readonly Dictionary<Type, string> _typeToName = [];

	public void Register(string name, Type type)
	{
		_nameToType[name] = type;
		_typeToName[type] = name;
	}

	public Type? ResolveType(string eventTypeName) => _nameToType.GetValueOrDefault(eventTypeName);

	public string? GetTypeName(Type eventType) => _typeToName.GetValueOrDefault(eventType);
}

/// <summary>AOT source-gen context for the conformance event types (construction requirement only).</summary>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConformanceOrderPlaced))]
[JsonSerializable(typeof(ConformancePaymentReceived))]
internal sealed partial class ConformanceJsonContext : JsonSerializerContext;

/// <summary>
/// Direct-<see cref="IEventSerializer"/> VIOLATING fixture: GetTypeName upper-cases the canonical name while
/// ResolveType only recognises the exact-cased allow-list entry, so <c>ResolveType(GetTypeName(t))</c> cannot
/// invert. Implements the interface from scratch (no first-party base).
/// </summary>
internal sealed class CasingCorruptingEventSerializer : IEventSerializer
{
	private static readonly IReadOnlyDictionary<string, Type> AllowList = new Dictionary<string, Type>(StringComparer.Ordinal)
	{
		[MessageNameHelper.GetName(typeof(ConformanceOrderPlaced))] =
			typeof(ConformanceOrderPlaced),
	};

	public byte[] SerializeEvent(IDomainEvent domainEvent) => throw new NotSupportedException();

	public IDomainEvent DeserializeEvent(byte[] data, Type eventType) => throw new NotSupportedException();

	// Corruption: produces an UPPER-CASED name that the allow-list (exact-cased) can never match.
	public string GetTypeName(Type type) =>
		MessageNameHelper.GetName(type).ToUpperInvariant();

	public Type ResolveType(string typeName) =>
		AllowList.TryGetValue(typeName, out var type)
			? type
			: throw new UnknownEventTypeException($"Cannot resolve event type '{typeName}'.");
}

/// <summary>
/// Direct-<see cref="IEventSerializer"/> CORRECT fixture: GetTypeName and ResolveType use the SAME canonical
/// token, so the round-trip identity holds. Implements the interface from scratch (no first-party base).
/// </summary>
internal sealed class IdentityEventSerializer : IEventSerializer
{
	private static readonly IReadOnlyDictionary<string, Type> AllowList = new Dictionary<string, Type>(StringComparer.Ordinal)
	{
		[MessageNameHelper.GetName(typeof(ConformancePaymentReceived))] =
			typeof(ConformancePaymentReceived),
	};

	public byte[] SerializeEvent(IDomainEvent domainEvent) => throw new NotSupportedException();

	public IDomainEvent DeserializeEvent(byte[] data, Type eventType) => throw new NotSupportedException();

	public string GetTypeName(Type type) => MessageNameHelper.GetName(type);

	public Type ResolveType(string typeName) =>
		AllowList.TryGetValue(typeName, out var type)
			? type
			: throw new UnknownEventTypeException($"Cannot resolve event type '{typeName}'.");
}

/// <summary>Representative domain event for the type-name round-trip conformance suite.</summary>
[MessageName("Test.Conformance.OrderPlaced")]
internal sealed class ConformanceOrderPlaced : IDomainEvent
{
	public string OrderId { get; set; } = string.Empty;

	public string EventId { get; set; } = Guid.NewGuid().ToString();

	public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;


	public IDictionary<string, object>? Metadata { get; set; }
}

/// <summary>Second representative domain event for the type-name round-trip conformance suite.</summary>
[MessageName("Test.Conformance.PaymentReceived")]
internal sealed class ConformancePaymentReceived : IDomainEvent
{
	public decimal Amount { get; set; }

	public string EventId { get; set; } = Guid.NewGuid().ToString();

	public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;


	public IDictionary<string, object>? Metadata { get; set; }
}
