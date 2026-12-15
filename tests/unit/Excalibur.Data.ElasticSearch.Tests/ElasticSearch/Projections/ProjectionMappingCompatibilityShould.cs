// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Nodes;

using Excalibur.Data.ElasticSearch.Internal;
using Excalibur.Data.ElasticSearch.Projections;

namespace Excalibur.Data.ElasticSearch.Tests.ElasticSearch.Projections;

[Trait("Category", "Unit")]
[Trait("Component", "Projections")]
[Trait("Pattern", "Unit")]
public sealed class ProjectionMappingCompatibilityShould
{
	private const string Declared = """
		{"status":{"type":"keyword"},"excaliburProjectionPosition":{"type":"long"},
		 "address":{"type":"object","properties":{"code":{"type":"keyword"}}}}
		""";

	[Fact]
	public void PlanOnlyMissingFieldsIncludingObjectChildrenAndMultiFields()
	{
		var expected = JsonNode.Parse("""
			{"clientType":{"type":"keyword"},"media":{"type":"nested","properties":{
			 "mute":{"type":"object","properties":{"amount":{"type":"scaled_float","scaling_factor":100}}},
			 "name":{"type":"keyword"}}},"title":{"type":"text","fields":{"raw":{"type":"keyword"}}}}
			""")!.AsObject();
		var stored = JsonNode.Parse("""
			{"media":{"type":"nested","properties":{"name":{"type":"keyword"}}},
			 "title":{"type":"text"},"extra":{"type":"long"}}
			""")!.AsObject();

		ProjectionMappingCompatibility.PlanAdditions(expected, stored, out var additions).ShouldBeNull();
		additions.Count.ShouldBe(3);
		additions["clientType"]!["type"]!.GetValue<string>().ShouldBe("keyword");
		additions["media"]!["type"]!.GetValue<string>().ShouldBe("nested");
		var children = additions["media"]!["properties"]!.AsObject();
		children.Count.ShouldBe(1);
		children["mute"]!["properties"]!["amount"]!["scaling_factor"]!.GetValue<int>().ShouldBe(100);
		additions["title"]!["fields"]!["raw"]!["type"]!.GetValue<string>().ShouldBe("keyword");
	}

	[Fact]
	public void RefuseMutableOptionsOnRootAndMultiFieldAdditions()
	{
		var root = JsonNode.Parse("""{"tag":{"type":"keyword","ignore_above":100}}""")!.AsObject();
		ProjectionMappingCompatibility.PlanAdditions(root, new JsonObject(), out var missing)
			.ShouldContain("tag.ignore_above");
		missing.Count.ShouldBe(0);
		var expected = JsonNode.Parse("""
			{"title":{"type":"text","fields":{"raw":{"type":"keyword","ignore_above":100}}}}
			""")!.AsObject();
		var existing = JsonNode.Parse("""{"title":{"type":"text"}}""")!.AsObject();
		ProjectionMappingCompatibility.PlanAdditions(expected, existing, out var fields)
			.ShouldContain("title.fields.raw.ignore_above");
		fields.Count.ShouldBe(0);
	}

	[Fact]
	public void RefuseMutableOptionsEvenInsideAnEntirelyMissingObject()
	{
		var expected = JsonNode.Parse("""
			{"id":{"type":"keyword"},"group":{"properties":{"tag":{"type":"keyword","ignore_above":100}}}}
			""")!.AsObject();
		ProjectionMappingCompatibility.PlanAdditions(expected, new JsonObject(), out var additions)
			.ShouldContain("group.properties.tag.ignore_above");
		additions.Count.ShouldBe(0);
		ProjectionMappingCompatibility.PlanAdditions(expected, expected.DeepClone().AsObject(), out var existing)
			.ShouldBeNull();
		existing.Count.ShouldBe(0);
	}

	[Fact]
	public void DiscardAdditionsIfALaterFieldHasAnIncompatibleType()
	{
		var expected = JsonNode.Parse("""{"clientType":{"type":"keyword"},"amount":{"type":"long"}}""")!.AsObject();
		var stored = JsonNode.Parse("""{"amount":{"type":"float"}}""")!.AsObject();
		ProjectionMappingCompatibility.PlanAdditions(expected, stored, out var additions).ShouldContain("amount.type");
		additions.Count.ShouldBe(0);
	}

	[Fact]
	public void AcceptRequiredFieldsWithAdditionalUnrelatedFields()
	{
		var actual = JsonNode.Parse(Declared)!.AsObject();
		actual["extra"] = JsonNode.Parse("""{"type":"text"}""");
		ProjectionMappingCompatibility.FindMismatch(JsonNode.Parse(Declared)!.AsObject(), actual).ShouldBeNull();
	}

