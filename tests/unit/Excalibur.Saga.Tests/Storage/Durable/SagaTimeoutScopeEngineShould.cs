// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Saga.Abstractions;
using Excalibur.Saga.Storage.Durable;

namespace Excalibur.Saga.Tests.Storage.Durable;

/// <summary>
/// Retirement and renewal are conditional on a stored claim token: a timer nobody holds a claim on cannot be
/// retired or renewed by presenting no token.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Saga")]
public sealed class SagaTimeoutScopeEngineShould
{
	private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
	private readonly SagaTimeoutScopeEngine _engine = new("test", TimeSpan.FromMinutes(2));

	[Fact]
	public void RefuseToRetireOrRenewAnUnclaimedTimer_WhenNoTokenIsPresented()
	{
		var (scope, timeout) = ScopeWithOneDueTimer();

		SagaTimeoutScopeEngine.Retire(scope, new ClaimedSagaTimeout(timeout, null!)).ShouldBeFalse();
		_engine.Renew(scope, new ClaimedSagaTimeout(timeout, null!), Now).ShouldBeFalse();
		scope.Timers.ShouldContainKey(timeout.TimeoutId);
	}

	[Fact]
	public void RetireTheTimer_WhenTheCurrentClaimTokenIsPresented()
	{
		var (scope, _) = ScopeWithOneDueTimer();
		var claim = _engine.Claim(scope, Now, Now, 1).ShouldHaveSingleItem();

		_engine.Renew(scope, claim, Now).ShouldBeTrue();
		SagaTimeoutScopeEngine.Retire(scope, claim).ShouldBeTrue();
		scope.Timers.ShouldBeEmpty();
	}

	private (SagaTimeoutScopeDocument Scope, SagaTimeout Timeout) ScopeWithOneDueTimer()
	{
		var sagaId = Guid.NewGuid().ToString();
		var scope = SagaTimeoutScopeEngine.NewScope("tenant", SagaTimeoutScopeEngine.SagaKey(sagaId));
		var timeout = new SagaTimeout("t1", sagaId, "Saga", "Timeout", [1], Now.AddMinutes(-1), Now.AddMinutes(-2));
		_engine.Schedule(scope, timeout);
		return (scope, timeout);
	}
}
