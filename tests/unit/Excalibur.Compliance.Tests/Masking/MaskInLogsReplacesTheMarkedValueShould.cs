// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text.Json.Serialization;

using Excalibur.Compliance;
using Excalibur.Compliance.Masking;

namespace Excalibur.Compliance.Tests.Masking;

/// <summary>
/// A property marked <c>[PersonalData(MaskInLogs = true)]</c> is masked as a whole, whatever its value looks
/// like, under the JSON name it is actually written with, and wherever it sits in the object graph.
/// </summary>
/// <remarks>
/// Before the fix the marked value was only pattern-scanned, so a name or an address, which matches no email,
/// phone, SSN, card, IP or date pattern, was written in clear; the property was looked up by a hand-made
/// camelCase name, missing any <c>[JsonPropertyName]</c>; and only top-level properties were visited.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class MaskInLogsReplacesTheMarkedValueShould
{
	private readonly RegexDataMasker _sut = new();

	[Fact]
	public void MaskAMarkedValueThatMatchesNoPattern()
	{
		var masked = _sut.MaskObject(new Customer { FullName = "Jane Doe" });

		masked.FullName.ShouldNotContain("Jane");
		masked.FullName.ShouldNotContain("Doe");
	}

	[Fact]
	public void MaskAMarkedValueWrittenUnderAnExplicitJsonName()
	{
		var masked = _sut.MaskObject(new Customer { AccountNumber = "ACC-4471-ZX" });

		masked.AccountNumber.ShouldNotContain("4471");
	}

	[Fact]
	public void MaskAMarkedValueInsideANestedObject()
	{
		var masked = _sut.MaskObject(new Customer { Address = new Address { Street = "12 Elm Row" } });

		masked.Address.ShouldNotBeNull();
		masked.Address.Street.ShouldNotContain("Elm");
	}

	[Fact]
	public void LeaveAnUnmarkedValueAsItIs()
	{
		var masked = _sut.MaskObject(new Customer { FullName = "Jane Doe", Note = "prefers mornings" });

		masked.Note.ShouldBe("prefers mornings");
	}

	/// <summary>
	/// The metadata-driven overload, the one a trimmed or Native AOT application uses, gives the same result
	/// as the reflection one.
	/// </summary>
	[Fact]
	public void MaskTheSameValuesThroughSourceGeneratedMetadata()
	{
		var masked = _sut.MaskObject(
			new Customer { FullName = "Jane Doe", AccountNumber = "ACC-4471-ZX", Address = new Address { Street = "12 Elm Row" }, Note = "prefers mornings" },
			MaskingTestJson.Default.Customer);

		masked.FullName.ShouldNotContain("Jane");
		masked.AccountNumber.ShouldNotContain("4471");
		masked.Address.ShouldNotBeNull();
		masked.Address.Street.ShouldNotContain("Elm");
		masked.Note.ShouldBe("prefers mornings");
	}

	internal sealed class Customer
	{
		[PersonalData(MaskInLogs = true)]
		public string? FullName { get; set; }

		[PersonalData(MaskInLogs = true)]
		[JsonPropertyName("acct")]
		public string? AccountNumber { get; set; }

		public Address? Address { get; set; }

		public string? Note { get; set; }
	}

	internal sealed class Address
	{
		[PersonalData(MaskInLogs = true)]
		public string? Street { get; set; }
	}
}

[JsonSerializable(typeof(MaskInLogsReplacesTheMarkedValueShould.Customer))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class MaskingTestJson : JsonSerializerContext;
