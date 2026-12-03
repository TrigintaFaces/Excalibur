// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Saga.Orchestration;

/// <summary>
/// What a run of a saga's declared steps ended in.
/// </summary>
public enum SagaStepsOutcome
{
	/// <summary>
	/// Every declared step has completed. No compensating action ran.
	/// </summary>
	Completed = 0,

	/// <summary>
	/// A declared step failed, and every compensating action owed for the steps that had completed has
	/// succeeded. The saga state records it in <c>CompensationStarted</c>.
	/// </summary>
	Compensated = 1,
}
