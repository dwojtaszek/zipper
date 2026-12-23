using System.Text;
using Zipper.ShapeCapture;

namespace Zipper.Tests;

/// <summary>
/// Twenty known structural failing deliveries for REQ-288 reproduction measurement.
/// Each case plants private-looking values that must never appear in a Shape File or
/// regenerated delivery except approved header names.
/// </summary>
internal static class ShapeCaseSet
{
    internal const string SecretClient = "AcmeCorpSecretClientName";
    internal const string SecretEmail = "Johnathan.P.Witness@example-client.test";
    internal const string SecretPath = "CUSTODIAN_ALICE/privy-matter-file.pdf";
    internal const string SecretBates = "PRIVY00001234";

    internal const char DatCol = '\x14';
    internal const char DatQuote = '\xfe';

    internal sealed record Case(string Key, string ErrorClass, string FileName, byte[] Bytes, bool HeaderApproved);

    internal static IReadOnlyList<Case> All()
    {
        var header = DatRow("CONTROL NUMBER", "FILE PATH", "PARENTDOCID");
        var good = DatRow("DOC00000001", SecretPath, "");
        var child = DatRow("DOC00000001_A001", SecretPath, "DOC00000001");
        var utf8 = Encoding.UTF8;

        return
        [
            new("ragged-column-count", ErrorClasses.RaggedColumnCount, "ragged.dat",
                utf8.GetBytes(header + "\r\n" + good + DatCol + DatQuote + SecretClient + DatQuote + "\r\n"), true),
            new("unterminated-quote", ErrorClasses.UnterminatedQuote, "unterminated.dat",
                utf8.GetBytes(header + "\r\n" + DatQuote + "DOC00000001" + DatQuote + DatCol + DatQuote + SecretPath), true),
            new("mixed-line-endings", ErrorClasses.MixedLineEndings, "mixed.dat",
                utf8.GetBytes(header + "\r\n" + good + "\n" + DatRow("DOC00000002", SecretEmail, "") + "\r\n"), true),
            new("duplicate-header", ErrorClasses.DuplicateHeader, "dup-header.dat",
                utf8.GetBytes(DatRow("CONTROL NUMBER", "CONTROL NUMBER", "FILE PATH") + "\r\n" + DatRow("DOC00000001", "DOC00000002", SecretPath) + "\r\n"), true),
            new("empty-header", ErrorClasses.EmptyHeader, "empty-header.dat",
                utf8.GetBytes(DatRow("CONTROL NUMBER", "", "FILE PATH") + "\r\n" + DatRow("DOC00000001", SecretClient, SecretPath) + "\r\n"), true),
            new("truncated-record", ErrorClasses.TruncatedRecord, "truncated.dat",
                utf8.GetBytes(header + "\r\n" + DatQuote + "DOC00000001" + DatQuote + DatCol + DatQuote + SecretPath), true),
            new("embedded-nul", ErrorClasses.EmbeddedNul, "nul.dat",
                utf8.GetBytes(header + "\r\n" + DatRow("DOC00000001", "pre\0" + SecretClient, "") + "\r\n"), true),
            new("duplicate-identity", ErrorClasses.DuplicateIdentity, "dup-id.dat",
                utf8.GetBytes(header + "\r\n" + good + "\r\n" + DatRow("DOC00000001", SecretEmail, "") + "\r\n"), true),
            new("missing-required-column", ErrorClasses.MissingRequiredColumn, "missing-id.dat",
                utf8.GetBytes(DatRow("FILE PATH", "CUSTODIAN") + "\r\n" + DatRow(SecretPath, SecretClient) + "\r\n"), true),
            new("family-orphan", ErrorClasses.FamilyOrphan, "orphan.dat",
                utf8.GetBytes(header + "\r\n" + DatRow("DOC00000002_A001", SecretPath, "DOC00009999") + "\r\n"), true),
            new("trailing-delimiter", ErrorClasses.TrailingDelimiter, "trailing.dat",
                utf8.GetBytes(header + "\r\n" + good + DatCol + "\r\n"), true),
            new("extra-column", ErrorClasses.ExtraColumn, "extra.dat",
                utf8.GetBytes(header + "\r\n" + DatRow("DOC00000001", SecretPath, "", SecretClient) + "\r\n"), true),
            new("missing-header", ErrorClasses.MissingHeader, "no-header.dat",
                utf8.GetBytes(DatRow("DOC00000001", SecretPath, SecretBates) + "\r\n"), false),
            new("empty-required-identity", ErrorClasses.EmptyRequiredIdentity, "empty-id.dat",
                utf8.GetBytes(header + "\r\n" + DatRow("", SecretPath, "") + "\r\n"), true),
            new("control-in-header", ErrorClasses.ControlInHeader, "ctrl-header.dat",
                utf8.GetBytes(DatRow("CONTROL NUMBER", "FILE\x01PATH", "PARENTDOCID") + "\r\n" + good + "\r\n"), true),
            new("zero-records", ErrorClasses.ZeroRecords, "header-only.dat",
                utf8.GetBytes(header + "\r\n"), true),
            new("inconsistent-quoting", ErrorClasses.InconsistentQuoting, "quotes.csv",
                utf8.GetBytes("CONTROL NUMBER,FILE PATH\r\nDOC00000001,\"" + SecretPath + "\"\r\n"), true),
            new("invalid-utf8", ErrorClasses.InvalidUtf8, "bad-utf8.dat",
                Concat(utf8.GetBytes(header + "\r\n" + good + "\r\n"), [0xC3, 0x28]), true),
            new("opt-column-count", ErrorClasses.OptColumnCount, "short.opt",
                utf8.GetBytes("VOL001," + SecretPath + ",Y\r\n"), false),
            new("encoding-utf16", ErrorClasses.EncodingUtf16, "utf16.dat",
                Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(header + "\r\n" + good + "\r\n")).ToArray(), true),
        ];
    }

    internal static string DatRow(params string[] fields) =>
        string.Join(DatCol, fields.Select(field => DatQuote + field + DatQuote));

    internal static IReadOnlyList<string> SecretValues() =>
        [SecretClient, SecretEmail, SecretPath, SecretBates];

    private static byte[] Concat(byte[] left, byte[] right)
    {
        var result = new byte[left.Length + right.Length];
        left.CopyTo(result, 0);
        right.CopyTo(result, left.Length);
        return result;
    }
}
