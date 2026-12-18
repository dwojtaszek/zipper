using System.Globalization;
using System.Text;
using FsCheck;
using FsCheck.Xunit;
using Xunit;
using Zipper.Emails;
using Zipper.LoadFiles;
using Zipper.ManifestComparison;
using Zipper.SourceInput;
using Zipper.Validation;

namespace Zipper.Tests.Properties;

/// <summary>
/// Property-based proofs for clustered chaos sampling, Bates range conservation,
/// RFC 2047 header encoding round-trips, CSV/OPT serializer invariants,
/// Source CSV header/extension normalization, and CCITT Group 4 TIFF encoding.
/// </summary>
[Trait("Category", "Property")]
[Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)]
public sealed class RoundTwoDomainPropertyTests
{
    private static readonly string[] ValidExtensions = [".pdf", ".jpg", ".jpeg", ".tif", ".tiff", ".eml", ".docx", ".xlsx"];

    [Property]
    public void ChaosSampler_ClusteredSampling_ShouldRespectUniformAndWindowInvariants(
        PositiveInt rawTotal,
        PositiveInt rawCount,
        PositiveInt rawPct,
        PositiveInt rawVolume,
        PositiveInt rawSlice,
        int seed)
    {
        ArgumentNullException.ThrowIfNull(rawTotal);
        ArgumentNullException.ThrowIfNull(rawCount);
        ArgumentNullException.ThrowIfNull(rawPct);
        ArgumentNullException.ThrowIfNull(rawVolume);
        ArgumentNullException.ThrowIfNull(rawSlice);

        int totalLines = (rawTotal.Get % 500) + 1;
        int count = (rawCount.Get % totalLines) + 1;
        int tailPct = (rawPct.Get % 100) + 1;
        int volume = (rawVolume.Get % 8) + 1;
        int sliceSize = (rawSlice.Get % 60) + 1;

        // Uniform cluster mode validates and delegates to uniform selection without throwing.
        Assert.True(ChaosSampler.TryValidateCluster("  UNIFORM  ", productionSet: false, out var uniformErr), uniformErr);
        var uniform1 = ChaosSampler.SelectClusteredTargetLines(totalLines, count, new Random(seed), "  UNIFORM  ");
        var uniform2 = ChaosSampler.SelectClusteredTargetLines(totalLines, count, new Random(seed), "uniform");
        Assert.Equal(count, uniform1.Count);
        Assert.Equal(uniform1, uniform2);
        Assert.All(uniform1, line => Assert.InRange(line, 1L, totalLines));

        // Tail cluster mode confines every selected line to the final ceil(totalLines * P / 100) lines.
        string tailSpec = $"TAIL:{tailPct.ToString(CultureInfo.InvariantCulture)}";
        Assert.True(ChaosSampler.TryValidateCluster(tailSpec, productionSet: false, out var tailErr), tailErr);
        var tailTargets = ChaosSampler.SelectClusteredTargetLines(totalLines, count, new Random(seed), tailSpec);
        int expectedTailLen = Math.Clamp((int)Math.Ceiling(totalLines * (tailPct / 100.0)), 1, totalLines);
        long expectedTailStart = totalLines - expectedTailLen + 1;
        Assert.Equal(Math.Min(count, expectedTailLen), tailTargets.Count);
        Assert.All(tailTargets, line => Assert.InRange(line, expectedTailStart, totalLines));

        // Volume cluster mode with explicit slice size confines targets to that volume's window.
        string volSpec = $"Volume:{volume.ToString(CultureInfo.InvariantCulture)}";
        Assert.False(ChaosSampler.TryValidateCluster(volSpec, productionSet: false, out _));
        Assert.True(ChaosSampler.TryValidateCluster(volSpec, productionSet: true, out var volErr), volErr);
        var volTargets = ChaosSampler.SelectClusteredTargetLines(totalLines, count, new Random(seed), volSpec, sliceSize);
        long volStart = Math.Clamp(1L + ((long)(volume - 1) * sliceSize), 1L, totalLines);
        long volLen = Math.Max(1L, Math.Min(sliceSize, totalLines - volStart + 1));
        Assert.Equal((int)Math.Min(count, volLen), volTargets.Count);
        Assert.All(volTargets, line => Assert.InRange(line, volStart, volStart + volLen - 1));
    }

