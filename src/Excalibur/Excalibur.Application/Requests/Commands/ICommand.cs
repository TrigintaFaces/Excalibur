// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

namespace Excalibur.Application.Requests.Commands;

/// <summary>
/// Represents a command in the system, combining CQRS and Dispatch patterns.
/// </summary>
/// <remarks>
/// <para>
/// This interface unifies the CQRS command pattern with Dispatch's action pattern, providing a single abstraction for command operations.
/// </para>
/// <para>
/// <b>Implementing this costs six members, and that is the price of the activity metadata — not a tax on
/// being dispatchable.</b> Through <see cref="IActivity"/> it owes <c>ActivityType</c>, <c>ActivityName</c>,
/// <c>ActivityDisplayName</c>, <c>ActivityDescription</c>, <c>CorrelationId</c> and <c>TenantId</c>. Pick by
/// what you actually want:
/// </para>
/// <list type="table">
/// <item>
///   <term>a dispatchable record, no activity metadata</term>
///   <description>declare <c>: IDispatchAction</c>. It and <c>IDispatchMessage</c> are both empty, so you
///   owe <b>nothing</b>. This is the right choice for most messages, and it is what the saga step records
///   use — they were moved off <c>ICommand</c> for exactly this reason rather than carrying the
///   boilerplate.</description>
/// </item>
/// <item>
///   <term>a class, with the metadata supplied for you</term>
///   <description>derive from <c>CommandBase</c> (or <c>CommandBase&lt;TResponse&gt;</c>). It supplies all
///   six — the names resolved from your type, the tenant defaulted — and leaves the display name and
///   description <c>virtual</c> for you to override.</description>
/// </item>
/// <item>
///   <term>a record, <em>with</em> the metadata</term>
///   <description>implement this interface directly and supply the six. A record cannot derive from
///   <c>CommandBase</c>, because a record may only inherit from another record. This is the one case that
///   costs anything, and it costs exactly the metadata it asked for.</description>
/// </item>
/// </list>
/// <para>
/// There is deliberately no base <em>record</em>. It would duplicate the six members in a second base for
/// the narrowest of the three cases, and the alternative — default implementations on this interface —
/// would make the members unreachable on the concrete type, so <c>command.ActivityName</c> would not
/// compile without a cast.
/// </para>
/// </remarks>
public interface ICommand : IDispatchAction, IActivity
{
}

/// <summary>
/// Represents a command that returns a result.
/// </summary>
/// <typeparam name="TResult"> The type of result returned by the command. </typeparam>
public interface ICommand<TResult> : ICommand, IDispatchAction<TResult>
{
}

/// <summary>
/// Handler for CQRS commands.
/// </summary>
/// <typeparam name="TCommand"> The type of command to handle. </typeparam>
public interface ICommandHandler<in TCommand> : IActionHandler<TCommand>
	where TCommand : ICommand
{
}

/// <summary>
/// Handler for CQRS commands that return a result.
/// </summary>
/// <typeparam name="TCommand"> The type of command to handle. </typeparam>
/// <typeparam name="TResult"> The type of result to return. </typeparam>
public interface ICommandHandler<in TCommand, TResult> : IActionHandler<TCommand, TResult>
	where TCommand : ICommand<TResult>
{
}
