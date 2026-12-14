// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Middleware.Inbox;
using Excalibur.Dispatch.Options.Configuration;
using Excalibur.Dispatch.Serialization;

using FakeItEasy;

using Microsoft.Extensions.Logging.Abstractions;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.Tests.Middleware.Inbox;

/// <summary>
/// A store that offers only the claim protocol (neither the lease nor the scoped transaction) is admitted
/// through its atomic claim, never through a read of the entry followed by a decision on this host's clock.
/// The read-then-decide path re-admitted a Processing entry once its last attempt looked older than the
/// processing timeout locally, so two redeliveries after the timeout both ran the handler.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class InboxClaimProtocolAdmissionShould
{
	private const string MessageId = "claim-only-msg";
	private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

	[Fact]
	public async Task NotReadmitAProcessingEntry_WhoseLastAttemptLooksExpiredOnTheLocalClock()
	{
		var store = new ClaimOnlyStore();
		store.Seed(new InboxEntry { Status = InboxStatus.Processing, LastAttemptAt = DateTimeOffset.UtcNow - (2 * Timeout) });

		var invoked = 0;
		var result = await CreateMiddleware(store.Fake).InvokeAsync(
			new TestMessage(), CreateContext(), Next(() => Interlocked.Increment(ref invoked)), CancellationToken.None);

		invoked.ShouldBe(0, "a claim never expires on a local clock; the holder still owns the entry");
		result.Succeeded.ShouldBeFalse();
		result.Disposition.ShouldBe(MessageDisposition.InFlightElsewhere);
	}

	[Fact]
	public async Task AdmitExactlyOneOfTwoConcurrentDeliveries()
	{
		var store = new ClaimOnlyStore();
		var middleware = CreateMiddleware(store.Fake);
		var invoked = 0;
		using var gate = new SemaphoreSlim(0);

		DispatchRequestDelegate slowHandler = async (_, _, _) =>
		{
			_ = Interlocked.Increment(ref invoked);
			await gate.WaitAsync().ConfigureAwait(false);
			return MessageResult.Success();
		};

		var first = middleware.InvokeAsync(new TestMessage(), CreateContext(), slowHandler, CancellationToken.None).AsTask();
		var second = middleware.InvokeAsync(new TestMessage(), CreateContext(), slowHandler, CancellationToken.None).AsTask();
		// Bounded: the refused delivery returns at once; a broken admission lets both reach the gate.
		_ = await Task.WhenAny(Task.WhenAny(first, second), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
		_ = gate.Release(2);
		var results = await Task.WhenAll(first, second).ConfigureAwait(false);

		invoked.ShouldBe(1, "the claim is the single atomic admission step");
		results.Count(r => r.Succeeded).ShouldBe(1);
		results.Single(r => !r.Succeeded).Disposition.ShouldBe(MessageDisposition.InFlightElsewhere);
	}

	[Fact]
	public async Task ReleaseTheClaimOnFailure_SoARedeliveryIsAdmittedAgain()
	{
		var store = new ClaimOnlyStore();
		var middleware = CreateMiddleware(store.Fake);

		var failed = await middleware.InvokeAsync(
			new TestMessage(), CreateContext(), (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Failed("boom")), CancellationToken.None);
		failed.Succeeded.ShouldBeFalse();

		var invoked = 0;
		var retried = await middleware.InvokeAsync(
			new TestMessage(), CreateContext(), Next(() => Interlocked.Increment(ref invoked)), CancellationToken.None);

		invoked.ShouldBe(1, "a failed handler must not strand the message");
		retried.Succeeded.ShouldBeTrue();
		store.Status.ShouldBe(InboxStatus.Processed);

		var duplicate = await middleware.InvokeAsync(
			new TestMessage(), CreateContext(), Next(() => Interlocked.Increment(ref invoked)), CancellationToken.None);
		invoked.ShouldBe(1);
		duplicate.Succeeded.ShouldBeTrue();
		duplicate.Disposition.ShouldBe(MessageDisposition.SuppressedAsDuplicate);
	}

	[Fact]
	public async Task RefuseAStoreThatOffersNoAtomicAdmission()
	{
		var plain = A.Fake<IInboxStore>();

		_ = await Should.ThrowAsync<InvalidOperationException>(async () =>
			await CreateMiddleware(plain).InvokeAsync(new TestMessage(), CreateContext(), Next(() => { }), CancellationToken.None));
	}

	private static InboxMiddleware CreateMiddleware(IInboxStore store) =>
		new(Microsoft.Extensions.Options.Options.Create(new InboxConfigurationOptions { Enabled = true, ProcessingTimeout = Timeout }),
			store,
			deduplicator: null,
			NullLogger<InboxMiddleware>.Instance,
			Excalibur.Dispatch.UntenantedContext.Instance,
			Microsoft.Extensions.Options.Options.Create(new Excalibur.Dispatch.TenantContextOptions()));

	private static DispatchRequestDelegate Next(Action onInvoke) => (_, _, _) =>
	{
		onInvoke();
		return new ValueTask<IMessageResult>(MessageResult.Success());
	};

	private static IMessageContext CreateContext()
	{
		var context = A.Fake<IMessageContext>();
		_ = A.CallTo(() => context.Items).Returns(new Dictionary<string, object>(StringComparer.Ordinal));
		_ = A.CallTo(() => context.Features).Returns(new Dictionary<Type, object>());
		// The identifier is deliberate setup, so the fixture must also say it was SUPPLIED rather than
		// minted. A context that states no provenance offers no deduplication identity, which would make
		// the message unkeyable and bypass the inbox entirely -- these arms would then assert nothing.
		_ = A.CallTo(() => context.MessageId).Returns(MessageId);
		_ = A.CallTo(() => context.MessageIdWasAssigned).Returns(true);
		return context;
	}

	private sealed class TestMessage : IDispatchMessage;

	/// <summary>A store with the claim protocol's semantics: an insert-if-absent claim, a terminal mark, and a release that deletes.</summary>
	private sealed class ClaimOnlyStore
	{
		private readonly ConcurrentDictionary<string, InboxEntry> _entries = new(StringComparer.Ordinal);

		public ClaimOnlyStore()
		{
			Fake = A.Fake<IInboxStore>(o => o.Implements<IClaimableInboxStore>());
			var claimable = (IClaimableInboxStore)Fake;

			_ = A.CallTo(() => claimable.TryClaimAsync(A<string>._, A<string>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string _, CancellationToken _) =>
					new ValueTask<bool>(_entries.TryAdd(id, new InboxEntry { Status = InboxStatus.Processing })));
			_ = A.CallTo(() => claimable.ReleaseAsync(A<string>._, A<string>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string _, CancellationToken _) =>
				{
					if (_entries.TryGetValue(id, out var e) && e.Status != InboxStatus.Processed)
					{
						_ = _entries.TryRemove(id, out _);
					}

					return ValueTask.CompletedTask;
				});
			_ = A.CallTo(() => Fake.MarkProcessedAsync(A<string>._, A<string>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string _, CancellationToken _) =>
				{
					_entries[id].Status = InboxStatus.Processed;
					return ValueTask.CompletedTask;
				});
			_ = A.CallTo(() => Fake.GetEntryAsync(A<string>._, A<string>._, A<CancellationToken>._))
				.ReturnsLazily((string id, string _, CancellationToken _) =>
					new ValueTask<InboxEntry?>(_entries.TryGetValue(id, out var e) ? e : null));
		}

		public IInboxStore Fake { get; }

		public InboxStatus? Status => _entries.TryGetValue(MessageId, out var e) ? e.Status : null;

		public void Seed(InboxEntry entry) => _entries[MessageId] = entry;
	}
}
