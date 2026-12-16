// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Cdc.Firestore;

/// <summary>
/// Defines the contract for processing Firestore CDC events via Realtime Listeners.
/// </summary>
/// <remarks>
/// <para>
/// This interface extends <see cref="ICdcStreamProcessor{TEvent, TPosition}"/>
/// with Firestore-specific types. All streaming and batch processing methods
/// are inherited from the base interfaces.
/// </para>
/// <para>
/// Manual batches are unsupported. <see cref="ICdcProcessor{TEvent}.ProcessBatchAsync"/>
/// throws <see cref="NotSupportedException"/> before reading documents, invoking the handler,
/// or accessing the checkpoint store. Use <see cref="ICdcStreamProcessor{TEvent, TPosition}.StartAsync"/>
/// for the continuous snapshot listener. Its Added, Modified, and Removed categories describe observed
/// snapshot changes; an initial Added can represent an existing document. The listener does not guarantee
/// every deletion or intermediate version, and reattachment supplies current state rather than the
/// missing change history.
/// </para>
/// </remarks>
public interface IFirestoreCdcProcessor : ICdcStreamProcessor<FirestoreDataChangeEvent, FirestoreCdcPosition>;
