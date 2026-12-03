// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Features;

using Microsoft.Extensions.AI;

namespace Excalibur.Dispatch.AgentTools.Tests;

// The smallest example, as a consumer writes it: a positional record, and a JSON context with NO options.

// <docs:message>
/// <summary>Moves money.</summary>
/// <param name="FromAccount">The account to take the money from.</param>
/// <param name="ToAccount">The account to pay the money into.</param>
/// <param name="Amount">How much to move.</param>
[AgentTool("transfer_funds", Description = "Moves money between two of the caller's accounts.")]
public sealed record TransferFunds(string FromAccount, string ToAccount, decimal Amount) : IDispatchAction<TransferReceipt>;

public sealed record TransferReceipt(string ConfirmationNumber, decimal Amount);

// The context declares no options: the tools package sets the strictness tools need.
[JsonSerializable(typeof(TransferFunds))]
[JsonSerializable(typeof(TransferReceipt))]
internal sealed partial class AppJson : JsonSerializerContext;
// </docs:message>

public enum AccountKind
{
	Checking,
	Savings,
}

/// <summary>Looks up a balance.</summary>
/// <param name="Account">The account to look up.</param>
/// <param name="Kind">Which kind of account it is.</param>
/// <param name="AsOf">An optional day to report the balance for.</param>
[AgentTool("get_balance", Description = "Reads the balance of one account.")]
public sealed record GetBalance(string Account, AccountKind Kind, DateOnly? AsOf) : IDispatchAction<Balance>;

public sealed record Balance(string Account, AccountKind Kind, decimal Amount, IReadOnlyList<string> Notes);

/// <summary>Closes an account.</summary>
/// <param name="Account">The account to close.</param>
[AgentTool("close_account", Description = "Closes an account for good.", RequiresApproval = true)]
public sealed record CloseAccount(string Account) : IDispatchAction;

/// <summary>Behaves as asked, for the outcome arms.</summary>
/// <param name="Behaviour">What the handler should do.</param>
[AgentTool("probe", Description = "Does what it is told, to exercise each outcome.")]
public sealed record Probe(string Behaviour) : IDispatchAction<ProbeResult>;

public sealed record ProbeResult(string Text);

// The rest of the fixtures, on a second part of the same context.
[JsonSerializable(typeof(GetBalance))]
[JsonSerializable(typeof(Balance))]
[JsonSerializable(typeof(CloseAccount))]
[JsonSerializable(typeof(Probe))]
[JsonSerializable(typeof(ProbeResult))]
[JsonSerializable(typeof(UndefinedKind))]
[JsonSerializable(typeof(NoHandler))]
[JsonSerializable(typeof(UsesUndeclaredEnum))]
internal sealed partial class FixtureJson : JsonSerializerContext;

/// <summary>What the handlers saw. One per service provider.</summary>
public sealed class Recorder
{
	public ConcurrentQueue<object> Handled { get; } = new();

	public ConcurrentQueue<(string? Subject, IServiceProvider Scope, string? Tenant)> Callers { get; } = new();

	public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

	public CancellationToken ObservedToken { get; set; }

	public Func<IMessageContext, CancellationToken, Task>? OnProbe { get; set; }

	public void Saw(object message, IMessageContext context)
	{
		Handled.Enqueue(message);
		Callers.Enqueue((context.GetCaller()?.FindFirst(ClaimTypes.NameIdentifier)?.Value, context.RequestServices, context.GetTenantId()));
	}
}

public sealed class TransferFundsHandler(Recorder recorder) : IActionHandler<TransferFunds, TransferReceipt>
{
	public ValueTask<TransferReceipt> HandleAsync(TransferFunds action, IMessageContext context, CancellationToken cancellationToken)
	{
		recorder.Saw(action, context);
		return ValueTask.FromResult(new TransferReceipt("CONF-1", action.Amount));
	}
}

