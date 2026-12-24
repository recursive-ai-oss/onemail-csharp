using RecursiveAI.OneCrypto.OpenPgp;
using RecursiveAI.OneCrypto.Online;
using RecursiveAI.OneMail.Cryptography.OpenPgp;
using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Tests.Cryptography;

/// <summary>Several copies of one certificate count together, whatever their order and wherever they come from.</summary>
public class PgpKeyCopiesTests
{
    private const string Heidi = "heidi@example.org";

    private static readonly PgpCertificate Old = PgpFixtures.Key(Heidi);
    private static readonly PgpCertificate Bob = PgpFixtures.Key("bob@example.org");
    private static readonly DateTimeOffset Now = PgpFixtures.Now;

    private static PgpCertificate Revoked(PgpRevocationReason reason = PgpRevocationReason.Compromised) =>
        PgpKeyEditor.RevokeKey(Old, PgpSecretKey.Unlock(Old.Primary), reason, "gone", Now.AddDays(-30)).ToPublicCertificate();

    private static PgpCertificate[] Order(bool revokedFirst, PgpCertificate old, PgpCertificate changed) => revokedFirst ? [changed, old] : [old, changed];

    private static MimeEntity Signed(PgpCertificate signer) => PgpFixtures.Message(
        PgpMimeSigner.SignDetached(PgpFixtures.Text("Hello.\r\n"), new PgpMimeSignOptions { Now = Now.AddDays(-1), Signers = [PgpFixtures.Signer(signer)] }), from: Heidi);

    private static PgpResult Verify(MimeEntity message, params PgpCertificate[] certificates) =>
        PgpMimeProcessor.Open(PgpFixtures.Reparse(message), new PgpOpenOptions { Now = Now, Certificates = certificates });

    private static void AssertNotValid(PgpResult result)
    {
        Assert.Equal(PgpStatus.KeyNotValid, Assert.Single(result.Layers).Status);
        Assert.False(result.IsAuthenticated);
        Assert.False(result.IsSenderAuthenticated);
    }

    private static MimeMultipart Encrypt(params PgpCertificate[] recipients) =>
        PgpMimeEncryptor.Encrypt(PgpFixtures.Text("Secret.\r\n"), new PgpMimeEncryptOptions { Now = Now, Recipients = recipients });

