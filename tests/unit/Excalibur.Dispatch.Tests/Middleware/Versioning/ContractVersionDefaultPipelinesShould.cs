// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Versioning;
using Excalibur.Dispatch.Options.Middleware;

using static Excalibur.Dispatch.Tests.Middleware.Versioning.ContractVersionHostAdmissionShould;

namespace Excalibur.Dispatch.Tests.Middleware.Versioning;

/// <summary>
/// Contract versioning added explicitly enforces a configured supported-versions list on a host built with
/// the default pipelines and the framework's own version service, whichever order the registrations are
/// made in. The default profile seats no middleware of its own, so without the explicit call nothing checks.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class ContractVersionDefaultPipelinesShould
{
	public enum RegistrationOrder
	{
		UseThenDefaults,
		DefaultsThenUse,
		DefaultsOnly,
		UseOnly,
	}

	[Theory]
	[InlineData(RegistrationOrder.UseThenDefaults)]
	[InlineData(RegistrationOrder.DefaultsThenUse)]
	[InlineData(RegistrationOrder.UseOnly)]
	public async Task RefuseAnAttributeVersionOutsideTheSupportedList(RegistrationOrder order)
	{
		var message = new AttributedEvent();

		await DispatchAsync(message, order);

		message.Handled.ShouldBeFalse();
	}

	[Theory]
	[InlineData("AttributedEvent")]
	[InlineData("Excalibur.Dispatch.Tests.Middleware.Versioning.ContractVersionHostAdmissionShould+AttributedEvent")]
	public async Task HandleATypeListedForBypassWhateverVersionItCarries(string listedAs)
	{
		var message = new AttributedEvent();

		await DispatchAsync(message, RegistrationOrder.UseOnly, options => options.BypassVersionCheckForTypes = [listedAs]);

		message.Handled.ShouldBeTrue();
	}

	[Fact]
	public async Task StillRefuseATypeThatIsNotTheOneListedForBypass()
	{
		var message = new AttributedEvent();

		await DispatchAsync(message, RegistrationOrder.UseOnly, static options => options.BypassVersionCheckForTypes = ["UnversionedEvent"]);

		message.Handled.ShouldBeFalse();
	}

	[Fact]
	public async Task HandleAnEventWhenTheLoggingProviderReturnsNoScope()
	{
		var message = new UnversionedEvent();

		await DispatchAsync(message, RegistrationOrder.UseOnly, configure: null, logging => logging.AddProvider(new NoScopeProvider()));

		message.Handled.ShouldBeTrue();
	}

	[Fact]
	public async Task NotCheckVersionsWhenTheControlWasNeverAdded()
	{
		// The default profile is deliberately empty; this pins that, so seating versioning there later is a
		// decision and not an accident.
		var message = new AttributedEvent();

		await DispatchAsync(message, RegistrationOrder.DefaultsOnly);

		message.Handled.ShouldBeTrue();
	}

	[Theory]
	[InlineData(RegistrationOrder.UseThenDefaults)]
	[InlineData(RegistrationOrder.DefaultsThenUse)]
	[InlineData(RegistrationOrder.DefaultsOnly)]
	[InlineData(RegistrationOrder.UseOnly)]
	public async Task HandleAnEventWithNoVersionWhenExplicitVersionsAreNotRequired(RegistrationOrder order)
	{
		var message = new UnversionedEvent();

		await DispatchAsync(message, order);

		message.Handled.ShouldBeTrue();
	}

#pragma warning disable IL2026, IL3050 // The default pipelines are the registration under test.
	private static async Task DispatchAsync<TEvent>(
		TEvent message,
		RegistrationOrder order,
		Action<ContractVersionCheckOptions>? configure = null,
		Action<ILoggingBuilder>? logging = null)
		where TEvent : ProbeEvent
	{
		var services = new ServiceCollection();
		_ = services.AddLogging(builder => logging?.Invoke(builder));
		switch (order)
		{
			case RegistrationOrder.UseThenDefaults:
				_ = services.AddDispatch(static dispatch => dispatch.UseContractVersioning());
				_ = services.AddDefaultDispatchPipelines();
				break;
			case RegistrationOrder.DefaultsThenUse:
				_ = services.AddDefaultDispatchPipelines();
				_ = services.AddDispatch(static dispatch => dispatch.UseContractVersioning());
				break;
			case RegistrationOrder.UseOnly:
				// Nothing else registers the version service: the call must bring what it needs.
				_ = services.AddDispatch(static dispatch => dispatch.UseContractVersioning());
				break;
			default:
				_ = services.AddDispatch(configure: null);
				_ = services.AddDefaultDispatchPipelines();
				break;
		}

		_ = services.Configure<ContractVersionCheckOptions>(options =>
		{
			options.SupportedVersions = ["1.0"];
			configure?.Invoke(options);
		});
		HandlerInvokerRegistry.RegisterInvoker<Handler<TEvent>, TEvent>(
			static (handler, m, context, token) => handler.HandleAsync(m, context, token));
		_ = services.AddEventHandler<TEvent, Handler<TEvent>>(ServiceLifetime.Singleton);
		await using var provider = services.BuildServiceProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		try
		{
			_ = await dispatcher.DispatchAsync(message, new MessageContext(message, provider), CancellationToken.None);
		}
		catch (ContractVersionException)
		{
			// A refusal surfaces as this exception; the handler flag is the observation.
		}
	}
#pragma warning restore IL2026, IL3050

	// ILogger.BeginScope may return null; this provider always does.
	private sealed class NoScopeProvider : ILoggerProvider, ILogger
	{
		public ILogger CreateLogger(string categoryName) => this;

		public IDisposable? BeginScope<TState>(TState state)
			where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
		}

		public void Dispose()
		{
		}
	}
}
