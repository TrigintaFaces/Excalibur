// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Data;
using System.Data.Common;
using Excalibur.Dispatch;
using Excalibur.EventSourcing.Postgres.Requests;
using Npgsql;

namespace Excalibur.EventSourcing.Tests.Postgres.Requests;

[Trait("Category", "Unit")]
[Trait("Component", "EventSourcing")]
[Trait("Pattern", "Regression")]
public sealed class LoadEventsRequestOwnershipShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeTheOwnedCommandAfterSuccessOrReadFailure(bool failRead)
    {
        using var parameterOwner = new NpgsqlCommand();
        var connection = A.Fake<DbConnection>();
        var command = A.Fake<DbCommand>();
        var rows = A.Fake<DbDataReader>();
        A.CallTo(() => connection.State).Returns(ConnectionState.Open);
        A.CallTo(() => connection.ConnectionString).Returns("Host=unused;Database=reader_ownership");
        A.CallTo(connection).Where(call => call.Method.Name == "CreateDbCommand")
            .WithReturnType<DbCommand>().Returns(command);
        A.CallTo(command).Where(call => call.Method.Name == "get_DbParameterCollection")
            .WithReturnType<DbParameterCollection>().Returns(parameterOwner.Parameters);
        A.CallTo(command).Where(call => call.Method.Name == "CreateDbParameter")
            .WithReturnType<DbParameter>().ReturnsLazily(() => new NpgsqlParameter());
        A.CallTo(command).Where(call => call.Method.Name == "ExecuteDbDataReaderAsync")
            .WithReturnType<Task<DbDataReader>>().Returns(Task.FromResult(rows));
        A.CallTo(() => rows.ReadAsync(A<CancellationToken>._)).Returns(failRead
            ? Task.FromException<bool>(new InvalidOperationException("read failed"))
            : Task.FromResult(false));
        var request = new LoadEventsRequest("s", "Order", -1, TenantScope.Scoped("tenant"), CancellationToken.None);
        if (failRead)
        {
            await Should.ThrowAsync<InvalidOperationException>(async () => await request.ResolveAsync(connection));
        }
        else
        {
            (await request.ResolveAsync(connection)).ShouldBeEmpty();
        }
        Fake.GetCalls(command).Count(call => call.Method.Name == "Dispose"
            && call.Arguments.Count == 1 && call.Arguments[0] is true).ShouldBe(1,
                "disposing Dapper's reader must dispose the command that Dapper created");
    }
}
