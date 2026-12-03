// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data;
using Excalibur.EventSourcing;
using Excalibur.EventSourcing.Redis;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Testcontainers.Redis;
using Tests.Shared.Conformance.EventStore;

namespace Excalibur.Integration.Tests.Data.EventStore;

[Collection(RedisEventStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Component", "EventStore")]
[Trait("Pattern", "FaultInjection")]
public sealed class RedisEventStoreAclPreflightShould(RedisEventStoreContainerFixture fixture)
{
    [Theory]
    [InlineData("xadd", false)]
    [InlineData("set", false)]
    [InlineData("zadd", false)]
    [InlineData("zremrangebyrank", false)]
    [InlineData("zadd", true)]
    public async Task RejectDeniedCommandsBeforeAnyMutationAndRecoverWithTheSameBatch(string denied, bool legacyMarker)
    {
        fixture.DockerAvailable.ShouldBeTrue("ACL evidence requires real Redis; never skip.");
        var config = ConfigurationOptions.Parse(fixture.ConnectionString);
        config.AllowAdmin = true;
        await using var admin = await ConnectionMultiplexer.ConnectAsync(config);
        var db = admin.GetDatabase();
        var id = Guid.NewGuid().ToString("N");
        var user = "acl-proof-" + id;
        var password = Guid.NewGuid().ToString("N");
        var prefix = "acl-" + id;
        var key = StreamKey(prefix, id);
        var versionKey = $"{{{key}}}:ver";
        var markerKey = $"{{{key}}}:retry";
        var receiptKey = $"{{{key}}}:retry:v2";
        await db.ExecuteAsync("ACL", "SETUSER", user, "on", ">" + password, "~*", "+@all", "-" + denied);
        try
        {
            config.User = user;
            config.Password = password;
            config.AllowAdmin = false;
            await using var client = await ConnectionMultiplexer.ConnectAsync(config);
            ((string?)await client.GetDatabase().ExecuteAsync("ACL", "WHOAMI")).ShouldBe(user);
            if (legacyMarker) { await db.HashSetAsync(markerKey, "legacy", "preserve-until-commit"); }
            var store = CreateStore(client, prefix);
            TestDomainEvent[] batch = [new() { AggregateId = id, Data = "first" }, new() { AggregateId = id, Data = "second" }];

            var rejected = await store.AppendAsync(id, "AclProof", batch, -1, CancellationToken.None);

            (await db.KeyExistsAsync(key)).ShouldBeFalse("a denied later command must not leave event rows");
            (await db.KeyExistsAsync(versionKey)).ShouldBeFalse();
            (await db.KeyExistsAsync(receiptKey)).ShouldBeFalse();
            if (legacyMarker)
            {
                (await db.KeyTypeAsync(markerKey)).ShouldBe(RedisType.Hash);
                ((string?)await db.HashGetAsync(markerKey, "legacy")).ShouldBe("preserve-until-commit");
            }
            else { (await db.KeyExistsAsync(markerKey)).ShouldBeFalse(); }
            rejected.Outcome.ShouldBe(AppendOutcome.Failed, "the script acknowledged rejection before any mutation");

            await db.ExecuteAsync("ACL", "SETUSER", user, "+" + denied);
            var applied = await store.AppendAsync(id, "AclProof", batch, -1, CancellationToken.None);
            applied.Outcome.ShouldBe(AppendOutcome.Committed);
            (await db.StreamLengthAsync(key)).ShouldBe(2);
            ((string?)await db.StringGetAsync(versionKey)).ShouldBe("1");
            var receipts = await db.SortedSetRangeByRankWithScoresAsync(receiptKey);
            receipts.ShouldHaveSingleItem().Score.ShouldBe(1d);
            if (legacyMarker) { ((string?)await db.HashGetAsync(markerKey, "legacy")).ShouldBe("preserve-until-commit"); }

            // A recognized retry and a true conflict need no mutation permissions.
            await db.ExecuteAsync("ACL", "SETUSER", user, "-" + denied);
            (await store.AppendAsync(id, "AclProof", batch, -1, CancellationToken.None)).Outcome.ShouldBe(AppendOutcome.AlreadyCommitted);
            (await store.AppendAsync(id, "AclProof", [new TestDomainEvent { AggregateId = id }], -1, CancellationToken.None)).IsConcurrencyConflict.ShouldBeTrue();
            (await db.StreamLengthAsync(key)).ShouldBe(2);
        }
        finally { await db.ExecuteAsync("ACL", "DELUSER", user); }
    }

    [Fact]
    public async Task PreserveLegacyMetadataWithoutRequiringDeletePermission()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        var config = ConfigurationOptions.Parse(fixture.ConnectionString);
        config.AllowAdmin = true;
        await using var admin = await ConnectionMultiplexer.ConnectAsync(config);
        var db = admin.GetDatabase();
        var id = Guid.NewGuid().ToString("N");
        var user = "no-delete-" + id;
        var password = Guid.NewGuid().ToString("N");
        var key = StreamKey("no-delete", id);
        var legacy = "{" + key + "}:retry";
        await db.HashSetAsync(legacy, "legacy", "preserved");
        _ = await db.ExecuteAsync("ACL", "SETUSER", user, "on", ">" + password, "~*", "+@all", "-del");
        try
        {
            config.User = user;
            config.Password = password;
            config.AllowAdmin = false;
            await using var client = await ConnectionMultiplexer.ConnectAsync(config);
            var result = await CreateStore(client, "no-delete").AppendAsync(id, "AclProof",
                [new TestDomainEvent { AggregateId = id }], -1, CancellationToken.None);
            result.Outcome.ShouldBe(AppendOutcome.Committed);
            ((string?)await db.HashGetAsync(legacy, "legacy")).ShouldBe("preserved");
            (await db.StreamLengthAsync(key)).ShouldBe(1);
            (await db.SortedSetLengthAsync("{" + key + "}:retry:v2")).ShouldBe(1);
        }
        finally { _ = await db.ExecuteAsync("ACL", "DELUSER", user); }
    }

    [Fact]
    public async Task RejectWrongStreamTypeBeforeDeletingLegacyMetadata()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        var id = Guid.NewGuid().ToString("N");
        var prefix = "acl-type-" + id;
        var key = StreamKey(prefix, id);
        var db = connection.GetDatabase();
        await db.StringSetAsync(key, "foreign-data");
        await db.HashSetAsync($"{{{key}}}:retry", "legacy", "retained");
        var result = await CreateStore(connection, prefix).AppendAsync(id, "AclProof", [new TestDomainEvent { AggregateId = id }], -1, CancellationToken.None);
        ((string?)await db.StringGetAsync(key)).ShouldBe("foreign-data");
        ((string?)await db.HashGetAsync($"{{{key}}}:retry", "legacy")).ShouldBe("retained");
        (await db.KeyExistsAsync($"{{{key}}}:ver")).ShouldBeFalse();
        result.Outcome.ShouldBe(AppendOutcome.Failed);
    }

    [Fact]
    public async Task RejectRedisSixWithoutMutationBecausePermissionPreflightIsUnavailable()
    {
        fixture.DockerAvailable.ShouldBeTrue();
        await using var redis = new RedisBuilder().WithImage("redis:6-alpine").WithCleanUp(true).Build();
        await redis.StartAsync(TestContext.Current.CancellationToken);
        await using var connection = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        var id = Guid.NewGuid().ToString("N");
        var key = StreamKey("acl-six", id);
        var result = await CreateStore(connection, "acl-six").AppendAsync(id, "AclProof", [new TestDomainEvent { AggregateId = id }], -1, CancellationToken.None);
        result.Outcome.ShouldBe(AppendOutcome.Failed);
        var db = connection.GetDatabase();
        (await db.KeyExistsAsync(key)).ShouldBeFalse();
        (await db.KeyExistsAsync($"{{{key}}}:ver")).ShouldBeFalse();
        (await db.KeyExistsAsync($"{{{key}}}:retry")).ShouldBeFalse();
    }

    private static string StreamKey(string prefix, string id) =>
        prefix + ":" + TenantScopedKey.Compose(SingleTenantTestContext.Instance.TenantId, "AclProof", id);

    private static RedisEventStore CreateStore(ConnectionMultiplexer connection, string prefix) =>
        new(connection, Options.Create(new RedisEventStoreOptions { StreamKeyPrefix = prefix }), NullLogger<RedisEventStore>.Instance, SingleTenantTestContext.Instance);
}
