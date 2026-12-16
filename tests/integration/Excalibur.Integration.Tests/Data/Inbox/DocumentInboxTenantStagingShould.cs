// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections;
using System.Reflection;

using Excalibur.Data.ElasticSearch.Persistence;
using Excalibur.Inbox.ElasticSearch;
using Excalibur.Inbox.Firestore;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// A staged message must carry the partition used for its key into the estate-wide retry inventory.
/// The mutable-context cases deliberately inject a context fault to pin one captured key/stamp pair;
/// they do not relax the stable-flow contract of <see cref="ITenantContext"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "Inbox")]
[Trait("Pattern", "Store")]
public abstract class DocumentInboxTenantStagingShould
{
	private const string Handler = "tenant-staging-handler";
	private const string MessageType = "tenant-staging-message";
	private static readonly byte[] Payload = [1, 2, 3, 255];

	[Theory]
	[InlineData("tenant-staging-a")]
	[InlineData(null)]
	public async Task ReturnTheStagedPartitionToTheRetryDrainWithoutAnInterveningLease(string? tenantId)
	{
		var context = new MutableTenantContext { TenantId = tenantId };
		await using var handle = new StoreHandle(CreateStore(context));
		var store = handle.Store;
		var messageId = Guid.NewGuid().ToString("N");
		var expectedTenant = tenantId ?? KeyedTenantPartition.Untenanted.TenantId;
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

		var created = await store.CreateEntryAsync(messageId, Handler, MessageType, Payload.ToArray(),
			new Dictionary<string, object> { ["Marker"] = "kept" }, deadline.Token);
		(await store.MarkFailedAsync(messageId, Handler, "failed before lease acquisition", deadline.Token))
			.ShouldBe(InboxMarkFailedOutcome.Applied);

		// The estate-wide reader must carry the originating partition itself. A drain cannot recover it
		// from its ambient administrative scope, and no lease has run to repair an omitted tenant stamp.
		context.TenantId = "unrelated-admin-scope";
		var candidates = await ((IInboxStoreAdmin)store).GetAllTenantsFailedEntriesAsync(3, null, 1000, deadline.Token);
		var candidate = candidates.Single(entry => entry.MessageId == messageId);
		candidate.TenantId.ShouldBe(expectedTenant);
		KeyedTenantPartition.FromStoredValue(candidate.TenantId).TenantId.ShouldBe(expectedTenant);
		candidate.Payload.ShouldBe(Payload);
		candidate.MessageType.ShouldBe(MessageType);
		candidate.Metadata["Marker"].ToString().ShouldBe("kept");
		candidate.Status.ShouldBe(InboxStatus.Failed);
		candidate.RetryCount.ShouldBe(1);
		created.TenantId.ShouldBe(expectedTenant);

		context.TenantId = tenantId;
		var persisted = (await store.GetEntryAsync(messageId, Handler, deadline.Token)).ShouldNotBeNull();
		persisted.TenantId.ShouldBe(expectedTenant);
	}

	[Fact]
	public async Task CaptureTheStagedPartitionBeforeMetadataCallbacks()
	{
		var context = new MutableTenantContext { TenantId = "tenant-before-callback" };
		await using var handle = new StoreHandle(CreateStore(context));
		var store = handle.Store;
		var messageId = Guid.NewGuid().ToString("N");
		var callbacks = 0;
		var metadata = new CallbackMetadata(() =>
		{
			callbacks++;
			context.TenantId = "tenant-after-callback";
		});
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

		_ = await store.CreateEntryAsync(messageId, Handler, MessageType, Payload.ToArray(), metadata, deadline.Token);
		callbacks.ShouldBeGreaterThan(0, "the metadata callback must actually change the context");
		context.TenantId.ShouldBe("tenant-after-callback");
		context.TenantId = "tenant-before-callback";
		var original = (await store.GetEntryAsync(messageId, Handler, deadline.Token)).ShouldNotBeNull();
		original.TenantId.ShouldBe("tenant-before-callback");
		original.Payload.ShouldBe(Payload);
		context.TenantId = "tenant-after-callback";
		(await store.GetEntryAsync(messageId, Handler, deadline.Token)).ShouldBeNull();
	}

