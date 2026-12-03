// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

namespace Excalibur.Dispatch.CloudNativePatterns.Examples.ClaimCheck;

public class OrderItem
{
	public string ProductId { get; set; } = string.Empty;
	public int Quantity { get; set; }
	public decimal Price { get; set; }
}
