// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.CloudNative;

namespace Excalibur.Data.Tests.CloudNative;

/// <summary>
/// The invariant that makes a start position safe: a kind and the value it needs are one value, so a kind
/// without its companion is not a state this type can hold.
/// </summary>
/// <remarks>
/// <para>
/// These arms exist because of a measured defect, not a style preference. The superseded shape was an enum
/// plus two independently-assignable companions, so <c>{ StartPosition = FromContinuationToken }</c> with no
/// token was constructible, and four providers reinterpreted that state as "start at now" through a total
/// switch's fallthrough arm — skipping, silently and unrecoverably, everything written while the consumer
/// was down. The companion cannot go missing here, so there is nothing for a provider to reinterpret.
/// </para>
/// <para>
/// SAFETY arms assert a state is unreachable or refused. The LIVENESS arms beneath them assert the legal
/// states still work, because "refuses an invalid position" is satisfied by a type that refuses everything.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait(TraitNames.Component, TestComponents.Core)]
public sealed class ChangeFeedPositionShould
{
	// ─── SAFETY ─────────────────────────────────────────────────────────────

	/// <summary>
	/// SAFETY. A continuation position cannot be built without a token, so a resume whose token went
	/// missing fails on the caller's own line instead of becoming a silent "start at now" inside a provider.
	/// </summary>
	/// <remarks>
	/// RED-detects dropping the guard from <see cref="ChangeFeedPosition.FromContinuation"/>. Verified by
	/// removing the <c>ArgumentException.ThrowIfNullOrWhiteSpace</c> call: this arm fails on all three cases.
	/// </remarks>
	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	public void RefuseAContinuationPositionWithNoUsableToken(string? token)
	{
		var thrown = Should.Throw<ArgumentException>(() => ChangeFeedPosition.FromContinuation(token!));

		thrown.ParamName.ShouldBe(
			"continuationToken",
			"the consumer has to be told WHICH argument was unusable; this throws on their line, not ours.");
	}

	/// <summary>
	/// SAFETY. <c>default</c> is the position that cannot lose data.
	/// </summary>
	/// <remarks>
	/// <para>
	/// This is the arm that protects every hand-written and every faked <see cref="IChangeFeedOptions"/>.
	/// Such an implementation returns <c>default</c> for this member with no factory having run, so whatever
	/// <c>default</c> means is what an unconfigured consumer gets. It must be the start that delivers
	/// history rather than the one that skips it.
	/// </para>
	/// <para>
	/// RED-detects renumbering <see cref="ChangeFeedPositionKind"/> so that something other than
	/// <see cref="ChangeFeedPositionKind.Beginning"/> sits at zero. Verified by moving <c>Now</c> to 0.
	/// </para>
	/// </remarks>
	[Fact]
	public void TreatTheDefaultAsBeginning()
	{
		default(ChangeFeedPosition).Kind.ShouldBe(ChangeFeedPositionKind.Beginning);
		default(ChangeFeedPosition).ShouldBe(ChangeFeedPosition.Beginning);

		// The laziest path through the options type must agree, or the guarantee holds only for callers
		// who went out of their way.
		new ChangeFeedOptions().Position.Kind.ShouldBe(ChangeFeedPositionKind.Beginning);
	}

	/// <summary>
	/// SAFETY. Every position carries exactly the companion its kind requires, and no other.
	/// </summary>
	/// <remarks>
	/// Enumerates every legal construction rather than sampling, so a kind added without a factory — or a
	/// factory that forgets to set its companion — reddens here. RED-detects
	/// <see cref="ChangeFeedPosition.FromTimestamp"/> failing to store its instant.
	/// </remarks>
	[Fact]
	public void CarryExactlyTheCompanionItsKindRequires()
	{
		var at = DateTimeOffset.UtcNow.AddHours(-3);

		var positions = new (ChangeFeedPosition Position, ChangeFeedPositionKind Kind, bool WantsTimestamp, bool WantsToken)[]
		{
			(ChangeFeedPosition.Beginning, ChangeFeedPositionKind.Beginning, false, false),
			(ChangeFeedPosition.Now, ChangeFeedPositionKind.Now, false, false),
			(ChangeFeedPosition.FromTimestamp(at), ChangeFeedPositionKind.Timestamp, true, false),
			(ChangeFeedPosition.FromContinuation("tok"), ChangeFeedPositionKind.Continuation, false, true),
		};

		positions.Length.ShouldBe(
			Enum.GetValues<ChangeFeedPositionKind>().Length,
			"every declared kind needs a construction here, or a kind with no factory ships unexercised.");

		foreach (var (position, kind, wantsTimestamp, wantsToken) in positions)
		{
			position.Kind.ShouldBe(kind);
			position.Timestamp.HasValue.ShouldBe(
				wantsTimestamp,
				$"{kind} must carry a timestamp exactly when its kind is Timestamp.");
			(position.ContinuationToken is not null).ShouldBe(
				wantsToken,
				$"{kind} must carry a token exactly when its kind is Continuation.");
		}

		positions[2].Position.Timestamp!.Value.ShouldBe(at);
		positions[3].Position.ContinuationToken.ShouldBe("tok");
	}

