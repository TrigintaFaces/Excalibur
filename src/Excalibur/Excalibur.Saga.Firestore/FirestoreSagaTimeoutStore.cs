// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Buffers.Text;
using System.Text;

using Excalibur.Dispatch;
using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Storage.Durable;

using Google.Cloud.Firestore;

using Grpc.Core;

namespace Excalibur.Saga.Firestore;

/// <summary>
/// Durable <see cref="ISagaTimeoutStore"/> for Google Cloud Firestore: one document per saga scope, every
/// write conditional on the document's server update time, leases judged by the server's read time.
/// </summary>
/// <remarks>
/// <para>
/// Firestore reports the server time at which every read was served. The store takes that as <c>now</c>
/// when it judges and stamps a lease, so no host clock takes part: a lease is at most one round trip
/// SHORTER than configured, never longer. A write lands only if the document's update time is still the one
/// that read observed, which is Firestore's own compare-and-swap.
/// </para>
/// <para>
/// Claim discovery compares lease expiries with the read time of the discovery query that precedes it, so
/// a host whose clock is wrong delays a takeover by at most that query's age and never causes one: the
/// decision is always re-made against the server time of the document read.
/// </para>
/// </remarks>
internal sealed class FirestoreSagaTimeoutStore : DurableSagaTimeoutStore
{
	private readonly CollectionReference _collection;

	public FirestoreSagaTimeoutStore(FirestoreDb db, FirestoreSagaOptions options, ITenantContext tenantContext)
		: base(tenantContext, Target(options), TimeSpan.FromSeconds(options?.TimeoutLeaseSeconds ?? 0))
	{
		ArgumentNullException.ThrowIfNull(db);
		_collection = db.Collection(options!.TimeoutCollectionName);
	}

	private static string Target(FirestoreSagaOptions? options)
	{
		ArgumentNullException.ThrowIfNull(options);
		ArgumentException.ThrowIfNullOrWhiteSpace(options.TimeoutCollectionName);
		ArgumentOutOfRangeException.ThrowIfLessThan(options.TimeoutLeaseSeconds, 1);
		return "firestore:" + options.ProjectId + "/" + options.TimeoutCollectionName;
	}

	/// <inheritdoc />
	protected override async Task<ScopeRead> ReadScopeAsync(string tenantId, string sagaKey, CancellationToken cancellationToken)
	{
		var snapshot = await _collection.Document(Id(tenantId, sagaKey)).GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
		var now = snapshot.ReadTime.ToDateTimeOffset();
		return snapshot.Exists
			? new ScopeRead(SagaTimeoutScopeJsonContext.Deserialize(snapshot.GetValue<string>("doc")), snapshot.UpdateTime, now)
			: new ScopeRead(null, null, now);
	}

	/// <inheritdoc />
	protected override async Task<bool> TryWriteScopeAsync(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index,
		object? expectedVersion, CancellationToken cancellationToken)
	{
		var reference = _collection.Document(Id(document.TenantId, document.SagaKey));
		try
		{
			if (expectedVersion is Timestamp updateTime)
			{
				_ = await reference.UpdateAsync(Fields(document, index, forUpdate: true), Precondition.LastUpdated(updateTime), cancellationToken)
					.ConfigureAwait(false);
			}
			else
			{
				_ = await reference.CreateAsync(Fields(document, index, forUpdate: false), cancellationToken).ConfigureAwait(false);
			}

			return true;
		}
		catch (RpcException error) when (error.StatusCode is StatusCode.FailedPrecondition or StatusCode.AlreadyExists or StatusCode.Aborted)
		{
			return false;
		}
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<(string TenantId, string SagaKey)>> FindClaimableAsync(DateTimeOffset asOf, int limit,
		CancellationToken cancellationToken)
	{
		var unclaimed = await _collection.WhereLessThanOrEqualTo("claimableDue", asOf.ToUnixTimeMilliseconds())
			.OrderBy("claimableDue").Limit(limit).GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

		// Lease expiries are compared with the server's own time, taken from the read that just completed.
		var serverNow = unclaimed.ReadTime.ToDateTimeOffset().ToUnixTimeMilliseconds();
		var expired = await _collection.WhereLessThanOrEqualTo("leaseExpiry", serverNow)
			.OrderBy("leaseExpiry").Limit(limit).GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

		var seen = new HashSet<string>(StringComparer.Ordinal);
		return unclaimed.Documents.Concat(expired.Documents)
			.Where(snapshot => seen.Add(snapshot.Id))
			.Select(snapshot => (snapshot.GetValue<string>("tenantId"), snapshot.GetValue<string>("sagaKey")))
			.ToArray();
	}

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindDueAsync(DateTimeOffset asOf, CancellationToken cancellationToken) =>
		Documents(await _collection.WhereLessThanOrEqualTo("minDue", asOf.ToUnixTimeMilliseconds())
			.GetSnapshotAsync(cancellationToken).ConfigureAwait(false));

	/// <inheritdoc />
	protected override async Task<IReadOnlyList<SagaTimeoutScopeDocument>> FindHeldAsync(string tenantId, string? sagaKey,
		CancellationToken cancellationToken)
	{
		// One equality filter on a field present only while something is held: served by the automatic
		// single-field index, so no composite index has to be deployed.
		var held = Documents(await _collection.WhereEqualTo("heldTenant", tenantId).GetSnapshotAsync(cancellationToken).ConfigureAwait(false));
		return sagaKey is null ? held : held.Where(document => document.SagaKey == sagaKey).ToArray();
	}

	/// <inheritdoc />
	protected override async ValueTask ValidateStorageAsync(CancellationToken cancellationToken) =>
		// Firestore creates collections on first write; a reachable database is the storage contract.
		_ = await _collection.Limit(1).GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

	private static IReadOnlyList<SagaTimeoutScopeDocument> Documents(QuerySnapshot snapshot) =>
		snapshot.Documents.Select(document => SagaTimeoutScopeJsonContext.Deserialize(document.GetValue<string>("doc"))).ToArray();

	private static Dictionary<string, object> Fields(SagaTimeoutScopeDocument document, SagaTimeoutScopeIndex index, bool forUpdate)
	{
		var fields = new Dictionary<string, object>
		{
			["tenantId"] = document.TenantId,
			["sagaKey"] = document.SagaKey,
			["heldCount"] = index.HeldCount,
			["doc"] = SagaTimeoutScopeJsonContext.SerializeToString(document),
		};

		// Absent rather than null, so a range query never matches a scope with nothing in that state.
		Optional(fields, "minDue", index.MinDue?.ToUnixTimeMilliseconds(), forUpdate);
		Optional(fields, "claimableDue", index.ClaimableDue?.ToUnixTimeMilliseconds(), forUpdate);
		Optional(fields, "leaseExpiry", index.LeaseExpiry?.ToUnixTimeMilliseconds(), forUpdate);
		if (index.HeldCount > 0) { fields["heldTenant"] = document.TenantId; }
		else if (forUpdate) { fields["heldTenant"] = FieldValue.Delete; }
		return fields;
	}

	private static void Optional(Dictionary<string, object> fields, string name, long? value, bool forUpdate)
	{
		if (value is { } present) { fields[name] = present; }
		else if (forUpdate) { fields[name] = FieldValue.Delete; }
	}

	private static string Id(string tenantId, string sagaKey) =>
		Base64Url.EncodeToString(Encoding.UTF8.GetBytes(tenantId)) + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(sagaKey));
}
