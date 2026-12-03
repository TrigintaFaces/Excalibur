// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Projections;

/// <summary>
/// Declares what the <c>TState</c> object handed to a global-stream projection actually is, which decides
/// whether resuming from a durable checkpoint is correct.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this must be declared rather than defaulted.</b> A global-stream projection host hands the same
/// <c>TState</c> instance to every apply call and restores its POSITION from a checkpoint store. Those two
/// facts are only compatible under one of two readings, and the host cannot tell which one a consumer
/// built:
/// </para>
/// <list type="bullet">
/// <item>
/// <description>
/// the state is an in-memory ACCUMULATOR, in which case resuming at a saved position while starting from a
/// fresh instance silently discards every event before that position;
/// </description>
/// </item>
/// <item>
/// <description>
/// the state is process-local SCRATCH and the durable effect happens inside the apply method, in which case
/// resuming is correct and replaying from the start would repeat effects that already landed.
/// </description>
/// </item>
/// </list>
/// <para>
/// Both readings are legitimate, each is silently wrong under the other's behaviour, and no default is safe
/// for both — which is why there is no default and an undeclared value is refused at startup rather than
/// guessed. The refusal is a local, deterministic configuration error that names the option to set; it is
/// not an operational failure, and it is the one class this framework still fails fast on.
/// </para>
/// </remarks>
public enum GlobalStreamProjectionStateDurability
{
	/// <summary>
	/// Nothing has been declared. Refused at startup.
	/// </summary>
	/// <remarks>
	/// Deliberately the default value, so that failing to choose is a loud configuration error instead of a
	/// silent adoption of whichever behaviour happened to be hard-coded. A codomain with no "not declared"
	/// state forces every producer to assert something, and here both assertions destroy data under the
	/// other reading.
	/// </remarks>
	NotDeclared = 0,

	/// <summary>
	/// The state is process-local scratch; every durable effect happens inside the apply method. The host
	/// resumes from the checkpoint.
	/// </summary>
	/// <remarks>
	/// Choose this when the apply method writes to a store, publishes, or otherwise lands its effect
	/// somewhere durable, and <c>TState</c> merely carries per-run context. Replaying from the start would
	/// repeat effects that are already durable, so resuming is the correct behaviour and the fresh instance
	/// handed on restart loses nothing of value.
	/// </remarks>
	ProcessLocalScratch = 1,

	/// <summary>
	/// The state is an in-memory accumulator with no durable backing. The host ignores any stored position
	/// and folds the stream from the beginning on every run.
	/// </summary>
	/// <remarks>
	/// Choose this when the state object IS the projection — a counter, a dashboard aggregate, an in-memory
	/// view a consumer reads directly. The fold must start where the state does, and the state starts empty
	/// on every run, so a stored position would describe a prefix this instance never folded. A checkpoint
	/// store may still be registered for other hosts; this host will not resume from it.
	/// </remarks>
	RebuiltFromStartOnEveryRun = 2,
}
