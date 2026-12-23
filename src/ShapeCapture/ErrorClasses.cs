namespace Zipper.ShapeCapture;

/// <summary>
/// Named structural error classes captured from a failing delivery. Counts only;
/// never the offending values (REQ-287).
/// </summary>
internal static class ErrorClasses
{
    internal const string RaggedColumnCount = "ragged-column-count";
    internal const string UnterminatedQuote = "unterminated-quote";
    internal const string MixedLineEndings = "mixed-line-endings";
    internal const string DuplicateHeader = "duplicate-header";
    internal const string EmptyHeader = "empty-header";
    internal const string TruncatedRecord = "truncated-record";
    internal const string EmbeddedNul = "embedded-nul";
    internal const string DuplicateIdentity = "duplicate-identity";
    internal const string MissingRequiredColumn = "missing-required-column";
    internal const string FamilyOrphan = "family-orphan";
    internal const string TrailingDelimiter = "trailing-delimiter";
    internal const string ExtraColumn = "extra-column";
    internal const string MissingHeader = "missing-header";
    internal const string EmptyRequiredIdentity = "empty-required-identity";
    internal const string ControlInHeader = "control-in-header";
    internal const string ZeroRecords = "zero-records";
    internal const string InconsistentQuoting = "inconsistent-quoting";
    internal const string InvalidUtf8 = "invalid-utf8";
    internal const string OptColumnCount = "opt-column-count";
    internal const string EncodingUtf16 = "encoding-utf16";

    internal static readonly string[] Known =
    [
        RaggedColumnCount,
        UnterminatedQuote,
        MixedLineEndings,
        DuplicateHeader,
        EmptyHeader,
        TruncatedRecord,
        EmbeddedNul,
        DuplicateIdentity,
        MissingRequiredColumn,
        FamilyOrphan,
        TrailingDelimiter,
        ExtraColumn,
        MissingHeader,
        EmptyRequiredIdentity,
        ControlInHeader,
        ZeroRecords,
        InconsistentQuoting,
        InvalidUtf8,
        OptColumnCount,
        EncodingUtf16,
    ];
}
