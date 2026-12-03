// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

// Runs the gRPC endpoints sample under Aspire. The dashboard shows its Excalibur.* traces and metrics,
// which the service adds with AddDispatchServiceDefaults().
var builder = DistributedApplication.CreateBuilder(args);

builder.AddDotnetProject("orders", "../GrpcEndpoints/GrpcEndpoints.csproj")
	.WithArgs("serve");

builder.Build().Run();
