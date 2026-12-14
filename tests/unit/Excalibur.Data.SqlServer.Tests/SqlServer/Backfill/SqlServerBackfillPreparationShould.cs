// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Transactions;
using Excalibur.Data.SqlServer;
using Microsoft.Data.SqlClient;

namespace Excalibur.Data.Tests.SqlServer.Backfill;

[Trait(TraitNames.Category, TestCategories.Unit)]
[Trait(TraitNames.Component, TestComponents.Core)]
[Trait("Pattern", "Backfill")]
public sealed class SqlServerBackfillPreparationShould
{
    private static SqlServerBackfillOptions<int> Options => new("dbo", "Target", "Deleted",
        [new SqlServerBackfillColumn<int>("Id", SqlDbType.Int, value => value)], []);

    [Fact]
    public async Task RejectAmbientTransactionsBeforeCallingFactory()
    {
        var calls = 0;
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => SqlServerBackfillStore<int>.CreateAsync(
            () => { calls++; return new SqlConnection(); }, Options, CancellationToken.None));
        failure.Message.ShouldContain("ambient transaction");
        calls.ShouldBe(0);
    }

    [Fact]
    public async Task ObserveCancellationBeforeCallingFactory()
    {
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => SqlServerBackfillStore<int>.CreateAsync(
            () => { calls++; return new SqlConnection(); }, Options, cancellation.Token));
        calls.ShouldBe(0);
    }

    [Fact]
    public async Task RejectNullFactoryResult()
    {
        var failure = await Should.ThrowAsync<InvalidOperationException>(() =>
            SqlServerBackfillStore<int>.CreateAsync(() => null!, Options, CancellationToken.None));
        failure.Message.ShouldContain("factory returned null");
    }

    [Fact]
    public async Task PropagateFactoryFailureWithoutTranslatingItToCoverage()
    {
        var expected = new IOException("factory failed");
        var actual = await Should.ThrowAsync<IOException>(() =>
            SqlServerBackfillStore<int>.CreateAsync(() => throw expected, Options, CancellationToken.None));
        actual.ShouldBeSameAs(expected);
    }

    [Fact]
    public async Task RejectNullFactoryAndOptions()
    {
        await Should.ThrowAsync<ArgumentNullException>(() => SqlServerBackfillStore<int>.CreateAsync(null!, Options, CancellationToken.None));
        await Should.ThrowAsync<ArgumentNullException>(() => SqlServerBackfillStore<int>.CreateAsync(() => new SqlConnection(), null!, CancellationToken.None));
    }
}
