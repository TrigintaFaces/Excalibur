// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Xunit;

namespace Excalibur.Compliance.Analyzers.Tests;

/// <summary>
/// Locks the one case where a <c>[PersonalData]</c> classification becomes an encryption promise the
/// framework cannot keep.
/// </summary>
/// <remarks>
/// <para>
/// THE DEFECT. <c>SubjectFieldCryptor</c> selects a property for encryption only when it is readable AND
/// writable AND of type <c>string</c> or <c>byte[]</c>, and it applies that predicate BEFORE the
/// <c>[PersonalData]</c> check. So an annotation on an <c>int</c>, a <c>DateTime</c>, a <c>Guid</c> or a
/// get-only <c>string</c> resolves to nothing and the value is persisted in cleartext.
/// </para>
/// <para>
/// THE RUNTIME GUARD CANNOT SEE IT. The cryptor refuses only when a <c>[DataSubjectId]</c>-bearing type
/// resolves ZERO encryptable properties. A record with three annotated members, one of them an
/// <c>int</c>, resolves two, passes the guard, encrypts those two, and stores the third as plaintext with
/// nothing reported at build time or run time.
/// </para>
/// <para>
/// WHY THE DIAGNOSTIC IS GATED ON THE CONTAINING TYPE, which is the part these arms exist to protect.
/// <c>[PersonalData]</c> is a CLASSIFICATION attribute — it carries a category (Identity, Financial,
/// Health, Biometric) for data mapping and inventory — so annotating an <c>int</c> is perfectly
/// legitimate on a type nobody encrypts. Reporting every such property would force consumers to delete
/// valid classifications or suppress a diagnostic, which is a worse defect than the one this closes. The
/// containing type's <c>[DataSubjectId]</c> is what turns the classification into an encryption promise,
/// and it is the only condition under which the analyzer speaks.
/// </para>
/// <para>
/// This is the unswept sibling of a defect already fixed and disclosed for <c>[EncryptedField]</c>. The
/// instrument existed and was pointed at the sibling attributes only.
/// </para>
/// </remarks>
public class APersonalDataAnnotationTheCryptorCannotHonourShould
{
	/// <summary>An unencryptable type, on a type that declares a data subject, is a build diagnostic.</summary>
	[Fact]
	public async Task Flag_AnUnencryptableTypeWhenTheContainingTypeDeclaresADataSubject()
	{
		const string source = """
            using Excalibur.Compliance;

            namespace Sample
            {
                [DataSubjectId]
                public sealed class Patient
                {
                    [{|#0:PersonalData|}]
                    public int Age { get; set; }
                }
            }
            """;

		var test = AnalyzerTestHarness.For(source);
		test.ExpectedDiagnostics.Add(AnalyzerTestHarness.Expect(
			AnalyzerTestHarness.UnsupportedPropertyType, 0, "[PersonalData]", "Patient.Age", "int"));

		await test.RunAsync();
	}

	/// <summary>A get-only string cannot have ciphertext written back, so it is also refused.</summary>
	[Fact]
	public async Task Flag_AGetOnlyStringWhenTheContainingTypeDeclaresADataSubject()
	{
		const string source = """
            using Excalibur.Compliance;

            namespace Sample
            {
                [DataSubjectId]
                public sealed class Subject
                {
                    [{|#0:PersonalData|}]
                    public string FullName { get; } = string.Empty;
                }
            }
            """;

		var test = AnalyzerTestHarness.For(source);
		test.ExpectedDiagnostics.Add(AnalyzerTestHarness.Expect(
			AnalyzerTestHarness.MissingAccessor, 0, "[PersonalData]", "Subject.FullName"));

		await test.RunAsync();
	}

	/// <summary>
	/// THE LIVENESS ARM, and the one that matters most: a classification on a type nobody encrypts is
	/// SILENT.
	/// </summary>
	/// <remarks>
	/// Without this arm the analyzer change is satisfied by reporting every unencryptable
	/// <c>[PersonalData]</c> property in a consumer's solution — breaking builds over legitimate GDPR
	/// classifications, and doing it in a way that would read as correct enforcement rather than as a
	/// regression. This arm fails if the <c>[DataSubjectId]</c> gate is dropped.
	/// </remarks>
	[Fact]
	public async Task StaySilentOnAnUnencryptableClassificationWhenNoDataSubjectIsDeclared()
	{
		const string source = """
            using Excalibur.Compliance;

            namespace Sample
            {
                public sealed class AuditRow
                {
                    [PersonalData]
                    public int AgeAtEvent { get; set; }

                    [PersonalData]
                    public System.DateTime RecordedOn { get; set; }
                }
            }
            """;

		// No expected diagnostics: nothing encrypts this type, so the annotations are pure inventory.
		await AnalyzerTestHarness.For(source).RunAsync();
	}

	/// <summary>The second liveness half: an encryptable member on a data-subject type is still silent.</summary>
	[Fact]
	public async Task StaySilentOnAnEncryptableMemberOfATypeThatDeclaresADataSubject()
	{
		const string source = """
            using Excalibur.Compliance;

            namespace Sample
            {
                [DataSubjectId]
                public sealed class Person
                {
                    [PersonalData]
                    public string Email { get; set; } = string.Empty;

                    [PersonalData]
                    public byte[] Biometric { get; set; } = System.Array.Empty<byte>();
                }
            }
            """;

		// A read-write string and a byte[] are exactly what the cryptor encrypts. Reporting either would
		// forbid the correct usage the framework documents.
		await AnalyzerTestHarness.For(source).RunAsync();
	}
}
