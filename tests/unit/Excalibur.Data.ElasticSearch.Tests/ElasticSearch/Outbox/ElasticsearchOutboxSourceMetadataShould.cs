// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

using Elastic.Clients.Elasticsearch.Serialization;
using Elastic.Transport.Extensions;

using Excalibur.Outbox;
using Excalibur.Outbox.ElasticSearch;

namespace Excalibur.Data.Tests.ElasticSearch.Outbox;

[Trait("Category", "Unit")]
[Trait("Component", "ElasticSearch")]
[Trait("Pattern", "Outbox")]
public sealed class ElasticsearchOutboxSourceMetadataShould
{
    private static readonly Uri Node = new("http://localhost:9200");
    private static readonly byte[] ExpectedPayload = [0, 1, 2];

    [Fact]
    public void WriteTheDocumentByteForByteAsTheClientsDefaultSourceSerializerDid()
    {
        var document = CompleteDocument();
        document.Headers!["ratio"] = 100d;
        document.Headers["custom"] = new ConsumerHeader { Value = "東京" };
        var expected = new DefaultSourceSerializer(new ElasticsearchClientSettings(Node)).SerializeToString(document);
        var actual = JsonSerializer.Serialize(document, ElasticsearchOutboxJson.Document);
        actual.ShouldBe(expected);
        actual.ShouldContain("\"ratio\":100.0");
        var restored = JsonSerializer.Deserialize(actual, ElasticsearchOutboxJson.Document)!;
        JsonSerializer.Serialize(restored, ElasticsearchOutboxJson.Document).ShouldBe(actual);
        restored.Headers!["nested"].ShouldBeOfType<JsonElement>().GetProperty("value").GetInt32().ShouldBe(7);
    }

    [Fact]
    public void PreserveNumericStringAndMissingNullableFieldReads()
    {
        var document = JsonSerializer.Deserialize(
            "{\"id\":\"numeric\",\"retryCount\":\"3\",\"priority\":\"2\",\"headers\":{\"number\":42}}", ElasticsearchOutboxJson.Document)!;
        document.RetryCount.ShouldBe(3);
        document.Priority.ShouldBe(2);
        document.LeasedBy.ShouldBeNull();
        document.ScheduledAt.ShouldBeNull();
        document.Headers!["number"].ShouldBeOfType<JsonElement>().GetInt32().ShouldBe(42);
    }

    [Fact]
    public void WriteAnApplicationTypedHeaderTheSameWayWithOrWithoutSuppliedMetadata()
    {
        // This host has reflection-based serialization, where the supplied metadata is not consulted.
        var document = CompleteDocument();
        document.Headers!["custom"] = new ConsumerHeader { Value = "東京" };
        var plain = JsonSerializer.Serialize(document, ElasticsearchOutboxJson.Document);
        JsonNode.Parse(plain)!["headers"]!["custom"]!["value"]!.GetValue<string>().ShouldBe("東京");
        JsonSerializer.Serialize(document, ElasticsearchOutboxJson.Create(OutboxConsumerJson.Default)).ShouldBe(plain);
    }

