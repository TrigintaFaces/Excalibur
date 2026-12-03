// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch.Middleware.Auth;

using Microsoft.Extensions.AI;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// The tools driven the way a host drives them: a chat client that asks for a tool call, the first-party
/// function-invoking client that makes it, a real service provider built by the production registration, a real
/// dispatcher and real middleware. The chat client is scripted: no model and no network.
/// </summary>
// Category=Unit, deliberately, even though this wires several real components together. The category
// here selects a JOB, not a style: the unit shards run (Category=Unit|Category=DependencyInjection) and
// the integration legs run Category=Integration over the projects listed in an integration solution
// filter. This project is in none of those filters, so while these facts were tagged Integration they
// were selected by NO job and had never executed -- 11 facts, green in 248ms against a scripted client,
// needing no container, no emulator and no network, as the summary above says. Retag this only together
// with adding the project to an integration filter, or it stops running again.
[Trait("Category", "Unit")]
public sealed class FunctionInvocationShould
{
	private const string Transfer = """{"fromAccount":"A","toAccount":"B","amount":25}""";

	[Fact]
	public async Task Dispatch_the_call_a_model_asks_for_and_hand_the_model_the_result()
	{
		await using var provider = Host.Build();
		var model = new ScriptedChatClient(Call("transfer_funds", Transfer), Say("Done."));

		var response = await RunAsync(provider, model);

		response.Text.ShouldBe("Done.");
		var seen = model.ToolResult();
		seen.GetProperty("status").GetString().ShouldBe("completed");
		seen.GetProperty("result").GetProperty("amount").GetDecimal().ShouldBe(25m);
		provider.GetRequiredService<Recorder>().Handled.ShouldHaveSingleItem().ShouldBe(new TransferFunds("A", "B", 25m));
	}

