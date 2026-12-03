// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0



namespace Excalibur.Data.ElasticSearch.Security;

/// <summary>
/// Represents the result of an encryption key rotation operation.
/// </summary>
/// <remarks>
/// A result is produced only by <see cref="CreateSuccess" /> and <see cref="CreateFailure" />. A success
/// carries no error message; a failure always carries one and names no new key.
/// </remarks>
public sealed class EncryptionKeyRotationResult
{
	private EncryptionKeyRotationResult(
		ElasticSearchDataClassification classification,
		string? newKeyVersion,
		string? previousKeyVersion,
		int affectedDocumentCount,
		string? errorMessage)
	{
		Classification = classification;
		NewKeyVersion = newKeyVersion;
		PreviousKeyVersion = previousKeyVersion;
		AffectedDocumentCount = affectedDocumentCount;
		ErrorMessage = errorMessage;
	}

	/// <summary>
	/// Gets a value indicating whether the key rotation was successful.
	/// </summary>
	/// <value> True if the key rotation completed successfully, false otherwise. </value>
	public bool Success => ErrorMessage is null;

	/// <summary>
	/// Gets the data classification level that was rotated.
	/// </summary>
	/// <value> The classification level for which keys were rotated. </value>
	public ElasticSearchDataClassification Classification { get; }

	/// <summary>
	/// Gets the version of the new encryption key.
	/// </summary>
	/// <value> The version identifier for the new key, or null if rotation failed. </value>
	public string? NewKeyVersion { get; }

	/// <summary>
	/// Gets the version of the previous encryption key.
	/// </summary>
	/// <value> The version identifier for the previous key, or null if not available. </value>
	public string? PreviousKeyVersion { get; }

	/// <summary>
	/// Gets the number of documents that were re-encrypted with the new key.
	/// </summary>
	/// <value> The count of documents affected by the key rotation. </value>
	public int AffectedDocumentCount { get; }

	/// <summary>
	/// Gets the error message if rotation failed.
	/// </summary>
	/// <value> A descriptive error message, or null if rotation succeeded. </value>
	public string? ErrorMessage { get; }

	/// <summary>
	/// Gets the timestamp when the key rotation occurred.
	/// </summary>
	/// <value> The UTC timestamp of the key rotation operation. </value>
	public DateTimeOffset RotatedAt { get; } = DateTimeOffset.UtcNow;

	/// <summary>
	/// Creates a successful key rotation result.
	/// </summary>
	/// <param name="classification"> The data classification level that was rotated. </param>
	/// <param name="newKeyVersion"> The version of the new encryption key. </param>
	/// <param name="previousKeyVersion"> The version of the previous encryption key. </param>
	/// <param name="affectedDocumentCount"> The number of documents that were re-encrypted. </param>
	/// <returns> A successful key rotation result. </returns>
	public static EncryptionKeyRotationResult CreateSuccess(
		ElasticSearchDataClassification classification,
		string newKeyVersion,
		string previousKeyVersion,
		int affectedDocumentCount = 0)
		=> new(classification, newKeyVersion, previousKeyVersion, affectedDocumentCount, errorMessage: null);

	/// <summary>
	/// Creates a failed key rotation result.
	/// </summary>
	/// <param name="classification"> The data classification level that failed to rotate. </param>
	/// <param name="errorMessage"> The error message describing the failure. </param>
	/// <returns> A failed key rotation result. </returns>
	/// <exception cref="ArgumentException"> Thrown when <paramref name="errorMessage" /> is null, empty or whitespace. </exception>
	public static EncryptionKeyRotationResult CreateFailure(ElasticSearchDataClassification classification, string errorMessage)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);
		return new(classification, newKeyVersion: null, previousKeyVersion: null, affectedDocumentCount: 0, errorMessage);
	}
}
