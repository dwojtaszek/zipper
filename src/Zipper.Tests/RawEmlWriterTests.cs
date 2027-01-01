using System.Text;
using Xunit;
using Zipper.RawCollections;

namespace Zipper.Tests;

public class RawEmlWriterTests
{
    private static readonly RawRenderer Renderer = new(RawMatter.Load("corporate-discovery"), 42, ["America/New_York", "America/New_York"]);

    private static readonly byte[] First = [0, 1, 2, 255];
    private static readonly byte[] Second = [.. Enumerable.Range(0, 500).Select(i => (byte)i)];

    [Fact]
    public void InboundCopy_KeepsEveryAttachmentNameAndByte_WithBothOffsets()
    {
        var message = Renderer.Message("A02", true, "en") with { Subject = "Vertrag für Zoë", };
        var recipient = message.To[0];

        var bytes = RawEmlWriter.Write(message, recipient, new TimeSpan(5, 30, 0), false, [("a.docx", First), ("Vertrag ü.xlsx", Second)]);
        var eml = Encoding.UTF8.GetString(bytes);

        Assert.StartsWith("Received: ", eml, StringComparison.Ordinal);
        Assert.Contains("+0530\r\nFrom: ", eml, StringComparison.Ordinal);
        Assert.Contains("\r\nDate: Mon, 04 Mar 2024 09:25:00 -0500\r\n", eml, StringComparison.Ordinal);
        Assert.Contains("\r\nSubject: =?utf-8?B?", eml, StringComparison.Ordinal);
        Assert.Contains("filename=\"a.docx\"", eml, StringComparison.Ordinal);
        Assert.Contains("filename*=utf-8''Vertrag%20%C3%BC.xlsx", eml, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(First), eml, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(Second, Base64FormattingOptions.InsertLineBreaks), eml, StringComparison.Ordinal);
        Assert.Equal(bytes, RawEmlWriter.Write(message, recipient, new TimeSpan(5, 30, 0), false, [("a.docx", First), ("Vertrag ü.xlsx", Second)]));
    }

    [Fact]
    public void SenderCopy_HasNoDeliveryTrace_AndThreadingIsOptional()
    {
        var reply = Renderer.Message("A07", false, "en");

        var plain = Encoding.UTF8.GetString(RawEmlWriter.Write(reply, null, default, false, []));
        var threaded = Encoding.UTF8.GetString(RawEmlWriter.Write(reply, null, default, true, []));

        Assert.DoesNotContain("Received:", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("In-Reply-To", plain, StringComparison.Ordinal);
        Assert.Contains($"In-Reply-To: <{reply.Quoted!.Id}>", threaded, StringComparison.Ordinal);
        var body = Encoding.UTF8.GetString(Convert.FromBase64String(plain[(plain.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..]));
        Assert.Contains("wrote:\r\n> " + reply.Quoted.Body, body, StringComparison.Ordinal);
    }

    [Fact]
    public void StandardRealism_OffersPlainAndHtml_WithQuotedPrintableText()
    {
        var message = Renderer.Message("A02", true, "en") with { Body = "Net < 92,000 für Zoë" };

        var eml = Encoding.UTF8.GetString(RawEmlWriter.Write(
            message, null, default, false, [("a.docx", First)], Zipper.Emails.MimeRealismOptions.Standard));

        Assert.Contains("multipart/mixed", eml, StringComparison.Ordinal);
        Assert.Contains("multipart/alternative", eml, StringComparison.Ordinal);
        Assert.Contains("Content-Transfer-Encoding: quoted-printable\r\n\r\nNet < 92,000 f=C3=BCr Zo=C3=AB\r\n", eml, StringComparison.Ordinal);
        Assert.Contains("<p>Net &lt; 92,000", eml, StringComparison.Ordinal);
        Assert.Contains(Convert.ToBase64String(First), eml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("subject")]
    [InlineData("name")]
    [InlineData("file")]
    public void HeaderInjection_IsRejected(string where)
    {
        var message = Renderer.Message("A02", false, "en");
        const string evil = "x\r\nBcc: evil@example.org";
        if (string.Equals(where, "subject", StringComparison.Ordinal))
        {
            message = message with { Subject = evil };
        }
        else if (string.Equals(where, "name", StringComparison.Ordinal))
        {
            message = message with { From = message.From with { Name = evil } };
        }

        Assert.Throws<ArgumentException>(() => RawEmlWriter.Write(
            message, null, default, false, string.Equals(where, "file", StringComparison.Ordinal) ? [(evil, First)] : []));
    }
}
