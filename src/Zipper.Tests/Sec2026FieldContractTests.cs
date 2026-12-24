using System.Text.Json;
using Xunit;
using Zipper.Protocols;

namespace Zipper.Tests;

/// <summary>
/// Guards the machine-readable SEC DDS Addendum A field contract (#1732).
/// Does not change generation or audit behavior.
/// </summary>
public sealed class Sec2026FieldContractTests
{
    private static readonly string ContractPath = Path.Combine(
        RepoRootFinder.Find(),
        "src",
        "Protocols",
        "sec-2026-field-contract.json");

    [Fact]
    public void Parse_SourceFile_ShouldLoadFortyTwoFieldsAndNameSecSourceVersion()
    {
        Assert.True(File.Exists(ContractPath), $"Missing field contract at '{ContractPath}'.");
        var json = File.ReadAllText(ContractPath);
        var contract = Sec2026FieldContract.Parse(json);

        Assert.Equal("sec-2026", contract.ProtocolId);
        Assert.Equal(42, contract.FieldCount);
        Assert.Equal(42, contract.Fields.Count);
        Assert.Equal("Rev 08/2026", contract.Source.Version);
        Assert.Equal("August 2026", contract.Source.Date);
        Assert.Equal(
            "U.S. Securities and Exchange Commission Data Delivery Standards",
            contract.Source.Title);
        Assert.Equal("https://www.sec.gov/files/sec-dds-aug-2026.pdf", contract.Source.Url);
        Assert.Equal("2026-08-27", contract.Source.PdfCreated);
    }

    [Fact]
    public void LoadEmbedded_ShouldMatchSourceFileFieldNamesAndRules()
    {
        var fromFile = Sec2026FieldContract.Parse(File.ReadAllText(ContractPath));
        var embedded = Sec2026FieldContract.LoadEmbedded();

        Assert.Equal(fromFile.Fields.Select(f => f.Name), embedded.Fields.Select(f => f.Name));
        Assert.Equal(fromFile.Source.Version, embedded.Source.Version);
        Assert.Equal(fromFile.Rules.AllCustodians.FieldName, embedded.Rules.AllCustodians.FieldName);
    }

    [Fact]
    public void Fields_ShouldBeFortyTwoUniqueAddendumAHeadersInPdfOrder()
    {
        var contract = Sec2026FieldContract.LoadEmbedded();
        var names = contract.Fields.Select(f => f.Name).ToArray();

        string[] expected =
        [
            "FIRSTBATES", "LASTBATES", "ATTACHRANGE", "BEGATTACH", "ENDATTACH",
            "PARENT_BATES", "CHILD_BATES", "CUSTODIAN", "FROM", "TO", "CC", "BCC",
            "SUBJECT", "FILE_NAME", "DATE_SENT", "TIME_SENT", "TIME_ZONE_SENT",
            "LINK", "MIME_TYPE", "FILE_EXTEN", "AUTHOR", "LAST_AUTHOR",
            "DATE_CREATED", "TIME_CREATED", "TIME_ZONE_CREATED", "DATE_MOD",
            "TIME_MOD", "TIME_ZONE_MOD", "DATE_ACCESSD", "TIME_ACCESSD",
            "TIME_ZONE_ACCESSED", "PRINTED_DATE", "FILE_SIZE", "PGCOUNT", "PATH",
            "INTFILEPATH", "INTMSGID", "EMAIL_IMPORTANCE", "OFFICE_FLAGS",
            "HEADER", "SHA256", "TEXTPATH",
        ];

        Assert.Equal(expected, names);
        Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(contract.Fields, field => Assert.Equal(field.Name, field.DatHeader));
        Assert.DoesNotContain("ALLCUSTODIANS", names, StringComparer.Ordinal);
        Assert.DoesNotContain("OCRPATH", names, StringComparer.Ordinal);
    }

    [Fact]
    public void Rules_ShouldQuoteDateTimeZoneImageAndAllCustodiansRequirements()
    {
        var rules = Sec2026FieldContract.LoadEmbedded().Rules;

        Assert.Equal(
            "Date,time, and time zone values must be in their own fields and not combined.",
            rules.DateTimeTimeZoneSeparate.Quote);
        Assert.Equal("mm/dd/yyyy", rules.DateTimeTimeZoneSeparate.DateFormat);
        Assert.Equal(
            "Color images must be produced in JPEG format",
            rules.ImageTypes.ColorJpeg);
        Assert.Equal(
            "Excel spreadsheets should have a placeholder image named by the Bates number of the file",
            rules.ImageTypes.ExcelPlaceholder);
        Assert.Equal("ALLCUSTODIANS", rules.AllCustodians.FieldName);
        Assert.False(rules.AllCustodians.InAddendumA);
        Assert.Equal(
            "populate and provide ALL custodians database field in your production that lists every custodian who possessed a specific document",
            rules.AllCustodians.Quote);
        Assert.Equal("OCRPATH", rules.OcrPath.FieldName);
        Assert.Equal("TEXTPATH", rules.OcrPath.AddendumAName);
        Assert.Equal(
            "BEGATTACH and ENDATTACH fields must be two separate fields.",
            rules.BegAttachEndAttachSeparate.Quote);
    }

    [Fact]
    public void DateTimeAndTimeZoneFields_ShouldBeMarkedSeparate()
    {
        var contract = Sec2026FieldContract.LoadEmbedded();
        var byName = contract.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);

        Assert.Equal("date", byName["DATE_SENT"].ValueKind);
        Assert.Equal("mm/dd/yyyy", byName["DATE_SENT"].ValueFormat);
        Assert.True(byName["DATE_SENT"].MustBeSeparateField);
        Assert.Equal("time", byName["TIME_SENT"].ValueKind);
        Assert.Equal("DATE_SENT", byName["TIME_SENT"].CannotCombineWith);
        Assert.Equal("timeZone", byName["TIME_ZONE_SENT"].ValueKind);
        Assert.True(byName["TIME_ZONE_SENT"].MustBeSeparateField);
        Assert.Equal("DATE_CREATED", byName["TIME_CREATED"].CannotCombineWith);
        Assert.Equal("DATE_MOD", byName["TIME_MOD"].CannotCombineWith);
        Assert.Equal("DATE_ACCESSD", byName["TIME_ACCESSD"].CannotCombineWith);
        Assert.Equal(["TIME_ZONE_SE", "NT"], byName["TIME_ZONE_SENT"].PdfLineWrap);
        Assert.Equal(["TIME_ZONE_CR", "EATED"], byName["TIME_ZONE_CREATED"].PdfLineWrap);
        Assert.Equal(["TIME_ZONE_M", "OD"], byName["TIME_ZONE_MOD"].PdfLineWrap);
        Assert.Equal(["TIME_ZONE_AC", "CESSED"], byName["TIME_ZONE_ACCESSED"].PdfLineWrap);
        Assert.Equal(["EMAIL_IMPORT", "ANCE"], byName["EMAIL_IMPORTANCE"].PdfLineWrap);
    }

    [Fact]
    public void Parse_MalformedJson_ShouldThrowJsonException()
    {
        Assert.Throws<JsonException>(() => Sec2026FieldContract.Parse("{ not json"));
        Assert.Throws<ArgumentException>(() => Sec2026FieldContract.Parse(" "));
    }
}
