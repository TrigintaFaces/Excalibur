// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Source-generated JSON serializer context for <see cref="SecurityAuditEvent"/>.
/// Enables AOT-safe serialization for integrity hashing and archival.
/// </summary>
/// <remarks>
/// <see cref="System.Text.Json.JsonElement"/> is listed because that is what the values of an event's details are
/// once the event has been read back from the index, which is the form archival writes.
/// </remarks>
[JsonSourceGenerationOptions(
	PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
	WriteIndented = false)]
[JsonSerializable(typeof(SecurityAuditEvent))]
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
internal sealed partial class SecurityAuditEventSerializerContext : JsonSerializerContext;
