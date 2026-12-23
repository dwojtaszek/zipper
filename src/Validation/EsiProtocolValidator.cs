using System.Diagnostics;
using System.Text.RegularExpressions;
using Zipper.Config;
using Zipper.Protocols;

namespace Zipper.Validation;

/// <summary>
/// Audits a Production Set directory against a declarative <see cref="EsiProtocolProfile"/>
/// and populates the unified <see cref="ProductionSetValidationReport"/> v2 contract.
/// </summary>
internal static class EsiProtocolValidator
{
    private static readonly string[] DeliveryFolders = ["IMAGES", "TEXT", "NATIVES", "ORIGINALS"];

    internal static ProductionSetValidationReport AuditDirectory(string directoryPath, EsiProtocolProfile? profile, IEnumerable<string>? readerCandidates = null)
    {
        var report = new ProductionSetValidationReport
        {
            ProtocolId = profile?.Id,
        };

        if (!Directory.Exists(directoryPath))
        {
            AddError(report, "ESI_DIR_NOT_FOUND", $"Production directory not found: '{directoryPath}'.");
            FinalizeStatus(report);
            return report;
        }

        CheckNativePaths(directoryPath, report);

        if (profile is null)
        {
            report.Checks["protocol"] = "skipped-no-protocol";
            FinalizeStatus(report);
            return report;
        }

        CheckFolderCaps(directoryPath, profile, report);
        CheckFilenamePolicy(directoryPath, profile, report);
        CheckDatBom(directoryPath, profile, report);
        CheckArchive7Zip(directoryPath, profile, report, readerCandidates ?? ReaderCandidates());
        FinalizeStatus(report);
        return report;
    }

    private static void CheckNativePaths(string root, ProductionSetValidationReport report)
    {
        if (!File.Exists(Path.Combine(root, ProductionSetPostValidator.DatRelativePath)))
        {
            return;
        }

        var settings = ProductionManifestWriter.ReadSettings(Path.Combine(root, "_manifest.json"));
        var request = new FileGenerationRequest
        {
            LoadFile = new LoadFileConfig { Encoding = settings.Encoding },
            Delimiters = new DelimiterConfig
            {
                ColumnDelimiter = ProductionManifestWriter.ParseDelimiter(settings.ColumnDelimiter, '\x14').ToString(),
                QuoteDelimiter = settings.QuoteDelimiter is ""
                    ? string.Empty
                    : ProductionManifestWriter.ParseDelimiter(settings.QuoteDelimiter, '\xfe').ToString(),
            },
        };

        var findings = ProductionSetPostValidator.FindNativePathErrors(root, request);
        report.Findings.AddRange(findings);
        report.ErrorCount += findings.Count;
    }

    private static void CheckFolderCaps(string root, EsiProtocolProfile profile, ProductionSetValidationReport report)
    {
        bool violated = false;
        foreach (var bucket in DeliveryFolders)
        {
            string bucketPath = Path.Combine(root, bucket);
            if (!Directory.Exists(bucketPath))
            {
                continue;
            }

            foreach (var dir in Directory.EnumerateDirectories(bucketPath, "*", SearchOption.AllDirectories).Prepend(bucketPath))
            {
                int fileCount = Directory.EnumerateFiles(dir).Count();
                if (fileCount > profile.MaxFilesPerFolder)
                {
                    violated = true;
                    AddError(
                        report,
                        "ESI_FOLDER_CAP",
                        $"Folder '{Path.GetRelativePath(root, dir)}' has {fileCount} files (limit {profile.MaxFilesPerFolder} for {profile.Id}).");
                }
            }
        }

        report.Checks["folder-file-cap"] = violated ? "failed" : "checked";
    }

    private static void CheckFilenamePolicy(string root, EsiProtocolProfile profile, ProductionSetValidationReport report)
    {
        var regex = profile.GetCompiledFilenameRegex();
        bool violated = false;

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            string relative = Path.GetRelativePath(root, file);
            try
            {
                if (!regex.IsMatch(name))
                {
                    violated = true;
                    AddError(
                        report,
                        "ESI_FILENAME_POLICY",
                        $"Filename '{relative}' violates {profile.Id} pattern '{profile.FilenamePattern}'.");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                violated = true;
                AddError(
                    report,
                    "ESI_FILENAME_POLICY",
                    $"Filename '{relative}' timed out matching {profile.Id} pattern '{profile.FilenamePattern}'.");
            }
        }

        report.Checks["filename-policy"] = violated ? "failed" : "checked";
    }

