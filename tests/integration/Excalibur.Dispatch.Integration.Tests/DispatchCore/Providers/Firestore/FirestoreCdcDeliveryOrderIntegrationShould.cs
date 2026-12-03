// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Cdc.Firestore;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Firestore;

/// <summary>
/// Real-Firestore-emulator lock: the listener path hands changes to the handler in (update time, document
/// id) order, the order the checkpoint compares, so a crash between two changes of one snapshot cannot
/// leave the lower-stamped one behind the checkpoint.
/// </summary>
/// <remarks>
/// The two documents are written so that their id order and their update-time order disagree: the
/// earlier-written document has the later id. A snapshot lists changes in id order, so handing them over
/// as listed confirms the later-stamped change first; a crash on the second then leaves the earlier-stamped
/// one behind a checkpoint that filters it out on every restart. RED on that code: the earlier-stamped
/// document is never handled successfully.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("SubComponent", "CdcDeliveryOrder")]
[Collection(FirestoreCdcStateStoreTestCollection.CollectionName)]
public sealed class FirestoreCdcDeliveryOrderIntegrationShould
{
	private readonly FirestoreCdcStateStoreContainerFixture _fixture;

	public FirestoreCdcDeliveryOrderIntegrationShould(FirestoreCdcStateStoreContainerFixture fixture) =>
		_fixture = fixture;

	[Fact]
	public async Task Redeliver_the_lower_stamped_change_after_a_crash_between_two_changes_of_one_snapshot()
	{
		_fixture.DockerAvailable.ShouldBeTrue("this lock is about real Firestore delivery and is never skipped.");

		var collectionPath = $"cdc_order_{Guid.NewGuid():N}";
		var processorName = $"order-{Guid.NewGuid():N}";
		var collection = _fixture.Db.Collection(collectionPath);

		// Written first, so stamped earlier -- but its id sorts LAST.
		_ = await collection.Document("z-early").SetAsync(new Dictionary<string, object> { ["n"] = 1 });
		await Task.Delay(TimeSpan.FromMilliseconds(50)); // delay-ok: guarantees two distinct commit times
		_ = await collection.Document("a-late").SetAsync(new Dictionary<string, object> { ["n"] = 2 });

		var handled = new ConcurrentQueue<string>();

		// Run 1: the first change succeeds and is checkpointed; the second "crashes" the processor.
		await using (var first = CreateProcessor(collectionPath, processorName))
		{
			var calls = 0;
			var run = first.StartAsync(
				(change, _) =>
				{
					if (Interlocked.Increment(ref calls) == 2)
					{
						throw new InvalidOperationException("simulated crash between the two changes");
					}

					handled.Enqueue(change.DocumentId);
					return Task.CompletedTask;
				},
				CancellationToken.None);

			var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60)));
			finished.ShouldBe(run, "the simulated crash must stop the first processor");
			_ = await Should.ThrowAsync<InvalidOperationException>(() => run);
		}

		handled.Count.ShouldBe(1);

		// Run 2: a fresh processor resumes from the durable checkpoint.
		using var stopping = new CancellationTokenSource();
		var bothHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		await using var second = CreateProcessor(collectionPath, processorName);
		var resumed = second.StartAsync(
			(change, _) =>
			{
				handled.Enqueue(change.DocumentId);
				if (handled.Contains("z-early") && handled.Contains("a-late"))
				{
					bothHandled.TrySetResult();
				}

				return Task.CompletedTask;
			},
			stopping.Token);

		var done = await Task.WhenAny(bothHandled.Task, Task.Delay(TimeSpan.FromSeconds(30)));

		done.ShouldBe(
			bothHandled.Task,
			$"handled across the crash: [{string.Join(", ", handled)}]. Every change must be handled at least "
			+ "once; a lower-stamped change left behind the checkpoint is never delivered again.");
		handled.First().ShouldBe("z-early", "the lower-stamped change must be handed over first");

		await stopping.CancelAsync();
		try
		{
			await resumed;
		}
		catch (Exception) when (stopping.IsCancellationRequested)
		{
		}
	}

	private FirestoreCdcProcessor CreateProcessor(string collectionPath, string processorName) =>
		new(
			_fixture.Db,
			Microsoft.Extensions.Options.Options.Create(new FirestoreCdcOptions
			{
				CollectionPath = collectionPath,
				ProcessorName = processorName,
			}),
			new FirestoreCdcStateStore(_fixture.Db, NullLogger<FirestoreCdcStateStore>.Instance),
			NullLogger<FirestoreCdcProcessor>.Instance);
}
