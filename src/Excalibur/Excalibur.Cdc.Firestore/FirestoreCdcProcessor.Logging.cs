// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Data.Firestore.Diagnostics;

using Microsoft.Extensions.Logging;

namespace Excalibur.Cdc.Firestore;

public sealed partial class FirestoreCdcProcessor
{
	// Source-generated logging methods

	[LoggerMessage(DataFirestoreEventId.CdcStarting, LogLevel.Information,
		"Starting Firestore CDC processor '{ProcessorName}' for collection '{CollectionPath}'")]
	private partial void LogStarting(string processorName, string collectionPath);

	[LoggerMessage(DataFirestoreEventId.CdcStopping, LogLevel.Information,
		"Stopping Firestore CDC processor '{ProcessorName}'")]
	private partial void LogStopping(string processorName);

	[LoggerMessage(DataFirestoreEventId.CdcReceivedChanges, LogLevel.Debug,
		"CDC processor '{ProcessorName}' received {Count} document changes")]
	private partial void LogReceivedChanges(string processorName, int count);

	[LoggerMessage(DataFirestoreEventId.CdcProcessingChange, LogLevel.Debug,
		"Processing {ChangeType} event for document '{DocumentId}'")]
	private partial void LogProcessingChange(string changeType, string documentId);

	[LoggerMessage(DataFirestoreEventId.CdcConfirmingPosition, LogLevel.Debug,
		"Confirming position for processor '{ProcessorName}'")]
	private partial void LogConfirmingPosition(string processorName);

	[LoggerMessage(DataFirestoreEventId.CdcCheckpointNotAdvanced, LogLevel.Warning,
		"The checkpoint store did not advance processor '{ProcessorName}' to the offered position (outcome "
		+ "{Outcome}), so the published position was left where it was and these changes will be redelivered.")]
	private partial void LogCheckpointNotAdvanced(string processorName, string outcome);

	[LoggerMessage(DataFirestoreEventId.CdcProcessingError, LogLevel.Error,
		"Error processing change for processor '{ProcessorName}' document '{DocumentId}'")]
	private partial void LogProcessingError(string processorName, string documentId, Exception ex);

	[LoggerMessage(DataFirestoreEventId.CdcResumingFromPosition, LogLevel.Information,
		"Resuming CDC processor '{ProcessorName}' from saved position")]
	private partial void LogResumingFromPosition(string processorName);

	[LoggerMessage(DataFirestoreEventId.CdcStartingFromBeginning, LogLevel.Information,
		"Starting CDC processor '{ProcessorName}' from beginning (no saved position)")]
	private partial void LogStartingFromBeginning(string processorName);


	[LoggerMessage(DataFirestoreEventId.CdcFatalError, LogLevel.Critical,
		"Fatal (non-retryable) error in Firestore CDC processor — stopping; the failure is surfaced to the configured handler or rethrown (no silent reconnect)")]
	private partial void LogFatalError(Exception ex);
}