    [Property]
    public void BatesRangeAnalyzer_GapsAndMerges_ShouldSatisfyConservationAndDisjointness(
        NonEmptyArray<PositiveInt> rawValues,
        PositiveInt rawDigits)
    {
        ArgumentNullException.ThrowIfNull(rawValues);
        ArgumentNullException.ThrowIfNull(rawDigits);

        int digits = (rawDigits.Get % 6) + 4; // 4..9 digits
        const string prefix = "PROD";

        var uniqueValues = rawValues.Get
            .Select(v => (long)(v.Get % 250))
            .Distinct()
            .OrderBy(v => v)
            .ToList();

        // Include deliberate duplicates to exercise dedup in MergeConsecutiveBates.
        var batesStrings = new List<string>(uniqueValues.Count * 2);
        foreach (long v in uniqueValues)
        {
            string formatted = BatesRangeAnalyzer.FormatBates(v, prefix, digits);
            Assert.True(BatesRangeAnalyzer.TryParseBates(formatted, out var parsedPrefix, out long parsedVal, out int parsedDigits));
            Assert.Equal(prefix, parsedPrefix);
            Assert.Equal(v, parsedVal);
            Assert.Equal(Math.Max(digits, v.ToString(CultureInfo.InvariantCulture).Length), parsedDigits);
            batesStrings.Add(formatted);
        }

        batesStrings.Add(batesStrings[0]);

        // Conservation law: |unique(S)| + TotalSkippedBates == (max(S) - min(S) + 1)
        var gaps = BatesRangeAnalyzer.FindGapsInSequence(batesStrings);
        var analysis = new BatesAnalysis();
        analysis.Gaps.AddRange(gaps);
        BatesRangeAnalyzer.ResultSummaryBatesAnalysis(analysis);

        long span = uniqueValues[^1] - uniqueValues[0] + 1;
        Assert.Equal(span, uniqueValues.Count + analysis.TotalSkippedBates);

        // Merged intervals are sorted, strictly separated (end[i] + 1 < start[i+1]), and cover exact unique set.
        var merged = BatesRangeAnalyzer.MergeConsecutiveBates(batesStrings);
        var covered = new List<long>();
        long? prevEnd = null;
        foreach (var range in merged)
        {
            Assert.True(BatesRangeAnalyzer.TryParseBates(range.Start, out _, out long start, out _));
            Assert.True(BatesRangeAnalyzer.TryParseBates(range.End, out _, out long end, out _));
            Assert.True(start <= end);
            if (prevEnd.HasValue)
            {
                Assert.True(start > prevEnd.Value + 1, $"Adjacent ranges should have merged: {prevEnd.Value} and {start}");
            }

            for (long x = start; x <= end; x++)
            {
                covered.Add(x);
            }

            prevEnd = end;
        }

        Assert.Equal(uniqueValues, covered);
    }

    [Property]
    public void Rfc2047Helper_EncodeSubject_ShouldEmitPureAsciiAndRoundTrip(
        NonEmptyString rawText,
        bool useQEncoding,
        bool fold)
    {
        ArgumentNullException.ThrowIfNull(rawText);

        // Strip lone surrogates and CR/LF (header values are single-line logical strings).
        var cleaned = new StringBuilder(rawText.Get.Length);
        foreach (char c in rawText.Get)
        {
            if (!char.IsSurrogate(c) && c != '\r' && c != '\n')
            {
                cleaned.Append(c);
            }
        }

        if (cleaned.Length == 0)
        {
            return;
        }

        // Prefix a multi-byte rune so both ASCII and non-ASCII paths are exercised cleanly.
        string nonAsciiSubject = "Über café 日本語 " + cleaned;
        char enc = useQEncoding ? 'Q' : 'B';
        string encoded = Rfc2047Helper.EncodeSubject(nonAsciiSubject, fold: fold, nonRfc: false, preferredEncoding: enc);

        // Every emitted character must be 7-bit printable ASCII or folding CRLF/WSP.
        foreach (char c in encoded)
        {
            Assert.True(c is '\r' or '\n' or '\t' || (c >= 0x20 && c <= 0x7E), $"Non-ASCII char U+{(int)c:X4} in encoded header.");
        }

        string unfolded = Rfc2047Helper.UnfoldHeader(encoded);
        string decoded = Rfc2047Helper.Decode(unfolded);
        Assert.Equal(nonAsciiSubject, decoded);

        // Short printable ASCII passes through verbatim.
        string shortAscii = "Quarterly Report 2025";
        Assert.Equal(shortAscii, Rfc2047Helper.EncodeSubject(shortAscii, fold: fold, nonRfc: false, preferredEncoding: enc));
    }

