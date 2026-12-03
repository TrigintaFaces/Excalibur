// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.Postgres;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.Tests.Postgres.Cdc;

/// <summary>
/// Locks that the processor publishes the CONFIRMED replication position to a caller, never the observed one.
/// </summary>
/// <remarks>
/// <para>
/// <b>The defect this detects lost data silently.</b> The processor previously retained an observed
/// position that advanced for every replication message, even mid-transaction. It now retains only the
/// confirmed position, advanced after a committed transaction was handed to handlers successfully.
/// </para>
/// <para>
/// A caller's only way to checkpoint is this accessor followed by <c>ConfirmPositionAsync</c>. With the
/// observed position, a handler that threw on change 3 of a 5-change transaction left the internal path
/// correctly withholding its acknowledgement, and then the caller durably confirmed a WAL position past
/// change 3 -- so changes 3, 4 and 5 were gone, two of them never even read. No exception and no log.
/// </para>
/// <para>
/// <b>Why these arms reach the property without a replication connection.</b>
/// <c>ConfirmPositionAsync</c> advances the confirmed position directly. The tests require the accessor
/// to report that value, retain the initial start value before confirmation, and track subsequent confirmations.
/// Returning a fixed start value fails <see cref="Report_a_confirmed_position_back_to_the_caller" />.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Core")]
public sealed class PostgresCdcConfirmedPositionShould
{
	/// <summary>
	/// SAFETY: the accessor reports what was confirmed, so a caller cannot confirm past unhandled changes.
	/// </summary>
	/// <remarks>
	/// Returning a fixed start position instead of the confirmed LSN fails this arm.
	/// </remarks>
	[Fact]
	public async Task Report_a_confirmed_position_back_to_the_caller()
	{
		var processor = CreateProcessor();
		var confirmed = new PostgresCdcPosition(new NpgsqlTypes.NpgsqlLogSequenceNumber(0x16B3748UL));

		await processor.ConfirmPositionAsync(confirmed, CancellationToken.None);
		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			confirmed,
			"the accessor must publish the CONFIRMED position. Publishing the observed one -- which advances "
			+ "for every replication message read, including changes a handler never returned on -- lets a "
			+ "caller durably confirm past changes that were never handled, which loses them silently.");
	}

	/// <summary>
	/// LIVENESS: a never-confirmed processor reports the start position rather than refusing or inventing one.
	/// </summary>
	/// <remarks>
	/// Without this, the safety arm above is satisfied by an accessor that throws, or that returns a value
	/// nobody can act on. The start position is the correct answer for a processor that has confirmed
	/// nothing: confirming it replays from the beginning, which is the safe direction.
	/// </remarks>
	[Fact]
	public async Task Report_the_start_position_before_anything_is_confirmed()
	{
		var processor = CreateProcessor();

		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			PostgresCdcPosition.Start,
			"a processor that has confirmed nothing must say so with the start position, not throw and not "
			+ "invent a position. Confirming the start position replays from the beginning, which is safe.");
	}

	/// <summary>
	/// SAFETY: a later confirmation is what the accessor then reports, so the published value tracks progress.
	/// </summary>
	/// <remarks>
	/// Pairs with the first arm: that one proves the accessor reads the confirmed field at all, this one
	/// proves it is not latched to the first value it ever saw. An accessor returning a constant would pass
	/// the first arm alone.
	/// </remarks>
	[Fact]
	public async Task Report_the_latest_confirmation_rather_than_the_first()
	{
		var processor = CreateProcessor();
		var first = new PostgresCdcPosition(new NpgsqlTypes.NpgsqlLogSequenceNumber(0x1000UL));
		var later = new PostgresCdcPosition(new NpgsqlTypes.NpgsqlLogSequenceNumber(0x2000UL));

		await processor.ConfirmPositionAsync(first, CancellationToken.None);
		await processor.ConfirmPositionAsync(later, CancellationToken.None);
		var published = await processor.GetCurrentPositionAsync(CancellationToken.None);

		published.ShouldBe(
			later,
			"the accessor must track the latest confirmation. One latched to the first value would pass the "
			+ "safety arm above while reporting a stale position forever, which redelivers without bound.");
	}

	private static PostgresCdcProcessor CreateProcessor() =>
		new(
			Options.Create(new PostgresCdcOptions
			{
				ConnectionString = "Host=localhost;Database=test;Username=test;Password=test",
				ProcessorId = "confirmed-position-arm",
				ReplicationSlotName = "confirmed_position_arm",
				PublicationName = "confirmed_position_arm_pub",
			}),
			new RecordingStateStore(),
			NullLogger<PostgresCdcProcessor>.Instance);

	/// <summary>
	/// Accepts every save. The arms are about which FIELD the accessor publishes, so the store only has to
	/// let <c>ConfirmPositionAsync</c> reach its field assignment without touching a database.
	/// </summary>
	private sealed class RecordingStateStore : IPostgresCdcStateStore
	{
		public Task<PostgresCdcPosition> GetLastPositionAsync(
			string processorId, string slotName, CancellationToken cancellationToken) =>
			Task.FromResult(PostgresCdcPosition.Start);

		public Task<CdcPositionSaveOutcome> SavePositionAsync(
			string processorId, string slotName, PostgresCdcPosition position, CancellationToken cancellationToken) =>
			Task.FromResult(CdcPositionSaveOutcome.Advanced);

		public Task<ChangePosition?> GetPositionAsync(string consumerId, CancellationToken cancellationToken) =>
			Task.FromResult<ChangePosition?>(null);

		public Task<CdcPositionSaveOutcome> SavePositionAsync(
			string consumerId, ChangePosition position, CancellationToken cancellationToken) =>
			Task.FromResult(CdcPositionSaveOutcome.Advanced);

		public Task<bool> DeletePositionAsync(string consumerId, CancellationToken cancellationToken) =>
			Task.FromResult(true);

		public async IAsyncEnumerable<(string ConsumerId, ChangePosition Position)> GetAllPositionsAsync(
			[System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
		{
			await Task.CompletedTask.ConfigureAwait(false);
			yield break;
		}

		public Task<IReadOnlyList<PostgresCdcStateEntry>> GetAllStatesAsync(
			string processorId, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyList<PostgresCdcStateEntry>>([]);

		public Task SaveStateAsync(PostgresCdcStateEntry entry, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public Task ClearStateAsync(string processorId, CancellationToken cancellationToken) =>
			Task.CompletedTask;

		public void Dispose()
		{
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}
