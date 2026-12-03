// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Transport.Tests.Abstractions.Messaging;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Transport)]
public sealed class SendResultShould
{
    [Fact]
    public void Create_Success_Result()
    {
        var before = DateTimeOffset.UtcNow;
        var result = SendResult.Success("msg-42");
        var after = DateTimeOffset.UtcNow;

        result.IsSuccess.ShouldBeTrue();
        result.MessageId.ShouldBe("msg-42");
        result.AcceptedAt.ShouldNotBeNull();
        result.AcceptedAt!.Value.ShouldBeGreaterThanOrEqualTo(before);
        result.AcceptedAt!.Value.ShouldBeLessThanOrEqualTo(after);
        result.Error!.ShouldBeNull();
    }

    [Fact]
    public void Create_Failure_Result()
    {
        var error = new SendError
        {
            Code = "TimeoutException",
            Message = "Connection timed out",
            IsRetryable = true,
        };
        var result = SendResult.Failure(error);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.ShouldBeSameAs(error);
        result.MessageId.ShouldBeNull();
    }

    [Fact]
    public void Carry_The_SequenceNumber_A_Broker_Reported()
    {
        var result = SendResult.Success("msg-42", 42L, partition: null, acceptedAt: null);
        result.IsSuccess.ShouldBeTrue();
        result.SequenceNumber.ShouldBe(42L);
    }

    [Fact]
    public void Carry_The_Partition_A_Broker_Reported()
    {
        var result = SendResult.Success("msg-42", sequenceNumber: null, "partition-0", acceptedAt: null);
        result.IsSuccess.ShouldBeTrue();
        result.Partition.ShouldBe("partition-0");
    }

    [Fact]
    public void Leave_Everything_A_Failure_Cannot_State_As_Null()
    {
        // There is no empty result any more: the state with nothing set is a failure, and it has an error.
        var result = SendResult.Failure(new SendError { Code = "Rejected", Message = "Rejected by the broker" });
        result.IsSuccess.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.MessageId.ShouldBeNull();
        result.SequenceNumber.ShouldBeNull();
        result.Partition.ShouldBeNull();
        result.AcceptedAt.ShouldBeNull();
    }
}
