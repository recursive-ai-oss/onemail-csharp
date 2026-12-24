using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Msg;

namespace RecursiveAI.OneMail.Conversion;

// What a reader could not give a conversion whole. The conversion writes what it was given, so without these entries a damaged source
// would pass for a whole one. MAPI values are read on demand, so ask after the conversion has read them.
internal static class SourceLosses
{
    private const int MaxDepth = 64;

    /// <summary>The name of the entry for a store item whose blocks failed their checks: nothing is known to be missing.</summary>
    public const string DamagedBlocks = "DamagedBlocks";

    public static void Add(MapiMessage message, LossReport report) => Walk(message, report, string.Empty, new EmbeddedExpansion(message), 0);

    public static void Add(MimeEntity message, LossReport report)
    {
        if (message.IsTruncated)
        {
            report.Add("mime", "(message)", LossKind.Dropped, "SourceTruncated", "The source is longer than the reader's size limit (MimeLimits.MaxTotalBytes); everything after the limit is missing.");
        }

        AddStripped(message, report, 0);
    }

    // Apple Mail keeps a .partial.emlx message's attachments beside it: the part stays, with no body.
    private static void AddStripped(MimeEntity entity, LossReport report, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        switch (entity)
        {
            case MimeMultipart multipart:
                foreach (MimeEntity child in multipart.Children)
                {
                    AddStripped(child, report, depth + 1);
                }

                break;
            case MimeMessagePart { Message: { } inner }:
                AddStripped(inner, report, depth + 1);
                break;
            case MimePart part when MimeMailItem.IsStripped(part):
                report.Add("mime", part.FileName ?? "attachment", LossKind.Dropped, "AttachmentWithoutData", "The message names content kept outside it (X-Apple-Content-Length with an empty body); the data is not written.");
                break;
        }
    }

    /// <summary>Whether a reader's defect says that something the source held is absent or shortened.</summary>
    public static bool IsLoss(in MapiDefect defect) => defect.Kind switch
    {
        MapiDefectKind.LimitReached or MapiDefectKind.PropertyStreamMissing or MapiDefectKind.PropertyStreamTruncated
            or MapiDefectKind.ValueStreamMissing or MapiDefectKind.MultiValueLengthMismatch or MapiDefectKind.MultiValueStreamMissing
            or MapiDefectKind.RecipientCountMismatch or MapiDefectKind.AttachmentCountMismatch or MapiDefectKind.EmbeddedObjectMissing
            or MapiDefectKind.EmbeddingTooDeep or MapiDefectKind.NodeMissing or MapiDefectKind.ContextUnreadable
            or MapiDefectKind.ValueUnreadable or MapiDefectKind.StreamDamaged or MapiDefectKind.CompoundFileDamage => true,
        MapiDefectKind.LowerLayerDefect => IsLowerLoss(defect.Detail),
        _ => false,
    };

    // The detail starts with the lower layer's own name for the defect (lists-tables-properties, or TNEF).
    private static bool IsLowerLoss(string detail)
    {
        int colon = detail.IndexOf(':', StringComparison.Ordinal);
        return (colon < 0 ? detail : detail[..colon]) is "NodeNotFound" or "HeapUnreadable" or "HeapBadHeader" or "HeapBlockMissing" or "HidInvalid"
            or "SubnodeMissing" or "SubnodesUnreadable" or "ValueUnreadable" or "BthTooDeep" or "BthTooManyNodes" or "TcRowOutOfRange"
            or "AttributeTruncated" or "PropertyListTruncated" or "LimitReached" or "EmbeddedMessageInvalid" or "EmbeddingTooDeep";
    }

    private static void Walk(MapiMessage message, LossReport report, string path, EmbeddedExpansion expansion, int depth)
    {
        // The lists first: loading them is what finds their defects.
        IReadOnlyList<MapiRecipient> recipients = message.Recipients;
        IReadOnlyList<MapiAttachment> attachments = message.Attachments;
        Object(message, report, path);
        foreach (MapiRecipient r in recipients)
        {
            Object(r, report, Join(path, "recipient"));
        }

        for (int i = 0; i < attachments.Count; i++)
        {
            MapiAttachment a = attachments[i];
            string where = Join(path, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"attachment[{i}]"));
            MapiMessage? embedded = a.EmbeddedMessage;
            if (embedded is null && a.Properties.Get(MapiPid.AttachDataBinary, MapiType.Binary) is { } data && CarriedContent.IsCut(a, data))
            {
                string name = a.GetString(MapiPid.AttachLongFilename) ?? a.GetString(MapiPid.AttachFilename) ?? a.GetString(MapiPid.DisplayName) ?? "attachment";
                report.Add("mapi", name, LossKind.Dropped, "AttachmentIncomplete", "The source no longer holds the attachment's data whole; what is left of it, if anything, is all there is.", where);
            }

            Object(a, report, where);
            if (embedded is not null && depth < MaxDepth && expansion.Enter(embedded) == EmbeddedRefusal.None)
            {
                Walk(embedded, report, Join(where, "message"), expansion, depth + 1);
                expansion.Leave(embedded);
            }
        }

        // Asked last, when everything has been read. The messages embedded in one share its record.
        if (depth == 0 && message is Pst.Messaging.PstMessage { Budget.Damaged: true })
        {
            report.Add("mapi", DamagedBlocks, LossKind.Approximated, "SourceDamaged", "A block read for this item failed its checks; the content is carried as read and may be wrong.", path);
        }
    }

    private static void Object(MapiObject o, LossReport report, string path)
    {
        foreach (MapiProperty p in o.Properties)
        {
            if (p.Source is MsgStreamValue { IsCut: true } && p.Id != MapiPid.AttachDataBinary)
            {
                report.Add("mapi", p.Tag.ToString(), LossKind.Dropped, "SourceDamaged", "The value is shorter than the source says it is.", path);
            }
        }

        foreach (MapiDefect d in o.Defects)
        {
            if (IsLoss(d))
            {
                string code = d.Kind == MapiDefectKind.LimitReached ? "SourceLimit" : "SourceDamaged";
                report.Add("mapi", d.Kind.ToString(), LossKind.Dropped, code, "Part of the source was not read: " + d.Location + ": " + d.Detail, path);
            }
        }
    }

    private static string Join(string path, string part) => path.Length == 0 ? part : path + "/" + part;
}
