// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;

using Excalibur.Dispatch;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Storage.Durable;

using Microsoft.Azure.Cosmos;

namespace Excalibur.Saga.CosmosDb;

/// <summary>
/// Durable <see cref="ISagaTimeoutStore"/> for Azure Cosmos DB: one item per saga scope, each in its own
/// logical partition, every write conditional on the item's ETag, leases judged by the service's
/// <c>GetCurrentTimestamp()</c>.
/// </summary>
/// <remarks>
/// <para>
/// Cosmos DB has no server clock inside a conditional write, so the store reads it with a query instead:
/// every read returns <c>GetCurrentTimestamp()</c>, claim discovery compares lease expiries with it on the
/// service, and a lease is stamped as that reading plus the lease. Because the stamp is taken before the
/// conditional replace lands, a lease is at most one round trip SHORTER than configured, never longer, and
/// no host's own clock takes part. The remaining skew is between Cosmos DB's own nodes.
/// </para>
/// <para>
/// Items are written and read as raw JSON streams, so the store is independent of the serializer the
/// consumer configured on the shared <see cref="CosmosClient"/> and reflects over nothing.
/// </para>
/// </remarks>
internal sealed class CosmosDbSagaTimeoutStore : DurableSagaTimeoutStore
{
	private readonly CosmosClient _client;
	private readonly CosmosDbSagaOptions _options;
	private Container? _container;

	public CosmosDbSagaTimeoutStore(CosmosClient client, CosmosDbSagaOptions options, ITenantContext tenantContext)
		: base(tenantContext, Target(options), TimeSpan.FromSeconds(options?.TimeoutLeaseSeconds ?? 0))
	{
		_client = client ?? throw new ArgumentNullException(nameof(client));
		_options = options!;
	}

	private static string Target(CosmosDbSagaOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentException.ThrowIfNullOrWhiteSpace(options.TimeoutContainerName);
		ArgumentOutOfRangeException.ThrowIfLessThan(options.TimeoutLeaseSeconds, 1);
		return "cosmosdb:" + options.DatabaseName + "." + options.TimeoutContainerName;
	}

	/// <inheritdoc />
	protected override async Task<ScopeRead> ReadScopeAsync(string tenantId, string sagaKey, CancellationToken cancellationToken)
	{
		var container = await ContainerAsync(cancellationToken).ConfigureAwait(false);
		var id = Id(tenantId, sagaKey);
		var rows = await QueryAsync(container,
			new QueryDefinition("SELECT c.doc, c._etag, GetCurrentTimestamp() AS now FROM c WHERE c.id = @id").WithParameter("@id", id),
			new QueryRequestOptions { PartitionKey = new PartitionKey(id) }, cancellationToken).ConfigureAwait(false);
		if (rows.Count == 0)
		{
			var clock = await QueryAsync(container, new QueryDefinition("SELECT GetCurrentTimestamp() AS now"),
				new QueryRequestOptions { PartitionKey = new PartitionKey(id) }, cancellationToken).ConfigureAwait(false);
			return new ScopeRead(null, null, Instant(clock[0].GetProperty("now")));
		}

		var row = rows[0];
		return new ScopeRead(SagaTimeoutScopeJsonContext.Deserialize(row.GetProperty("doc").GetString()!),
			row.GetProperty("_etag").GetString(), Instant(row.GetProperty("now")));
	}

	/// <inheritdoc />
	protected override async Task<bool> TryWriteScopeAsync(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index,
		object? expectedVersion, CancellationToken cancellationToken)
	{
		var container = await ContainerAsync(cancellationToken).ConfigureAwait(false);
		var id = Id(document.TenantId, document.SagaKey);
		using var body = Item(id, document, index);
		if (expectedVersion is string etag)
		{
			using var replaced = await container.ReplaceItemStreamAsync(body, id, new PartitionKey(id),
				new ItemRequestOptions { IfMatchEtag = etag }, cancellationToken).ConfigureAwait(false);
			if (replaced.StatusCode == HttpStatusCode.PreconditionFailed) { return false; }
			_ = replaced.EnsureSuccessStatusCode();
			return true;
		}

		using var created = await container.CreateItemStreamAsync(body, new PartitionKey(id), cancellationToken: cancellationToken)
			.ConfigureAwait(false);
		if (created.StatusCode == HttpStatusCode.Conflict) { return false; }
		_ = created.EnsureSuccessStatusCode();
		return true;
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<(string TenantId, string SagaKey)>> FindClaimableAsync(DateTimeOffset asOf, int limit,
		CancellationToken cancellationToken)
	{
		var container = await ContainerAsync(cancellationToken).ConfigureAwait(false);

		// The lease branch is judged by the service clock. An absent property compares as undefined and never
		// matches, so a scope with nothing claimable is not returned.
		var rows = await QueryAsync(container, new QueryDefinition(
				"SELECT TOP @limit c.tenantId, c.sagaKey FROM c WHERE c.claimableDue <= @asOf OR c.leaseExpiry <= GetCurrentTimestamp()")
			.WithParameter("@limit", limit).WithParameter("@asOf", asOf.ToUnixTimeMilliseconds()), null, cancellationToken).ConfigureAwait(false);
		return rows.Select(row => (row.GetProperty("tenantId").GetString()!, row.GetProperty("sagaKey").GetString()!)).ToArray();
	}

