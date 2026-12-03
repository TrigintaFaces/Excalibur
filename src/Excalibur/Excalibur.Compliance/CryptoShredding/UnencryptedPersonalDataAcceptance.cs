// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Compliance.CryptoShredding;

/// <summary>
/// One record type the host declared, through <c>StorePersonalDataUnencrypted&lt;TRecord&gt;()</c>, as storing
/// its unencryptable personal data in the clear on purpose.
/// </summary>
/// <param name="RecordType">The declared record type.</param>
internal sealed record UnencryptedPersonalDataAcceptance(Type RecordType);
