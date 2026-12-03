// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Dispatch.Outbox;

/// <summary>
/// Declares that some outbox store is registered and able to stage messages, for a host whose store
/// does not implement <see cref="Excalibur.Dispatch.IOutboxStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a declaration and not a type check.</b> There are TWO outbox store contracts and
/// <see cref="Excalibur.Dispatch.IOutboxStore"/> is not universal. A change-feed provider implements a peer contract with
/// different methods -- not a subtype -- so for those hosts no <see cref="Excalibur.Dispatch.IOutboxStore"/> exists to
/// resolve, and no aliasing can invent one. A provider that registers the peer contract is not
/// non-conformant; it implements a different capability.
/// </para>
/// <para>
/// <b>And the staging validator cannot type-check the peer contract even if it wanted to.</b> That
/// contract is declared outside this layer, and this layer does not depend on that one -- deliberately,
/// and permanently. So the only thing the validator can ask for is a declaration made in terms it owns.
/// Scanning the service collection hoping to recognise a provider's descriptor is inference from an
/// absence, which is the failure this replaces: a correctly configured change-feed host was refused
/// startup and told to call a SQL registration method, advice that is wrong for it and would make its
/// configuration worse if followed.
/// </para>
/// <para>
/// <b>The declaration is inseparable from the registration that makes it true.</b> The member below is
/// <see langword="internal" />, so this interface cannot be implemented outside this assembly: a
/// provider cannot register a bare marker beside a store that does not exist, because the clone fails to
/// compile. The only implementation is emitted by
/// <c>OutboxStagingCapabilityServiceCollectionExtensions.DeclareOutboxStagingCapability</c>, which a
/// provider calls at the same seam where it registers its store. That makes "a truthful-looking
/// declaration with no store behind it" structurally inexpressible rather than merely discouraged.
/// </para>
/// </remarks>
public interface IOutboxStagingCapability
{
	/// <summary>
	/// Structural-lock member: exists only to make this interface implementable exclusively from within
	/// this assembly. It is never invoked -- the capability is consumed purely as a registration-time
	/// presence signal, and the type-level unimplementability is the mechanism rather than any behaviour
	/// of this method.
	/// </summary>
	internal void AssertDeclaredBesideAStore();
}
