// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.ComponentModel.DataAnnotations;

namespace Excalibur.Saga.Firestore;

/// <summary>
/// Configuration options for the Firestore saga store.
/// </summary>
public sealed class FirestoreSagaOptions
{
	/// <summary>
	/// Gets or sets the Google Cloud project ID.
	/// </summary>
	public string? ProjectId { get; set; }

	/// <summary>
	/// Gets or sets the collection name for saga state documents.
	/// </summary>
	[Required]
	public string CollectionName { get; set; } = "sagas";

	/// <summary>
	/// Gets or sets the path to the service account JSON credentials file.
	/// If not specified, uses application default credentials.
	/// </summary>
	public string? CredentialsPath { get; set; }

	/// <summary>
	/// Gets or sets the JSON content of the service account credentials.
	/// Alternative to <see cref="CredentialsPath"/> for environments like containers.
	/// </summary>
	public string? CredentialsJson { get; set; }

	/// <summary>
	/// Gets or sets the Firestore emulator host for local development.
	/// Example: "localhost:8080".
	/// </summary>
	public string? EmulatorHost { get; set; }

	/// <summary>
	/// Gets or sets the timeout for operations in seconds.
	/// </summary>
	[Range(1, int.MaxValue)]
	public int TimeoutInSeconds { get; set; } = 30;

	/// <summary>
	/// Gets or sets the collection that holds the durable timeout store's saga scopes.
	/// </summary>
	/// <value>The timeout collection name. Defaults to "saga_timeout_scopes".</value>
	[Required]
	public string TimeoutCollectionName { get; set; } = "saga_timeout_scopes";

	/// <summary>
	/// Gets or sets how long a claimed timeout stays leased to its processor before another may claim it.
	/// </summary>
	/// <value>The lease in seconds, judged on Firestore's server read time. Defaults to 120.</value>
	/// <remarks>
	/// Hosted delivery renews each timeout's lease immediately before delivering it, so the lease only has to
	/// cover one delivery. A delivery that outlasts it can be delivered a second time by another processor.
	/// </remarks>
	[Range(1, int.MaxValue)]
	public int TimeoutLeaseSeconds { get; set; } = 120;

	/// <summary>
	/// Validates the options and throws if invalid.
	/// </summary>
	/// <exception cref="InvalidOperationException">Thrown when required options are missing.</exception>
	public void Validate()
	{
		if (string.IsNullOrWhiteSpace(ProjectId) && string.IsNullOrWhiteSpace(EmulatorHost))
		{
			throw new InvalidOperationException(
				"Either ProjectId or EmulatorHost must be specified.");
		}

		if (string.IsNullOrWhiteSpace(CollectionName))
		{
			throw new InvalidOperationException("CollectionName is required.");
		}
	}
}