    private static Task<(IReadOnlyList<PgpCertificate> Certificates, IReadOnlyList<string> Missing)> Resolve(IPgpKeySource source, params string[] addresses) =>
        PgpKeySource.ResolveRecipientsAsync(source, addresses, Now, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(PgpRevocationReason.Compromised, false)]
    [InlineData(PgpRevocationReason.Compromised, true)]
    [InlineData(PgpRevocationReason.Superseded, false)]
    [InlineData(PgpRevocationReason.Superseded, true)]
    public void ASignatureByARevokedKeyIsNotValidBesideAnOlderCopy(PgpRevocationReason reason, bool revokedFirst)
    {
        MimeEntity message = Signed(Old);
        Assert.True(Verify(message, Old.ToPublicCertificate()).IsSenderAuthenticated);
        AssertNotValid(Verify(message, Order(revokedFirst, Old.ToPublicCertificate(), Revoked(reason))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void TheRevocationCountsAmongThreeCopies(int position)
    {
        PgpCertificate renamed = PgpKeyEditor.AddUserId(Old, PgpSecretKey.Unlock(Old.Primary), "Heidi <heidi@example.net>", Now.AddDays(-60)).ToPublicCertificate();
        List<PgpCertificate> copies = [Old.ToPublicCertificate(), renamed];
        copies.Insert(position, Revoked());
        AssertNotValid(Verify(Signed(Old), [.. copies]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARevokedKeyIsNotARecipientBesideAnOlderCopy(bool revokedFirst)
    {
        PgpCertificate[] copies = Order(revokedFirst, Old.ToPublicCertificate(), Revoked());
        (IReadOnlyList<PgpCertificate> usable, IReadOnlyList<string> missing) = await Resolve(PgpKeySource.FromCertificates(copies), Heidi);
        Assert.Empty(usable);
        Assert.Equal([Heidi], missing);
        Assert.Throws<PgpException>(() => Encrypt(copies));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARevokedEncryptionSubkeyIsNotUsedBesideAnOlderCopy(bool revokedFirst)
    {
        PgpKey subkey = Old.Keys.Single(k => !k.IsPrimary && (k.StateAt(Now).Usage & PgpKeyUsage.EncryptCommunications) != 0);
        PgpCertificate changed = PgpKeyEditor.RevokeSubkey(Old, PgpSecretKey.Unlock(Old.Primary), subkey.Fingerprint, PgpRevocationReason.Compromised, "gone", Now.AddDays(-30)).ToPublicCertificate();
        PgpCertificate[] copies = Order(revokedFirst, Old.ToPublicCertificate(), changed);
        Assert.Equal([Heidi], (await Resolve(PgpKeySource.FromCertificates(copies), Heidi)).Missing);
        Assert.Throws<PgpException>(() => Encrypt(copies));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASignatureByARevokedSubkeyIsNotValidBesideAnOlderCopy(bool revokedFirst)
    {
        PgpSecretKey primary = PgpSecretKey.Unlock(Old.Primary);
        PgpCertificate withSigner = PgpKeyEditor.AddSubkey(Old, primary, PgpSubkeyKind.Signing, Now.AddDays(-90), null);
        PgpKey subkey = withSigner.FindSigningKey(Now)!;
        Assert.False(subkey.IsPrimary);
        MimeEntity message = Signed(withSigner);
        PgpCertificate changed = PgpKeyEditor.RevokeSubkey(withSigner, PgpSecretKey.Unlock(withSigner.Primary), subkey.Fingerprint, PgpRevocationReason.Compromised, "gone", Now.AddDays(-30)).ToPublicCertificate();
        Assert.True(Verify(message, withSigner.ToPublicCertificate()).IsSenderAuthenticated);
        AssertNotValid(Verify(message, Order(revokedFirst, withSigner.ToPublicCertificate(), changed)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExtendedCopyKeepsAKeyUsableBesideTheExpiredOne(bool extendedFirst)
    {
        PgpCertificate expired = PgpKeyGenerator.Generate(new PgpKeyGenerationOptions { Now = Now.AddDays(-150), UserIds = ["Test <" + Heidi + ">"], ValidFor = TimeSpan.FromDays(100) });
        PgpCertificate extended = expired;
        foreach (PgpKey k in expired.Keys)
        {
            extended = PgpKeyEditor.SetExpiry(extended, PgpSecretKey.Unlock(expired.Primary), Now.AddDays(365), Now.AddDays(-60), k.IsPrimary ? null : extended.FindKey(k.Fingerprint));
        }

        Assert.Equal([Heidi], (await Resolve(PgpKeySource.FromCertificates([expired.ToPublicCertificate()]), Heidi)).Missing);
        PgpCertificate[] copies = Order(extendedFirst, expired.ToPublicCertificate(), extended.ToPublicCertificate());
        (IReadOnlyList<PgpCertificate> usable, IReadOnlyList<string> missing) = await Resolve(PgpKeySource.FromCertificates(copies), Heidi);
        Assert.Empty(missing);
        Encrypt(Assert.Single(usable));
        Encrypt(copies);
        var message = PgpFixtures.Message(
            PgpMimeSigner.SignDetached(PgpFixtures.Text("Hello.\r\n"), new PgpMimeSignOptions { Now = Now.AddDays(-1), Signers = [PgpSecretKey.Unlock(extended.FindSigningKey(Now)!)] }), from: Heidi);
        Assert.True(Verify(message, copies).IsSenderAuthenticated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARevocationCountsAcrossTheCallersListAndItsSecretKeys(bool secretIsRevoked)
    {
        PgpCertificate revoked = PgpKeyEditor.RevokeKey(Old, PgpSecretKey.Unlock(Old.Primary), PgpRevocationReason.Compromised, "gone", Now.AddDays(-30));
        PgpResult result = PgpMimeProcessor.Open(PgpFixtures.Reparse(Signed(Old)), new PgpOpenOptions
        {
            Now = Now,
            Certificates = [secretIsRevoked ? Old.ToPublicCertificate() : revoked.ToPublicCertificate()],
            SecretKeys = [secretIsRevoked ? revoked : Old],
        });
        AssertNotValid(result);
    }

    [Fact]
    public void MailForARevokedKeyStillDecrypts()
    {
        MimeMultipart encrypted = Encrypt(Old.ToPublicCertificate());
        PgpResult result = PgpMimeProcessor.Open(PgpFixtures.Reparse(PgpFixtures.Message(encrypted)), new PgpOpenOptions { Now = Now, Certificates = [Revoked()], SecretKeys = [Old] });
        Assert.Equal(PgpStatus.Decrypted, Assert.Single(result.Layers).Status);
    }

    [Fact]
    public void SigningIsRefusedWhenAnotherCopyRevokesTheSigningSubkey()
    {
        PgpCertificate signer = PgpKeyEditor.AddSubkey(Old, PgpSecretKey.Unlock(Old.Primary), PgpSubkeyKind.Signing, Now.AddDays(-90), null);
        PgpKey subkey = signer.FindSigningKey(Now)!;
        PgpCertificate revoked = PgpKeyEditor.RevokeSubkey(signer, PgpSecretKey.Unlock(signer.Primary), subkey.Fingerprint, PgpRevocationReason.Compromised, "gone", Now.AddDays(-30)).ToPublicCertificate();
        PgpMimeEncryptOptions options = new() { Now = Now, Recipients = [revoked], Signers = [PgpFixtures.Signer(signer)] };
        Assert.Throws<PgpException>(() => PgpMimeEncryptor.Encrypt(PgpFixtures.Text("x\r\n"), options));
    }

    [Fact]
    public async Task CopiesFoundUnderDifferentAddressesAreJoined()
    {
        var source = new PerAddress(new() { [Heidi] = [Old.ToPublicCertificate()], ["bob@example.org"] = [Revoked(), Bob.ToPublicCertificate()] });
        (IReadOnlyList<PgpCertificate> usable, IReadOnlyList<string> missing) = await Resolve(source, Heidi, "bob@example.org");
        Assert.Equal(Bob.Fingerprint, Assert.Single(usable).Fingerprint);
        Assert.Equal([Heidi], missing);
    }

    [Fact]
    public async Task AnotherKeyForTheSameAddressIsNotJoined()
    {
        PgpCertificate other = PgpKeyGenerator.Generate(new PgpKeyGenerationOptions { Now = Now.AddDays(-90), UserIds = ["Test <" + Heidi + ">"] });
        PgpCertificate[] list = [Revoked(), other.ToPublicCertificate(), Old.ToPublicCertificate()];
        (IReadOnlyList<PgpCertificate> usable, IReadOnlyList<string> missing) = await Resolve(PgpKeySource.FromCertificates(list), Heidi);
        Assert.Equal(other.Fingerprint, Assert.Single(usable).Fingerprint);
        Assert.Empty(missing);
        Assert.Equal(2, (await PgpKeySource.FromCertificates(list).FindAsync(Heidi, TestContext.Current.CancellationToken)).Count);
        Assert.True(Verify(Signed(other), list).IsSenderAuthenticated);
    }

    [Fact]
    public void AnAutocryptCopyDoesNotReviveARevokedKey()
    {
        var header = AutocryptHeader.Create(Heidi, Old.ToPublicCertificate());
        AssertNotValid(Verify(Signed(Old), Revoked(), header.Certificate));
    }

    [Fact]
    public async Task AWebKeyDirectoryCopyDoesNotReviveARevokedKey()
    {
        string hash = WkdAddress.Parse(Heidi).Hash;
        byte[] body = [.. Old.ToPublicCertificate().ExportPublic(false), .. Revoked().ExportPublic(false)];
        var directory = new Directory(new() { ["/.well-known/openpgpkey/hu/" + hash] = body, ["/.well-known/openpgpkey/example.org/hu/" + hash] = body });
        var source = new PgpWkdKeySource(new WkdClient(new Fetcher(directory)));
        AssertNotValid(Verify(Signed(Old), [.. await source.FindAsync(Heidi, TestContext.Current.CancellationToken)]));
        Assert.Equal([Heidi], (await Resolve(source, Heidi)).Missing);
    }

    [Fact]
    public void TheCopiesAttachedToAMessageCountTogetherWhenPassedBack()
    {
        var part = new MimePart("application/pgp-keys");
        part.SetDecodedContent([.. Old.ToPublicCertificate().ExportPublic(false), .. Revoked().ExportPublic(false)], RecursiveAI.OneMail.Mime.Transfer.ContentTransferEncoding.Base64);
        PgpResult result = PgpMimeProcessor.Open(PgpFixtures.Reparse(PgpFixtures.Message(part)), new PgpOpenOptions { Now = Now });
        AssertNotValid(Verify(Signed(Old), [.. Assert.Single(result.AttachedKeys).Certificates]));
    }

    private sealed class PerAddress(Dictionary<string, PgpCertificate[]> keys) : IPgpKeySource
    {
        public ValueTask<IReadOnlyList<PgpCertificate>> FindAsync(string address, CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<PgpCertificate>>(keys[address]);
    }

    private sealed class Directory(Dictionary<string, byte[]> files) : ITransport
    {
        public ValueTask<TransportResponse> SendAsync(TransportRequest request, CancellationToken cancellationToken) => ValueTask.FromResult(
            files.TryGetValue(request.Uri.AbsolutePath, out byte[]? body)
                ? new TransportResponse(200, [new("Content-Type", "application/octet-stream")], new MemoryStream(body), null)
                : new TransportResponse(404, [], new MemoryStream(), null));
    }
}
