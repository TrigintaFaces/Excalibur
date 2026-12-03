// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.A3;
using Excalibur.A3.Audit;
using Excalibur.A3.Authorization;

using Microsoft.AspNetCore.Authorization;

namespace Excalibur.Tests.A3.Authorization;

/// <summary>
/// Binds the property that makes <see cref="A3AuthorizationMiddleware"/> safe to share: one instance,
/// many callers.
/// </summary>
/// <remarks>
/// <para>
/// A middleware instance is built once and lives for the process. <c>DispatchMiddlewareInvoker</c>
/// materialises the whole set with a single <c>GetServices&lt;IDispatchMiddleware&gt;()</c> against the
/// root provider in its constructor, and the invoker itself is a singleton, so the array is built once
/// no matter what lifetime a middleware's descriptor declares. Anything a middleware holds in a field
/// is therefore held for every message the process ever handles.
/// </para>
/// <para>
/// These tests drive one instance across two request scopes carrying two different callers. They fail
/// if the middleware ever goes back to holding the access token: the second caller would be authorized
/// as the first.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "A3")]
[Trait("Feature", "Authorization")]
public sealed class AuthorizationMiddlewareRequestScopeShould : IDisposable
{
	private readonly IDispatchAuthorizationService _authorization = A.Fake<IDispatchAuthorizationService>();
	private readonly List<string> _authorizedLogins = [];
	private readonly ServiceProvider _serviceProvider;
	private readonly A3AuthorizationMiddleware _sut;
	private int _tokensIssued;

	public AuthorizationMiddlewareRequestScopeShould()
	{
		A.CallTo(() => _authorization.AuthorizeAsync(
				A<ClaimsPrincipal>.Ignored,
				A<string>.Ignored,
				A<IAuthorizationRequirement[]>.Ignored))
			.Invokes((ClaimsPrincipal principal, object _, IAuthorizationRequirement[] _) =>
				_authorizedLogins.Add(principal.Identity?.Name ?? "<none>"))
			.Returns(Excalibur.Dispatch.AuthorizationResult.Success());

		var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

		// A distinct caller per scope: the identity a correctly-scoped host would supply per request.
		_ = services.AddScoped(_ =>
		{
			var login = $"caller-{Interlocked.Increment(ref _tokensIssued)}";
			var token = A.Fake<IAccessToken>();
			A.CallTo(() => token.Claims).Returns([new Claim(ClaimTypes.Name, login)]);
			A.CallTo(() => token.Login).Returns(login);
			A.CallTo(() => token.IsAuthenticated()).Returns(true);
			return token;
		});

		// The middleware resolves the IDENTITY contract, which is all it reads. The same fake serves both
		// registrations because IAccessToken derives from it -- so this arm still exercises one caller per
		// scope and would still fail if the middleware cached an identity across scopes.
		_ = services.AddScoped<Excalibur.A3.Authentication.IAuthenticationToken>(sp =>
			sp.GetRequiredService<IAccessToken>());

		_serviceProvider = services.BuildServiceProvider();

		// Built once, from the root, exactly as the invoker builds it.
		_sut = new A3AuthorizationMiddleware(
			_authorization,
			new AttributeAuthorizationCache(),
			new ConditionExpressionEvaluator(),
			NullLogger<A3AuthorizationMiddleware>.Instance);
	}

	public void Dispose() => _serviceProvider.Dispose();

	[Fact]
	public async Task AuthorizeEachRequestAsItsOwnCaller()
	{
		// Arrange & Act - one middleware instance, two request scopes, two callers.
		await DispatchInNewScopeAsync();
		await DispatchInNewScopeAsync();

		// Assert - the second request must not be authorized as the first caller.
		_authorizedLogins.ShouldBe(["caller-1", "caller-2"]);
	}

	[Fact]
	public async Task DenyWhenNoRequestScopeCarriesTheCaller()
	{
		// Arrange - the root provider is not a request scope. Resolving the caller's token from it would
		// cache one identity for the lifetime of the container, so there is no identity to authorize.
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.RequestServices).Returns(_serviceProvider);
		var reached = false;

		// Act
		var result = await _sut.InvokeAsync(
			new ScopeProbeMessage(),
			context,
			(_, _, _) =>
			{
				reached = true;
				return ValueTask.FromResult(A.Fake<IMessageResult>());
			},
			CancellationToken.None);

