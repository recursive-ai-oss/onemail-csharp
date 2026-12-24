using RecursiveAI.OneCrypto.OpenPgp;

namespace RecursiveAI.OneMail.Cryptography.OpenPgp;

/// <summary>
/// Joins the copies of a certificate (the same primary key fingerprint, never an address or a key ID) before anything is judged, so that a revocation in any copy
/// counts and the newest self-signature decides. A <see cref="PgpCertificate"/> knows only what it holds: judged alone, an old copy keeps a revoked key in use.
/// </summary>
internal static class PgpKeyCopies
{
    /// <summary>One certificate per primary key, in the order of first appearance. A key given once is returned as the object passed in.</summary>
    public static List<PgpCertificate> Join(IEnumerable<PgpCertificate> certificates)
    {
        var groups = new Dictionary<string, List<PgpCertificate>>(StringComparer.Ordinal);
        var order = new List<List<PgpCertificate>>();
        foreach (PgpCertificate c in certificates)
        {
            string id = Convert.ToHexString(c.Fingerprint);
            if (!groups.TryGetValue(id, out List<PgpCertificate>? copies))
            {
                groups[id] = copies = [];
                order.Add(copies);
            }

            copies.Add(c);
        }

        return [.. order.Select(Merge)];
    }

    /// <summary><paramref name="certificate"/> with what its other copies among <paramref name="others"/> hold. Its secret key material stays; none is gained.</summary>
    public static PgpCertificate With(PgpCertificate certificate, IEnumerable<PgpCertificate> others)
    {
        byte[] id = certificate.Fingerprint;
        List<PgpCertificate> copies = [.. others.Where(o => !ReferenceEquals(o, certificate) && o.Fingerprint.AsSpan().SequenceEqual(id))];
        return copies.Count == 0 ? certificate : PgpKeyEditor.Merge(certificate, Merge(copies));
    }

    /// <summary>Refuses a signing key that is not valid once the other copies of its certificate, among the signers' and <paramref name="others"/>, are counted.</summary>
    public static void RefuseSigners(IReadOnlyList<PgpSecretKey> signers, IReadOnlyList<PgpCertificate> others, DateTimeOffset now)
    {
        List<PgpCertificate> all = [.. signers.Select(static s => s.Key.Certificate), .. others];
        foreach (PgpSecretKey signer in signers)
        {
            PgpCertificate joined = With(signer.Key.Certificate, all);
            if (!ReferenceEquals(joined, signer.Key.Certificate) && joined.FindKey(signer.Key.Fingerprint)?.StateAt(now) is not { IsValid: true })
            {
                throw new PgpException(PgpFailure.KeyCannotPerform, "A signing key is not valid when the copies of its certificate are counted together: " + Convert.ToHexString(signer.Key.Fingerprint));
            }
        }
    }

    /// <summary>Merges in pairs, then pairs of pairs, so that many copies are not each merged into one growing certificate.</summary>
    private static PgpCertificate Merge(List<PgpCertificate> copies)
    {
        while (copies.Count > 1)
        {
            var next = new List<PgpCertificate>((copies.Count + 1) / 2);
            for (int i = 0; i < copies.Count; i += 2)
            {
                next.Add(i + 1 < copies.Count ? PgpKeyEditor.Merge(copies[i], copies[i + 1]) : copies[i]);
            }

            copies = next;
        }

        return copies[0];
    }
}
