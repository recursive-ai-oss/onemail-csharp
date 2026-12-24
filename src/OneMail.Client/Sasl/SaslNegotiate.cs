using System.Buffers;
using System.Net;
using System.Net.Security;
using System.Text;

namespace RecursiveAI.OneMail.Client.Sasl;

/// <summary>
/// Kerberos and SPNEGO through the platform's <see cref="NegotiateAuthentication"/>: <c>GSSAPI</c> (RFC 4752) and
/// <c>GSS-SPNEGO</c>. The operating system's security provider does the cryptography and holds the credentials; with no explicit
/// credential the current logon or ticket cache is used. No security layer is negotiated (the TLS connection protects the session).
/// </summary>
/// <remarks>A <c>GSSAPI</c> sign-in succeeds only after the security-layer exchange of RFC 4752 §3.1. A <c>GSS-SPNEGO</c> sign-in succeeds only
/// once the security context is complete, so the server's last token (RFC 4178 §5) must arrive as a challenge; the exception is NTLM, where
/// success is also taken straight after the client's AUTHENTICATE_MESSAGE, its last word. If the server reports success earlier, the protocol
/// layer closes the connection and throws <see cref="SaslException"/>.
/// Needs a platform Kerberos stack (SSPI on Windows, GSS-API libraries elsewhere). On a machine without one, the first challenge raises <see cref="SaslException"/>.</remarks>
public sealed class SaslNegotiate : SaslMechanism
{
    // What the exchange uses of NegotiateAuthentication, so that message orders can be tested without a Kerberos realm.
    internal interface ISecurityContext : IDisposable
    {
        bool IsAuthenticated { get; }
        byte[]? GetOutgoingBlob(ReadOnlySpan<byte> incoming, out NegotiateAuthenticationStatusCode status);
        NegotiateAuthenticationStatusCode Unwrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output);
        NegotiateAuthenticationStatusCode Wrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output);
    }

    private sealed class PlatformContext(NegotiateAuthenticationClientOptions options) : ISecurityContext
    {
        private readonly NegotiateAuthentication _auth = new(options);

        public bool IsAuthenticated => _auth.IsAuthenticated;
        public byte[]? GetOutgoingBlob(ReadOnlySpan<byte> incoming, out NegotiateAuthenticationStatusCode status) => _auth.GetOutgoingBlob(incoming, out status);
        public NegotiateAuthenticationStatusCode Unwrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output) => _auth.Unwrap(input, output, out _);
        public NegotiateAuthenticationStatusCode Wrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output) => _auth.Wrap(input, output, requestEncryption: false, out _);
        public void Dispose() => _auth.Dispose();
    }

    private readonly string _name;
    private readonly bool _gssapi;
    private readonly string _servicePrincipal;
    private readonly NetworkCredential? _credential;
    private readonly string? _authorizationId;
    private ISecurityContext? _auth;
    private bool _finishedGss;
    private bool _ntlmAuthenticateSent; // the latest token for the server holds NTLM's last message

    private SaslNegotiate(string name, bool gssapi, string servicePrincipal, NetworkCredential? credential, string? authorizationId)
    {
        ArgumentException.ThrowIfNullOrEmpty(servicePrincipal);
        _name = name;
        _gssapi = gssapi;
        _servicePrincipal = servicePrincipal;
        _credential = credential;
        _authorizationId = authorizationId;
    }

    internal Func<NegotiateAuthenticationClientOptions, ISecurityContext> CreateContext { get; set; } = static o => new PlatformContext(o);

    /// <summary>Creates the GSSAPI mechanism (RFC 4752, Kerberos v5).</summary>
    /// <param name="servicePrincipal">The server's service principal, for example <c>smtp/mail.example.com</c> (IMAP: <c>imap/…</c>).</param>
    /// <param name="credential">The credential, or null for the current logon / ticket cache.</param>
    /// <param name="authorizationId">The identity to act as, or null.</param>
    /// <returns>The mechanism.</returns>
    public static SaslNegotiate Gssapi(string servicePrincipal, NetworkCredential? credential = null, string? authorizationId = null) =>
        new("GSSAPI", true, servicePrincipal, credential, authorizationId);

    /// <summary>Creates the SPNEGO mechanism (<c>GSS-SPNEGO</c>): Kerberos with an NTLM fallback chosen by the provider.</summary>
    /// <param name="servicePrincipal">The server's service principal.</param>
    /// <param name="credential">The credential, or null for the current logon.</param>
    /// <returns>The mechanism.</returns>
    public static SaslNegotiate Spnego(string servicePrincipal, NetworkCredential? credential = null) =>
        new("GSS-SPNEGO", false, servicePrincipal, credential, null);

    /// <inheritdoc />
    public override string Name => _name;

    /// <inheritdoc />
    public override byte[]? GetInitialResponse() => Step([]);

    /// <inheritdoc />
    public override byte[] Respond(ReadOnlySpan<byte> challenge) => Step(challenge);

    /// <inheritdoc />
    public override void Reset()
    {
        _auth?.Dispose();
        _auth = null;
        _finishedGss = false;
        _ntlmAuthenticateSent = false;
    }

    internal override void Begin() => Reset();

    // GSSAPI (RFC 4752 §3.1): after the security context is established the server sends the layers it offers and the client
    // answers with its choice and the authorization identity. The exchange has not ended before that answer.
    //
    // GSS-SPNEGO has no such step, but the acceptor always has a last token when it completes (RFC 4178 §3.2, §5), and SMTP, IMAP
    // and POP3 cannot carry it in the success reply, so it comes as a challenge (RFC 4422 §3.6) and the context is complete before
    // success. The one exception taken is NTLM, where the client speaks last: Microsoft's SPNEGO example over SMTP (MS-SSEAN
    // §4.1) shows success straight after the client's last token. NTLM does not authenticate the server, so nothing that
    // was to be checked is lost beyond the integrity check of the mechanism list.
    internal override string? Unfinished => _gssapi
        ? _finishedGss ? null : "before the GSSAPI security-layer exchange (RFC 4752 §3.1), so no authorization identity was sent."
        : _auth is { IsAuthenticated: true } || _ntlmAuthenticateSent ? null : "before the security context was complete (RFC 4178 §5).";

    private byte[] Step(ReadOnlySpan<byte> challenge)
    {
        if (_finishedGss)
        {
            throw new SaslException("GSSAPI: unexpected challenge after the security-layer exchange.");
        }

        _auth ??= CreateContext(new NegotiateAuthenticationClientOptions
        {
            Package = _gssapi ? "Kerberos" : "Negotiate",
            Credential = _credential ?? CredentialCache.DefaultNetworkCredentials,
            TargetName = _servicePrincipal,
            RequiredProtectionLevel = ProtectionLevel.None,
        });

        if (!_auth.IsAuthenticated)
        {
            byte[]? blob = _auth.GetOutgoingBlob(challenge, out NegotiateAuthenticationStatusCode status);
            if (status is not (NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded))
            {
                throw new SaslException(_name + ": the security provider refused the exchange (" + status + ").");
            }

            // MS-NLMP 2.2.1.3: an AUTHENTICATE_MESSAGE, bare or inside a SPNEGO token, starts "NTLMSSP\0" and type 3.
            _ntlmAuthenticateSent = blob.AsSpan().IndexOf("NTLMSSP\0\u0003\0\0\0"u8) >= 0;
            return blob ?? [];
        }

        if (!_gssapi)
        {
            return [];
        }

        // RFC 4752 §3.1: the server sends a wrapped octet: the security layers it offers (bitmask, 1 = none) and its maximum buffer.
        // We ask for no layer (0x01), buffer size zero, and append the authorization identity, wrapped without encryption.
        var unwrapped = new ArrayBufferWriter<byte>();
        NegotiateAuthenticationStatusCode u = _auth.Unwrap(challenge, unwrapped);
        if (u != NegotiateAuthenticationStatusCode.Completed || unwrapped.WrittenCount < 4 || (unwrapped.WrittenSpan[0] & 1) == 0)
        {
            throw new SaslException("GSSAPI: the server does not offer the no-security-layer option, or its message could not be unwrapped.");
        }

        byte[] reply = [1, 0, 0, 0, .. Encoding.UTF8.GetBytes(_authorizationId ?? "")];
        var wrapped = new ArrayBufferWriter<byte>();
        NegotiateAuthenticationStatusCode w = _auth.Wrap(reply, wrapped);
        if (w != NegotiateAuthenticationStatusCode.Completed)
        {
            throw new SaslException("GSSAPI: wrapping the final message failed (" + w + ").");
        }

        _finishedGss = true;
        return wrapped.WrittenSpan.ToArray();
    }
}
