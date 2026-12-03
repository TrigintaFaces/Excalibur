// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

namespace Excalibur.EventSourcing.Implementation;

/// <summary>
/// The one definition of what <see cref="OutboxStagingStrategy.Auto"/> resolves to. The repository uses it at
/// save and the start-up check uses it to say, before the first save, what that save would do.
/// </summary>
internal static class OutboxStagingResolution
{
	/// <summary>
	/// Returns the strategy a repository runs: an explicit choice unchanged, and for
	/// <see cref="OutboxStagingStrategy.Auto"/> the best the registered infrastructure supports.
	/// </summary>
	internal static OutboxStagingStrategy Resolve(
		OutboxStagingStrategy configured, bool hasTransactionalPair, bool hasOutboxStore) =>
		configured != OutboxStagingStrategy.Auto ? configured
		: hasTransactionalPair ? OutboxStagingStrategy.Transactional
		: hasOutboxStore ? OutboxStagingStrategy.EventuallyConsistent
		: OutboxStagingStrategy.Deferred;
}

/// <summary>
/// One registered event-sourced repository, as the start-up check sees it: the aggregate's name and the
/// per-aggregate option overrides its registration was given.
/// </summary>
/// <param name="AggregateName"> The aggregate type name, used in the refusal message. </param>
/// <param name="Configure"> The per-aggregate overrides, applied over the host-wide options. </param>
internal sealed record RepositoryStagingRegistration(string AggregateName, Action<EventSourcedRepositoryOptions>? Configure);
