// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization.Metadata;

using Elastic.Clients.Elasticsearch;

namespace Excalibur.Outbox.ElasticSearch;

/// <summary>
/// Fluent builder for configuring Elasticsearch outbox settings.
/// </summary>
public interface IElasticSearchOutboxBuilder
{
	/// <summary>Sets a single-node URI.</summary>
	IElasticSearchOutboxBuilder NodeUri(Uri uri);

	/// <summary>Sets cluster node URIs.</summary>
	IElasticSearchOutboxBuilder NodeUris(IEnumerable<Uri> uris);

	/// <summary>Sets the Elastic Cloud ID.</summary>
	IElasticSearchOutboxBuilder CloudId(string cloudId);

	/// <summary>Sets a pre-configured <see cref="ElasticsearchClient"/> instance.</summary>
	IElasticSearchOutboxBuilder Client(ElasticsearchClient client);

	/// <summary>Sets a factory that resolves an <see cref="ElasticsearchClient"/> from DI.</summary>
	IElasticSearchOutboxBuilder ClientFactory(Func<IServiceProvider, ElasticsearchClient> factory);

	/// <summary>Binds options from an <see cref="Microsoft.Extensions.Configuration.IConfiguration"/> section.</summary>
	IElasticSearchOutboxBuilder BindConfiguration(string sectionPath);

    /// <summary>
    /// Supplies JSON metadata for the application types placed in message headers, for a trimmed or Native AOT host.
    /// </summary>
    /// <param name="resolver">Generated metadata covering every application type used as a header value.</param>
    /// <returns>The builder for chaining.</returns>
    /// <remarks>
    /// Sets <see cref="ElasticsearchOutboxOptions.HeaderTypeInfoResolver"/>. The store serializes its own
    /// document, so the metadata applies whichever way the <see cref="ElasticsearchClient"/> was obtained,
    /// including one supplied through <see cref="Client"/> or <see cref="ClientFactory"/>; no client's source
    /// serializer is replaced or used. Where reflection-based serialization is available the metadata is not
    /// consulted. Where it is not, a header value of a type the metadata does not cover is refused with a
    /// <see cref="NotSupportedException"/> naming the type, and nothing is stored.
    /// </remarks>
    IElasticSearchOutboxBuilder SourceSerializer(IJsonTypeInfoResolver resolver);

	/// <summary>Sets the index name for outbox entries.</summary>
	IElasticSearchOutboxBuilder IndexName(string name);
}
