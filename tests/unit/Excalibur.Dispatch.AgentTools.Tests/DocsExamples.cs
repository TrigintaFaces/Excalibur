// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Microsoft.Extensions.AI;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// The code the documentation page shows. Each marked region is copied into the page; a test fails when the
/// page and the region differ, and the regions are compiled and run by the tests in this project.
/// </summary>
internal static class DocsExamples
{
	internal static void Register(IServiceCollection services)
	{
		// <docs:registration>
		services.AddDispatch(dispatch =>
		{
			dispatch.AddHandlersFromAssembly(typeof(TransferFunds).Assembly);
			dispatch.AddAgentTools(tools =>
			{
				tools.AddDiscoveredTools();                     // generated: one call per [AgentTool] in this project
				tools.UseJsonTypeInfoResolver(AppJson.Default); // your source-generated JSON context
				tools.UseCallerResolver<SignedInUserResolver>(); // where the caller comes from: required
			});
		});
		// </docs:registration>
	}

	internal static async Task<string> AskAsync(IServiceProvider provider, IChatClient chatClient)
	{
		// <docs:chatclient>
		var catalog = provider.GetRequiredService<AgentToolCatalog>();
		var options = new ChatOptions { Tools = [.. catalog.Tools] };

		using var client = new FunctionInvokingChatClient(chatClient);
		var response = await client.GetResponseAsync("Move 25 from CHK-1 to SAV-1.", options);
		// </docs:chatclient>
		return response.Text;
	}

	internal static void CallerForWeb(IServiceCollection services)
	{
		// <docs:caller-web>
		services.AddHttpContextAccessor();
		services.AddDispatch(dispatch => dispatch.AddAgentTools(tools =>
		{
			tools.AddDiscoveredTools();
			tools.UseJsonTypeInfoResolver(AppJson.Default);
			tools.UseHttpContextCaller(); // the user of the HTTP request that is invoking the tool
		}));
		// </docs:caller-web>
	}

	internal static void CallerForWorker(IServiceCollection services)
	{
		// <docs:caller-worker>
		services.AddDispatch(dispatch => dispatch.AddAgentTools(tools =>
		{
			tools.AddDiscoveredTools();
			tools.UseJsonTypeInfoResolver(AppJson.Default);
			tools.UseCallerResolver(static (services, invocation, cancellationToken) =>
			{
				// The scope is created for this invocation, so a scoped service here belongs to this call.
				var job = services.GetRequiredService<CurrentJob>();
				return ValueTask.FromResult<AgentToolCaller?>(
					job.Owner is null ? null : new AgentToolCaller(job.Owner, job.TenantId));
			});
		}));
		// </docs:caller-worker>
	}

	internal static void CallerForTest(IServiceCollection services)
	{
		// <docs:caller-test>
		var alice = new ClaimsPrincipal(new ClaimsIdentity(
			[new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "teller")],
			authenticationType: "test"));

		services.AddDispatch(dispatch => dispatch.AddAgentTools(tools =>
		{
			tools.AddDiscoveredTools();
			tools.UseJsonTypeInfoResolver(AppJson.Default);
			tools.UseCallerResolver((_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(alice)));
		}));
		// </docs:caller-test>
	}

	internal static void Authorize(Excalibur.Dispatch.Configuration.IDispatchBuilder dispatch)
	{
		dispatch.UseAuthorization();
	}

	internal static void Explicit(IAgentToolsBuilder tools)
	{
		// <docs:explicit>
		tools.AddTool<GetBalance, Balance>(options =>
		{
			options.Name = "read_balance";
			options.Description = "Reads the balance of one account.";
			options.MemberDescriptions["Account"] = "The account to look up.";
			options.UseEnum<AccountKind>(); // every enum the message or its result uses
		});
		// </docs:explicit>
	}
}

// <docs:resolver>
public sealed class SignedInUserResolver(CurrentJob job) : IAgentToolCallerResolver
{
	public ValueTask<AgentToolCaller?> ResolveAsync(AgentToolInvocationContext invocation, CancellationToken cancellationToken) =>
		ValueTask.FromResult(job.Owner is null ? null : new AgentToolCaller(job.Owner, job.TenantId));
}
// </docs:resolver>

/// <summary>Stands for whatever per-invocation state an application has.</summary>
public sealed class CurrentJob
{
	public ClaimsPrincipal? Owner { get; set; }

	public string? TenantId { get; set; }
}
