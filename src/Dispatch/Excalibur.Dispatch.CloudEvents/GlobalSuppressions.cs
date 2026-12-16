// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using System.Diagnostics.CodeAnalysis;

// RS0041: the System.Text.Json source generator emits nullable-oblivious property getters on a partial
// context class. That is machine-generated and not user-controllable.
[assembly:
	SuppressMessage("ApiDesign", "RS0041:Public members should not use oblivious types",
		Justification = "System.Text.Json source generator produces oblivious types for partial context classes; not user-controllable",
		Scope = "type", Target = "~T:Excalibur.Dispatch.CloudEvents.CloudEventJsonContext")]
