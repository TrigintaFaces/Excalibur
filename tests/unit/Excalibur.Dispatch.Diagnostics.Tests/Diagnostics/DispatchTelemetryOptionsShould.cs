// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Diagnostics;

namespace Excalibur.Dispatch.Tests.Diagnostics;

[Trait("Category", "Unit")]
[Trait("Component", "Platform")]
public sealed class DispatchTelemetryOptionsShould
{
	[Fact]
	public void ValidateSuccessfullyWithDefaults()
	{
		var options = new DispatchTelemetryOptions();

		Should.NotThrow(() => options.Validate());
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("  ")]
	public void ThrowOnInvalidServiceVersion(string? serviceVersion)
	{
		var options = new DispatchTelemetryOptions { ServiceVersion = serviceVersion! };

		Should.Throw<ArgumentException>(() => options.Validate());
	}

	[Fact]
	public void CopyGlobalTagsAsIndependentCopy()
	{
		var source = new DispatchTelemetryOptions
		{
			GlobalTags = new Dictionary<string, string> { ["key"] = "value" }
		};
		var target = new DispatchTelemetryOptions();

		source.CopyTo(target);
		source.GlobalTags["key"] = "changed";

		target.GlobalTags["key"].ShouldBe("value");
	}

	[Fact]
	public void ThrowOnCopyToNull()
	{
		var options = new DispatchTelemetryOptions();

		Should.Throw<ArgumentNullException>(() => options.CopyTo(null!));
	}
}
