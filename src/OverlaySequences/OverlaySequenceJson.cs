using System.Text;
using System.Text.Json;

namespace Zipper.OverlaySequences;

/// <summary>
/// Deterministic expected-end-state serialization (REQ-289): UTF-8 without BOM, compact
/// JSON, ordinal document keys, exactly one terminal LF.
/// </summary>
internal static class OverlaySequenceJson
{
    internal const string FileName = "expected-end-states.json";
    internal const string TerminalNewline = "\n";

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false,
    };

    internal static void Write(Stream stream, OverlaySequencePlan plan)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(plan);

        using var writer = new Utf8JsonWriter(stream, WriterOptions);
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", OverlaySequencePlanner.SchemaVersion);
        writer.WriteNumber("seed", plan.Seed);
        writer.WriteString("platform", OverlaySequencePlanner.Platform);
        writer.WriteString("overlayIdentifier", OverlaySequenceColumns.ControlNumber);
        writer.WriteString("multiValueDelimiter", OverlaySequencePlanner.MultiValueDelimiter.ToString());
        writer.WriteString("nestedValueDelimiter", OverlaySequencePlanner.NestedValueDelimiter.ToString());
        writer.WriteString("blankValueRule", OverlaySequencePlanner.BlankValueRule);
        writer.WriteString("batesField", OverlaySequenceColumns.BatesNumber);
        writer.WriteString("batesPrefix", OverlaySequencePlanner.BatesPrefix);
        writer.WriteString("answerKey", "not-applicable");
        writer.WritePropertyName("headerColumns");
        writer.WriteStartArray();
        foreach (var column in plan.HeaderColumns)
        {
            writer.WriteStringValue(column);
        }

        writer.WriteEndArray();
        writer.WritePropertyName("steps");
        writer.WriteStartArray();
        foreach (var step in plan.Steps)
        {
            WriteStep(writer, step);
        }

        writer.WriteEndArray();
        writer.WritePropertyName("errorProbes");
        writer.WriteStartArray();
        foreach (var probe in plan.ErrorProbes)
        {
            WriteProbe(writer, probe);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        stream.Write(Encoding.UTF8.GetBytes(TerminalNewline));
    }

    private static void WriteStep(Utf8JsonWriter writer, OverlaySequenceStep step)
    {
        writer.WriteStartObject();
        writer.WriteString("id", step.Id);
        writer.WriteString("file", step.FileName);
        writer.WriteString("mode", step.Mode);
        if (step.MultiValueOverlay is null)
        {
            writer.WriteNull("multiValueOverlay");
        }
        else
        {
            writer.WriteString("multiValueOverlay", step.MultiValueOverlay);
        }

        writer.WriteString("overlayIdentifier", step.OverlayIdentifierField);
        WriteDocuments(writer, "documents", step.DocumentsAfter);
        writer.WriteEndObject();
    }

    private static void WriteProbe(Utf8JsonWriter writer, OverlaySequenceErrorProbe probe)
    {
        writer.WriteStartObject();
        writer.WriteString("id", probe.Id);
        writer.WriteString("file", probe.FileName);
        writer.WriteString("mode", probe.Mode);
        writer.WriteString("overlayIdentifier", probe.OverlayIdentifierField);
        writer.WriteString("identifier", probe.Identifier);
        writer.WriteString("class", probe.ErrorClass);
        writer.WriteString("message", probe.Message);
        writer.WriteEndObject();
    }

    private static void WriteDocuments(Utf8JsonWriter writer, string name, IReadOnlyDictionary<string, OverlaySequenceRow> documents)
    {
        writer.WritePropertyName(name);
        writer.WriteStartObject();
        foreach (var pair in documents)
        {
            writer.WritePropertyName(pair.Key);
            WriteRow(writer, pair.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteRow(Utf8JsonWriter writer, OverlaySequenceRow row)
    {
        writer.WriteStartObject();
        writer.WriteString(OverlaySequenceColumns.ControlNumber, row.ControlNumber);
        writer.WriteString(OverlaySequenceColumns.Custodian, row.Custodian);
        writer.WriteString(OverlaySequenceColumns.Subject, row.Subject);
        writer.WriteString(OverlaySequenceColumns.Tags, row.Tags);
        writer.WriteString(OverlaySequenceColumns.Status, row.Status);
        writer.WriteString(OverlaySequenceColumns.BatesNumber, row.BatesNumber);
        writer.WriteString(OverlaySequenceColumns.OverlayKey, row.OverlayKey);
        writer.WriteEndObject();
    }
}