		// Assert - fails closed, and the handler never runs.
		result.Succeeded.ShouldBeFalse();
		reached.ShouldBeFalse();
		_authorizedLogins.ShouldBeEmpty();
	}

	/// <summary>
	/// The audit composition must leave exactly one <c>AuditMiddleware</c> descriptor, contributed by the
	/// call that also registers the scoped <c>IActivityContext</c> it resolves. A second descriptor at
	/// another lifetime is de-duplicated by implementation type, so which one survives is decided by call
	/// order rather than by either registration.
	/// </summary>
	/// <remarks>
	/// RE-POINTED, not weakened: the assertion below is unchanged, and it still detects the duplicate-
	/// descriptor defect it was written for. What moved is the composition under test. Authorization no
	/// longer registers audit — that coupling made an opt-in feature a prerequisite of authorization — so
	/// asking <c>AddExcaliburA3</c> for an audit descriptor now asks a question it is not the answer to,
	/// and an arm that reads zero would report the coupling's removal as the duplicate defect returning.
	/// </remarks>
	[Fact]
	public async Task RegisterAuditMiddlewareExactlyOnceAlongsideItsContext()
	{
		// Arrange
		var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

		// Act
		_ = services.AddExcaliburAudit();

		// Assert -- keyed on the PROPERTY, not the descriptor shape. The registration is a factory now,
		// so ImplementationType is null; the previous shape-keyed query returned zero for a middleware
		// that is registered exactly once and resolves correctly.
		var auditDescriptors = services
			.Where(d => d.ServiceType == typeof(IDispatchMiddleware))
			.ToList();

		auditDescriptors.Count.ShouldBe(1);
		auditDescriptors[0].Lifetime.ShouldBe(ServiceLifetime.Scoped);

		// And it really is the audit middleware, resolved rather than inferred -- otherwise this arm
		// would pass for any single IDispatchMiddleware the extension happened to leave behind.
		_ = services.AddLogging();
		_ = services.AddSingleton(A.Fake<IAuditMessagePublisher>());

		// Async disposal: DefaultOutboxDispatcher is IAsyncDisposable-only and a synchronous using
		// throws at teardown after the assertion has already succeeded.
		await using var provider = services.BuildServiceProvider();
		await using var scope = provider.CreateAsyncScope();
		scope.ServiceProvider.GetServices<IDispatchMiddleware>()
			.OfType<AuditMiddleware>()
			.Count()
			.ShouldBe(1);
	}

	/// <summary>
	/// A real request scope that carries NO identity source must produce the clean denial this middleware
	/// already has text for -- not a fault.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>This reproduces a host the registration permits.</b> <c>AddExcaliburA3</c> registers
	/// <c>IAccessToken</c> to the concrete <c>AccessToken</c>, whose constructor requires an
	/// <c>IAuthenticationToken</c> -- and the only registration of that contract anywhere ships in the
	/// ASP.NET Core package. So a worker, function or edge host that wires A3 and has no HTTP identity
	/// source is in exactly this state, with a genuine scope and nothing to identify the caller.
	/// </para>
	/// <para>
	/// <b>What the middleware does with it is the defect.</b> A registered service whose DEPENDENCY
	/// cannot be resolved makes <c>GetService</c> THROW rather than return <see langword="null" />, so the
	/// <c>is null</c> fail-closed branch -- whose own message says "Authorization requires a request scope
	/// carrying the caller's identity" -- cannot be reached by a missing identity. The exception escapes
	/// instead: this middleware contains no try/catch at all. The same condition over HTTP is caught by
	/// the grant handlers and denied cleanly, so one input produced two outcomes decided only by path.
	/// </para>
	/// <para>
	/// <b>The fix this arm pins is structural, not a catch.</b> The middleware reads exactly three members
	/// off the token -- Claims, Login, IsAuthenticated -- all of them identity, none of them a grant. Once
	/// it asks the container for the identity contract it actually reads, the lookup is a single
	/// registration test: absent returns null, the branch fires, and no authorization policy is resolved
	/// on the dispatch path at all. Classifying the exception instead would make an authorization decision
	/// depend on catching the right type, and a catch wide enough for a missing identity also swallows a
	/// transient grant-store outage -- turning a fault we must see into a denial.
	/// </para>
	/// <para>
	/// <b>Mutant that reddens this arm:</b> delete the <c>is null</c> branch. Its liveness partner is
	/// <c>AuthorizeEachRequestAsItsOwnCaller</c>, without which a middleware that denied everything would
	/// satisfy this one.
	/// </para>
	/// </remarks>
	/// <returns>The arm.</returns>
	[Fact]
	public async Task DenyRatherThanFaultWhenTheScopeCarriesNoIdentitySource()
	{
		// Arrange -- the real registration chain, with no identity source, exactly as a non-HTTP host
		// that called the A3 registration would have it.
		var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
		_ = services.AddScoped<IAccessToken, AccessToken>();
		await using var provider = services.BuildServiceProvider();
		using var scope = provider.CreateScope();

		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.RequestServices).Returns(scope.ServiceProvider);
		var reached = false;

		// Act -- must not throw.
		var result = await _sut.InvokeAsync(
			new ScopeProbeMessage(),
			context,
			(_, _, _) =>
			{
				reached = true;
				return ValueTask.FromResult(A.Fake<IMessageResult>());
			},
			CancellationToken.None);

		// Assert -- a denial, and the handler never runs.
		result.Succeeded.ShouldBeFalse(
			"a caller whose identity cannot be established is not authorized. Faulting instead denies the "
			+ "message too, but it reports a server error where the honest answer is 'unauthorized' -- and "
			+ "a fault may be retried by dispatch infrastructure, where a denial is terminal.");

		reached.ShouldBeFalse(
			"the handler must not run for an unidentified caller. This is the liveness half's mirror: if "
			+ "this passed while the handler ran, the denial would be cosmetic.");
	}

	private async Task DispatchInNewScopeAsync()
	{
		using var scope = _serviceProvider.CreateScope();
		var context = A.Fake<IMessageContext>();
		A.CallTo(() => context.RequestServices).Returns(scope.ServiceProvider);

		_ = await _sut.InvokeAsync(
			new ScopeProbeMessage(),
			context,
			(_, _, _) => ValueTask.FromResult(A.Fake<IMessageResult>()),
			CancellationToken.None);
	}

	private sealed class ScopeProbeMessage : IDispatchMessage, IRequireAuthorization
	{
		public Guid MessageId { get; } = Guid.NewGuid();

		public string ActivityName => "ScopeProbe";
	}
}
