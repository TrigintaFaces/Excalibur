// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Compliance;
using Excalibur.Dispatch;

using Microsoft.Extensions.DependencyInjection;

namespace Excalibur.AuditLogging;

/// <summary>
/// In-memory implementation of <see cref="IAuditAnnotationStore"/> for testing and development.
/// </summary>
/// <remarks>
/// <para>
/// This implementation is NOT suitable for production use:
/// - Annotations are not persisted across application restarts
/// - Memory grows unbounded
/// - No multi-instance support
/// </para>
/// <para>For production, use a persistent store implementation (SQL Server, etc.).</para>
/// </remarks>
internal sealed class InMemoryAuditAnnotationStore : IAuditAnnotationStore
{
	private readonly ConcurrentDictionary<(string TenantId, string EventId), List<AuditAnnotation>> _annotationsByEvent = new();
	private readonly IServiceScopeFactory _scopeFactory;
	private readonly TimeProvider _timeProvider;
	private readonly ITenantContext _tenantContext;
	/// <summary>
	/// Gets the tenant term this store runs under, resolved in one place so every statement it builds binds
	/// the same value. The context is a required dependency, so the term is decided identically on every
	/// path: the store cannot resolve one partition on write and a different one on read.
	/// </summary>
	private KeyedTenantPartition CurrentTenantPartition =>
		KeyedTenantPartition.FromContext(_tenantContext);


	/// <summary>
	/// Initializes a new instance of the <see cref="InMemoryAuditAnnotationStore"/> class.
	/// </summary>
	/// <param name="scopeFactory">
	/// The factory this store opens a scope from on every operation, to resolve the caller's identity.
	/// It is not a constructor-injected provider: this store is a singleton, and the identity it resolves
	/// is stamped onto each annotation as its author.
	/// </param>
	/// <param name="timeProvider">Provider for timestamps.</param>
	/// <param name="tenantContext">
	/// The ambient tenant context. Required: this store partitions rows by tenant, and it resolves that
	/// partition from here, so there is no state in which the partition is undecided. A single-tenant host
	/// receives the framework default context and operates as the one canonical tenant.
	/// </param>
	public InMemoryAuditAnnotationStore(
		IServiceScopeFactory scopeFactory,
		TimeProvider timeProvider,
		ITenantContext tenantContext)
	{
		_scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
		_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
		ArgumentNullException.ThrowIfNull(tenantContext);
		_tenantContext = tenantContext;
	}

