// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using MongoDB.Bson;
using MongoDB.Driver;

namespace Excalibur.LeaderElection.MongoDB;

/// <summary>The store operations on one resource's lock document, on behalf of one candidate.</summary>
internal sealed class MongoDbLeaseStore(
	IMongoCollection<MongoDbLeaderElectionDocument> collection,
	string resourceName,
	string candidateId,
	MongoDbLeaderElectionOptions options)
{
	private static readonly BsonValue s_absentExpiryDefault = new BsonDateTime(0);
	private readonly IMongoCollection<MongoDbLeaderElectionDocument> _collection = collection;
	private readonly string _resourceName = resourceName;
	private readonly string _candidateId = candidateId;
	private readonly MongoDbLeaderElectionOptions _options = options;

	/// <summary>
	/// Atomically acquires the lock and advances its fencing counter in one server-clock-only
	/// aggregation-pipeline <c>findOneAndUpdate</c>.
	/// </summary>
	/// <remarks>
	/// Takeover is permitted, server-side, iff the caller is the recorded holder or the recorded lease has been
	/// expired for at least <see cref="MongoDbLeaderElectionOptions.TakeoverGraceSeconds"/>, and the counter is
	/// below <see cref="long.MaxValue"/>. Every takeover, including one by the recorded holder, begins a new
	/// tenure and increments the counter in the same document write, so the token is fixed by the step that
	/// grants the claim and no later step can reorder it against another candidate's tenure.
	/// </remarks>
	internal async Task<ClaimOutcome> AcquireAsync(CancellationToken cancellationToken)
	{
		var leaseMs = (long)TimeSpan.FromSeconds(_options.LeaseDurationSeconds).TotalMilliseconds;
		var graceMs = (long)TimeSpan.FromSeconds(_options.TakeoverGraceSeconds).TotalMilliseconds;
		var currentToken = new BsonDocument("$ifNull", new BsonArray { "$fencingToken", 0L });

		// MongoDB evaluates sibling expressions of one stage against the document as it enters the stage, so
		// the intermediates are bound with nested $let blocks. _id is never written: it is derived from the
		// filter on an upsert-insert, and setting it fails that insert.
		var replaceStage = new BsonDocument("$replaceWith", new BsonDocument("$let", new BsonDocument
		{
			["vars"] = new BsonDocument
			{
				["eligible"] = new BsonDocument("$or", new BsonArray
				{
					new BsonDocument("$eq", new BsonArray { "$candidateId", _candidateId }),
					new BsonDocument("$lte", new BsonArray
					{
						new BsonDocument("$add", new BsonArray
						{
							new BsonDocument("$ifNull", new BsonArray { "$expiresAt", s_absentExpiryDefault }), graceMs
						}),
						"$$NOW"
					})
				}),
				["notExhausted"] = new BsonDocument("$lt", new BsonArray { currentToken, long.MaxValue }),
			},
			["in"] = new BsonDocument("$let", new BsonDocument
			{
				["vars"] = new BsonDocument
				{
					["takeover"] = new BsonDocument("$and", new BsonArray { "$$eligible", "$$notExhausted" })
				},
				["in"] = new BsonDocument("$mergeObjects", new BsonArray
				{
					"$$ROOT",
					new BsonDocument
					{
						["fencingToken"] = new BsonDocument("$cond", new BsonDocument
						{
							["if"] = "$$takeover",
							["then"] = new BsonDocument("$add", new BsonArray { currentToken, 1L }),
							["else"] = currentToken
						}),
						["candidateId"] = new BsonDocument("$cond", new BsonDocument
						{
							["if"] = "$$takeover", ["then"] = _candidateId, ["else"] = new BsonDocument("$ifNull", new BsonArray { "$candidateId", string.Empty })
						}),
						["acquiredAt"] = new BsonDocument("$cond", new BsonDocument
						{
							["if"] = "$$takeover", ["then"] = "$$NOW", ["else"] = new BsonDocument("$ifNull", new BsonArray { "$acquiredAt", s_absentExpiryDefault })
						}),
						["expiresAt"] = new BsonDocument("$cond", new BsonDocument
						{
							["if"] = "$$takeover",
							["then"] = new BsonDocument("$add", new BsonArray { "$$NOW", leaseMs }),
							["else"] = new BsonDocument("$ifNull", new BsonArray { "$expiresAt", s_absentExpiryDefault })
						}),
						["lastRenewedAt"] = new BsonDocument("$cond", new BsonDocument
						{
							["if"] = "$$takeover", ["then"] = "$$NOW", ["else"] = new BsonDocument("$ifNull", new BsonArray { "$lastRenewedAt", s_absentExpiryDefault })
						}),
						["exhausted"] = new BsonDocument("$and", new BsonArray
						{
							"$$eligible", new BsonDocument("$not", new BsonArray { "$$notExhausted" })
						}),
					}
				})
			})
		}));

		PipelineDefinition<MongoDbLeaderElectionDocument, MongoDbLeaderElectionDocument> pipeline = new[] { replaceStage };
		var filter = Builders<MongoDbLeaderElectionDocument>.Filter.Eq(d => d.ResourceName, _resourceName);
		var options = new FindOneAndUpdateOptions<MongoDbLeaderElectionDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After };

		try
		{
			var result = await _collection
				.FindOneAndUpdateAsync(filter, Builders<MongoDbLeaderElectionDocument>.Update.Pipeline(pipeline), options, cancellationToken)
				.ConfigureAwait(false);
			if (result is null) { return default; }

			// The pipeline only names this candidate as holder together with an increment, so a granted claim
			// carries a strictly positive token; a non-positive value was written by something else.
			return result.CandidateId == _candidateId && result.FencingToken > 0
				? new ClaimOutcome(true, result.FencingToken, false)
				: new ClaimOutcome(false, 0, result.Exhausted);
		}
		catch (MongoCommandException ex) when (ex.Code == 11000)
		{
			// Duplicate key: another candidate won the concurrent upsert race.
			return default;
		}
	}

	/// <summary>Extends this tenure's own lease on the server clock; matches only the token this tenure holds.</summary>
	internal async Task<bool> RenewAsync(long fencingToken, CancellationToken cancellationToken)
	{
		var leaseMs = (long)TimeSpan.FromSeconds(_options.LeaseDurationSeconds).TotalMilliseconds;
		var renewStage = new BsonDocument("$set", new BsonDocument
		{
			["expiresAt"] = new BsonDocument("$add", new BsonArray { "$$NOW", leaseMs }), ["lastRenewedAt"] = "$$NOW"
		});
		PipelineDefinition<MongoDbLeaderElectionDocument, MongoDbLeaderElectionDocument> pipeline = new[] { renewStage };
		var result = await _collection
			.UpdateOneAsync(TenureFilter(fencingToken), Builders<MongoDbLeaderElectionDocument>.Update.Pipeline(pipeline), cancellationToken: cancellationToken)
			.ConfigureAwait(false);
		return result.MatchedCount > 0;
	}

	/// <summary>Expires this tenure's lease in place. The document, and so the fencing counter, is kept.</summary>
	internal async Task ReleaseAsync(long? fencingToken)
	{
		var update = Builders<MongoDbLeaderElectionDocument>.Update
			.Set(d => d.CandidateId, string.Empty)
			.Set(d => d.ExpiresAt, DateTime.UnixEpoch);
		_ = await _collection.UpdateOneAsync(TenureFilter(fencingToken), update).ConfigureAwait(false);
	}

	private FilterDefinition<MongoDbLeaderElectionDocument> TenureFilter(long? fencingToken)
	{
		var builder = Builders<MongoDbLeaderElectionDocument>.Filter;
		var filter = builder.Eq(d => d.ResourceName, _resourceName) & builder.Eq(d => d.CandidateId, _candidateId);
		return fencingToken is { } token ? filter & builder.Eq(d => d.FencingToken, token) : filter;
	}

	/// <summary>Reads the current lock holder, judged against the MongoDB server clock.</summary>
	internal async Task<string?> GetCurrentHolderAsync(CancellationToken cancellationToken)
	{
		var filter = Builders<MongoDbLeaderElectionDocument>.Filter.And(
			Builders<MongoDbLeaderElectionDocument>.Filter.Eq(d => d.ResourceName, _resourceName),
			new BsonDocument("$expr", new BsonDocument("$gte", new BsonArray { "$expiresAt", "$$NOW" })));
		var doc = await _collection.Find(filter).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
		return string.IsNullOrEmpty(doc?.CandidateId) ? null : doc.CandidateId;
	}

	internal readonly record struct ClaimOutcome(bool Granted, long FencingToken, bool Exhausted);
}