    private static void CheckDatBom(string root, EsiProtocolProfile profile, ProductionSetValidationReport report)
    {
        if (!profile.RequireDatBom)
        {
            report.Checks["dat-bom"] = "not-required";
            return;
        }

        var datFiles = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (datFiles.Count == 0)
        {
            report.Checks["dat-bom"] = "skipped-no-dat";
            return;
        }

        bool violated = false;
        foreach (var dat in datFiles)
        {
            using var stream = File.OpenRead(dat);
            byte[] bom = new byte[3];
            int read = stream.Read(bom, 0, 3);
            if (read < 3 || bom[0] != 0xEF || bom[1] != 0xBB || bom[2] != 0xBF)
            {
                violated = true;
                AddError(report, "ESI_DAT_BOM", $"DAT file '{Path.GetRelativePath(root, dat)}' is missing UTF-8 BOM required by {profile.Id}.");
            }
        }

        report.Checks["dat-bom"] = violated ? "failed" : "checked";
    }

    private static void CheckArchive7Zip(string root, EsiProtocolProfile profile, ProductionSetValidationReport report, IEnumerable<string> readerCandidates)
    {
        if (!string.Equals(profile.ArchiveReader, "7zip", StringComparison.OrdinalIgnoreCase))
        {
            report.Checks["archive-7zip"] = "not-required";
            return;
        }

        var zips = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (zips.Count == 0)
        {
            report.Checks["archive-7zip"] = "skipped-no-zip";
            return;
        }

        var installed = readerCandidates.Where(File.Exists).Distinct().ToArray();
        foreach (var zip in zips)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("t");
                psi.ArgumentList.Add(zip);
                using var proc = StartReader(installed, psi);
                if (proc is null)
                {
                    report.Checks["archive-7zip"] = "skipped-tool-unavailable";
                    return;
                }

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                if (!proc.WaitForExit(15_000))
                {
                    try
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                        // Process exited between WaitForExit and Kill.
                    }

                    AddError(report, "ESI_7ZIP_TIMEOUT", $"7-Zip timed out verifying archive '{Path.GetFileName(zip)}'.");
                    report.Checks["archive-7zip"] = "failed";
                    return;
                }

                if (proc.ExitCode != 0)
                {
                    AddError(report, "ESI_7ZIP_VERIFY", $"7-Zip failed to verify archive '{Path.GetFileName(zip)}'.");
                    report.Checks["archive-7zip"] = "failed";
                    return;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                report.Checks["archive-7zip"] = "skipped-tool-unavailable";
                return;
            }
        }

        report.Checks["archive-7zip"] = "checked";
    }

    private static Process? StartReader(string[] installed, ProcessStartInfo psi)
    {
        foreach (var sevenZipPath in installed)
        {
            try
            {
                psi.FileName = sevenZipPath;
                var process = Process.Start(psi);
                if (process is not null)
                {
                    return process;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // A stale or non-executable installation must not hide another reader.
            }
        }

        return null;
    }

    private static IEnumerable<string> ReaderCandidates()
    {
        bool windows = OperatingSystem.IsWindows();
        string[] roots = windows
            ? [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)]
            : ["/usr/bin", "/usr/local/bin", "/opt/homebrew/bin"];

        return ReaderCandidates(windows, roots, Environment.GetEnvironmentVariable("PATH") ?? string.Empty);
    }

    internal static IEnumerable<string> ReaderCandidates(bool windows, string[] roots, string searchPath)
    {
        var installed = windows ? roots.Where(Path.IsPathFullyQualified).Select(root => Path.Combine(root, "7-Zip")) : roots;
        var directories = searchPath.Split(Path.PathSeparator).Select(entry => entry.Trim('"'));
        foreach (var directory in installed.Concat(directories).Where(Path.IsPathFullyQualified))
        {
            yield return Path.Combine(directory, windows ? "7z.exe" : "7z");
            yield return Path.Combine(directory, windows ? "7zz.exe" : "7zz");
        }
    }

    private static void AddError(ProductionSetValidationReport report, string code, string message)
    {
        report.Findings.Add(new ValidationReportFinding
        {
            Code = code,
            Severity = "error",
            Message = message,
        });
        report.ErrorCount++;
    }

    private static void FinalizeStatus(ProductionSetValidationReport report)
    {
        report.Status = report.ErrorCount > 0 ? "failed" : "passed";
    }
}
