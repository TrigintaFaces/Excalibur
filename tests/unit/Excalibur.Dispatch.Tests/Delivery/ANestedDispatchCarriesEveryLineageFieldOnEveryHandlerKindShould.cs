// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using Excalibur.Application.Requests.Commands;
using Excalibur.Application.Requests.Queries;
using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;

namespace Excalibur.Dispatch.Tests.Delivery;

/// <summary>
/// A message dispatched from inside a handler carries every lineage field of the message being handled,
/// whatever KIND of handler dispatched it.
/// </summary>
/// <remarks>
/// <para>
/// The sibling suite <see cref="ANestedDispatchInheritsItsParentOnEveryHandlerShapeShould"/> covers the two
/// action shapes and the event handler for correlation, causation, tenant and user. This suite widens both
/// axes: every handler kind the framework has (document, progress, the three streaming kinds, the
/// command and query handlers, a handler behind a dispatch behaviour and the behaviour itself), and every
/// field <c>CreateChildContext</c> copies (session, workflow, external id, trace parent, routing source,
/// the <c>Items</c> baggage and the marked propagated values, in addition to the four above).
/// </para>
/// <para>
/// Every assertion is over what the CHILD HANDLER observed on the context it was handed, after a real
/// dispatch through a container built with <c>AddDispatch</c>. Each case has two liveness partners: the
/// child handler must have run, and a ROOT dispatched by the same handler, beside the child, on a fresh
/// context must have run and must carry NONE of the parent's values. Without the second, a dispatcher that
/// stamped the parent's identity on everything would pass.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class ANestedDispatchCarriesEveryLineageFieldOnEveryHandlerKindShould
{
	private const string ParentCorrelation = "parent-correlation";
	private const string ParentTenant = "tenant-a";
	private const string ParentUser = "user-1";
	private const string ParentSession = "session-1";
	private const string ParentWorkflow = "workflow-1";
	private const string ParentExternal = "external-1";
	private const string ParentTraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
	private const string ParentSource = "parent-source";
	private const string ItemKey = "lineage-item";
	private const string ItemValue = "item-value";
	private const string MarkedKey = "lineage-marked";
	private const string MarkedValue = "marked-value";

	private const string ChildRole = "child";
	private const string RootRole = "root";

	public enum Kind
	{
		ActionWithResponse,
		ActionWithoutResponse,
		Event,
		Document,
		Command,
		CommandWithResult,
		Query,

		/// <summary> An action handler reached through a dispatch behaviour; the HANDLER dispatches. </summary>
		ActionBehindABehavior,

		/// <summary> The behaviour dispatches, on the context it was handed; the handler does not. </summary>
		TheBehaviorItself,

		ProgressDocument,
		StreamConsumer,

		// A handler that returns a stream runs in pieces: one piece per item its caller asks for. Where in
		// that sequence it dispatches is therefore part of the kind. The ambient context is an async-local
		// written inside the dispatcher's own iterator, and the runtime restores the caller's execution
		// context each time an iterator hands back an item, so "before the first item" and "after it" are
		// different states for the accessor route. The passed-context route does not depend on either.
		StreamingDocumentBeforeItsFirstItem,
		StreamingDocumentAfterItsFirstItem,
		StreamTransformBeforeItsFirstItem,
		StreamTransformAfterItsFirstItem,
	}

	// The four streaming entry points resolve their handler from the dispatcher's own provider and never
	// enter the middleware pipeline, so lifetime and pipeline are not axes for them.
	private static bool IsStreamed(Kind kind) => kind >= Kind.ProgressDocument;

	public static TheoryData<Kind, ServiceLifetime, bool> EveryKindLifetimeAndPipeline()
	{
		var data = new TheoryData<Kind, ServiceLifetime, bool>();
		foreach (var kind in Enum.GetValues<Kind>())
		{
			if (IsStreamed(kind))
			{
				data.Add(kind, ServiceLifetime.Transient, false);
				continue;
			}

			foreach (var lifetime in Enum.GetValues<ServiceLifetime>())
			{
				data.Add(kind, lifetime, false);
				data.Add(kind, lifetime, true);
			}
		}

		return data;
	}

	public static TheoryData<Kind, bool> EveryKindAndPipeline()
	{
		var data = new TheoryData<Kind, bool>();
		foreach (var kind in Enum.GetValues<Kind>())
		{
			data.Add(kind, false);
			if (!IsStreamed(kind))
			{
				data.Add(kind, true);
			}
		}

		return data;
	}

	[Theory]
	[MemberData(nameof(EveryKindLifetimeAndPipeline))]
	public async Task GiveTheChildEveryLineageFieldOfItsParent(Kind kind, ServiceLifetime lifetime, bool throughMiddleware)
	{
		using var provider = Build(kind, lifetime, throughMiddleware, withAccessor: false, throughThePassedContext: true);
		provider.GetService<IMessageContextAccessor>().ShouldBeNull("this theory must run on a host with no ambient context");

		await DispatchOuter(provider, kind);

		AssertTheChildIsAChildAndTheRootIsNot(provider.GetRequiredService<Probe>(), kind);
	}

	[Theory]
	[MemberData(nameof(EveryKindAndPipeline))]
	public async Task GiveAContextFreeNestedDispatchEveryLineageFieldWhenTheAccessorIsRegistered(Kind kind, bool throughMiddleware)
	{
		using var provider = Build(kind, ServiceLifetime.Transient, throughMiddleware, withAccessor: true, throughThePassedContext: false);

		await DispatchOuter(provider, kind);

		AssertTheChildIsAChildAndTheRootIsNot(provider.GetRequiredService<Probe>(), kind);
	}

	[Theory]
	[MemberData(nameof(EveryKindAndPipeline))]
	public async Task StartANewRootForAContextFreeNestedDispatchWithoutTheAccessor(Kind kind, bool throughMiddleware)
	{
		// What the same call means on a default host: nothing ambient exists to consult, so it is a root.
		using var provider = Build(kind, ServiceLifetime.Transient, throughMiddleware, withAccessor: false, throughThePassedContext: false);

		await DispatchOuter(provider, kind);

		var probe = provider.GetRequiredService<Probe>();
		probe.Seen.ShouldContainKey(ChildRole, "the nested dispatch must reach its handler, or the assertions below are vacuous");
		AssertCarriesNothingOfTheParent(probe.Seen[ChildRole], probe);
	}

	private static void AssertTheChildIsAChildAndTheRootIsNot(Probe probe, Kind kind)
	{
		probe.ParentMessageId.ShouldNotBeNullOrEmpty("the dispatching site must have observed its own message id");
		probe.Seen.ShouldContainKey(ChildRole, "the nested dispatch must reach its handler, or the assertions below are vacuous");
		probe.Seen.ShouldContainKey(RootRole, "the root dispatched beside the child must reach its handler too");
		if (kind is Kind.ActionBehindABehavior or Kind.TheBehaviorItself)
		{
			probe.BehaviorRan.ShouldBeTrue("the behaviour must have run, or this case measured a plain action handler");
		}

		var child = probe.Seen[ChildRole];
		child.ShouldSatisfyAllConditions(
			() => child.Correlation.ShouldBe(ParentCorrelation, "correlation"),
			() => child.Causation.ShouldBe(probe.ParentMessageId, "a child is caused by the message whose handler dispatched it"),
			() => child.MessageId.ShouldNotBe(probe.ParentMessageId, "a child is a new message, not the parent again"),
			() => child.Tenant.ShouldBe(ParentTenant, "tenant"),
			() => child.User.ShouldBe(ParentUser, "user"),
			() => child.Session.ShouldBe(ParentSession, "session"),
			() => child.Workflow.ShouldBe(ParentWorkflow, "workflow"),
			() => child.External.ShouldBe(ParentExternal, "external id"),
			() => child.TraceParent.ShouldBe(ParentTraceParent, "trace parent"),
			() => child.Source.ShouldBe(ParentSource, "routing source"),
			() => child.Item.ShouldBe(ItemValue, "Items baggage"),
			() => child.Marked.ShouldBe(MarkedValue, "marked propagated value"));

		AssertCarriesNothingOfTheParent(probe.Seen[RootRole], probe);
	}

	private static void AssertCarriesNothingOfTheParent(Observation seen, Probe probe) =>
		seen.ShouldSatisfyAllConditions(
			() => seen.Correlation.ShouldNotBe(ParentCorrelation, "correlation"),
			() => seen.Causation.ShouldNotBe(probe.ParentMessageId, "causation"),
			() => seen.MessageId.ShouldNotBe(probe.ParentMessageId, "message id"),
			() => seen.Tenant.ShouldBeNull("tenant"),
			() => seen.User.ShouldBeNull("user"),
			() => seen.Session.ShouldBeNull("session"),
			() => seen.Workflow.ShouldBeNull("workflow"),
			() => seen.External.ShouldBeNull("external id"),
			() => seen.TraceParent.ShouldBeNull("trace parent"),
			() => seen.Source.ShouldBeNull("routing source"),
			() => seen.Item.ShouldBeNull("Items baggage"),
			() => seen.Marked.ShouldBeNull("marked propagated value"));

	private static MessageContext NewParent()
	{
		var parent = new MessageContext { CorrelationId = ParentCorrelation };
		var identity = parent.GetOrCreateIdentityFeature();
		identity.TenantId = ParentTenant;
		identity.UserId = ParentUser;
		identity.SessionId = ParentSession;
		identity.WorkflowId = ParentWorkflow;
		identity.ExternalId = ParentExternal;
		identity.TraceParent = ParentTraceParent;
		parent.GetOrCreateRoutingFeature().Source = ParentSource;
		parent.Items[ItemKey] = ItemValue;
		parent.SetPropagatedItem(MarkedKey, MarkedValue);
		return parent;
	}

	private static async Task DispatchOuter(ServiceProvider provider, Kind kind)
	{
		using var scope = provider.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var parent = NewParent();
		var none = CancellationToken.None;

		switch (kind)
		{
			case Kind.ActionWithResponse:
				(await dispatcher.DispatchAsync<OuterWithResponse, int>(new OuterWithResponse(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.ActionWithoutResponse:
				(await dispatcher.DispatchAsync(new OuterWithoutResponse(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.Event:
				(await dispatcher.DispatchAsync(new OuterEvent(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.Document:
				(await dispatcher.DispatchAsync(new OuterDocument(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.Command:
				(await dispatcher.DispatchAsync(new OuterCommand(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.CommandWithResult:
				(await dispatcher.DispatchAsync<OuterCommandWithResult, int>(new OuterCommandWithResult(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.Query:
				(await dispatcher.DispatchAsync<OuterQuery, int>(new OuterQuery(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.ActionBehindABehavior:
				(await dispatcher.DispatchAsync<OuterBehindABehavior, int>(new OuterBehindABehavior(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.TheBehaviorItself:
				(await dispatcher.DispatchAsync<OuterForTheBehavior, int>(new OuterForTheBehavior(), parent, none)).Succeeded.ShouldBeTrue();
				break;
			case Kind.ProgressDocument:
				await provider.GetRequiredService<IProgressDispatcher>()
					.DispatchWithProgressAsync(new OuterProgressDocument(), parent, new IgnoredProgress(), none);
				break;
			case Kind.StreamConsumer:
				await provider.GetRequiredService<IStreamingDispatcher>().DispatchStreamAsync(TwoItems(), parent, none);
				break;
			case Kind.StreamingDocumentBeforeItsFirstItem or Kind.StreamingDocumentAfterItsFirstItem:
				(await Count(provider.GetRequiredService<IStreamingDispatcher>()
					.DispatchStreamingAsync<OuterStreamingDocument, int>(new OuterStreamingDocument(), parent, none)))
					.ShouldBe(2, "the stream must be read to its end, or the handler never reached its second dispatch point");
				break;
			case Kind.StreamTransformBeforeItsFirstItem or Kind.StreamTransformAfterItsFirstItem:
				(await Count(provider.GetRequiredService<IStreamingDispatcher>()
					.DispatchTransformStreamAsync<OuterStreamItem, int>(TwoItems(), parent, none)))
					.ShouldBe(2, "the stream must be read to its end, or the handler never reached its second dispatch point");
				break;
			default:
				throw new ArgumentOutOfRangeException(nameof(kind));
		}
	}

	private static async Task<int> Count(IAsyncEnumerable<int> stream)
	{
		var count = 0;
		await foreach (var _ in stream)
		{
			count++;
		}

		return count;
	}

#pragma warning disable CS1998 // An iterator with no awaits is the point: the source completes synchronously.
	private static async IAsyncEnumerable<OuterStreamItem> TwoItems()
#pragma warning restore CS1998
	{
		yield return new OuterStreamItem();
		yield return new OuterStreamItem();
	}

	private static ServiceProvider Build(Kind kind, ServiceLifetime lifetime, bool throughMiddleware, bool withAccessor, bool throughThePassedContext)
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddDispatch(dispatch =>
		{
			if (throughMiddleware)
			{
				_ = dispatch.UseMiddleware<PassThroughMiddleware>();
			}
		});
		if (withAccessor)
		{
			_ = services.AddMessageContextAccessor();
		}

		_ = services.AddSingleton(new Probe { Kind = kind, ThroughThePassedContext = throughThePassedContext });
		_ = services.AddActionHandler<OuterWithResponse, int, OuterWithResponseHandler>(lifetime);
		_ = services.AddActionHandler<OuterWithoutResponse, OuterWithoutResponseHandler>(lifetime);
		_ = services.AddEventHandler<OuterEvent, OuterEventHandler>(lifetime);
		_ = services.AddDocumentHandler<OuterDocument, OuterDocumentHandler>(lifetime);
		_ = services.AddActionHandler<OuterCommand, OuterCommandHandler>(lifetime);
		_ = services.AddActionHandler<OuterCommandWithResult, int, OuterCommandWithResultHandler>(lifetime);
		_ = services.AddActionHandler<OuterQuery, int, OuterQueryHandler>(lifetime);
		_ = services.AddActionHandler<OuterBehindABehavior, int, OuterBehindABehaviorHandler>(lifetime);
		_ = services.AddDispatchBehavior<OuterBehindABehavior, int, PassThroughBehavior>();
		_ = services.AddActionHandler<OuterForTheBehavior, int, OuterForTheBehaviorHandler>(lifetime);
		_ = services.AddDispatchBehavior<OuterForTheBehavior, int, DispatchingBehavior>();
		_ = services.AddTransient<IProgressDocumentHandler<OuterProgressDocument>, OuterProgressDocumentHandler>();
		_ = services.AddTransient<IStreamConsumerHandler<OuterStreamItem>, OuterStreamConsumerHandler>();
		_ = services.AddTransient<IStreamingDocumentHandler<OuterStreamingDocument, int>, OuterStreamingDocumentHandler>();
		_ = services.AddTransient<IStreamTransformHandler<OuterStreamItem, int>, OuterStreamTransformHandler>();
		_ = services.AddActionHandler<Nested, NestedHandler>();
		return services.BuildServiceProvider();
	}

	// Does nothing but exist: its presence is what moves a dispatch onto the pipeline path.
	internal sealed class PassThroughMiddleware : IDispatchMiddleware
	{
		public DispatchMiddlewareStage? Stage => DispatchMiddlewareStage.PreProcessing;

		public ValueTask<IMessageResult> InvokeAsync(
			IDispatchMessage message,
			IMessageContext context,
			DispatchRequestDelegate nextDelegate,
			CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(nextDelegate);
			return nextDelegate(message, context, cancellationToken);
		}
	}

	internal sealed record Observation(
		string? MessageId,
		string? Correlation,
		string? Causation,
		string? Tenant,
		string? User,
		string? Session,
		string? Workflow,
		string? External,
		string? TraceParent,
		string? Source,
		object? Item,
		string? Marked);

	internal sealed class Probe
	{
		internal Kind Kind { get; init; }

		internal bool ThroughThePassedContext { get; init; }

		internal string? ParentMessageId { get; private set; }

		internal bool BehaviorRan { get; set; }

		internal ConcurrentDictionary<string, Observation> Seen { get; } = new(StringComparer.Ordinal);

		// What every dispatching site does: one follow-up that must be a child (through the context it was
		// handed, or naming none), and beside it one message on a fresh context, which must be a root.
		internal async ValueTask DispatchAChildAndARoot(IDispatcher dispatcher, IMessageContext context, CancellationToken cancellationToken)
		{
			ParentMessageId = context.MessageId;
			if (ThroughThePassedContext)
			{
				_ = await dispatcher.DispatchAsync(new Nested(ChildRole), context.CreateChildContext(), cancellationToken).ConfigureAwait(false);
			}
			else
			{
				_ = await dispatcher.DispatchAsync(new Nested(ChildRole), cancellationToken).ConfigureAwait(false);
			}

			_ = await dispatcher.DispatchAsync(new Nested(RootRole), new MessageContext(), cancellationToken).ConfigureAwait(false);
		}
	}

	internal sealed class Nested(string role) : IDispatchAction
	{
		internal string Role { get; } = role;
	}

	internal sealed class NestedHandler(Probe probe) : IActionHandler<Nested>
	{
		public ValueTask HandleAsync(Nested action, IMessageContext context, CancellationToken cancellationToken)
		{
			probe.Seen[action.Role] = new Observation(
				context.MessageId,
				context.CorrelationId,
				context.CausationId,
				context.GetTenantId(),
				context.GetUserId(),
				context.GetSessionId(),
				context.GetWorkflowId(),
				context.GetExternalId(),
				context.GetTraceParent(),
				context.GetSource(),
				context.Items.TryGetValue(ItemKey, out var item) ? item : null,
				context.GetPropagatedItem(MarkedKey));
			return ValueTask.CompletedTask;
		}
	}

	internal sealed class OuterWithResponse : IDispatchAction<int>;

	internal sealed class OuterWithoutResponse : IDispatchAction;

	internal sealed class OuterEvent : IDispatchEvent;

	internal sealed class OuterDocument : IDispatchDocument;

	internal sealed class OuterCommand : CommandBase;

	internal sealed class OuterCommandWithResult : CommandBase<int>;

	internal sealed class OuterQuery : QueryBase<int>;

	internal sealed class OuterBehindABehavior : IDispatchAction<int>;

	internal sealed class OuterForTheBehavior : IDispatchAction<int>;

	internal sealed class OuterProgressDocument : IDispatchDocument;

	internal sealed class OuterStreamingDocument : IDispatchDocument;

	internal sealed class OuterStreamItem : IDispatchDocument;

	internal sealed class IgnoredProgress : IProgress<DocumentProgress>
	{
		public void Report(DocumentProgress value)
		{
		}
	}

	internal sealed class OuterWithResponseHandler(IDispatcher dispatcher, Probe probe) : IActionHandler<OuterWithResponse, int>
	{
		public async ValueTask<int> HandleAsync(OuterWithResponse action, IMessageContext context, CancellationToken cancellationToken)
		{
			await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
			return 1;
		}
	}

	internal sealed class OuterWithoutResponseHandler(IDispatcher dispatcher, Probe probe) : IActionHandler<OuterWithoutResponse>
	{
		public ValueTask HandleAsync(OuterWithoutResponse action, IMessageContext context, CancellationToken cancellationToken) =>
			probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken);
	}

	internal sealed class OuterEventHandler(IDispatcher dispatcher, Probe probe) : IEventHandler<OuterEvent>
	{
		public ValueTask HandleAsync(OuterEvent eventMessage, IMessageContext context, CancellationToken cancellationToken) =>
			probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken);
	}

	internal sealed class OuterDocumentHandler(IDispatcher dispatcher, Probe probe) : IDocumentHandler<OuterDocument>
	{
		public Task HandleAsync(OuterDocument document, IMessageContext context, CancellationToken cancellationToken) =>
			probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).AsTask();
	}

	internal sealed class OuterCommandHandler(IDispatcher dispatcher, Probe probe) : ICommandHandler<OuterCommand>
	{
		public ValueTask HandleAsync(OuterCommand action, IMessageContext context, CancellationToken cancellationToken) =>
			probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken);
	}

	internal sealed class OuterCommandWithResultHandler(IDispatcher dispatcher, Probe probe) : ICommandHandler<OuterCommandWithResult, int>
	{
		public async ValueTask<int> HandleAsync(OuterCommandWithResult action, IMessageContext context, CancellationToken cancellationToken)
		{
			await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
			return 1;
		}
	}

	internal sealed class OuterQueryHandler(IDispatcher dispatcher, Probe probe) : IQueryHandler<OuterQuery, int>
	{
		public async ValueTask<int> HandleAsync(OuterQuery action, IMessageContext context, CancellationToken cancellationToken)
		{
			await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
			return 1;
		}
	}

	internal sealed class OuterBehindABehaviorHandler(IDispatcher dispatcher, Probe probe) : IActionHandler<OuterBehindABehavior, int>
	{
		public async ValueTask<int> HandleAsync(OuterBehindABehavior action, IMessageContext context, CancellationToken cancellationToken)
		{
			await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
			return 1;
		}
	}

	internal sealed class PassThroughBehavior(Probe probe) : IDispatchBehavior<OuterBehindABehavior, int>
	{
		public ValueTask<int> HandleAsync(
			OuterBehindABehavior message,
			IMessageContext context,
			DispatchActionDelegate<OuterBehindABehavior, int> next,
			CancellationToken cancellationToken)
		{
			probe.BehaviorRan = true;
			return next(message, context, cancellationToken);
		}
	}

	internal sealed class OuterForTheBehaviorHandler : IActionHandler<OuterForTheBehavior, int>
	{
		public ValueTask<int> HandleAsync(OuterForTheBehavior action, IMessageContext context, CancellationToken cancellationToken) =>
			new(1);
	}

	internal sealed class DispatchingBehavior(IServiceProvider services, Probe probe) : IDispatchBehavior<OuterForTheBehavior, int>
	{
		public async ValueTask<int> HandleAsync(
			OuterForTheBehavior message,
			IMessageContext context,
			DispatchActionDelegate<OuterForTheBehavior, int> next,
			CancellationToken cancellationToken)
		{
			probe.BehaviorRan = true;
			await probe.DispatchAChildAndARoot(services.GetRequiredService<IDispatcher>(), context, cancellationToken).ConfigureAwait(false);
			return await next(message, context, cancellationToken).ConfigureAwait(false);
		}
	}

	internal sealed class OuterProgressDocumentHandler(IDispatcher dispatcher, Probe probe) : IProgressDocumentHandler<OuterProgressDocument>
	{
		public Task HandleAsync(
			OuterProgressDocument document,
			IProgress<DocumentProgress> progress,
			IMessageContext context,
			CancellationToken cancellationToken) =>
			probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).AsTask();
	}

	internal sealed class OuterStreamConsumerHandler(IDispatcher dispatcher, Probe probe) : IStreamConsumerHandler<OuterStreamItem>
	{
		public async Task HandleAsync(IAsyncEnumerable<OuterStreamItem> documents, IMessageContext context, CancellationToken cancellationToken)
		{
			var dispatched = false;
			await foreach (var _ in documents.WithCancellation(cancellationToken).ConfigureAwait(false))
			{
				if (!dispatched)
				{
					// After the first item has been read, which is where a consumer reacts to what it consumed.
					dispatched = true;
					await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
				}
			}
		}
	}

	internal sealed class OuterStreamingDocumentHandler(IDispatcher dispatcher, Probe probe) : IStreamingDocumentHandler<OuterStreamingDocument, int>
	{
		public async IAsyncEnumerable<int> HandleAsync(
			OuterStreamingDocument document,
			IMessageContext context,
			[EnumeratorCancellation] CancellationToken cancellationToken)
		{
			if (probe.Kind == Kind.StreamingDocumentBeforeItsFirstItem)
			{
				await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
			}

			yield return 1;

			if (probe.Kind == Kind.StreamingDocumentAfterItsFirstItem)
			{
				await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
			}

			yield return 2;
		}
	}

	internal sealed class OuterStreamTransformHandler(IDispatcher dispatcher, Probe probe) : IStreamTransformHandler<OuterStreamItem, int>
	{
		public async IAsyncEnumerable<int> HandleAsync(
			IAsyncEnumerable<OuterStreamItem> input,
			IMessageContext context,
			[EnumeratorCancellation] CancellationToken cancellationToken)
		{
			var produced = 0;
			await foreach (var _ in input.WithCancellation(cancellationToken).ConfigureAwait(false))
			{
				if (produced == 0 && probe.Kind == Kind.StreamTransformBeforeItsFirstItem)
				{
					await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
				}

				if (produced == 1 && probe.Kind == Kind.StreamTransformAfterItsFirstItem)
				{
					await probe.DispatchAChildAndARoot(dispatcher, context, cancellationToken).ConfigureAwait(false);
				}

				produced++;
				yield return produced;
			}
		}
	}
}
