// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using Elastic.Clients.Elasticsearch;

using Excalibur.Data.ElasticSearch.Projections;
using Excalibur.EventSourcing;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.Tests.ElasticSearch.Projections;

internal sealed class ProvisioningProjection
{
	public string Id { get; set; } = string.Empty;

	public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Simulates index creation or a mapping update on an existing index. The configured response
/// controls the PUT and the next mapping read can expose the updated or unchanged schema.
/// </summary>
/// <remarks>
/// It sits BELOW the SDK. The store talks to a real, unconnected <see cref="ElasticsearchClient"/>, which
/// parses these responses exactly as it parses a server's, so the store sees the SDK's real response shape
/// and real error classification rather than a stand-in. Nothing here fakes an SDK type.
/// </remarks>
internal sealed class IndexCreationEndpoint : IDisposable
{
	private readonly HttpListener _listener = new();
	private readonly int _createStatus;
	private readonly string _createBody;
	private int _creates;
	private int _mappingReads;

	public IndexCreationEndpoint(int createStatus, string createBody)
	{
		_createStatus = createStatus;
		_createBody = createBody;
		Uri = new Uri($"http://127.0.0.1:{FreePort()}/");
		_listener.Prefixes.Add(Uri.ToString());
		_listener.Start();
		_ = Task.Run(ServeAsync);
	}

	public Uri Uri { get; }

	/// <summary>Create-index requests the store issued.</summary>
	public int Creates => Volatile.Read(ref _creates);

	public string? ExistingProperties { get; init; }
	public bool ApplyUpdate { get; init; } = true;
	public string? MappingUpdate { get; private set; }

	public int MappingReads => Volatile.Read(ref _mappingReads);

	public void Dispose() => _listener.Close();

	private static int FreePort()
	{
		using var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		return ((IPEndPoint)probe.LocalEndpoint).Port;
	}

	private async Task ServeAsync()
	{
		while (_listener.IsListening)
		{
			HttpListenerContext context;
			try
			{
				context = await _listener.GetContextAsync().ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
			{
				return;
			}

			var request = context.Request;
			var path = request.Url?.AbsolutePath ?? "/";

			string body;
			int status;
			if (request.HttpMethod == "HEAD")
			{
				status = ExistingProperties is null ? 404 : 200;
				body = string.Empty;
			}
			else if (request.HttpMethod == "PUT" && path.EndsWith("/_mapping", StringComparison.Ordinal))
			{
				using var input = request.Headers["Content-Encoding"] == "gzip"
					? new GZipStream(request.InputStream, CompressionMode.Decompress)
					: request.InputStream;
				using var reader = new StreamReader(input);
				MappingUpdate = await reader.ReadToEndAsync().ConfigureAwait(false);
				status = _createStatus;
				body = _createBody;
			}
			else if (request.HttpMethod == "PUT")
			{
				_ = Interlocked.Increment(ref _creates);
				status = _createStatus;
				body = _createBody;
			}
			else if (request.HttpMethod == "GET" && path.EndsWith("/_mapping", StringComparison.Ordinal))
			{
				_ = Interlocked.Increment(ref _mappingReads);
				status = 200;
				// GET _mapping is keyed by the concrete index, with mappings.properties beneath it.
				// These are the independently specified fields of ProvisioningProjection plus the
				// framework's reserved positioned-write metadata, not an empty success response.
				var index = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[0];
				body = ExistingProperties is not null && (MappingUpdate is null || !ApplyUpdate)
					? "{\"" + index + "\":{\"mappings\":{\"properties\":" + ExistingProperties + "}}}"
					: JsonSerializer.Serialize(new Dictionary<string, object>
				{
					[index] = new
					{
						mappings = new
						{
							properties = new
							{
								id = new { type = "keyword" }, name = new { type = "keyword" },
								excaliburProjectionPosition = new { type = "long" }
							}
						}
					}
				});
			}
			else if (path.EndsWith("_count", StringComparison.Ordinal))
			{
				status = 200;
				body = """{"count":0,"_shards":{"total":1,"successful":1,"skipped":0,"failed":0}}""";
			}
			else
			{
				status = 200;
				body = "{}";
			}

			var bytes = Encoding.UTF8.GetBytes(body);
			context.Response.StatusCode = status;
			context.Response.ContentType = "application/json";

			// The v8 client refuses to talk to a server that does not identify itself as Elasticsearch.
			context.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
			context.Response.ContentLength64 = bytes.Length;
			if (bytes.Length > 0)
			{
				await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
			}

			context.Response.Close();
		}
	}
}

/// <summary>
/// What the projection store does when provisioning its index fails.
/// </summary>
/// <remarks>
/// <para>
/// A projection index carries the position field, the configured shard and replica counts, the refresh
/// interval and the declared mapping. If the create fails and the store serves anyway, the first write
/// auto-creates the index with a dynamically inferred mapping: every one of those settings is silently
/// discarded and the system reports healthy. Provisioning is not a hot path, so it raises -- which is what
/// every first-party provisioning API does.
/// </para>
/// <para>
/// A create refused because the index already exists is not a failure: two instances starting together
/// both see it absent and both attempt it, and the loser must carry on.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Data)]
[Trait("Pattern", "Unit")]
public sealed class ProjectionIndexProvisioningShould
{
	private const string Rejected =
		"""{"error":{"root_cause":[{"type":"illegal_argument_exception","reason":"unknown setting"}],"type":"illegal_argument_exception","reason":"unknown setting"},"status":400}""";

