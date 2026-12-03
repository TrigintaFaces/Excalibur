// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using MongoDB.Driver;
namespace Excalibur.LeaderElection.MongoDB;
internal static class MongoDbLeaderElectionSchema
{
	/// <summary>The TTL index earlier versions created; it would delete an expired lock document and its counter.</summary>
	internal const string LegacyTtlIndexName = "ttl_expiresAt";

	/// <summary>Suffix of the separate counter collection earlier versions minted fencing tokens from.</summary>
	internal const string LegacyCounterCollectionSuffix = "_fencing";

	/// <summary>
	/// Prepares the lock collection for a resource before the first acquisition.
	/// </summary>
	/// <remarks>
	/// The lock document carries the resource's fencing counter, so it must outlive its lease: the TTL index
	/// earlier versions created is dropped, because it would delete an expired document and reset the counter.
	/// The counter is then raised to at least the value earlier versions minted from their separate counter
	/// collection, so a token issued after an upgrade is never below one a protected resource already recorded.
	/// Both steps are idempotent and monotonic, so concurrent candidates may run them.
	/// </remarks>
	internal static async Task EnsureSchemaAsync(
		IMongoClient client,
		MongoDbLeaderElectionOptions options,
		IMongoCollection<MongoDbLeaderElectionDocument> collection,
		string resourceName,
		CancellationToken cancellationToken)
	{
		try
		{
			await collection.Indexes.DropOneAsync(LegacyTtlIndexName, cancellationToken).ConfigureAwait(false);
		}
		catch (MongoCommandException)
		{
			// The index does not exist (or the namespace does not yet exist): nothing to drop.
		}

		var legacy = client.GetDatabase(options.DatabaseName)
			.GetCollection<MongoDbFencingTokenProvider.LegacyCounterDocument>(options.CollectionName + LegacyCounterCollectionSuffix)
			.WithReadPreference(ReadPreference.Primary);
		var counter = await legacy
			.Find(Builders<MongoDbFencingTokenProvider.LegacyCounterDocument>.Filter.Eq(d => d.ResourceId, resourceName))
			.FirstOrDefaultAsync(cancellationToken)
			.ConfigureAwait(false);
		if (counter is not { Seq: > 0L })
		{
			return;
		}

		var filter = Builders<MongoDbLeaderElectionDocument>.Filter.Eq(d => d.ResourceName, resourceName);
		var raise = Builders<MongoDbLeaderElectionDocument>.Update.Max(d => d.FencingToken, counter.Seq);
		try
		{
			_ = await collection.UpdateOneAsync(filter, raise, new UpdateOptions { IsUpsert = true }, cancellationToken).ConfigureAwait(false);
		}
		catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
		{
			// A concurrent upsert created the document first; it now exists, so raise it in place.
			_ = await collection.UpdateOneAsync(filter, raise, cancellationToken: cancellationToken).ConfigureAwait(false);
		}
	}
}
