// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Abstractions.Tests.ContextValues;

/// <summary>
/// No value that makes up a tenant identity may carry leading or trailing whitespace: every entry point
/// that authors one refuses it, and none trims it.
/// </summary>
/// <remarks>
/// Trimming would hand back the identifier of a different tenant with no diagnostic, silently merging two
/// callers' tenants. The read-back conversions stay total, because a row that already exists must remain
/// readable; those are the liveness arms below.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Abstractions")]
public sealed class ATenantDoorRefusesAPaddedIdentifierShould
{
	public static TheoryData<string> Padded => new() { "acme ", " acme", "acme\t", "\tacme", " acme " };

	[Theory]
	[MemberData(nameof(Padded))]
	public void ReportAPaddedIdentifierThroughTheSharedCheck(string value)
	{
		TenantId.HasSurroundingWhitespace(value).ShouldBeTrue();

		var failure = Should.Throw<ArgumentException>(() => TenantId.ThrowIfSurroundingWhitespace(value, "tenant"));
		failure.ParamName.ShouldBe("tenant");
		failure.Message.ShouldContain("refused rather than trimmed");
	}

	[Theory]
	[InlineData("acme")]
	[InlineData("acme corp")]
	[InlineData("a")]
	[InlineData("__untenanted__")]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void PassAWellFormedOrAbsentIdentifierThroughTheSharedCheck(string? value)
	{
		// LIVENESS. An absent or blank value is not an identifier at all; each door judges it by its own
		// missing-tenant rule, so the shared check must not pre-empt that.
		TenantId.HasSurroundingWhitespace(value).ShouldBeFalse();
		Should.NotThrow(() => TenantId.ThrowIfSurroundingWhitespace(value, "tenant"));
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedIdentifierAtTheScopeFactory(string value)
	{
		var failure = Should.Throw<ArgumentException>(() => TenantScope.Scoped(value));

		failure.ParamName.ShouldBe("tenantId");
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedIdentifierAtTheKeyedPartitionFactory(string value)
	{
		var failure = Should.Throw<ArgumentException>(() => KeyedTenantPartition.Scoped(value));

		failure.ParamName.ShouldBe("tenantId");
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedIdentifierResolvedFromAContext(string value)
	{
		// A custom context is the route by which a padded identifier reaches a store without passing the
		// ambient holder, so the conversion is the door for every implementation of the interface.
		var context = new FixedContext(value);

		_ = Should.Throw<ArgumentException>(() => TenantScope.FromContext(context));
		_ = Should.Throw<ArgumentException>(() => KeyedTenantPartition.FromContext(context));
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void RefuseAPaddedIdentifierWhenEstablishingTheAmbientTenant(string value)
	{
		var before = TenantContextHolder.Current;

		var failure = Should.Throw<ArgumentException>(() => TenantContextHolder.BeginScope(value));

		failure.ParamName.ShouldBe("tenantId");
		TenantContextHolder.Current.ShouldBe(before, "a refused identifier must not become ambient");
	}

	[Fact]
	public void StillEstablishAnOrdinaryBlankAndReservedAmbientTenant()
	{
		// LIVENESS. An ordinary identifier; the blank value, which is the untenanted partition; and the
		// reserved sentinel, which a store hands straight back on read.
		using (TenantContextHolder.BeginScope("acme"))
		{
			TenantContextHolder.Current.ShouldBe("acme");
			TenantScope.FromContext(TenantContextHolder.AmbientContext).TenantId.ShouldBe("acme");
		}

		using (TenantContextHolder.BeginScope("  "))
		{
			TenantContextHolder.AmbientContext.TenantId.ShouldBe(TenantScope.UntenantedSentinel);
		}

		using (TenantContextHolder.BeginScope(TenantScope.UntenantedSentinel))
		{
			TenantScope.FromContext(TenantContextHolder.AmbientContext).ShouldBe(TenantScope.Untenanted);
		}

		using (TenantContextHolder.BeginScope(null))
		{
			TenantContextHolder.Current.ShouldBeNull();
		}
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void KeepAStoredPaddedRowReadable(string stored)
	{
		// LIVENESS, and the one that protects existing data: a row written under a padded identifier
		// before the refusal existed must still be read back, bound to its exact stored value.
		var partition = KeyedTenantPartition.FromStoredValue(stored);

		partition.TenantId.ShouldBe(stored);
		partition.IsRealTenant.ShouldBeTrue();
		KeyedTenantPartition.ToSignedTenantId(stored).ShouldBe(stored);
	}

	[Theory]
	[MemberData(nameof(Padded))]
	public void ReestablishAStoredPaddedTenantWithoutThrowing(string stored)
	{
		// The drains, timers and replays re-establish the tenant of a row that already exists. That must
		// not throw on the row's own term -- and it launders nothing: a store resolving its partition from
		// the ambient context still refuses at its own conversion.
		using (TenantContextHolder.BeginStoredScope(stored))
		{
			TenantContextHolder.Current.ShouldBe(stored);
			_ = Should.Throw<ArgumentException>(() => TenantScope.FromContext(TenantContextHolder.AmbientContext));
		}
	}

	private sealed class FixedContext(string? tenantId) : ITenantContext
	{
		public string? TenantId => tenantId;

		public bool HasTenant => !string.IsNullOrWhiteSpace(tenantId);
	}
}
