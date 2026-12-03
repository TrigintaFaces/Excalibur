// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Cdc.Firestore;

using Google.Cloud.Firestore;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Excalibur.Data.Firestore.Tests.Firestore.Cdc;

/// <summary>
/// The Firestore processor refuses a manual batch, by name, before it reads anything.
/// </summary>
/// <remarks>
/// The path it replaces reported a positive count, never advanced its checkpoint, and within one sweep
/// passed over documents its own position had moved beyond, all without an error. A sound manual traversal
/// does not exist in this provider yet, so the call says so and names the path that works. RED input: the
/// previous traversal, which went on to query Firestore instead of refusing.
/// </remarks>
[Trait("Category", TestCategories.Unit)]
[Trait("Component", "Firestore")]
public sealed class FirestoreCdcBatchPathRefusalShould
{
	[Fact]
	public async Task RefuseAManualBatchAndNameTheListener()
	{
		var store = A.Fake<IFirestoreCdcStateStore>();
		var handled = 0;
		var processor = new FirestoreCdcProcessor(
			new FirestoreDbBuilder
			{
				ProjectId = "batch-refusal-arm",
				Endpoint = "localhost:1",
				ChannelCredentials = Grpc.Core.ChannelCredentials.Insecure,
			}.Build(),
			Options.Create(new FirestoreCdcOptions { CollectionPath = "orders", ProcessorName = "batch-refusal-arm" }),
			store,
			NullLogger<FirestoreCdcProcessor>.Instance);

		await using (processor.ConfigureAwait(false))
		{
			var refusal = await Should.ThrowAsync<NotSupportedException>(() => processor.ProcessBatchAsync(
				(_, _) =>
				{
					handled++;
					return Task.CompletedTask;
				},
				CancellationToken.None));

			refusal.Message.ShouldContain(nameof(FirestoreCdcProcessor.StartAsync));
		}

		handled.ShouldBe(0);
		A.CallTo(store).MustNotHaveHappened();
	}
}