	private const string AlreadyExists =
		"""{"error":{"root_cause":[{"type":"resource_already_exists_exception","reason":"index already exists"}],"type":"resource_already_exists_exception","reason":"index already exists"},"status":400}""";

	private const string Acknowledged =
		"""{"acknowledged":true,"shards_acknowledged":true,"index":"provisioning"}""";

	private const string MissingName = """{"id":{"type":"keyword"},"excaliburProjectionPosition":{"type":"long"}}""";

	[Fact]
	public async Task AddOnlyMissingFieldsAndVerifyBeforeServing()
	{
		using var endpoint = new IndexCreationEndpoint(200, Acknowledged) { ExistingProperties = MissingName };
		await using var store = CreateStore(endpoint.Uri);
		_ = await store.CountAsync(null, CancellationToken.None).ConfigureAwait(true);
		_ = await store.CountAsync(null, CancellationToken.None).ConfigureAwait(true);

		endpoint.Creates.ShouldBe(0);
		endpoint.MappingReads.ShouldBe(2);
		using var update = JsonDocument.Parse(endpoint.MappingUpdate.ShouldNotBeNull());
		var field = update.RootElement.GetProperty("properties").EnumerateObject().Single();
		field.Name.ShouldBe("name");
		field.Value.GetProperty("type").GetString().ShouldBe("keyword");
	}

	[Theory]
	[InlineData(400, Rejected, 1)]
	[InlineData(200, """{"acknowledged":false}""", 1)]
	[InlineData(200, Acknowledged, 2)]
	public async Task RefuseFailedOrUnverifiedAdditions(int status, string response, int reads)
	{
		using var endpoint = new IndexCreationEndpoint(status, response) { ExistingProperties = MissingName, ApplyUpdate = false };
		await using var store = CreateStore(endpoint.Uri);
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.CountAsync(null, CancellationToken.None)).ConfigureAwait(true);
		endpoint.MappingReads.ShouldBe(reads);
		endpoint.MappingUpdate.ShouldNotBeNull();
	}

	[Theory]
	[InlineData("""{"name":{"type":"text"},"excaliburProjectionPosition":{"type":"long"}}""")]
	[InlineData("""{"id":{"type":"keyword"},"name":{"type":"keyword"}}""")]
	public async Task AvoidAnyUpdateForConflictsOrMissingPosition(string properties)
	{
		using var endpoint = new IndexCreationEndpoint(200, Acknowledged) { ExistingProperties = properties };
		await using var store = CreateStore(endpoint.Uri);
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.CountAsync(null, CancellationToken.None)).ConfigureAwait(true);
		endpoint.MappingUpdate.ShouldBeNull();
	}

	[Fact]
	public async Task RaiseWhenTheIndexCannotBeCreated()
	{
		using var endpoint = new IndexCreationEndpoint(createStatus: 400, Rejected);
		var store = CreateStore(endpoint.Uri);

		_ = await Should.ThrowAsync<InvalidOperationException>(
			async () => await store.CountAsync(filters: null, CancellationToken.None).ConfigureAwait(true))
			.ConfigureAwait(true);

		endpoint.Creates.ShouldBe(1, "the store must have attempted the create it then reported as failed");
	}

	/// <summary>
	/// LIVENESS, and the arm that keeps the one above from being satisfied by a store that throws on every
	/// start-up: a create the server refuses because the index is already there must not stop the store.
	/// </summary>
	[Fact]
	public async Task StartWhenTheIndexAlreadyExists()
	{
		using var endpoint = new IndexCreationEndpoint(createStatus: 400, AlreadyExists);
		var store = CreateStore(endpoint.Uri);

		var count = await store.CountAsync(filters: null, CancellationToken.None).ConfigureAwait(true);

		count.ShouldBe(0);
		endpoint.MappingReads.ShouldBe(1, "the store must validate the concrete mapping before serving queries");
	}

