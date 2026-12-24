using System.Globalization;
using System.Text;
using Zipper.AnswerKey;

namespace Zipper.RoundTrip;

/// <summary>
/// Encodes and stamps Round-Trip Identity payloads (REQ-283).
/// </summary>
internal static class RoundTripIdentity
{
    internal const string Schema = "ZPR1";
    internal const string EmailHeaderName = "X-Zipper-RoundTrip";
    internal const string TextPrefix = "ZIPPER-ROUNDTRIP: ";

    internal const char KindContent = 'C';
    internal const char KindRecord = 'R';
    internal const char ArtifactNative = 'N';
    internal const char ArtifactText = 'T';
    internal const char ArtifactImage = 'I';

    internal static string Format(
        int seed,
        long count,
        int duplicateRate,
        int attachmentRate,
        char kind,
        long index,
        char artifact,
        int page)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{Schema}/{seed}/{count}/{duplicateRate}/{attachmentRate}/{kind}{index:D8}/{artifact}/{page:D3}");

    internal static string ForNative(FileGenerationRequest request, long contentIndex)
        => FormatFrom(request, KindContent, contentIndex, ArtifactNative, page: 0);

    internal static string ForText(FileGenerationRequest request, long recordNumber)
        => FormatFrom(request, KindRecord, recordNumber, ArtifactText, page: 0);

    internal static string ForPage(FileGenerationRequest request, long recordNumber, int page)
        => FormatFrom(request, KindRecord, recordNumber, ArtifactImage, page);

    internal static byte[] StampEmail(byte[] emlBytes, string payload)
    {
        var headerBytes = Encoding.ASCII.GetBytes($"{EmailHeaderName}: {payload}\r\n");
        var combined = new byte[headerBytes.Length + emlBytes.Length];
        headerBytes.CopyTo(combined, 0);
        emlBytes.CopyTo(combined, headerBytes.Length);
        return combined;
    }

    internal static string StampExtractedText(string body, string payload)
        => TextPrefix + payload + "\r\n" + body;

    internal static string StripExtractedTextStamp(string body)
    {
        if (!body.StartsWith(TextPrefix, StringComparison.Ordinal))
        {
            return body;
        }

        int newline = body.IndexOf('\n', StringComparison.Ordinal);
        return newline < 0 ? string.Empty : body[(newline + 1)..];
    }

    internal static bool TryParse(string payload, out RoundTripPayload parsed)
    {
        parsed = default;
        var parts = payload.Split('/');
        if (parts.Length != 8
            || !string.Equals(parts[0], Schema, StringComparison.Ordinal)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seed)
            || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long count)
            || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int duplicateRate)
            || !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int attachmentRate)
            || parts[5].Length != 9
            || parts[6].Length != 1
            || parts[7].Length != 3)
        {
            return false;
        }

        char kind = parts[5][0];
        if (kind is not KindContent and not KindRecord
            || !long.TryParse(parts[5].AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long index)
            || !int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int page))
        {
            return false;
        }

        char artifact = parts[6][0];
        if (artifact is not ArtifactNative and not ArtifactText and not ArtifactImage)
        {
            return false;
        }

        parsed = new RoundTripPayload(seed, count, duplicateRate, attachmentRate, kind, index, artifact, page);
        return true;
    }

    internal static long ContentIndex(FileGenerationRequest request, long recordNumber)
    {
        int seed = request.Metadata.Seed
            ?? throw new InvalidOperationException("Round-Trip Identity requires a Seed.");
        return AnswerKeyPlanner.PlanRecord(
            seed,
            request.Output.FileCount,
            request.Metadata.DuplicateRate,
            recordNumber,
            request.Output.FileTypePlan).ContentIndex;
    }

    private static string FormatFrom(
        FileGenerationRequest request,
        char kind,
        long index,
        char artifact,
        int page)
    {
        int seed = request.Metadata.Seed
            ?? throw new InvalidOperationException("Round-Trip Identity requires a Seed.");
        return Format(
            seed,
            request.Output.FileCount,
            request.Metadata.DuplicateRate,
            (int)Math.Round(request.LoadFile.AttachmentRate, MidpointRounding.AwayFromZero),
            kind,
            index,
            artifact,
            page);
    }
}

internal readonly record struct RoundTripPayload(
    int Seed,
    long Count,
    int DuplicateRate,
    int AttachmentRate,
    char Kind,
    long Index,
    char Artifact,
    int Page);