	/// <inheritdoc />
	protected override Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindDueAsync(DateTimeOffset asOf, CancellationToken cancellationToken) =>
		ReadDocumentsAsync(new QueryDefinition("SELECT c.doc FROM c WHERE c.minDue <= @asOf")
			.WithParameter("@asOf", asOf.ToUnixTimeMilliseconds()), cancellationToken);

	/// <inheritdoc />
	protected override Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindHeldAsync(string tenantId, string? sagaKey,
		CancellationToken cancellationToken) =>
		ReadDocumentsAsync(sagaKey is null
				? new QueryDefinition("SELECT c.doc FROM c WHERE c.tenantId = @tenant AND c.heldCount > 0").WithParameter("@tenant", tenantId)
				: new QueryDefinition("SELECT c.doc FROM c WHERE c.tenantId = @tenant AND c.sagaKey = @saga AND c.heldCount > 0")
					.WithParameter("@tenant", tenantId).WithParameter("@saga", sagaKey),
			cancellationToken);

	/// <inheritdoc />
	protected override async ValueTask ValidateStorageAsync(CancellationToken cancellationToken)
	{
		var container = await ContainerAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			_ = await container.ReadContainerAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
		}
		catch (CosmosException error) when (error.StatusCode == HttpStatusCode.NotFound)
		{
			throw new InvalidOperationException(
				$"The saga timeout container '{_options.TimeoutContainerName}' does not exist in database '{_options.DatabaseName}'. " +
				"Create it with partition key path '/id', or set CreateContainerIfNotExists.", error);
		}
	}

	private async Task<IReadOnlyList<SagaTimeoutScopeDocument>> ReadDocumentsAsync(QueryDefinition query, CancellationToken cancellationToken)
	{
		var container = await ContainerAsync(cancellationToken).ConfigureAwait(false);
		var rows = await QueryAsync(container, query, null, cancellationToken).ConfigureAwait(false);
		return rows.Select(row => SagaTimeoutScopeJsonContext.Deserialize(row.GetProperty("doc").GetString()!)).ToArray();
	}

	private static async Task<List<JsonElement>> QueryAsync(Container container, QueryDefinition query, QueryRequestOptions? options,
		CancellationToken cancellationToken)
	{
		var rows = new List<JsonElement>();
		using var iterator = container.GetItemQueryStreamIterator(query, requestOptions: options);
		while (iterator.HasMoreResults)
		{
			using var page = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
			_ = page.EnsureSuccessStatusCode();
			using var json = await JsonDocument.ParseAsync(page.Content, cancellationToken: cancellationToken).ConfigureAwait(false);
			rows.AddRange(json.RootElement.GetProperty("Documents").EnumerateArray().Select(row => row.Clone()));
		}

		return rows;
	}

	private async Task<Container> ContainerAsync(CancellationToken cancellationToken)
	{
		if (_container is { } existing) { return existing; }
		var database = _client.GetDatabase(_options.DatabaseName);
		var container = _options.CreateContainerIfNotExists
			? (await database.CreateContainerIfNotExistsAsync(new ContainerProperties(_options.TimeoutContainerName, "/id"),
				cancellationToken: cancellationToken).ConfigureAwait(false)).Container
			: database.GetContainer(_options.TimeoutContainerName);
		_container = container;
		return container;
	}

	// Item ids may not contain '/', '\', '?' or '#'; base64url of each part cannot, and the '.' cannot occur inside one.
	private static string Id(string tenantId, string sagaKey) =>
		Base64Url.EncodeToString(Encoding.UTF8.GetBytes(tenantId)) + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(sagaKey));

	private static DateTimeOffset Instant(JsonElement milliseconds) => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.GetInt64());

	private static MemoryStream Item(string id, SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index)
	{
		var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream))
		{
			writer.WriteStartObject();
			writer.WriteString("id", id);
			writer.WriteString("tenantId", document.TenantId);
			writer.WriteString("sagaKey", document.SagaKey);
			writer.WriteNumber("heldCount", index.HeldCount);

			// Absent rather than null, so a lease comparison with the service clock never matches a scope with no lease.
			if (index.MinDue is { } minDue) { writer.WriteNumber("minDue", minDue.ToUnixTimeMilliseconds()); }
			if (index.ClaimableDue is { } claimable) { writer.WriteNumber("claimableDue", claimable.ToUnixTimeMilliseconds()); }
			if (index.LeaseExpiry is { } lease) { writer.WriteNumber("leaseExpiry", lease.ToUnixTimeMilliseconds()); }
			writer.WriteString("doc", SagaTimeoutScopeJsonContext.SerializeToString(document));
			writer.WriteEndObject();
		}

		stream.Position = 0;
		return stream;
	}
}
