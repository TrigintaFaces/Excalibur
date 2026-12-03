// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

using Excalibur.Dispatch.Middleware.Auth;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// A tool call is a dispatch: the pipeline decides, and the tool reports what the pipeline did.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PipelineShould
{
	private const string Transfer = """{"fromAccount":"A","toAccount":"B","amount":1}""";

	private static ServiceProvider WithAuthorization(RoleAuthorizationService authorization, params string[] roles) => Host.Build(
		t => t.UseCallerResolver((_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice", null, roles)))),
		d => d.UseAuthorization(),
		s => s.AddSingleton<IAuthorizationService>(authorization));

	private static ServiceProvider WithScript(Script script, Action<IServiceCollection>? services = null) => Host.Build(
		dispatch: d => d.UseMiddleware<PreProcessingStage>().UseMiddleware<AuthorizationStage>().UseMiddleware<ProcessingStage>(),
		services: s =>
		{
			s.AddSingleton(script);
			services?.Invoke(s);
		});

	// ---- authorization -------------------------------------------------------------------------------------

	[Fact]
	public async Task Run_the_handler_when_core_authorization_allows_the_caller()
	{
		var authorization = new RoleAuthorizationService();
		await using var provider = WithAuthorization(authorization, "teller");

		(await provider.CallAsync("transfer_funds", Transfer)).Status().ShouldBe("completed");

		authorization.Evaluated.ShouldHaveSingleItem().ShouldBe("alice");
		provider.GetRequiredService<Recorder>().Handled.Count.ShouldBe(1);
	}

	[Fact]
	public async Task Report_forbidden_and_not_run_the_handler_when_core_authorization_refuses()
	{
		var authorization = new RoleAuthorizationService();
		await using var provider = WithAuthorization(authorization, "visitor");

		var envelope = await provider.CallAsync("transfer_funds", Transfer);

		envelope.Status().ShouldBe("refused");
		envelope.Code().ShouldBe("forbidden");
		envelope.GetProperty("retry").GetString().ShouldBe("never");
		envelope.GetRawText().ShouldNotContain("role required");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Deny_a_caller_that_is_not_authenticated_even_when_it_carries_the_role()
	{
		var authorization = new RoleAuthorizationService();
		var anonymousWithRole = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
			[new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "teller")]));
		await using var provider = Host.Build(
			t => t.UseCallerResolver((_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(anonymousWithRole))),
			d => d.UseAuthorization(),
			s => s.AddSingleton<IAuthorizationService>(authorization));

		(await provider.CallAsync("transfer_funds", Transfer)).Code().ShouldBe("unauthenticated");

		authorization.Evaluated.ShouldBeEmpty();
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	// ---- the guard before the handler ----------------------------------------------------------------------

	[Fact]
	public async Task Refuse_on_the_path_a_message_an_inspector_reports_as_grant_authorized()
	{
		var inspector = new SwitchableInspector();
		await using var provider = Host.Build(services: s => s.AddSingleton<IGrantRequirementInspector>(inspector));
		_ = provider.GetRequiredService<AgentToolCatalog>();
		inspector.Reported = typeof(TransferFunds);

		var envelope = await provider.CallAsync("transfer_funds", Transfer);

		envelope.Status().ShouldBe("refused");
		envelope.Code().ShouldBe("grant_authorization_unsupported");
		envelope.GetProperty("error").GetProperty("message").GetString()!.ShouldContain("roles or policies");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();

		// Liveness: the guard refuses that message, not every message.
		(await provider.CallAsync("get_balance", """{"account":"A","kind":"Savings","asOf":null}""")).Status().ShouldBe("completed");
	}

	[Fact]
	public async Task Refuse_on_the_path_when_an_authorization_decision_was_recorded_by_another_authorizer()
	{
		var script = new Script { RecordForeignAuthorization = true };
		await using var provider = WithScript(script);

		var envelope = await provider.CallAsync("transfer_funds", Transfer);

		envelope.Code().ShouldBe("grant_authorization_unsupported");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();

		script.RecordForeignAuthorization = false;
		(await provider.CallAsync("transfer_funds", Transfer)).Status().ShouldBe("completed");
	}

	// ---- pipeline equivalence ------------------------------------------------------------------------------

	[Fact]
	public async Task Reach_the_handler_through_the_same_stages_as_a_direct_dispatch()
	{
		var script = new Script();
		await using var provider = WithScript(script);

		(await provider.CallAsync("transfer_funds", Transfer)).Status().ShouldBe("completed");
		var viaTool = script.Stages.ToArray();
		script.Stages.Clear();

		await using var scope = provider.CreateAsyncScope();
		var direct = await scope.ServiceProvider.GetRequiredService<IDispatcher>().DispatchAsync<TransferFunds, TransferReceipt>(
			new TransferFunds("A", "B", 1), new Excalibur.Dispatch.Messaging.MessageContext { RequestServices = scope.ServiceProvider }, CancellationToken.None);

		direct.Succeeded.ShouldBeTrue();
		viaTool.ShouldBe(["pre:TransferFunds", "authz:TransferFunds", "processing:TransferFunds"]);
		script.Stages.ToArray().ShouldBe(viaTool);
		provider.GetRequiredService<Recorder>().Handled.Count.ShouldBe(2);
	}

	// ---- outcomes ------------------------------------------------------------------------------------------

	[Fact]
	public async Task Report_a_declared_failure_with_the_handlers_own_code_and_words()
	{
		var script = new Script { ShortCircuit = Problems.NotFound };
		await using var provider = WithScript(script);

		var envelope = await provider.CallAsync("transfer_funds", Transfer);

		envelope.Status().ShouldBe("failed");
		envelope.Code().ShouldBe(ProblemDetailsTypes.NotFound);
		envelope.GetProperty("error").GetProperty("message").GetString().ShouldBe("There is no account with that number.");
		envelope.GetProperty("retry").GetString().ShouldBe("never");
		envelope.GetProperty("reference").GetString().ShouldNotBeNullOrWhiteSpace();
	}

	[Fact]
	public async Task Report_a_validation_failure_with_one_entry_per_member()
	{
		var script = new Script { ShortCircuit = Problems.Invalid };
		await using var provider = WithScript(script);

		var envelope = await provider.CallAsync("probe", """{"behaviour":"x"}""");

		envelope.Status().ShouldBe("refused");
		envelope.Code().ShouldBe("validation_failed");
		envelope.GetProperty("retry").GetString().ShouldBe("after_fixing_arguments");
		var member = envelope.GetProperty("error").GetProperty("members").EnumerateArray().ShouldHaveSingleItem();
		member.GetProperty("name").GetString().ShouldBe("behaviour");
		member.GetProperty("message").GetString().ShouldBe("Behaviour is not one this tool knows.");
	}

	[Theory]
	[InlineData(MessageDisposition.AcceptedForBackgroundExecution, "accepted")]
	[InlineData(MessageDisposition.SuppressedAsDuplicate, "duplicate")]
	[InlineData(MessageDisposition.InFlightElsewhere, "in_flight")]
	public async Task Never_report_a_disposition_other_than_handled_as_completed(MessageDisposition disposition, string status)
	{
		var script = new Script { ShortCircuit = () => new DispositionResult(disposition) };
		await using var provider = WithScript(script);

		var envelope = await provider.CallAsync("close_account", """{"account":"A"}""");

		envelope.Status().ShouldBe(status);
		envelope.TryGetProperty("result", out _).ShouldBeFalse();
		envelope.GetProperty("message").GetString()!.ShouldContain("Do not call the tool again");
		envelope.GetProperty("retry").GetString().ShouldBe("never");
	}

	[Fact]
	public async Task Throw_a_sanitized_exception_when_the_handler_throws_unexpectedly()
	{
		await using var provider = Host.Build();

		var thrown = await Should.ThrowAsync<InvalidOperationException>(
			async () => await provider.CallAsync("probe", """{"behaviour":"throw"}"""));

		thrown.InnerException.ShouldBeNull();
		thrown.Message.ShouldNotContain(ProbeHandler.Marker);
		thrown.ToString().ShouldNotContain(ProbeHandler.Marker);
		thrown.Message.ShouldContain("Reference:");
	}

	[Fact]
	public async Task Cancel_the_dispatch_and_propagate_cancellation_when_the_host_cancels()
	{
		await using var provider = Host.Build();
		var recorder = provider.GetRequiredService<Recorder>();
		using var cancellation = new CancellationTokenSource();

		var call = provider.CallAsync("probe", """{"behaviour":"wait"}""", cancellation.Token);
		await recorder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
		await cancellation.CancelAsync();

		_ = await Should.ThrowAsync<OperationCanceledException>(async () => await call.WaitAsync(TimeSpan.FromSeconds(20)));
		recorder.ObservedToken.IsCancellationRequested.ShouldBeTrue();
	}

	// ---- after the dispatch succeeded: completed, whatever happens next ----------------------------------------

	[Fact]
	public async Task Report_completed_with_the_result_omitted_when_the_result_is_too_large()
	{
		await using var provider = Host.Build(services: s => s.Configure<AgentToolsOptions>(static o => o.MaxResultBytes = 256));

		var envelope = await provider.CallAsync("probe", """{"behaviour":"large"}""");

		envelope.Status().ShouldBe("completed");
		envelope.GetProperty("resultOmitted").GetString().ShouldBe("result_too_large");
		envelope.TryGetProperty("result", out _).ShouldBeFalse();
		envelope.GetProperty("retry").GetString().ShouldBe("never");
		provider.GetRequiredService<Recorder>().Handled.Count.ShouldBe(1);
	}

	[Fact]
	public async Task Report_completed_with_the_result_omitted_when_the_result_cannot_be_serialized()
	{
		await using var provider = Host.Build(t => t.AddTool<UndefinedKind, Balance>(static o =>
		{
			o.Name = "undefined_kind";
			o.Description = "Returns a result that has no JSON representation.";
		}));

		var envelope = await provider.CallAsync("undefined_kind", "{}");

		envelope.Status().ShouldBe("completed");
		envelope.GetProperty("resultOmitted").GetString().ShouldBe("result_unavailable");
		provider.GetRequiredService<Recorder>().Handled.Count.ShouldBe(1);
	}

	[Fact]
	public async Task Report_completed_when_the_host_cancels_after_the_handler_returned()
	{
		await using var provider = Host.Build();
		var recorder = provider.GetRequiredService<Recorder>();
		using var cancellation = new CancellationTokenSource();
		recorder.OnProbe = (_, _) =>
		{
			// The effect has happened; the cancellation arrives before the tool reports.
			cancellation.Cancel();
			return Task.CompletedTask;
		};

		var envelope = await provider.CallAsync("probe", """{"behaviour":"custom"}""", cancellation.Token);

		envelope.Status().ShouldBe("completed");
		envelope.GetProperty("result").GetProperty("text").GetString().ShouldBe("done:custom");
	}

	// ---- approval ------------------------------------------------------------------------------------------

	[Fact]
	public async Task Hand_out_an_approval_marked_tool_wrapped_as_approval_required()
	{
		await using var provider = Host.Build();

		provider.Tool("close_account").ShouldBeOfType<ApprovalRequiredAIFunction>();
		provider.Tool("transfer_funds").ShouldNotBeOfType<ApprovalRequiredAIFunction>();
	}

	// ---- start-up ------------------------------------------------------------------------------------------

	[Fact]
	public void Refuse_to_start_and_name_every_tool_with_a_problem_together()
	{
		using var provider = Host.Build(
			t =>
			{
				t.AddTool<NoHandler, ProbeResult>(static o => { o.Name = "no_handler"; o.Description = "Has no handler."; });
				t.AddTool<NotInContext>(static o => { o.Name = "not_in_context"; o.Description = "Has no JSON metadata."; });
				t.AddTool<Probe, ProbeResult>(static o => { o.Name = "transfer_funds"; o.Description = "Reuses a name."; });
				t.AddTool<Probe, ProbeResult>(static o => { o.Name = "bad name!"; o.Description = "Has an invalid name."; });
				t.AddTool<Probe, ProbeResult>(static o => o.Name = "no_description");
				t.AddTool<UsesUndeclaredEnum>(static o => { o.Name = "undeclared_enum"; o.Description = "Uses an enum nobody declared."; });
			},
			services: s => s.AddSingleton<IGrantRequirementInspector>(new SwitchableInspector { Reported = typeof(GetBalance) }),
			defaultCaller: false);

		var failures = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<AgentToolCatalog>()).Failures.ToArray();

		failures.ShouldContain(static f => f.Contains("No caller resolver is registered"));
		failures.ShouldContain(static f => f.StartsWith("Tool 'no_handler': no handler is registered"));
		failures.ShouldContain(static f => f.StartsWith("Tool 'not_in_context': the JSON contract does not describe"));
		failures.ShouldContain(static f => f.StartsWith("Tool 'transfer_funds': the name is used by both"));
		failures.ShouldContain(static f => f.StartsWith("Tool 'bad name!': the name must be"));
		failures.ShouldContain(static f => f.StartsWith("Tool 'no_description': no description"));
		failures.ShouldContain(static f => f.StartsWith("Tool 'undeclared_enum':") && f.Contains("UseEnum<Mood>()"));
		failures.ShouldContain(static f => f.StartsWith("Tool 'get_balance':") && f.Contains("grant-authorized tools are not supported yet"));
	}

	[Fact]
	public void Start_when_every_tool_can_work()
	{
		using var provider = Host.Build();

		provider.GetRequiredService<AgentToolCatalog>().Tools.Select(static t => t.Name)
			.ShouldBe(["close_account", "get_balance", "probe", "transfer_funds"], ignoreOrder: true);
	}

	private sealed class SwitchableInspector : IGrantRequirementInspector
	{
		public Type? Reported { get; set; }

		public bool RequiresGrant(Type messageType) => messageType == Reported;
	}
}

public sealed record UndefinedKind : IDispatchAction<Balance>;

public sealed class UndefinedKindHandler(Recorder recorder) : IActionHandler<UndefinedKind, Balance>
{
	public ValueTask<Balance> HandleAsync(UndefinedKind action, IMessageContext context, CancellationToken cancellationToken)
	{
		recorder.Saw(action, context);
		return ValueTask.FromResult(new Balance("A", (AccountKind)99, 1, []));
	}
}

public sealed record NoHandler(string Value) : IDispatchAction<ProbeResult>;

public sealed record NotInContext(string Value) : IDispatchAction;

public sealed class NotInContextHandler : IActionHandler<NotInContext>
{
	public ValueTask HandleAsync(NotInContext action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

public enum Mood
{
	Calm,
	Cross,
}

public sealed record UsesUndeclaredEnum(Mood Mood) : IDispatchAction;

public sealed class UsesUndeclaredEnumHandler : IActionHandler<UsesUndeclaredEnum>
{
	public ValueTask HandleAsync(UsesUndeclaredEnum action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
