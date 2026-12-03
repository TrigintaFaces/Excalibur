// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

using Excalibur.Dispatch;
using Excalibur.Dispatch.AgentTools;
using Excalibur.Dispatch.Configuration;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Features;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentToolsAotProbe;

/// <summary>
/// Runs as a published Native AOT executable. A clean publish is not the evidence: the stock function factory
/// publishes clean and throws at run time. The evidence is that the strict-refusal checks below pass in the
/// native process, over a JSON context that declares no options, with handlers and tools registered by the
/// generators. It also prints how long the first schema takes to build.
/// </summary>
internal static class Probe
{
	private static int _failed;
	private static int _checks;

	public static async Task<int> Main()
	{
		var seen = new Seen();
		var caller = new CallerSwitch();
		var services = new ServiceCollection();
		services.AddSingleton(seen);
		services.AddDispatch(dispatch =>
		{
			_ = dispatch.AddDiscoveredHandlers();
			_ = dispatch.AddAgentTools(tools =>
			{
				_ = tools.AddDiscoveredTools();
				_ = tools.UseJsonTypeInfoResolver(ProbeJson.Default);
				_ = tools.UseCallerResolver((_, _, _) => ValueTask.FromResult(caller.Current));
			});
		});

		await using var provider = services.BuildServiceProvider();

		var startup = Stopwatch.StartNew();
		var catalog = provider.GetRequiredService<AgentToolCatalog>();
		startup.Stop();
		Console.WriteLine($"catalog built and validated ({catalog.Tools.Count} tools): {startup.Elapsed.TotalMilliseconds:F2} ms");

		_ = catalog.TryGetTool("transfer_funds", out var transfer);
		_ = catalog.TryGetTool("get_balance", out var balance);
		_ = catalog.TryGetTool("explode", out var explode);
		if (transfer is null || balance is null || explode is null)
		{
			Console.WriteLine("FAIL the generated registration did not add the tools");
			return 1;
		}

		var first = Stopwatch.StartNew();
		var schema = transfer.JsonSchema;
		first.Stop();
		var second = Stopwatch.StartNew();
		_ = transfer.JsonSchema;
		second.Stop();
		Console.WriteLine($"first-call schema build (transfer_funds): {first.Elapsed.TotalMilliseconds:F3} ms; second read: {second.Elapsed.TotalMilliseconds:F4} ms");
		var nested = Stopwatch.StartNew();
		var balanceSchema = balance.JsonSchema;
		nested.Stop();
		Console.WriteLine($"first-call schema build (get_balance, enum + nested list): {nested.Elapsed.TotalMilliseconds:F3} ms");
		Console.WriteLine("schema transfer_funds: " + schema.GetRawText());
		Console.WriteLine("schema get_balance: " + balanceSchema.GetRawText());

		// The exported schema lists the members as the reader requires them.
		Check("schema requires fromAccount, toAccount, amount",
			string.Join(',', schema.GetProperty("required").EnumerateArray().Select(static e => e.GetString())) == "fromAccount,toAccount,amount");
		Check("schema refuses unknown members", schema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False);
		Check("schema describes a member from [Description]",
			schema.GetProperty("properties").GetProperty("amount").TryGetProperty("description", out var described) && described.GetString() == "How much to move.");
		Check("schema lists enum members by name",
			string.Join(',', balanceSchema.GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray().Select(static e => e.GetString())) == "Checking,Savings");
		Check("schema has no references", !balanceSchema.GetRawText().Contains("$ref", StringComparison.Ordinal));

		// The first arm, natively: the smallest example with the amount missing dispatches nothing.
		var missing = await CallAsync(transfer, """{"fromAccount":"A","toAccount":"B"}""");
		Check("amount missing -> invalid_arguments", Code(missing) == "invalid_arguments" && seen.Transfers == 0);
		Console.WriteLine("  model sees: " + missing.GetRawText());

		var bound = await CallAsync(transfer, """{"fromAccount":"A","toAccount":"B","amount":12.5}""");
		Check("camelCase arguments bind", bound.GetProperty("status").GetString() == "completed"
			&& seen.Transfers == 1 && seen.Last is { FromAccount: "A", ToAccount: "B", Amount: 12.5m }
			&& bound.GetProperty("result").GetProperty("confirmationNumber").GetString() == "CONF-1");
		Check("the handler saw the resolved caller", seen.LastCaller == "alice");

		Check("unknown member -> invalid_arguments",
			Code(await CallAsync(transfer, """{"fromAccount":"A","toAccount":"B","amount":1,"isAdmin":true}""")) == "invalid_arguments" && seen.Transfers == 1);
		Check("null in a non-nullable member -> invalid_arguments",
			Code(await CallAsync(transfer, """{"fromAccount":"A","toAccount":null,"amount":1}""")) == "invalid_arguments" && seen.Transfers == 1);
		Check("PascalCase name -> invalid_arguments",
			Code(await CallAsync(transfer, """{"FromAccount":"A","toAccount":"B","amount":1}""")) == "invalid_arguments" && seen.Transfers == 1);

		// Enums by name, exactly.
		var byName = await CallAsync(balance, """{"account":"A","kind":"Savings","history":[{"day":"2026-11-30","kind":"Checking"}]}""");
		Check("enum by name binds", byName.GetProperty("status").GetString() == "completed"
			&& byName.GetProperty("result").GetProperty("kind").GetString() == "Savings");
		Check("enum as a number -> invalid_arguments", Code(await CallAsync(balance, """{"account":"A","kind":1,"history":[]}""")) == "invalid_arguments");
		Check("enum in another casing -> invalid_arguments", Code(await CallAsync(balance, """{"account":"A","kind":"savings","history":[]}""")) == "invalid_arguments");
		Check("enum inside a nested list is checked", Code(await CallAsync(balance, """{"account":"A","kind":"Savings","history":[{"day":"2026-11-30","kind":7}]}""")) == "invalid_arguments");

		// Identity.
		caller.Current = null;
		Check("no caller -> unauthenticated", Code(await CallAsync(transfer, """{"fromAccount":"A","toAccount":"B","amount":1}""")) == "unauthenticated" && seen.Transfers == 1);
		caller.Current = CallerSwitch.Alice;

		// An unexpected failure carries none of the original text.
		try
		{
			_ = await CallAsync(explode, """{"reason":"x"}""");
			Check("unexpected failure throws", false);
		}
		catch (InvalidOperationException ex)
		{
			Check("unexpected failure is sanitized", ex.InnerException is null && !ex.ToString().Contains(Seen.Marker, StringComparison.Ordinal));
		}

		Console.WriteLine(_failed == 0 ? $"ALL {_checks} CHECKS PASSED" : $"{_failed} OF {_checks} CHECKS FAILED");
		return _failed == 0 ? 0 : 1;
	}

