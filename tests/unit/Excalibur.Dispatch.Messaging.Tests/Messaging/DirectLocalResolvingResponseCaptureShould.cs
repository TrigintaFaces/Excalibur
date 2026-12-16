// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Delivery.Handlers;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Transport;

namespace Excalibur.Dispatch.Tests.Messaging;

/// <summary>
/// Binds the one decision on the direct-local RESOLVING path that chooses whether an action's response is
/// captured at all.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHAT THIS ARM DOES NOT PROVE, stated first because a green arm invites the opposite reading.</b>
/// <c>Dispatcher.TryDispatchFastPath</c> ends in a ternary on <c>dispatchInfo.ExpectsResponse</c>
/// selecting between the with-response and the no-response direct-local dispatch. Inverting it survives
/// all 11,711 arms of this project and <c>Excalibur.Dispatch.Tests</c> combined, AND it survives this
/// arm, which provably reaches it. That is not a coverage gap — it is an EQUIVALENT MUTATION: both
/// branches return the same shared success task, and the untyped <c>IMessageResult</c> has no response
/// member at all (<c>ReturnValue</c> exists only on <c>IMessageResult&lt;T&gt;</c>), so the response is
/// discarded either way and both branches converge on the same bus call for a context-requiring handler.
/// No test can distinguish them. The ternary therefore implies a decision it does not make on this path.
/// </para>
/// <para>
/// <b>This arm is UNVERIFIED for non-vacuity.</b> Three mutations were planted and none reddened it: the
/// ternary inversion above; dropping <c>!requiresLiveContext()</c> from
/// <c>DirectLocalNoResponseEligible</c> (already false here, because a response-expecting action never
/// gets a no-response invoker); and skipping the <c>SetContext</c> call in
/// <c>ServiceProviderHandlerActivator</c> (the context arrives through the compiled setter in
/// <c>HandlerActivator</c> instead). What the arm contributes is the STATE CONSTRUCTION — it is the only
/// arm that drives an action onto the direct-local RESOLVING path with a context-requiring handler — and
/// a reader should treat its green as "this path works", never as "this path is locked".
/// </para>
/// <para>
/// REACHING IT IS THE WHOLE DIFFICULTY, and it is why no existing arm covers it. Both prevalidated
/// invokers are gated on <c>&amp;&amp; !requiresLiveContext()</c>, so the ternary is reached only when the
/// handler DECLARES that it reads the ambient context — here by implementing
/// <see cref="IMessageContextAware"/>, which <c>HandlerActivator.RequiresContextInjection</c> reports as
/// requiring injection. That turns both eligibility flags false and drops dispatch onto the resolving
/// path. The message must also travel through the UNTYPED entry point, because the typed overload uses a
/// different body that has its own guard and its own arms.
/// </para>
/// </remarks>
[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait("Component", "Dispatch.Core")]
public sealed class DirectLocalResolvingResponseCaptureShould
{
	[Fact]
	public async Task CaptureTheResponseOfAContextAwareActionDispatchedUntyped()
	{
		using var provider = BuildProvider();
		var dispatcher = provider.GetRequiredService<IDispatcher>();

		// CONTROL, inside the arm: the handler must actually be the context-requiring kind, or this arm
		// silently measures the prevalidated fast path instead of the resolving one and the ternary is
		// never evaluated. A fixture that stopped requiring context would make the assertion below pass
		// for the wrong reason, with nothing to say so.
		typeof(IMessageContextAware).IsAssignableFrom(typeof(ContextAwareQueryHandler)).ShouldBeTrue(
			"the fixture handler must declare that it reads the ambient context, or both prevalidated "
			+ "direct-local invokers stay eligible and the ExpectsResponse ternary is never reached.");

		// Act — the UNTYPED overload on an action that DOES expect a response.
		var result = await dispatcher
			.DispatchAsync(new ContextAwareQuery(), CancellationToken.None)
			.ConfigureAwait(false);

		// Assert
		result.Succeeded.ShouldBeTrue($"Error: {result.ErrorMessage}; Problem: {result.ProblemDetails?.Detail}");
		// The untyped IMessageResult has NO response member -- ReturnValue exists only on
		// IMessageResult<T> -- so what is assertable here is that the context-requiring handler was
		// reached and invoked through the resolving path at all.
		ContextAwareQueryHandler.Invocations.ShouldBe(
			1,
			"a context-requiring handler must be reached exactly once through the direct-local resolving "
			+ "path; both prevalidated invokers are ineligible for it.");

		ContextAwareQueryHandler.LastContextWasNotNull.ShouldBeTrue(
			"the handler declared itself context-aware, so the resolving path must have injected a "
			+ "context before invoking it.");
	}

	private static ServiceProvider BuildProvider()
	{
		ContextAwareQueryHandler.Reset();
		PrecompiledDirectDispatchRegistry.RegisterActionHandler<ContextAwareQuery, ContextAwareQueryHandler, string>();

		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(configure: null);
		_ = services.AddTransient<IActionHandler<ContextAwareQuery, string>, ContextAwareQueryHandler>();
		_ = services.AddDispatchPipeline();
		_ = services.AddDispatchHandlers();

		var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
		_ = provider.GetRequiredKeyedService<IMessageBus>("Local");
		return provider;
	}

	private sealed class ContextAwareQuery : IDispatchAction<string>
	{
		public object Body => this;

		public Guid Id { get; } = Guid.NewGuid();

		public string MessageId => Id.ToString();

		public string MessageType => GetType().FullName ?? GetType().Name;

		public MessageKinds Kind => MessageKinds.Action;

		public IReadOnlyDictionary<string, object> Headers { get; } = new Dictionary<string, object>();
	}

	/// <summary>
	/// Declares itself context-aware, which is what forces dispatch off both prevalidated invokers and
	/// onto the resolving path where the response-capture decision lives.
	/// </summary>
	private sealed class ContextAwareQueryHandler : IActionHandler<ContextAwareQuery, string>, IMessageContextAware
	{
		internal const string Response = "context-aware-response";

		private static int s_sawContext;
		private static int s_invocations;

		internal static bool LastContextWasNotNull => Volatile.Read(ref s_sawContext) != 0;

		internal static int Invocations => Volatile.Read(ref s_invocations);

		internal static void Reset()
		{
			_ = Interlocked.Exchange(ref s_sawContext, 0);
			_ = Interlocked.Exchange(ref s_invocations, 0);
		}

		public void SetContext(IMessageContext context)
		{
			if (context is not null)
			{
				_ = Interlocked.Exchange(ref s_sawContext, 1);
			}
		}

		public ValueTask<string> HandleAsync(ContextAwareQuery action, IMessageContext context, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref s_invocations);
			return ValueTask.FromResult(Response);
		}
	}
}
