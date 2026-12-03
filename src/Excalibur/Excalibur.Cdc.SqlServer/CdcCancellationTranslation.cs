// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

namespace Excalibur.Cdc.SqlServer;

/// <summary>
/// Decides whether a provider exception raised during a cancelled operation is that cancellation
/// arriving under another name.
/// </summary>
/// <remarks>
/// <para>
/// It exists as its own type so the DECISION is bindable without a database. Whether SqlClient really
/// raises a provider fault on a cancelled read is a question only a real server can answer, and the
/// integration arm answers it; whether we then report that as a cancellation is a question about this
/// predicate, and a unit arm can answer that with any exception type at all.
/// </para>
/// </remarks>
internal static class CdcCancellationTranslation
{
	/// <summary>
	/// Whether <paramref name="exception"/> should be reported as a cancellation of
	/// <paramref name="cancellationToken"/>.
	/// </summary>
	/// <param name="exception">The exception the provider raised.</param>
	/// <param name="cancellationToken">The token the operation was given.</param>
	/// <returns>
	/// <see langword="true"/> when the token is cancelled and the exception is not already a cancellation.
	/// </returns>
	/// <remarks>
	/// <para>
	/// <b>THE DISCRIMINATOR IS THE TOKEN, NOT THE MESSAGE.</b> Matching on the client's wording — "A severe
	/// error occurred on the current command" — would bind us to one provider's English text: it is
	/// localised, it is not part of any contract, and it changes between client versions. The token's state
	/// is the fact that matters and it is ours.
	/// </para>
	/// <para>
	/// <b>It does not try to prove the exception was CAUSED by the cancellation</b>, and that is deliberate
	/// rather than sloppy. If a genuine unrelated fault happens to be raised while the token is cancelled,
	/// this reports a cancellation — which is still the right answer for the caller: they asked the
	/// operation to stop, it did not complete, and their correct action is to stop. The original is kept as
	/// the inner exception, so nothing is lost for anyone diagnosing it afterwards. The alternative, proving
	/// causation from an exception, is not available at this boundary.
	/// </para>
	/// <para>
	/// <b>An exception that is already a cancellation is left alone,</b> so a real
	/// <see cref="OperationCanceledException"/> is never wrapped in another one — double-wrapping would
	/// break the <c>catch (OperationCanceledException) when (token.IsCancellationRequested)</c> shape the
	/// processors use, by burying the token one level deeper than they look.
	/// </para>
	/// </remarks>
	internal static bool IsCancellationInDisguise(Exception exception, CancellationToken cancellationToken) =>
		cancellationToken.IsCancellationRequested && exception is not OperationCanceledException;

	/// <summary>
	/// The cancellation a disguised provider fault is reported as. One factory, because every query the
	/// repository runs under the caller's token owes the same translation, not only the row fetch.
	/// </summary>
	/// <param name="providerFault">The fault the database client raised.</param>
	/// <param name="cancellationToken">The caller's token, which is what makes it a cancellation.</param>
	/// <returns>The exception to throw in its place.</returns>
	internal static OperationCanceledException AsCancellation(Exception providerFault, CancellationToken cancellationToken) =>
		new(
			"The change-data-capture query was cancelled through its own token. The database client "
			+ "reported this as a provider fault; it is a cancellation and is reported as one so a caller "
			+ "can handle a shutdown with a single catch across every provider.",
			providerFault,
			cancellationToken);
}
