// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;

using Excalibur.Dispatch.Delivery;
using Excalibur.Dispatch.Middleware.Transaction;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Tests.Shared.Helpers;

namespace Excalibur.Dispatch.Tests.Middleware;

/// <summary>
/// Locks that <c>UseTransaction()</c> is a complete registration: the host starts, and the handler runs
/// inside an ambient transaction that commits when it succeeds and rolls back when it throws.
/// </summary>
/// <remarks>
/// <c>UseTransaction()</c> used to add a middleware that required an <see cref="ITransactionService"/>
/// nothing registered, so the host started with container validation off and the first command failed to
/// resolve its pipeline. Every arm here goes through a real host and the real dispatcher; the transaction
/// observed is the one the handler itself sees as ambient.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Core")]
public sealed class UseTransactionStartsAndCommitsShould
{
	public UseTransactionStartsAndCommitsShould()
	{
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<Transfer, TransferHandler>();
		Excalibur.Dispatch.Delivery.Handlers.PrecompiledDirectDispatchRegistry.RegisterActionHandler<SerializableTransfer, TransferHandler>();
	}

	/// <summary>SAFETY: the host starts with container validation on.</summary>
	[Fact]
	public async Task Start_with_nothing_else_registered()
	{
		using var host = Build(new Observed());

		await host.StartAsync(TestContext.Current.CancellationToken);
		await host.StopAsync(TestContext.Current.CancellationToken);
	}

	/// <summary>The handler's ambient transaction commits when the handler succeeds.</summary>
	[Fact]
	public async Task Commit_the_handlers_ambient_transaction_when_it_succeeds()
	{
		var observed = new Observed();
		using var host = Build(observed);

		var result = await Dispatch(host, new Transfer(Fail: false));

		result.Succeeded.ShouldBeTrue();
		observed.WasAmbient.ShouldBeTrue("the handler must run inside the transaction, across its own await");
		observed.IsolationLevel.ShouldBe(IsolationLevel.ReadCommitted);
		observed.Outcome.ShouldBe(TransactionStatus.Committed);
		Transaction.Current.ShouldBeNull("the transaction must not outlive the dispatch");
	}

	/// <summary>The handler's ambient transaction rolls back when the handler throws.</summary>
	[Fact]
	public async Task Roll_back_the_handlers_ambient_transaction_when_it_throws()
	{
		var observed = new Observed();
		using var host = Build(observed);

		try
		{
			var result = await Dispatch(host, new Transfer(Fail: true));
			result.Succeeded.ShouldBeFalse();
		}
		catch (InvalidOperationException ex) when (ex.Message == Transfer.Failure)
		{
			// Whether the failure is returned or thrown is the dispatcher's business, not this arm's.
		}

		observed.WasAmbient.ShouldBeTrue();
		observed.Outcome.ShouldBe(TransactionStatus.Aborted);
		Transaction.Current.ShouldBeNull();
	}

	/// <summary>The isolation level and time-out a command asks for are the ones its transaction has.</summary>
	[Fact]
	public async Task Give_the_transaction_the_isolation_level_the_command_asks_for()
	{
		var observed = new Observed();
		using var host = Build(observed);

		_ = await Dispatch(host, new SerializableTransfer());

		observed.IsolationLevel.ShouldBe(IsolationLevel.Serializable);
		observed.Outcome.ShouldBe(TransactionStatus.Committed);
	}

	/// <summary>LIVENESS: a host's own transaction service is the one used, whichever side it is registered on.</summary>
	/// <param name="registeredFirst">Whether the host registers its service before <c>AddDispatch</c>.</param>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Use_the_hosts_own_transaction_service(bool registeredFirst)
	{
		var observed = new Observed();
		var own = new OwnTransactionService();
		using var host = Build(observed, own, registeredFirst);

		var result = await Dispatch(host, new Transfer(Fail: false));

		result.Succeeded.ShouldBeTrue();
		own.Begun.ShouldBe(1);
		own.Committed.ShouldBe(1);
		observed.WasAmbient.ShouldBeFalse("the host's service decides what a transaction is; this one opens no scope");
	}

