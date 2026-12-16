// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware.Versioning;
using Excalibur.Dispatch.Options.Middleware;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ContractVersionAotProbe;

/// <summary>
/// Runs as a published Native AOT executable. Builds a real dispatch host with contract versioning and reports,
/// for each way a message can state its version, whether an event carrying an unsupported version reaches its
/// handler.
/// </summary>
internal static class Probe
{
	// The id of the warning that says the Version/ContractVersion property convention cannot be relied on.
	private const int ConventionUnreliableEventId = 31304;

	private static int _checks;

	public static async Task<int> Main()
	{
		// A managed run would take the reflection branch and prove nothing.
		if (RuntimeFeature.IsDynamicCodeSupported)
		{
			Console.WriteLine("FAIL: dynamic code is supported; run the published native executable");
			return 2;
		}

		try
		{
			var warnings = new WarningCounter();
			var services = new ServiceCollection();
			services.AddLogging(logging => logging.AddProvider(warnings));
			services.AddAotEventSerializer(ProbeJsonContext.Default);
			services.AddDispatch(static dispatch => dispatch.UseContractVersioning());
			services.AddSingleton<IContractVersionService, AllowListVersionService>();
			services.Configure<ContractVersionCheckOptions>(static options =>
			{
				options.SupportedVersions = ["1.0", "1"];
				options.ReadVersionFrom<DeclaredEvent>(static message => message.Version);
			});
			AddHandler<DeclaredEvent>(services);
			AddHandler<VersionedEvent>(services);
			AddHandler<AttributedUnsupportedEvent>(services);
			AddHandler<AttributedSupportedEvent>(services);
			AddHandler<ConventionEvent>(services);
			AddHandler<SecondConventionEvent>(services);
			await using var provider = services.BuildServiceProvider();
			var dispatcher = provider.GetRequiredService<IDispatcher>();

			Check(!await HandledAsync(dispatcher, provider, new DeclaredEvent { Version = "2.0" }).ConfigureAwait(false),
				"declared reader: an unsupported version is refused");
			Check(await HandledAsync(dispatcher, provider, new DeclaredEvent { Version = "1.0" }).ConfigureAwait(false),
				"declared reader: a supported version is handled");
			Check(!await HandledAsync(dispatcher, provider, new VersionedEvent { Version = 2 }).ConfigureAwait(false),
				"IVersionedMessage: an unsupported version is refused");
			Check(await HandledAsync(dispatcher, provider, new VersionedEvent { Version = 1 }).ConfigureAwait(false),
				"IVersionedMessage: a supported version is handled");
			Check(!await HandledAsync(dispatcher, provider, new AttributedUnsupportedEvent()).ConfigureAwait(false),
				"[ContractVersion]: an unsupported version is refused");
			Check(await HandledAsync(dispatcher, provider, new AttributedSupportedEvent()).ConfigureAwait(false),
				"[ContractVersion]: a supported version is handled");
			Check(warnings.Count == 0, "no convention warning while every message states its version in a trim-safe way");

			// Five messages of two types that state a version only through a property named Version.
			var admitted = 0;
			for (var index = 0; index < 3; index++)
			{
				admitted += await HandledAsync(dispatcher, provider, new ConventionEvent { Version = "2.0" }).ConfigureAwait(false) ? 1 : 0;
			}

			for (var index = 0; index < 2; index++)
			{
				admitted += await HandledAsync(dispatcher, provider, new SecondConventionEvent { Version = "2.0" }).ConfigureAwait(false) ? 1 : 0;
			}

			Console.WriteLine($"  property convention only: {admitted} of 5 unsupported messages reached a handler; convention warnings={warnings.Count}");
			Check(warnings.Count == 1, "property convention without a reader: the host says so exactly once across 5 messages of 2 types");

			Console.WriteLine($"PASS: {_checks} checks");
			return 0;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FAIL after {_checks} checks: {ex.GetType().FullName}: {ex.Message}");
			return 1;
		}
	}

