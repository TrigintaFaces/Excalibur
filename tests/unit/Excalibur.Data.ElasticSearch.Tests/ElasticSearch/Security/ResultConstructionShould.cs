// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Reflection;

using Excalibur.Data.ElasticSearch.Security;

namespace Excalibur.Data.Tests.ElasticSearch.Security;

/// <summary>
/// A result that can report success beside an error, or "valid" beside a count of corrupted events,
/// cannot be trusted by the code that reads it. The rotation results may only be produced through their
/// named factories, and the integrity results derive their verdict from what was counted.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Component", "Data")]
public sealed class ResultConstructionShould
{
	/// <summary>
	/// The compile-time half for the rotation results: no public constructor and no public setter.
	/// </summary>
	[Theory]
	[InlineData(typeof(AuthenticationRotationResult))]
	[InlineData(typeof(EncryptionKeyRotationResult))]
	public void Offer_no_public_constructor_and_no_public_setter(Type resultType)
	{
		PublicConstructionPaths(resultType).ShouldBeEmpty();
	}

	/// <summary>
	/// The compile-time half for the integrity results: validity is not something a caller can state.
	/// No constructor takes a flag and the property has no setter, so it can only be derived.
	/// </summary>
	[Theory]
	[InlineData(typeof(AuditIntegrityResult))]
	[InlineData(typeof(AuditLogIntegrityResult))]
	public void Not_let_a_caller_state_validity(Type resultType)
	{
		var flagParameters = resultType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
			.SelectMany(static c => c.GetParameters())
			.Where(static p => p.ParameterType == typeof(bool))
			.Select(static p => p.Name);

		flagParameters.ShouldBeEmpty();
		resultType.GetProperty("IsValid")!.SetMethod.ShouldBeNull();
	}

	/// <summary>
	/// The control for both arms above: the same probes must report a type that is openly constructible
	/// and takes its verdict as an argument.
	/// </summary>
	[Fact]
	public void Report_an_openly_constructible_type_when_given_one()
	{
		PublicConstructionPaths(typeof(OpenlyConstructible)).ShouldBe(
			["Void .ctor(Boolean)", "Message.set"], ignoreOrder: true);
	}

	[Fact]
	public void Produce_a_rotation_success_that_carries_no_failure()
	{
		var due = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

		var credentials = AuthenticationRotationResult.CreateSuccess("rotated", due);
		var key = EncryptionKeyRotationResult.CreateSuccess(default, "v2", "v1", affectedDocumentCount: 7);

		credentials.Success.ShouldBeTrue();
		credentials.Message.ShouldBe("rotated");
		credentials.NextRotationDue.ShouldBe(due);
		key.Success.ShouldBeTrue();
		key.ErrorMessage.ShouldBeNull();
		key.NewKeyVersion.ShouldBe("v2");
		key.PreviousKeyVersion.ShouldBe("v1");
		key.AffectedDocumentCount.ShouldBe(7);
	}

	[Fact]
	public void Produce_a_rotation_failure_that_says_why_and_claims_nothing_else()
	{
		var credentials = AuthenticationRotationResult.Failure("timed out");
		var key = EncryptionKeyRotationResult.CreateFailure(default, "key store unreachable");

		credentials.Success.ShouldBeFalse();
		credentials.Message.ShouldBe("timed out");
		credentials.NextRotationDue.ShouldBeNull();
		key.Success.ShouldBeFalse();
		key.ErrorMessage.ShouldBe("key store unreachable");
		key.NewKeyVersion.ShouldBeNull();
		key.PreviousKeyVersion.ShouldBeNull();
		key.AffectedDocumentCount.ShouldBe(0);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void Refuse_a_rotation_failure_with_no_reason(string? reason)
	{
		Should.Throw<ArgumentException>(() => AuthenticationRotationResult.Failure(reason!));
		Should.Throw<ArgumentException>(() => EncryptionKeyRotationResult.CreateFailure(default, reason!));
	}

	[Fact]
	public void Read_an_integrity_result_as_valid_only_when_nothing_was_found_wrong()
	{
		new AuditIntegrityResult(Guid.NewGuid(), totalEventsValidated: 10, corruptedEvents: 0).IsValid.ShouldBeTrue();
		new AuditLogIntegrityResult(totalEvents: 10, corruptedEvents: 0, "ok").IsValid.ShouldBeTrue();

		// The liveness half of the arm below: zero events examined is still not a corruption.
		new AuditIntegrityResult(Guid.NewGuid(), 0, 0).IsValid.ShouldBeTrue();
	}

	[Fact]
	public void Read_an_integrity_result_as_invalid_when_anything_was_found_wrong()
	{
		new AuditIntegrityResult(Guid.NewGuid(), 10, corruptedEvents: 1).IsValid.ShouldBeFalse();
		new AuditLogIntegrityResult(10, corruptedEvents: 1, "1 corrupted").IsValid.ShouldBeFalse();

		// A validation that reported an error has not established that the log is intact.
		new AuditIntegrityResult(Guid.NewGuid(), 10, 0) { Errors = ["index unreachable"] }.IsValid.ShouldBeFalse();

		// A listed corrupted event outranks a count that says there were none.
		new AuditIntegrityResult(Guid.NewGuid(), 10, 0) { CorruptedEventIds = ["evt-3"] }.IsValid.ShouldBeFalse();
	}

	[Fact]
	public void Refuse_integrity_counts_that_cannot_be_true()
	{
		Should.Throw<ArgumentOutOfRangeException>(() => new AuditIntegrityResult(Guid.NewGuid(), -1, 0));
		Should.Throw<ArgumentOutOfRangeException>(() => new AuditIntegrityResult(Guid.NewGuid(), 1, -1));
		Should.Throw<ArgumentOutOfRangeException>(() => new AuditIntegrityResult(Guid.NewGuid(), 1, 2));
		Should.Throw<ArgumentOutOfRangeException>(() => new AuditLogIntegrityResult(-1, 0, "x"));
		Should.Throw<ArgumentOutOfRangeException>(() => new AuditLogIntegrityResult(1, -1, "x"));
		Should.Throw<ArgumentOutOfRangeException>(() => new AuditLogIntegrityResult(1, 2, "x"));
	}

	private static string[] PublicConstructionPaths(Type type) =>
	[
		.. type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Select(static c => c.ToString()!),
		.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
			.Where(static p => p.SetMethod is { IsPublic: true })
			.Select(static p => p.Name + ".set"),
	];

	private sealed class OpenlyConstructible(bool success)
	{
		public bool Success { get; } = success;

		public string? Message { get; init; }
	}
}
