// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using AtLeastOnceWithInbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Inbox")
    ?? throw new InvalidOperationException("Set ConnectionStrings__Inbox to a dedicated sample database.");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
if (string.Equals(builder.Configuration["Provision"], "true", StringComparison.OrdinalIgnoreCase))
{
    await InboxDemo.ProvisionAsync(connectionString, deadline.Token);
}

await InboxDemo.RunAsync(connectionString, deadline.Token);
