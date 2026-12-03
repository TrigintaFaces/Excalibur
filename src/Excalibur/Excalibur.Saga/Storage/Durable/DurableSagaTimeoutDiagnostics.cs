// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Saga.Diagnostics;

using Microsoft.Extensions.Logging;

namespace Excalibur.Saga.Storage.Durable;

/// <summary>Reports a timeout scope that a claim poll skipped because it could not be read or written.</summary>
internal static partial class DurableSagaTimeoutDiagnostics
{
	private static readonly Meter Meter = new(TelemetrySagaStoreDecorator.MeterName);
	private static readonly Counter<long> SkippedScopes = Meter.CreateCounter<long>(
		"excalibur.saga.timeout_scope_faults",
		description: "Saga timeout scopes a claim poll skipped because their document could not be read or written.");

	internal static void ScopeSkipped(ILogger logger, string target, string tenantId, string sagaKey, DateTimeOffset retryAfter,
		Exception error)
	{
		// Observers are independent: neither may fail the poll that is reporting the fault, or silence the other.
		try { SkippedScopes.Add(1, new KeyValuePair<string, object?>("target", target)); }
		catch (Exception observer) when (observer is not (AccessViolationException or StackOverflowException)) { }
		try { LogScopeSkipped(logger, tenantId, sagaKey, retryAfter, error); }
		catch (Exception observer) when (observer is not (AccessViolationException or StackOverflowException)) { }
	}

	[LoggerMessage(SagaEventId.TimeoutScopeSkipped, LogLevel.Warning,
		"Saga timeout scope {TenantId}/{SagaKey} could not be claimed and is skipped until {RetryAfter}; other scopes are still claimed. Its timers stay stored and are claimed once the scope can be read and written again.",
		EventName = "SagaTimeoutScopeSkipped")]
	private static partial void LogScopeSkipped(ILogger logger, string tenantId, string sagaKey, DateTimeOffset retryAfter, Exception error);
}