	/// <summary>
	/// CONTROL for the fixture: an accepted create reaches the same place. Without it, the liveness arm
	/// above could be green because the endpoint never behaved like a server at all.
	/// </summary>
	[Fact]
	public async Task StartWhenTheCreateIsAccepted()
	{
		using var endpoint = new IndexCreationEndpoint(createStatus: 200, Acknowledged);
		var store = CreateStore(endpoint.Uri);

		var count = await store.CountAsync(filters: null, CancellationToken.None).ConfigureAwait(true);

		count.ShouldBe(0);
		endpoint.MappingReads.ShouldBe(1, "the store must validate the concrete mapping before serving queries");
		endpoint.Creates.ShouldBe(1);
	}

	[Fact]
	public async Task ReadAnExistingIndexWithoutProvisioningOrOfferingRefresh()
	{
		using var endpoint = new IndexCreationEndpoint(200, Acknowledged)
		{
			ExistingProperties = """{"id":{"type":"keyword"},"name":{"type":"keyword"},"excaliburProjectionPosition":{"type":"long"}}"""
		};
		await using var store = CreateStore(endpoint.Uri, readOnly: true);
		(await store.CountAsync(null, CancellationToken.None).ConfigureAwait(true)).ShouldBe(0);
		((IServiceProvider)store).GetService(typeof(IProjectionVisibilityBarrier)).ShouldBeNull();
		endpoint.MappingReads.ShouldBe(1);
		endpoint.MappingUpdate.ShouldBeNull();
		endpoint.Creates.ShouldBe(0);
	}

	[Theory]
	[InlineData(null)]
	[InlineData(MissingName)]
	public async Task NeverProvisionOrRepairInReadOnlyMode(string? existing)
	{
		using var endpoint = new IndexCreationEndpoint(200, Acknowledged) { ExistingProperties = existing };
		await using var store = CreateStore(endpoint.Uri, readOnly: true);
		_ = await Should.ThrowAsync<InvalidOperationException>(
			() => store.CountAsync(null, CancellationToken.None)).ConfigureAwait(true);
		endpoint.MappingUpdate.ShouldBeNull();
		endpoint.Creates.ShouldBe(0);
	}

	[Fact]
	public async Task RejectEveryMutationBeforeInitializationInReadOnlyMode()
	{
		using var endpoint = new IndexCreationEndpoint(200, Acknowledged);
		await using var store = CreateStore(endpoint.Uri, readOnly: true);
		var row = new ProvisioningProjection { Id = "p" };
		var token = CancellationToken.None;
		Func<Task>[] writes =
		[
			() => store.UpsertAsync("p", row, token),
			() => store.UpsertUnnumberedAsync("p", row, token),
			() => store.UpsertAtPositionAsync("p", row, null, 1, token),
			() => store.UpsertAtPositionAsync("p", row, null, 1, 2, token),
			() => store.RefoldAtPositionAsync("p", row, 1, token),
			() => store.RebuildAtPositionAsync("p", row, 1, token),
			() => store.DeleteAsync("p", token),
			() => store.ClearAsync(null, token),
			() => store.ClearAsync(2, token),
		];
		foreach (var write in writes)
		{
			var error = await Should.ThrowAsync<InvalidOperationException>(write).ConfigureAwait(true);
			error.Message.ShouldContain("read-only");
		}
		endpoint.Creates.ShouldBe(0);
		endpoint.MappingReads.ShouldBe(0);
	}

	private static ElasticSearchProjectionStore<ProvisioningProjection> CreateStore(Uri endpoint, bool readOnly = false)
	{
		var options = new ElasticSearchProjectionStoreOptions
		{
			NodeUri = endpoint.ToString(),
			ReadOnly = readOnly,
			Index = { EnsureSearchVisibilityOnProjectionCheckpoint = readOnly }
		};

		var monitor = A.Fake<IOptionsMonitor<ElasticSearchProjectionStoreOptions>>();
		A.CallTo(() => monitor.Get(A<string>._)).Returns(options);

		return new ElasticSearchProjectionStore<ProvisioningProjection>(
			new ElasticsearchClient(new ElasticsearchClientSettings(endpoint)),
			monitor,
			NullLogger<ElasticSearchProjectionStore<ProvisioningProjection>>.Instance);
	}
}
