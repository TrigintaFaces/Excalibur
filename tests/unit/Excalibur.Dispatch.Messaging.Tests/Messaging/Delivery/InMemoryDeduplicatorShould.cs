// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Options.Delivery;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery;

/// <summary>
///     Tests for the <see cref="InMemoryDeduplicator" /> class.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class InMemoryDeduplicatorShould : IDisposable
{
	private static readonly TimeSpan ShortExpiry = TimeSpan.FromMilliseconds(100);
	private static readonly TimeSpan ExpirationTimeout = TimeSpan.FromSeconds(30);

	private readonly InMemoryDeduplicator _sut;

	public InMemoryDeduplicatorShould()
	{
		var options = Microsoft.Extensions.Options.Options.Create(new InMemoryDeduplicatorOptions
		{
			EnableAutomaticCleanup = false,
			CleanupInterval = TimeSpan.FromHours(1),
		});
		_sut = new InMemoryDeduplicator(
			options, new global::Tests.Shared.Helpers.TestMeterFactory(), null,
			NullLogger<InMemoryDeduplicator>.Instance);
	}

	[Fact]
	public void ThrowArgumentNullExceptionForNullOptions() =>
		Should.Throw<ArgumentNullException>(() => new InMemoryDeduplicator(
			null!, new global::Tests.Shared.Helpers.TestMeterFactory(), null, NullLogger<InMemoryDeduplicator>.Instance));

	[Fact]
	public void ThrowArgumentNullExceptionForNullLogger() =>
		Should.Throw<ArgumentNullException>(() => new InMemoryDeduplicator(
			Microsoft.Extensions.Options.Options.Create(new InMemoryDeduplicatorOptions()), new global::Tests.Shared.Helpers.TestMeterFactory(), null, null!));

	[Fact]
	public async Task ReturnFalseForNewMessage()
	{
		var result = await _sut.IsDuplicateAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		result.ShouldBeFalse();
	}

	[Fact]
	public async Task ReturnTrueForDuplicateMessage()
	{
		await _sut.MarkProcessedAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		var result = await _sut.IsDuplicateAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		result.ShouldBeTrue();
	}

	[Fact]
	public async Task ReturnFalseForExpiredMessage()
	{
		await _sut.MarkProcessedAsync("msg-1", ShortExpiry, CancellationToken.None).ConfigureAwait(false);

		var expired = await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
				async () => !await _sut.IsDuplicateAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false),
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(ExpirationTimeout),
				TimeSpan.FromMilliseconds(100))
			.ConfigureAwait(false);
		expired.ShouldBeTrue("Expected deduplication entry to expire within timeout.");

		var result = await _sut.IsDuplicateAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		result.ShouldBeFalse();
	}

	[Fact]
	public async Task ThrowForNullOrWhiteSpaceMessageIdOnIsDuplicate()
	{
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.IsDuplicateAsync(null!, TimeSpan.FromMinutes(1), CancellationToken.None)).ConfigureAwait(false);
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.IsDuplicateAsync("  ", TimeSpan.FromMinutes(1), CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task ThrowForZeroOrNegativeExpiryOnIsDuplicate() =>
		await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
			_sut.IsDuplicateAsync("msg-1", TimeSpan.Zero, CancellationToken.None)).ConfigureAwait(false);

	[Fact]
	public async Task ThrowForNullOrWhiteSpaceMessageIdOnMarkProcessed()
	{
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.MarkProcessedAsync(null!, TimeSpan.FromMinutes(1), CancellationToken.None)).ConfigureAwait(false);
		await Should.ThrowAsync<ArgumentException>(() =>
			_sut.MarkProcessedAsync("", TimeSpan.FromMinutes(1), CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task ThrowForZeroOrNegativeExpiryOnMarkProcessed() =>
		await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
			_sut.MarkProcessedAsync("msg-1", TimeSpan.Zero, CancellationToken.None)).ConfigureAwait(false);

	[Fact]
	public async Task CleanupExpiredEntries()
	{
		await _sut.MarkProcessedAsync("msg-1", ShortExpiry, CancellationToken.None).ConfigureAwait(false);
		await _sut.MarkProcessedAsync("msg-2", ShortExpiry, CancellationToken.None).ConfigureAwait(false);
		await _sut.MarkProcessedAsync("msg-3", TimeSpan.FromHours(1), CancellationToken.None).ConfigureAwait(false);

		var removed = 0;
		var totalRemoved = 0;
		var cleaned = await global::Tests.Shared.Infrastructure.WaitHelpers.WaitUntilAsync(
				async () =>
				{
					removed = await _sut.CleanupExpiredEntriesAsync(CancellationToken.None).ConfigureAwait(false);
					totalRemoved += removed;
					return totalRemoved >= 2;
				},
				global::Tests.Shared.Infrastructure.TestTimeouts.Scale(ExpirationTimeout),
				TimeSpan.FromMilliseconds(100))
			.ConfigureAwait(false);
		cleaned.ShouldBeTrue("Expected cleanup to remove expired entries within timeout.");
		totalRemoved.ShouldBeGreaterThanOrEqualTo(2);
	}

	[Fact]
	public async Task ReturnStatistics()
	{
		await _sut.MarkProcessedAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		await _sut.IsDuplicateAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		await _sut.IsDuplicateAsync("msg-2", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);

		var stats = _sut.GetStatistics();
		stats.TrackedMessageCount.ShouldBe(1);
		stats.TotalChecks.ShouldBe(2);
		stats.DuplicatesDetected.ShouldBe(1);
		stats.EstimatedMemoryUsageBytes.ShouldBeGreaterThan(0);
	}

	[Fact]
	public async Task ClearAllEntries()
	{
		await _sut.MarkProcessedAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		await _sut.MarkProcessedAsync("msg-2", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);

		await _sut.ClearAsync(CancellationToken.None).ConfigureAwait(false);

		var stats = _sut.GetStatistics();
		stats.TrackedMessageCount.ShouldBe(0);
	}

	[Fact]
	public void DisposeMultipleTimesSafely()
	{
		var opts = Microsoft.Extensions.Options.Options.Create(new InMemoryDeduplicatorOptions());
		var instance = new InMemoryDeduplicator(opts, new global::Tests.Shared.Helpers.TestMeterFactory(), null, NullLogger<InMemoryDeduplicator>.Instance);
		Should.NotThrow(() =>
		{
			instance.Dispose();
			instance.Dispose();
		});
	}

	[Fact]
	public async Task HandleConcurrentMarksCorrectly()
	{
		var tasks = Enumerable.Range(0, 100)
			.Select(i => _sut.MarkProcessedAsync($"msg-{i}", TimeSpan.FromMinutes(5), CancellationToken.None));

		await Task.WhenAll(tasks).ConfigureAwait(false);

		var stats = _sut.GetStatistics();
		stats.TrackedMessageCount.ShouldBe(100);
	}

	// ========================================
	// bd-t33cz2 (ADR-336): capacity guard fails CLOSED — never silently admits-without-dedup.
	// Independent engage-test (author!=impl, TestsDeveloper, clause-4 carried). RED on the pre-fix impl
	// that admitted untrackable messages at capacity; GREEN on the fail-closed committed impl.
	// ========================================

	private static InMemoryDeduplicator CreateCappedDeduplicator(int maxEntries) =>
		new InMemoryDeduplicator(
			Microsoft.Extensions.Options.Options.Create(new InMemoryDeduplicatorOptions
			{
				EnableAutomaticCleanup = false,
				CleanupInterval = TimeSpan.FromHours(1),
				MaxEntries = maxEntries,
			}), new global::Tests.Shared.Helpers.TestMeterFactory(), null,
			NullLogger<InMemoryDeduplicator>.Instance);

	[Fact]
	public async Task FailClosedOnMarkProcessedWhenAtCapacity()
	{
		using var sut = CreateCappedDeduplicator(maxEntries: 1);
		await sut.MarkProcessedAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);

		await Should.ThrowAsync<DeduplicationCapacityExceededException>(() =>
			sut.MarkProcessedAsync("msg-2", TimeSpan.FromMinutes(5), CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task FailClosedOnIsDuplicateForUntrackedMessageWhenAtCapacity()
	{
		using var sut = CreateCappedDeduplicator(maxEntries: 1);
		await sut.MarkProcessedAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);

		await Should.ThrowAsync<DeduplicationCapacityExceededException>(() =>
			sut.IsDuplicateAsync("msg-2", TimeSpan.FromMinutes(5), CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task FailClosedOnClaimWhenAtCapacityRatherThanReportADuplicate()
	{
		// The intent of this arm is unchanged — an untrackable claim must NOT be granted. What changed is
		// the mechanism it pins. Returning null denied the claim but said it through the one value the
		// contract reserves for "already present", so the inbox middleware acknowledged a never-seen
		// message as a duplicate. Throwing denies the claim without asserting something false, and it
		// matches the sibling paths on this type, which already throw at capacity.
		using var sut = CreateCappedDeduplicator(maxEntries: 1);
		(await sut.TryClaimAsync("claim-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false))
			.ShouldNotBeNull();

		_ = await Should.ThrowAsync<DeduplicationCapacityExceededException>(() =>
			sut.TryClaimAsync("claim-2", TimeSpan.FromMinutes(5), CancellationToken.None)).ConfigureAwait(false);
	}

	[Fact]
	public async Task StillGrantAClaimAtCapacityForAnAlreadyTrackedId()
	{
		// LIVENESS pair for the arm above: failing closed must not mean failing always. An id already in
		// the map costs no new entry, so capacity is irrelevant to it and the deduplicator must still
		// answer — here, by refusing it as the genuine duplicate it is rather than by throwing.
		using var sut = CreateCappedDeduplicator(maxEntries: 1);
		(await sut.TryClaimAsync("claim-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false))
			.ShouldNotBeNull();

		(await sut.TryClaimAsync("claim-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false))
			.ShouldBeNull("an id already tracked is a real duplicate, not a capacity failure");
	}

	[Fact]
	public async Task StillDetectAnAlreadyTrackedDuplicateAtCapacity()
	{
		using var sut = CreateCappedDeduplicator(maxEntries: 1);
		await sut.MarkProcessedAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);

		(await sut.IsDuplicateAsync("msg-1", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false))
			.ShouldBeTrue();
	}

	[Fact]
	public async Task RecordALapsedHoldersCompletion_AndKeepItThroughTheSuccessorsRelease()
	{
		// The first delivery's claim lapses and a redelivery takes over. The first then succeeds: its effects
		// happened, so its completion is recorded. The redelivery fails and releases its own claim: that must
		// not erase the completion, and a third delivery must be refused as a duplicate.
		var first = (await _sut.TryClaimAsync("msg-lapse", ShortExpiry, CancellationToken.None).ConfigureAwait(false))
			.ShouldNotBeNull();

		LeaseToken? second = null;
		var deadline = DateTime.UtcNow + global::Tests.Shared.Infrastructure.TestTimeouts.Scale(ExpirationTimeout);
		while (second is null && DateTime.UtcNow < deadline)
		{
			await Task.Delay(20).ConfigureAwait(false);
			second = await _sut.TryClaimAsync("msg-lapse", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
		}

		second.ShouldNotBeNull("the lapsed claim must be taken over by the redelivery");

		// Liveness of the fence: the lapsed holder cannot release the successor's live claim.
		(await _sut.ReleaseAsync("msg-lapse", first, CancellationToken.None).ConfigureAwait(false)).ShouldBeFalse();

		(await _sut.CompleteAsync("msg-lapse", first, CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue(
			"the first delivery's handler finished; its completion must be recorded although its claim lapsed");
		_ = await _sut.ReleaseAsync("msg-lapse", second.Value, CancellationToken.None).ConfigureAwait(false);

		(await _sut.IsCompletedAsync("msg-lapse", CancellationToken.None).ConfigureAwait(false)).ShouldBeTrue(
			"the successor's release must not erase a recorded completion");
		(await _sut.TryClaimAsync("msg-lapse", TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false))
			.ShouldBeNull("a third delivery of a completed message must be refused");
	}

	public void Dispose() => _sut.Dispose();
}
