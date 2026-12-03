// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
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

namespace Excalibur.Examples.AgentTools;

/// <summary>
/// Three dispatch actions exposed to an agent as tools: a query, a command, and a command that is marked as
/// needing approval. By default the "model" is a scripted chat client, so the sample runs with no model and no
/// network. Set AGENT_TOOLS_SAMPLE_CHAT_CLIENT=OpenAI (and OPENAI_API_KEY) to drive the same tools with a real one.
/// </summary>
internal static class Program
{
	/// <summary>The one switch: which chat client drives the tools.</summary>
	private const string ChatClientSwitch = "AGENT_TOOLS_SAMPLE_CHAT_CLIENT";

	public static async Task<int> Main()
	{
		await using var provider = BuildProvider();

		// The catalog is read once. The same tool instances serve every caller: identity is resolved per call.
		var catalog = provider.GetRequiredService<AgentToolCatalog>();
		Describe(catalog);
		await ConverseAsync(catalog, provider.GetRequiredService<Ledger>()).ConfigureAwait(false);
		return 0;
	}

	private static ServiceProvider BuildProvider()
	{
		var services = new ServiceCollection();
		services.AddSingleton<Ledger>();
		services.AddDispatch(dispatch =>
		{
			_ = dispatch.AddDiscoveredHandlers();
			_ = dispatch.AddAgentTools(tools =>
			{
				_ = tools.AddDiscoveredTools();
				_ = tools.UseJsonTypeInfoResolver(BankJson.Default);

				// Where the caller comes from. A web application calls UseHttpContextCaller() instead;
				// this console sample has one signed-in user.
				_ = tools.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(SignedInUser)));
			});
		});

		return services.BuildServiceProvider();
	}

	private static void Describe(AgentToolCatalog catalog)
	{
		Console.WriteLine("Tools handed to the agent:");
		foreach (var tool in catalog.Tools)
		{
			Console.WriteLine($"  {tool.Name}: {tool.Description}");
		}

		Console.WriteLine();
		Console.WriteLine("The schema the model receives for transfer_funds:");
		_ = catalog.TryGetTool("transfer_funds", out var transfer);
		Console.WriteLine("  " + transfer!.JsonSchema.GetRawText());
		Console.WriteLine();
	}

	private static async Task ConverseAsync(AgentToolCatalog catalog, Ledger ledger)
	{
		var useRealModel = string.Equals(Environment.GetEnvironmentVariable(ChatClientSwitch), "OpenAI", StringComparison.OrdinalIgnoreCase);
		using var model = useRealModel ? CreateOpenAIChatClient() : new ScriptedChatClient();
		using var agent = new FunctionInvokingChatClient(model);
		var options = new ChatOptions { Tools = [.. catalog.Tools] };

		List<ChatMessage> conversation =
		[
			new(ChatRole.User, "Move 25 from CHK-1 to SAV-1, tell me the balance of SAV-1, then close CHK-1."),
		];

		var response = await agent.GetResponseAsync(conversation, options).ConfigureAwait(false);
		conversation.AddRange(response.Messages);
		Print(response);

		// close_account is marked as needing approval, so the host stops and asks instead of calling it.
		var approval = response.Messages.SelectMany(static message => message.Contents).OfType<ToolApprovalRequestContent>().FirstOrDefault();
		if (approval is not null)
		{
			Console.WriteLine($"[host] Approval requested. Account open before the answer: {ledger.IsOpen("CHK-1")}");
			Console.WriteLine("[host] The user approves.");
			conversation.Add(new ChatMessage(ChatRole.User, [approval.CreateResponse(approved: true)]));
			Print(await agent.GetResponseAsync(conversation, options).ConfigureAwait(false));
			Console.WriteLine($"[host] Account open after approval: {ledger.IsOpen("CHK-1")}");
		}
	}

	private static ClaimsPrincipal SignedInUser { get; } = new(new ClaimsIdentity(
		[new Claim(ClaimTypes.NameIdentifier, "user-17"), new Claim(ClaimTypes.Name, "Ada")], authenticationType: "sample"));

	private static IChatClient CreateOpenAIChatClient()
	{
		var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
			?? throw new InvalidOperationException($"{ChatClientSwitch}=OpenAI needs the OPENAI_API_KEY environment variable.");
		var modelName = Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-4o-mini";
		return new OpenAI.Chat.ChatClient(modelName, apiKey).AsIChatClient();
	}

	private static void Print(ChatResponse response)
	{
		foreach (var content in response.Messages.SelectMany(static message => message.Contents))
		{
			switch (content)
			{
				case FunctionCallContent call:
					Console.WriteLine($"[model] calls {call.Name}({string.Join(", ", (call.Arguments ?? new Dictionary<string, object?>()).Select(static argument => $"{argument.Key}: {argument.Value}"))})");
					break;
				case FunctionResultContent result:
					Console.WriteLine($"[tool]  {(result.Result is JsonElement element ? element.GetRawText() : result.Result)}");
					break;
				case ToolApprovalRequestContent:
					Console.WriteLine("[host]  the model asked for a tool that needs approval");
					break;
				case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
					Console.WriteLine($"[model] {text.Text}");
					break;
			}
		}
	}
}

// ---- the application: ordinary dispatch actions and handlers -------------------------------------------------

public enum AccountKind
{
	Checking,
	Savings,
}

[AgentTool("get_balance", Description = "Reads the current balance of one of the caller's accounts.")]
public sealed record GetBalance(
	[property: Description("The account number, for example SAV-1.")] string Account) : IDispatchAction<Balance>;

