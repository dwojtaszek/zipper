using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zipper.ShapeCapture;

internal static class ShapeCaptureJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static byte[] Serialize(ShapeFile shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        var json = JsonSerializer.Serialize(shape, Options);
        return Encoding.UTF8.GetBytes(json + "\n");
    }

    internal static ShapeFile Parse(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty)
        {
            throw new JsonException("Shape File is empty.");
        }

        ReadOnlySpan<byte> body = utf8Bytes;
        if (utf8Bytes[^1] == (byte)'\n')
        {
            body = utf8Bytes[..^1];
        }

        var shape = JsonSerializer.Deserialize<ShapeFile>(body, Options)
            ?? throw new JsonException("Shape File deserialized to null.");
        if (shape.SchemaVersion != ShapeFile.CurrentSchemaVersion)
        {
            throw new JsonException($"Unsupported Shape File schemaVersion '{shape.SchemaVersion}'.");
        }

        if (!string.Equals(shape.Kind, ShapeFile.CurrentKind, StringComparison.Ordinal))
        {
            throw new JsonException($"Unsupported Shape File kind '{shape.Kind}'.");
        }

        if (shape.Columns is null || shape.ErrorClasses is null || shape.Delimiters is null)
        {
            throw new JsonException("Shape File is missing columns, delimiters, or errorClasses.");
        }

        return shape;
    }
}
