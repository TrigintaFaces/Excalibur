// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.AuditLogging;
using Excalibur.Compliance;

using Microsoft.Extensions.Time.Testing;

namespace Excalibur.AuditLogging.Tests;

/// <summary>
/// Pins that an annotation belonging to another actor counts toward neither a match nor a NOT-match.
/// </summary>
/// <remarks>
/// <para>
/// THE DEFECT THESE ARMS CLOSE. Two shipped implementations of one contract returned opposite answers for
/// the same state and the same query, with no decorator and no paging involved.
/// <c>SqlServerAuditAnnotationStore</c> has always carried an authorship term inside its existence
/// subquery — <c>Visibility = Shared OR ActorId = @CurrentActorId</c> — and this store carried none, so it
/// matched on any annotation regardless of who wrote it.
/// </para>
/// <para>
/// WHY THE NEGATIVE ARM IS THE ONE THAT MATTERS, and why no decorator could have reconciled this. A
/// post-hoc filter can only REMOVE an identifier, never restore one. An event whose only bookmark belongs
/// to another actor is invisible to the SQL store, so it reads as having NO bookmark and therefore MATCHES
/// <c>IsBookmarked = false</c>. This store saw the bookmark and excluded the event from that same arm.
/// Reconciling the two requires ADDING an identifier back, which is why the term has to be part of what
/// the query evaluates over rather than something applied afterwards.
/// </para>
/// <para>
/// The visibility split is what makes these arms possible: a bookmark is written Personal, a tag is
/// written Shared. So a bookmark is the per-actor case and a tag is the control proving the term is
/// <i>Shared OR mine</i> and not merely <i>mine</i>.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnAnnotationAnotherActorOwnsIsInvisibleToAQueryShould
{
	private const string Caller = "actor-1";
	private const string Stranger = "actor-2";
	private const string EventId = "evt-shared-across-actors";

	private readonly InMemoryAuditAnnotationStore _sut;
	private string _actor = Caller;

	public AnAnnotationAnotherActorOwnsIsInvisibleToAQueryShould()
	{
		var actorProvider = A.Fake<IAuditActorProvider>();
		_ = A.CallTo(() => actorProvider.GetCurrentActorIdAsync(A<CancellationToken>._))
			.ReturnsLazily(() => Task.FromResult(_actor));

		_sut = new InMemoryAuditAnnotationStore(
			TestScopeFactory.For(actorProvider: actorProvider),
			new FakeTimeProvider(new DateTimeOffset(2026, 4, 11, 12, 0, 0, TimeSpan.Zero)),
			TestTenantHosts.SingleTenantHost());
	}

	/// <summary>The negative arm: a stranger's bookmark must leave the event matching IsBookmarked=false.</summary>
	[Fact]
	public async Task MatchTheNotBookmarkedArmWhenTheOnlyBookmarkBelongsToAnotherActor()
	{
		_actor = Stranger;
		await _sut.BookmarkAsync(EventId, "the stranger's bookmark", CancellationToken.None);

		_actor = Caller;
		var ids = await _sut.QueryByAnnotationAsync(
			new AuditAnnotationQuery { IsBookmarked = false }, CancellationToken.None);

		ids.ShouldContain(
			EventId,
			"another actor's Personal bookmark is not visible to this caller, so from where they stand the "
			+ "event has no bookmark and must match the not-bookmarked arm. The SQL store has always "
			+ "answered this way because its authorship term sits inside the existence subquery; a "
			+ "post-filter cannot produce this answer at all, because reaching it means ADDING an "
			+ "identifier the inner evaluation had excluded.");
	}

	/// <summary>The positive arm's other half: it must not also appear as bookmarked.</summary>
	[Fact]
	public async Task NotMatchTheBookmarkedArmWhenTheOnlyBookmarkBelongsToAnotherActor()
	{
		_actor = Stranger;
		await _sut.BookmarkAsync(EventId, "the stranger's bookmark", CancellationToken.None);

		_actor = Caller;
		var ids = await _sut.QueryByAnnotationAsync(
			new AuditAnnotationQuery { IsBookmarked = true }, CancellationToken.None);

		ids.ShouldNotContain(
			EventId,
			"returning the event here would disclose through the SHAPE of the result set that somebody "
			+ "else bookmarked it, which is the disclosure the authorship term exists to prevent.");
	}

	/// <summary>LIVENESS: the caller's own bookmark is still their own.</summary>
	/// <remarks>
	/// Without this arm the safety arms above are satisfied by a term that hides EVERY bookmark from
	/// everybody, which would make the bookmarked arm permanently empty and read as correct enforcement.
	/// </remarks>
	[Fact]
	public async Task StillMatchTheBookmarkedArmForTheCallersOwnBookmark()
	{
		_actor = Caller;
		await _sut.BookmarkAsync(EventId, "my own bookmark", CancellationToken.None);

		var ids = await _sut.QueryByAnnotationAsync(
			new AuditAnnotationQuery { IsBookmarked = true }, CancellationToken.None);

		ids.ShouldContain(
			EventId,
			"a caller's own Personal annotation is readable by them, so the term is 'Shared OR mine' and "
			+ "not 'hide everything personal'.");
	}

	/// <summary>LIVENESS: a Shared annotation from a stranger is still visible.</summary>
	/// <remarks>
	/// This is the arm that fails if the term is narrowed from <i>Shared OR mine</i> to <i>mine</i>. A tag
	/// is written Shared, so a stranger's tag must remain queryable — narrowing here would silently hide
	/// every shared annotation in the store and, again, look like enforcement.
	/// </remarks>
	[Fact]
	public async Task StillMatchASharedAnnotationWrittenByAnotherActor()
	{
		_actor = Stranger;
		await _sut.TagAsync(EventId, ["retention-review"], CancellationToken.None);

		_actor = Caller;
		var ids = await _sut.QueryByAnnotationAsync(
			new AuditAnnotationQuery { Tags = ["retention-review"] }, CancellationToken.None);

		ids.ShouldContain(
			EventId,
			"a tag is written with Shared visibility, so it is readable by every actor in the tenant. "
			+ "Hiding it would make the authorship term a per-actor partition of the audit trail, which is "
			+ "not what either store does and not what an auditor can work with.");
	}
}
