using System.Diagnostics;
using System.Text;

namespace Zipper.RawCollections;

/// <summary>
/// DOC, XLS and PPT through headless LibreOffice (#1838). The only input is typed content
/// rendered by <see cref="RawOfficeWriter"/>, so the converter never opens a foreign file.
/// </summary>
internal static class RawLegacyConverter
{
    /// <summary>Keeps the command line and the held output bytes bounded.</summary>
    internal const int MaxBatch = 200;

    private static readonly byte[] CompoundSignature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    internal static bool IsLegacy(string type) => type is "doc" or "xls" or "ppt";

    /// <summary>The soffice executable, or null. The default search also covers the usual install folders.</summary>
    internal static string? Find(string? searchPath = null)
    {
        string name = OperatingSystem.IsWindows() ? "soffice.exe" : "soffice";
        var folders = (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .ToList();
        if (searchPath is null)
        {
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program"));
            folders.Add("/Applications/LibreOffice.app/Contents/MacOS");
        }

        return folders.Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
    }

    internal static string MissingConverter(IEnumerable<string> types)
        => $"Raw type '{string.Join("', '", types)}' needs LibreOffice. Install it with Writer, Calc and Impress and put soffice on PATH, or remove the type.";

    /// <summary>One converter process per target format. Nothing is left behind, whatever happens.</summary>
    internal static async Task<byte[][]> ConvertAsync(
        string soffice,
        IReadOnlyList<(RawDocument Document, string Type)> batch,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? tempRoot = null)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batch.Count, MaxBatch, nameof(batch));
        string work = Path.Combine(tempRoot ?? Path.GetTempPath(), "zipper-office-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var results = new byte[batch.Count][];
            foreach (var group in batch.Select((item, i) => (item.Document, item.Type, Index: i)).GroupBy(item => item.Type, StringComparer.Ordinal))
            {
                var (source, stream) = group.Key switch
                {
                    "doc" => ("docx", "WordDocument"),
                    "xls" => ("xlsx", "Workbook"),
                    "ppt" => ("pptx", "PowerPoint Document"),
                    _ => throw new ArgumentException($"'{group.Key}' is not a legacy Office type.", nameof(batch)),
                };
                var inputs = new List<string>();
                foreach (var item in group)
                {
                    string input = Path.Combine(work, FormattableString.Invariant($"{item.Index}.{source}"));
                    await File.WriteAllBytesAsync(input, RawOfficeWriter.Write(item.Document, source), cancellationToken).ConfigureAwait(false);
                    inputs.Add(input);
                }

                string log = await RunAsync(soffice, work, group.Key, inputs, timeout, cancellationToken).ConfigureAwait(false);
                foreach (var item in group)
                {
                    string output = Path.Combine(work, "out", FormattableString.Invariant($"{item.Index}.{group.Key}"));
                    var bytes = File.Exists(output) ? await File.ReadAllBytesAsync(output, cancellationToken).ConfigureAwait(false) : [];
                    if (!bytes.AsSpan().StartsWith(CompoundSignature) || bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(stream)) < 0)
                    {
                        throw new InvalidOperationException($"LibreOffice did not produce a {group.Key} file with a {stream} stream ({log}).");
                    }

                    results[item.Index] = bytes;
                }
            }

            return results;
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task<string> RunAsync(string soffice, string work, string type, List<string> inputs, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(soffice) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in (string[])
            [$"-env:UserInstallation={new Uri(Path.Combine(work, "profile")).AbsoluteUri}", "--headless", "--norestore", "--convert-to", type, "--outdir", Path.Combine(work, "out"), .. inputs])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["TMPDIR"] = work;

        // The export reads the summary dates through the local zone and shifts them by an hour in some months.
        // shortcut: Windows ignores TZ, verify the stored dates on a Windows host before claiming it.
        start.Environment["TZ"] = "UTC";
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{soffice}'.");

        // Drain both pipes so that a chatty converter cannot block on a full one.
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException canceled)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"LibreOffice did not finish the {type} conversion in {timeout.TotalSeconds:0} seconds.", canceled);
        }

        return FormattableString.Invariant($"exit {process.ExitCode}: {await output.ConfigureAwait(false)} {await errors.ConfigureAwait(false)}").Trim();
    }
}
