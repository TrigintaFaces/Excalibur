// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Data.ElasticSearch.Projections;

namespace Excalibur.Data.Tests.ElasticSearch.Projections;

/// <summary>
/// A schema that is already JSON is stored without reflection and unchanged; any other object is refused by
/// name where reflection-based serialization is unavailable.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class SchemaRegistrationJsonShould
{
	private const string Json = """{ "properties": { "name": { "type": "keyword" }, "n": [1, 2.5, null, true] } }""";

	[Fact]
	public void StoreAJsonElementAsTheReflectionSerializerDid()
	{
		using var document = JsonDocument.Parse(Json);

		SchemaEvolutionHandler.SerializeSchema(document.RootElement).ShouldBe(JsonSerializer.Serialize((object)document.RootElement));
		SchemaEvolutionHandler.SerializeSchema(document).ShouldBe(JsonSerializer.Serialize((object)document.RootElement));
	}

	[Fact]
	public void StoreAStringAsTheReflectionSerializerDid() =>
		SchemaEvolutionHandler.SerializeSchema("a \"quoted\" <schema>").ShouldBe(JsonSerializer.Serialize((object)"a \"quoted\" <schema>"));

	[Fact]
	public void StillStoreAnArbitraryObjectWhereReflectionIsAvailable()
	{
		var schema = new { mapping = "placeholder" };

		SchemaEvolutionHandler.SerializeSchema(schema).ShouldBe("{\"mapping\":\"placeholder\"}");
	}

	[Fact]
	public void NameTheTypeAndTheAcceptedShapesInTheRefusal()
	{
		// The refusal itself is raised only on a host without reflection-based serialization, which a unit
		// run is not; the native probe in tests/harnesses/ConsumerTypeJsonAotProbe observes it being thrown.
		var refusal = SchemaEvolutionHandler.SchemaNeedsReflection(new Uri("https://example.test/"));

		refusal.Message.ShouldContain("System.Uri");
		refusal.Message.ShouldContain("JsonElement");
	}
}
