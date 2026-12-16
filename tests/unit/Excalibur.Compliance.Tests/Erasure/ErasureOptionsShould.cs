using Excalibur.Compliance;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Excalibur.Compliance.Tests.Erasure;

[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class ErasureOptionsShould
{
    private static readonly ErasureOptionsValidator Validator = new();

    [Fact]
    public void Have_sensible_defaults()
    {
        var options = new ErasureOptions();

        options.DefaultGracePeriod.ShouldBe(TimeSpan.FromHours(72));
        options.MinimumGracePeriod.ShouldBe(TimeSpan.FromHours(1));
        options.MaximumGracePeriod.ShouldBe(TimeSpan.FromDays(30));
        options.EnableDataInventoryLookup.ShouldBeTrue();
    }

    [Fact]
    public void Validate_successfully_with_defaults()
    {
        var options = new ErasureOptions();

        Validator.Validate(null, options).ShouldBe(ValidateOptionsResult.Success);
    }

    [Fact]
    public void Fail_when_a_verification_method_bit_is_not_defined()
    {
        // Bit 4 is the live case: it was HsmAttestation, a public selectable member nothing ever
        // performed, so a consumer who selected it got no check and no error -- and the certificate they
        // hand an auditor was free to name it. Removing the member without this check would have turned a
        // silent no-op into a silently discarded setting, which is no better.
        var options = new ErasureOptions
        {
            VerificationMethods = VerificationMethod.AuditLog | (VerificationMethod)4,
        };

        var result = Validator.Validate(null, options);

        result.Failed.ShouldBeTrue("a verification method the framework cannot perform must be refused, not ignored");

        // The message must name the setting, or a consumer cannot find it in their configuration.
        result.FailureMessage.ShouldNotBeNull();
        result.FailureMessage!.ShouldContain("VerificationMethods");
    }

    [Fact]
    public void Accept_every_verification_method_the_framework_performs()
    {
        // The LIVENESS half. Without it, the check above is satisfied by a validator that refuses every
        // combination -- including the three methods that do run -- and nothing would detect that the
        // whole feature had been switched off.
        var options = new ErasureOptions
        {
            VerificationMethods = VerificationMethod.AuditLog
                | VerificationMethod.KeyManagementSystem
                | VerificationMethod.DecryptionFailure,
        };

        Validator.Validate(null, options).ShouldBe(ValidateOptionsResult.Success);
    }

    [Fact]
    public void Fail_when_minimum_grace_period_is_negative()
    {
        var options = new ErasureOptions
        {
            MinimumGracePeriod = TimeSpan.FromMinutes(-1)
        };

        Validator.Validate(null, options).Failed.ShouldBeTrue();
    }

    [Fact]
    public void Fail_when_default_grace_period_less_than_minimum()
    {
        var options = new ErasureOptions
        {
            DefaultGracePeriod = TimeSpan.FromMinutes(30),
            MinimumGracePeriod = TimeSpan.FromHours(1)
        };

        Validator.Validate(null, options).Failed.ShouldBeTrue();
    }

    [Fact]
    public void Fail_when_default_grace_period_exceeds_maximum()
    {
        var options = new ErasureOptions
        {
            DefaultGracePeriod = TimeSpan.FromDays(31),
            MaximumGracePeriod = TimeSpan.FromDays(30)
        };

        Validator.Validate(null, options).Failed.ShouldBeTrue();
    }

    [Fact]
    public void Fail_when_maximum_exceeds_30_days()
    {
        var options = new ErasureOptions
        {
            MaximumGracePeriod = TimeSpan.FromDays(31),
            DefaultGracePeriod = TimeSpan.FromDays(1)
        };

        Validator.Validate(null, options).Failed.ShouldBeTrue();
    }

    [Fact]
    public void Fail_when_batch_size_is_zero()
    {
        var options = new ErasureOptions();
        options.Execution.BatchSize = 0;

        Validator.Validate(null, options).Failed.ShouldBeTrue();
    }

    [Fact]
    public void Fail_when_max_retry_is_negative()
    {
        var options = new ErasureOptions();
        options.Execution.MaxRetryAttempts = -1;

        Validator.Validate(null, options).Failed.ShouldBeTrue();
    }
}
