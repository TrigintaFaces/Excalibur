// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.Metrics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Diagnostics;
using Excalibur.Dispatch.Middleware.Batch;

using Tests.Shared.TestFakes;

using MessageResult = Excalibur.Dispatch.MessageResult;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// The batch processors the batching middleware creates take their meter from the container's
/// <see cref="IMeterFactory"/>. A processor that built a process-wide <c>new Meter</c> shared its
/// instruments with every listener and every other host in the process.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class UnifiedBatchingMeterScopeShould
{
	[Fact]
	public async Task Create_the_batch_processors_meter_from_the_containers_factory()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(d => d.UseBatching());
		await using var provider = services.BuildServiceProvider();

		var meters = new List<Meter>();
		using var listener = new MeterListener();
		listener.InstrumentPublished = (instrument, _) =>
		{
			if (instrument.Meter.Name == DispatchTelemetryConstants.Meters.BatchProcessor)
			{
				lock (meters) { meters.Add(instrument.Meter); }
			}
		};
		listener.Start();

		// The pipeline constructs middleware from the container the same way.
		await using var middleware = ActivatorUtilities.CreateInstance<UnifiedBatchingMiddleware>(provider);
		_ = await middleware.InvokeAsync(
			new FakeDispatchMessage(),
			new FakeMessageContext(),
			static (_, _, _) => new ValueTask<IMessageResult>(MessageResult.Success()),
			CancellationToken.None);

		var factory = provider.GetService<IMeterFactory>();
		factory.ShouldNotBeNull("the registration must register the container's meter factory");
		lock (meters)
		{
			meters.ShouldNotBeEmpty("the batching middleware must create a batch processor for the message");
			// The listener is process-wide, so other tests' containers may publish the same meter name too.
			meters.ShouldContain(m => ReferenceEquals(m.Scope, factory));
		}
	}
}
