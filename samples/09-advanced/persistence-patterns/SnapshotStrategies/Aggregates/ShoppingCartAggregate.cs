// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: Apache-2.0

using Excalibur.Dispatch;

using Excalibur.Domain.Model;

namespace SnapshotStrategies.Aggregates;

/// <summary>
/// Shopping cart aggregate demonstrating high-velocity event generation.
/// Ideal for interval-based snapshotting (every N events).
/// </summary>
[MessageName("ShoppingCartAggregate")]
public class ShoppingCartAggregate : AggregateRoot<Guid>
{
	private readonly List<CartItem> _items = [];

	public ShoppingCartAggregate()
	{
	}

	public ShoppingCartAggregate(Guid id) : base(id)
	{
	}

	/// <summary>Gets the cart items.</summary>
	public IReadOnlyList<CartItem> Items => _items;

	/// <summary>Gets the total item count.</summary>
	public int TotalItems => _items.Sum(i => i.Quantity);

	/// <summary>Gets the total price.</summary>
	public decimal TotalPrice => _items.Sum(i => i.Price * i.Quantity);

	/// <summary>Gets whether the cart is checked out.</summary>
	public bool IsCheckedOut { get; private set; }

	/// <summary>
	/// Creates a new shopping cart.
	/// </summary>
	public static ShoppingCartAggregate Create(Guid id)
	{
		var cart = new ShoppingCartAggregate(id);
		cart.RaiseEvent(new CartCreated(id));
		return cart;
	}

	/// <summary>
	/// Adds an item to the cart.
	/// </summary>
	public void AddItem(string productId, string name, decimal price, int quantity = 1)
	{
		if (IsCheckedOut)
		{
			throw new InvalidOperationException("Cannot add items to checked out cart");
		}

		RaiseEvent(new ItemAddedToCart(Id, productId, name, price, quantity));
	}

	/// <summary>
	/// Removes an item from the cart.
	/// </summary>
	public void RemoveItem(string productId)
	{
		if (IsCheckedOut)
		{
			throw new InvalidOperationException("Cannot remove items from checked out cart");
		}

		RaiseEvent(new ItemRemovedFromCart(Id, productId));
	}

	/// <summary>
	/// Updates item quantity.
	/// </summary>
	public void UpdateQuantity(string productId, int newQuantity)
	{
		if (IsCheckedOut)
		{
			throw new InvalidOperationException("Cannot update checked out cart");
		}

		RaiseEvent(new CartItemQuantityUpdated(Id, productId, newQuantity));
	}

	/// <summary>
	/// Checks out the cart.
	/// </summary>
	public void Checkout()
	{
		if (IsCheckedOut)
		{
			throw new InvalidOperationException("Cart already checked out");
		}

		if (_items.Count == 0)
		{
			throw new InvalidOperationException("Cannot checkout empty cart");
		}

		RaiseEvent(new CartCheckedOut(Id, TotalPrice));
	}

	/// <inheritdoc/>
	protected override bool ApplyEventInternal(IDomainEvent @event)
	{
		switch (@event)
		{
			case CartCreated: return true;
			case ItemAddedToCart e: Apply(e); return true;
			case ItemRemovedFromCart e: Apply(e); return true;
			case CartItemQuantityUpdated e: Apply(e); return true;
			case CartCheckedOut: ApplyCheckedOut(); return true;
			default:
				return false;
		}
	}

	private void Apply(ItemAddedToCart e)
	{
		var existing = _items.FirstOrDefault(i => i.ProductId == e.ProductId);
		if (existing != null)
		{
			existing.Quantity += e.Quantity;
		}
		else
		{
			_items.Add(new CartItem(e.ProductId, e.ProductName, e.Price, e.Quantity));
		}
	}

	private void Apply(ItemRemovedFromCart e)
	{
		_ = _items.RemoveAll(i => i.ProductId == e.ProductId);
	}

	private void Apply(CartItemQuantityUpdated e)
	{
		var item = _items.FirstOrDefault(i => i.ProductId == e.ProductId);
		if (item != null)
		{
			item.Quantity = e.NewQuantity;
		}
	}

	private void ApplyCheckedOut()
	{
		IsCheckedOut = true;
	}
}

/// <summary>
/// Cart item.
/// </summary>
public class CartItem
{
	public CartItem(string productId, string name, decimal price, int quantity)
	{
		ProductId = productId;
		Name = name;
		Price = price;
		Quantity = quantity;
	}

	public string ProductId { get; }
	public string Name { get; }
	public decimal Price { get; }
	public int Quantity { get; set; }
}

#region Events

[MessageName("Contoso.Carts.CartCreated")]
public sealed record CartCreated(Guid CartId) : DomainEvent;

[MessageName("Contoso.Carts.ItemAddedToCart")]
public sealed record ItemAddedToCart(
	Guid CartId,
	string ProductId,
	string ProductName,
	decimal Price,
	int Quantity) : DomainEvent;

[MessageName("Contoso.Carts.ItemRemovedFromCart")]
public sealed record ItemRemovedFromCart(Guid CartId, string ProductId) : DomainEvent;

[MessageName("Contoso.Carts.CartItemQuantityUpdated")]
public sealed record CartItemQuantityUpdated(Guid CartId, string ProductId, int NewQuantity) : DomainEvent;

[MessageName("Contoso.Carts.CartCheckedOut")]
public sealed record CartCheckedOut(Guid CartId, decimal TotalPrice) : DomainEvent;

#endregion
