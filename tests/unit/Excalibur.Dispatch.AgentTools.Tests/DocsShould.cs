// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.AI;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// The documentation page shows code that is compiled and run here. Every C# block on the page is either a
/// named region of this project's sources, copied exactly, or a line that appears in them; the one block that
/// uses a package this repository does not build against is marked as such. The JSON the page prints is
/// compared with what a run produces.
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class DocsShould
{
	private static readonly string Root = FindRoot();
	private static readonly string Page = File.ReadAllText(Path.Combine(Root, "docs-site", "docs", "advanced", "agent-tools.md"));
	private static readonly string Sources = string.Join("\n", Directory
		.EnumerateFiles(Path.Combine(Root, "tests", "unit", "Excalibur.Dispatch.AgentTools.Tests"), "*.cs")
		.Where(static file => !file.EndsWith("DocsShould.cs", StringComparison.Ordinal))
		.Select(File.ReadAllText));

	[Fact]
	public void Show_only_code_that_is_compiled_here()
	{
		var blocks = CodeBlock().Matches(Page);
		var notCompiled = 0;
		var named = 0;
		foreach (Match block in blocks)
		{
			var marker = block.Groups["marker"].Value;
			var code = Normalize(block.Groups["code"].Value);
			if (marker == "not-compiled")
			{
				notCompiled++;
			}
			else if (marker.StartsWith("snippet: ", StringComparison.Ordinal))
			{
				named++;
				var name = marker["snippet: ".Length..];
				var region = Region().Matches(Sources).SingleOrDefault(match => match.Groups["name"].Value == name);
				region.ShouldNotBeNull($"the page shows a snippet named '{name}' and no source region has that name");
				code.ShouldBe(Normalize(region.Groups["code"].Value), $"the page's '{name}' snippet differs from the compiled region");
			}
			else
			{
				Normalize(Sources).ShouldContain(code, customMessage: "an unnamed C# block on the page appears in no compiled source");
			}
		}

		named.ShouldBeGreaterThanOrEqualTo(7);
		notCompiled.ShouldBe(1, "exactly one block (the Agent Framework line) is outside what this repository compiles");
	}

	[Fact]
	public async Task Print_the_schema_and_the_refusal_a_run_produces()
	{
		await using var provider = Host.Build();

		var printedSchema = SchemaBlock().Match(Page).Groups["json"].Value.Trim();
		provider.Tool("transfer_funds").JsonSchema.GetRawText().ShouldBe(printedSchema);

		var printedRefusal = Page.Split('\n').Single(static line => line.StartsWith("{\"status\":\"refused\"", StringComparison.Ordinal));
		using var printed = JsonDocument.Parse(printedRefusal);
		var actual = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B"}""");
		actual.GetProperty("error").GetRawText().ShouldBe(printed.RootElement.GetProperty("error").GetRawText());
		actual.GetProperty("retry").GetString().ShouldBe(printed.RootElement.GetProperty("retry").GetString());
	}

	[Fact]
	public async Task Run_the_registration_and_chat_client_examples()
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton<Recorder>();
		services.AddScoped(static _ => new CurrentJob { Owner = Host.User("alice"), TenantId = "acme" });
		DocsExamples.Register(services);

		// This project's other fixtures are tools too, and they are described by a second context.
		services.AddDispatch(static dispatch => dispatch.AddAgentTools(static tools => tools.UseJsonTypeInfoResolver(Host.AllJson)));
		await using var provider = services.BuildServiceProvider();

		using var model = new OneCall();
		(await DocsExamples.AskAsync(provider, model)).ShouldBe("Done.");

		var seen = provider.GetRequiredService<Recorder>().Callers.ShouldHaveSingleItem();
		seen.Subject.ShouldBe("alice");
		seen.Tenant.ShouldBe("acme");
	}

	[Fact]
	public void Register_each_caller_recipe()
	{
		foreach (var recipe in new Action<IServiceCollection>[] { DocsExamples.CallerForWeb, DocsExamples.CallerForWorker, DocsExamples.CallerForTest })
		{
			var services = new ServiceCollection();
			recipe(services);

			services.ShouldContain(static descriptor => descriptor.ServiceType == typeof(IAgentToolCallerResolver));
		}
	}

	private static string Normalize(string code) =>
		string.Join("\n", code.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n').Select(static line => line.Trim()).Where(static line => line.Length > 0));

	private static string FindRoot()
	{
		for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
		{
			if (File.Exists(Path.Combine(directory.FullName, "Excalibur.sln")))
			{
				return directory.FullName;
			}
		}

		throw new InvalidOperationException("The repository root was not found above the test output directory.");
	}

	[GeneratedRegex(@"(?:<!-- (?<marker>[^>]+?) -->\r?\n)?```csharp\r?\n(?<code>.*?)```", RegexOptions.Singleline)]
	private static partial Regex CodeBlock();

	[GeneratedRegex(@"// <docs:(?<name>[a-z-]+)>\r?\n(?<code>.*?)[ \t]*// </docs:\k<name>>", RegexOptions.Singleline)]
	private static partial Regex Region();

	[GeneratedRegex(@"<!-- schema: transfer_funds -->\r?\n```json\r?\n(?<json>.*?)```", RegexOptions.Singleline)]
	private static partial Regex SchemaBlock();

	private sealed class OneCall : IChatClient
	{
		private int _turn;

		public Task<ChatResponse> GetResponseAsync(
			IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			Task.FromResult(_turn++ == 0
				? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "transfer_funds", new Dictionary<string, object?>
				{
					["fromAccount"] = JsonSerializer.SerializeToElement("CHK-1"),
					["toAccount"] = JsonSerializer.SerializeToElement("SAV-1"),
					["amount"] = JsonSerializer.SerializeToElement(25),
				})]))
				: new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));

		public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
			IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();

		public object? GetService(Type serviceType, object? serviceKey = null) => null;

		public void Dispose()
		{
		}
	}
}
