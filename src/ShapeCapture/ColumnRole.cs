using System.Text;

namespace Zipper.ShapeCapture;

internal static class ColumnRole
{
    internal const string Identity = "identity";
    internal const string Path = "path";
    internal const string FamilyParent = "family-parent";
    internal const string FamilyRange = "family-range";

    internal static string? Resolve(string header)
    {
        var key = Normalize(header);
        return key switch
        {
            "CONTROLNUMBER" or "DOCID" or "BEGDOC" or "BEGDOCID" or "DOCIDBEG" => Identity,
            "FILEPATH" or "NATIVEPATH" or "NATIVELINK" or "EXTRACTEDTEXT" or "TEXTPATH" => Path,
            "PARENTDOCID" or "PARENTID" => FamilyParent,
            "BEGATTACH" or "ENDATTACH" or "BEGATTY" or "ENDATTY" => FamilyRange,
            _ => null,
        };
    }

    internal static string Normalize(string header)
    {
        if (string.IsNullOrEmpty(header))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(header.Length);
        foreach (var c in header)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(char.ToUpperInvariant(c));
            }
        }

        return builder.ToString();
    }
}
