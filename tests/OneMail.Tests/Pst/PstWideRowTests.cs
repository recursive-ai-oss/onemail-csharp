using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>A message with very many recipients, each with many small properties.</summary>
public sealed class PstWideRowTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "onemail-pstwide-" + Guid.NewGuid().ToString("N") + ".pst");

    public void Dispose()
    {
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(20_000, 120)]
    [InlineData(65_000, 40)]
    public void EveryRecipientOfAWideRecipientTableIsRead(int recipients, int columns)
    {
        using (PstBuilder builder = PstBuilder.Create(_path))
        {
            var message = new MapiMessage();
            for (int i = 0; i < recipients; i++)
            {
                var recipient = new MapiRecipient(message);
                recipient.Properties.Add(MapiProperty.Create(new MapiTag(0x0C15, MapiType.Integer32), [1, 0, 0, 0]));
                for (int column = 0; column < columns; column++)
                {
                    recipient.Properties.Add(MapiProperty.Create(new MapiTag((ushort)(0x6600 + column), MapiType.Integer32), [1, 0, 0, 0]));
                }

                message.AddRecipient(recipient);
            }

            builder.IpmSubtree.CreateFolder("Inbox").AddMessage(message);
            builder.Complete();
        }

        Assert.True(PstStore.TryOpen(_path, out PstStore? store, out _));
        using (store)
        {
            Assert.Equal(recipients, store!.ReadEverything(TestContext.Current.CancellationToken).Recipients);
        }
    }
}
