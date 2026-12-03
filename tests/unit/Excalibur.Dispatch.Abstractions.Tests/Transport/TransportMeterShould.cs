// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Tests.Transport;

/// <summary>
/// Unit tests for <see cref="TransportMeter"/>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class TransportMeterShould
{
	private readonly TransportMeter _meter = new(new TestMeterFactory());

	[Fact]
	public void RecordTheOperationDurationInSecondsWithTheMessagingAttributes()
	{
		var factory = new TestMeterFactory();
		var meter = new TransportMeter(factory);
		var recorded = new List<(string Instrument, string? Unit, double Value, Dictionary<string, object?> Tags)>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, l) =>
		{
			if (factory.Created.Contains(instrument.Meter))
			{
				l.EnableMeasurementEvents(instrument);
			}
		};
		listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
			recorded.Add((instrument.Name, instrument.Unit, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
		listener.Start();

		meter.RecordOperationDuration("azure-servicebus", TransportMeter.Receive, TimeSpan.FromMilliseconds(250), "processing_failed");

		var entry = recorded.ShouldHaveSingleItem();
		entry.Instrument.ShouldBe("messaging.client.operation.duration");
		entry.Unit.ShouldBe("s");
		entry.Value.ShouldBe(0.25, 0.0001);
		entry.Tags["messaging.system.name"].ShouldBe("azure.servicebus");
		entry.Tags["messaging.operation.name"].ShouldBe("receive");
		entry.Tags["error.type"].ShouldBe("processing_failed");
	}

	[Fact]
	public void MeterName_HasExpectedValue()
	{
		// Assert
		TransportMeter.MeterName.ShouldBe("Excalibur.Dispatch.Transport");
	}

	[Fact]
	public void MeterVersion_HasExpectedValue()
	{
		// Assert
		TransportMeter.MeterVersion.ShouldBe("1.0.0");
	}

	[Fact]
	public void RecordError_DoesNotThrow()
	{
		// Act & Assert
		Should.NotThrow(() => _meter.RecordError("test-transport", "rabbitmq", "timeout"));
	}

	[Fact]
	public void RecordTransportStarted_DoesNotThrow()
	{
		// Act & Assert
		Should.NotThrow(() => _meter.RecordTransportStarted("test-transport", "rabbitmq"));
	}

	[Fact]
	public void RecordTransportStopped_DoesNotThrow()
	{
		// Act & Assert
		Should.NotThrow(() => _meter.RecordTransportStopped("test-transport", "rabbitmq"));
	}

	[Fact]
	public void UpdateTransportState_DoesNotThrow()
	{
		// Act & Assert
		Should.NotThrow(() => _meter.UpdateTransportState(
			"meter-test-transport", "rabbitmq", isConnected: true, pendingMessages: 10));
	}

	[Fact]
	public void RemoveTransport_DoesNotThrow()
	{
		// Arrange
		_meter.UpdateTransportState("removable-transport", "kafka", isConnected: true);

		// Act & Assert
		Should.NotThrow(() => _meter.RemoveTransport("removable-transport"));
	}

	[Fact]
	public void RemoveTransport_NonExistent_DoesNotThrow()
	{
		// Act & Assert
		Should.NotThrow(() => _meter.RemoveTransport("non-existent-transport"));
	}

	[Fact]
	public void UpdateTransportState_CanUpdateExistingState()
	{
		// Arrange
		_meter.UpdateTransportState("update-test", "rabbitmq", isConnected: true, pendingMessages: 5);

		// Act & Assert - updating should not throw
		Should.NotThrow(() => _meter.UpdateTransportState(
			"update-test", "rabbitmq", isConnected: false, pendingMessages: 0));

		// Cleanup
		_meter.RemoveTransport("update-test");
	}

	private sealed class TestMeterFactory : IMeterFactory
	{
		internal List<Meter> Created { get; } = [];

		public Meter Create(MeterOptions options)
		{
			var meter = new Meter(options);
			Created.Add(meter);
			return meter;
		}

		public void Dispose()
		{
			foreach (var meter in Created)
			{
				meter.Dispose();
			}
		}
	}
}
