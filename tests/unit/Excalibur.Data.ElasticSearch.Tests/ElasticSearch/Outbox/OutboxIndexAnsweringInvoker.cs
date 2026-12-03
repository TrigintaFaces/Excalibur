// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

using Elastic.Transport;

using Excalibur.Outbox.ElasticSearch;

namespace Excalibur.Data.Tests.ElasticSearch.Outbox;

/// <summary>
/// Answers the store's index check the way an Elasticsearch holding the store's own index does, and hands every
/// other request to the invoker under test. The mapping it reports is the one the store itself creates, so a
/// canned-response test exercises the request it was written for instead of being refused at the index check.
/// The outbox store's mapping is reported unless another store's is supplied.
/// </summary>
internal sealed class OutboxIndexAnsweringInvoker(IRequestInvoker inner, string index = "outbox", ReadOnlyMemory<byte>? mapping = null) : IRequestInvoker
{
	private readonly IRequestInvoker _mapping = new InMemoryRequestInvoker(
		Encoding.UTF8.GetBytes($"{{\"{index}\":{Encoding.UTF8.GetString((mapping ?? OutboxIndex.CreateBody()).Span)}}}"),
		200,
		exception: null,
		contentType: "application/json",
		headers: new Dictionary<string, IEnumerable<string>> { ["x-elastic-product"] = ["Elasticsearch"] });

	public ResponseFactory ResponseFactory => inner.ResponseFactory;

	/// <summary>Whether a request is the store's index check rather than one of its document requests.</summary>
	public static bool IsIndexCheck(string pathAndQuery) => pathAndQuery.EndsWith("/_mapping", StringComparison.Ordinal);

	public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData)
		where TResponse : TransportResponse, new() =>
		(IsIndexCheck(endpoint.PathAndQuery) ? _mapping : inner).Request<TResponse>(endpoint, boundConfiguration, postData);

	public Task<TResponse> RequestAsync<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData, CancellationToken cancellationToken)
		where TResponse : TransportResponse, new() =>
		(IsIndexCheck(endpoint.PathAndQuery) ? _mapping : inner).RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);

	public void Dispose()
	{
		_mapping.Dispose();
		inner.Dispose();
	}
}