	private static void AddHandler<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TEvent>(IServiceCollection services)
		where TEvent : ProbeEvent
	{
		HandlerInvokerRegistry.RegisterInvoker<Handler<TEvent>, TEvent>(
			static (handler, message, context, token) => handler.HandleAsync(message, context, token));
		services.AddEventHandler<TEvent, Handler<TEvent>>(ServiceLifetime.Singleton);
	}

	/// <summary> Dispatches one event and reports whether its handler ran. </summary>
	private static async Task<bool> HandledAsync<TEvent>(IDispatcher dispatcher, IServiceProvider provider, TEvent message)
		where TEvent : ProbeEvent
	{
		string outcome;
		try
		{
			var result = await dispatcher.DispatchAsync(message, new MessageContext(message, provider), CancellationToken.None)
				.ConfigureAwait(false);
			outcome = result.Succeeded ? "succeeded" : "failed result";
		}
		catch (Exception ex)
		{
			outcome = "threw " + ex.GetType().Name;
		}

		Console.WriteLine($"  {typeof(TEvent).Name}: dispatch {outcome}, handler ran={message.Handled}");
		return message.Handled;
	}

	private static void Check(bool passed, string name)
	{
		if (!passed)
		{
			throw new InvalidOperationException(name);
		}

		_checks++;
		Console.WriteLine("ok: " + name);
	}

	/// <summary> Counts the convention warning. </summary>
	private sealed class WarningCounter : ILoggerProvider, ILogger
	{
		private int _count;

		public int Count => Volatile.Read(ref _count);

		public ILogger CreateLogger(string categoryName) => this;

		public IDisposable BeginScope<TState>(TState state)
			where TState : notnull => this;

		public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			if (eventId.Id == ConventionUnreliableEventId)
			{
				Interlocked.Increment(ref _count);
				Console.WriteLine("  warning: " + formatter(state, exception));
			}
		}

		public void Dispose()
		{
		}
	}
}

internal abstract class ProbeEvent : IDispatchEvent
{
	public bool Handled { get; set; }
}

/// <summary> States its version in a property, and the host declares a reader for it. </summary>
internal sealed class DeclaredEvent : ProbeEvent
{
	public string Version { get; init; } = "1.0";
}

/// <summary> States its version through the framework's versioning interface. </summary>
internal sealed class VersionedEvent : ProbeEvent, IVersionedMessage
{
	public int Version { get; init; } = 1;

	public string MessageType => "probe.versioned";
}

[ContractVersion("2.0")]
internal sealed class AttributedUnsupportedEvent : ProbeEvent;

[ContractVersion("1.0")]
internal sealed class AttributedSupportedEvent : ProbeEvent;

/// <summary> States its version only through a property named <c>Version</c>; no reader is declared. </summary>
internal sealed class ConventionEvent : ProbeEvent
{
	public string Version { get; init; } = "1.0";
}

/// <summary> A second type relying on the same convention, to show the warning is not repeated per type. </summary>
internal sealed class SecondConventionEvent : ProbeEvent
{
	public string Version { get; init; } = "1.0";
}

internal sealed class Handler<TEvent> : IEventHandler<TEvent>
	where TEvent : ProbeEvent
{
	public ValueTask HandleAsync(TEvent message, IMessageContext context, CancellationToken cancellationToken)
	{
		message.Handled = true;
		return ValueTask.CompletedTask;
	}
}

/// <summary> The consumer-supplied version service: a version is compatible only when it is in the supported list. </summary>
internal sealed class AllowListVersionService : IContractVersionService
{
	public Task<VersionCompatibilityResult> CheckCompatibilityAsync(
		string schemaId, string version, string[]? supportedVersions, CancellationToken cancellationToken) =>
		Task.FromResult(supportedVersions is null || Array.IndexOf(supportedVersions, version) >= 0
			? VersionCompatibilityResult.Compatible()
			: VersionCompatibilityResult.Incompatible($"version '{version}' is not supported"));
}

// Dispatch start-up requires an explicit source-generated event serializer. The probe's events are deliberately absent
// from it: a type listed here keeps its property metadata and would hide the behaviour under test.
[JsonSerializable(typeof(string))]
internal partial class ProbeJsonContext : JsonSerializerContext;
