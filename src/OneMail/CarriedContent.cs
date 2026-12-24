using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Tnef;

namespace RecursiveAI.OneMail;

// What composing asks of an export it is going to carry: attachments go whole or not at all, and only as far as there is room.
internal sealed class CarriedContent(long room)
{
    private long _room = room;

    /// <summary>True once an attachment did not fit; nothing fits after it, and the export is not to be carried.</summary>
    public bool OverRoom { get; private set; }

    public bool Fits(long length)
    {
        OverRoom |= length > _room;
        return !OverRoom;
    }

    public void Take(long length) => _room -= length;

    /// <summary>
    /// True for a value of a store item that is known not to be all there, which a writer leaves out: what is left of it would pass for the whole.
    /// The last case is attachment data the heap held that could not be copied, and was kept empty.
    /// </summary>
    public static bool IsCutValue(MapiObject owner, MapiProperty p) => p.Source switch
    {
        PstLazyValue v => !v.Admit() || v.IsIncomplete || !v.Inspect().Complete,
        null => owner is MapiAttachment a && p.Id == MapiPid.AttachDataBinary && p.Tag.Type == 0x102 && IsCut(a, p),
        _ => false,
    };

    /// <summary>
    /// True when the file no longer holds the data whole, as far as that is known without reading it. A value that reads shorter than
    /// its length is for the caller to see.
    /// </summary>
    public static bool IsCut(MapiAttachment attachment, MapiProperty data)
    {
        switch (data.Source)
        {
            case TnefValueSource tnef:
                return tnef.IsCut;
            case MsgStreamValue msg:
                return msg.IsCut;
            case MsgMissingValue:
                return true;
            case PstLazyValue pst:
                // MS-PST 2.3.3.2 gives an empty value no subnode (its HNID is zero), so a subnode value with nothing in it was lost.
                // Asking for the length is what finds missing blocks.
                return data.GetByteLength() == 0 || pst.IsIncomplete;
            case null when data.GetByteLength() == 0:
                // A PST value held in the node's heap is copied when the attachment is opened; one that could not be is kept empty.
                return attachment.Defects.Any(d => d.Kind == MapiDefectKind.ValueUnreadable && d.Detail.Contains("property 0x37010102 ", StringComparison.Ordinal));
            default:
                return false;
        }
    }
}