    [Fact]
    public void OmitNullValues()
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(new ElasticsearchOutboxDocument { Id = "minimal" }, ElasticsearchOutboxJson.Document))!.AsObject();
        json.ContainsKey("id").ShouldBeTrue();
        json.ContainsKey("leasedBy").ShouldBeFalse();
        json.ContainsKey("headers").ShouldBeFalse();
        json.ContainsKey("scheduledAt").ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StageClaimAndCompleteThroughAClientWhoseSourceSerializerRefusesEveryType(bool strictClient)
    {
        const string source = """
            {"id":"native","messageType":"event","payloadBase64":"AAEC","destination":"sink","createdAt":"2026-11-13T00:00:00Z","status":0,"priority":1,"retryCount":0,"tenantId":"tenant","partitionKey":"partition","groupKey":"group","headers":{"number":42}}
            """;
        var response = "{\"_index\":\"outbox\",\"_id\":\"native\",\"_version\":1,\"_seq_no\":3,\"_primary_term\":1,\"found\":true,\"result\":\"updated\",\"_shards\":{\"total\":1,\"successful\":1,\"failed\":0},\"_source\":" + source +
            ",\"took\":1,\"timed_out\":false,\"hits\":{\"total\":{\"value\":1,\"relation\":\"eq\"},\"max_score\":null,\"hits\":[{\"_index\":\"outbox\",\"_id\":\"native\",\"_seq_no\":3,\"_primary_term\":1,\"_source\":" + source + "}]}}";
        var bodies = new List<string>();
        var paths = new List<string>();
        var invoker = new OutboxIndexAnsweringInvoker(new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(response), 200, exception: null,
            contentType: "application/json", headers: new Dictionary<string, IEnumerable<string>>
            { ["x-elastic-product"] = ["Elasticsearch"] }));
        // The strict client knows no type at all: anything handed to its source serializer throws.
        var settings = (strictClient
            ? new ElasticsearchClientSettings(new SingleNodePool(Node), invoker, sourceSerializer: (_, s) => new DefaultSourceSerializer(s, RefusingJson.Default))
            : new ElasticsearchClientSettings(new SingleNodePool(Node), invoker))
            .DisableDirectStreaming().OnRequestCompleted(d =>
            {
                bodies.Add(Encoding.UTF8.GetString(d.RequestBodyInBytes ?? []));
                paths.Add(d.HttpMethod + " " + d.Uri!.PathAndQuery);
            });
        var client = new ElasticsearchClient(settings);
        await using var store = new ElasticsearchOutboxStore(client,
            Options.Create(new ElasticsearchOutboxOptions { IndexName = "outbox" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ElasticsearchOutboxStore>.Instance);
        await store.StageMessageAsync(new OutboundMessage("event", [0, 1, 2], "sink",
            new Dictionary<string, object> { ["custom"] = new ConsumerHeader { Value = "custom" } }) { Id = "native" }, CancellationToken.None);
        var claimed = (await store.GetUnsentMessagesAsync(1, CancellationToken.None)).Single();
        claimed.Id.ShouldBe("native");
        claimed.Payload.ShouldBe(ExpectedPayload);
        claimed.PartitionKey.ShouldBe("partition");
        claimed.Headers["number"].ShouldBeOfType<JsonElement>().GetInt32().ShouldBe(42);
        await store.MarkSentAsync("native", CancellationToken.None);
        (await store.MarkSentAsync("native", "not-the-claim", CancellationToken.None)).ShouldBe(OutboxCompletionOutcome.ClaimLost);
        paths.ShouldBe(
        [
            "GET /outbox/_mapping",
            "PUT /outbox/_create/native?refresh=wait_for",
            "POST /outbox/_search?allow_partial_search_results=false",
            "POST /outbox/_update/native?if_seq_no=3&if_primary_term=1&refresh=wait_for",
            "GET /outbox/_doc/native",
            "PUT /outbox/_doc/native?if_seq_no=3&if_primary_term=1&refresh=wait_for",
            "GET /outbox/_doc/native",
        ]);
        bodies[1].ShouldContain("\"custom\":{\"value\":\"custom\"}");
        bodies[2].ShouldContain("\"seq_no_primary_term\":true");
        bodies[3].ShouldContain("\"script\"");
        bodies[5].ShouldContain("\"sentAt\"");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepBorrowedClientAndItsCustomSerializer(bool factory)
    {
        var settings = new ElasticsearchClientSettings(new SingleNodePool(Node), sourceSerializer: (_, s) =>
            new DefaultSourceSerializer(s, OutboxConsumerJson.Default));
        var client = new ElasticsearchClient(settings);
        var source = client.SourceSerializer;
        var services = new ServiceCollection();
        var builder = A.Fake<IOutboxBuilder>();
        A.CallTo(() => builder.Services).Returns(services);
        builder.UseElasticSearch(es =>
        {
            es.SourceSerializer(OutboxConsumerJson.Default);
            if (factory) { es.ClientFactory(_ => client); }
            else { es.Client(client); }
        });
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ElasticsearchClient>().ShouldBeSameAs(client);
        client.SourceSerializer.ShouldBeSameAs(source);
        client.SourceSerializer.SerializeToString(new ConsumerHeader { Value = "retained" }).ShouldContain("retained");
        provider.GetRequiredService<IOptions<ElasticsearchOutboxOptions>>().Value.HeaderTypeInfoResolver.ShouldBeSameAs(OutboxConsumerJson.Default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarryTheBuildersHeaderMetadataToTheStoreOptions(bool multiple)
    {
        var services = new ServiceCollection();
        var builder = A.Fake<IOutboxBuilder>();
        A.CallTo(() => builder.Services).Returns(services);
        builder.UseElasticSearch(es =>
        {
            if (multiple) { es.NodeUris([Node, new Uri("http://second:9200")]); }
            else { es.NodeUri(Node); }
            es.SourceSerializer(OutboxConsumerJson.Default);
        });
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ElasticsearchClient>().ElasticsearchClientSettings.NodePool.Nodes.Count.ShouldBe(multiple ? 2 : 1);
        provider.GetRequiredService<IOptions<ElasticsearchOutboxOptions>>().Value.HeaderTypeInfoResolver.ShouldBeSameAs(OutboxConsumerJson.Default);
    }

    [Fact]
    public void LeaveTheHeaderMetadataUnsetWhenTheBuilderIsGivenNone()
    {
        var services = new ServiceCollection();
        var builder = A.Fake<IOutboxBuilder>();
        A.CallTo(() => builder.Services).Returns(services);
        builder.UseElasticSearch(es => es.NodeUri(Node));
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<ElasticsearchOutboxOptions>>().Value.HeaderTypeInfoResolver.ShouldBeNull();
    }

    [Fact]
    public void ParseCloudIdUsingCloudPool()
    {
        var cloudId = "example:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("example.test$elastic-id$kibana-id"));
        var services = new ServiceCollection();
        var builder = A.Fake<IOutboxBuilder>();
        A.CallTo(() => builder.Services).Returns(services);
        builder.UseElasticSearch(es => es.CloudId(cloudId));
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<ElasticsearchClient>();
        client.ElasticsearchClientSettings.NodePool.Nodes.Single().Uri.ShouldBe(new Uri("https://elastic-id.example.test"));
    }

    [Fact]
    public void RejectNullBuilderResolver()
    {
        var builder = new ElasticSearchOutboxBuilder(new ElasticsearchOutboxOptions());
        Should.Throw<ArgumentNullException>(() => builder.SourceSerializer(null!));
    }

    private static ElasticsearchOutboxDocument CompleteDocument() => new()
    {
        Id = "id", MessageType = "type", PayloadBase64 = "AAEC", Destination = "東京",
        CreatedAt = DateTimeOffset.Parse("2026-11-13T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
        Status = 2, Priority = 4, RetryCount = 3, CorrelationId = "correlation", CausationId = "cause", TenantId = "tenant",
        PartitionKey = "partition", GroupKey = "group", TargetTransports = "[\"a\",\"b\"]", IsMultiTransport = true,
        LeaseExpiresAt = DateTimeOffset.UnixEpoch.AddHours(1), LeasedBy = "claim", NextAttemptAt = DateTimeOffset.UnixEpoch.AddHours(2),
        LastError = "error", ScheduledAt = DateTimeOffset.UnixEpoch.AddHours(3), SentAt = DateTimeOffset.UnixEpoch.AddHours(4),
        LastAttemptAt = DateTimeOffset.UnixEpoch.AddHours(5),
        Headers = new Dictionary<string, object> { ["number"] = 42, ["text"] = "é", ["flag"] = true,
            ["nested"] = JsonSerializer.Deserialize("{\"value\":7}", OutboxConsumerJson.Default.JsonElement) },
    };
}

internal sealed class ConsumerHeader { public string Value { get; set; } = string.Empty; }

[JsonSerializable(typeof(ConsumerHeader))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class OutboxConsumerJson : JsonSerializerContext;

// Metadata for one type no document uses, so a source serializer built on it refuses everything it is handed.
[JsonSerializable(typeof(Uri))]
internal sealed partial class RefusingJson : JsonSerializerContext;
