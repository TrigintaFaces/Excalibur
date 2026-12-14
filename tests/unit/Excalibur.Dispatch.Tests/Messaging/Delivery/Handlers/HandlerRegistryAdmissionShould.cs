// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch.Delivery.Handlers;

namespace Excalibur.Dispatch.Tests.Messaging.Delivery.Handlers;

/// <summary>Admission observes completed registration without sharing or retracting event-presence answers.</summary>
[Trait("Category", "Unit")]
[Trait("Component", "Dispatch.Core")]
[Trait("Pattern", "Concurrency")]
public sealed class HandlerRegistryAdmissionShould
{
	private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	[InlineData(4)]
	public void ObserveALateApplicableRegistrationAfterRepeatedNegativeQueries(int match)
	{
		var (queriedType, registeredType) = EventMatch(match);
		registeredType.IsAssignableFrom(queriedType).ShouldBeTrue("these are ordinary CLR assignability relationships");
		var registry = new HandlerRegistry();
		registry.Register(typeof(UnrelatedEvent), typeof(FirstHandler), expectsResponse: false);
		registry.HasHandlerForAdmission(queriedType, isEvent: true).ShouldBeFalse();
		registry.HasHandlerForAdmission(queriedType, isEvent: true).ShouldBeFalse();
		registry.HasHandlerForAdmission(typeof(StillUnhandledEvent), isEvent: true).ShouldBeFalse();

		registry.Register(registeredType, typeof(FirstHandler), expectsResponse: false);

		registry.HasHandlerForAdmission(queriedType, isEvent: true).ShouldBeTrue();
		registry.HasHandlerForAdmission(queriedType, isEvent: true).ShouldBeTrue();
		registry.HasHandlerForAdmission(typeof(StillUnhandledEvent), isEvent: true).ShouldBeFalse();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RespectTheNonAssignableDirectionOfVariantEventInterfaces(bool covariant)
	{
		var registeredType = covariant ? typeof(ICovariantEvent<string>) : typeof(IContravariantEvent<object>);
		var queriedType = covariant ? typeof(ObjectCovariantEvent) : typeof(StringContravariantEvent);
		registeredType.IsAssignableFrom(queriedType).ShouldBeFalse();
		var registry = new HandlerRegistry();
		registry.HasHandlerForAdmission(queriedType, isEvent: true).ShouldBeFalse();

		registry.Register(registeredType, typeof(FirstHandler), expectsResponse: false);

		registry.HasHandlerForAdmission(queriedType, isEvent: true).ShouldBeFalse();
		registry.HasHandlerForAdmission(registeredType, isEvent: true).ShouldBeTrue();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void KeepActionsAndDocumentsExactWhenTheirBaseTypeIsRegistered(bool document)
	{
		var baseType = document ? typeof(BaseDocument) : typeof(BaseAction);
		var derivedType = document ? typeof(DerivedDocument) : typeof(DerivedAction);
		var registry = new HandlerRegistry();
		registry.HasHandlerForAdmission(derivedType, isEvent: false).ShouldBeFalse();
		registry.Register(baseType, typeof(FirstHandler), expectsResponse: false);
		registry.HasHandlerForAdmission(derivedType, isEvent: false).ShouldBeFalse();

		registry.Register(derivedType, typeof(SecondHandler), expectsResponse: false);

		registry.HasHandlerForAdmission(derivedType, isEvent: false).ShouldBeTrue();
	}

	[Fact]
	public void KeepNegativeAndPositiveObservationsLocalToTheirRegistry()
	{
		var first = new HandlerRegistry();
		var second = new HandlerRegistry();
		first.HasHandlerForAdmission(typeof(DerivedEvent), isEvent: true).ShouldBeFalse();
		second.HasHandlerForAdmission(typeof(DerivedEvent), isEvent: true).ShouldBeFalse();

		first.Register(typeof(BaseEvent), typeof(FirstHandler), expectsResponse: false);

		first.HasHandlerForAdmission(typeof(DerivedEvent), isEvent: true).ShouldBeTrue();
		second.HasHandlerForAdmission(typeof(DerivedEvent), isEvent: true).ShouldBeFalse();
		new HandlerRegistry().HasHandlerForAdmission(typeof(DerivedEvent), isEvent: true).ShouldBeFalse();
		second.Register(typeof(IParentEvent), typeof(SecondHandler), expectsResponse: false);
		second.HasHandlerForAdmission(typeof(DerivedEvent), isEvent: true).ShouldBeTrue();
		first.HasHandlerForAdmission(typeof(DerivedEvent), isEvent: true).ShouldBeTrue();
	}

	[Fact]
	public async Task ObserveCompletedRegistrationAfterAColdQueryAndWriterStartTogether()
	{
		// A finite race smoke control, not a forced interleaving proof. Either answer is legal for the
		// overlapping query. Once Register has returned, no cold miss may leave a stale negative behind.
		for (var attempt = 0; attempt < 32; attempt++)
		{
			var registry = new HandlerRegistry();
			var start = Signal();
			var readerReady = Signal();
			var writerReady = Signal();
			var reader = Task.Run(async () =>
			{
				_ = readerReady.TrySetResult();
				await start.Task.WaitAsync(Deadline);
				return registry.HasHandlerForAdmission(typeof(StringCovariantEvent), isEvent: true);
			});
			var writer = Task.Run(async () =>
			{
				_ = writerReady.TrySetResult();
				await start.Task.WaitAsync(Deadline);
				registry.Register(typeof(ICovariantEvent<object>), typeof(FirstHandler), expectsResponse: false);
			});
			try
			{
				await Task.WhenAll(readerReady.Task, writerReady.Task).WaitAsync(Deadline);
			}
			finally
			{
				_ = start.TrySetResult();
			}
			await Task.WhenAll(reader, writer).WaitAsync(Deadline);
			readerReady.Task.IsCompletedSuccessfully.ShouldBeTrue();
			writerReady.Task.IsCompletedSuccessfully.ShouldBeTrue();
			registry.HasHandlerForAdmission(typeof(StringCovariantEvent), isEvent: true).ShouldBeTrue();
			registry.HasHandlerForAdmission(typeof(StringCovariantEvent), isEvent: true).ShouldBeTrue();
		}
	}

	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public async Task NeverRetractAPositiveWhileRegistrationsOrReplacementsRunConcurrently(int kind)
	{
		var registeredType = kind switch
		{
			0 => typeof(IParentEvent),
			1 => typeof(DerivedAction),
			_ => typeof(DerivedDocument),
		};
		var queriedType = kind == 0 ? typeof(DerivedEvent) : registeredType;
		var isEvent = kind == 0;
		var registry = new HandlerRegistry();
		registry.Register(registeredType, typeof(FirstHandler), expectsResponse: false);
		registry.HasHandlerForAdmission(queriedType, isEvent).ShouldBeTrue();
		var start = Signal();
		var ready = new[] { Signal(), Signal(), Signal() };
		var observations = 0;
		var reader = Task.Run(async () =>
		{
			_ = ready[0].TrySetResult();
			await start.Task.WaitAsync(Deadline);
			for (var i = 0; i < 512; i++)
			{
				registry.HasHandlerForAdmission(queriedType, isEvent).ShouldBeTrue();
				_ = Interlocked.Increment(ref observations);
				await Task.Yield();
			}
		});
		var writers = Enumerable.Range(1, 2).Select(writer => Task.Run(async () =>
		{
			_ = ready[writer].TrySetResult();
			await start.Task.WaitAsync(Deadline);
			for (var i = 0; i < 64; i++)
			{
				registry.Register(registeredType, writer == 1 ? typeof(FirstHandler) : typeof(SecondHandler), expectsResponse: false);
				registry.HasHandlerForAdmission(queriedType, isEvent).ShouldBeTrue();
				await Task.Yield();
			}
		})).ToArray();
		try
		{
			await Task.WhenAll(ready.Select(static signal => signal.Task)).WaitAsync(Deadline);
		}
		finally
		{
			_ = start.TrySetResult();
		}
		await Task.WhenAll(writers.Append(reader)).WaitAsync(Deadline);

		observations.ShouldBe(512);
		registry.HasHandlerForAdmission(queriedType, isEvent).ShouldBeTrue();
		registry.TryGetHandlers(registeredType, out var entries).ShouldBeTrue();
		entries.Count.ShouldBe(isEvent ? 2 : 1);
	}

	private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

	private static (Type Queried, Type Registered) EventMatch(int match) => match switch
	{
		0 => (typeof(DerivedEvent), typeof(DerivedEvent)),
		1 => (typeof(DerivedEvent), typeof(BaseEvent)),
		2 => (typeof(DerivedEvent), typeof(IParentEvent)),
		3 => (typeof(StringCovariantEvent), typeof(ICovariantEvent<object>)),
		_ => (typeof(ObjectContravariantEvent), typeof(IContravariantEvent<string>)),
	};

	private interface IParentEvent : IDispatchEvent;
	private interface ICovariantEvent<out T> : IDispatchEvent;
	private interface IContravariantEvent<in T> : IDispatchEvent;
	private class BaseEvent : IParentEvent;
	private sealed class DerivedEvent : BaseEvent;
	private sealed class UnrelatedEvent : IDispatchEvent;
	private sealed class StillUnhandledEvent : IDispatchEvent;
	private sealed class StringCovariantEvent : ICovariantEvent<string>;
	private sealed class ObjectCovariantEvent : ICovariantEvent<object>;
	private sealed class StringContravariantEvent : IContravariantEvent<string>;
	private sealed class ObjectContravariantEvent : IContravariantEvent<object>;
	private class BaseAction : IDispatchAction;
	private sealed class DerivedAction : BaseAction;
	private class BaseDocument : IDispatchDocument;
	private sealed class DerivedDocument : BaseDocument;
	private sealed class FirstHandler;
	private sealed class SecondHandler;
}
