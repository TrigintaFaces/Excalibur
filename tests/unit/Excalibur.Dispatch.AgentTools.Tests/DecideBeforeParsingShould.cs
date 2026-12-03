// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch.AgentTools.Internal;
using Excalibur.Dispatch.Middleware.Auth;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// Everything that can be decided from the tool and the caller is decided before the model's arguments are
/// handed to the reader. The arguments here are ones the reader would refuse, so a call that reaches the reader
/// shows up both in the count and in the code.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DecideBeforeParsingShould
{
	private const string Hostile = """{"fromAccount":{"nested":[[[[1]]]]},"unknown":true}""";
	private const string Valid = """{"fromAccount":"A","toAccount":"B","amount":1}""";

	private static long Reads(IServiceProvider provider) => provider.GetRequiredService<AgentToolRuntime>().ArgumentReads;

	[Fact]
	public async Task Not_read_the_arguments_of_a_call_with_no_caller()
	{
		await using var provider = Host.Build(t => t.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(null)));

		(await provider.CallAsync("transfer_funds", Hostile)).Code().ShouldBe("unauthenticated");

		Reads(provider).ShouldBe(0);
	}

	[Fact]
	public async Task Not_read_the_arguments_of_a_call_whose_caller_is_not_authenticated_where_authorization_applies()
	{
		var anonymous = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "teller")]));
		await using var provider = Host.Build(
			t => t.UseCallerResolver((_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(anonymous))),
			d => d.UseAuthorization(),
			s => s.AddSingleton<IAuthorizationService>(new RoleAuthorizationService()));

		(await provider.CallAsync("transfer_funds", Hostile)).Code().ShouldBe("unauthenticated");

		Reads(provider).ShouldBe(0);
	}

	[Fact]
	public async Task Not_read_the_arguments_of_a_call_with_a_malformed_tenant()
	{
		await using var provider = Host.Build(t => t.UseCallerResolver(static (_, _, _) =>
			ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice"), " acme"))));

		(await provider.CallAsync("transfer_funds", Hostile)).Code().ShouldBe("invalid_tenant");

		Reads(provider).ShouldBe(0);
	}

	[Fact]
	public async Task Not_read_the_arguments_of_a_call_to_a_grant_authorized_tool()
	{
		var inspector = new LateInspector();
		await using var provider = Host.Build(services: s => s.AddSingleton<IGrantRequirementInspector>(inspector));
		_ = provider.GetRequiredService<AgentToolCatalog>();
		inspector.Reported = typeof(TransferFunds);

		(await provider.CallAsync("transfer_funds", Hostile)).Code().ShouldBe("grant_authorization_unsupported");

		Reads(provider).ShouldBe(0);
	}

	[Fact]
	public async Task Read_the_arguments_once_for_a_call_that_is_admitted()
	{
		await using var provider = Host.Build(
			t => t.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice", null, "teller")))),
			d => d.UseAuthorization(),
			s => s.AddSingleton<IAuthorizationService>(new RoleAuthorizationService()));

		(await provider.CallAsync("transfer_funds", Valid)).Status().ShouldBe("completed");
		Reads(provider).ShouldBe(1);

		(await provider.CallAsync("transfer_funds", Hostile)).Code().ShouldBe("invalid_arguments");
		Reads(provider).ShouldBe(2);
	}

	/// <summary>
	/// The early check never stands in for the pipeline: a caller it lets through is still refused by the
	/// pipeline's authorization, after the arguments were read.
	/// </summary>
	[Fact]
	public async Task Leave_the_pipeline_as_the_authority_for_a_call_it_lets_through()
	{
		var authorization = new RoleAuthorizationService();
		await using var provider = Host.Build(
			t => t.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(Host.User("alice", null, "visitor")))),
			d => d.UseAuthorization(),
			s => s.AddSingleton<IAuthorizationService>(authorization));

		(await provider.CallAsync("transfer_funds", Valid)).Code().ShouldBe("forbidden");

		Reads(provider).ShouldBe(1);
		authorization.Evaluated.ShouldHaveSingleItem().ShouldBe("alice");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	/// <summary>
	/// Liveness: with no authorization stage an unauthenticated principal is the application's own decision,
	/// and the early check does not refuse it.
	/// </summary>
	[Fact]
	public async Task Not_refuse_an_unauthenticated_principal_when_no_authorization_stage_applies()
	{
		var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
		await using var provider = Host.Build(t => t.UseCallerResolver((_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(anonymous))));

		(await provider.CallAsync("transfer_funds", Valid)).Status().ShouldBe("completed");
	}

	private sealed class LateInspector : IGrantRequirementInspector
	{
		public Type? Reported { get; set; }

		public bool RequiresGrant(Type messageType) => messageType == Reported;
	}
}
