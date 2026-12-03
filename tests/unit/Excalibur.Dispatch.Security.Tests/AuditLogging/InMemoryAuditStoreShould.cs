// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.AuditLogging;

namespace Excalibur.Dispatch.Security.Tests.AuditLogging;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Compliance)]
[UnitTest]
public sealed class InMemoryAuditStoreShould : IDisposable
{
	private readonly InMemoryAuditStore _store;
	private bool _disposed;

	public InMemoryAuditStoreShould()
	{
		_store = AuditStoreTenantScope.Untenanted();
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		_store.Clear();
		_store.Dispose();
	}

	/// <summary>
	/// Builds a store whose reads are confined to <paramref name="tenantId"/> by AMBIENT context.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The store partitions <b>writes</b> by <c>auditEvent.TenantId</c> but resolves <b>reads</b> from
	/// ambient context, deliberately never consulting <c>AuditQuery.TenantId</c> — a caller must not be
	/// able to widen a read by omitting the field, nor redirect it by naming another tenant. So one store
	/// can hold several tenants' events while a scoped read sees exactly one partition, which is what these
	/// arms assert.
	/// </para>
	/// <para>
	/// Arms here previously passed the tenant as <c>new AuditQuery { TenantId = … }</c> and expected it to
	/// filter. That is the seam the store removed to close a cross-tenant read, so those arms were asserting
	/// a contract the fix deleted — they had to move to ambient scoping rather than be relaxed to pass.
	/// </para>
	/// </remarks>
	private static InMemoryAuditStore StoreScopedTo(string tenantId) =>
		AuditStoreTenantScope.ScopedTo(tenantId);

	#region StoreAsync Tests

	[Fact]
	public async Task StoreAsync_AssignsHashAndSequenceNumber()
	{
		// Arrange
		var auditEvent = CreateTestAuditEvent("event-1");

		// Act
		var result = await _store.StoreAsync(auditEvent, CancellationToken.None);

		// Assert
		result.EventId.ShouldBe("event-1");
		result.EventHash.ShouldNotBeNullOrWhiteSpace();
		result.SequenceNumber.ShouldBe(1);
		result.RecordedAt.ShouldNotBe(default);
	}

	[Fact]
	public async Task StoreAsync_LinksHashChain()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1");
		var event2 = CreateTestAuditEvent("event-2");

		// Act
		var result1 = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Assert
		var storedEvent1 = await _store.GetByIdAsync("event-1", CancellationToken.None);
		var storedEvent2 = await _store.GetByIdAsync("event-2", CancellationToken.None);

