using System.Buffers.Binary;
using RecursiveAI.OneMail.Msg;

namespace RecursiveAI.OneMail.Tests.Msg;

/// <summary>
/// A directory entry whose name length is right but whose closing null has been overwritten (MS-CFB 2.6.1). Recovery takes the
/// stated length, so every stream is still found by its name.
/// </summary>
public class MsgNameWithoutNullTests
{
    // Writes a space over the closing null of every directory entry but the root. Directory entries are 128 bytes, 128-byte aligned.
    private static byte[] WithoutClosingNulls(byte[] file, out int changed)
    {
        byte[] copy = (byte[])file.Clone();
        changed = 0;
        for (int at = 512; at + 128 <= copy.Length; at += 128)
        {
            // Every stream and storage of an MSG has a name beginning with two underscores.
            int length = BinaryPrimitives.ReadUInt16LittleEndian(copy.AsSpan(at + 0x40));
            if (copy.AsSpan(at, 4).SequenceEqual("_\0_\0"u8) && length is >= 6 and <= 64 && copy[at + 0x42] is 1 or 2)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(at + length - 2), ' ');
                changed++;
            }
        }

        return copy;
    }

    [Theory]
    [InlineData("recipients-attachments.msg")]
    [InlineData("recipients-embedded.msg")]
    [InlineData("all-types.msg")]
    public void RecoveryReadsEveryNameByItsStatedLength(string fixture)
    {
        byte[] intact = MsgFixtures.All()[fixture];
        byte[] damaged = WithoutClosingNulls(intact, out int changed);
        Assert.True(changed > 3);

        Assert.False(MsgFile.TryOpen(damaged, out _, out _));
        Assert.True(MsgFile.TryOpen(intact, out MsgFile? expected, out _));
        Assert.True(MsgFile.TryOpen(damaged, out MsgFile? actual, out _, new MsgReaderOptions { Recovery = true }));
        using (expected)
        using (actual)
        {
            expected.ReadEverything();
            actual.ReadEverything();
            Assert.True(actual.IsRecovered);
            Assert.Empty(MsgModelComparer.Differences(expected.Message, actual.Message));
        }
    }
}
