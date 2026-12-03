// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Excalibur.LeaderElection.MongoDB;

/// <summary>
/// MongoDB document representing a leader election lock.
/// </summary>
/// <remarks>
/// Uses the resource name as the document ID. The document is never deleted: it carries the resource's
/// fencing counter, so releasing leadership expires it in place instead.
/// </remarks>
internal sealed class MongoDbLeaderElectionDocument
{
	/// <summary>
	/// Gets or sets the resource name (used as document ID).
	/// </summary>
	[BsonId]
	public string ResourceName { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets the candidate ID that holds the lease.
	/// </summary>
	[BsonElement("candidateId")]
	public string CandidateId { get; set; } = string.Empty;

	/// <summary>
	/// Gets or sets when the lease was acquired.
	/// </summary>
	[BsonElement("acquiredAt")]
	[BsonRepresentation(BsonType.DateTime)]
	public DateTime AcquiredAt { get; set; }

	/// <summary>
	/// Gets or sets when the lease expires.
	/// </summary>
	[BsonElement("expiresAt")]
	[BsonRepresentation(BsonType.DateTime)]
	public DateTime ExpiresAt { get; set; }

	/// <summary>
	/// Gets or sets when the lease was last renewed.
	/// </summary>
	[BsonElement("lastRenewedAt")]
	[BsonRepresentation(BsonType.DateTime)]
	public DateTime LastRenewedAt { get; set; }

	/// <summary>
	/// Gets or sets the store-arbitrated fencing token for this lock's current holder.
	/// </summary>
	/// <remarks>
	/// Strictly increases on every acquisition, in the same server-side document write that grants the claim;
	/// unchanged when the holder renews its own lease. Starts at 1 on first acquisition.
	/// </remarks>
	[BsonElement("fencingToken")]
	public long FencingToken { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether the last acquisition attempt was eligible but refused because the
	/// fencing counter is at <see cref="long.MaxValue"/>.
	/// </summary>
	[BsonElement("exhausted")]
	public bool Exhausted { get; set; }
}
