using System.Text;

namespace RecursiveAI.OneMail.Client.Sasl;

/// <summary>
/// One SASL mechanism (RFC 4422) as the client side of a challenge/response exchange. The protocol layers carry the bytes
/// (base64 on the wire for IMAP, SMTP and POP3); the mechanism only turns challenges into responses.
/// </summary>
/// <remarks>
/// A mechanism object holds the exchange state, so use a new one (or <see cref="Reset"/>) for each authentication attempt.
/// </remarks>
public abstract class SaslMechanism
{
    /// <summary>The registered mechanism name, upper case (<c>PLAIN</c>).</summary>
    public abstract string Name { get; }

    // The name goes onto the AUTH command line as it is.
    internal string CheckedName => Name is { Length: > 0 } n && !n.Any(static c => c is <= ' ' or >= (char)0x7F)
        ? n
        : throw new ArgumentException("A SASL mechanism name is one ASCII word.");

    /// <summary>
    /// Whether the mechanism sends something equivalent to the password in the clear. When true the raw connections refuse to run it
    /// over a connection that is not encrypted unless <see cref="Protocol.ProtocolConnectionOptions.AllowInsecureAuthentication"/> is set.
    /// Default false.
    /// </summary>
    public virtual bool RequiresEncryption => false;

    /// <summary>
    /// Whether the mechanism is kept only for old servers: its exchange is weak by today's standards (a replayable or offline-guessable
    /// proof). Selection prefers every other mechanism, and the mechanism is never chosen over TLS-protected PLAIN-style alternatives
    /// unless nothing else is offered. Default false.
    /// </summary>
    public virtual bool IsLegacy => false;

    /// <summary>
    /// Whether the client speaks first. When true the response from <see cref="GetInitialResponse"/> can ride on the command
    /// (IMAP SASL-IR, RFC 4959; SMTP and POP3 initial response). Default true.
    /// </summary>
    public virtual bool ClientFirst => true;

    /// <summary>Produces the first message of a client-first mechanism. Called once per exchange.</summary>
    /// <returns>The initial response; empty array is a valid empty response. Null for server-first mechanisms.</returns>
    public abstract byte[]? GetInitialResponse();

    /// <summary>Answers one server challenge.</summary>
    /// <param name="challenge">The decoded challenge (empty when the server sent none).</param>
    /// <returns>The response to send.</returns>
    public abstract byte[] Respond(ReadOnlySpan<byte> challenge);

    /// <summary>Forgets the exchange state so the object can authenticate again.</summary>
    public virtual void Reset() { }

    // Called by the protocol layers as an exchange starts, so that state left by an earlier one cannot complete this one.
    internal virtual void Begin() { }

    // Why a success reply at this point would not end the exchange the mechanism defines, or null when it would.
    internal virtual string? Unfinished => null;

    // How many challenges a server may send in one exchange. A mechanism with a fixed shape says so; the default leaves room for
    // those without one (GSSAPI's context may take several round trips, and a caller may bring a mechanism of its own).
    internal virtual int MaxChallenges => 32;

    // Called by the protocol layers for each challenge, readable or not, before it is answered. Without a limit a server holds
    // the exchange open for as long as it likes.
    internal void CountChallenge(ref int count)
    {
        if (++count > MaxChallenges)
        {
            throw new SaslException(Name + ": the server sent more than " + MaxChallenges.ToString(System.Globalization.CultureInfo.InvariantCulture) + " challenges.");
        }
    }

    // The server takes the session as signed in, but without what was still to be sent or checked: the client's credentials
    // (RFC 4422 §3: an initial response the server did not take on the command line is still part of the exchange), the identity
    // it acts for, or the server's own proof. sent: whether any response of this exchange went to the server.
    internal void RequireFinished(bool sent)
    {
        if ((Unfinished ?? (sent ? null : "before the client had sent its first response.")) is { } why)
        {
            throw new SaslException(Name + ": the server reported success " + why);
        }
    }

    // Runs an exchange for a protocol layer. After a SASL failure, a cancellation or a broken read the session is in no known state:
    // the server may be waiting for a response, or may already treat the session as signed in. The connection is closed so that
    // nothing more can be done in it.
    internal static async ValueTask<T> CloseOnFailureAsync<T>(bool sync, Protocol.ProtocolConnection connection, ValueTask<T> exchange)
    {
        try
        {
            return await exchange.ConfigureAwait(false);
        }
        catch (Exception e) when (e is Protocol.MailProtocolException or OperationCanceledException or TimeoutException or System.IO.IOException)
        {
            if (sync) { connection.Dispose(); } else { await connection.DisposeAsync().ConfigureAwait(false); }
            throw;
        }
    }
}

/// <summary>PLAIN (RFC 4616): the authorization id, the authentication id and the password in one message. Needs an encrypted connection.</summary>
public sealed class SaslPlain : SaslMechanism
{
    private readonly byte[] _message;

    /// <summary>Creates the mechanism.</summary>
    /// <param name="authenticationId">The user name (authcid).</param>
    /// <param name="password">The password.</param>
    /// <param name="authorizationId">The identity to act as (authzid), or null for the same as <paramref name="authenticationId"/>.</param>
    /// <exception cref="ArgumentException">A value contains a NUL, or the user name is empty.</exception>
    public SaslPlain(string authenticationId, string password, string? authorizationId = null)
    {
        ArgumentNullException.ThrowIfNull(authenticationId);
        ArgumentNullException.ThrowIfNull(password);
        if (authenticationId.Length == 0 || authenticationId.Contains('\0', StringComparison.Ordinal) || password.Contains('\0', StringComparison.Ordinal)
            || (authorizationId?.Contains('\0', StringComparison.Ordinal) ?? false))
        {
            throw new ArgumentException("PLAIN values must be non-empty (user name) and free of NUL.");
        }

        // RFC 4616 §2: message = [authzid] NUL authcid NUL passwd
        _message = Encoding.UTF8.GetBytes((authorizationId ?? "") + "\0" + authenticationId + "\0" + password);
    }

    /// <inheritdoc />
    public override string Name => "PLAIN";

    /// <inheritdoc />
    public override bool RequiresEncryption => true;

    /// <inheritdoc />
    public override byte[]? GetInitialResponse() => _message;

    /// <inheritdoc />
    public override byte[] Respond(ReadOnlySpan<byte> challenge) => _message;

    // RFC 4616: at most one empty challenge; the rest is room.
    internal override int MaxChallenges => 3;
}
