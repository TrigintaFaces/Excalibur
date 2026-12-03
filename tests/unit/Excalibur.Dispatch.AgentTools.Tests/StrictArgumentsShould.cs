// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json;

namespace Excalibur.Dispatch.AgentTools.Tests;

/// <summary>
/// The first arm. The smallest example, written exactly as a consumer writes it (a positional record behind a
/// source-generated JSON context with no options), must refuse what a strict contract refuses. With the bare
/// context every one of these was accepted: a model that omitted the amount transferred zero.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StrictArgumentsShould
{
	[Fact]
	public async Task Refuse_a_transfer_with_the_amount_missing_and_dispatch_nothing()
	{
		await using var provider = Host.Build();

		var envelope = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B"}""");

		envelope.Status().ShouldBe("refused");
		envelope.Code().ShouldBe("invalid_arguments");
		envelope.GetProperty("error").GetProperty("message").GetString()!.ShouldContain("'amount' is required (number)");
		envelope.GetProperty("retry").GetString().ShouldBe("after_fixing_arguments");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Bind_camel_case_arguments_to_the_message()
	{
		await using var provider = Host.Build();

		var envelope = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":"B","amount":12.5}""");

		envelope.Status().ShouldBe("completed");
		envelope.GetProperty("result").GetProperty("confirmationNumber").GetString().ShouldBe("CONF-1");
		provider.GetRequiredService<Recorder>().Handled.ShouldHaveSingleItem()
			.ShouldBe(new TransferFunds("A", "B", 12.5m));
	}

	[Fact]
	public async Task Refuse_an_unknown_argument()
	{
		await using var provider = Host.Build();

		var envelope = await provider.CallAsync(
			"transfer_funds", """{"fromAccount":"A","toAccount":"B","amount":1,"isAdmin":true}""");

		envelope.Code().ShouldBe("invalid_arguments");
		envelope.GetProperty("error").GetProperty("message").GetString()!.ShouldContain("'isAdmin' is not an argument");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Refuse_null_in_a_member_that_is_not_nullable()
	{
		await using var provider = Host.Build();

		var envelope = await provider.CallAsync("transfer_funds", """{"fromAccount":"A","toAccount":null,"amount":1}""");

		envelope.Code().ShouldBe("invalid_arguments");
		envelope.GetProperty("error").GetProperty("message").GetString()!.ShouldContain("'toAccount' must be string");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Refuse_the_code_spelling_of_an_argument_name()
	{
		await using var provider = Host.Build();

		var envelope = await provider.CallAsync("transfer_funds", """{"FromAccount":"A","toAccount":"B","amount":1}""");

		envelope.Code().ShouldBe("invalid_arguments");
		provider.GetRequiredService<Recorder>().Handled.ShouldBeEmpty();
	}

	[Fact]
	public async Task Export_a_schema_that_lists_the_members_as_the_reader_requires_them()
	{
		await using var provider = Host.Build();

		var schema = provider.Tool("transfer_funds").JsonSchema;

		schema.GetProperty("type").GetString().ShouldBe("object");
		schema.GetProperty("properties").EnumerateObject().Select(static p => p.Name)
			.ShouldBe(["fromAccount", "toAccount", "amount"]);
		schema.GetProperty("required").EnumerateArray().Select(static e => e.GetString())
			.ShouldBe(["fromAccount", "toAccount", "amount"]);
		schema.GetProperty("additionalProperties").ValueKind.ShouldBe(JsonValueKind.False);
		schema.GetProperty("properties").GetProperty("amount").GetProperty("type").GetString().ShouldBe("number");
		schema.GetProperty("properties").GetProperty("toAccount").GetProperty("type").GetString().ShouldBe("string");
		schema.GetProperty("properties").GetProperty("amount").GetProperty("description").GetString().ShouldBe("How much to move.");
	}

	[Fact]
	public async Task Never_show_the_model_a_type_name_a_namespace_or_a_path()
	{
		await using var provider = Host.Build();

		foreach (var arguments in new[]
		{
			"""{"fromAccount":"A","toAccount":"B"}""",
			"""{"fromAccount":"A","toAccount":"B","amount":"lots"}""",
			"""{"fromAccount":{"x":1},"toAccount":"B","amount":1}""",
			"""{"fromAccount":"A","toAccount":"B","amount":1,"extra":1}""",
		})
		{
			var text = (await provider.CallAsync("transfer_funds", arguments)).GetRawText();

			text.ShouldNotContain("TransferFunds");
			text.ShouldNotContain("Excalibur");
			text.ShouldNotContain("System.");
			text.ShouldNotContain("$.");
			text.ShouldNotContain("LineNumber");
		}
	}
}
