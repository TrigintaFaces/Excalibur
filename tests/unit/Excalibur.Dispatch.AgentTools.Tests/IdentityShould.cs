// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;
using System.Text.Json;

using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Middleware.Auth;

using Microsoft.Extensions.AI;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// One invocation, one identity, one scope. The caller is resolved for each invocation and nothing about it is
/// captured in a tool or taken from the provider a host attached when the agent was built.
/// </summary>
[Trait("Category", "Unit")]
public sealed class IdentityShould
{
	private static readonly AsyncLocal<string?> CurrentUser = new();

	[Fact]
	public async Task Refuse_as_unauthenticated_when_the_resolver_returns_no_caller()
	{
		await using var provider = Host.Build(t => t.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(null)));

		var envelope = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B","amount":1}""");

		envelope.Status().ShouldBe("refused");
		envelope.Code().ShouldBe("unauthenticated");
		envelope.GetProperty("retry").GetString().ShouldBe("never");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Refuse_as_unauthenticated_when_the_resolver_throws()
	{
		await using var provider = Host.Build(t => t.UseCallerResolver(static (_, _, _) => throw new InvalidOperationException(ProbeHandler.Marker)));

		var envelope = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B","amount":1}""");

		envelope.Code().ShouldBe("unauthenticated");
		envelope.GetRawText().ShouldNotContain(ProbeHandler.Marker);
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Refuse_as_unauthenticated_when_the_resolver_takes_too_long()
	{
		await using var provider = Host.Build(
			t => t.UseCallerResolver(static async (_, _, cancellationToken) =>
			{
				await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
				return new AgentToolCaller(Host.User("late"));
			}),
			services: s => s.Configure<AgentToolsOptions>(static o => o.CallerResolutionTimeout = TimeSpan.FromMilliseconds(50)));

		var envelope = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B","amount":1}""");

		envelope.Code().ShouldBe("unauthenticated");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Theory]
	[InlineData(" acme")]
	[InlineData("acme ")]
	[InlineData("")]
	public async Task Refuse_a_padded_or_empty_tenant_without_trimming_it(string tenant)
	{
		await using var provider = Host.Build(t => t.UseCallerResolver((_, _, _) =>
			ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice"), tenant))));

		var envelope = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B","amount":1}""");

		envelope.Code().ShouldBe("invalid_tenant");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Hand_the_handler_the_resolved_caller_and_tenant()
	{
		await using var provider = Host.Build(t => t.UseCallerResolver(static (_, _, _) =>
			ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice"), "acme"))));

		(await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B","amount":1}""")).Status().ShouldBe("completed");

		var seen = provider.GetRequiredService<Recorder>().Callers.ShouldHaveSingleItem();
		seen.Subject.ShouldBe("alice");
		seen.Tenant.ShouldBe("acme");
	}

	[Fact]
	public async Task Run_every_invocation_in_its_own_scope_and_never_in_the_scope_the_host_attached()
	{
		await using var provider = Host.Build();
		await using var hostScope = provider.CreateAsyncScope();
		var tool = provider.Tool("transfer_funds");

		for (var call = 0; call < 2; call++)
		{
			var arguments = new AIFunctionArguments
			{
				["fromAccount"] = JsonSerializer.SerializeToElement("A"),
				["toAccount"] = JsonSerializer.SerializeToElement("B"),
				["amount"] = JsonSerializer.SerializeToElement(1),
				Services = hostScope.ServiceProvider,
			};
			_ = await tool.InvokeAsync(arguments);
		}

		var scopes = provider.GetRequiredService<Recorder>().Callers.Select(static c => c.Scope).ToArray();
		scopes.Length.ShouldBe(2);
		scopes[0].ShouldNotBeSameAs(scopes[1]);
		scopes.ShouldNotContain(hostScope.ServiceProvider);
		scopes.ShouldNotContain(provider);
	}

	/// <summary>
	/// An agent is built once and reused. Two callers use the same catalog at the same time: each invocation
	/// sees its own caller and its own scope.
	/// </summary>
	[Fact]
	public async Task Serve_two_callers_concurrently_from_one_catalog_each_as_themselves()
	{
		await using var provider = Host.Build(t => t.UseCallerResolver(static (_, _, _) =>
			ValueTask.FromResult<AgentToolCaller?>(CurrentUser.Value is { } user ? new AgentToolCaller(Host.User(user), user + "-tenant") : null)));
		var recorder = provider.GetRequiredService<Recorder>();
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var entered = 0;
		recorder.OnProbe = async (_, _) =>
		{
			_ = Interlocked.Increment(ref entered);
			await release.Task.ConfigureAwait(false);
		};

		// The same tool instance, obtained once, as a host that built its agent once would hold it.
		var tool = provider.Tool("probe");

		async Task<JsonElement> CallAs(string user)
		{
			CurrentUser.Value = user;
			var result = await tool.InvokeAsync(new AIFunctionArguments { ["behaviour"] = JsonSerializer.SerializeToElement("custom") });
			return (JsonElement)result!;
		}

		var alice = Task.Run(() => CallAs("alice"));
		var bob = Task.Run(() => CallAs("bob"));
		await WaitUntilAsync(() => Volatile.Read(ref entered) == 2);
		release.SetResult();

		(await alice).Status().ShouldBe("completed");
		(await bob).Status().ShouldBe("completed");
		var seen = recorder.Callers.ToArray();
		seen.Select(static c => c.Subject).OrderBy(static s => s).ShouldBe(["alice", "bob"]);
		seen.Single(static c => c.Subject == "alice").Tenant.ShouldBe("alice-tenant");
		seen.Single(static c => c.Subject == "bob").Tenant.ShouldBe("bob-tenant");
		seen[0].Scope.ShouldNotBeSameAs(seen[1].Scope);
	}

	/// <summary>
	/// A tool handler that dispatches a follow-up message three ways. On each, the caller is the entry point's.
	/// It is never an identity taken from somewhere else, and never silently absent.
	/// </summary>
	[Fact]
	public async Task Carry_the_caller_to_a_follow_up_dispatch_made_three_ways()
	{
		var authorization = new RoleAuthorizationService();
		await using var provider = Host.Build(
			t => t.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice", null, "teller")))),
			d => d.UseAuthorization(),
			s => s.AddSingleton<IAuthorizationService>(authorization));
		var recorder = provider.GetRequiredService<Recorder>();
		var outcomes = new List<string>();
		recorder.OnProbe = async (context, cancellationToken) =>
		{
			var dispatcher = context.RequestServices.GetRequiredService<IDispatcher>();
			var followUp = new GetBalance("A", AccountKind.Checking, null);
			outcomes.Add("reused:" + (await dispatcher.DispatchAsync<GetBalance, Balance>(followUp, context, cancellationToken)).Succeeded);
			outcomes.Add("child:" + (await dispatcher.DispatchAsync<GetBalance, Balance>(followUp, context.CreateChildContext(), cancellationToken)).Succeeded);
			try
			{
				outcomes.Add("contextless:" + (await dispatcher.DispatchAsync<GetBalance, Balance>(followUp, cancellationToken)).Succeeded);
			}
			catch (UnauthorizedAccessException)
			{
				outcomes.Add("contextless:refused");
			}
		};

		(await provider.CallAsync("probe", """{"behaviour":"custom"}""")).Status().ShouldBe("completed");

		outcomes.Take(2).ShouldBe(["reused:True", "child:True"]);
		outcomes[2].ShouldBeOneOf("contextless:True", "contextless:refused");

		// Every handler that ran, ran for alice; every authorization decision was made about alice.
		recorder.Callers.Select(static c => c.Subject).ShouldAllBe(static subject => subject == "alice");
		authorization.Evaluated.ShouldAllBe(static subject => subject == "alice");
		recorder.Callers.Count.ShouldBe(outcomes[2] == "contextless:True" ? 4 : 3);
	}

	/// <summary>
	/// Copying a context's feature entries into another context does not carry the caller with them.
	/// </summary>
	[Fact]
	public async Task Not_let_a_caller_be_transplanted_by_copying_feature_entries()
	{
		await using var provider = Host.Build();
		var recorder = provider.GetRequiredService<Recorder>();
		ClaimsPrincipal? onSource = null, onTarget = null, onChild = null;
		recorder.OnProbe = (context, _) =>
		{
			var target = new Excalibur.Dispatch.Messaging.MessageContext();
			foreach (var entry in context.Features)
			{
				target.Features[entry.Key] = entry.Value;
			}

			onSource = context.GetCaller();
			onTarget = target.GetCaller();
			onChild = context.CreateChildContext().GetCaller();
			return Task.CompletedTask;
		};

		(await provider.CallAsync("probe", """{"behaviour":"custom"}""")).Status().ShouldBe("completed");

		onSource.ShouldNotBeNull();
		onChild.ShouldBeSameAs(onSource);
		onTarget.ShouldBeNull();
	}

	[Fact]
	public async Task Give_the_resolver_the_tool_name_the_call_id_and_the_host_services()
	{
		AgentToolInvocationContext? seen = null;
		await using var provider = Host.Build(t => t.UseCallerResolver((_, invocation, _) =>
		{
			seen = invocation;
			return ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice")));
		}));
		await using var hostScope = provider.CreateAsyncScope();

		var arguments = new AIFunctionArguments
		{
			["account"] = JsonSerializer.SerializeToElement("A"),
			Services = hostScope.ServiceProvider,
			Context = new Dictionary<object, object?> { [AgentToolInvocationContext.CallIdContextKey] = "call-17" },
		};
		_ = await provider.Tool("close_account").InvokeAsync(arguments);

		seen.ShouldNotBeNull();
		seen.ToolName.ShouldBe("close_account");
		seen.CallId.ShouldBe("call-17");
		seen.HostServices.ShouldBeSameAs(hostScope.ServiceProvider);
	}

	private static async Task WaitUntilAsync(Func<bool> condition)
	{
		var deadline = DateTime.UtcNow.AddSeconds(30);
		while (!condition())
		{
			DateTime.UtcNow.ShouldBeLessThan(deadline, "the condition was not reached in time");
			await Task.Delay(10).ConfigureAwait(false);
		}
	}
}
