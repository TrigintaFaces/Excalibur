// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;

using Excalibur.Data.ElasticSearch.Internal;

namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Reads stored security audit events as JSON this package deserializes with generated metadata.
/// </summary>
/// <remarks>
/// The events are not read through the client's source serializer. On a trimmed or ahead-of-time compiled host
/// that serializer cannot build the event's details dictionary, so every search, integrity validation and
/// archival failed there.
/// </remarks>
internal static class SecurityAuditDocuments
{
	internal const string IndexPattern = "security-audit-*";

	internal static JsonTypeInfo<SecurityAuditEvent> TypeInfo => FrameworkDocumentJson.For<SecurityAuditEvent>();

	internal static Task<DocumentSearchResult<SecurityAuditEvent>> SearchAsync(
		ElasticsearchClient client,
		Action<Utf8JsonWriter> writeBody,
		string? scroll,
		CancellationToken cancellationToken) =>
		FrameworkDocumentTransport.SearchAsync(client, IndexPattern, writeBody, TypeInfo, scroll, cancellationToken);
}
