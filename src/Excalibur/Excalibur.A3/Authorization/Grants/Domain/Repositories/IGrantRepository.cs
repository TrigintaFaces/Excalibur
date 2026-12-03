// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using Excalibur.EventSourcing;

namespace Excalibur.A3.Authorization.Grants;

/// <summary>
/// Represents a repository for managing <see cref="Grant" /> entities.
/// </summary>
/// <remarks>
/// <para>
/// Extends the Excalibur.EventSourcing event-sourced repository with Grant-specific query methods.
/// </para>
/// </remarks>
public interface IGrantRepository : IEventSourcedRepository<Grant>
{
	/// <summary>
	/// Retrieves grants matching a specific <see cref="GrantScope" /> and optional user ID.
	/// </summary>
	/// <param name="scope"> The grant scope to filter results. </param>
	/// <param name="userId"> Optional user ID to narrow the search. </param>
	/// <param name="cancellationToken"> A token to cancel the asynchronous operation. </param>
	/// <returns> An <see cref="IEnumerable{T}" /> of <see cref="Grant" /> matching the criteria. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="scope" /> is null. </exception>
	/// <exception cref="ArgumentException"> Thrown if <paramref name="userId" /> is null or empty. </exception>
	Task<IEnumerable<Grant>> MatchingAsync(GrantScope scope, string? userId, CancellationToken cancellationToken);

	/// <summary>
	/// Reads all grants associated with a specific user.
	/// </summary>
	/// <param name="userId"> The user ID for which to retrieve grants. </param>
	/// <param name="cancellationToken"> A token to cancel the asynchronous operation. </param>
	/// <returns> An <see cref="IEnumerable{T}" /> of <see cref="Grant" /> for the user. </returns>
	/// <exception cref="ArgumentException"> Thrown if <paramref name="userId" /> is null or empty. </exception>
	Task<IEnumerable<Grant>> ReadAllAsync(string userId, CancellationToken cancellationToken);

	/// <summary>
	/// Deletes a grant that has been revoked or has expired.
	/// </summary>
	/// <param name="aggregate"> The grant to delete. </param>
	/// <param name="cancellationToken"> A token to cancel the asynchronous operation. </param>
	/// <returns> A task that completes when the grant has been deleted. </returns>
	/// <exception cref="ArgumentNullException"> Thrown if <paramref name="aggregate" /> is null. </exception>
	Task DeleteAsync(Grant aggregate, CancellationToken cancellationToken);
}
