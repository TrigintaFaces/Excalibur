// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Cdc.Firestore;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Firestore;

/// <summary>
/// Real-Firestore-emulator lock: a saved checkpoint decides where a restarted processor resumes, and a
/// configured <see cref="FirestoreCdcOptions.StartPosition"/> applies only to a consumer with no checkpoint.
/// </summary>
/// <remarks>
/// The safety arm checkpoints one change, writes a second while the processor is down, and restarts with
/// <c>StartPosition = Now</c> taken at the restart. Letting the start position win filters the second change out
/// for good, because it is stamped before "now"; resuming from the checkpoint delivers it. The liveness arm
/// proves the start position still applies to a fresh consumer. Never skipped.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("SubComponent", "CdcResumePrecedence")]
[Collection(FirestoreCdcStateStoreTestCollection.CollectionName)]
public sealed class FirestoreCdcResumePrecedenceIntegrationShould
{
	private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

	private readonly FirestoreCdcStateStoreContainerFixture _fixture;

	public FirestoreCdcResumePrecedenceIntegrationShould(FirestoreCdcStateStoreContainerFixture fixture) =>
		_fixture = fixture;

	[Fact]
	public async Task ResumeFromTheSavedCheckpoint_WhenAStartPositionIsConfigured()
	{
		_fixture.DockerAvailable.ShouldBeTrue("this lock is about real Firestore delivery and is never skipped.");

		var collectionPath = $"cdc_resume_{Guid.NewGuid():N}";
		var processorName = $"resume-{Guid.NewGuid():N}";
		var collection = _fixture.Db.Collection(collectionPath);

		_ = await collection.Document("first").SetAsync(new Dictionary<string, object> { ["n"] = 1 });
		var firstRun = new ConcurrentQueue<string>();
		await using (var first = CreateProcessor(collectionPath, processorName, startPosition: null))
		{
			await RunUntilAsync(first, firstRun, "first");

			// Handling a change does not checkpoint it. The processor persists a position only when the
			// consumer confirms one -- the same contract DynamoDbCdcProcessor has, and its sibling arm
			// confirms here too. Without this the first run saves nothing, the restart legitimately has no
			// saved position, StartPosition correctly applies, and the arm fails having proved only that it
			// forgot to checkpoint.
			await first.ConfirmPositionAsync(
				await first.GetCurrentPositionAsync(CancellationToken.None), CancellationToken.None);
		}

		firstRun.ShouldContain("first", "control: the first change must be handled and checkpointed");

		// Written while the processor is down.
		_ = await collection.Document("second").SetAsync(new Dictionary<string, object> { ["n"] = 2 });
		await Task.Delay(TimeSpan.FromMilliseconds(50)); // delay-ok: "now" must be strictly after the second write

		var secondRun = new ConcurrentQueue<string>();
		await using (var restarted = CreateProcessor(
			collectionPath, processorName, startPosition: FirestoreCdcPosition.Now(collectionPath)))
		{
			await RunUntilAsync(restarted, secondRun, "second");
		}

		secondRun.ShouldContain(
			"second",
			"the change written while the processor was down was skipped: the configured StartPosition overrode the saved checkpoint");
	}

	[Fact]
	public async Task ApplyTheStartPosition_ToAConsumerWithNoCheckpoint()
	{
		_fixture.DockerAvailable.ShouldBeTrue("this lock is about real Firestore delivery and is never skipped.");

		var collectionPath = $"cdc_fresh_{Guid.NewGuid():N}";
		var collection = _fixture.Db.Collection(collectionPath);

		_ = await collection.Document("before-start").SetAsync(new Dictionary<string, object> { ["n"] = 1 });
		await Task.Delay(TimeSpan.FromMilliseconds(50)); // delay-ok: "now" must be strictly after the write

		var seen = new ConcurrentQueue<string>();
		await using var fresh = CreateProcessor(
			collectionPath, $"fresh-{Guid.NewGuid():N}", startPosition: FirestoreCdcPosition.Now(collectionPath));

		using var stopping = new CancellationTokenSource();
		var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var run = fresh.StartAsync(
			(change, _) =>
			{
				seen.Enqueue(change.DocumentId);
				if (change.DocumentId == "after-start")
				{
					delivered.TrySetResult();
				}

				return Task.CompletedTask;
			},
			stopping.Token);

		await Task.Delay(TimeSpan.FromSeconds(1)); // delay-ok: let the listener attach before the next write
		_ = await collection.Document("after-start").SetAsync(new Dictionary<string, object> { ["n"] = 2 });
		_ = await Task.WhenAny(delivered.Task, Task.Delay(Window));
		await StopAsync(stopping, run);

		// CONTROL: a consumer with no start position sees the earlier document, so its absence above is the
		// start position at work rather than a listener that saw nothing.
		var fromBeginning = new ConcurrentQueue<string>();
		await using (var reader = CreateProcessor(collectionPath, $"control-{Guid.NewGuid():N}", startPosition: null))
		{
			await RunUntilAsync(reader, fromBeginning, "before-start");
		}

		fromBeginning.ShouldContain("before-start", "control: a consumer starting from the beginning must see the earlier document");
		seen.ShouldContain("after-start", "liveness: a fresh consumer still reads changes after its start position");
		seen.ShouldNotContain("before-start", "a fresh consumer must honour StartPosition = Now");
	}

	private static async Task RunUntilAsync(FirestoreCdcProcessor processor, ConcurrentQueue<string> seen, string expected)
	{
		using var stopping = new CancellationTokenSource();
		var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var run = processor.StartAsync(
			(change, _) =>
			{
				seen.Enqueue(change.DocumentId);
				if (change.DocumentId == expected)
				{
					delivered.TrySetResult();
				}

				return Task.CompletedTask;
			},
			stopping.Token);

		_ = await Task.WhenAny(delivered.Task, Task.Delay(Window));
		await StopAsync(stopping, run);
	}

	private static async Task StopAsync(CancellationTokenSource stopping, Task run)
	{
		await stopping.CancelAsync();
		try
		{
			await run;
		}
		catch (Exception) when (stopping.IsCancellationRequested)
		{
		}
	}

	private FirestoreCdcProcessor CreateProcessor(
		string collectionPath, string processorName, FirestoreCdcPosition? startPosition) =>
		new(
			_fixture.Db,
			Microsoft.Extensions.Options.Options.Create(new FirestoreCdcOptions
			{
				CollectionPath = collectionPath,
				ProcessorName = processorName,
				StartPosition = startPosition,
			}),
			new FirestoreCdcStateStore(_fixture.Db, NullLogger<FirestoreCdcStateStore>.Instance),
			NullLogger<FirestoreCdcProcessor>.Instance);
}
