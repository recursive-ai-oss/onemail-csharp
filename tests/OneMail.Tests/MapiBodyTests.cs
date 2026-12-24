using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Msg;
using RecursiveAI.OneMail.Tests.Msg;

namespace RecursiveAI.OneMail.Tests;

/// <summary>Bodies and values read as the file holds them.</summary>
public class MapiBodyTests
{
    [Theory]
    [InlineData(1200, 0)]
    [InlineData(1200, 1)]
    [InlineData(1200, 2)]
    [InlineData(1201, 0)]
    [InlineData(1201, 2)]
    public void Utf16HtmlKeepsItsLastCharacter(int codePage, int zeros)
    {
        const string html = "<p>hi</p>";
        byte[] bytes = [.. (codePage == 1200 ? Encoding.Unicode : Encoding.BigEndianUnicode).GetBytes(html), .. new byte[zeros]];
        var m = new MapiMessage();
        m.Properties.Set(MapiProperty.Create(new MapiTag(0x1013_0102), bytes));
        m.Properties.Set(MapiProperty.Create(new MapiTag(0x3FDE_0003), BitConverter.GetBytes(codePage)));

        MailBody body = new MapiMailItem(m, default).HtmlBody!;
        Assert.Equal(html, body.ReadText());
        Assert.StartsWith("utf-16", body.Charset, StringComparison.Ordinal);
    }

    [Fact]
    public void AStreamBesideAFixedValueIsNotASecondValue()
    {
        var message = new BuildObject();
        message.Props.Add(new BuildProp(0x0E08_0003, 77));
        (List<(string Path, byte[] Data)> streams, List<string> empty) = MsgTestBuilder.BuildStreams(message);
        streams.Add(("__substg1.0_0E080003", [1, 0, 0, 0]));

        using MsgFile f = MsgTestHelpers.Open(MsgTestBuilder.Pack(streams, empty));
        Assert.Equal(77, f.Message.Properties.Get(0x0E08, MapiType.Integer32)!.AsInt32());
        Assert.Single(f.Message.Properties, p => p.Tag.Id == 0x0E08);
        Assert.Contains(f.Message.Defects, d => d.Kind == MapiDefectKind.UnreferencedStream);
    }
}
