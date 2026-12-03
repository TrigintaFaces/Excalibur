// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


namespace Excalibur.Data.ElasticSearch;

/// <summary>
/// Configuration options for the Elasticsearch dead letter handler.
/// </summary>
public sealed class ElasticsearchDeadLetterOptions
{
	/// <summary>
	/// Gets or sets the prefix for dead letter indices.
	/// </summary>
	/// <value>
	/// The prefix for dead letter indices.
	/// </value>
	public string DeadLetterIndexPrefix { get; set; } = "dead-letters";

	/// <summary>
	/// Gets or sets the maximum retry count before giving up.
	/// </summary>
	/// <value>
	/// The maximum retry count before giving up.
	/// </value>
	public int MaxRetryCount { get; set; } = 3;

	/// <summary>
	/// Gets or sets the retention period for dead letter documents.
	/// </summary>
	/// <value>
	/// The retention period for dead letter documents.
	/// </value>
	public TimeSpan RetentionPeriod { get; set; } = TimeSpan.FromDays(30);

	/// <summary>
	/// Gets or sets the JSON metadata for the document types this handler dead-letters, used where
	/// reflection-based serialization is unavailable (a trimmed or Native AOT host).
	/// </summary>
	/// <value>
	/// A resolver that covers every document type passed to the handler, typically a source-generated
	/// <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>; <see langword="null"/> by default.
	/// </value>
	/// <remarks>
	/// The document types are the application's, so the framework cannot generate their metadata. Where
	/// reflection is available it is used and this property is not consulted, so what is stored does not
	/// change. Where it is not, a document whose type this resolver does not cover is refused with a
	/// <see cref="NotSupportedException"/> naming the type; it is never stored empty. Property names are
	/// written in camel case and null values are omitted either way.
	/// </remarks>
	public System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver? PayloadTypeInfoResolver { get; set; }
}
