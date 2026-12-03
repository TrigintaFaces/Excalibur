// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.LeaderElection.Fencing;

using Microsoft.Extensions.Options;

using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Excalibur.LeaderElection.MongoDB;

/// <summary>
/// MongoDB-backed <see cref="IFencingTokenProvider"/> that reads the fencing counter carried on the leader
/// election's lock document.
/// </summary>
/// <remarks>
/// <para>
/// The provider does not mint. The MongoDB election advances the counter inside the same atomic
/// <c>findOneAndUpdate</c> that grants a claim, so the token is assigned by the step that begins the tenure and
/// token order equals tenure order. A separate mint, run after the claim, could land after a later candidate's
/// and push the high-water mark past the current holder's token.
/// </para>
/// <para>
/// Validation is fail-closed against the current high-water mark: a token is accepted only when it is at or
/// above the stored value, so a superseded leader's lower token is refused. A lock document that exists but
/// carries no counter, or a counter of zero, is reported as no token and refuses every token.
/// </para>
/// <para>
/// Reads go to the primary with linearizable read concern, bounded by
/// <see cref="MongoDbLeaderElectionOptions.TimeoutInSeconds"/>, so a lagging secondary is never consulted.
/// </para>
/// </remarks>
internal sealed class MongoDbFencingTokenProvider : IFencingTokenProvider
{
	private readonly IMongoCollection<MongoDbLeaderElectionDocument> _locks;
	private readonly TimeSpan _readTimeout;

	/// <summary>
	/// Initializes a new instance of the <see cref="MongoDbFencingTokenProvider"/> class.
	/// </summary>
	/// <param name="client">The MongoDB client (same cluster as the leader election).</param>
	/// <param name="options">The MongoDB leader election options (database/collection naming).</param>
	public MongoDbFencingTokenProvider(IMongoClient client, IOptions<MongoDbLeaderElectionOptions> options)
	{
		ArgumentNullException.ThrowIfNull(client);
		ArgumentNullException.ThrowIfNull(options);

		var value = options.Value;
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value.TimeoutInSeconds);
		_locks = client.GetDatabase(value.DatabaseName)
			.GetCollection<MongoDbLeaderElectionDocument>(value.CollectionName)
			.WithReadPreference(ReadPreference.Primary)
			.WithReadConcern(ReadConcern.Linearizable);
		_readTimeout = TimeSpan.FromSeconds(value.TimeoutInSeconds);
	}

	/// <inheritdoc />
	public async ValueTask<long?> GetTokenAsync(string resourceId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

		var filter = Builders<MongoDbLeaderElectionDocument>.Filter.Eq(d => d.ResourceName, resourceId);
		var document = await _locks.Find(filter, new FindOptions { MaxTime = _readTimeout })
			.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

		// No document, or a document whose counter was never advanced, means no token was ever issued. A stored
		// zero is not a mark: validation is a high-water comparison, so a mark reported as zero would admit every
		// non-negative token presented against it.
		return document is { FencingToken: > 0L } ? document.FencingToken : null;
	}

	/// <inheritdoc />
	public async ValueTask<bool> ValidateTokenAsync(string resourceId, long token, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);

		var current = await GetTokenAsync(resourceId, cancellationToken).ConfigureAwait(false);
		return current.HasValue && token >= current.Value;
	}

	/// <summary>
	/// Per-resource counter document written by earlier versions, which minted tokens from a separate
	/// collection. Read only to seed the lock document's counter on upgrade.
	/// </summary>
	internal sealed class LegacyCounterDocument
	{
		/// <summary>Gets or sets the protected resource identifier (document id).</summary>
		[BsonId]
		public string ResourceId { get; set; } = string.Empty;

		/// <summary>Gets or sets the last token minted from this counter.</summary>
		public long Seq { get; set; }
	}
}
