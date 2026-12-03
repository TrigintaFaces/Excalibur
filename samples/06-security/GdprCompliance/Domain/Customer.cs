// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Compliance;

namespace GdprCompliance.Domain;

/// <summary>
/// Sample customer entity demonstrating <see cref="PersonalDataAttribute"/> as CLASSIFICATION.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing on this type is encrypted, and that is deliberate.</b> It is held by
/// <c>InMemoryCustomerRepository</c> in a dictionary -- this sample's own persistence code. Field-level
/// encryption at rest is applied by the framework's encrypting store decorators (event, projection,
/// inbox and outbox), so a type saved by your own repository, your own SQL, or any store you write to
/// directly is stored in the clear however it is annotated. No warning is raised for this.
/// </para>
/// <para>
/// This type also carries no <c>DataSubjectIdAttribute</c>, which is the second reason nothing here
/// encrypts: the per-subject key is derived from that property's value, so a type naming no data subject
/// has no key to encrypt under. Adding the attribute here would not change the outcome while the
/// repository is a dictionary -- both conditions have to hold.
/// </para>
/// <para>
/// <b>To see the encryption itself</b>, see <c>CryptoShredding/CryptoShredWalkthroughEndpoint.cs</c> in
/// this sample. It invokes <c>SubjectFieldCryptor</c> directly and then reads the raw envelope back, so
/// you can see the ciphertext a store would hold -- it demonstrates the mechanism the encrypting store
/// decorators apply on your behalf, rather than a store write.
/// </para>
/// <para>
/// What the annotations on this type DO drive, all of which work on a plain object:
/// </para>
/// <list type="bullet">
/// <item><description>masking of values in logs, via a registered masker;</description></item>
/// <item><description>exclusion from exception messages;</description></item>
/// <item><description>erasure reporting and right-to-erasure scope for a declared aggregate type;</description></item>
/// <item><description>retention, for the types declared with <c>AddRetentionPolicies</c>.</description></item>
/// </list>
/// </remarks>
public sealed class Customer
{
	/// <summary>Gets or sets the non-PII customer identifier.</summary>
	public Guid Id { get; set; }

	/// <summary>Gets or sets the customer's full name (PII: identity).</summary>
	[PersonalData(
		Category = PersonalDataCategory.Identity,
		Purpose = "Order fulfillment and account identification",
		LegalBasis = LegalBasis.Contract,
		RetentionDays = 2555)] // 7 years for tax records
	public string FullName { get; set; } = string.Empty;

	/// <summary>Gets or sets the customer's email (PII: contact info).</summary>
	[PersonalData(
		Category = PersonalDataCategory.ContactInfo,
		Purpose = "Transactional communication and marketing",
		LegalBasis = LegalBasis.Consent,
		RetentionDays = 1095)] // 3 years
	public string Email { get; set; } = string.Empty;

	/// <summary>Gets or sets the customer's phone number (PII: contact info).</summary>
	[PersonalData(
		Category = PersonalDataCategory.ContactInfo,
		Purpose = "Order confirmation and delivery notifications",
		LegalBasis = LegalBasis.Contract,
		RetentionDays = 1095)]
	public string? PhoneNumber { get; set; }

	/// <summary>Gets or sets the customer's national ID (PII: sensitive identity).</summary>
	[PersonalData(
		Category = PersonalDataCategory.Identity,
		IsSensitive = true,
		Purpose = "KYC / regulatory compliance",
		LegalBasis = LegalBasis.LegalObligation,
		RetentionDays = 2555)]
	public string? NationalIdNumber { get; set; }

	/// <summary>Gets or sets when the customer registered (non-PII).</summary>
	public DateTimeOffset RegisteredAt { get; set; }
}
