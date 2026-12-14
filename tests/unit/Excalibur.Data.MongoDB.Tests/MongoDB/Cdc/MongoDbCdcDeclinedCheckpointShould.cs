// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Cdc.MongoDB;
using Excalibur.Dispatch;

using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Excalibur.Data.Tests.MongoDB.Cdc;

/// <summary>
/// The confirm path must gate its in-memory advance on the outcome the store answers with, not on the save
/// merely returning.
/// </summary>
/// <remarks>
/// <para>
/// This is the provider where getting it wrong loses data rather than merely misreporting. The confirmed
/// position is the resume token the change stream is REOPENED from, so a position recorded on a write that
/// never landed makes the next reconnect resume past changes no checkpoint covers -- and nothing downstream
/// learns. This store's typed save carries a monotonic guard (a resume token sorting before the stored one is
/// not written), and while that save returned plain <c>Task</c> the refusal and the write were the same
/// observation.
/// </para>
/// <para>
/// <b>The first confirm is load-bearing, not setup.</b> A fresh processor's confirmed position is
/// <see cref="MongoDbCdcPosition.Start"/>, so "declined to advance" and "advanced to the start" are the same
/// observation and the arm would pass with no gate in the code. Confirming a real token first is what makes
/// the assertion able to fail.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "CDC")]
public sealed class MongoDbCdcDeclinedCheckpointShould
{
	private static readonly FieldInfo ConfirmedPositionField =
		typeof(MongoDbCdcProcessor)
			.GetField("_confirmedPosition", BindingFlags.NonPublic | BindingFlags.Instance)
		?? throw new InvalidOperationException(
			"'_confirmedPosition' field not found -- the resume-point seam moved; update this lock. "
			+ "GetCurrentPositionAsync reports the traversed position, not the confirmed one, so this field is "
			+ "the only place the confirm decision is observable.");

	/// <summary>
	/// SAFETY: an outcome other than <see cref="CdcPositionSaveOutcome.Advanced"/> leaves the resume point where
	/// it was.
	/// </summary>
	/// <remarks>
	/// The mutation that reddens it: test the outcome as "not a refusal" rather than for
	/// <see cref="CdcPositionSaveOutcome.Advanced"/> by name (which readmits
	/// <see cref="CdcPositionSaveOutcome.Unknown"/>), or drop the gate entirely.
	/// </remarks>
	[Theory]
	[InlineData(CdcPositionSaveOutcome.Unknown)]
	[InlineData(CdcPositionSaveOutcome.Contended)]
	[InlineData(CdcPositionSaveOutcome.RefusedAsStale)]
	public async Task Not_move_the_resume_point_when_the_store_declined_the_write(CdcPositionSaveOutcome declined)
	{
		var outcome = CdcPositionSaveOutcome.Advanced;
		var store = A.Fake<IMongoDbCdcStateStore>();
		A.CallTo(() => store.SavePositionAsync(A<string>._, A<MongoDbCdcPosition>._, A<CancellationToken>._))
			.ReturnsLazily(() => Task.FromResult(outcome));

		using var processor = BuildProcessor(store);

		await processor.ConfirmPositionAsync(Position("82000001"), CancellationToken.None);
		outcome = declined;
		await processor.ConfirmPositionAsync(Position("82000002"), CancellationToken.None);

		Confirmed(processor).TokenString.ShouldBe(
			Position("82000001").TokenString,
			$"the store answered {declined}, so the durable resume token is still the first one. Moving the "
			+ "resume point to a token the store never wrote makes the next reopen skip every change between "
			+ "them, permanently and silently.");
	}

	/// <summary>
	/// LIVENESS: <see cref="CdcPositionSaveOutcome.Advanced"/> DOES move the resume point. Without this the gate
	/// could refuse everything and the safety arm above would still pass.
	/// </summary>
	[Fact]
	public async Task Move_the_resume_point_when_the_store_reports_it_advanced()
	{
		var store = A.Fake<IMongoDbCdcStateStore>();
		A.CallTo(() => store.SavePositionAsync(A<string>._, A<MongoDbCdcPosition>._, A<CancellationToken>._))
			.Returns(CdcPositionSaveOutcome.Advanced);

		using var processor = BuildProcessor(store);

		await processor.ConfirmPositionAsync(Position("82000001"), CancellationToken.None);
		await processor.ConfirmPositionAsync(Position("82000002"), CancellationToken.None);

		Confirmed(processor).TokenString.ShouldBe(
			Position("82000002").TokenString,
			"a store that took the checkpoint must move the resume point. A gate that refuses every outcome "
			+ "satisfies the safety arm and ships a processor that replays from the same point forever.");
	}

	private static MongoDbCdcPosition Confirmed(MongoDbCdcProcessor processor) =>
		(MongoDbCdcPosition)ConfirmedPositionField.GetValue(processor)!;

	private static MongoDbCdcPosition Position(string data) =>
		new(new BsonDocument("_data", data));

	private static MongoDbCdcProcessor BuildProcessor(IMongoDbCdcStateStore store) =>
		new(
			A.Fake<IMongoClient>(),
			Options.Create(new MongoDbCdcOptions
			{
				DatabaseName = "excalibur",
				ProcessorId = "declined-checkpoint-arm",
			}),
			store,
			NullLogger<MongoDbCdcProcessor>.Instance);
}
