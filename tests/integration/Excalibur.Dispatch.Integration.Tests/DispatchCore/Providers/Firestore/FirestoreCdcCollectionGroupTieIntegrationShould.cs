// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;

using Excalibur.Cdc.Firestore;

using Microsoft.Extensions.Logging.Abstractions;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Firestore;

/// <summary>
/// Over a collection group, two documents that share an id under different parents and were written in one
/// commit are both delivered, across a crash between them.
/// </summary>
/// <remarks>
/// They share an update time and a document id, so a checkpoint ordered by (update time, document id) cannot
/// tell them apart: once the first is confirmed the second is "not after" the checkpoint and is never
/// delivered. The order must use the full document path for a collection group. Real emulator, never skipped.
/// Mutant: order and compare by the bare document id again and the resumed processor never sees the second.
/// </remarks>
[Trait("Category", "Integration")]
[Trait("Component", "Core")]
[Trait("SubComponent", "CdcCollectionGroup")]
[Collection(FirestoreCdcStateStoreTestCollection.CollectionName)]
public sealed class FirestoreCdcCollectionGroupTieIntegrationShould
{
	private readonly FirestoreCdcStateStoreContainerFixture _fixture;

	public FirestoreCdcCollectionGroupTieIntegrationShould(FirestoreCdcStateStoreContainerFixture fixture) =>
		_fixture = fixture;

	[Fact]
	public async Task Deliver_both_documents_that_share_an_id_and_a_commit_across_a_crash_between_them()
	{
		_fixture.DockerAvailable.ShouldBeTrue("this lock is about real Firestore delivery and is never skipped.");

		var group = $"cdc_group_{Guid.NewGuid():N}";
		var processorName = $"group-{Guid.NewGuid():N}";
		var parents = _fixture.Db.Collection($"cdc_group_parents_{Guid.NewGuid():N}");

		// One commit, so both documents carry the same update time; the same id under two parents.
		var batch = _fixture.Db.StartBatch();
		_ = batch.Set(parents.Document("p1").Collection(group).Document("same"), new Dictionary<string, object> { ["n"] = 1L });
		_ = batch.Set(parents.Document("p2").Collection(group).Document("same"), new Dictionary<string, object> { ["n"] = 2L });
		_ = await batch.CommitAsync();

		var handled = new ConcurrentQueue<long>();

		await using (var first = CreateProcessor(group, processorName))
		{
			var calls = 0;
			var run = first.StartAsync(
				(change, _) =>
				{
					if (Interlocked.Increment(ref calls) == 2)
					{
						throw new InvalidOperationException("simulated crash between the two documents");
					}

					handled.Enqueue((long)change.DocumentData!["n"]);
					return Task.CompletedTask;
				},
				CancellationToken.None);

			var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60)));
			finished.ShouldBe(run, "the simulated crash must stop the first processor");
			_ = await Should.ThrowAsync<InvalidOperationException>(() => run);
		}

		handled.Count.ShouldBe(1, "exactly one of the two was handled before the crash");

		using var stopping = new CancellationTokenSource();
		var bothHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var ids = new ConcurrentQueue<string>();
		await using var second = CreateProcessor(group, processorName);
		var resumed = second.StartAsync(
			(change, _) =>
			{
				handled.Enqueue((long)change.DocumentData!["n"]);
				ids.Enqueue(change.DocumentId);
				if (handled.Contains(1L) && handled.Contains(2L))
				{
					bothHandled.TrySetResult();
				}

				return Task.CompletedTask;
			},
			stopping.Token);

		var done = await Task.WhenAny(bothHandled.Task, Task.Delay(TimeSpan.FromSeconds(30)));

		done.ShouldBe(
			bothHandled.Task,
			$"handled across the crash: [{string.Join(", ", handled)}]. Both documents must be handled; the one "
			+ "that ties with the confirmed position is otherwise never delivered.");
		ids.ShouldAllBe(
			id => id.Contains('/', StringComparison.Ordinal),
			"a collection-group change names its document by path, since the bare id is not unique");

		await stopping.CancelAsync();
		try
		{
			await resumed;
		}
		catch (Exception) when (stopping.IsCancellationRequested)
		{
		}
	}

	private FirestoreCdcProcessor CreateProcessor(string group, string processorName) =>
		new(
			_fixture.Db,
			Microsoft.Extensions.Options.Options.Create(new FirestoreCdcOptions
			{
				CollectionPath = group,
				UseCollectionGroup = true,
				ProcessorName = processorName,
			}),
			new FirestoreCdcStateStore(_fixture.Db, NullLogger<FirestoreCdcStateStore>.Instance),
			NullLogger<FirestoreCdcProcessor>.Instance);
}
