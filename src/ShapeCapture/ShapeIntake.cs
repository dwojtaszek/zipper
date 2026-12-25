using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Zipper.ShapeCapture;

/// <summary>
/// Accumulates column statistics, counts, and error classes without retaining cell values.
/// Follows the Source Record intake pattern: the I/O shell feeds fields here.
/// </summary>
internal sealed class ShapeIntake
{
    private readonly List<string> headerNames = [];
    private readonly List<ColumnAccumulator> columns = [];
    private readonly Dictionary<string, long> errors = new(StringComparer.Ordinal);
    private readonly HashSet<ulong> identityFingerprints = [];
    private readonly List<ulong> parentFingerprints = [];
    private readonly HashSet<string> seenHeaders = new(StringComparer.OrdinalIgnoreCase);

    private bool headerComplete;
    private bool sawCrLf;
    private bool sawLf;
    private bool truncatedRecord;
    private bool unterminatedQuote;
    private bool finalized;
    private int? expectedColumnCount;
    private int identityColumn = -1;
    private int parentColumn = -1;
    private long recordCount;
    private long familyHintCount;

    internal bool HasHeader { get; private set; } = true;

    internal void AddError(string errorClass, long count = 1)
    {
        this.errors[errorClass] = this.errors.GetValueOrDefault(errorClass) + count;
    }

    internal void NoteLineEnding(bool crlf)
    {
        if (crlf)
        {
            this.sawCrLf = true;
        }
        else
        {
            this.sawLf = true;
        }
    }

    internal void NoteUnterminatedQuote() => this.unterminatedQuote = true;

    internal void NoteTruncatedRecord() => this.truncatedRecord = true;

    internal void ConsumeRow(IReadOnlyList<(string Value, bool Quoted)> fields, bool lastRowWithoutNewline)
    {
        if (!this.headerComplete)
        {
            this.ConsumeHeader(fields);
            this.headerComplete = true;
            if (lastRowWithoutNewline && this.recordCount == 0 && this.HasHeader)
            {
                this.truncatedRecord = true;
            }

            return;
        }

        this.ConsumeData(fields, lastRowWithoutNewline);
    }

    internal ShapeFile Build(string zipperVersion, string sourceFormat, string encoding, bool bom, ShapeDelimiters delimiters)
    {
        if (this.finalized)
        {
            throw new InvalidOperationException("ShapeIntake.Build has already been called.");
        }

        this.finalized = true;
        this.FinalizeErrors(sourceFormat, encoding);

        var lineEnding = this.sawCrLf && this.sawLf
            ? "mixed"
            : this.sawCrLf
                ? "crlf"
                : this.sawLf
                    ? "lf"
                    : "none";

        var shapeColumns = new ShapeColumn[this.columns.Count];
        for (int i = 0; i < this.columns.Count; i++)
        {
            shapeColumns[i] = this.columns[i].ToColumn(i < this.headerNames.Count ? this.headerNames[i] : $"column-{i + 1}");
        }

        var errorList = this.errors
            .Where(pair => pair.Value > 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ShapeErrorClass { Class = pair.Key, Count = pair.Value })
            .ToArray();

        return new ShapeFile
        {
            ZipperVersion = zipperVersion,
            SourceFormat = sourceFormat,
            Encoding = encoding,
            Bom = bom,
            LineEnding = lineEnding,
            Delimiters = delimiters,
            HasHeader = this.HasHeader,
            Columns = shapeColumns,
            RecordCount = this.recordCount,
            FamilyCount = this.familyHintCount,
            ErrorClasses = errorList,
            Reviewed = false,
        };
    }

    private void ConsumeHeader(IReadOnlyList<(string Value, bool Quoted)> fields)
    {
        if (LooksLikeData(fields))
        {
            this.HasHeader = false;
            this.AddError(ErrorClasses.MissingHeader);
            for (int i = 0; i < fields.Count; i++)
            {
                this.headerNames.Add($"column-{i + 1}");
                this.columns.Add(new ColumnAccumulator(null));
            }

            this.expectedColumnCount = fields.Count;
            this.ConsumeData(fields, lastRowWithoutNewline: false);
            return;
        }

        this.expectedColumnCount = fields.Count;
        for (int i = 0; i < fields.Count; i++)
        {
            var name = fields[i].Value;
            if (name.Length == 0)
            {
                this.AddError(ErrorClasses.EmptyHeader);
                name = $"column-{i + 1}";
            }

            if (name.Any(static c => char.IsControl(c)))
            {
                this.AddError(ErrorClasses.ControlInHeader);
            }

            if (!this.seenHeaders.Add(name))
            {
                this.AddError(ErrorClasses.DuplicateHeader);
            }

            var role = ColumnRole.Resolve(name);
            this.headerNames.Add(name);
            this.columns.Add(new ColumnAccumulator(role));
            if (role == ColumnRole.Identity)
            {
                this.identityColumn = i;
            }
            else if (role == ColumnRole.FamilyParent)
            {
                this.parentColumn = i;
            }
        }

        if (this.identityColumn < 0)
        {
            this.AddError(ErrorClasses.MissingRequiredColumn);
        }
    }

