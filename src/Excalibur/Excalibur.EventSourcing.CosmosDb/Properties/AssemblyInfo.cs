// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Runtime.CompilerServices;

// Allow test projects to access internal types, so decisions that are not about Cosmos itself can be
// bound by unit arms rather than only by emulator-gated ones.
[assembly: InternalsVisibleTo("Excalibur.Data.CosmosDb.Tests")]
