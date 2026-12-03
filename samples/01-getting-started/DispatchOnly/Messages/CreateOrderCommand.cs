// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

namespace DispatchMinimal.Messages;

/// <summary>
/// A command to create a new order.
/// Commands represent intent to change state and return the new order ID.
/// </summary>
public record CreateOrderCommand(string ProductId, int Quantity) : IDispatchAction<Guid>;