public sealed class GetBalanceHandler(Recorder recorder) : IActionHandler<GetBalance, Balance>
{
	public ValueTask<Balance> HandleAsync(GetBalance action, IMessageContext context, CancellationToken cancellationToken)
	{
		recorder.Saw(action, context);
		return ValueTask.FromResult(new Balance(action.Account, action.Kind, 42.5m, ["ok"]));
	}
}

public sealed class CloseAccountHandler(Recorder recorder) : IActionHandler<CloseAccount>
{
	public ValueTask HandleAsync(CloseAccount action, IMessageContext context, CancellationToken cancellationToken)
	{
		recorder.Saw(action, context);
		return ValueTask.CompletedTask;
	}
}

public sealed class ProbeHandler(Recorder recorder) : IActionHandler<Probe, ProbeResult>
{
	public const string Marker = "SECRET-MARKER-7f3a";

	public async ValueTask<ProbeResult> HandleAsync(Probe action, IMessageContext context, CancellationToken cancellationToken)
	{
		recorder.Saw(action, context);
		recorder.ObservedToken = cancellationToken;
		switch (action.Behaviour)
		{
			case "throw":
				throw new InvalidOperationException(Marker);
			case "wait":
				recorder.Entered.TrySetResult();
				await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
				break;
			case "large":
				return new ProbeResult(new string('x', 4096));
			case "custom" when recorder.OnProbe is { } hook:
				await hook(context, cancellationToken).ConfigureAwait(false);
				break;
		}

		return new ProbeResult("done:" + action.Behaviour);
	}
}

internal static class Host
{
	internal static readonly System.Text.Json.Serialization.Metadata.IJsonTypeInfoResolver AllJson =
		System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(AppJson.Default, FixtureJson.Default);

	internal static ClaimsPrincipal User(string subject, string? tenant = null, params string[] roles)
	{
		var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, subject) };
		if (tenant is not null)
		{
			claims.Add(new Claim("tenant_id", tenant));
		}

		claims.AddRange(roles.Select(static role => new Claim(ClaimTypes.Role, role)));
		return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "test"));
	}

	/// <summary>Builds a provider through the production registration, as an application would.</summary>
	internal static ServiceProvider Build(
		Action<IAgentToolsBuilder>? tools = null,
		Action<IDispatchBuilder>? dispatch = null,
		Action<IServiceCollection>? services = null,
		bool defaultCaller = true)
	{
		var collection = new ServiceCollection();
		collection.AddLogging();
		collection.AddSingleton<Recorder>();
		collection.AddDispatch(builder =>
		{
			builder.AddHandlersFromAssembly(typeof(Host).Assembly);
			dispatch?.Invoke(builder);
			builder.AddAgentTools(agentTools =>
			{
				agentTools.AddDiscoveredTools();
				agentTools.UseJsonTypeInfoResolver(AllJson);
				if (defaultCaller)
				{
					agentTools.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(User("alice"))));
				}

				tools?.Invoke(agentTools);
			});
		});
		services?.Invoke(collection);
		return collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
	}

	internal static AIFunction Tool(this IServiceProvider provider, string name) =>
		provider.GetRequiredService<AgentToolCatalog>().TryGetTool(name, out var tool)
			? tool
			: throw new InvalidOperationException($"No tool named '{name}'.");

	internal static async Task<JsonElement> CallAsync(
		this IServiceProvider provider, string name, string argumentsJson, CancellationToken cancellationToken = default)
	{
		var arguments = new AIFunctionArguments();
		using (var document = JsonDocument.Parse(argumentsJson))
		{
			foreach (var property in document.RootElement.EnumerateObject())
			{
				arguments[property.Name] = property.Value.Clone();
			}
		}

		var result = await provider.Tool(name).InvokeAsync(arguments, cancellationToken).ConfigureAwait(false);
		return result.ShouldBeOfType<JsonElement>();
	}

	internal static string Status(this JsonElement envelope) => envelope.GetProperty("status").GetString()!;

	internal static string Code(this JsonElement envelope) => envelope.GetProperty("error").GetProperty("code").GetString()!;
}
