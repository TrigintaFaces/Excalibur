// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Text;

namespace Excalibur.Compliance.Tests.CryptoShredding;

/// <summary>
/// The at-rest envelope frame is unwrapped through one owner that checks its LENGTH before slicing, so a
/// stored value carrying no body after the framing prefix is refused with the documented exception type
/// rather than a serializer error.
/// </summary>
/// <remarks>
/// <para>
/// <b>WHY THE EXCEPTION TYPE IS THE DEFECT AND NOT A DETAIL.</b> This framework documents
/// <see cref="EncryptionException"/> as what a bad encrypted value raises, and a consumer writes their
/// catch against that type. Six open-coded copies of this parse sliced at the prefix length without
/// checking it first, so a value that was EXACTLY the four framing bytes produced an empty span, handed
/// it to a JSON reader, and surfaced a <c>JsonException</c> — which the consumer's catch does not catch.
/// The data was equally unreadable either way; what differed is whether the consumer could handle it.
/// </para>
/// <para>
/// <b>THE HEURISTIC DOES NOT CATCH THIS, WHICH IS WHY IT SURVIVED.</b>
/// <see cref="EncryptedData.IsFieldEncrypted(byte[])"/> asks only whether the value STARTS with the
/// framing prefix, so a value that is nothing but the prefix passes it. Any guard built on that check
/// would have admitted the same empty body. The discriminator has to be strictly-greater-than, not
/// at-least.
/// </para>
/// <para>
/// RED-detecting mutants, one per side of the guard, and both verified to COMPILE before being
/// recorded — a documented mutant that does not build proves nothing and wastes the next reader's
/// time:
/// </para>
/// <para>
/// <b>Under-guard:</b> relax the length test in <c>EncryptedData.UnwrapEnvelope</c> from <c>&lt;=</c>
/// to <c>&lt;</c>. The exactly-the-prefix arm then gets an empty body instead of a throw and fails,
/// while the other three stay green.
/// </para>
/// <para>
/// <b>Over-guard:</b> widen the same test to <c>framed.Length &lt;= MagicBytes.Length + 1000</c>, which
/// refuses a well-formed frame. Only the liveness arm fails. Do NOT use <c>if (true)</c> for this: it
/// makes the return unreachable and the project stops compiling, so the run exits non-zero without
/// having tested anything — which reads exactly like a RED if only the exit code is checked.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Compliance")]
public sealed class AnEnvelopeFrameWithNoBodyIsRefusedShould
{
	[Fact]
	public void RefuseAValueThatIsExactlyTheFramingPrefix()
	{
		var framingOnly = EncryptedData.MagicBytes.ToArray();

		var refusal = Should.Throw<EncryptionException>(
			() => _ = EncryptedData.UnwrapEnvelope(framingOnly).Length);

		refusal.Message.ShouldContain(
			"no envelope body",
			Case.Insensitive,
			"the refusal must say what is wrong with the value. A consumer reading it is looking at a "
			+ "stored row they cannot decrypt and needs to know the frame is malformed rather than that "
			+ "a key is missing.");
	}

	[Fact]
	public void RefuseAValueShorterThanTheFramingPrefix()
	{
		// THE OTHER SIDE OF THE SAME BOUNDARY. The original expression sliced at the prefix length, so a
		// value shorter than the prefix raised ArgumentOutOfRangeException -- a third type, and the one a
		// consumer is least likely to have anticipated.
		var truncated = EncryptedData.MagicBytes[..2].ToArray();

		_ = Should.Throw<EncryptionException>(() => _ = EncryptedData.UnwrapEnvelope(truncated).Length);
	}

	[Fact]
	public void RefuseAValueWhoseFramingPrefixIsWrong()
	{
		var foreign = Encoding.ASCII.GetBytes("NOPE{\"x\":1}");

		var refusal = Should.Throw<EncryptionException>(
			() => _ = EncryptedData.UnwrapEnvelope(foreign).Length);

		refusal.Message.ShouldContain(
			"framing prefix",
			Case.Insensitive,
			"a framing mismatch must be reported as a framing mismatch. Parsing it anyway would surface a "
			+ "serializer error for a value this framework never produced.");
	}

	[Fact]
	public void ReturnTheBodyForAWellFormedFrame()
	{
		// THE LIVENESS HALF, and it is not ceremony: a guard that refused everything would satisfy all
		// three arms above and make every encrypted value in every store unreadable.
		var body = Encoding.UTF8.GetBytes("{\"FormatVersion\":2}");
		var framed = new byte[EncryptedData.MagicBytes.Length + body.Length];
		EncryptedData.MagicBytes.CopyTo(framed);
		body.CopyTo(framed, EncryptedData.MagicBytes.Length);

		var unwrapped = EncryptedData.UnwrapEnvelope(framed);

		unwrapped.ToArray().ShouldBe(
			body,
			"a well-formed frame must yield exactly its body, byte for byte. Returning a shifted or "
			+ "truncated span would decrypt nothing while passing every refusal arm above.");
	}
}
