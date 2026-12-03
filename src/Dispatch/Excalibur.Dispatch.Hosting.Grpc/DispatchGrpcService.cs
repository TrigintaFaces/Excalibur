// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Hosting.Grpc;

/// <summary>
/// The service type every Dispatch-mapped gRPC method is bound to. It carries no state: each call
/// resolves the dispatcher from the request's services, so one registered instance serves every call
/// and the gRPC activator never constructs one by reflection.
/// </summary>
internal sealed class DispatchGrpcService;
