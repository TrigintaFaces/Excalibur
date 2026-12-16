// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

namespace Excalibur.EventSourcing.Diagnostics;

/// <summary>
/// Provides projection observability instruments: lag, errors, rebuild duration,
/// and cursor map position metrics.
/// </summary>
/// <remarks>
/// All instruments are created from the shared <see cref="EventNotificationTelemetry.MeterName"/>
/// Meter via <see cref="IMeterFactory"/>.
/// </remarks>
internal sealed class ProjectionObservability
{
	// Meter lifetime is managed by IMeterFactory (DI singleton).
	// Storing the reference satisfies CA2000 -- disposal is handled by DI.
	private readonly Meter _meter;
	private readonly Counter<long> _errorCounter;
	private readonly Counter<long> _contentionCounter;

	public ProjectionObservability(IMeterFactory meterFactory)
	{
		ArgumentNullException.ThrowIfNull(meterFactory);

		_meter = meterFactory.Create(EventNotificationTelemetry.MeterName);
		var meter = _meter;

		// Projection error counter
		_errorCounter = meter.CreateCounter<long>(
			"excalibur.projection.error.count",
			unit: "{errors}",
			description: "Total projection processing errors.");

		// SEPARATE FROM THE ERROR COUNTER ON PURPOSE. A positioned write that loses a race is a
		// designed, self-healing outcome: the batch is redelivered and refolded, and nothing is lost.
		// Counting it as an error makes a correct multi-host deployment indistinguishable from a
		// broken one on the only instrument an operator alerts on.
		_contentionCounter = meter.CreateCounter<long>(
			"excalibur.projection.contention.count",
			unit: "{conflicts}",
			description:
				"Total positioned projection writes refused because another writer advanced the "
				+ "projection first. Self-healing; a sustained rate means more hosts are driving the "
				+ "cursor than intended.");
	}

	/// <summary>
	/// Records a projection error.
	/// </summary>
	internal void RecordError(string projectionType, string errorType)
	{
		_errorCounter.Add(1,
			new KeyValuePair<string, object?>("projection.type", projectionType),
			new KeyValuePair<string, object?>("error.type", errorType));
	}

	/// <summary>
	/// Records a positioned write refused because another writer advanced the projection first.
	/// </summary>
	internal void RecordContention(string projectionType)
	{
		_contentionCounter.Add(1,
			new KeyValuePair<string, object?>("projection.type", projectionType));
	}
}
