using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Transport.Abstractions.Tests.Messaging;

[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class SendResultShould
{
    [Fact]
    public void Success_Should_Create_Successful_Result()
    {
        var result = SendResult.Success("msg-123");

        result.IsSuccess.ShouldBeTrue();
        result.MessageId.ShouldBe("msg-123");
        result.AcceptedAt.ShouldNotBeNull();
        result.Error!.ShouldBeNull();
    }

    [Fact]
    public void Success_Should_Set_AcceptedAt_To_Now()
    {
        var before = DateTimeOffset.UtcNow;
        var result = SendResult.Success("msg-1");
        var after = DateTimeOffset.UtcNow;

        result.AcceptedAt!.Value.ShouldBeGreaterThanOrEqualTo(before);
        result.AcceptedAt!.Value.ShouldBeLessThanOrEqualTo(after);
    }

    [Fact]
    public void Failure_Should_Create_Failed_Result()
    {
        var error = new SendError { Code = "TIMEOUT", Message = "Request timed out" };

        var result = SendResult.Failure(error);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.ShouldBe(error);
        result.MessageId.ShouldBeNull();
    }

    [Fact]
    public void Success_Should_Carry_What_The_Broker_Reported()
    {
        var acceptedAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

        var result = SendResult.Success("abc", 42L, "p-0", acceptedAt);

        result.IsSuccess.ShouldBeTrue();
        result.MessageId.ShouldBe("abc");
        result.SequenceNumber.ShouldBe(42L);
        result.Partition.ShouldBe("p-0");
        result.AcceptedAt.ShouldBe(acceptedAt);
        result.Error.ShouldBeNull();
    }

    [Fact]
    public void Success_Should_Record_An_Unstated_Acceptance_Time_As_Unstated()
    {
        // A transport that cannot say when the broker accepted the message must not have the current
        // time invented for it.
        var result = SendResult.Success("abc", sequenceNumber: null, partition: null, acceptedAt: null);

        result.IsSuccess.ShouldBeTrue();
        result.AcceptedAt.ShouldBeNull();
        result.SequenceNumber.ShouldBeNull();
        result.Partition.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Success_Should_Refuse_A_Missing_Message_Id(string? messageId)
    {
        Should.Throw<ArgumentException>(() => SendResult.Success(messageId!));
        Should.Throw<ArgumentException>(() => SendResult.Success(messageId!, 1L, "p-0", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Failure_Should_Refuse_A_Missing_Error()
    {
        Should.Throw<ArgumentNullException>(() => SendResult.Failure(null!));
        Should.Throw<ArgumentNullException>(() => SendResult.Failure("msg-1", null!));
    }

    [Fact]
    public void Failure_Should_Name_The_Input_Message_And_Report_Nothing_A_Success_Reports()
    {
        var error = new SendError { Code = "TIMEOUT", Message = "Request timed out" };

        var result = SendResult.Failure("msg-7", error);

        result.IsSuccess.ShouldBeFalse();
        result.MessageId.ShouldBe("msg-7");
        result.Error.ShouldBeSameAs(error);
        result.SequenceNumber.ShouldBeNull();
        result.Partition.ShouldBeNull();
        result.AcceptedAt.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Failure_Should_Stay_A_Failure_When_The_Input_Has_No_Identifier(string? messageId)
    {
        // This factory runs on failure paths: it reports the failure it was given rather than raising
        // a second one about the identifier.
        var error = new SendError { Code = "TIMEOUT", Message = "Request timed out" };

        var result = SendResult.Failure(messageId, error);

        result.IsSuccess.ShouldBeFalse();
        result.MessageId.ShouldBeNull();
        result.Error.ShouldBeSameAs(error);
    }
}
