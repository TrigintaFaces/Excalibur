// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.EventSourcing.Projections;

/// <summary>A rebuild's page write was refused by the destination's rebuild fence.</summary>
internal sealed class RebuildFencedException(string message) : InvalidOperationException(message);
