// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

using Shouldly;

using Xunit;

namespace Excalibur.Dispatch.AgentTools.NewestAbstractions.Tests;

/// <summary>
/// The package's binary, loaded and run against the newest abstractions line.
/// </summary>
[Trait("Category", "Unit")]
public sealed class NewestAbstractionsLineShould
{
	[Fact]
	public void Be_the_line_this_project_resolved()
	{
		// The control: if the override stopped applying, every other arm here would run on the referenced
		// line and pass while measuring nothing new.
		typeof(AIFunction).Assembly.GetName().Version!.Major.ShouldBe(11);
	}

	[Fact]
	public async Task Run_a_tool_end_to_end()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddDispatch(dispatch =>
		{
			dispatch.AddHandlersFromAssembly(typeof(NewestAbstractionsLineShould).Assembly);
			dispatch.AddAgentTools(tools =>
			{
				tools.AddDiscoveredTools();
				tools.UseJsonTypeInfoResolver(PinJson.Default);
				tools.UseCallerResolver(static (_, _, _) => ValueTask.FromResult<AgentToolCaller?>(new AgentToolCaller(
					new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "test")))));
			});
		});
		await using var provider = services.BuildServiceProvider();
		var catalog = provider.GetRequiredService<AgentToolCatalog>();

		catalog.TryGetTool("echo", out var echo).ShouldBeTrue();
		echo!.JsonSchema.GetProperty("required").EnumerateArray().Select(static e => e.GetString()).ShouldBe(["text"]);
		echo.ReturnJsonSchema.ShouldNotBeNull();

		var completed = (JsonElement)(await echo.InvokeAsync(new AIFunctionArguments { ["text"] = JsonSerializer.SerializeToElement("hi") }))!;
		completed.GetProperty("status").GetString().ShouldBe("completed");
		completed.GetProperty("result").GetProperty("text").GetString().ShouldBe("hi");

		var refused = (JsonElement)(await echo.InvokeAsync(new AIFunctionArguments()))!;
		refused.GetProperty("error").GetProperty("code").GetString().ShouldBe("invalid_arguments");

		catalog.TryGetTool("guarded", out var guarded).ShouldBeTrue();
		guarded.ShouldBeOfType<ApprovalRequiredAIFunction>();
	}

	[Fact]
	public async Task Still_offer_the_members_the_tool_class_overrides()
	{
		// Compiled against the newest line: a renamed or re-typed member fails the build of this project.
		AIFunction function = new SameShape();

		function.Name.ShouldBe("same_shape");
		function.Description.ShouldBe("d");
		function.JsonSchema.ValueKind.ShouldBe(JsonValueKind.Object);
		function.ReturnJsonSchema.ShouldBeNull();
		(await function.InvokeAsync(new AIFunctionArguments { Services = null, Context = new Dictionary<object, object?>() }, CancellationToken.None))
			.ShouldBe("ok");
	}

	private sealed class SameShape : AIFunction
	{
		public override string Name => "same_shape";

		public override string Description => "d";

		public override JsonElement JsonSchema => JsonDocument.Parse("{}").RootElement.Clone();

		public override JsonElement? ReturnJsonSchema => null;

		protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
			ValueTask.FromResult<object?>("ok");
	}
}

[AgentTool("echo", Description = "Returns its text.")]
public sealed record Echo([property: Description("The text to return.")] string Text) : IDispatchAction<Echoed>;

public sealed record Echoed(string Text);

[AgentTool("guarded", Description = "Needs approval.", RequiresApproval = true)]
public sealed record Guarded([property: Description("Ignored.")] string Text) : IDispatchAction;

[JsonSerializable(typeof(Echo))]
[JsonSerializable(typeof(Echoed))]
[JsonSerializable(typeof(Guarded))]
internal sealed partial class PinJson : JsonSerializerContext;

public sealed class EchoHandler : IActionHandler<Echo, Echoed>
{
	public ValueTask<Echoed> HandleAsync(Echo action, IMessageContext context, CancellationToken cancellationToken) =>
		ValueTask.FromResult(new Echoed(action.Text));
}

public sealed class GuardedHandler : IActionHandler<Guarded>
{
	public ValueTask HandleAsync(Guarded action, IMessageContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