	/// <summary>
	/// SAFETY. The diagnostic rendering does not leak a continuation token.
	/// </summary>
	/// <remarks>
	/// A token is a position in a consumer's data and these strings reach logs. RED-detects a
	/// <c>ToString</c> that interpolates the token.
	/// </remarks>
	[Fact]
	public void NotRevealTheContinuationTokenWhenRendered()
	{
		var rendered = ChangeFeedPosition.FromContinuation("secret-token-value").ToString();

		rendered.ShouldNotContain("secret-token-value");
		rendered.ShouldContain("Continuation", Case.Sensitive, "the kind still has to be legible in a log.");
	}

	// ─── LIVENESS ───────────────────────────────────────────────────────────

	/// <summary>
	/// LIVENESS. Every legal position is constructible and distinguishable.
	/// </summary>
	/// <remarks>
	/// Without this, the safety arms above are satisfied by a type that refuses everything. Equality is
	/// asserted because the generated <see cref="IEquatable{T}"/> is what keeps comparison off
	/// <c>ValueType.Equals</c>, which compares by reflection and would not survive trimming.
	/// </remarks>
	[Fact]
	public void DistinguishEveryLegalPosition()
	{
		var at = DateTimeOffset.UtcNow;

		ChangeFeedPosition.Beginning.ShouldNotBe(ChangeFeedPosition.Now);
		ChangeFeedPosition.FromTimestamp(at).ShouldNotBe(ChangeFeedPosition.Now);
		ChangeFeedPosition.FromContinuation("a").ShouldNotBe(ChangeFeedPosition.FromContinuation("b"));

		// Same inputs compare equal, so a provider may cache or compare a resolved position.
		ChangeFeedPosition.FromTimestamp(at).ShouldBe(ChangeFeedPosition.FromTimestamp(at));
		ChangeFeedPosition.FromContinuation("a").ShouldBe(ChangeFeedPosition.FromContinuation("a"));
		(ChangeFeedPosition.Beginning == default).ShouldBeTrue();
	}

	/// <summary>
	/// LIVENESS. The options type still accepts every legal value for its bounded members.
	/// </summary>
	[Fact]
	public void AcceptLegalBoundsOnTheNumericMembers()
	{
		var options = new ChangeFeedOptions
		{
			Position = ChangeFeedPosition.Now,
			MaxBatchSize = 1,
			PollingInterval = TimeSpan.FromTicks(1),
			MaxConsecutiveCheckpointFailures = 1,
		};

		options.MaxBatchSize.ShouldBe(1);
		options.PollingInterval.ShouldBe(TimeSpan.FromTicks(1));
		options.MaxConsecutiveCheckpointFailures.ShouldBe(1);
		options.Position.ShouldBe(ChangeFeedPosition.Now);
	}

	/// <summary>
	/// SAFETY. The members documented as positive are enforced rather than merely described.
	/// </summary>
	/// <remarks>
	/// The interface has documented "Must be positive" on the checkpoint-failure bound for as long as it
	/// has existed and nothing enforced it, so zero reached the providers — one of which already carried a
	/// hand-written fallback because a faked options object reported zero rather than the documented
	/// default. RED-detects dropping any of the three guards.
	/// </remarks>
	[Fact]
	public void RefuseNonPositiveBoundsOnTheNumericMembers()
	{
		_ = Should.Throw<ArgumentOutOfRangeException>(() => new ChangeFeedOptions { MaxBatchSize = 0 });
		_ = Should.Throw<ArgumentOutOfRangeException>(() => new ChangeFeedOptions { MaxBatchSize = -1 });
		_ = Should.Throw<ArgumentOutOfRangeException>(
			() => new ChangeFeedOptions { PollingInterval = TimeSpan.Zero });
		_ = Should.Throw<ArgumentOutOfRangeException>(
			() => new ChangeFeedOptions { PollingInterval = TimeSpan.FromSeconds(-1) });
		_ = Should.Throw<ArgumentOutOfRangeException>(
			() => new ChangeFeedOptions { MaxConsecutiveCheckpointFailures = 0 });
	}

	/// <summary>
	/// LIVENESS. The shipped defaults are the ones the contract advertises.
	/// </summary>
	/// <remarks>
	/// RED-detects the default position reverting to <see cref="ChangeFeedPosition.Now"/>, which is the
	/// defect this whole family was corrected for: a default that skips history loses whatever was written
	/// while nothing was listening, and the feed cannot be rewound to find it.
	/// </remarks>
	[Fact]
	public void ShipADefaultThatDoesNotSkipHistory()
	{
		ChangeFeedOptions.Default.Position.ShouldBe(ChangeFeedPosition.Beginning);
		ChangeFeedOptions.Default.MaxBatchSize.ShouldBe(100);
		ChangeFeedOptions.Default.MaxConsecutiveCheckpointFailures.ShouldBe(10);
		ChangeFeedOptions.FromBeginning.Position.ShouldBe(ChangeFeedPosition.Beginning);

		ChangeFeedOptions.FromTimestamp(DateTimeOffset.UnixEpoch).Position.Kind
			.ShouldBe(ChangeFeedPositionKind.Timestamp);
		ChangeFeedOptions.FromContinuation("tok").Position.ContinuationToken.ShouldBe("tok");
	}
}
