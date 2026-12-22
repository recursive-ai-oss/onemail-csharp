using RecursiveAI.OneMail.Client.Imap;

namespace RecursiveAI.OneMail.Tests.Client;

public partial class TlsPolicyTests
{
    // Responses that arrive in clear text ahead of the STARTTLS answer must not count afterwards, even when they carry the tags of later commands.
    [Fact]
    public async Task ImapForgetsWhatArrivedAheadOfTheStartTlsAnswer()
    {
        using var server = new Server("* OK ready\r\n", (line, secure) =>
        {
            string tag = line.Split(' ')[0];
            if (line.Contains("STARTTLS", StringComparison.Ordinal))
            {
                return ("* CAPABILITY IMAP4rev1 X-INJECTED\r\nA0003 OK [CAPABILITY IMAP4rev1 X-INJECTED] early\r\n" + tag + " OK begin\r\n", Then.Tls);
            }

            string caps = secure ? "IMAP4rev1 X-PROTECTED" : "IMAP4rev1 STARTTLS";
            return ("* CAPABILITY " + caps + "\r\n" + tag + " OK done\r\n", Then.Continue);
        });
        await using ImapClient client = await ImapClient.ConnectAsync("127.0.0.1", server.Port,
            new ImapClientOptions { StartTls = ImapStartTlsMode.Required, Connection = Transport("") }, Ct);
        Assert.True(client.IsEncrypted);
        Assert.True(client.HasCapability("X-PROTECTED"));
        Assert.False(client.HasCapability("X-INJECTED"));
        Assert.Equal("A0003 CAPABILITY", Assert.Single(server.Protected));
    }
}
