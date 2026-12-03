// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Options.Scheduling;

namespace Excalibur.Dispatch.Tests.Configuration;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class TimeAwareSchedulerOptionsShould
{
	[Fact]
	public void DefaultValues_AreCorrect()
	{
		// Act
		var options = new TimeAwareSchedulerOptions();

		// Assert
		options.MessageTypeSchedulingTimeouts.ShouldNotBeNull();
		options.MessageTypeSchedulingTimeouts.ShouldBeEmpty();
		options.Timeouts.ShouldNotBeNull();
		options.Adaptive.ShouldNotBeNull();
	}

	[Fact]
	public void SectionName_IsCorrect()
	{
		// Assert
		TimeAwareSchedulerOptions.SectionName.ShouldBe("Dispatch:TimeAwareScheduler");
	}

	[Fact]
	public void TimeoutSubOptions_AreAccessibleAndConfigurable()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();

		// Act
		options.Timeouts.ScheduleRetrievalTimeout = TimeSpan.FromSeconds(60);
		options.Timeouts.DeserializationTimeout = TimeSpan.FromSeconds(20);
		options.Timeouts.DispatchTimeout = TimeSpan.FromMinutes(5);
		options.Timeouts.ScheduleUpdateTimeout = TimeSpan.FromSeconds(30);
		options.Timeouts.MaxSchedulingTimeout = TimeSpan.FromMinutes(10);

