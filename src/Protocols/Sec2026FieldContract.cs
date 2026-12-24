using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zipper.Protocols;

/// <summary>
/// Machine-readable SEC Data Delivery Standards (Rev 08/2026) Addendum A field contract.
/// Investigation artifact only: generation and audit do not consume this type.
/// </summary>
public sealed record Sec2026FieldContract
{
    internal const string EmbeddedResourceName = "Zipper.Protocols.sec-2026-field-contract.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = false,
    };

    [JsonPropertyName("protocolId")]
    public required string ProtocolId { get; init; }

    [JsonPropertyName("source")]
    public required Sec2026FieldContractSource Source { get; init; }

    [JsonPropertyName("fieldCount")]
    public int FieldCount { get; init; }

    [JsonPropertyName("rules")]
    public required Sec2026FieldContractRules Rules { get; init; }

    [JsonPropertyName("fields")]
    public required IReadOnlyList<Sec2026DatField> Fields { get; init; }

    /// <summary>
    /// Returns the required DAT header column names in contract order: all 42 Addendum A
    /// fields followed by the body-required <c>ALLCUSTODIANS</c> field.
    /// </summary>
    public IReadOnlyList<string> GetRequiredDatHeaders()
    {
        var headers = new List<string>(this.Fields.Count + 1);
        foreach (var field in this.Fields)
        {
            headers.Add(field.DatHeader);
        }

        if (!string.IsNullOrWhiteSpace(this.Rules.AllCustodians.FieldName)
            && !headers.Contains(this.Rules.AllCustodians.FieldName, StringComparer.OrdinalIgnoreCase))
        {
            headers.Add(this.Rules.AllCustodians.FieldName);
        }

        return headers;
    }

    /// <summary>
    /// Parses a SEC 2026 field-contract JSON document.
    /// </summary>
    public static Sec2026FieldContract Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var contract = JsonSerializer.Deserialize<Sec2026FieldContract>(json, SerializerOptions);
        if (contract is null)
        {
            throw new JsonException("SEC 2026 field contract JSON deserialized to null.");
        }

        return contract;
    }

    /// <summary>
    /// Loads the embedded <c>sec-2026-field-contract.json</c> resource shipped with the assembly.
    /// </summary>
    public static Sec2026FieldContract LoadEmbedded()
    {
        var assembly = typeof(Sec2026FieldContract).Assembly;
        using var stream = assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{EmbeddedResourceName}' is missing.");
        var contract = JsonSerializer.Deserialize<Sec2026FieldContract>(stream, SerializerOptions);
        if (contract is null)
        {
            throw new InvalidOperationException($"Embedded resource '{EmbeddedResourceName}' deserialized to null.");
        }

        return contract;
    }
}

/// <summary>
/// Provenance of the SEC Data Delivery Standards PDF this contract was extracted from.
/// </summary>
public sealed record Sec2026FieldContractSource
{
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("date")]
    public required string Date { get; init; }

    [JsonPropertyName("url")]
    public required string Url { get; init; }

    [JsonPropertyName("pdfCreated")]
    public string? PdfCreated { get; init; }
}

/// <summary>
/// Body-text field rules that are not themselves Addendum A columns (or that constrain Addendum A values).
/// </summary>
public sealed record Sec2026FieldContractRules
{
    [JsonPropertyName("dateTimeTimeZoneSeparate")]
    public required Sec2026QuotedRule DateTimeTimeZoneSeparate { get; init; }

    [JsonPropertyName("imageTypes")]
    public required Sec2026ImageTypeRules ImageTypes { get; init; }

    [JsonPropertyName("allCustodians")]
    public required Sec2026NamedBodyField AllCustodians { get; init; }

    [JsonPropertyName("ocrPath")]
    public required Sec2026NamedBodyField OcrPath { get; init; }

    [JsonPropertyName("begAttachEndAttachSeparate")]
    public required Sec2026QuotedRule BegAttachEndAttachSeparate { get; init; }
}

/// <summary>
/// A quoted requirement from the SEC DDS body text.
/// </summary>
public sealed record Sec2026QuotedRule
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("quote")]
    public required string Quote { get; init; }

    [JsonPropertyName("dateFormat")]
    public string? DateFormat { get; init; }

    [JsonPropertyName("timeSampleFormat")]
    public string? TimeSampleFormat { get; init; }
}

/// <summary>
/// Image production rules from SEC DDS section I.1.
/// </summary>
public sealed record Sec2026ImageTypeRules
{
    [JsonPropertyName("colorJpeg")]
    public required string ColorJpeg { get; init; }

    [JsonPropertyName("excelPlaceholder")]
    public required string ExcelPlaceholder { get; init; }

    [JsonPropertyName("blackAndWhiteTiff")]
    public required string BlackAndWhiteTiff { get; init; }

    [JsonPropertyName("pdfImagesNotAcceptable")]
    public required string PdfImagesNotAcceptable { get; init; }

    [JsonPropertyName("autocadPhotographJpeg")]
    public required string AutocadPhotographJpeg { get; init; }
}

/// <summary>
/// A DAT field required by the SEC DDS body that is not one of the 42 Addendum A Field Names.
/// </summary>
public sealed record Sec2026NamedBodyField
{
    [JsonPropertyName("fieldName")]
    public required string FieldName { get; init; }

    [JsonPropertyName("quote")]
    public required string Quote { get; init; }

    [JsonPropertyName("inAddendumA")]
    public bool InAddendumA { get; init; }

    [JsonPropertyName("addendumAName")]
    public string? AddendumAName { get; init; }
}

/// <summary>
/// One Addendum A metadata field and its Concordance DAT header name.
/// </summary>
public sealed record Sec2026DatField
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("datHeader")]
    public required string DatHeader { get; init; }

    [JsonPropertyName("pdfLineWrap")]
    public IReadOnlyList<string>? PdfLineWrap { get; init; }

    [JsonPropertyName("sample")]
    public required string Sample { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("valueKind")]
    public required string ValueKind { get; init; }

    [JsonPropertyName("valueFormat")]
    public string? ValueFormat { get; init; }

    [JsonPropertyName("mustBeSeparateField")]
    public bool MustBeSeparateField { get; init; }

    [JsonPropertyName("cannotCombineWith")]
    public string? CannotCombineWith { get; init; }

    [JsonPropertyName("multiValueDelimiter")]
    public string? MultiValueDelimiter { get; init; }
}