	/// <summary>
	/// The point of letting a host supply its own service is that the host then runs the handler under the
	/// isolation level the message asked for. The configuration used to arrive as an <see cref="object"/>
	/// whose runtime type was internal, so the host's implementation could read nothing from it and had to
	/// choose a level itself — on a path where the wrong level corrupts data silently rather than failing.
	/// RED input: a parameter the implementation cannot read, or a middleware that resolves the attribute
	/// and then does not pass it on.
	/// </summary>
	[Fact]
	public async Task Hand_the_hosts_own_service_the_isolation_level_and_timeout_the_message_asked_for()
	{
		var own = new OwnTransactionService();
		using var host = Build(new Observed(), own);

		_ = await Dispatch(host, new SerializableTransfer());

		var requested = own.Requested.ShouldNotBeNull(
			"the host's own implementation must be handed the resolved configuration");
		requested.IsolationLevel.ShouldBe(IsolationLevel.Serializable);
		requested.Timeout.ShouldBe(TimeSpan.FromSeconds(45));
	}

	private static async Task<IMessageResult> Dispatch<TMessage>(IHost host, TMessage message)
		where TMessage : IDispatchAction
	{
		using var scope = host.Services.CreateScope();
		var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
		var context = scope.ServiceProvider.GetRequiredService<IMessageContextFactory>().CreateContext();

		return await dispatcher.DispatchAsync(message, context, TestContext.Current.CancellationToken);
	}

	private static IHost Build(Observed observed, ITransactionService? own = null, bool registeredFirst = false) =>
		StartupComposition.Build(services =>
		{
			if (own is not null && registeredFirst)
			{
				_ = services.AddSingleton(own);
			}

			_ = services.AddSingleton(observed);
			_ = services.AddTransient<IActionHandler<Transfer>, TransferHandler>();
			_ = services.AddTransient<IActionHandler<SerializableTransfer>, TransferHandler>();
			_ = services.AddDispatch(dispatch => dispatch.UseTransaction());

			if (own is not null && !registeredFirst)
			{
				_ = services.AddSingleton(own);
			}
		});

	private sealed record Transfer(bool Fail) : IDispatchAction
	{
		public const string Failure = "the transfer failed";
	}

	[Transaction(IsolationLevel = IsolationLevel.Serializable, TimeoutSeconds = 45)]
	private sealed record SerializableTransfer : IDispatchAction;

	private sealed class Observed
	{
		public bool WasAmbient { get; set; }

		public IsolationLevel? IsolationLevel { get; set; }

		public TransactionStatus? Outcome { get; set; }
	}

	private sealed class TransferHandler(Observed observed)
		: IActionHandler<Transfer>, IActionHandler<SerializableTransfer>
	{
		public async ValueTask HandleAsync(Transfer action, IMessageContext context, CancellationToken cancellationToken)
		{
			await ObserveAsync();

			if (action.Fail)
			{
				throw new InvalidOperationException(Transfer.Failure);
			}
		}

		public async ValueTask HandleAsync(
			SerializableTransfer action, IMessageContext context, CancellationToken cancellationToken) =>
			await ObserveAsync();

		private async Task ObserveAsync()
		{
			// Across an await on purpose: a scope that did not flow would be ambient before it and gone after.
			await Task.Yield();

			var current = Transaction.Current;
			observed.WasAmbient = current is not null;
			if (current is null)
			{
				return;
			}

			observed.IsolationLevel = current.IsolationLevel;
			current.TransactionCompleted += (_, e) => observed.Outcome = e.Transaction!.TransactionInformation.Status;
		}
	}

	private sealed class OwnTransactionService : ITransactionService
	{
		public int Begun { get; private set; }

		public int Committed { get; private set; }

		// What a host's own implementation could actually READ from the call. The parameter was an object
		// whose runtime type was internal to the framework, so a real consumer got nothing from it and had
		// to pick an isolation level itself -- silently ignoring the one the pipeline resolved.
		public TransactionConfiguration? Requested { get; private set; }

		public Task<ITransaction> BeginTransactionAsync(TransactionConfiguration configuration, CancellationToken cancellationToken)
		{
			Begun++;
			Requested = configuration;
			return Task.FromResult<ITransaction>(new OwnTransaction(this));
		}

		private sealed class OwnTransaction(OwnTransactionService owner) : ITransaction
		{
			public string Id => "own";

			public Task CommitAsync(CancellationToken cancellationToken)
			{
				owner.Committed++;
				return Task.CompletedTask;
			}

			public Task RollbackAsync(CancellationToken cancellationToken) => Task.CompletedTask;

			public void Dispose()
			{
			}
		}
	}
}
