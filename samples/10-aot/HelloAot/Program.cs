// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;

using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

// The source generator emits AddDiscoveredHandlers() with every handler in this project, by name.
services.AddDispatch(dispatch => dispatch.AddDiscoveredHandlers());

await using var provider = services.BuildServiceProvider();

// No host here, so run the framework's fail-fast startup checks explicitly.
provider.ValidateStartupGates();

var dispatcher = provider.GetRequiredService<IDispatcher>();
var result = await dispatcher.DispatchAsync(new OrderPlaced("order-1"), CancellationToken.None);

var sinceProcessStart = DateTime.Now - Process.GetCurrentProcess().StartTime;
Console.WriteLine($"Dispatched: {result.Succeeded}. First dispatch completed {sinceProcessStart.TotalMilliseconds:F0} ms after process start.");
return result.Succeeded ? 0 : 1;

/// <summary>The event this sample publishes.</summary>
public sealed record OrderPlaced(string OrderId) : IDispatchEvent;

/// <summary>Handles <see cref="OrderPlaced"/>.</summary>
public sealed class OrderPlacedHandler : IEventHandler<OrderPlaced>
{
	public ValueTask HandleAsync(OrderPlaced eventMessage, IMessageContext context, CancellationToken cancellationToken)
	{
		Console.WriteLine($"Order {eventMessage.OrderId} placed.");
		return ValueTask.CompletedTask;
	}
}
