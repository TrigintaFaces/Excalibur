// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Xunit;

namespace Excalibur.Saga.Tests.Collections;

/// <summary>
/// Serializes test classes that read or reset the process-wide <c>SagaMetrics</c> active-handler counts.
/// </summary>
/// <remarks>
/// <c>SagaMetricsShould</c> calls <c>SagaMetrics.ResetActiveCounts()</c> in its constructor and
/// <c>Dispose</c>. Running in parallel with <c>SagaExecutionMetricsShould</c>, that reset erased the
/// gauge entry for handlers still in flight, so the next observation emitted no measurement for the
/// saga type and the balance assertion read a stale value.
/// </remarks>
[CollectionDefinition("SagaActiveGauge", DisableParallelization = true)]
public sealed class SagaActiveGaugeCollection { }
