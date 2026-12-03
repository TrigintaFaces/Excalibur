// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Inbox.Firestore;
using Excalibur.Testing.Conformance;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Shouldly;

namespace Excalibur.Integration.Tests.Data.Inbox;

/// <summary>
/// A Firestore inbox entry whose holder never returned is re-admitted once its processing timeout passes,
/// and not before. Real Firestore emulator.
/// </summary>
[Collection(FirestoreInboxStoreTestCollection.CollectionName)]
[Trait("Category", "Integration")]
[Trait("Database", "Firestore")]
[Trait("Component", "Inbox")]
public sealed class FirestoreInboxStoreCrashedHolderShould(FirestoreInboxStoreContainerFixture fixture)
{
	[Fact]
	public async Task ProcessACrashedHoldersMessageExactlyOnceAfterTheTimeout()
	{
		fixture.DockerAvailable.ShouldBeTrue("Firestore emulator is required; never skipped. " + fixture.InitializationError);
		var store = new FirestoreInboxStore(
			fixture.Db,
			Options.Create(new FirestoreInboxOptions { ProjectId = fixture.ProjectId, CollectionName = fixture.CollectionName }),
			NullLogger<FirestoreInboxStore>.Instance,
			new ConformanceAmbientTenantContext());

		await InboxCrashedHolderRecovery.RunAsync(store).ConfigureAwait(false);
	}
}
