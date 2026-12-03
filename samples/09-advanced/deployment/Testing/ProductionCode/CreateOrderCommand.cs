// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace Testing.ProductionCode;

/// <summary>
/// Command that creates an order and returns the order ID.
/// Implements <see cref="IDispatchAction{TResponse}"/> so the handler returns a string.
/// </summary>
public sealed record CreateOrderCommand(string ProductName, int Quantity) : IDispatchAction<string>;