	[Fact]
	public async Task Tell_the_model_forbidden_when_authorization_refuses()
	{
		await using var provider = Host.Build(
			t => t.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice", null, "visitor")))),
			d => d.UseAuthorization(),
			s => s.AddSingleton<IAuthorizationService>(new RoleAuthorizationService()));
		var model = new ScriptedChatClient(Call("transfer_funds", Transfer), Say("I cannot do that."));

		_ = await RunAsync(provider, model);

		model.ToolResult().GetProperty("error").GetProperty("code").GetString().ShouldBe("forbidden");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Tell_the_model_unauthenticated_when_no_caller_is_established()
	{
		await using var provider = Host.Build(t => t.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(null)));
		var model = new ScriptedChatClient(Call("transfer_funds", Transfer), Say("Please sign in."));

		_ = await RunAsync(provider, model);

		model.ToolResult().GetProperty("error").GetProperty("code").GetString().ShouldBe("unauthenticated");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Tell_the_model_which_argument_to_fix()
	{
		await using var provider = Host.Build();
		var model = new ScriptedChatClient(Call("transfer_funds", """{"fromAccount":"A","toAccount":"B"}"""), Say("How much?"));

		_ = await RunAsync(provider, model);

		var error = model.ToolResult().GetProperty("error");
		error.GetProperty("code").GetString().ShouldBe("invalid_arguments");
		error.GetProperty("message").GetString()!.ShouldContain("'amount'");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Tell_the_model_a_declared_failure_in_the_handlers_words()
	{
		var script = new Script { ShortCircuit = Problems.NotFound };
		await using var provider = Host.Build(
			dispatch: d => d.UseMiddleware<ProcessingStage>(),
			services: s => s.AddSingleton(script));
		var model = new ScriptedChatClient(Call("transfer_funds", Transfer), Say("No such account."));

		_ = await RunAsync(provider, model);

		var seen = model.ToolResult();
		seen.GetProperty("status").GetString().ShouldBe("failed");
		seen.GetProperty("error").GetProperty("message").GetString().ShouldBe("There is no account with that number.");
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Never_show_the_model_an_unexpected_exceptions_text(bool includeDetailedErrors)
	{
		await using var provider = Host.Build();
		var model = new ScriptedChatClient(Call("probe", """{"behaviour":"throw"}"""), Say("Something went wrong."));

		_ = await RunAsync(provider, model, includeDetailedErrors);

		// Everything the model was sent after the call, in every form.
		var everything = string.Join("\n", model.Requests[1].SelectMany(static m => m.Contents).Select(Describe));
		everything.ShouldNotContain(ProbeHandler.Marker);
		everything.ShouldNotContain(nameof(ProbeHandler));
		everything.ShouldContain("Error");
		provider.GetRequiredService<Recorder>().Handled.Count.ShouldBe(1);
	}

	[Fact]
	public async Task Stop_when_the_host_cancels_during_a_tool_call()
	{
		await using var provider = Host.Build();
		var recorder = provider.GetRequiredService<Recorder>();
		var model = new ScriptedChatClient(Call("probe", """{"behaviour":"wait"}"""), Say("unreachable"));
		using var cancellation = new CancellationTokenSource();

		var run = RunAsync(provider, model, cancellationToken: cancellation.Token);
		await recorder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
		await cancellation.CancelAsync();

		_ = await Should.ThrowAsync<OperationCanceledException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(20)));
		recorder.ObservedToken.IsCancellationRequested.ShouldBeTrue();
		model.Requests.Count.ShouldBe(1);
	}

	[Fact]
	public async Task Not_run_an_approval_marked_tool_before_it_is_approved()
	{
		await using var provider = Host.Build();
		var model = new ScriptedChatClient(Call("close_account", """{"account":"A"}"""));

		var response = await RunAsync(provider, model);

		response.Messages.SelectMany(static m => m.Contents).OfType<ToolApprovalRequestContent>().ShouldHaveSingleItem();
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Theory]
	[InlineData(false, 0)]
	[InlineData(true, 1)]
	public async Task Run_an_approval_marked_tool_once_after_approval_and_never_after_rejection(bool approved, int expectedRuns)
	{
		await using var provider = Host.Build();
		var model = new ScriptedChatClient(Call("close_account", """{"account":"A"}"""), Say("Understood."), Say("Understood."));
		var client = new FunctionInvokingChatClient(model);
		var options = new ChatOptions { Tools = [.. provider.GetRequiredService<AgentToolCatalog>().Tools] };
		List<ChatMessage> conversation = [new(ChatRole.User, "Close account A.")];

		var first = await client.GetResponseAsync(conversation, options);
		conversation.AddRange(first.Messages);
		var request = first.Messages.SelectMany(static m => m.Contents).OfType<ToolApprovalRequestContent>().ShouldHaveSingleItem();
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();

		conversation.Add(new ChatMessage(ChatRole.User, [request.CreateResponse(approved)]));
		_ = await client.GetResponseAsync(conversation, options);

		provider.GetRequiredService<Recorder>().Handled.Count.ShouldBe(expectedRuns);
	}

	private static async Task<ChatResponse> RunAsync(
		ServiceProvider provider, ScriptedChatClient model, bool includeDetailedErrors = false, CancellationToken cancellationToken = default)
	{
		// The catalog is read once, as a host that builds its agent once would read it.
		var options = new ChatOptions { Tools = [.. provider.GetRequiredService<AgentToolCatalog>().Tools] };
		using var client = new FunctionInvokingChatClient(model) { IncludeDetailedErrors = includeDetailedErrors };
		return await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Please.")], options, cancellationToken);
	}

	private static ChatResponse Call(string tool, string argumentsJson)
	{
		var arguments = new Dictionary<string, object?>();
		using (var document = JsonDocument.Parse(argumentsJson))
		{
			foreach (var property in document.RootElement.EnumerateObject())
			{
				arguments[property.Name] = property.Value.Clone();
			}
		}

		return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", tool, arguments)]));
	}

	private static ChatResponse Say(string text) => new(new ChatMessage(ChatRole.Assistant, text));

	private static string Describe(AIContent content) => content switch
	{
		FunctionResultContent result => (result.Result is JsonElement element ? element.GetRawText() : result.Result?.ToString())
			+ " " + result.Exception,
		TextContent text => text.Text,
		_ => content.ToString() ?? string.Empty,
	};

	/// <summary>A chat client that answers from a script and records what it was sent.</summary>
	private sealed class ScriptedChatClient(params ChatResponse[] script) : IChatClient
	{
		private readonly Queue<ChatResponse> _script = new(script);

		public List<List<ChatMessage>> Requests { get; } = [];

		public Task<ChatResponse> GetResponseAsync(
			IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			Requests.Add([.. messages]);
			return Task.FromResult(_script.Dequeue());
		}

		public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
			IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}

		/// <summary>The envelope the model was handed for its tool call.</summary>
		public JsonElement ToolResult() =>
			Requests[1].SelectMany(static m => m.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem()
				.Result.ShouldBeOfType<JsonElement>();
	}
}
