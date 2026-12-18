using System.Collections.Frozen;

namespace Zipper.SourceInput;

/// <summary>
/// Maps file extensions (with leading dot, case-insensitive) to supported File Types for
/// Source-Driven Generation. Shared by the directory-template walker (inference) and the
/// CSV reader (extension/File Type consistency check).
/// </summary>
internal static class SourceFileTypeMap
{
    private static readonly FrozenDictionary<string, string> FileTypesByExtension =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "pdf",
            [".jpg"] = "jpg",
            [".jpeg"] = "jpg",
            [".tif"] = "tiff",
            [".tiff"] = "tiff",
            [".eml"] = "eml",
            [".docx"] = "docx",
            [".xlsx"] = "xlsx",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    internal static readonly string[] SupportedExtensions = [".pdf", ".jpg", ".jpeg", ".tif", ".tiff", ".eml", ".docx", ".xlsx"];

    internal static readonly string SupportedExtensionsDisplay = string.Join(", ", SupportedExtensions);

    internal static bool TryFromExtension(string extension, out string fileType)
    {
        if (FileTypesByExtension.TryGetValue(extension, out var mapped))
        {
            fileType = mapped;
            return true;
        }

        fileType = string.Empty;
        return false;
    }
}
