using Excalibur.Dispatch.Diagnostics;

namespace Excalibur.Dispatch.Tests.Diagnostics;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class DispatchTelemetryOptionsShould
{
	[Fact]
	public void Validate_PassesWithDefaults()
	{
		var options = new DispatchTelemetryOptions();

		// Should not throw
		options.Validate();
	}

	[Fact]
	public void Validate_ThrowsOnNullServiceVersion()
	{
		var options = new DispatchTelemetryOptions { ServiceVersion = null! };

		Should.Throw<ArgumentException>(() => options.Validate());
	}

	[Fact]
	public void CopyTo_ThrowsOnNull()
	{
		var options = new DispatchTelemetryOptions();

		Should.Throw<ArgumentNullException>(() => options.CopyTo(null!));
	}

	[Fact]
	public void CopyTo_CreatesIndependentTagsCopy()
	{
		var source = new DispatchTelemetryOptions();
		source.GlobalTags["key"] = "value";

		var target = new DispatchTelemetryOptions();
		source.CopyTo(target);

		// Modifying source tags should not affect target
		source.GlobalTags["key"] = "modified";
		target.GlobalTags["key"].ShouldBe("value");
	}
}