	[Theory]
	[InlineData(false, "tenant-identity-only")]
	[InlineData(false, null)]
	[InlineData(true, "tenant-identity-only")]
	[InlineData(true, null)]
	public async Task RetainThePartitionOnIdentityOnlyCreation(bool processed, string? tenantId)
	{
		var context = new MutableTenantContext { TenantId = tenantId };
		await using var handle = new StoreHandle(CreateStore(context));
		var store = handle.Store;
		var messageId = Guid.NewGuid().ToString("N");
		var expectedTenant = tenantId ?? KeyedTenantPartition.Untenanted.TenantId;
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

		var admitted = processed
			? await store.TryMarkAsProcessedAsync(messageId, Handler, deadline.Token)
			: await ((IClaimableInboxStore)store).TryClaimAsync(messageId, Handler, deadline.Token);
		admitted.ShouldBeTrue();
		var admin = (IInboxStoreAdmin)store;
		IEnumerable<InboxEntry> inventory;
		if (processed)
		{
			context.TenantId = "unrelated-admin-scope";
			inventory = await admin.GetAllTenantsEntriesAsync(deadline.Token);
		}
		else
		{
			(await store.MarkFailedAsync(messageId, Handler, "identity-only claim failed", deadline.Token))
				.ShouldBe(InboxMarkFailedOutcome.Applied);
			context.TenantId = "unrelated-admin-scope";
			inventory = await admin.GetAllTenantsFailedEntriesAsync(3, null, 1000, deadline.Token);
		}

		var persisted = inventory.Single(entry => entry.MessageId == messageId);
		persisted.TenantId.ShouldBe(expectedTenant);
		persisted.Status.ShouldBe(processed ? InboxStatus.Processed : InboxStatus.Failed);
		context.TenantId = tenantId;
		(await store.GetEntryAsync(messageId, Handler, deadline.Token)).ShouldNotBeNull().TenantId.ShouldBe(expectedTenant);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task CaptureThePartitionBeforeAwaitingInitialization(bool acquiring)
	{
		var context = new MutableTenantContext { TenantId = "tenant-before-await" };
		await using var handle = new StoreHandle(CreateStore(context));
		var store = handle.Store;
		var messageId = Guid.NewGuid().ToString("N");
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
		// Establish the real backing collection/index first. The gate below represents a competing
		// initializer completing while this caller waits; it never fabricates a storage response.
		_ = await store.GetEntryAsync("warmup-" + messageId, Handler, deadline.Token);
		using var gate = HoldInitialization(store);
		var pending = TransitionAsync();
		pending.IsCompleted.ShouldBeFalse("the operation must suspend at the initialization gate");
		context.TenantId = "tenant-after-await";
		gate.Dispose();
		var term = await pending;

		context.TenantId = "tenant-before-await";
		var original = (await store.GetEntryAsync(messageId, Handler, deadline.Token)).ShouldNotBeNull();
		original.TenantId.ShouldBe("tenant-before-await");
		if (acquiring)
		{
			original.Status.ShouldBe(InboxStatus.Processing);
			(await ((ILeasedInboxStore)store).FailAsync(messageId, Handler, term.ShouldNotBeNull(),
				"prove the returned lease belongs to the original partition", deadline.Token)).ShouldBeTrue();
		}
		else
		{
			original.Payload.ShouldBe(Payload);
			original.MessageType.ShouldBe(MessageType);
		}

		context.TenantId = "tenant-after-await";
		(await store.GetEntryAsync(messageId, Handler, deadline.Token)).ShouldBeNull();

		async Task<LeaseToken?> TransitionAsync()
		{
			if (acquiring)
			{
				return await ((ILeasedInboxStore)store).TryAcquireLeaseAsync(messageId, Handler,
					TimeSpan.FromMinutes(5), deadline.Token);
			}

			_ = await store.CreateEntryAsync(messageId, Handler, MessageType, Payload.ToArray(),
				new Dictionary<string, object>(), deadline.Token);
			return null;
		}
	}

	protected abstract IInboxStore CreateStore(MutableTenantContext context);
	protected abstract IDisposable HoldInitialization(IInboxStore store);

	protected static FieldInfo Field(IInboxStore store, string name) =>
		store.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).ShouldNotBeNull();

	protected sealed class MutableTenantContext : ITenantContext
	{
		public string? TenantId { get; set; }
		public bool HasTenant => !string.IsNullOrEmpty(TenantId);
	}