		storedEvent1.EventHash.ShouldBe(result1.EventHash);
		storedEvent2.PreviousEventHash.ShouldBe(result1.EventHash);
	}

	[Fact]
	public async Task StoreAsync_ThrowsOnDuplicateEventId()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("duplicate-id");
		var event2 = CreateTestAuditEvent("duplicate-id");

		// Act
		_ = await _store.StoreAsync(event1, CancellationToken.None);

		// Assert
		_ = await Should.ThrowAsync<InvalidOperationException>(() => _store.StoreAsync(event2, CancellationToken.None));
	}

	[Fact]
	public async Task StoreAsync_ThrowsOnNullAuditEvent()
	{
		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() => _store.StoreAsync(null!, CancellationToken.None));
	}

	[Fact]
	public async Task StoreAsync_ThrowsOnCancellation()
	{
		// Arrange
		var auditEvent = CreateTestAuditEvent("event-1");
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			_store.StoreAsync(auditEvent, cts.Token));
	}

	[Fact]
	public async Task StoreAsync_IncrementsSequenceNumberAcrossEvents()
	{
		// Arrange & Act
		var result1 = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);
		var result2 = await _store.StoreAsync(CreateTestAuditEvent("event-2"), CancellationToken.None);
		var result3 = await _store.StoreAsync(CreateTestAuditEvent("event-3"), CancellationToken.None);

		// Assert
		result1.SequenceNumber.ShouldBe(1);
		result2.SequenceNumber.ShouldBe(2);
		result3.SequenceNumber.ShouldBe(3);
	}

	/// <summary>
	/// Each tenant's hash chain is independent: one tenant's writes never become links in another's chain.
	/// </summary>
	/// <remarks>
	/// Read back through a store scoped to the tenant under inspection, because <c>GetByIdAsync</c> resolves
	/// its partition from ambient context rather than scanning every tenant. The same write sequence is
	/// replayed into each scoped view so that both chains are built under identical interleaving — which is
	/// the condition that would expose a shared chain if one existed.
	/// </remarks>
	[Fact]
	public async Task StoreAsync_IsolatesHashChainsByTenant()
	{
		var eventA = CreateTestAuditEvent("event-a") with { TenantId = "tenant-a" };
		var eventB = CreateTestAuditEvent("event-b") with { TenantId = "tenant-b" };
		var eventA2 = CreateTestAuditEvent("event-a2") with { TenantId = "tenant-a" };

		// Tenant A's view — B's write is interleaved between A's two, and must not enter A's chain.
		var storeA = StoreScopedTo("tenant-a");
		_ = await storeA.StoreAsync(eventA, CancellationToken.None);
		_ = await storeA.StoreAsync(eventB, CancellationToken.None);
		_ = await storeA.StoreAsync(eventA2, CancellationToken.None);

		var storedA = await storeA.GetByIdAsync("event-a", CancellationToken.None);
		var storedA2 = await storeA.GetByIdAsync("event-a2", CancellationToken.None);
		_ = storedA.ShouldNotBeNull();
		_ = storedA2.ShouldNotBeNull();

		storedA2.PreviousEventHash.ShouldBe(
			storedA.EventHash,
			"tenant A's second event must chain to tenant A's first — if it chains to tenant B's event "
			+ "instead, the tenants share one chain and either can invalidate the other's audit integrity.");

		// Tenant B's view — same interleaving, B must still start its OWN genesis despite A writing first.
		var storeB = StoreScopedTo("tenant-b");
		_ = await storeB.StoreAsync(eventA, CancellationToken.None);
		_ = await storeB.StoreAsync(eventB, CancellationToken.None);

		var storedB = await storeB.GetByIdAsync("event-b", CancellationToken.None);
		_ = storedB.ShouldNotBeNull();

		storedB.PreviousEventHash.ShouldBeNull(
			"tenant B's first event is a GENESIS even though tenant A wrote earlier. A non-null prior hash "
			+ "here means B's chain was seeded from A's — cross-tenant linkage in the integrity chain.");
	}

	[Fact]
	public async Task StoreAsync_UpdatesCountProperty()
	{
		// Arrange & Act
		_store.Count.ShouldBe(0);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);

		// Assert
		_store.Count.ShouldBe(1);

		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2"), CancellationToken.None);
		_store.Count.ShouldBe(2);
	}

	[Fact]
	public async Task StoreAsync_DefaultTenantUsesDefaultKey()
	{
		// Arrange - event with null TenantId goes to _default_ key
		var event1 = CreateTestAuditEvent("default-1");
		var event2 = CreateTestAuditEvent("default-2");

		// Act
		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Assert - both events should be in the default tenant chain
		var storedEvent2 = await _store.GetByIdAsync("default-2", CancellationToken.None);
		var storedEvent1 = await _store.GetByIdAsync("default-1", CancellationToken.None);
		storedEvent2.PreviousEventHash.ShouldBe(storedEvent1.EventHash);
	}

	[Fact]
	public async Task StoreAsync_FirstEventHasGenesisHash()
	{
		// Arrange
		var auditEvent = CreateTestAuditEvent("first-event");

		// Act
		_ = await _store.StoreAsync(auditEvent, CancellationToken.None);

		// Assert - genesis event: null prior tag (keyed-MAC chain genesis), with a keyed EventHash (v1:{keyId}:{mac}).
		var stored = await _store.GetByIdAsync("first-event", CancellationToken.None);
		_ = stored.ShouldNotBeNull();
		stored.PreviousEventHash.ShouldBeNull();
		stored.EventHash.ShouldNotBeNullOrWhiteSpace();
		stored.EventHash!.ShouldStartWith("v1:");
	}

	[Fact]
	public async Task StoreAsync_TenantFirstEventHasGenesisHash()
	{
		// Arrange — the read-back must be scoped to the same tenant the event was written under, because
		// GetByIdAsync resolves its partition from ambient context rather than scanning every tenant.
		var store = StoreScopedTo("my-tenant");
		var auditEvent = CreateTestAuditEvent("tenant-first") with { TenantId = "my-tenant" };

		// Act
		_ = await store.StoreAsync(auditEvent, CancellationToken.None);

		// Assert - tenant's genesis event: null prior tag, with a keyed EventHash (v1:{keyId}:{mac}).
		var stored = await store.GetByIdAsync("tenant-first", CancellationToken.None);
		_ = stored.ShouldNotBeNull();
		stored.PreviousEventHash.ShouldBeNull();
		stored.EventHash.ShouldNotBeNullOrWhiteSpace();
		stored.EventHash!.ShouldStartWith("v1:");
	}

	[Fact]
	public async Task StoreAsync_DuplicateEventIdMessageContainsEventId()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("dup-id-msg"), CancellationToken.None);

		// Act & Assert
		var ex = await Should.ThrowAsync<InvalidOperationException>(
			() => _store.StoreAsync(CreateTestAuditEvent("dup-id-msg"), CancellationToken.None));
		ex.Message.ShouldContain("dup-id-msg");
	}

	[Fact]
	public async Task StoreAsync_MultipleTenantsShareSequenceNumber()
	{
		// Arrange - sequence number is global, not per-tenant
		var eventA = CreateTestAuditEvent("event-a") with { TenantId = "tenant-a" };
		var eventB = CreateTestAuditEvent("event-b") with { TenantId = "tenant-b" };

		// Act
		var resultA = await _store.StoreAsync(eventA, CancellationToken.None);
		var resultB = await _store.StoreAsync(eventB, CancellationToken.None);

		// Assert - sequence numbers are global across tenants
		resultA.SequenceNumber.ShouldBe(1);
		resultB.SequenceNumber.ShouldBe(2);
	}

	[Fact]
	public async Task StoreAsync_EventHashDiffersAcrossEvents()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("hash-diff-1") with { Action = "Create" };
		var event2 = CreateTestAuditEvent("hash-diff-2") with { Action = "Delete" };

		// Act
		var result1 = await _store.StoreAsync(event1, CancellationToken.None);
		var result2 = await _store.StoreAsync(event2, CancellationToken.None);

		// Assert - different events should have different hashes
		result1.EventHash.ShouldNotBe(result2.EventHash);
	}

	#endregion StoreAsync Tests

	#region GetByIdAsync Tests

	[Fact]
	public async Task GetByIdAsync_ReturnsStoredEvent()
	{
		// Arrange
		var auditEvent = CreateTestAuditEvent("event-1");
		_ = await _store.StoreAsync(auditEvent, CancellationToken.None);

		// Act
		var retrieved = await _store.GetByIdAsync("event-1", CancellationToken.None);

		// Assert
		_ = retrieved.ShouldNotBeNull();
		retrieved.EventId.ShouldBe("event-1");
		retrieved.Action.ShouldBe("Read");
	}

	[Fact]
	public async Task GetByIdAsync_ReturnsNullForNonExistent()
	{
		// Act
		var retrieved = await _store.GetByIdAsync("non-existent", CancellationToken.None);

		// Assert
		retrieved.ShouldBeNull();
	}

	[Fact]
	public async Task GetByIdAsync_ThrowsOnNullOrWhitespaceEventId()
	{
		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentException>(() => _store.GetByIdAsync(null!, CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => _store.GetByIdAsync("", CancellationToken.None));
		_ = await Should.ThrowAsync<ArgumentException>(() => _store.GetByIdAsync("   ", CancellationToken.None));
	}

	[Fact]
	public async Task GetByIdAsync_ThrowsOnCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			_store.GetByIdAsync("some-id", cts.Token));
	}

	[Fact]
	public async Task GetByIdAsync_ReturnsEventWithHashAndChainInfo()
	{
		// Arrange - a prior (genesis) event so the target is a non-genesis link with a real prior tag.
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-genesis"), CancellationToken.None);
		var auditEvent = CreateTestAuditEvent("event-with-hash");
		_ = await _store.StoreAsync(auditEvent, CancellationToken.None);

		// Act
		var retrieved = await _store.GetByIdAsync("event-with-hash", CancellationToken.None);

		// Assert - keyed-MAC tag (v1:{keyId}:{mac}) + chain link to the prior event's tag.
		_ = retrieved.ShouldNotBeNull();
		retrieved.EventHash.ShouldNotBeNullOrWhiteSpace();
		retrieved.EventHash!.ShouldStartWith("v1:");
		retrieved.PreviousEventHash.ShouldNotBeNullOrWhiteSpace();
	}

	#endregion GetByIdAsync Tests

	#region QueryAsync Tests

	[Fact]
	public async Task QueryAsync_FiltersByDateRange()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero)
		};
		var event2 = CreateTestAuditEvent("event-2") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)
		};
		var event3 = CreateTestAuditEvent("event-3") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 20, 0, 0, 0, TimeSpan.Zero)
		};

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);
		_ = await _store.StoreAsync(event3, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			StartDate = new DateTimeOffset(2025, 1, 12, 0, 0, 0, TimeSpan.Zero),
			EndDate = new DateTimeOffset(2025, 1, 18, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].EventId.ShouldBe("event-2");
	}

	[Fact]
	public async Task QueryAsync_FiltersByStartDateOnly()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero)
		};
		var event2 = CreateTestAuditEvent("event-2") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 20, 0, 0, 0, TimeSpan.Zero)
		};

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			StartDate = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].EventId.ShouldBe("event-2");
	}

	[Fact]
	public async Task QueryAsync_FiltersByEndDateOnly()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero)
		};
		var event2 = CreateTestAuditEvent("event-2") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 20, 0, 0, 0, TimeSpan.Zero)
		};

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			EndDate = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].EventId.ShouldBe("event-1");
	}

	[Fact]
	public async Task QueryAsync_FiltersByEventType()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { EventType = AuditEventType.DataAccess };
		var event2 = CreateTestAuditEvent("event-2") with { EventType = AuditEventType.Authentication };
		var event3 = CreateTestAuditEvent("event-3") with { EventType = AuditEventType.DataAccess };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);
		_ = await _store.StoreAsync(event3, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			EventTypes = [AuditEventType.DataAccess]
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(2);
		results.ShouldAllBe(e => e.EventType == AuditEventType.DataAccess);
	}

	[Fact]
	public async Task QueryAsync_FiltersByActorId()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { ActorId = "user-1" };
		var event2 = CreateTestAuditEvent("event-2") with { ActorId = "user-2" };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { ActorId = "user-1" }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].ActorId.ShouldBe("user-1");
	}

	/// <summary>
	/// SAFETY: a read scoped to one tenant must not return another tenant's events.
	/// </summary>
	[Fact]
	public async Task QueryAsync_ConfinesTheReadToTheAmbientTenant()
	{
		// Arrange — one store holding BOTH tenants' events, scoped to tenant-a for reads.
		var store = StoreScopedTo("tenant-a");
		var event1 = CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" };
		var event2 = CreateTestAuditEvent("event-2") with { TenantId = "tenant-b" };

		_ = await store.StoreAsync(event1, CancellationToken.None);
		_ = await store.StoreAsync(event2, CancellationToken.None);

		// Act — the query names NO tenant. Under the old seam that meant "every tenant"; it now means
		// "whatever the ambient scope is", which is the whole point of the change.
		var results = (await store.QueryAsync(new AuditQuery(), CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(
			1,
			"a scoped read must see its own tenant's event and no other — if tenant-b's event is here, the "
			+ "cross-tenant read this store closed has reopened.");
		results[0].TenantId.ShouldBe("tenant-a");
	}

	[Fact]
	public async Task QueryAsync_SupportsPagination()
	{
		// Arrange
		for (var i = 1; i <= 10; i++)
		{
			_ = await _store.StoreAsync(CreateTestAuditEvent($"event-{i}") with
			{
				Timestamp = DateTimeOffset.UtcNow.AddMinutes(i)
			}, CancellationToken.None);
		}

		// Act
		// The second page comes from the first page's token. An offset over a mutating set returns a
		// record twice or never; a token names a position nothing else can move.
		var query = new AuditQuery { MaxResults = 3, OrderByDescending = false };
		var first = await _store.QueryAsync(query, CancellationToken.None);
		var page1 = first.Records;
		var page2 = (await _store.QueryAsync(
			query with { PageToken = first.NextPageToken },
			CancellationToken.None)).Records;

		// Assert
		page1.Count.ShouldBe(3);
		page2.Count.ShouldBe(3);
		page1.Select(e => e.EventId).ShouldNotBe(page2.Select(e => e.EventId));
	}

	[Fact]
	public async Task QueryAsync_FiltersByOutcome()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { Outcome = AuditOutcome.Success };
		var event2 = CreateTestAuditEvent("event-2") with { Outcome = AuditOutcome.Failure };
		var event3 = CreateTestAuditEvent("event-3") with { Outcome = AuditOutcome.Success };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);
		_ = await _store.StoreAsync(event3, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			Outcomes = [AuditOutcome.Failure]
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].EventId.ShouldBe("event-2");
	}

	[Fact]
	public async Task QueryAsync_FiltersByResourceId()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { ResourceId = "res-1" };
		var event2 = CreateTestAuditEvent("event-2") with { ResourceId = "res-2" };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { ResourceId = "res-1" }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].ResourceId.ShouldBe("res-1");
	}

	[Fact]
	public async Task QueryAsync_FiltersByResourceType()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { ResourceType = "Customer" };
		var event2 = CreateTestAuditEvent("event-2") with { ResourceType = "Order" };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { ResourceType = "Customer" }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].ResourceType.ShouldBe("Customer");
	}

	[Fact]
	public async Task QueryAsync_FiltersByMinimumClassification()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { ResourceClassification = DataClassification.Public };
		var event2 = CreateTestAuditEvent("event-2") with { ResourceClassification = DataClassification.Confidential };
		var event3 = CreateTestAuditEvent("event-3") with { ResourceClassification = DataClassification.Restricted };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);
		_ = await _store.StoreAsync(event3, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			MinimumClassification = DataClassification.Confidential
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(2);
		results.ShouldAllBe(e => e.ResourceClassification >= DataClassification.Confidential);
	}

	[Fact]
	public async Task QueryAsync_FiltersByCorrelationId()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { CorrelationId = "corr-1" };
		var event2 = CreateTestAuditEvent("event-2") with { CorrelationId = "corr-2" };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { CorrelationId = "corr-1" }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].CorrelationId.ShouldBe("corr-1");
	}

	[Fact]
	public async Task QueryAsync_FiltersByAction()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { Action = "Create" };
		var event2 = CreateTestAuditEvent("event-2") with { Action = "Delete" };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { Action = "Create" }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].Action.ShouldBe("Create");
	}

	[Fact]
	public async Task QueryAsync_FiltersByIpAddress()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { IpAddress = "10.0.0.1" };
		var event2 = CreateTestAuditEvent("event-2") with { IpAddress = "10.0.0.2" };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { IpAddress = "10.0.0.1" }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].IpAddress.ShouldBe("10.0.0.1");
	}

	[Fact]
	public async Task QueryAsync_OrdersByTimestampDescendingByDefault()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero)
		};
		var event2 = CreateTestAuditEvent("event-2") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)
		};
		var event3 = CreateTestAuditEvent("event-3") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 12, 0, 0, 0, TimeSpan.Zero)
		};

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);
		_ = await _store.StoreAsync(event3, CancellationToken.None);

		// Act - default is OrderByDescending = true
		var results = (await _store.QueryAsync(new AuditQuery(), CancellationToken.None)).Records;

		// Assert
		results[0].EventId.ShouldBe("event-2"); // newest first
		results[1].EventId.ShouldBe("event-3");
		results[2].EventId.ShouldBe("event-1"); // oldest last
	}

	[Fact]
	public async Task QueryAsync_OrdersByTimestampAscending()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero)
		};
		var event2 = CreateTestAuditEvent("event-2") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)
		};

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { OrderByDescending = false }, CancellationToken.None)).Records;

		// Assert
		results[0].EventId.ShouldBe("event-1"); // oldest first
		results[1].EventId.ShouldBe("event-2");
	}

	[Fact]
	public async Task QueryAsync_ReturnsEmptyForNonExistentTenant()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" }, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery(), CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(0);
	}

	[Fact]
	public async Task QueryAsync_ThrowsOnNullQuery()
	{
		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() => _store.QueryAsync(null!, CancellationToken.None));
	}

	[Fact]
	public async Task QueryAsync_ThrowsOnCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			_store.QueryAsync(new AuditQuery(), cts.Token));
	}

	[Fact]
	public async Task QueryAsync_CombinesMultipleFilters()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with
		{
			ActorId = "user-1",
			EventType = AuditEventType.DataAccess,
			ResourceType = "Customer"
		};
		var event2 = CreateTestAuditEvent("event-2") with
		{
			ActorId = "user-1",
			EventType = AuditEventType.Authentication,
			ResourceType = "Customer"
		};
		var event3 = CreateTestAuditEvent("event-3") with
		{
			ActorId = "user-2",
			EventType = AuditEventType.DataAccess,
			ResourceType = "Customer"
		};

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);
		_ = await _store.StoreAsync(event3, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			ActorId = "user-1",
			EventTypes = [AuditEventType.DataAccess]
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].EventId.ShouldBe("event-1");
	}

	[Fact]
	public async Task QueryAsync_WithEmptyEventTypesFilter_ReturnsAllEvents()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with { EventType = AuditEventType.DataAccess }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2") with { EventType = AuditEventType.Authentication }, CancellationToken.None);

		// Act - empty list should not filter
		var results = (await _store.QueryAsync(new AuditQuery { EventTypes = [] }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(2);
	}

	[Fact]
	public async Task QueryAsync_WithEmptyOutcomesFilter_ReturnsAllEvents()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with { Outcome = AuditOutcome.Success }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2") with { Outcome = AuditOutcome.Failure }, CancellationToken.None);

		// Act - empty list should not filter
		var results = (await _store.QueryAsync(new AuditQuery { Outcomes = [] }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(2);
	}

	/// <summary>
	/// SAFETY: omitting the tenant must NOT widen the read to every tenant.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This arm previously asserted the opposite — that an unscoped query returned all three tenants'
	/// events — and its name said so. <b>That was the authorisation hole stated as a requirement:</b> any
	/// caller could read every tenant's audit trail simply by not naming one. Omission made tenancy opt-in.
	/// </para>
	/// <para>
	/// It is inverted rather than deleted because the inverted form is the regression lock: if the store
	/// ever widens on omission again, this fails. A deleted arm would have left that hole unguarded.
	/// </para>
	/// </remarks>
	[Fact]
	public async Task QueryAsync_DoesNotWidenToEveryTenantWhenNoTenantIsNamed()
	{
		// Arrange — three partitions: two tenanted, one untenanted.
		_ = await _store.StoreAsync(
			CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" }, CancellationToken.None);
		_ = await _store.StoreAsync(
			CreateTestAuditEvent("event-2") with { TenantId = "tenant-b" }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-3"), CancellationToken.None); // null tenant

		// Act — _store has NO ambient tenant, so it resolves to the untenanted partition.
		var results = (await _store.QueryAsync(new AuditQuery(), CancellationToken.None)).Records;

		// Assert — LIVENESS: the untenanted caller still sees its OWN partition, so a store that simply
		// returned nothing to everybody would not satisfy this.
		results.Count.ShouldBe(
			1,
			"an unscoped read must see the untenanted partition ONLY. Returning 3 would mean omitting the "
			+ "tenant widens the read to every tenant — the cross-tenant disclosure this store closed.");
		results[0].TenantId.ShouldBeNull(
			"the single visible event must be the untenanted one, not another tenant's.");
	}

	[Fact]
	public async Task QueryAsync_WithAllFiltersApplied()
	{
		// Arrange - a comprehensive event
		var targetEvent = CreateTestAuditEvent("target") with
		{
			ActorId = "actor-x",
			ResourceId = "res-x",
			ResourceType = "TypeX",
			CorrelationId = "corr-x",
			Action = "Update",
			IpAddress = "192.168.1.1",
			EventType = AuditEventType.DataModification,
			Outcome = AuditOutcome.Success,
			ResourceClassification = DataClassification.Confidential,
			Timestamp = new DateTimeOffset(2025, 6, 15, 0, 0, 0, TimeSpan.Zero)
		};

		var noiseEvent = CreateTestAuditEvent("noise") with
		{
			ActorId = "actor-y",
			ResourceId = "res-y",
			Timestamp = new DateTimeOffset(2025, 6, 15, 0, 0, 0, TimeSpan.Zero)
		};

		_ = await _store.StoreAsync(targetEvent, CancellationToken.None);
		_ = await _store.StoreAsync(noiseEvent, CancellationToken.None);

		// Act - apply all filters to match only the target event
		var results = (await _store.QueryAsync(new AuditQuery
		{
			ActorId = "actor-x",
			ResourceId = "res-x",
			ResourceType = "TypeX",
			CorrelationId = "corr-x",
			Action = "Update",
			IpAddress = "192.168.1.1",
			EventTypes = [AuditEventType.DataModification],
			Outcomes = [AuditOutcome.Success],
			MinimumClassification = DataClassification.Confidential,
			StartDate = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero),
			EndDate = new DateTimeOffset(2025, 6, 30, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].EventId.ShouldBe("target");
	}

	/// <summary>
	/// An enumeration that has returned everything issues NO token, which is the only way a caller can
	/// know it is done.
	/// </summary>
	/// <remarks>
	/// This replaced a test asserting that an offset past the end returned nothing. That subject no longer
	/// exists -- there is no offset to overshoot -- and the property that took its place is the one a
	/// caller actually depends on: termination is signalled by an absent token, never by a short page. A
	/// loop that stops on a short page truncates its own export silently.
	/// </remarks>
	[Fact]
	public async Task QueryAsync_ExhaustedEnumerationIssuesNoToken()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2"), CancellationToken.None);

		// Act -- a page larger than the set, so one read exhausts it.
		var page = await _store.QueryAsync(new AuditQuery { MaxResults = 100 }, CancellationToken.None);

		// Assert
		page.Records.Count.ShouldBe(2);
		page.NextPageToken.ShouldBeNull("an exhausted enumeration must not offer a continuation");
		page.HasMore.ShouldBeFalse();
	}

	[Fact]
	public async Task QueryAsync_MaxResultsLimitsOutput()
	{
		// Arrange
		for (var i = 1; i <= 5; i++)
		{
			_ = await _store.StoreAsync(CreateTestAuditEvent($"event-{i}"), CancellationToken.None);
		}

		// Act
		var results = (await _store.QueryAsync(new AuditQuery { MaxResults = 2 }, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(2);
	}

	[Fact]
	public async Task QueryAsync_WithTenantFilter_AppliesAllOtherFilters()
	{
		// Arrange - verify all query filters work within a tenant-scoped query
		var matchingEvent = CreateTestAuditEvent("match") with
		{
			TenantId = "tenant-x",
			ActorId = "actor-1",
			ResourceId = "res-1",
			ResourceType = "Order",
			CorrelationId = "corr-1",
			Action = "Create",
			IpAddress = "10.0.0.1",
			EventType = AuditEventType.DataModification,
			Outcome = AuditOutcome.Success,
			ResourceClassification = DataClassification.Confidential,
			Timestamp = new DateTimeOffset(2025, 3, 15, 0, 0, 0, TimeSpan.Zero)
		};
		var nonMatchingEvent = CreateTestAuditEvent("no-match") with
		{
			TenantId = "tenant-x",
			ActorId = "actor-2",
			Timestamp = new DateTimeOffset(2025, 3, 15, 0, 0, 0, TimeSpan.Zero)
		};

		// The tenant is AMBIENT; the remaining filters are what this arm exercises.
		var store = StoreScopedTo("tenant-x");
		_ = await store.StoreAsync(matchingEvent, CancellationToken.None);
		_ = await store.StoreAsync(nonMatchingEvent, CancellationToken.None);

		// Act
		var results = (await store.QueryAsync(new AuditQuery
		{
			ActorId = "actor-1",
			ResourceId = "res-1",
			ResourceType = "Order",
			CorrelationId = "corr-1",
			Action = "Create",
			IpAddress = "10.0.0.1",
			EventTypes = [AuditEventType.DataModification],
			Outcomes = [AuditOutcome.Success],
			MinimumClassification = DataClassification.Confidential,
			StartDate = new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero),
			EndDate = new DateTimeOffset(2025, 3, 31, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(1);
		results[0].EventId.ShouldBe("match");
	}

	[Fact]
	public async Task QueryAsync_WithMultipleEventTypes_FiltersCorrectly()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1") with { EventType = AuditEventType.Authentication }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2") with { EventType = AuditEventType.DataAccess }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-3") with { EventType = AuditEventType.Security }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-4") with { EventType = AuditEventType.System }, CancellationToken.None);

		// Act - filter by multiple event types
		var results = (await _store.QueryAsync(new AuditQuery
		{
			EventTypes = [AuditEventType.Authentication, AuditEventType.Security]
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(2);
		results.ShouldAllBe(e =>
			e.EventType == AuditEventType.Authentication || e.EventType == AuditEventType.Security);
	}

	[Fact]
	public async Task QueryAsync_WithMultipleOutcomes_FiltersCorrectly()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1") with { Outcome = AuditOutcome.Success }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2") with { Outcome = AuditOutcome.Failure }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-3") with { Outcome = AuditOutcome.Denied }, CancellationToken.None);

		// Act
		var results = (await _store.QueryAsync(new AuditQuery
		{
			Outcomes = [AuditOutcome.Success, AuditOutcome.Denied]
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(2);
		results.ShouldAllBe(e => e.Outcome == AuditOutcome.Success || e.Outcome == AuditOutcome.Denied);
	}

	[Fact]
	public async Task QueryAsync_NullFiltersReturnAllEvents()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-3"), CancellationToken.None);

		// Act - all filters null (default AuditQuery)
		var results = (await _store.QueryAsync(new AuditQuery
		{
			EventTypes = null,
			Outcomes = null,
			ActorId = null,
			ResourceId = null,
			ResourceType = null,
			CorrelationId = null,
			Action = null,
			IpAddress = null,
			MinimumClassification = null,
			StartDate = null,
			EndDate = null
		}, CancellationToken.None)).Records;

		// Assert
		results.Count.ShouldBe(3);
	}

	#endregion QueryAsync Tests

	#region CountAsync Tests

	[Fact]
	public async Task CountAsync_ReturnsCorrectCount()
	{
		// Arrange
		var event1 = CreateTestAuditEvent("event-1") with { EventType = AuditEventType.DataAccess };
		var event2 = CreateTestAuditEvent("event-2") with { EventType = AuditEventType.Authentication };
		var event3 = CreateTestAuditEvent("event-3") with { EventType = AuditEventType.DataAccess };

		_ = await _store.StoreAsync(event1, CancellationToken.None);
		_ = await _store.StoreAsync(event2, CancellationToken.None);
		_ = await _store.StoreAsync(event3, CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery { EventTypes = [AuditEventType.DataAccess] }, CancellationToken.None);

		// Assert
		count.ShouldBe(2);
	}

	[Fact]
	public async Task CountAsync_ReturnsZeroForNonExistentTenant()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" }, CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery(), CancellationToken.None);

		// Assert
		count.ShouldBe(0);
	}

	[Fact]
	public async Task CountAsync_CountsOnlyTheAmbientTenantsEvents()
	{
		// Arrange — reads scoped to tenant-a by ambient context, not by a field on the query.
		var store = StoreScopedTo("tenant-a");
		_ = await store.StoreAsync(
			CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" }, CancellationToken.None);
		_ = await store.StoreAsync(
			CreateTestAuditEvent("event-2") with { TenantId = "tenant-b" }, CancellationToken.None);
		_ = await store.StoreAsync(
			CreateTestAuditEvent("event-3") with { TenantId = "tenant-a" }, CancellationToken.None);

		// Act — the query names no tenant; the count must still be confined to the ambient one.
		var count = await store.CountAsync(new AuditQuery(), CancellationToken.None);

		// Assert
		count.ShouldBe(
			2,
			"a count must be confined to the ambient tenant's partition. 3 would mean the count sees every "
			+ "tenant — the same widening the query path closed, and a count is a disclosure too: it reveals "
			+ "how much audit activity other tenants have.");
	}

	[Fact]
	public async Task CountAsync_ThrowsOnNullQuery()
	{
		// Act & Assert
		_ = await Should.ThrowAsync<ArgumentNullException>(() => _store.CountAsync(null!, CancellationToken.None));
	}

	[Fact]
	public async Task CountAsync_ThrowsOnCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			_store.CountAsync(new AuditQuery(), cts.Token));
	}

	[Fact]
	public async Task CountAsync_CountsAllEventsWithEmptyQuery()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-3"), CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery(), CancellationToken.None);

		// Assert
		count.ShouldBe(3);
	}

	[Fact]
	public async Task CountAsync_AppliesAllFilters()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with
		{
			ActorId = "user-1",
			ResourceType = "Order",
			Action = "Create",
			EventType = AuditEventType.DataModification,
			Outcome = AuditOutcome.Success
		}, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2") with
		{
			ActorId = "user-2",
			ResourceType = "Customer",
			Action = "Delete",
			EventType = AuditEventType.DataAccess,
			Outcome = AuditOutcome.Failure
		}, CancellationToken.None);

		// Act - filter that matches only event-1
		var count = await _store.CountAsync(new AuditQuery
		{
			ActorId = "user-1",
			ResourceType = "Order",
			Action = "Create"
		}, CancellationToken.None);

		// Assert
		count.ShouldBe(1);
	}

	[Fact]
	public async Task CountAsync_ReturnsZeroForEmptyStore()
	{
		// Act
		var count = await _store.CountAsync(new AuditQuery(), CancellationToken.None);

		// Assert
		count.ShouldBe(0);
	}

	[Fact]
	public async Task CountAsync_WithTenantFilter_AppliesAllFilters()
	{
		// Arrange - verify count with tenant scope + additional filters. The tenant is AMBIENT; count-3
		// belongs to tenant-y and must be excluded by the SCOPE, not by a field on the query.
		var store = StoreScopedTo("tenant-x");
		_ = await store.StoreAsync(CreateTestAuditEvent("count-1") with
		{
			TenantId = "tenant-x",
			EventType = AuditEventType.DataAccess,
			ActorId = "actor-1"
		}, CancellationToken.None);
		_ = await store.StoreAsync(CreateTestAuditEvent("count-2") with
		{
			TenantId = "tenant-x",
			EventType = AuditEventType.Authentication,
			ActorId = "actor-2"
		}, CancellationToken.None);
		_ = await store.StoreAsync(CreateTestAuditEvent("count-3") with
		{
			TenantId = "tenant-y",
			EventType = AuditEventType.DataAccess,
			ActorId = "actor-1"
		}, CancellationToken.None);

		// Act - count only DataAccess events by actor-1, within the ambient tenant.
		var count = await store.CountAsync(new AuditQuery
		{
			EventTypes = [AuditEventType.DataAccess],
			ActorId = "actor-1"
		}, CancellationToken.None);

		// Assert
		count.ShouldBe(1);
	}

	[Fact]
	public async Task CountAsync_WithDateRange_ReturnsFilteredCount()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("old") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("mid") with
		{
			Timestamp = new DateTimeOffset(2025, 6, 15, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("new") with
		{
			Timestamp = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery
		{
			StartDate = new DateTimeOffset(2025, 3, 1, 0, 0, 0, TimeSpan.Zero),
			EndDate = new DateTimeOffset(2025, 9, 30, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);

		// Assert
		count.ShouldBe(1);
	}

	[Fact]
	public async Task CountAsync_WithResourceIdFilter()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1") with { ResourceId = "res-a" }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2") with { ResourceId = "res-b" }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-3") with { ResourceId = "res-a" }, CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery { ResourceId = "res-a" }, CancellationToken.None);

		// Assert
		count.ShouldBe(2);
	}

	[Fact]
	public async Task CountAsync_WithCorrelationIdFilter()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1") with { CorrelationId = "corr-abc" }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2") with { CorrelationId = "corr-xyz" }, CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery { CorrelationId = "corr-abc" }, CancellationToken.None);

		// Assert
		count.ShouldBe(1);
	}

	[Fact]
	public async Task CountAsync_WithIpAddressFilter()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1") with { IpAddress = "192.168.0.1" }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2") with { IpAddress = "10.0.0.1" }, CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery { IpAddress = "192.168.0.1" }, CancellationToken.None);

		// Assert
		count.ShouldBe(1);
	}

	[Fact]
	public async Task CountAsync_WithMinimumClassificationFilter()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1") with { ResourceClassification = DataClassification.Public }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2") with { ResourceClassification = DataClassification.Confidential }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-3") with { ResourceClassification = DataClassification.Restricted }, CancellationToken.None);

		// Act
		var count = await _store.CountAsync(new AuditQuery { MinimumClassification = DataClassification.Confidential }, CancellationToken.None);

		// Assert
		count.ShouldBe(2);
	}

	#endregion CountAsync Tests

	#region VerifyChainIntegrityAsync Tests

	[Fact]
	public async Task VerifyChainIntegrityAsync_ReturnsValidForIntactChain()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 11, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-3") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 12, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);

		// Act
		var result = await _store.VerifyChainIntegrityAsync(
			new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
			new DateTimeOffset(2025, 1, 31, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

		// Assert
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified);
		result.EventsVerified.ShouldBe(3);
	}

	[Fact]
	public async Task VerifyChainIntegrityAsync_ReportsNoEventsInScopeForEmptyRange()
	{
		// Act
		var result = await _store.VerifyChainIntegrityAsync(
			new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
			new DateTimeOffset(2025, 1, 31, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

		// Assert
		result.Outcome.ShouldBe(
			AuditIntegrityOutcome.NoEventsInScope,
			"an empty window establishes nothing about chain integrity and must not be reported as a pass.");
		result.EventsVerified.ShouldBe(0);
	}

	[Fact]
	public async Task VerifyChainIntegrityAsync_ThrowsOnCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			_store.VerifyChainIntegrityAsync(
				DateTimeOffset.UtcNow.AddDays(-1),
				DateTimeOffset.UtcNow,
				cts.Token));
	}

	[Fact]
	public async Task VerifyChainIntegrityAsync_OnlyVerifiesEventsInRange()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 5, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-3") with
		{
			Timestamp = new DateTimeOffset(2025, 1, 25, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);

		// Act - only query for middle event
		var result = await _store.VerifyChainIntegrityAsync(
			new DateTimeOffset(2025, 1, 10, 0, 0, 0, TimeSpan.Zero),
			new DateTimeOffset(2025, 1, 20, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

		// Assert
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified);
		result.EventsVerified.ShouldBe(1);
	}

	[Fact]
	public async Task VerifyChainIntegrityAsync_ReturnsCorrectDateRange()
	{
		// Arrange
		var startDate = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
		var endDate = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero);

		// Act
		var result = await _store.VerifyChainIntegrityAsync(startDate, endDate, CancellationToken.None);

		// Assert
		result.StartDate.ShouldBe(startDate);
		result.EndDate.ShouldBe(endDate);
	}

	[Fact]
	public async Task VerifyChainIntegrityAsync_SingleEventVerifiesSuccessfully()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("solo-event") with
		{
			Timestamp = new DateTimeOffset(2025, 6, 15, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);

		// Act
		var result = await _store.VerifyChainIntegrityAsync(
			new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
			new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

		// Assert
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified);
		result.EventsVerified.ShouldBe(1);
	}

	/// <summary>
	/// Chain verification is confined to the ambient tenant — it neither reads nor reports another tenant's
	/// events.
	/// </summary>
	/// <remarks>
	/// Previously this asserted <c>EventsVerified == 2</c> from an unscoped store, i.e. that one call
	/// verified <em>every</em> tenant's chain. Under the scoped contract that is a disclosure: the verified
	/// count alone tells a caller how many audit events other tenants hold. Verification is now per-tenant,
	/// and both arms below are required — the count must exclude the other tenant (safety) while still
	/// covering this tenant's own event (liveness), which a verifier that simply returned zero would fail.
	/// </remarks>
	[Fact]
	public async Task VerifyChainIntegrityAsync_VerifiesOnlyTheAmbientTenantsChain()
	{
		// Arrange — both tenants' events land in the store; reads are scoped to tenant-a.
		var store = StoreScopedTo("tenant-a");
		_ = await store.StoreAsync(CreateTestAuditEvent("a-1") with
		{
			TenantId = "tenant-a",
			Timestamp = new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);
		_ = await store.StoreAsync(CreateTestAuditEvent("b-1") with
		{
			TenantId = "tenant-b",
			Timestamp = new DateTimeOffset(2025, 6, 2, 0, 0, 0, TimeSpan.Zero)
		}, CancellationToken.None);

		// Act
		var result = await store.VerifyChainIntegrityAsync(
			new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
			new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

		// Assert
		result.Outcome.ShouldBe(AuditIntegrityOutcome.Verified, "tenant A's own chain is intact.");
		result.EventsVerified.ShouldBe(
			1,
			"verification must cover tenant A's event (liveness) and NOT tenant B's (safety). 2 would mean "
			+ "the verifier crosses partitions and leaks other tenants' event volume; 0 would mean it "
			+ "verifies nothing and would pass while the chain rotted.");
	}

	#endregion VerifyChainIntegrityAsync Tests

	#region GetLastEventAsync Tests

	[Fact]
	public async Task GetLastEventAsync_ReturnsLastStoredEvent()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-3"), CancellationToken.None);

		// Act
		var lastEvent = await _store.GetLastEventAsync(CancellationToken.None);

		// Assert
		_ = lastEvent.ShouldNotBeNull();
		lastEvent.EventId.ShouldBe("event-3");
	}

	[Fact]
	public async Task GetLastEventAsync_ReturnsNullForEmptyStore()
	{
		// Act
		var lastEvent = await _store.GetLastEventAsync(CancellationToken.None);

		// Assert
		lastEvent.ShouldBeNull();
	}

	[Fact]
	public async Task GetLastEventAsync_FiltersbyTenant()
	{
		// GetLastEventAsync resolves the AMBIENT scope, never a caller-supplied tenant (the parameter was
		// removed, Excalibur_Dispatch-t8n6n5: every store already ignored it and honouring it directly was
		// the cross-tenant vulnerability). A mutable context is required to observe both tenants' "last
		// event" from one shared store instance.
		var ambient = new MutableTenantContext("tenant-a");
		using var store = new InMemoryAuditStore(AuditIntegrityTestStrategy.Create(), ambient);

		_ = await store.StoreAsync(CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" }, CancellationToken.None);
		_ = await store.StoreAsync(CreateTestAuditEvent("event-2") with { TenantId = "tenant-b" }, CancellationToken.None);
		_ = await store.StoreAsync(CreateTestAuditEvent("event-3") with { TenantId = "tenant-a" }, CancellationToken.None);

		// Act
		var lastEventA = await store.GetLastEventAsync(CancellationToken.None);
		ambient.TenantId = "tenant-b";
		var lastEventB = await store.GetLastEventAsync(CancellationToken.None);

		// Assert
		lastEventA.ShouldNotBeNull();
		lastEventA.EventId.ShouldBe("event-3");
		lastEventB.ShouldNotBeNull();
		lastEventB.EventId.ShouldBe("event-2");
	}

	[Fact]
	public async Task GetLastEventAsync_ReturnsNullForNonExistentTenant()
	{
		// Arrange -- a store ambiently scoped to "tenant-b" never sees "tenant-a"'s events.
		var ambient = new MutableTenantContext("tenant-a");
		using var store = new InMemoryAuditStore(AuditIntegrityTestStrategy.Create(), ambient);
		_ = await store.StoreAsync(CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" }, CancellationToken.None);

		// Act
		ambient.TenantId = "tenant-b";
		var lastEvent = await store.GetLastEventAsync(CancellationToken.None);

		// Assert
		lastEvent.ShouldBeNull();
	}

	/// <summary>A mutable <see cref="ITenantContext"/> so one store instance can be read as different ambient tenants.</summary>
	private sealed class MutableTenantContext(string tenantId) : ITenantContext
	{
		public string? TenantId { get; set; } = tenantId;

		public bool HasTenant => TenantId is not null;
	}

	[Fact]
	public async Task GetLastEventAsync_ThrowsOnCancellation()
	{
		// Arrange
		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		// Act & Assert
		_ = await Should.ThrowAsync<OperationCanceledException>(() =>
			_store.GetLastEventAsync(cts.Token));
	}

	[Fact]
	public async Task GetLastEventAsync_WithNullTenantIdReturnsDefaultTenantEvent()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("default-event"), cancellationToken: CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("tenant-event") with { TenantId = "some-tenant" }, CancellationToken.None);

		// Act - null tenant should return default tenant events
		var lastEvent = await _store.GetLastEventAsync(CancellationToken.None);

		// Assert
		_ = lastEvent.ShouldNotBeNull();
		lastEvent.EventId.ShouldBe("default-event");
	}

	#endregion GetLastEventAsync Tests

	#region Clear Tests

	[Fact]
	public async Task Clear_RemovesAllEvents()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2"), CancellationToken.None);

		// Act
		_store.Clear();

		// Assert
		_store.Count.ShouldBe(0);
	}

	[Fact]
	public async Task Clear_ResetsSequenceNumber()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2"), CancellationToken.None);

		// Act
		_store.Clear();
		var result = await _store.StoreAsync(CreateTestAuditEvent("event-3"), CancellationToken.None);

		// Assert
		result.SequenceNumber.ShouldBe(1);
	}

	[Fact]
	public async Task Clear_AllowsNewEventsWithSameIds()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);
		_store.Clear();

		// Act - should not throw even though same ID was used before
		var result = await _store.StoreAsync(CreateTestAuditEvent("event-1"), CancellationToken.None);

		// Assert
		result.EventId.ShouldBe("event-1");
		_store.Count.ShouldBe(1);
	}

	[Fact]
	public async Task Clear_ClearsTenantEvents()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-1") with { TenantId = "tenant-a" }, CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("event-2") with { TenantId = "tenant-b" }, CancellationToken.None);

		// Act
		_store.Clear();

		// Assert - queries should return empty for all tenants
		var resultsA = (await _store.QueryAsync(new AuditQuery(), CancellationToken.None)).Records;
		var resultsB = (await _store.QueryAsync(new AuditQuery(), CancellationToken.None)).Records;
		var lastEventA = await _store.GetLastEventAsync(CancellationToken.None);
		var lastEventB = await _store.GetLastEventAsync(CancellationToken.None);

		resultsA.Count.ShouldBe(0);
		resultsB.Count.ShouldBe(0);
		lastEventA.ShouldBeNull();
		lastEventB.ShouldBeNull();
	}

	[Fact]
	public void Clear_WorksOnEmptyStore()
	{
		// Act - should not throw
		_store.Clear();

		// Assert
		_store.Count.ShouldBe(0);
	}

	[Fact]
	public async Task Clear_ResetsGetByIdLookup()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-clear"), CancellationToken.None);

		// Act
		_store.Clear();
		var result = await _store.GetByIdAsync("evt-clear", CancellationToken.None);

		// Assert
		result.ShouldBeNull();
	}

	[Fact]
	public async Task Clear_ResetsCountAsync()
	{
		// Arrange
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-1"), CancellationToken.None);
		_ = await _store.StoreAsync(CreateTestAuditEvent("evt-2"), CancellationToken.None);

		// Act
		_store.Clear();
		var count = await _store.CountAsync(new AuditQuery(), CancellationToken.None);

		// Assert
		count.ShouldBe(0);
	}

	#endregion Clear Tests

	private static AuditEvent CreateTestAuditEvent(string eventId) =>
		new()
		{
			EventId = eventId,
			EventType = AuditEventType.DataAccess,
			Action = "Read",
			Outcome = AuditOutcome.Success,
			Timestamp = DateTimeOffset.UtcNow,
			ActorId = "user-123",
			TenantId = null
		};
}