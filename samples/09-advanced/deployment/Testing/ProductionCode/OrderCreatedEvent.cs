// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace Testing.ProductionCode;

/// <summary>
/// Event raised after an order is successfully created.
/// Implements <see cref="IDispatchEvent"/> for the Dispatch event pipeline.
/// </summary>
public sealed record OrderCreatedEvent(string OrderId, string ProductName) : IDispatchEvent;