		// Assert
		options.Timeouts.ScheduleRetrievalTimeout.ShouldBe(TimeSpan.FromSeconds(60));
		options.Timeouts.DeserializationTimeout.ShouldBe(TimeSpan.FromSeconds(20));
		options.Timeouts.DispatchTimeout.ShouldBe(TimeSpan.FromMinutes(5));
		options.Timeouts.ScheduleUpdateTimeout.ShouldBe(TimeSpan.FromSeconds(30));
		options.Timeouts.MaxSchedulingTimeout.ShouldBe(TimeSpan.FromMinutes(10));
	}

	[Fact]
	public void AdaptiveSubOptions_AreAccessibleAndConfigurable()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();

		// Act
		options.Adaptive.AdaptiveTimeoutPercentile = 90;
		options.Adaptive.MinimumSampleSize = 100;
		options.Adaptive.EnableTimeoutEscalation = false;
		options.Adaptive.TimeoutEscalationMultiplier = 2.0;
		options.Adaptive.MaxTimeoutEscalations = 5;

		// Assert
		options.Adaptive.AdaptiveTimeoutPercentile.ShouldBe(90);
		options.Adaptive.MinimumSampleSize.ShouldBe(100);
		options.Adaptive.EnableTimeoutEscalation.ShouldBeFalse();
		options.Adaptive.TimeoutEscalationMultiplier.ShouldBe(2.0);
		options.Adaptive.MaxTimeoutEscalations.ShouldBe(5);
	}

	[Fact]
	public void Validate_ReturnsEmpty_WhenValid()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldBeEmpty();
	}

	[Fact]
	public void Validate_DetectsDeserializationTimeoutExceedsDispatch()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		options.Timeouts.DeserializationTimeout = TimeSpan.FromMinutes(3);
		options.Timeouts.DispatchTimeout = TimeSpan.FromMinutes(2);

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldNotBeEmpty();
		results.ShouldContain(r => r.MemberNames.Any(m => m.Contains("DeserializationTimeout")));
	}

	[Fact]
	public void Validate_DetectsScheduleRetrievalExceedsMax()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		options.Timeouts.ScheduleRetrievalTimeout = TimeSpan.FromMinutes(6);
		options.Timeouts.MaxSchedulingTimeout = TimeSpan.FromMinutes(5);

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldNotBeEmpty();
		results.ShouldContain(r => r.MemberNames.Any(m => m.Contains("ScheduleRetrievalTimeout")));
	}

	[Fact]
	public void Validate_DetectsScheduleUpdateExceedsMax()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		options.Timeouts.ScheduleUpdateTimeout = TimeSpan.FromMinutes(6);
		options.Timeouts.MaxSchedulingTimeout = TimeSpan.FromMinutes(5);

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldNotBeEmpty();
		results.ShouldContain(r => r.MemberNames.Any(m => m.Contains("ScheduleUpdateTimeout")));
	}

	[Fact]
	public void Validate_DetectsDispatchTimeoutExceedsMax()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		options.Timeouts.DispatchTimeout = TimeSpan.FromMinutes(6);
		options.Timeouts.MaxSchedulingTimeout = TimeSpan.FromMinutes(5);

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldNotBeEmpty();
		results.ShouldContain(r => r.MemberNames.Any(m => m.Contains("DispatchTimeout")));
	}

	[Fact]
	public void Validate_DetectsMessageTypeTimeoutExceedsMax()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		options.Timeouts.MaxSchedulingTimeout = TimeSpan.FromMinutes(5);
		options.MessageTypeSchedulingTimeouts["MyMessage"] = TimeSpan.FromMinutes(10);

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldNotBeEmpty();
		results.ShouldContain(r => r.MemberNames.Contains("MessageTypeSchedulingTimeouts"));
	}

	[Fact]
	public void Validate_DetectsMessageTypeTimeoutNonPositive()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		options.MessageTypeSchedulingTimeouts["MyMessage"] = TimeSpan.Zero;

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldNotBeEmpty();
		results.ShouldContain(r => r.MemberNames.Contains("MessageTypeSchedulingTimeouts"));
	}

	[Fact]
	public void Validate_DetectsEscalationMultiplierTooLow()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		options.Adaptive.EnableTimeoutEscalation = true;
		options.Adaptive.TimeoutEscalationMultiplier = 0.5;

		// Act
		var results = options.Validate().ToList();

		// Assert
		results.ShouldNotBeEmpty();
		results.ShouldContain(r => r.MemberNames.Any(m => m.Contains("TimeoutEscalationMultiplier")));
	}

	[Fact]
	public void GetTimeoutFor_ReturnsMappedTimeouts()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();

		// Act & Assert
		options.GetTimeoutFor(TimeoutOperationType.Database).ShouldBe(options.Timeouts.ScheduleRetrievalTimeout);
		options.GetTimeoutFor(TimeoutOperationType.Serialization).ShouldBe(options.Timeouts.DeserializationTimeout);
		options.GetTimeoutFor(TimeoutOperationType.Handler).ShouldBe(options.Timeouts.DispatchTimeout);
		options.GetTimeoutFor(TimeoutOperationType.Scheduling).ShouldBe(options.Timeouts.ScheduleUpdateTimeout);
		options.GetTimeoutFor(TimeoutOperationType.Validation).ShouldBe(options.Timeouts.DeserializationTimeout);
		options.GetTimeoutFor(TimeoutOperationType.Transport).ShouldBe(options.Timeouts.DispatchTimeout);
		options.GetTimeoutFor(TimeoutOperationType.Default).ShouldBe(options.Timeouts.ScheduleRetrievalTimeout);
	}

	[Fact]
	public void GetTimeoutForMessageType_ThrowsOnNull()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();

		// Act & Assert
		Should.Throw<ArgumentNullException>(() =>
			options.GetTimeoutForMessageType(null!, TimeoutOperationType.Handler));
	}

	[Fact]
	public void GetTimeoutForMessageType_ReturnsOverrideWhenConfigured()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();
		var messageType = typeof(string);
		var messageTypeName = messageType.FullName!;
		options.MessageTypeSchedulingTimeouts[messageTypeName] = TimeSpan.FromMinutes(3);

		// Act
		var timeout = options.GetTimeoutForMessageType(messageType, TimeoutOperationType.Handler);

		// Assert
		timeout.ShouldBe(TimeSpan.FromMinutes(3));
	}

	[Fact]
	public void GetTimeoutForMessageType_FallsBackToOperationType()
	{
		// Arrange
		var options = new TimeAwareSchedulerOptions();

		// Act
		var timeout = options.GetTimeoutForMessageType(typeof(string), TimeoutOperationType.Handler);

		// Assert
		timeout.ShouldBe(options.Timeouts.DispatchTimeout);
	}

	// --- SchedulerTimeoutOptions ---

	[Fact]
	public void SchedulerTimeoutOptions_DefaultValues_AreCorrect()
	{
		// Act
		var options = new SchedulerTimeoutOptions();

		// Assert
		options.ScheduleRetrievalTimeout.ShouldBe(TimeSpan.FromSeconds(30));
		options.DeserializationTimeout.ShouldBe(TimeSpan.FromSeconds(10));
		options.DispatchTimeout.ShouldBe(TimeSpan.FromMinutes(2));
		options.ScheduleUpdateTimeout.ShouldBe(TimeSpan.FromSeconds(15));
		options.MaxSchedulingTimeout.ShouldBe(TimeSpan.FromMinutes(5));
	}

	// --- SchedulerAdaptiveOptions ---

	[Fact]
	public void SchedulerAdaptiveOptions_DefaultValues_AreCorrect()
	{
		// Act
		var options = new SchedulerAdaptiveOptions();

		// Assert
		options.AdaptiveTimeoutPercentile.ShouldBe(95);
		options.MinimumSampleSize.ShouldBe(50);
		options.EnableTimeoutEscalation.ShouldBeTrue();
		options.TimeoutEscalationMultiplier.ShouldBe(1.5);
		options.MaxTimeoutEscalations.ShouldBe(3);
	}
}
