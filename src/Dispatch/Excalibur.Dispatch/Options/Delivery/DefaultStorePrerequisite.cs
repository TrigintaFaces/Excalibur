// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Options.Delivery;

/// <summary>
/// The refusals reported at start-up when delivery was configured and no store is registered under the
/// <c>"default"</c> key. One wording per store, shared by every validator that needs the store.
/// </summary>
internal static class DefaultStorePrerequisite
{
	internal const string MissingOutboxStore =
		"No outbox store is registered. Outbox delivery was configured, but nothing registered an IOutboxStore under "
		+ "the \"default\" key. Register one with its provider's registration method (for example "
		+ "AddSqlServerOutboxStore(...), or UseSqlServer(...) on the outbox builder), or pass a store type with a "
		+ "public constructor to AddOutbox<TStore>(). AddExactlyOnceMessaging() without type arguments registers no "
		+ "store.";

	internal const string MissingInboxStore =
		"No inbox store is registered. Inbox delivery was configured, but nothing registered an IInboxStore under "
		+ "the \"default\" key. Register one with its provider's registration method (for example "
		+ "AddSqlServerInboxStore(...), or UseSqlServer(...) on the inbox builder), or pass a store type with a "
		+ "public constructor to AddInbox<TStore>(). AddExactlyOnceMessaging() without type arguments registers no "
		+ "store.";
}
