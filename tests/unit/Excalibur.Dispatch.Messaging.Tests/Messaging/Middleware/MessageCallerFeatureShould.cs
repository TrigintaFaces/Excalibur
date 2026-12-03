// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Security.Claims;

using Excalibur.Dispatch;
using Excalibur.Dispatch.Features;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.Middleware;
using Excalibur.Dispatch.Middleware.Auth;
using Excalibur.Dispatch.Middleware.Batch;
using Excalibur.Dispatch.Options.Middleware;
using Excalibur.Dispatch.Telemetry;
using Excalibur.Dispatch.Threading;

using Microsoft.Extensions.Logging.Abstractions;

using MessageResult = Excalibur.Dispatch.MessageResult;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Tests.Messaging.Middleware;

/// <summary>
/// The caller an entry point states for an invocation: who carries it, who must not, and how the authorization
/// and tenant stages read it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MessageCallerFeatureShould
{
	private static ClaimsPrincipal User(string subject, string? tenant = null)
	{
		var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, subject) };
		if (tenant is not null)
		{
			claims.Add(new Claim("tenant_id", tenant));
		}

		return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "test"));
	}

	private static DispatchRequestDelegate Next(Action? reached = null) => (_, _, _) =>
	{
		reached?.Invoke();
		return new ValueTask<IMessageResult>(MessageResult.Success());
	};

	// ---- the feature and its carriers ------------------------------------------------------------------------

	[Fact]
	public void Return_the_caller_only_from_the_context_it_was_stated_on()
	{
		var source = new MessageContext();
		source.SetCaller(User("alice"), "acme");

		var transplanted = new MessageContext();
		foreach (var entry in source.Features)
		{
			transplanted.Features[entry.Key] = entry.Value;
		}

		source.GetCaller().ShouldNotBeNull().FindFirst(ClaimTypes.NameIdentifier)!.Value.ShouldBe("alice");
		transplanted.GetCaller().ShouldBeNull();
		new MessageContext().GetCaller().ShouldBeNull();
	}

	[Fact]
	public void Carry_the_caller_to_a_child_context_as_an_instance_bound_to_the_child()
	{
		var parent = new MessageContext();
		parent.SetCaller(User("alice"), "acme");

		var child = parent.CreateChildContext();

		child.GetCaller().ShouldBeSameAs(parent.GetCaller());
		child.GetCallerFeature().ShouldNotBeNull().TenantId.ShouldBe("acme");
		child.GetCallerFeature().ShouldNotBeSameAs(parent.GetCallerFeature());
		child.CreateChildContext().GetCaller().ShouldBeSameAs(parent.GetCaller());
	}

	[Fact]
	public void Not_give_a_child_a_caller_its_parent_does_not_have()
	{
		new MessageContext().CreateChildContext().GetCaller().ShouldBeNull();
	}

	[Fact]
	public void Not_keep_the_caller_on_a_context_that_is_reset_for_reuse()
	{
		var pooled = new MessageContext();
		pooled.SetCaller(User("alice"), "acme");

		pooled.Reset();

		pooled.GetCaller().ShouldBeNull();
	}

	[Fact]
	public void Not_let_a_batch_take_the_caller_of_its_first_message()
	{
		var first = new MessageContext();
		first.SetCaller(User("alice"), null);
		var second = new MessageContext();
		second.SetCaller(User("bob"), null);

		var bulk = new BulkContext([first, second]);

		bulk.GetCaller().ShouldBeNull();
		bulk.Features.Values.ShouldNotContain(static value => value is MessageCallerFeature);

		// The other features still travel.
		first.GetOrCreateIdentityFeature().UserId = "telemetry";
		new BulkContext([first, second]).GetUserId().ShouldBe("telemetry");
	}

	[Fact]
	public void Carry_the_caller_into_a_background_snapshot_as_a_copy_the_snapshot_owns()
	{
		var source = new MessageContext();
		source.SetCaller(User("alice", "acme"), "acme");

		var snapshot = BackgroundContextSnapshot.Capture(new Sample(), source);

		var carried = snapshot.GetCaller().ShouldNotBeNull();
		carried.ShouldNotBeSameAs(source.GetCaller());
		carried.FindFirst(ClaimTypes.NameIdentifier)!.Value.ShouldBe("alice");
		carried.Identity!.IsAuthenticated.ShouldBeTrue();
		snapshot.GetCallerFeature()!.TenantId.ShouldBe("acme");
	}

	// ---- core authorization ----------------------------------------------------------------------------------

	[Fact]
	public async Task Authorize_the_stated_caller()
	{
		var service = new RecordingAuthorization();
		var context = new MessageContext();
		context.SetCaller(User("alice"), null);
		var reached = false;

		_ = await Authorization(service).InvokeAsync(new Sample(), context, Next(() => reached = true), CancellationToken.None);

		reached.ShouldBeTrue();
		service.Subjects.ShouldBe(["alice"]);
	}

	[Fact]
	public async Task Authorize_the_stated_caller_over_a_principal_in_the_items_bag_that_names_the_same_subject()
	{
		var service = new RecordingAuthorization();
		var context = new MessageContext();
		var caller = User("alice");
		context.SetCaller(caller, null);
		context.SetItem("Principal", User("alice"));

		_ = await Authorization(service).InvokeAsync(new Sample(), context, Next(), CancellationToken.None);

		service.Principals.ShouldHaveSingleItem().ShouldBeSameAs(caller);
	}

	[Theory]
	[InlineData("bob")]
	[InlineData("ALICE")]
	public async Task Refuse_when_an_authenticated_principal_names_a_different_subject_than_the_stated_caller(string other)
	{
		var service = new RecordingAuthorization();
		var context = new MessageContext();
		context.SetCaller(User("alice"), null);
		context.SetItem("Principal", User(other));
		var reached = false;

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
			await Authorization(service).InvokeAsync(new Sample(), context, Next(() => reached = true), CancellationToken.None));

		reached.ShouldBeFalse();
		service.Subjects.ShouldBeEmpty();
	}

	[Fact]
	public async Task Refuse_when_an_authenticated_principal_names_no_subject_at_all()
	{
		var context = new MessageContext();
		context.SetCaller(User("alice"), null);
		context.SetItem("Principal", new ClaimsPrincipal(new ClaimsIdentity([], authenticationType: "test")));

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
			await Authorization(new RecordingAuthorization()).InvokeAsync(new Sample(), context, Next(), CancellationToken.None));
	}

	[Fact]
	public async Task Deny_a_stated_caller_that_is_not_authenticated_even_when_the_items_bag_has_none()
	{
		var service = new RecordingAuthorization();
		var context = new MessageContext();
		context.SetCaller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")])), null);

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
			await Authorization(service).InvokeAsync(new Sample(), context, Next(), CancellationToken.None));

		service.Subjects.ShouldBeEmpty();
	}

	[Fact]
	public async Task Not_write_the_caller_feature_for_a_message_that_arrived_without_one()
	{
		var context = new MessageContext();
		context.SetItem("Principal", User("alice"));

		_ = await Authorization(new RecordingAuthorization()).InvokeAsync(new Sample(), context, Next(), CancellationToken.None);

		context.GetCaller().ShouldBeNull();
	}

	[Fact]
	public void Answer_the_type_level_question_the_same_way_as_the_path()
	{
		AuthorizationMiddleware.DeniesUnauthenticatedCaller(typeof(Sample), new AuthorizationOptions()).ShouldBeTrue();
		AuthorizationMiddleware.DeniesUnauthenticatedCaller(typeof(Sample), new AuthorizationOptions { Enabled = false }).ShouldBeFalse();
		AuthorizationMiddleware.DeniesUnauthenticatedCaller(typeof(Sample), new AuthorizationOptions { AllowAnonymousAccess = true }).ShouldBeFalse();
		AuthorizationMiddleware.DeniesUnauthenticatedCaller(typeof(Sample), new AuthorizationOptions { BypassAuthorizationForTypes = [nameof(Sample)] }).ShouldBeFalse();
		AuthorizationMiddleware.DeniesUnauthenticatedCaller(typeof(OpenAction), new AuthorizationOptions()).ShouldBeFalse();
	}

	// ---- tenant ----------------------------------------------------------------------------------------------

	[Fact]
	public async Task Take_the_tenant_from_the_stated_caller()
	{
		var context = new MessageContext();
		context.SetCaller(User("alice"), "acme");

		_ = await Tenancy().InvokeAsync(new Sample(), context, Next(), CancellationToken.None);

		context.GetTenantId().ShouldBe("acme");
	}

	[Fact]
	public async Task Refuse_a_header_tenant_that_disagrees_with_the_stated_callers_tenant()
	{
		var context = new MessageContext();
		context.SetCaller(User("alice"), "acme");
		context.SetItem("X-Tenant-ID", "globex");
		var reached = false;

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
			await Tenancy().InvokeAsync(new Sample(), context, Next(() => reached = true), CancellationToken.None));

		reached.ShouldBeFalse();
	}

	[Fact]
	public async Task Refuse_a_stated_tenant_that_disagrees_with_the_stated_callers_own_tenant_claim()
	{
		var context = new MessageContext();
		context.SetCaller(User("alice", tenant: "globex"), "acme");

		_ = await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
			await Tenancy().InvokeAsync(new Sample(), context, Next(), CancellationToken.None));
	}

	[Fact]
	public async Task Bind_the_tenant_claim_check_to_the_stated_caller_and_not_to_the_items_bag()
	{
		var context = new MessageContext();
		context.SetCaller(User("alice", tenant: "acme"), null);
		context.SetItem("Principal", User("mallory", tenant: "globex"));

		_ = await Tenancy().InvokeAsync(new Sample(), context, Next(), CancellationToken.None);

		context.GetTenantId().ShouldBe("acme");
	}

	[Fact]
	public void Not_rebind_the_tenant_to_a_later_principals_claim_when_a_caller_was_stated()
	{
		var context = new MessageContext();
		context.SetCaller(User("alice"), "acme");
		context.GetOrCreateIdentityFeature().TenantId = "acme";
		context.SetItem(TenantClaimBinding.DefaultedTenantItem, string.Empty);

		TenantClaimBinding.BindAfterAuthentication(context, User("mallory", tenant: "globex")).ShouldBeNull();

		context.GetTenantId().ShouldBe("acme");
	}

	[Fact]
	public async Task Keep_resolving_the_tenant_as_before_when_no_caller_was_stated()
	{
		var context = new MessageContext();
		context.SetItem("Principal", User("alice", tenant: "acme"));

		_ = await Tenancy().InvokeAsync(new Sample(), context, Next(), CancellationToken.None);

		context.GetTenantId().ShouldBe("acme");
	}

	private static AuthorizationMiddleware Authorization(IAuthorizationService service) => new(
		MsOptions.Create(new AuthorizationOptions()),
		service,
		NullTelemetrySanitizer.Instance,
		NullLoggerFactory.Instance.CreateLogger<AuthorizationMiddleware>());

	private static TenantIdentityMiddleware Tenancy() => new(
		MsOptions.Create(new TenantIdentityOptions()),
		MsOptions.Create(new TenantContextOptions()),
		NullTelemetrySanitizer.Instance,
		NullLoggerFactory.Instance.CreateLogger<TenantIdentityMiddleware>());

	private sealed record Sample : IDispatchAction;

	[AllowAnonymous]
	private sealed record OpenAction : IDispatchAction;

	private sealed class RecordingAuthorization : IAuthorizationService
	{
		public List<ClaimsPrincipal> Principals { get; } = [];

		public IEnumerable<string?> Subjects => Principals.Select(static p => p.FindFirst(ClaimTypes.NameIdentifier)?.Value);

		public Task<Excalibur.Dispatch.Middleware.Auth.AuthorizationResult> AuthorizeAsync(
			IDispatchMessage message, IMessageContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
		{
			Principals.Add(principal);
			return Task.FromResult(Excalibur.Dispatch.Middleware.Auth.AuthorizationResult.Success());
		}
	}
}
