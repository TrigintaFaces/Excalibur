// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Data.ElasticSearch;
using Excalibur.Data.ElasticSearch.Projections;

namespace Excalibur.Data.ElasticSearch.Tests.ElasticSearch.Projections;

/// <summary>
/// The schema-evolution documents are written through source-generated JSON metadata, and that writes
/// exactly what the reflection-based serializer wrote before.
/// </summary>
/// <remarks>
/// The two call sites used to serialize by reflection, which a trimmed or ahead-of-time compiled host
/// cannot rely on. Moving them to generated metadata must not change what is stored: migration history
/// and mapping documents already in an index are read back by the same shape. RED input: generation
/// options on the context that rename properties, or a type the context does not cover.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "ElasticSearch")]
public sealed class SchemaEvolutionJsonShapeShould
{
	[Fact]
	public void WriteAMigrationResultExactlyAsTheReflectionSerializerDid()
	{
		var result = new SchemaMigrationResult
		{
			Success = false,
			PlanId = "plan-1",
			StartTime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
			EndTime = new DateTimeOffset(2026, 1, 2, 3, 5, 5, TimeSpan.Zero),
			DocumentsMigrated = 7,
			DocumentsFailed = 1,
			CompletedSteps = [],
			Errors = ["one failed"],
			Warnings = null,
		};

		var generated = JsonSerializer.Serialize(result, ElasticSearchInternalJsonContext.Default.SchemaMigrationResult);

		generated.ShouldBe(JsonSerializer.Serialize(result));
		generated.ShouldContain("\"PlanId\":\"plan-1\"");
	}

	[Fact]
	public void WriteAFieldTypeMapExactlyAsTheReflectionSerializerDid()
	{
		var fieldTypes = new Dictionary<string, string>(StringComparer.Ordinal) { ["Total"] = "double", ["customerName"] = "keyword" };

		var generated = JsonSerializer.Serialize(fieldTypes, ElasticSearchInternalJsonContext.Default.DictionaryStringString);

		generated.ShouldBe(JsonSerializer.Serialize(fieldTypes));
	}
}
