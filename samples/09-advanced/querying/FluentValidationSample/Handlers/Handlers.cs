// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Delivery;

using FluentValidationSample.Commands;

namespace FluentValidationSample.Handlers;

// ============================================================
// Command Handlers for FluentValidation Demo
// ============================================================

/// <summary>
/// Handler for CreateUserCommand.
/// </summary>
public sealed class CreateUserCommandHandler : IActionHandler<CreateUserCommand>
{
	public ValueTask HandleAsync(CreateUserCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		// In a real application, this would create the user in the database
		Console.WriteLine($"  [Handler] Creating user: {action.Username} ({action.Email})");
		Console.WriteLine($"  [Handler] Age: {action.Age}");

		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Handler for CreateOrderCommand.
/// </summary>
public sealed class CreateOrderCommandHandler : IActionHandler<CreateOrderCommand>
{
	public ValueTask HandleAsync(CreateOrderCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		var total = action.Quantity * action.UnitPrice;
		var hasPromo = !string.IsNullOrWhiteSpace(action.PromoCode);

		Console.WriteLine($"  [Handler] Creating order for customer: {action.CustomerId}");
		Console.WriteLine($"  [Handler] Product: {action.ProductId}, Qty: {action.Quantity}, Unit: ${action.UnitPrice:F2}");
		Console.WriteLine($"  [Handler] Total: ${total:F2}{(hasPromo ? $" (Promo: {action.PromoCode})" : "")}");
		Console.WriteLine($"  [Handler] Shipping to: {action.ShippingAddress}");

		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Handler for UpdateProfileCommand.
/// </summary>
public sealed class UpdateProfileCommandHandler : IActionHandler<UpdateProfileCommand>
{
	public ValueTask HandleAsync(UpdateProfileCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		Console.WriteLine($"  [Handler] Updating profile for user: {action.UserId}");

		if (!string.IsNullOrWhiteSpace(action.DisplayName))
		{
			Console.WriteLine($"  [Handler] - Display name: {action.DisplayName}");
		}

		if (!string.IsNullOrWhiteSpace(action.Bio))
		{
			Console.WriteLine($"  [Handler] - Bio: {action.Bio}");
		}

		if (!string.IsNullOrWhiteSpace(action.WebsiteUrl))
		{
			Console.WriteLine($"  [Handler] - Website: {action.WebsiteUrl}");
		}

		if (!string.IsNullOrWhiteSpace(action.PhoneNumber))
		{
			Console.WriteLine($"  [Handler] - Phone: {action.PhoneNumber}");
		}

		return ValueTask.CompletedTask;
	}
}

/// <summary>
/// Handler for RegisterEmailCommand.
/// </summary>
public sealed class RegisterEmailCommandHandler : IActionHandler<RegisterEmailCommand>
{
	public ValueTask HandleAsync(RegisterEmailCommand action, IMessageContext context, CancellationToken cancellationToken)
	{
		Console.WriteLine($"  [Handler] Registering email: {action.Email}");
		Console.WriteLine($"  [Handler] Terms accepted: {action.AcceptTerms}");

		if (!string.IsNullOrWhiteSpace(action.ReferralCode))
		{
			Console.WriteLine($"  [Handler] Referral code: {action.ReferralCode}");
		}

		return ValueTask.CompletedTask;
	}
}
