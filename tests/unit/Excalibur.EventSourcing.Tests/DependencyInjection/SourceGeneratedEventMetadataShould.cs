// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.EventSourcing.DependencyInjection;

namespace Excalibur.EventSourcing.Tests.DependencyInjection;

/// <summary>
/// One source-generated <see cref="JsonSerializerContext"/> handed to <c>AddAotEventSerializer</c> is the
/// whole statement of an application's event metadata: the event types it declares are registered for
/// name resolution, and the host's event encoder serializes through it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Feature", "AOT")]
public sealed class SourceGeneratedEventMetadataShould
{
	[Fact]
	public void GiveTheEncoderTheContextAsItsTypeInfoResolver()
	{
		using var provider = Build(withContext: true);
		var encoder = provider.GetRequiredService<EventDataEncoder>();

		// The context declares SgOrderPlaced and not SgUndeclared, so only a resolver-backed encoder refuses.
		_ = encoder.Encode(new SgOrderPlaced { EventId = "e-1" }, "agg", "Agg");
		_ = Should.Throw<EventTypeNotDeclaredException>(() => encoder.Encode(new SgUndeclared(), "agg", "Agg"));
	}

	[Fact]
	public void RegisterTheDomainEventsTheContextDeclares()
	{
		using var provider = Build(withContext: true);

		var registry = provider.GetRequiredService<IEventTypeRegistry>();
		registry.ResolveType("Test.SourceGenerated.OrderPlaced").ShouldBe(typeof(SgOrderPlaced));
		registry.ResolveType(typeof(string).FullName!).ShouldBeNull();
	}

	[Fact]
	public void LeaveTheEncoderWithoutAResolverWhenNoContextIsRegistered()
	{
		using var provider = Build(withContext: false);

		// With no resolver the encoder serializes by reflection and declares nothing, so it refuses nothing.
		_ = provider.GetRequiredService<EventDataEncoder>().Encode(new SgUndeclared(), "agg", "Agg");
	}

	private static ServiceProvider Build(bool withContext)
	{
		var services = new ServiceCollection();
		if (withContext)
		{
			_ = services.AddAotEventSerializer(SourceGeneratedEventsContext.Default);
		}

		_ = services.AddExcalibur(x => x.AddEventSourcing(es => es.UseInMemory()));
		return services.BuildServiceProvider();
	}
}

[MessageName("Test.SourceGenerated.Undeclared")]
internal sealed class SgUndeclared : IDomainEvent
{
	public string EventId { get; set; } = Guid.NewGuid().ToString();

	public DateTimeOffset OccurredAt { get; set; }

	public IDictionary<string, object>? Metadata { get; set; }
}

[MessageName("Test.SourceGenerated.OrderPlaced")]
internal sealed class SgOrderPlaced : IDomainEvent
{
	public string OrderId { get; set; } = string.Empty;

	public string EventId { get; set; } = string.Empty;

	public DateTimeOffset OccurredAt { get; set; }

	public IDictionary<string, object>? Metadata { get; set; }
}

[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	UseStringEnumConverter = true,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SgOrderPlaced))]
[JsonSerializable(typeof(string))]
internal sealed partial class SourceGeneratedEventsContext : JsonSerializerContext;