	[Theory]
	[InlineData("""{"type":"text","fields":{"keyword":{"type":"keyword","ignore_above":256}}}""")]
	[InlineData("""{"type":"keyword","normalizer":"lowercase"}""")]
	[InlineData("""{"type":"keyword","index":false}""")]
	[InlineData("""{"type":"keyword","doc_values":false}""")]
	[InlineData("""{"type":"keyword","ignore_above":256}""")]
	public void RefuseIncompatibleExactMatchSemantics(string storedStatus)
	{
		var actual = JsonNode.Parse(Declared)!.AsObject();
		actual["status"] = JsonNode.Parse(storedStatus);
		ProjectionMappingCompatibility.FindMismatch(JsonNode.Parse(Declared)!.AsObject(), actual)
			.ShouldNotBeNull();
	}

	[Fact]
	public void RefuseMissingReservedPosition()
	{
		var actual = JsonNode.Parse(Declared)!.AsObject();
		actual.Remove("excaliburProjectionPosition");
		ProjectionMappingCompatibility.FindMismatch(JsonNode.Parse(Declared)!.AsObject(), actual)
			.ShouldContain("excaliburProjectionPosition");
	}

	[Fact]
	public void RefuseIncorrectReservedPositionType()
	{
		var actual = JsonNode.Parse(Declared)!.AsObject();
		actual["excaliburProjectionPosition"] = JsonNode.Parse("""{"type":"keyword"}""");
		ProjectionMappingCompatibility.FindMismatch(JsonNode.Parse(Declared)!.AsObject(), actual)
			.ShouldContain("excaliburProjectionPosition.type");
	}

	[Fact]
	public void CheckNestedRequiredFields()
	{
		var actual = JsonNode.Parse(Declared)!.AsObject();
		actual["address"]!["properties"]!["code"] = JsonNode.Parse("""{"type":"text"}""");
		ProjectionMappingCompatibility.FindMismatch(JsonNode.Parse(Declared)!.AsObject(), actual)
			.ShouldContain("address.properties.code.type");
	}

	[Fact]
	public void AcceptExplicitDeclaredNormalizerAndKeywordSubfield()
	{
		const string fields = """
			{"status":{"type":"text","fields":{"keyword":{"type":"keyword","normalizer":"lowercase"}}}}
			""";
		ProjectionMappingCompatibility.FindMismatch(JsonNode.Parse(fields)!.AsObject(), JsonNode.Parse(fields)!.AsObject())
			.ShouldBeNull();
	}

	[Fact]
	public void KeepSearchVisibilityOptIn()
	{
		new ElasticSearchProjectionIndexOptions().WaitForSearchVisibilityOnWrite.ShouldBeFalse();
	}

	[Fact]
	public void RejectWaitingForADisabledRefreshEvenWithASuppliedClient()
	{
		var options = new ElasticSearchProjectionStoreOptions
		{
			ClientSuppliedByRegistration = true,
			Index = { WaitForSearchVisibilityOnWrite = true, RefreshInterval = "-1" },
		};
		Should.Throw<InvalidOperationException>(options.Validate);
	}
	[Theory]
	[InlineData("date", "strict_date_optional_time||epoch_millis")]
	[InlineData("date_nanos", "strict_date_optional_time_nanos||epoch_millis")]
	public void AcceptFreshMappingWithOmittedDefaultFormatButRejectCustomServerFormat(string type, string format)
	{
		var expected = new JsonObject { ["created"] = new JsonObject { ["type"] = type, ["format"] = format } };
		var actual = new JsonObject { ["created"] = new JsonObject { ["type"] = type } };
		ProjectionMappingCompatibility.FindMismatch(expected, actual).ShouldBeNull();
		actual["created"]!["format"] = "yyyy-MM-dd";
		ProjectionMappingCompatibility.FindMismatch(expected, actual).ShouldContain("created.format");
	}

	[Theory]
	[InlineData("date", "yyyy-MM-dd")]
	[InlineData("date_nanos", "strict_date_optional_time||epoch_millis")]
	public void RejectOmittedFormatForANonDefaultDeclaration(string type, string format)
	{
		var expected = new JsonObject { ["created"] = new JsonObject { ["type"] = type, ["format"] = format } };
		var actual = new JsonObject { ["created"] = new JsonObject { ["type"] = type } };
		ProjectionMappingCompatibility.FindMismatch(expected, actual).ShouldContain("created.format");
	}

	[Theory]
	[InlineData("index")]
	[InlineData("doc_values")]
	public void AcceptOmittedTrueDefaultButRejectFalseOrNonDefaultDeclaration(string parameter)
	{
		var expected = new JsonObject { ["status"] = new JsonObject { ["type"] = "keyword", [parameter] = true } };
		var actual = new JsonObject { ["status"] = new JsonObject { ["type"] = "keyword" } };
		ProjectionMappingCompatibility.FindMismatch(expected, actual).ShouldBeNull();
		actual["status"]![parameter] = false;
		ProjectionMappingCompatibility.FindMismatch(expected, actual).ShouldContain(parameter);
		expected["status"]![parameter] = false;
		actual["status"]!.AsObject().Remove(parameter);
		ProjectionMappingCompatibility.FindMismatch(expected, actual).ShouldContain(parameter);
	}
}
