// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Versioning;
using Excalibur.Dispatch.Options.Middleware;

namespace Excalibur.Dispatch.Tests.Middleware.Versioning;

/// <summary>
/// The managed half of the comparison made by <c>tests/harnesses/ContractVersionAotProbe</c>: the same host
/// configuration and the same message shapes, on a host where reflection is available.
/// </summary>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Middleware)]
public sealed class ContractVersionHostAdmissionShould
{
	private const int ConventionUnreliableEventId = 31304;

	[Fact]
	public async Task RefuseAnEventWhoseVersionPropertyNamesAnUnsupportedVersion()
	{
		var message = new ConventionEvent { Version = "2.0" };

		await DispatchAsync(message);

		message.Handled.ShouldBeFalse();
	}

	[Fact]
	public async Task HandleAnEventWhoseVersionPropertyNamesASupportedVersion()
	{
		var message = new ConventionEvent { Version = "1.0" };

		await DispatchAsync(message);

		message.Handled.ShouldBeTrue();
	}

	[Fact]
	public async Task RefuseAnEventWhoseDeclaredReaderYieldsAnUnsupportedVersion()
	{
		var message = new DeclaredEvent { Revision = "2.0" };

		await DispatchAsync(message);

		message.Handled.ShouldBeFalse();
	}

	[Fact]
	public async Task HandleAnEventWhoseDeclaredReaderYieldsASupportedVersion()
	{
		var message = new DeclaredEvent { Revision = "1.0" };

		await DispatchAsync(message);

		message.Handled.ShouldBeTrue();
	}

	[Fact]
	public async Task RefuseAnEventWhoseAttributeNamesAnUnsupportedVersion()
	{
		var message = new AttributedEvent();

		await DispatchAsync(message);

		message.Handled.ShouldBeFalse();
	}

	/// <summary>
	/// The warning describes a host without dynamic code. On a host that has it the property lookup works, so a
	/// message with no version at all is simply unversioned and nothing is said.
	/// </summary>
	[Fact]
	public async Task StaySilentAboutThePropertyConventionOnAHostWithDynamicCode()
	{
		var warnings = new WarningCounter();
		var message = new UnversionedEvent();

		await DispatchAsync(message, warnings);
		await DispatchAsync(new UnversionedEvent(), warnings);

		message.Handled.ShouldBeTrue();
		warnings.Count.ShouldBe(0);
	}

	private static async Task DispatchAsync<TEvent>(TEvent message, WarningCounter? warnings = null)
		where TEvent : ProbeEvent
	{
		var services = new ServiceCollection();
		services.AddLogging(logging =>
		{
			if (warnings is not null)
			{
				_ = logging.AddProvider(warnings);
			}
		});
		services.AddDispatch(static dispatch => dispatch.UseContractVersioning());
		services.AddSingleton<IContractVersionService, AllowListVersionService>();
		services.Configure<ContractVersionCheckOptions>(static options =>
		{
			options.SupportedVersions = ["1.0"];
			_ = options.ReadVersionFrom<DeclaredEvent>(static declared => declared.Revision);
		});
		AddHandler<ConventionEvent>(services);
		AddHandler<DeclaredEvent>(services);
		AddHandler<AttributedEvent>(services);
		AddHandler<UnversionedEvent>(services);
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

	private static void AddHandler<TEvent>(IServiceCollection services)
		where TEvent : ProbeEvent
	{
		HandlerInvokerRegistry.RegisterInvoker<Handler<TEvent>, TEvent>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
		_ = services.AddEventHandler<TEvent, Handler<TEvent>>(ServiceLifetime.Singleton);
	}

	private sealed class AllowListVersionService : IContractVersionService
	{
		public Task<VersionCompatibilityResult> CheckCompatibilityAsync(
			string schemaId, string version, string[]? supportedVersions, CancellationToken cancellationToken) =>
			Task.FromResult(supportedVersions is null || Array.IndexOf(supportedVersions, version) >= 0
				? VersionCompatibilityResult.Compatible()
				: VersionCompatibilityResult.Incompatible($"version '{version}' is not supported"));
	}

	private sealed class WarningCounter : ILoggerProvider, ILogger
	{
		private int _count;

		public int Count => Volatile.Read(ref _count);

		public ILogger CreateLogger(string categoryName) => this;

		public IDisposable BeginScope<TState>(TState state)
			where TState : notnull => this;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			if (eventId.Id == ConventionUnreliableEventId)
			{
				_ = Interlocked.Increment(ref _count);
			}
		}

		public void Dispose()
		{
		}
	}

	internal abstract class ProbeEvent : IDispatchEvent
	{
		public bool Handled { get; set; }
	}

	internal sealed class ConventionEvent : ProbeEvent
	{
		public string Version { get; init; } = "1.0";
	}

	/// <summary> Its version property has a name the convention does not look for, so only the reader can supply it. </summary>
	internal sealed class DeclaredEvent : ProbeEvent
	{
		public string Revision { get; init; } = "1.0";
	}

	[ContractVersion("2.0")]
	internal sealed class AttributedEvent : ProbeEvent;

	internal sealed class UnversionedEvent : ProbeEvent;

	internal sealed class Handler<TEvent> : IEventHandler<TEvent>
		where TEvent : ProbeEvent
	{
		public ValueTask HandleAsync(TEvent message, IMessageContext context, CancellationToken cancellationToken)
		{
			message.Handled = true;
			return ValueTask.CompletedTask;
		}
	}
}
