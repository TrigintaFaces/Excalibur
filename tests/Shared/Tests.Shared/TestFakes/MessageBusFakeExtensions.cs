// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;

using FakeItEasy.Configuration;

namespace Tests.Shared.TestFakes;

/// <summary>
/// Fakes for <c>IMessageBus</c>: a bus that succeeds by default, and configuring a faked <c>PublishAsync</c> from a delivery <see cref="Task" />: the publish succeeds,
/// carrying no response, when the task completes, and faults or cancels with it otherwise.
/// </summary>
public static class MessageBusFakeExtensions
{
	/// <summary>
	/// Creates a fake bus whose publishes succeed until configured otherwise, as an unconfigured fake whose
	/// <c>PublishAsync</c> returned a completed <see cref="Task" /> did. An unconfigured <c>ValueTask&lt;IMessageResult&gt;</c>
	/// returns a faked result whose <see cref="IMessageResult.Succeeded" /> is <see langword="false" />.
	/// </summary>
	public static Excalibur.Dispatch.Transport.IMessageBus SucceedingBus()
	{
		var bus = A.Fake<Excalibur.Dispatch.Transport.IMessageBus>();
		_ = A.CallTo(() => bus.PublishAsync(A<IDispatchAction>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));
		_ = A.CallTo(() => bus.PublishAsync(A<IDispatchEvent>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));
		_ = A.CallTo(() => bus.PublishAsync(A<IDispatchDocument>._, A<IMessageContext>._, A<CancellationToken>._))
			.Returns(new ValueTask<IMessageResult>(MessageResult.Success()));
		return bus;
	}

	/// <summary> Completes the publish with <paramref name="delivery" />. </summary>
	public static IAfterCallConfiguredWithOutAndRefParametersConfiguration<IReturnValueConfiguration<ValueTask<IMessageResult>>> ReturnsPublish(
		this IReturnValueConfiguration<ValueTask<IMessageResult>> configuration,
		Task delivery) =>
		configuration.ReturnsLazily(() => CompleteAsync(delivery));

	/// <summary> Completes each publish with the task <paramref name="delivery" /> returns for it. </summary>
	public static IAfterCallConfiguredWithOutAndRefParametersConfiguration<IReturnValueConfiguration<ValueTask<IMessageResult>>> ReturnsLazilyPublish(
		this IReturnValueConfiguration<ValueTask<IMessageResult>> configuration,
		Func<Task> delivery) =>
		configuration.ReturnsLazily(() => CompleteAsync(delivery()));

	private static async ValueTask<IMessageResult> CompleteAsync(Task delivery)
	{
		await delivery.ConfigureAwait(false);
		return MessageResult.Success();
	}
}
