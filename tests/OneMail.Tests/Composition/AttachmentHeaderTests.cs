using System.Text;
using RecursiveAI.OneMail.Composition;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Tests.Pst;

namespace RecursiveAI.OneMail.Tests.Composition;

/// <summary>A forwarded attachment that loses its Content-ID or media type says so.</summary>
public class AttachmentHeaderTests
{
    private static ComposedMessage Forward(string contentId, string type)
    {
        MapiMessage m = PstBuilderTests.Message("s", 1, 0, "body");
        var a = new MapiAttachment(m);
        void Set(ushort id, string value) => a.Properties.Add(MapiProperty.Create(new MapiTag(id, MapiType.UnicodeString), Encoding.Unicode.GetBytes(value)));
        a.Properties.Add(MapiProperty.Create(new MapiTag(MapiPid.AttachMethod, MapiType.Integer32), BitConverter.GetBytes(1)));
        a.Properties.Add(MapiProperty.Create(new MapiTag(MapiPid.AttachDataBinary, MapiType.Binary), new byte[] { 1, 2, 3 }));
        Set(MapiPid.AttachLongFilename, "a.bin");
        Set(0x3712, contentId);
        Set(0x370E, type);
        m.AddAttachment(a);
        return new MapiMailItem(m, default).CreateForward(new CompositionOptions { From = new MailAddress(null, "me@y.example") });
    }

    [Theory]
    [InlineData(1100, 10, true)]
    [InlineData(10, 300, true)]
    [InlineData(10, 10, false)]
    public void AHeaderThatCannotBeCarriedIsReported(int idLength, int subtypeLength, bool reported)
    {
        string id = new string('i', idLength) + "@x.example";
        ComposedMessage c = Forward(id, "application/" + new string('t', subtypeLength));

        CompositionDefect[] found = [.. c.Defects.Where(static d => d.Kind == CompositionDefectKind.AttachmentHeaderNotCarried)];
        Assert.Equal(reported ? ["a.bin"] : [], found.Select(static d => d.Detail));
        Assert.Equal(3, Assert.Single(MimeMailItem.Parse(c.Message.ToArray()).Attachments).Size);
    }
}
