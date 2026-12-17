using System.Collections.Frozen;

namespace Zipper;

/// <summary>
/// Provides centralized content type detection for file attachments.
/// </summary>
internal static class ContentTypeHelper
{
    private const string DefaultContentType = "application/octet-stream";

    private static readonly FrozenDictionary<string, string> ContentTypesByExtension =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".doc"] = "application/msword",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".xls"] = "application/vnd.ms-excel",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".txt"] = "text/plain",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".png"] = "image/png",
            [".gif"] = "image/gif",
            [".eml"] = "message/rfc822",
            [".tiff"] = "image/tiff",
            [".tif"] = "image/tiff",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the MIME content type for a file extension.
    /// </summary>
    /// <param name="extension">File extension including the dot (e.g., ".pdf").</param>
    /// <returns>MIME content type string.</returns>
    public static string GetContentTypeForExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension))
        {
            return DefaultContentType;
        }

        return ContentTypesByExtension.TryGetValue(extension, out var contentType)
            ? contentType
            : DefaultContentType;
    }
}