	/// <summary>
	/// Resolves the identity of the caller performing the current operation, from a scope opened for that
	/// operation.
	/// </summary>
	/// <remarks>
	/// The provider is never held in a field. This store is a singleton, so a provider captured at
	/// construction answers for one caller for the life of the process -- and the value it returns is
	/// stamped onto the annotation as its author, so every annotation the process ever wrote would be
	/// attributed to whoever happened to be first. A provider that reads ambient state (claims, an
	/// <c>IHttpContextAccessor</c>, an async-local) resolves correctly from the scope opened here, because
	/// that state flows with the call rather than with the container scope.
	/// </remarks>
	private async Task<string> GetCurrentActorIdAsync(CancellationToken cancellationToken)
	{
		await using var scope = _scopeFactory.CreateAsyncScope();

		return await scope.ServiceProvider
			.GetRequiredService<IAuditActorProvider>()
			.GetCurrentActorIdAsync(cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>
	/// Resolves the tenant term every read and write is confined to.
	/// </summary>
	/// <remarks>
	/// Taken from ambient context, never from a caller argument, and resolved through the same seam as the
	/// persistent sibling so both stores partition on identical terms. The term is always concrete — a host
	/// without multi-tenancy resolves the reserved untenanted partition rather than a null that would key
	/// every tenant's annotations together.
	/// </remarks>
	private string CurrentTenantTerm =>
		CurrentTenantPartition.TenantId;

	/// <summary>
	/// Composes the storage key. The tenant term is part of the KEY rather than a filter applied after
	/// lookup: a tenant-blind read is then not something a caller can express, because there is no key
	/// that reaches another tenant's list.
	/// </summary>
	/// <param name="eventId">The annotated event identifier.</param>
	/// <returns>The tenant-qualified key for that event.</returns>
	private (string TenantId, string EventId) KeyFor(string eventId) => (CurrentTenantTerm, eventId);

	/// <inheritdoc />
	public async Task TagAsync(string eventId, IReadOnlyList<string> tags, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
		ArgumentNullException.ThrowIfNull(tags);
		cancellationToken.ThrowIfCancellationRequested();

		var actorId = await GetCurrentActorIdAsync(cancellationToken).ConfigureAwait(false);
		var now = _timeProvider.GetUtcNow();
		var annotations = _annotationsByEvent.GetOrAdd(KeyFor(eventId), _ => []);

		lock (annotations)
		{
			var existingTags = annotations
				.Where(a => a.Type == AuditAnnotationType.Tag)
				.Select(a => a.Content)
				.ToHashSet(StringComparer.Ordinal);

			foreach (var tag in tags)
			{
				if (string.IsNullOrWhiteSpace(tag) || existingTags.Contains(tag))
				{
					continue;
				}

				annotations.Add(new AuditAnnotation
				{
					Id = Guid.NewGuid().ToString("N"),
					EventId = eventId,
					Type = AuditAnnotationType.Tag,
					Content = tag,
					ActorId = actorId,
					CreatedAt = now,
					Visibility = AuditAnnotationVisibility.Shared
				});

				existingTags.Add(tag);
			}
		}
	}

	/// <inheritdoc />
	public async Task BookmarkAsync(string eventId, string? label, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
		cancellationToken.ThrowIfCancellationRequested();

		var actorId = await GetCurrentActorIdAsync(cancellationToken).ConfigureAwait(false);
		var now = _timeProvider.GetUtcNow();
		var annotations = _annotationsByEvent.GetOrAdd(KeyFor(eventId), _ => []);

		lock (annotations)
		{
			// Remove existing bookmark for this actor (replace semantics)
			annotations.RemoveAll(a =>
				a.Type == AuditAnnotationType.Bookmark &&
				string.Equals(a.ActorId, actorId, StringComparison.Ordinal));

			annotations.Add(new AuditAnnotation
			{
				Id = Guid.NewGuid().ToString("N"),
				EventId = eventId,
				Type = AuditAnnotationType.Bookmark,
				Content = label ?? string.Empty,
				ActorId = actorId,
				CreatedAt = now,
				Visibility = AuditAnnotationVisibility.Personal
			});
		}
	}

	/// <inheritdoc />
	public async Task RemoveBookmarkAsync(string eventId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
		cancellationToken.ThrowIfCancellationRequested();

		var actorId = await GetCurrentActorIdAsync(cancellationToken).ConfigureAwait(false);

		if (!_annotationsByEvent.TryGetValue(KeyFor(eventId), out var annotations))
		{
			return;
		}

		lock (annotations)
		{
			annotations.RemoveAll(a =>
				a.Type == AuditAnnotationType.Bookmark &&
				string.Equals(a.ActorId, actorId, StringComparison.Ordinal));
		}
	}

	/// <inheritdoc />
	public async Task<AuditAnnotationId> AnnotateAsync(string eventId, string note, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
		ArgumentException.ThrowIfNullOrWhiteSpace(note);
		cancellationToken.ThrowIfCancellationRequested();

		var actorId = await GetCurrentActorIdAsync(cancellationToken).ConfigureAwait(false);
		var now = _timeProvider.GetUtcNow();
		var id = Guid.NewGuid().ToString("N");
		var annotations = _annotationsByEvent.GetOrAdd(KeyFor(eventId), _ => []);

		lock (annotations)
		{
			annotations.Add(new AuditAnnotation
			{
				Id = id,
				EventId = eventId,
				Type = AuditAnnotationType.Note,
				Content = note,
				ActorId = actorId,
				CreatedAt = now,
				Visibility = AuditAnnotationVisibility.Shared
			});
		}

		return new AuditAnnotationId(id);
	}

	/// <inheritdoc />
	public Task<AuditAnnotations> GetAnnotationsAsync(string eventId, CancellationToken cancellationToken)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
		cancellationToken.ThrowIfCancellationRequested();

		if (!_annotationsByEvent.TryGetValue(KeyFor(eventId), out var annotations))
		{
			return Task.FromResult(new AuditAnnotations(eventId, [], [], []));
		}

		List<string> tags;
		List<AuditAnnotation> bookmarks;
		List<AuditAnnotation> notes;

		lock (annotations)
		{
			tags = annotations
				.Where(a => a.Type == AuditAnnotationType.Tag)
				.Select(a => a.Content)
				.Distinct(StringComparer.Ordinal)
				.ToList();

			bookmarks = annotations
				.Where(a => a.Type == AuditAnnotationType.Bookmark)
				.ToList();

			notes = annotations
				.Where(a => a.Type == AuditAnnotationType.Note)
				.ToList();
		}

		return Task.FromResult(new AuditAnnotations(eventId, tags, bookmarks, notes));
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<string>> QueryByAnnotationAsync(AuditAnnotationQuery query, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(query);
		cancellationToken.ThrowIfCancellationRequested();

		// THE AUTHORSHIP TERM, AND IT BELONGS HERE RATHER THAN IN A DECORATOR. An annotation counts toward
		// a match -- and toward a NOT-match -- only when it is Shared or was written by this caller. The SQL
		// sibling has always applied it inside its existence subquery (SqlServerAuditAnnotationStore.cs:437)
		// and this store applied nothing, so the two returned OPPOSITE answers for the same state and the
		// same query, with no decorator and no paging involved.
		// 
		// The HasBookmark=false arm is why no post-filter can reconcile them, and the SQL store says it in
		// its own words: a post-hoc row filter can only REMOVE an identifier, never restore one. An event
		// whose only bookmark belongs to another actor is invisible to that store, so it reads as having NO
		// bookmark and MATCHES HasBookmark=false. This store saw the bookmark and excluded the event from
		// that same arm. Reconciling requires ADDING an identifier back, which no filter can do -- so the
		// term has to be part of what the query evaluates over, which is what this is.
		var currentActorId = await GetCurrentActorIdAsync(cancellationToken).ConfigureAwait(false);

		var matchingEventIds = new List<string>();
		var tenantId = CurrentTenantTerm;

		foreach (var (key, annotations) in _annotationsByEvent)
		{
			// The tenant term is compared before the query is even evaluated. This is the site the defect
			// lived at: the loop walked every key in the store and returned any event whose annotations
			// matched, so a caller received other tenants' event identifiers without asking for them and
			// with nothing in the call to suggest it had happened. Ordinal, because tenant terms are
			// case-sensitive everywhere else in this framework and a looser comparison here would silently
			// merge two distinct tenants.
			if (!string.Equals(key.TenantId, tenantId, StringComparison.Ordinal))
			{
				continue;
			}

			List<AuditAnnotation> snapshot;
			lock (annotations)
			{
				snapshot = [.. annotations];
			}

			// Narrowed BEFORE the query is evaluated, never after. Evaluating over the full set and then
			// dropping identifiers gives a different answer on every negative arm.
			var readable = snapshot
				.Where(a => a.Visibility == AuditAnnotationVisibility.Shared
					|| string.Equals(a.ActorId, currentActorId, StringComparison.Ordinal))
				.ToList();

			if (!MatchesQuery(readable, query))
			{
				continue;
			}

			matchingEventIds.Add(key.EventId);
		}

		// ORDERED BEFORE IT IS PAGED, and the order is part of the contract rather than a tidiness choice.
		// matchingEventIds is accumulated by walking _annotationsByEvent, and a ConcurrentDictionary
		// enumeration has NO defined order -- so paging it directly could return the same identifier on
		// two pages and omit another WITH NO MUTATION AT ALL. That is strictly worse than the offset
		// hazard this store shares with its SQL sibling: an offset only misbehaves when a row is inserted
		// or deleted below the cursor, whereas an undefined order misbehaves on a completely quiet store.
		// It also broke conformance parity, which is the part a consumer feels: SqlServerAuditAnnotationStore
		// orders by event id before paging, so a consumer who developed against this store and deployed
		// against SQL Server got different enumeration semantics out of one contract.
		//
		// Ordinal to match how identifiers and tenant terms are compared everywhere else here. Note this
		// is NOT byte-identical to the SQL sibling in every deployment: that store's ORDER BY runs under
		// the column's collation, which is case-insensitive by default, so the two agree on any
		// identifier set that does not differ only by case. Agreeing on a STABLE TOTAL ORDER is the
		// property paging needs; agreeing on the same one is a stronger claim and is not made here.
		IReadOnlyList<string> result = matchingEventIds
			.OrderBy(static id => id, StringComparer.Ordinal)
			.Skip(query.Skip)
			.Take(query.MaxResults)
			.ToList();

		return result;
	}

	/// <summary>
	/// Clears all annotations from the store. For testing purposes only.
	/// </summary>
	internal void Clear()
	{
		_annotationsByEvent.Clear();
	}

	/// <summary>
	/// Gets the total count of annotated events in the store.
	/// </summary>
	internal int AnnotatedEventCount => _annotationsByEvent.Count;

	private static bool MatchesQuery(List<AuditAnnotation> annotations, AuditAnnotationQuery query)
	{
		if (query.Tags is { Count: > 0 })
		{
			var eventTags = annotations
				.Where(a => a.Type == AuditAnnotationType.Tag)
				.Select(a => a.Content)
				.ToHashSet(StringComparer.Ordinal);

			if (!query.Tags.Any(t => eventTags.Contains(t)))
			{
				return false;
			}
		}

		if (query.IsBookmarked == true)
		{
			if (!annotations.Any(a => a.Type == AuditAnnotationType.Bookmark))
			{
				return false;
			}
		}
		else if (query.IsBookmarked == false)
		{
			if (annotations.Any(a => a.Type == AuditAnnotationType.Bookmark))
			{
				return false;
			}
		}

		if (query.HasNotes == true)
		{
			if (!annotations.Any(a => a.Type == AuditAnnotationType.Note))
			{
				return false;
			}
		}
		else if (query.HasNotes == false)
		{
			if (annotations.Any(a => a.Type == AuditAnnotationType.Note))
			{
				return false;
			}
		}

		if (!string.IsNullOrEmpty(query.ActorId))
		{
			if (!annotations.Any(a => string.Equals(a.ActorId, query.ActorId, StringComparison.Ordinal)))
			{
				return false;
			}
		}

		if (query.Since.HasValue)
		{
			if (!annotations.Any(a => a.CreatedAt >= query.Since.Value))
			{
				return false;
			}
		}

		return true;
	}
}
