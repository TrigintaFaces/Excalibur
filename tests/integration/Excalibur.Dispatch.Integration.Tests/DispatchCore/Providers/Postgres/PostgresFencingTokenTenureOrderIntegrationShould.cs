// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0
using System.Security.Cryptography;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.LeaderElection.Postgres;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Excalibur.Dispatch.Integration.Tests.DispatchCore.Providers.Postgres;

/// <summary>
/// Token order equals tenure order: a candidate whose advisory lock was lost after its claim must not be
/// able to draw a token above the candidate that claimed the lock after it. The interleaving is forced at
/// the point immediately after the claim returns.
/// </summary>
/// <remarks>
/// RED on a mint drawn on a separate connection after the claim: the stalled candidate draws tB+1 once
/// released, the high-water mark moves above the live holder's token, and the holder's own writes are
/// refused. GREEN when the draw happens in the same statement as the claim, on the lock session.
/// </remarks>
[IntegrationTest]
[Collection(ContainerCollections.Postgres)]
[Trait("Component", "Platform")]
[Trait("Infrastructure", TestInfrastructure.Postgres)]
[Trait(TraitNames.Category, TestCategories.Integration)]
[Trait("Feature", "LeaderElection")]
[Trait("Pattern", "Regression")]
public sealed class PostgresFencingTokenTenureOrderIntegrationShould(PostgresFixture fixture) : IntegrationTestBase
{
    [Fact]
    public async Task KeepTheLiveHoldersTokenValidWhenASupersededClaimantResumes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var key = NewKey();
        var resource = key.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var provider = new PostgresFencingTokenProvider(fixture.ConnectionString);

        NpgsqlConnection? sessionA = null;
        var a = Create(key, provider, text => sessionA = new NpgsqlConnection(text));
        try
        {
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        a.AfterClaimForTesting = async _ => { claimed.TrySetResult(); await resume.Task.ConfigureAwait(false); };
        var startA = a.StartAsync(timeout.Token);
        await claimed.Task.WaitAsync(timeout.Token);

        // A's claim is granted. Kill its backend so the advisory lock is released while A is stalled.
        var pid = sessionA.ShouldNotBeNull().ProcessID;
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync(timeout.Token);
            await using var kill = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", admin);
            kill.Parameters.Add(new NpgsqlParameter("pid", NpgsqlDbType.Integer) { Value = pid });
            _ = await kill.ExecuteScalarAsync(timeout.Token);
        }

        await using var b = Create(key, provider, text => new NpgsqlConnection(text));
        long tokenB = 0;
        while (tokenB == 0)
        {
            // The server releases a terminated backend's locks asynchronously; retry B until it leads.
            await b.StartAsync(timeout.Token);
            if (b.CurrentLeadership?.FencingToken is { } t) { tokenB = t; break; }
            await b.StopAsync(timeout.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token); // delay-ok: bounded poll for asynchronous backend termination under the test timeout.
        }

        resume.TrySetResult();
        try { await startA.WaitAsync(timeout.Token); } catch (Exception) when (!timeout.IsCancellationRequested) { }
        var tokenA = a.CurrentLeadership?.FencingToken;

        (await provider.GetTokenAsync(resource, timeout.Token)).ShouldBe(tokenB,
            "the high-water mark must be the live holder's token; a superseded claimant must not advance it");
        (await provider.ValidateTokenAsync(resource, tokenB, timeout.Token)).ShouldBeTrue(
            "the live holder's writes must still be admitted after the superseded claimant resumes");
        if (tokenA is { } staleToken)
        {
            staleToken.ShouldBeLessThan(tokenB, "token order must equal tenure order");
        }
        await b.StopAsync(timeout.Token);
        }
        finally
        {
            // A's backend was terminated on purpose, so its retirement cannot unlock it and reports that.
            try { await a.DisposeAsync(); } catch (NpgsqlException) { } catch (AggregateException) { }
        }
    }

    [Fact]
    public async Task LeadWithAPositiveTokenThatValidatesWhenUncontested()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var key = NewKey();
        var resource = key.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var provider = new PostgresFencingTokenProvider(fixture.ConnectionString);
        await using var sut = Create(key, provider, text => new NpgsqlConnection(text));
        await sut.StartAsync(timeout.Token);
        sut.IsLeader.ShouldBeTrue();
        var token = sut.CurrentLeadership.ShouldNotBeNull().FencingToken.ShouldNotBeNull();
        token.ShouldBeGreaterThan(0L);
        (await provider.GetTokenAsync(resource, timeout.Token)).ShouldBe(token);
        (await provider.ValidateTokenAsync(resource, token, timeout.Token)).ShouldBeTrue();
        await sut.StopAsync(timeout.Token);
    }

    private static long NewKey()
    {
        var key = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
        return key == 0 ? 42 : key;
    }

    private PostgresLeaderElection Create(long key, PostgresFencingTokenProvider provider, Func<string, NpgsqlConnection> factory) => new(
        Microsoft.Extensions.Options.Options.Create(new PostgresLeaderElectionOptions { ConnectionString = fixture.ConnectionString, LockKey = key, CommandTimeoutSeconds = 5 }),
        Microsoft.Extensions.Options.Options.Create(new LeaderElectionOptions()), NullLogger<PostgresLeaderElection>.Instance,
        provider, TimeProvider.System, null, text => factory(text));
}