    [Property]
    public void CsvAndOptSerializers_ShouldSatisfyQuotingAndSevenColumnInvariants(
        NonNull<string> rawA,
        NonNull<string> rawB,
        NonNull<string> rawC,
        bool pageBreak)
    {
        ArgumentNullException.ThrowIfNull(rawA);
        ArgumentNullException.ThrowIfNull(rawB);
        ArgumentNullException.ThrowIfNull(rawC);

        // CSV round-trip via DatLineParser for arbitrary characters without raw CR/LF record breaks.
        static string StripNewlines(string s) => s.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
        string a = StripNewlines(rawA.Get);
        string b = StripNewlines(rawB.Get);
        string c = StripNewlines(rawC.Get);

        var csvColumns = new[] { "ColA", "ColB", "ColC" };
        var csvRecord = LoadFileRecordBuilder.Build(csvColumns, [a, b, c], "DOC1");
        var csvSerializer = new CsvSerializer();
        string csvLine = csvSerializer.RenderRecord(csvRecord);
        var parsedCsv = DatLineParser.Parse(csvLine, ',', '"');
        Assert.Equal(3, parsedCsv.Count);
        Assert.Equal(a, parsedCsv[0]);
        Assert.Equal(b, parsedCsv[1]);
        Assert.Equal(c, parsedCsv[2]);

        // OPT invariant: always exactly 7 comma-delimited columns (6 commas) regardless of commas inside values.
        var optColumns = new[] { "Bates", "Volume", "Path", "DocBreak", "BoxBreak", "FolderBreak", "PageCount" };
        var optValues = new[] { a, b, c, pageBreak ? "Y" : string.Empty, string.Empty, string.Empty, pageBreak ? "1" : string.Empty };
        var optRecord = LoadFileRecordBuilder.Build(optColumns, optValues, "DOC1");
        var optSerializer = new OptSerializer();
        string optLine = optSerializer.RenderRecord(optRecord);
        int commaCount = optLine.AsSpan().Count(',');
        Assert.Equal(6, commaCount);
        string[] optParts = optLine.Split(',');
        Assert.Equal(7, optParts.Length);
        Assert.Equal(pageBreak ? "Y" : string.Empty, optParts[3]);
    }

    [Property]
    public void SourceRecordIntake_AndExtensionMap_ShouldBeCaseAndSeparatorInvariant(
        PositiveInt extIdx,
        PositiveInt separatorSeed,
        bool upperCase)
    {
        ArgumentNullException.ThrowIfNull(extIdx);
        ArgumentNullException.ThrowIfNull(separatorSeed);

        string ext = ValidExtensions[extIdx.Get % ValidExtensions.Length];
        string casedExt = upperCase ? ext.ToUpperInvariant() : ext;
        Assert.True(SourceFileTypeMap.TryFromExtension(casedExt, out var fileType));
        Assert.True(FileGeneratorFactory.IsKnownType(fileType));

        char sep = (separatorSeed.Get % 3) switch
        {
            0 => '_',
            1 => '-',
            _ => ' ',
        };

        string pathCol = upperCase ? $"  FILE{sep}PATH  " : $" file{sep}path ";
        string typeCol = upperCase ? $"FILE{sep}TYPE" : $"file{sep}type";
        string batesCol = upperCase ? $"BEG{sep}BATES" : $"beg{sep}bates";
        string[] header = [pathCol, typeCol, batesCol, "Custodian"];

        Assert.True(SourceRecordIntake.TryMapCsvColumns(header, out var layout, out var error), error);
        Assert.Equal(0, layout.PathIndex);
        Assert.Equal(1, layout.TypeIndex);
        Assert.Equal(-1, layout.ControlIndex);
        Assert.Equal(2, layout.BatesIndex);
        Assert.Single(layout.MetadataColumns);
        Assert.Equal("Custodian", layout.MetadataColumns[0].Name);
    }

    [Property]
    public void TiffRenderer_CompressGroup4_ShouldBeDeterministicAndEmitNonEmptyBitStream(
        PositiveInt rawWidthBytes,
        PositiveInt rawHeight,
        int seed)
    {
        ArgumentNullException.ThrowIfNull(rawWidthBytes);
        ArgumentNullException.ThrowIfNull(rawHeight);

        int bytesPerRow = (rawWidthBytes.Get % 16) + 1; // 8..128 px
        int width = bytesPerRow * 8;
        int height = (rawHeight.Get % 24) + 1;

        var rng = new Random(seed);
        var raster = new byte[bytesPerRow * height];
        rng.NextBytes(raster);

        byte[] compressed1 = TiffRenderer.CompressGroup4(raster, width, height);
        byte[] compressed2 = TiffRenderer.CompressGroup4(raster, width, height);

        Assert.NotEmpty(compressed1);
        Assert.True(compressed1.Length >= 3, "CCITT Group 4 stream must contain at least the 24-bit EOFB marker.");
        Assert.Equal(compressed1, compressed2);
    }
}
