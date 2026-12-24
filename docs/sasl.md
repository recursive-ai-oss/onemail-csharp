# SASL (`RecursiveAI.OneMail.Client.Sasl`)

One mechanism object per authentication attempt; the same objects serve SMTP (RFC 4954), IMAP (RFC 3501 `AUTHENTICATE`, with SASL-IR, RFC 4959) and POP3 (RFC 5034). The protocol layer carries the bytes (base64 on the wire, `=` for an empty initial response, `*` to cancel); a mechanism only turns challenges into responses (`GetInitialResponse`, `Respond`, `Reset`). `RequiresEncryption` and `IsLegacy` tell the selection what to avoid. An initial response that would take the `AUTH` line, CRLF included, past 512 octets on SMTP (RFC 4954 §4) or 255 on POP3 (RFC 5034 §4) is not sent on it: the command goes alone and the response answers the server's empty challenge.

| Mechanism | Class | Notes |
|---|---|---|
| PLAIN (RFC 4616) | `SaslPlain` | needs an encrypted connection |
| LOGIN | `SaslLogin` | not an RFC; two prompts answered in order; legacy; needs an encrypted connection |
| CRAM-MD5 (RFC 2195) | `SaslCramMd5` | legacy: HMAC-MD5 lets a recorded exchange be guessed offline; works without TLS |
| SCRAM-SHA-1, SCRAM-SHA-256 (RFC 5802, 7677) and `-PLUS` | `SaslScram` | the client checks the server's proof; iteration count limited to 1,048,576; password through SASLprep (NFKC, mapped spaces and "mapped to nothing" characters, control characters refused; the full prohibited-code-point tables are not applied) |
| XOAUTH2 | `SaslXOAuth2` | bearer token supplied by the caller |
| OAUTHBEARER (RFC 7628) | `SaslOAuthBearer` | bearer token supplied by the caller; `host`/`port` sent when given |
| NTLM (MS-NLMP) | `SaslNtlm` | NTLMv2 only (never LM or NTLMv1); our own `Md4` for the password hash; no signing or sealing negotiated; legacy; needs an encrypted connection |
| GSSAPI (RFC 4752), GSS-SPNEGO | `SaslNegotiate` | through `System.Net.Security.NegotiateAuthentication`; no security layer (TLS protects the session); needs the platform's Kerberos stack |

## Limits of an exchange

A server may send only so many challenges in one exchange, readable or not: PLAIN and CRAM-MD5 3; LOGIN, XOAUTH2, OAUTHBEARER and NTLM 4; SCRAM 5; GSSAPI, GSS-SPNEGO and a mechanism of the caller's own 32. That is what each mechanism needs, with room for an extra empty challenge or an error challenge. One more and the sign-in fails with `SaslException` (`SmtpAuthenticationException` from `SmtpClient`) and the connection is closed.

Cancelling ends `AuthenticateAsync`, whether the server is silent or keeps sending, and closes the connection. A silent server also runs into `ReadTimeout`, in the synchronous calls too (on a stream you passed to `ProtocolConnection.FromStream`, a synchronous read waits as long as the stream does). The time-out is per read, so it does not end an IMAP server that keeps sending untagged responses; cancellation does.

## When a success reply counts

A success reply counts only once the client has sent what identifies it and checked what the mechanism has it check:

- **SCRAM** (RFC 5802 §3, §5): the server sends its signature as a challenge and the client checks it.
- **GSSAPI** (RFC 4752 §3.1): after the security context is established, the server sends the security layers it offers, and the client answers with its choice (none) and the authorization identity. This holds whether or not an identity was asked for, and whether the context took one round or two. A further challenge after the answer is refused.
- **GSS-SPNEGO** (RFC 4178): the security context is complete. The server's last token must arrive as a challenge, because SMTP, IMAP and POP3 carry nothing with success (RFC 4422 §3.6, RFC 4954 §4, RFC 5034 §4). One exception: with NTLM the client speaks last, and success is also taken straight after its AUTHENTICATE_MESSAGE (Microsoft's example, MS-SSEAN §4.1, shows that order). NTLM proves nothing about the server either way.
- **NTLM**: the AUTHENTICATE_MESSAGE has been sent. **LOGIN**: the password has been sent.
- **Every mechanism**: at least one response has gone to the server. This covers PLAIN, CRAM-MD5, XOAUTH2 and OAUTHBEARER, which are otherwise complete with that one response and check nothing from the server: a success reply to an `AUTH` command that carried no initial response is refused.

If SMTP, IMAP or POP3 report success earlier, the sign-in fails. So does a message the mechanism refuses: a SCRAM proof that is wrong or missing, a server error in its place, a nonce that does not extend the client's, an iteration count outside 1 to 1,048,576. Either way the caller gets `SaslException` (`SmtpAuthenticationException` from `SmtpClient`) and the connection is closed, because the server may already treat the session as signed in. A failure reply at any point is reported as usual. A SCRAM mechanism draws a new client nonce for every exchange (RFC 5802 §5.1), unless one was fixed for test vectors.

## Weak primitives

CRAM-MD5 and NTLMv2 are defined on HMAC-MD5, and SCRAM-SHA-1 on HMAC-SHA-1. The analyzer rules against MD5 and SHA-1 (CA5350, CA5351) are suppressed in one place, the internal `ProtocolHashes` class, and nowhere else; no other code in the library uses MD5 or SHA-1. Mechanism selection never prefers these over a stronger mechanism the server offers.

