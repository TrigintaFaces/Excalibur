// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Excalibur.Workflows.MongoDB;

/// <summary>
/// The MongoDB <see cref="IWorkflowInstanceIndex"/>. Every write is one single-document operation whose
/// filter and aggregation-pipeline update compare against the server's clock (<c>$$NOW</c>), so no client
/// clock decides a claim, a lease expiry or a release.
/// </summary>
/// <remarks>
/// The document id is the (tenant, instance) pair. Create is an upsert whose pipeline writes the entry only
/// when it does not exist yet, so it can never reset an existing entry's token; the caller learns which case
/// it was from a per-call marker. A claim is a <c>findOneAndUpdate</c>, which MongoDB applies atomically to
/// one document, so two pumps never claim one entry under the same token.
/// </remarks>
internal sealed class MongoDbWorkflowInstanceIndex : IWorkflowInstanceIndex, IWorkflowStoreAdmin, IDisposable
{
    private const string Now = "$$NOW";

    private readonly MongoClient _client;
    private readonly IMongoCollection<BsonDocument> _collection;
    private readonly Lazy<Task> _indexes;
    private readonly ITenantContext _tenantContext;

    public MongoDbWorkflowInstanceIndex(IOptions<MongoDbWorkflowInstanceIndexOptions> options, ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tenantContext);
        _tenantContext = tenantContext;
        var value = options.Value;
        _client = new MongoClient(value.ConnectionString);
        _collection = _client.GetDatabase(value.DatabaseName).GetCollection<BsonDocument>(value.CollectionName);
        _indexes = new Lazy<Task>(() => _collection.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(new BsonDocument { ["status"] = 1, ["nextWakeAt"] = 1 })));
    }

    /// <inheritdoc/>
    public void Dispose() => _client.Dispose();

    /// <inheritdoc/>
    public async ValueTask<WorkflowIndexClaim?> CreateAndClaimAsync(
        WorkflowIndexKey key,
        string workflowName,
        string owner,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workflowName);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await _indexes.Value.ConfigureAwait(false);

        // The marker is not key material: it only tells this caller whether its upsert inserted.
        var marker = Guid.NewGuid().ToString("N");
        var created = new BsonDocument("$eq", new BsonArray { "$createdBy", Literal(marker) });
        BsonValue IfCreated(BsonValue value, string field) =>
            new BsonDocument("$cond", new BsonArray { created, value, "$" + field });

        var stages = new[]
        {
            new BsonDocument("$set", new BsonDocument("createdBy", new BsonDocument("$ifNull", new BsonArray { "$createdBy", Literal(marker) }))),
            new BsonDocument("$set", new BsonDocument
            {
                ["workflowName"] = IfCreated(Literal(workflowName), "workflowName"),
                ["status"] = IfCreated(0, "status"),
                ["nextWakeAt"] = IfCreated(Now, "nextWakeAt"),
                ["owner"] = IfCreated(Literal(owner), "owner"),
                ["leaseUntil"] = IfCreated(LeaseEnd(lease), "leaseUntil"),
                ["token"] = IfCreated(1L, "token"),
                ["wakeSeq"] = IfCreated(0L, "wakeSeq"),
                ["storeNow"] = IfCreated(Now, "storeNow"),
                ["createdAt"] = IfCreated(Now, "createdAt"),
            }),
        };

        try
        {
            var entry = await _collection.FindOneAndUpdateAsync(
                IdFilter(key),
                Builders<BsonDocument>.Update.Pipeline(stages),
                new FindOneAndUpdateOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After },
                cancellationToken).ConfigureAwait(false);
            return entry is not null && entry["createdBy"].AsString == marker
                ? new WorkflowIndexClaim(key, workflowName, owner, 1, 0, StoreNow(entry))
                : null;
        }
        catch (MongoCommandException ex) when (ex.Code == 11000)
        {
            // A concurrent create inserted the same id first.
            return null;
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<WorkflowIndexClaim>> ClaimDueAsync(
        string owner,
        int max,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await _indexes.Value.ConfigureAwait(false);

        // Due by the server's clock, and either unowned or with an expired lease. The explicit non-null test
        // matters: in an aggregation comparison null sorts below every date.
        var due = new BsonDocument
        {
            ["status"] = 0,
            ["nextWakeAt"] = new BsonDocument("$ne", BsonNull.Value),
            ["$expr"] = new BsonDocument("$and", new BsonArray
            {
                new BsonDocument("$lte", new BsonArray { "$nextWakeAt", Now }),
                new BsonDocument("$or", new BsonArray
                {
                    new BsonDocument("$eq", new BsonArray { "$owner", BsonNull.Value }),
                    new BsonDocument("$lte", new BsonArray { "$leaseUntil", Now }),
                }),
            }),
        };
        var claim = Builders<BsonDocument>.Update.Pipeline(new[]
        {
            new BsonDocument("$set", new BsonDocument
            {
                ["token"] = new BsonDocument("$add", new BsonArray { "$token", 1L }),
                ["owner"] = Literal(owner),
                ["leaseUntil"] = LeaseEnd(lease),
                ["storeNow"] = Now,
            }),
        });
        var options = new FindOneAndUpdateOptions<BsonDocument>
        {
            Sort = new BsonDocument("nextWakeAt", 1),
            ReturnDocument = ReturnDocument.After,
        };

        var claims = new List<WorkflowIndexClaim>();
        while (claims.Count < max)
        {
            var entry = await _collection.FindOneAndUpdateAsync(due, claim, options, cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                break;
            }

            var id = entry["_id"].AsBsonDocument;
            claims.Add(new WorkflowIndexClaim(
                new WorkflowIndexKey(id["t"].AsString, id["i"].AsString),
                entry["workflowName"].AsString,
                owner,
                entry["token"].ToInt64(),
                entry["wakeSeq"].ToInt64(),
                StoreNow(entry)));
        }

        return claims;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RenewAsync(WorkflowIndexClaim claim, TimeSpan lease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);

        var filter = HolderFilter(claim);
        filter["status"] = 0;
        var result = await _collection.UpdateOneAsync(
            filter,
            Builders<BsonDocument>.Update.Pipeline(new[] { new BsonDocument("$set", new BsonDocument("leaseUntil", LeaseEnd(lease))) }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReleaseAsync(WorkflowIndexClaim claim, WorkflowIndexRelease next, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);

        // One document write: the (owner, token) condition, and the WakeSeq rule that keeps a wake admitted
        // during the episode from being overwritten by the episode's own next wake time. A Suspended (2)
        // release that a wake overtook records Active (0), due now, so the next episode reads the journal again.
        var terminal = next.Status == WorkflowIndexStatus.Terminal;
        var unwoken = new BsonDocument("$eq", new BsonArray { "$wakeSeq", claim.WakeSeqAtClaim });
        BsonValue nextWake = next.NextWakeAt is { } at ? new BsonDateTime(at.UtcDateTime) : BsonNull.Value;
        var release = new BsonDocument("$set", new BsonDocument
        {
            ["status"] = next.Status == WorkflowIndexStatus.Suspended
                ? new BsonDocument("$cond", new BsonArray { unwoken, 2, 0 })
                : terminal ? 1 : 0,
            ["nextWakeAt"] = terminal
                ? BsonNull.Value
                : new BsonDocument("$cond", new BsonArray { unwoken, Literal(nextWake), Now }),
            ["owner"] = BsonNull.Value,
            ["leaseUntil"] = BsonNull.Value,
            ["outcome"] = terminal && next.Outcome is { } outcome ? (int)outcome : BsonNull.Value,
            ["endedAt"] = terminal ? Now : BsonNull.Value,
        });

        var result = await _collection.UpdateOneAsync(
            HolderFilter(claim),
            Builders<BsonDocument>.Update.Pipeline(new[] { release }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1;
    }

    /// <inheritdoc/>
    public async ValueTask WakeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
        var wake = new BsonDocument("$set", new BsonDocument
        {
            ["wakeSeq"] = new BsonDocument("$add", new BsonArray { "$wakeSeq", 1L }),
            ["nextWakeAt"] = Now,
        });
        _ = await _collection.UpdateOneAsync(
            IdFilter(key),
            Builders<BsonDocument>.Update.Pipeline(new[] { wake }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask ResumeAsync(WorkflowIndexKey key, CancellationToken cancellationToken)
    {
        var resume = new BsonDocument("$set", new BsonDocument
        {
            ["wakeSeq"] = new BsonDocument("$add", new BsonArray { "$wakeSeq", 1L }),
            ["nextWakeAt"] = Now,
            ["status"] = new BsonDocument("$cond", new BsonArray { new BsonDocument("$eq", new BsonArray { "$status", 2 }), 0, "$status" }),
        });
        _ = await _collection.UpdateOneAsync(
            IdFilter(key),
            Builders<BsonDocument>.Update.Pipeline(new[] { resume }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<WorkflowInstanceSummary>> QueryWorkflowsAsync(WorkflowQueryFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = new BsonDocument("_id.t", KeyedTenantPartition.FromContext(_tenantContext).TenantId);
        if (filter.WorkflowName is { } name)
        {
            query["workflowName"] = name;
        }

        if (filter.Status is { } status)
        {
            if (status == WorkflowStatus.Running)
            {
                query["status"] = 0;
            }
            else if (status == WorkflowStatus.Suspended)
            {
                query["status"] = 2;
            }
            else
            {
                query["status"] = 1;
                query["outcome"] = (int)status;
            }
        }

        var entries = await _collection.Find(query)
            .Sort(new BsonDocument { ["createdAt"] = -1, ["_id.i"] = 1 })
            .Skip(Math.Max(filter.Skip, 0))
            .Limit(filter.Take <= 0 ? 50 : Math.Min(filter.Take, 1000))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return entries.Select(SummaryOf).ToArray();
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowInstanceSummary?> GetSummaryAsync(string instanceId, CancellationToken cancellationToken)
    {
        var key = new WorkflowIndexKey(KeyedTenantPartition.FromContext(_tenantContext).TenantId, instanceId);
        var entry = await _collection.Find(IdFilter(key)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return entry is null ? null : SummaryOf(entry);
    }

    /// <inheritdoc/>
    public async ValueTask<WorkflowStoreStatistics> GetStatisticsAsync(CancellationToken cancellationToken)
    {
        var entries = await _collection
            .Find(new BsonDocument("_id.t", KeyedTenantPartition.FromContext(_tenantContext).TenantId))
            .Project(new BsonDocument { ["status"] = 1, ["outcome"] = 1 })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var statuses = entries.Select(StatusOf).ToArray();
        return new WorkflowStoreStatistics
        {
            Running = statuses.LongCount(s => s == WorkflowStatus.Running),
            Completed = statuses.LongCount(s => s == WorkflowStatus.Completed),
            Faulted = statuses.LongCount(s => s == WorkflowStatus.Faulted),
            Total = statuses.LongLength,
        };
    }

    private static WorkflowStatus StatusOf(BsonDocument entry) =>
        entry["status"].ToInt32() == 0 ? WorkflowStatus.Running
        : entry["status"].ToInt32() == 2 ? WorkflowStatus.Suspended
        : entry.GetValue("outcome", BsonNull.Value).IsBsonNull ? WorkflowStatus.Completed
        : (WorkflowStatus)entry["outcome"].ToInt32();

    private static WorkflowInstanceSummary SummaryOf(BsonDocument entry)
    {
        var id = entry["_id"].AsBsonDocument;
        var ended = entry.GetValue("endedAt", BsonNull.Value);
        return new WorkflowInstanceSummary
        {
            TenantId = id["t"].AsString,
            InstanceId = id["i"].AsString,
            WorkflowName = entry["workflowName"].AsString,
            Status = StatusOf(entry),
            StartedAt = new DateTimeOffset(entry["createdAt"].ToUniversalTime()),
            CompletedAt = ended.IsBsonNull ? null : new DateTimeOffset(ended.ToUniversalTime()),
        };
    }

    // Values inside an aggregation expression are literals, never field paths, whatever they contain.
    private static BsonDocument Literal(BsonValue value) => new("$literal", value);

    private static BsonDocument LeaseEnd(TimeSpan lease)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        return new BsonDocument("$add", new BsonArray { Now, checked((long)Math.Ceiling(lease.TotalMilliseconds)) });
    }

    private static DateTimeOffset StoreNow(BsonDocument entry) => new(entry["storeNow"].ToUniversalTime());

    private static BsonDocument IdFilter(WorkflowIndexKey key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.InstanceId);
        return new BsonDocument("_id", new BsonDocument { ["t"] = key.TenantId, ["i"] = key.InstanceId });
    }

    private static BsonDocument HolderFilter(WorkflowIndexClaim claim)
    {
        var filter = IdFilter(claim.Key);
        filter["owner"] = claim.Owner;
        filter["token"] = claim.FencingToken;
        return filter;
    }
}
