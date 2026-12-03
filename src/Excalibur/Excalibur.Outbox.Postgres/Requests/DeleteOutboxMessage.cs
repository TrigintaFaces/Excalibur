// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0


using System.Data;

using Dapper;

using Excalibur.Data;

namespace Excalibur.Outbox.Postgres;

/// <summary>
/// Represents a data request to delete an outbox message from the Postgres database.
/// </summary>
[NoTenantTerm(
	TenantConfinement.IdentityAddressed,
	"the post-claim mutation path: the drain has already claimed this row cross-tenant and removes it by its globally-unique message id. This store holds no tenant context to filter by - an outbox store reads no ambient tenant context and accepts a tenant only as an explicit argument - so the statement carries no tenant term, and a caller that supplies a message id it did not obtain from a claim reaches the row behind it. Isolation on this table is established where the row is written, by stamping tenant_id")]
public sealed class DeleteOutboxMessage : DataRequest<int>
{

	/// <summary>
	/// Initializes a new instance of the <see cref="DeleteOutboxMessage"/> class.
	/// </summary>
	/// <param name="messageId">The unique identifier of the message to delete.</param>
	/// <param name="outboxTableName">The name of the outbox table.</param>
	/// <param name="sqlTimeOutSeconds">The SQL command timeout in seconds.</param>
	/// <param name="cancellationToken">The cancellation token.</param>
	/// <remarks>
	/// The delete targets the outbox <c>message_id</c> and applies no tenant predicate: the drain is
	/// cross-tenant infrastructure and must always be able to remove the row it claimed, regardless of any
	/// ambient tenant context.
	/// <para>
	/// <b>It does NOT assume the id addresses exactly one row.</b> That assumption was written here and was
	/// true only of the shipped schema, which the consumer applies by hand -- and the shipped dead-letter
	/// table is keyed on two columns, so the scripts disagree with each other about whether ids collide
	/// across tenants. Under a composite key two rows can share an id, and an unguarded delete removed both:
	/// one of them handed to a transport, the other never dispatched and gone with no dead-letter copy. The
	/// statement therefore deletes only when exactly one row matches, and reports zero otherwise.
	/// </para>
	/// <para>
	/// This framework request binds its fixed primitive input and output schema without runtime emit.
	/// Replacing a known parameter value is observed at execution; custom parameter metadata, templates
	/// and output callbacks are not an extension contract. Custom IDataRequest implementations are unchanged.
	/// </para>
	/// </remarks>
	public DeleteOutboxMessage(string messageId, string outboxTableName, int sqlTimeOutSeconds,
		CancellationToken cancellationToken)
	{
		// THE STATEMENT REFUSES A MULTI-ROW MATCH ITSELF, rather than the caller checking afterwards. That
		// placement is the whole correctness of it: this is a DELETE with no transaction around it, so a
		// caller inspecting the rowcount discovers the violation AFTER both rows are already gone. The
		// subquery makes the bad outcome unreachable instead of detectable -- when more than one row shares
		// the id the predicate is false for every row and nothing is deleted, and the caller sees a rowcount
		// of zero with both rows intact and still claimable.
		//
		// It is one statement, so the count and the delete cannot disagree.
		var sql = $"""
		   DELETE FROM {outboxTableName}
		           WHERE message_id = @MessageId
		             AND (SELECT count(*) FROM {outboxTableName} WHERE message_id = @MessageId) = 1;
		   """;

		var parameters = new DynamicParameters();
		parameters.Add("MessageId", messageId, direction: ParameterDirection.Input);

		Command = CreateCommand(sql, (DynamicParameters?)parameters, commandTimeout: sqlTimeOutSeconds, cancellationToken: cancellationToken);

		ResolveAsync = async conn => await StaticDbCommand.ExecuteAsync(conn, Command, command =>
			{
				StaticDbCommand.AddParameter(command, "MessageId", StaticDbCommand.Input<string>(Parameters, "MessageId"), DbType.String);
			}).ConfigureAwait(false);
	}
}
