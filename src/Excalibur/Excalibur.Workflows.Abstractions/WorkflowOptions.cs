// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization.Metadata;

namespace Excalibur.Workflows;

/// <summary>
/// Configuration options for durable workflow execution.
/// </summary>
public sealed class WorkflowOptions
{
	/// <summary>
	/// Gets or sets the maximum number of journal events a single workflow instance may accumulate before
	/// replay is rejected, guarding against unbounded histories.
	/// </summary>
	/// <value>The maximum replay event count. Defaults to <c>10,000</c>.</value>
	public int MaxReplayEvents { get; set; } = 10_000;

	/// <summary>
	/// Gets or sets a value indicating whether a failed activity's exception message is captured verbatim in
	/// the durable journal.
	/// </summary>
	/// <remarks>
	/// When an activity throws, the failure is recorded to the durable workflow journal so the fault is
	/// replayed deterministically. By default the exception's message is stored verbatim, which aids
	/// diagnosis but means any PII or secret an activity surfaces in its exception text is durably persisted.
	/// Set this to <see langword="false"/> to store a fixed redacted placeholder instead of the message,
	/// keeping sensitive text out of the journal; the failure is still recorded and replayed, only the
	/// message text is withheld.
	/// </remarks>
	/// <value><see langword="true"/> to store the exception message verbatim (default); otherwise
	/// <see langword="false"/> to store a redacted placeholder.</value>
	public bool CaptureActivityFailureDetails { get; set; } = true;

	/// <summary>
	/// Gets or sets a source-generated JSON type-info resolver for the consumer's activity and workflow
	/// payload types, enabling a fully trimming- and native-AOT-safe payload serialization path.
	/// </summary>
	/// <remarks>
	/// Activity inputs/results and workflow inputs/results are arbitrary consumer types the framework cannot
	/// source-generate. Set this to a consumer <see cref="System.Text.Json.Serialization.JsonSerializerContext"/>
	/// (or any <see cref="IJsonTypeInfoResolver"/>) covering those payload types to serialize them without
	/// reflection under trimming/AOT. Prefer the AddWorkflows overload taking the resolver explicitly so the
	/// registration is annotation-free. On that route a different non-null value here is refused rather than
	/// silently overriding the explicit selection. On the annotated legacy parameterless registration, the
	/// last configured resolver is honored; when left <see langword="null"/>, payloads serialize with reflection-based
	/// <see cref="System.Text.Json.JsonSerializer"/>, which works but is not trim/AOT-safe for unknown types.
	/// </remarks>
	/// <value>
	/// The consumer payload resolver, or <see langword="null"/> for an unspecified options selection.
	/// The legacy parameterless registration uses reflection when no resolver is configured; a null value
	/// never downgrades an explicit resolver supplied to the metadata registration overload.
	/// </value>
	public IJsonTypeInfoResolver? PayloadTypeInfoResolver { get; set; }

	/// <summary>
	/// Gets or sets the lease an episode holds on its instance. The lease is renewed at half its period, and
	/// an episode whose renewal fails is cancelled.
	/// </summary>
	/// <value>One minute by default.</value>
	public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(1);

	/// <summary>
	/// Gets or sets how often the hosted pump looks for due instances.
	/// </summary>
	/// <value>One second by default.</value>
	public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

	/// <summary>
	/// Gets or sets how many episodes the hosted pump runs at once.
	/// </summary>
	/// <value>Sixteen by default.</value>
	public int MaxConcurrentEpisodes { get; set; } = 16;

	/// <summary>
	/// Gets or sets how long an instance waits before it is retried after an engine condition: a journal
	/// conflict, a store fault, a missing definition version, non-determinism after a deploy, or shutdown.
	/// Engine conditions never terminate an instance.
	/// </summary>
	/// <value>Thirty seconds by default.</value>
	public TimeSpan EngineErrorRetryDelay { get; set; } = TimeSpan.FromSeconds(30);
}
