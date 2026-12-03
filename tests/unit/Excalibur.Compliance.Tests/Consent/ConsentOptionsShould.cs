using Excalibur.Compliance;

namespace Excalibur.Compliance.Tests.Consent;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ConsentOptionsShould
{
    [Fact]
    public void Have_365_day_default_expiration()
    {
        var options = new ConsentOptions();

        options.DefaultExpirationDays.ShouldBe(365);
    }
}