public sealed record Balance(string Account, AccountKind Kind, decimal Amount);

[AgentTool("transfer_funds", Description = "Moves money between two of the caller's accounts.")]
public sealed record TransferFunds(
	[property: Description("The account to take the money from.")] string FromAccount,
	[property: Description("The account to pay the money into.")] string ToAccount,
	[property: Description("How much to move. Must be greater than zero.")] decimal Amount,
	[property: Description("A value the caller chooses once for this transfer. Sending it again does not move the money again.")] string OperationId)
	: IDispatchAction<TransferReceipt>;

public sealed record TransferReceipt(string ConfirmationNumber, decimal NewFromBalance);

[AgentTool("close_account", Description = "Closes one of the caller's accounts for good.", RequiresApproval = true)]
public sealed record CloseAccount(
	[property: Description("The account to close.")] string Account) : IDispatchAction;

// The application's JSON context. It declares no options: the tools package sets the strictness tools need.
[JsonSerializable(typeof(GetBalance))]
[JsonSerializable(typeof(Balance))]
[JsonSerializable(typeof(TransferFunds))]
[JsonSerializable(typeof(TransferReceipt))]
[JsonSerializable(typeof(CloseAccount))]
internal sealed partial class BankJson : JsonSerializerContext;

internal sealed class Ledger
{
	private readonly Dictionary<string, decimal> _balances = new(StringComparer.Ordinal) { ["CHK-1"] = 100m, ["SAV-1"] = 10m };
	private readonly HashSet<string> _appliedOperations = new(StringComparer.Ordinal);

	public bool IsOpen(string account) => _balances.ContainsKey(account);

	public decimal BalanceOf(string account) => _balances[account];

	/// <summary>
	/// Applies a transfer once per operation id. The tools package does not deduplicate calls, so a handler
	/// whose effect must not repeat checks an operation id of its own.
	/// </summary>
	public bool TryTransfer(string operationId, string from, string to, decimal amount)
	{
		if (!_appliedOperations.Add(operationId))
		{
			return false;
		}

		_balances[from] -= amount;
		_balances[to] += amount;
		return true;
	}

	public void Close(string account) => _balances.Remove(account);
}

internal sealed class GetBalanceHandler(Ledger ledger) : IActionHandler<GetBalance, Balance>
{
	public ValueTask<Balance> HandleAsync(GetBalance action, IMessageContext context, CancellationToken cancellationToken) =>
		ValueTask.FromResult(new Balance(
			action.Account,
			action.Account.StartsWith("SAV", StringComparison.Ordinal) ? AccountKind.Savings : AccountKind.Checking,
			ledger.BalanceOf(action.Account)));
}

internal sealed class TransferFundsHandler(Ledger ledger) : IActionHandler<TransferFunds, TransferReceipt>
{
	public ValueTask<TransferReceipt> HandleAsync(TransferFunds action, IMessageContext context, CancellationToken cancellationToken)
	{
		// The handler can see who the call is for.
		var caller = context.GetCaller()?.FindFirst(ClaimTypes.Name)?.Value;
		var applied = ledger.TryTransfer(action.OperationId, action.FromAccount, action.ToAccount, action.Amount);
		Console.WriteLine($"[app]   transfer for {caller}: {(applied ? "applied" : "already applied, not repeated")}");
		return ValueTask.FromResult(new TransferReceipt("CONF-" + action.OperationId, ledger.BalanceOf(action.FromAccount)));
	}
}

internal sealed class CloseAccountHandler(Ledger ledger) : IActionHandler<CloseAccount>
{
	public ValueTask HandleAsync(CloseAccount action, IMessageContext context, CancellationToken cancellationToken)
	{
		ledger.Close(action.Account);
		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Stands in for a model. It asks for tool calls in a fixed order, including one with a missing argument and a
/// repeated transfer, and reads what the tools return. No model, no network.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
	private int _turn;

	public Task<ChatResponse> GetResponseAsync(
		IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
	{
		var turn = _turn++;
		return Task.FromResult(turn switch
		{
			// The model forgets the amount. The tool refuses and says which argument to supply.
			0 => Call("call-1", "transfer_funds", """{"fromAccount":"CHK-1","toAccount":"SAV-1","operationId":"op-1"}"""),
			1 => Call("call-2", "transfer_funds", """{"fromAccount":"CHK-1","toAccount":"SAV-1","amount":25,"operationId":"op-1"}"""),

			// The model repeats itself. The handler's own operation id keeps the money from moving twice.
			2 => Call("call-3", "transfer_funds", """{"fromAccount":"CHK-1","toAccount":"SAV-1","amount":25,"operationId":"op-1"}"""),
			3 => Call("call-4", "get_balance", """{"account":"SAV-1"}"""),
			4 => Call("call-5", "close_account", """{"account":"CHK-1"}"""),
			_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done: 25 moved to SAV-1, which now holds 35, and CHK-1 is closed.")),
		});
	}

	public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
		IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
		throw new NotSupportedException("The scripted client does not stream.");

	public object? GetService(Type serviceType, object? serviceKey = null) => null;

	public void Dispose()
	{
	}

	private static ChatResponse Call(string callId, string tool, string argumentsJson)
	{
		var arguments = new Dictionary<string, object?>();
		using (var document = JsonDocument.Parse(argumentsJson))
		{
			foreach (var property in document.RootElement.EnumerateObject())
			{
				arguments[property.Name] = property.Value.Clone();
			}
		}

		return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, tool, arguments)]));
	}
}