	protected sealed class InitializationGate(Action release) : IDisposable
	{
		private Action? _release = release;
		public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
	}

	private sealed class StoreHandle(IInboxStore store) : IAsyncDisposable
	{
		public IInboxStore Store => store;
		public async ValueTask DisposeAsync()
		{
			if (store is IAsyncDisposable asyncDisposable)
			{
				await asyncDisposable.DisposeAsync();
			}
			else if (store is IDisposable disposable)
			{
				disposable.Dispose();
			}
		}
	}

	private sealed class CallbackMetadata(Action callback) : IDictionary<string, object>
	{
		private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal) { ["Marker"] = "kept" };
		public object this[string key] { get => _values[key]; set => _values[key] = value; }
		public ICollection<string> Keys => _values.Keys;
		public ICollection<object> Values => _values.Values;
		public int Count => _values.Count;
		public bool IsReadOnly => false;
		public void Add(string key, object value) => _values.Add(key, value);
		public void Add(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)_values).Add(item);
		public void Clear() => _values.Clear();
		public bool Contains(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)_values).Contains(item);
		public bool ContainsKey(string key) => _values.ContainsKey(key);
		public void CopyTo(KeyValuePair<string, object>[] array, int arrayIndex) =>
			((ICollection<KeyValuePair<string, object>>)_values).CopyTo(array, arrayIndex);
		public bool Remove(string key) => _values.Remove(key);
		public bool Remove(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)_values).Remove(item);
		public bool TryGetValue(string key, out object value)
		{
			callback();
			return _values.TryGetValue(key, out value!);
		}
		public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _values.GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}
}

[Collection(FirestoreInboxStoreTestCollection.CollectionName)]
[Trait("Database", "Firestore")]
public sealed class FirestoreInboxTenantStagingShould(FirestoreInboxStoreContainerFixture fixture)
	: DocumentInboxTenantStagingShould
{
	protected override IInboxStore CreateStore(MutableTenantContext context)
	{
		fixture.DockerAvailable.ShouldBeTrue("real Firestore tenant-staging checks are never skipped: " + fixture.InitializationError);
		return new FirestoreInboxStore(fixture.Db,
			Options.Create(new FirestoreInboxOptions { ProjectId = fixture.ProjectId, CollectionName = fixture.CollectionName }),
			NullLogger<FirestoreInboxStore>.Instance, context.HasTenant ? context : UntenantedContext.Instance);
	}

	protected override IDisposable HoldInitialization(IInboxStore store)
	{
		var semaphore = ((SemaphoreSlim)Field(store, "_initLock").GetValue(store)!).ShouldNotBeNull();
		semaphore.Wait(0).ShouldBeTrue();
		Field(store, "_initialized").SetValue(store, false);
		return new InitializationGate(() =>
		{
			Field(store, "_initialized").SetValue(store, true);
			_ = semaphore.Release();
		});
	}
}

[Collection(ElasticsearchInboxStoreTestCollection.CollectionName)]
[Trait("Database", "ElasticSearch")]
public sealed class ElasticsearchInboxTenantStagingShould(ElasticsearchInboxStoreContainerFixture fixture)
	: DocumentInboxTenantStagingShould
{
	protected override IInboxStore CreateStore(MutableTenantContext context)
	{
		fixture.DockerAvailable.ShouldBeTrue("real Elasticsearch tenant-staging checks are never skipped: " + fixture.InitializationError);
		return new ElasticsearchInboxStore(fixture.Client,
			Options.Create(new ElasticsearchInboxOptions { IndexName = fixture.IndexName, RefreshPolicy = ElasticsearchRefreshPolicy.WaitFor }),
			NullLogger<ElasticsearchInboxStore>.Instance, context.HasTenant ? context : UntenantedContext.Instance);
	}

	protected override IDisposable HoldInitialization(IInboxStore store)
	{
		var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		Field(store, "_indexReady").SetValue(store, false);
		Field(store, "_indexCheck").SetValue(store, completion.Task);
		return new InitializationGate(() =>
		{
			Field(store, "_indexReady").SetValue(store, true);
			Field(store, "_indexCheck").SetValue(store, null);
			completion.SetResult();
		});
	}
}
