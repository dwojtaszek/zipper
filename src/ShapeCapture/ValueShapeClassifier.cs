using System.Text;

namespace Zipper.ShapeCapture;

/// <summary>
/// Collapses a cell into a run-length character-class pattern (A/a/0/s/p/c/u).
/// The pattern never contains source characters.
/// </summary>
internal static class ValueShapeClassifier
{
    internal const int MaxShapesPerColumn = 16;

    internal static string Classify(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        char current = ClassOf(value[0]);
        int run = 1;
        for (int i = 1; i < value.Length; i++)
        {
            var next = ClassOf(value[i]);
            if (next == current)
            {
                run++;
                continue;
            }

            AppendRun(builder, current, run);
            current = next;
            run = 1;
        }

        AppendRun(builder, current, run);
        return builder.ToString();
    }

    internal static char ClassOf(char c)
    {
        if (c is >= 'A' and <= 'Z')
        {
            return 'A';
        }

        if (c is >= 'a' and <= 'z')
        {
            return 'a';
        }

        if (c is >= '0' and <= '9')
        {
            return '0';
        }

        if (c is ' ' or '\t')
        {
            return 's';
        }

        if (c < ' ')
        {
            return 'c';
        }

        return char.IsPunctuation(c) || char.IsSymbol(c) ? 'p' : 'u';
    }

    private static void AppendRun(StringBuilder builder, char cls, int run)
    {
        builder.Append(cls);
        builder.Append('{');
        builder.Append(run);
        builder.Append('}');
    }
}