## Channel binding

`-PLUS` mechanisms bind the login to the TLS session. The binding is `tls-server-end-point` (RFC 5929 §4): the hash of the server certificate, using the hash of the certificate's signature algorithm with MD5 and SHA-1 replaced by SHA-256; an RSASSA-PSS certificate names its hash in the signature parameters (`SaslChannelBinding.From(connection)`). `tls-exporter` (RFC 9266), which servers should prefer for TLS 1.3, needs the exporter secret, which `SslStream` does not expose, so it is not offered; `tls-unique` is not used (TLS 1.2 only). When the connection has a binding but the server did not offer the `-PLUS` form, the plain SCRAM mechanism announces `y` (RFC 5802 §6) so a server that supports binding can detect that the offer was stripped.

## Selection

`SaslMechanisms.Select(offered, credentials, connection, service, host, port)` returns the mechanisms to try, strongest first, from what the server offered and what `SaslCredentials` holds:

1. SCRAM-SHA-256-PLUS, SCRAM-SHA-1-PLUS (password and a TLS connection)
2. OAUTHBEARER, XOAUTH2 (a user name and an `AccessToken`; see below for `AuthorizationId`)
3. SCRAM-SHA-256, SCRAM-SHA-1
4. GSSAPI, GSS-SPNEGO (`UsePlatformCredentials`)
5. NTLM, CRAM-MD5 (legacy; `AllowLegacy`, default true)
6. PLAIN, LOGIN

### Acting as another identity

`SaslCredentials.AuthorizationId` names the identity to act as (RFC 4422 §3.4.1).

| Value | Meaning |
|---|---|
| null or empty | no request; nothing is left out and no identity is sent |
| equal to `UserName`, character for character | no other identity is asked for; nothing is left out, and PLAIN, SCRAM, OAUTHBEARER and GSSAPI send it |
| anything else | only mechanisms that send it are used: SCRAM, OAUTHBEARER (RFC 7628 §3.1), GSSAPI (RFC 4752 §3.1), PLAIN (RFC 4616) |

XOAUTH2, NTLM, CRAM-MD5, LOGIN and GSS-SPNEGO cannot send it. GSS-SPNEGO signs in with the platform identity, so it compares the value with the user name of `PlatformCredential` when that has one, and with `UserName` otherwise. OAUTHBEARER sends the `AuthorizationId`, or `UserName` without one.

When nothing is left, authentication fails: `SmtpClient` throws `SmtpAuthenticationException` saying why, without sending `AUTH`. With IMAP and POP3 the caller runs `Select` itself and must treat an empty list as failure; `ImapClient.AuthenticateAsync(preferences)` throws `NotSupportedException` for one. `LoginAsync` (IMAP, POP3) and `ApopAsync` take only a user name and password and sign in as that user. A `MechanismSelector` or a mechanism you construct yourself is run as given.

A mechanism that needs encryption is left out on an unencrypted connection unless `AllowInsecure` is set. If the list is empty the caller gets an error naming what the server offered. Token acquisition and refresh are the caller's job.

## Test vectors

`tests/OneMail.Tests/Client/SaslTests.cs`: RFC 1320 (MD4, the seven test suite strings), RFC 2195 (CRAM-MD5), RFC 5802 §5 (SCRAM-SHA-1 client messages and server signature), RFC 7677 §3 (SCRAM-SHA-256), MS-NLMP §4.2.4 (NTLMv2: NTOWFv2 input, LMv2 response, NTProofStr and the `temp` blob from the example challenge), plus hostile challenges for SCRAM and NTLM. The fuzz target `sasl-challenge` feeds server messages to every mechanism; only `SaslException` may come out.

## Provider notes

The settings below are what the providers publish; they were not exercised against live accounts. Basic (password) sign-in is being withdrawn by several providers, so prefer tokens where they offer them.

- **Gmail** (`smtp.gmail.com`, 465 implicit TLS or 587 STARTTLS; IMAP `imap.gmail.com:993`): OAuth 2.0 with the scope `https://mail.google.com/` and XOAUTH2 (or OAUTHBEARER). App passwords (an account with 2-step verification) work with PLAIN/LOGIN.
- **Outlook.com and Microsoft 365** (`smtp.office365.com:587` STARTTLS; IMAP `outlook.office365.com:993`): OAuth 2.0 through Microsoft Entra ID with XOAUTH2, scopes `https://outlook.office.com/SMTP.Send` and `https://outlook.office.com/IMAP.AccessAsUser.All` (plus `offline_access` for refresh tokens). Basic authentication is disabled for most tenants and for outlook.com personal accounts.
- **Yahoo Mail** (`smtp.mail.yahoo.com`, 465/587; IMAP `imap.mail.yahoo.com:993`): app passwords (account security page) with PLAIN or LOGIN; OAuth is limited to approved partners.
- **iCloud Mail** (`smtp.mail.me.com:587` STARTTLS; IMAP `imap.mail.me.com:993`): app-specific passwords with PLAIN or LOGIN; the user name is the full iCloud address.

Pass the token as `SaslCredentials.AccessToken` with `UserName` set to the mailbox address, and the client offers OAUTHBEARER or XOAUTH2, whichever the server lists.
