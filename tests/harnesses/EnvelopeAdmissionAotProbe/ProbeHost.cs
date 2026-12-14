// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Serialization;
using Excalibur.Dispatch.Transport;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EnvelopeAdmissionAotProbe;

internal sealed class ProbeHost : IAsyncDisposable
{
	internal const string TransportName = "native-envelope-admission";
	internal const string Tenant = "native-tenant";
	private readonly ServiceProvider _provider;
	// Non-owning reference: the provider disposes its hosted service.
	private IHostedService? _pump;
	private bool _started;
	internal ProbeReceiver Queue { get; } = new();
	internal ProbeSerializer Serializer { get; } = new();
	internal ProbeProtector Protector { get; } = new();
	internal ProbeObservations Observations { get; } = new();
	internal ITransportReceiver Outer => _provider.GetRequiredKeyedService<ITransportReceiver>(TransportName);
	internal Task Execution => ((BackgroundService?)_pump)?.ExecuteTask
		?? throw new InvalidOperationException("The started pump has no execution task.");

	internal ProbeHost(bool inbox = false, bool acknowledgeUnhandled = false, bool opaque = false, bool missingPlan = false,
		bool lateRegistration = false, Action<IServiceCollection, ProbeHost>? configure = null)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton(Observations);
		services.AddSingleton<IPayloadSerializer>(Serializer);
		services.AddSingleton<ITransportPayloadProtector>(Protector);
		if (missingPlan)
		{
			services.AddSingleton(new MissingPlanHandler(Observations));
		}
		else
		{
			services.AddSingleton<IHandlerInvoker, UntypedInvokerTrap>();
		}
		services.AddAotEventSerializer(ProbeJson.Default);
		if (lateRegistration)
		{
			// A concrete DI instance supplies activation but adds no handler-interface registry key.
			services.AddSingleton(new LateNoticeHandler(Observations));
		}
		services.AddDispatch(dispatch =>
		{
			if (!lateRegistration)
			{
				dispatch.AddDiscoveredHandlers();
			}
			if (inbox)
			{
				dispatch.UseInbox();
			}
		});
		if (opaque)
		{
			services.AddKeyedSingleton<ITransportReceiver>(TransportName,
				(sp, _) => new OpaqueReceiver(new PayloadRestoringTransportReceiver(Queue, sp)));
		}
		else
		{
			services.TryAddKeyedProtectedReceiver(TransportName, (_, _) => Queue);
		}

		services.AddTransportInboundPump(TransportName, options =>
		{
			options.MaxConcurrentMessages = 1;
			options.MaxDeliveryAttempts = 1;
			options.Tenancy = EndpointTenancy.PerEndpoint;
			options.TenantId = Tenant;
			options.AcknowledgeUnhandledMessages = acknowledgeUnhandled;
		});
		configure?.Invoke(services, this);
		_provider = services.BuildServiceProvider();
	}

	internal (IDispatcher Dispatcher, IHandlerRegistry Registry) SelectedServices() =>
		(_provider.GetRequiredService<IDispatcher>(), _provider.GetRequiredService<IHandlerRegistry>());

	internal async Task CheckScopedServicesAsync(IDispatcher dispatcher, IHandlerRegistry registry, ProbeChecks checks)
	{
		await using var scope = _provider.CreateAsyncScope();
		checks.Require(ReferenceEquals(scope.ServiceProvider.GetRequiredService<IDispatcher>(), dispatcher),
			"receive scopes reuse the same selected standard dispatcher");
		checks.Require(ReferenceEquals(scope.ServiceProvider.GetRequiredService<IHandlerRegistry>(), registry),
			"receive scopes use the same live handler registry");
	}

	// Keep the valid method shape in the native binary without supplying any invocation delegate.
	[DynamicDependency(nameof(MissingPlanHandler.HandleAsync), typeof(MissingPlanHandler))]
	internal void RegisterMissingPlan(ProbeChecks checks)
	{
		var registry = _provider.GetRequiredService<IHandlerRegistry>();
		registry.Register(typeof(MissingPlanNotice), typeof(MissingPlanHandler), expectsResponse: false);
		checks.Require(registry.TryGetHandler(typeof(MissingPlanNotice), out var entry)
			&& entry.HandlerType == typeof(MissingPlanHandler), "the missing-plan case has a registered handler key");
		checks.Require(_provider.GetRequiredService<IHandlerInvoker>().GetType() == typeof(HandlerInvokerAot),
			"the missing-plan case uses the standard native invoker");
	}

	internal async Task StartAsync(CancellationToken ct)
	{
		if (!_started)
		{
			// Resolve after construction so the caller's await using also cleans up a resolution failure.
			_pump ??= _provider.GetServices<IHostedService>().OfType<TransportInboundPump>().Single();
			await _pump.StartAsync(ct);
			_started = true;
		}
	}

	internal async Task<ProbeSettlement> DeliverAsync(TransportReceivedMessage message, CancellationToken ct)
	{
		await StartAsync(ct);
		Queue.Enqueue(message);
		return await Queue.WaitForSettlementAsync(message.DeliveryId, ct);
	}

	internal async Task StopAsync(CancellationToken ct)
	{
		if (_started)
		{
			var pump = _pump ?? throw new InvalidOperationException("The started pump is missing.");
			await pump.StopAsync(ct);
			// BackgroundService.StopAsync suppresses execution faults; successful drain must be observed separately.
			var execution = ((BackgroundService)pump).ExecuteTask ?? throw new InvalidOperationException("The started pump has no execution task.");
			await execution.WaitAsync(TimeSpan.FromSeconds(15), ct);
			_started = false;
		}
	}

	internal void CheckStandardDispatcher(ProbeChecks checks)
	{
		// Ordinary scenarios inspect after delivery; the late missing-plan case deliberately warms first.
		var selected = _provider.GetRequiredService<IDispatcher>().GetType();
		checks.Require(selected.FullName == "Excalibur.Dispatch.Delivery.Dispatcher"
			&& selected.Assembly == typeof(IHandlerInvoker).Assembly, "the selected dispatcher is the standard implementation");
	}

	internal void CheckMissingPlanDispatcherRefusal(ProbeChecks checks)
	{
		var refused = false;
		try
		{
			_ = _provider.GetRequiredService<IDispatcher>();
		}
		catch (InvalidOperationException exception) when (
			exception.Message.Contains("No compiled invoker registered", StringComparison.Ordinal)
			&& exception.Message.Contains(typeof(MissingPlanHandler).FullName!, StringComparison.Ordinal)
			&& exception.Message.Contains(typeof(MissingPlanNotice).FullName!, StringComparison.Ordinal))
		{
			refused = true;
		}
		checks.Require(refused, "ordinary dispatcher construction refuses the initial missing handler/message invocation plan");
	}

	public async ValueTask DisposeAsync()
	{
		using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
		try
		{
			await StopAsync(deadline.Token);
		}
		finally
		{
			await _provider.DisposeAsync();
		}
	}
}
