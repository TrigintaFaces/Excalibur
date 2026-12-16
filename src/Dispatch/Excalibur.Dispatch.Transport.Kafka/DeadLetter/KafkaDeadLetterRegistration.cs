// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Transport.Kafka;

/// <summary>
/// The final options namespace for one service key. This immutable record is part of the provider snapshot.
/// Replacing it during composition does not remove earlier options configuration or validation registrations.
/// </summary>
internal sealed record KafkaDeadLetterRegistration(string OptionsName, bool IsLegacyUnnamed);