    private void ConsumeData(IReadOnlyList<(string Value, bool Quoted)> fields, bool lastRowWithoutNewline)
    {
        this.recordCount++;
        int count = fields.Count;
        int expected = this.expectedColumnCount ?? count;
        if (count != expected)
        {
            this.AddError(ErrorClasses.RaggedColumnCount);
            if (count > expected)
            {
                if (count == expected + 1 && fields[^1].Value.Length == 0)
                {
                    this.AddError(ErrorClasses.TrailingDelimiter);
                }
                else
                {
                    this.AddError(ErrorClasses.ExtraColumn);
                }
            }
        }

        if (lastRowWithoutNewline)
        {
            this.truncatedRecord = true;
        }

        bool anyQuoted = false;
        bool anyUnquotedSpecial = false;
        for (int i = 0; i < count; i++)
        {
            var (value, quoted) = fields[i];
            if (quoted)
            {
                anyQuoted = true;
            }

            if (value.Contains('\0', StringComparison.Ordinal))
            {
                this.AddError(ErrorClasses.EmbeddedNul);
            }

            if (i >= this.columns.Count)
            {
                this.columns.Add(new ColumnAccumulator(null));
                this.headerNames.Add($"column-{this.columns.Count}");
            }

            this.columns[i].Observe(value);

            if (i == this.identityColumn)
            {
                if (value.Length == 0)
                {
                    this.AddError(ErrorClasses.EmptyRequiredIdentity);
                }
                else
                {
                    var fingerprint = Fingerprint(value);
                    if (!this.identityFingerprints.Add(fingerprint))
                    {
                        this.AddError(ErrorClasses.DuplicateIdentity);
                    }
                }
            }
            else if (i == this.parentColumn && value.Length > 0)
            {
                this.parentFingerprints.Add(Fingerprint(value));
                this.familyHintCount++;
            }
        }

        if (anyQuoted)
        {
            anyUnquotedSpecial = fields.Any(field => !field.Quoted && field.Value.Length > 0);
            if (anyUnquotedSpecial)
            {
                this.AddError(ErrorClasses.InconsistentQuoting);
            }
        }
    }

    private void FinalizeErrors(string sourceFormat, string encoding)
    {
        if (this.unterminatedQuote)
        {
            this.AddError(ErrorClasses.UnterminatedQuote);
        }

        if (this.truncatedRecord)
        {
            this.AddError(ErrorClasses.TruncatedRecord);
        }

        if (this.sawCrLf && this.sawLf)
        {
            this.AddError(ErrorClasses.MixedLineEndings);
        }

        if (this.recordCount == 0)
        {
            this.AddError(ErrorClasses.ZeroRecords);
        }

        if (string.Equals(encoding, "UTF-16", StringComparison.OrdinalIgnoreCase)
            || string.Equals(encoding, "UTF-16LE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(encoding, "UNICODE", StringComparison.OrdinalIgnoreCase))
        {
            this.AddError(ErrorClasses.EncodingUtf16);
        }

        if (string.Equals(sourceFormat, "opt", StringComparison.OrdinalIgnoreCase)
            && this.expectedColumnCount is not 7 and not 8 and not null)
        {
            this.AddError(ErrorClasses.OptColumnCount, Math.Max(1, this.recordCount));
        }

        long orphans = 0;
        var uniqueParents = new HashSet<ulong>();
        foreach (var parent in this.parentFingerprints)
        {
            uniqueParents.Add(parent);
            if (!this.identityFingerprints.Contains(parent))
            {
                orphans++;
            }
        }

        this.familyHintCount = uniqueParents.Count;

        if (orphans > 0)
        {
            this.AddError(ErrorClasses.FamilyOrphan, orphans);
        }

        this.identityFingerprints.Clear();
        this.parentFingerprints.Clear();
    }

    private static bool LooksLikeData(IReadOnlyList<(string Value, bool Quoted)> fields)
    {
        if (fields.Count == 0)
        {
            return false;
        }

        int headerLike = 0;
        foreach (var (value, _) in fields)
        {
            if (value.Length >= 3 && value.Any(char.IsLetter) && value.Contains(' ', StringComparison.Ordinal))
            {
                headerLike++;
            }
            else if (value.Length >= 4 && value.All(static c => char.IsAsciiLetter(c) || c is '_' or '-'))
            {
                headerLike++;
            }
        }

        return headerLike == 0;
    }

    private static ulong Fingerprint(string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        Span<byte> bytes = byteCount <= 256 ? stackalloc byte[byteCount] : new byte[byteCount];
        Encoding.UTF8.GetBytes(value, bytes);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }

    private sealed class ColumnAccumulator
    {
        private readonly string? role;
        private readonly Dictionary<string, long> shapes = new(StringComparer.Ordinal);
        private long observations;
        private long emptyCount;
        private long lengthSum;
        private int lengthMin = int.MaxValue;
        private int lengthMax;

        internal ColumnAccumulator(string? role) => this.role = role;

        internal void Observe(string value)
        {
            this.observations++;
            int length = value.Length;
            if (length == 0)
            {
                this.emptyCount++;
            }

            this.lengthSum += length;
            if (length < this.lengthMin)
            {
                this.lengthMin = length;
            }

            if (length > this.lengthMax)
            {
                this.lengthMax = length;
            }

            var pattern = ValueShapeClassifier.Classify(value);
            this.shapes[pattern] = this.shapes.GetValueOrDefault(pattern) + 1;
        }

        internal ShapeColumn ToColumn(string name)
        {
            var top = this.shapes
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(ValueShapeClassifier.MaxShapesPerColumn)
                .Select(pair => new ShapePattern { Pattern = pair.Key, Count = pair.Value })
                .ToArray();

            var mean = this.observations == 0
                ? 0d
                : Math.Round(this.lengthSum / (double)this.observations, 2, MidpointRounding.AwayFromZero);
            var emptyRate = this.observations == 0
                ? 0d
                : Math.Round(this.emptyCount / (double)this.observations, 4, MidpointRounding.AwayFromZero);

            return new ShapeColumn
            {
                Name = name,
                Role = this.role,
                LengthMin = this.observations == 0 ? 0 : this.lengthMin == int.MaxValue ? 0 : this.lengthMin,
                LengthMax = this.lengthMax,
                LengthMean = mean,
                EmptyRate = emptyRate,
                Shapes = top,
            };
        }
    }
}