	private static void Check(string name, bool passed)
	{
		_checks++;
		if (!passed)
		{
			_failed++;
		}

		Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
	}

	private static string Code(JsonElement envelope) =>
		envelope.TryGetProperty("error", out var error) ? error.GetProperty("code").GetString()! : "(" + envelope.GetProperty("status").GetString() + ")";

	private static async Task<JsonElement> CallAsync(AIFunction tool, string json)
	{
		var arguments = new AIFunctionArguments();
		using (var document = JsonDocument.Parse(json))
		{
			foreach (var property in document.RootElement.EnumerateObject())
			{
				arguments[property.Name] = property.Value.Clone();
			}
		}

		return (JsonElement)(await tool.InvokeAsync(arguments, CancellationToken.None).ConfigureAwait(false))!;
	}
}

internal sealed class Seen
{
	public const string Marker = "SECRET-MARKER-7f3a";

	public int Transfers { get; set; }

	public TransferFunds? Last { get; set; }

	public string? LastCaller { get; set; }
}

internal sealed class CallerSwitch
{
	public static readonly AgentToolCaller Alice = new(new ClaimsPrincipal(new ClaimsIdentity(
		[new Claim(ClaimTypes.NameIdentifier, "alice")], authenticationType: "probe")));

	public AgentToolCaller? Current { get; set; } = Alice;
}

// The smallest example, as a consumer writes it: a positional record and a JSON context with NO options.
[AgentTool("transfer_funds", Description = "Moves money between two of the caller's accounts.")]
public sealed record TransferFunds(
	[property: Description("The account to take the money from.")] string FromAccount,
	[property: Description("The account to pay the money into.")] string ToAccount,
	[property: Description("How much to move.")] decimal Amount) : IDispatchAction<TransferReceipt>;

public sealed record TransferReceipt(string ConfirmationNumber);

public enum AccountKind
{
	Checking,
	Savings,
}

public sealed record Entry([property: Description("The day of the entry.")] DateOnly Day, [property: Description("The account kind.")] AccountKind Kind);

[AgentTool("get_balance", Description = "Reads the balance of one account.")]
public sealed record GetBalance(
	[property: Description("The account to look up.")] string Account,
	[property: Description("Which kind of account it is.")] AccountKind Kind,
	[property: Description("Earlier entries to include.")] IReadOnlyList<Entry> History) : IDispatchAction<Balance>;

public sealed record Balance(string Account, AccountKind Kind, decimal Amount, IReadOnlyList<Entry> History);

[AgentTool("explode", Description = "Always fails unexpectedly.")]
public sealed record Explode([property: Description("Ignored.")] string Reason) : IDispatchAction;

[JsonSerializable(typeof(TransferFunds))]
[JsonSerializable(typeof(TransferReceipt))]
[JsonSerializable(typeof(GetBalance))]
[JsonSerializable(typeof(Balance))]
[JsonSerializable(typeof(Explode))]
internal sealed partial class ProbeJson : JsonSerializerContext;

internal sealed class TransferFundsHandler(Seen seen) : IActionHandler<TransferFunds, TransferReceipt>
{
	public ValueTask<TransferReceipt> HandleAsync(TransferFunds action, IMessageContext context, CancellationToken cancellationToken)
	{
		seen.Transfers++;
		seen.Last = action;
		seen.LastCaller = context.GetCaller()?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
		return ValueTask.FromResult(new TransferReceipt("CONF-1"));
	}
}

internal sealed class GetBalanceHandler : IActionHandler<GetBalance, Balance>
{
	public ValueTask<Balance> HandleAsync(GetBalance action, IMessageContext context, CancellationToken cancellationToken) =>
		ValueTask.FromResult(new Balance(action.Account, action.Kind, 42.5m, action.History));
}

internal sealed class ExplodeHandler : IActionHandler<Explode>
{
	public ValueTask HandleAsync(Explode action, IMessageContext context, CancellationToken cancellationToken) =>
		throw new InvalidOperationException(Seen.Marker);
}
