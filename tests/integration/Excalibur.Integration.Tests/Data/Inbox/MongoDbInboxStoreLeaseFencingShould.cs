// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Inbox.MongoDB;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

using Tests.Shared.Infrastructure;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// Real-MongoDB lock for the <b>fenced</b> half of the lease protocol: a caller whose lease has lapsed must
/// not be able to finalize the record of the caller that replaced it.
/// </summary>
/// <remarks>
/// Exercises real document writes: the server owns lease deadlines, while a separate random term fences
/// failure. Equal deadlines, re-admission and deletion/recreation must never revive a prior owner's authority.
/// </remarks>
[Collection(MongoDbInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "MongoDb")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Integration")]
public sealed class MongoDbInboxStoreLeaseFencingShould : IClassFixture<MongoDbInboxStoreContainerFixture>
{
	private static readonly TimeSpan ShortLease = TimeSpan.FromMilliseconds(750);
	private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan ReclaimDeadline = TimeSpan.FromSeconds(30);

	private readonly MongoDbInboxStoreContainerFixture _fixture;

	public MongoDbInboxStoreLeaseFencingShould(MongoDbInboxStoreContainerFixture fixture) =>
		_fixture = fixture;

	/// <summary>
	/// Drives the two-caller lapse against the real store: A acquires under a short lease, the lease runs
	/// out on the SERVER clock, B reclaims. Returns both terms.
	/// </summary>
	private async Task<(MongoDbInboxStore Store, string MessageId, string HandlerType, LeaseToken TermA, LeaseToken TermB)>
		LapsedReclaimAsync()
	{
		var store = CreateStore();
		var messageId = $"msg-{Guid.NewGuid():N}";
		var handlerType = $"handler-{Guid.NewGuid():N}";
		var ct = CancellationToken.None;

		var termA = (await store.TryAcquireLeaseAsync(messageId, handlerType, ShortLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull("the first caller must be admitted on a key the store has never seen");

		LeaseToken? reclaimed = null;
		var deadline = DateTime.UtcNow + ReclaimDeadline;

		while (DateTime.UtcNow < deadline)
		{
			reclaimed = await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false);

			if (reclaimed is not null)
			{
				break;
			}

			await Task.Delay(50, ct).ConfigureAwait(false);
		}

		var termB = reclaimed.ShouldNotBeNull(
			"an expired lease MUST be reclaimable, or a dead processor would block the message forever");

		return (store, messageId, handlerType, termA, termB);
	}

	// LIVENESS (headline) — the lapsed caller's completion is recorded: its effects have happened.
	[Fact]
	public async Task RecordTheProcessedMarkFromALapsedHolder()
	{
		var (store, messageId, handlerType, termA, _) = await LapsedReclaimAsync().ConfigureAwait(false);
		var ct = CancellationToken.None;

		// The handler's effects happened whoever holds the lease now, so A's completion is recorded.
		(await store.CompleteAsync(messageId, handlerType, termA, ct).ConfigureAwait(false)).ShouldBeTrue(
			"a lapsed holder's completion must still record the processed mark");

		(await store.IsProcessedAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldBeTrue();

		var entry = await store.GetEntryAsync(messageId, handlerType, ct).ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.Status.ShouldBe(InboxStatus.Processed, "the processed mark is recorded by whoever finishes");
	}

	// SAFETY — the failure path, which is the one that would resurrect a terminal entry.
	[Fact]
	public async Task RefuseToFailUnderALapsedTerm()
	{
		var (store, messageId, handlerType, termA, _) = await LapsedReclaimAsync().ConfigureAwait(false);
		var ct = CancellationToken.None;

		(await store.FailAsync(messageId, handlerType, termA, "A threw after losing its lease", ct).ConfigureAwait(false))
			.ShouldBeFalse("A's lease had lapsed, so its failure must not be recorded against B's entry");

		var entry = await store.GetEntryAsync(messageId, handlerType, ct).ConfigureAwait(false);
		entry.ShouldNotBeNull();
		entry.Status.ShouldBe(InboxStatus.Processing, "B is still processing; A must not have marked it Failed");
	}

	// LIVENESS — the fence must not block the caller it belongs to. This is the arm that catches a term
	// lost or gained in the round trip between the BSON date and its Unix-millisecond encoding.
	[Fact]
	public async Task CompleteUnderALiveTerm()
	{
		var store = CreateStore();
		var messageId = $"msg-{Guid.NewGuid():N}";
		var handlerType = $"handler-{Guid.NewGuid():N}";
		var ct = CancellationToken.None;

		var term = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull();

		(await store.CompleteAsync(messageId, handlerType, term, ct).ConfigureAwait(false)).ShouldBeTrue(
			"the holder of a live term must be able to finalize — if this is RED the term does not survive "
			+ "the round-trip through the BSON date and every finalization fails closed");

		(await store.IsProcessedAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	// LIVENESS — the failure path, and the term being cleared so a redelivery is immediately re-admittable.
	[Fact]
	public async Task FailUnderALiveTermAndLeaveTheEntryReAdmittable()
	{
		var store = CreateStore();
		var messageId = $"msg-{Guid.NewGuid():N}";
		var handlerType = $"handler-{Guid.NewGuid():N}";
		var ct = CancellationToken.None;

		var term = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull();

		(await store.FailAsync(messageId, handlerType, term, "handler failed", ct).ConfigureAwait(false)).ShouldBeTrue(
			"the holder of a live term must be able to record its own failure");

		(await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false))
			.ShouldNotBeNull("a Failed entry carries no holder, so a redelivery must be admitted immediately");
	}

	// LIVENESS — the arm that catches a fence which simply refuses everything.
	[Fact]
	public async Task StillLetTheReclaimingCallerFinalizeAfterTheLapsedOneIsRefused()
	{
		var (store, messageId, handlerType, termA, termB) = await LapsedReclaimAsync().ConfigureAwait(false);
		var ct = CancellationToken.None;

		(await store.FailAsync(messageId, handlerType, termA, "A failed after losing its lease", ct).ConfigureAwait(false)).ShouldBeFalse();

		(await store.CompleteAsync(messageId, handlerType, termB, ct).ConfigureAwait(false)).ShouldBeTrue(
			"the live holder must still finalize after the lapsed caller was fenced out");
		(await store.IsProcessedAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	[Fact]
	public async Task IssueADifferentTermToTheReclaimingCaller()
	{
		var (_, _, _, termA, termB) = await LapsedReclaimAsync().ConfigureAwait(false);
		termB.ShouldNotBe(termA, "a successor must never reuse its predecessor's ownership identity");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task RejectOldOwnerWhenARecreatedOrReadmittedEntryHasTheSameDeadline(bool recreate)
	{
		var store = CreateStore();
		var messageId = $"same-deadline-{Guid.NewGuid():N}";
		const string handlerType = "handler";
		var ct = CancellationToken.None;
		var first = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		var collection = RawCollection();
		var filter = Builders<BsonDocument>.Filter.Eq("messageId", messageId);
		var original = await collection.Find(filter).SingleAsync(ct).ConfigureAwait(false);
		if (recreate)
		{
			_ = await collection.DeleteOneAsync(filter, ct).ConfigureAwait(false);
		}
		else
		{
			(await store.FailAsync(messageId, handlerType, first, "first failure", ct).ConfigureAwait(false)).ShouldBeTrue();
		}

		var second = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		// Hold the durable deadline equal across ownership generations, as clock rollback or a shorter
		// replacement duration can do. The fence must depend on identity even with this equal deadline.
		_ = await collection.UpdateOneAsync(filter,
			Builders<BsonDocument>.Update.Set("leaseExpiresAt", original["leaseExpiresAt"]), cancellationToken: ct).ConfigureAwait(false);
		(await store.FailAsync(messageId, handlerType, first, "stale failure", ct).ConfigureAwait(false)).ShouldBeFalse();
		(await store.FailAsync(messageId, handlerType, second, "current failure", ct).ConfigureAwait(false)).ShouldBeTrue();
		(await store.GetEntryAsync(messageId, handlerType, ct).ConfigureAwait(false)).ShouldNotBeNull().RetryCount.ShouldBe(recreate ? 1 : 2);
	}

	[Fact]
	public async Task HonorLegacyDeadlineWithoutAllowingItToAuthorizeFailure()
	{
		var store = CreateStore();
		var messageId = $"legacy-term-{Guid.NewGuid():N}";
		const string handlerType = "handler";
		var ct = CancellationToken.None;
		var first = (await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldNotBeNull();
		var collection = RawCollection();
		var filter = Builders<BsonDocument>.Filter.Eq("messageId", messageId);
		_ = await collection.UpdateOneAsync(filter, Builders<BsonDocument>.Update.Unset("leaseToken"), cancellationToken: ct).ConfigureAwait(false);
		(await store.TryAcquireLeaseAsync(messageId, handlerType, LongLease, ct).ConfigureAwait(false)).ShouldBeNull();
		(await store.FailAsync(messageId, handlerType, first, "missing identity", ct).ConfigureAwait(false)).ShouldBeFalse();
		(await store.FailRetryAsync(messageId, handlerType, new InboxRetryLease(default, 0), "default identity", null, ct)
			.ConfigureAwait(false)).ShouldBeFalse("a missing durable token is not ownership by default(LeaseToken)");
		_ = await collection.UpdateOneAsync(filter,
			Builders<BsonDocument>.Update.Set("leaseExpiresAt", new BsonDateTime(DateTime.UtcNow.AddMinutes(-1))), cancellationToken: ct).ConfigureAwait(false);
		var next = (await store.TryAcquireRetryLeaseAsync(messageId, handlerType, LongLease, 3, DateTimeOffset.UtcNow, ct).ConfigureAwait(false)).ShouldNotBeNull();
		(await store.FailRetryAsync(messageId, handlerType, next, "new identity", null, ct).ConfigureAwait(false)).ShouldBeTrue();
	}

	private IMongoCollection<BsonDocument> RawCollection() => new MongoClient(_fixture.ConnectionString)
		.GetDatabase(_fixture.DatabaseName).GetCollection<BsonDocument>("inbox_lease_fencing_test");

	private MongoDbInboxStore CreateStore()
	{
		_fixture.DockerAvailable.ShouldBeTrue(
			"MongoDB container must be available — the real-infra fencing lock is never skipped.");

		var options = Options.Create(new MongoDbInboxOptions
		{
			ConnectionString = _fixture.ConnectionString,
			DatabaseName = _fixture.DatabaseName,
			CollectionName = "inbox_lease_fencing_test",
		});

		return new MongoDbInboxStore(options, NullLogger<MongoDbInboxStore>.Instance, SingleTenantTestContext.Instance);
	}
}
