// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

namespace Excalibur.Data.ElasticSearch.Internal;

/// <summary>
/// Source-generated JSON metadata for the documents the projection-management adapters store: schema history,
/// migration history, and the three consistency-tracking documents.
/// </summary>
/// <remarks>
/// Camel-case names with null values omitted is the shape these documents have always had in the index, and the
/// adapters' queries and index mappings name the fields that way. Changing either option makes existing indices
/// unreadable.
/// </remarks>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SchemaHistoryStoreAdapter.SchemaVersionDocument))]
[JsonSerializable(typeof(MigrationHistoryStoreAdapter.MigrationHistoryDocument))]
[JsonSerializable(typeof(WriteEventDocument))]
[JsonSerializable(typeof(ReadEventDocument))]
[JsonSerializable(typeof(ProjectionCheckpointDocument))]
internal sealed partial class ProjectionManagementJsonContext : JsonSerializerContext;
