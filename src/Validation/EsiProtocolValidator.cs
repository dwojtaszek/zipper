using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
        CheckFieldContract(directoryPath, profile, report);
        CheckArchiveCompressionMethods(directoryPath, profile, report);
        CheckArchive7Zip(directoryPath, profile, report, readerCandidates ?? ReaderCandidates());
        FinalizeStatus(report);
        return report;
    }

    private static readonly Regex TimeZonePattern = new(
        @"^(GMT|UTC([+-]\d{2}:\d{2})?|[A-Z]{2,5})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly string[] ValidTimeFormats = ["hh:mm tt", "h:mm tt", "HH:mm:ss", "HH:mm"];

    private static void CheckFieldContract(string root, EsiProtocolProfile profile, ProductionSetValidationReport report)
    {
        if (profile.FieldContract is not { } contract)
        {
            return;
        }

        string datPath = Path.Combine(root, ProductionSetPostValidator.DatRelativePath);
        if (!File.Exists(datPath))
        {
            report.Checks["field-contract"] = "skipped-no-dat";
            return;
        }

        var settings = ProductionManifestWriter.ReadSettings(Path.Combine(root, "_manifest.json"));
        char colDelim = ProductionManifestWriter.ParseDelimiter(settings.ColumnDelimiter, '\x14');
        char quoteDelim = settings.QuoteDelimiter is ""
            ? '\0'
            : ProductionManifestWriter.ParseDelimiter(settings.QuoteDelimiter, '\xfe');
        Encoding encoding = EncodingHelper.GetEncoding(settings.Encoding ?? "UTF-8") ?? Encoding.UTF8;

        using var reader = new StreamReader(datPath, encoding);
        if (reader.ReadLine() is not string header)
        {
            AddError(report, "ESI_MISSING_FIELD", $"DAT file '{ProductionSetPostValidator.DatRelativePath}' is empty.");
            report.Checks["field-contract"] = "failed";
            return;
        }

        bool violated = false;
        List<string> headers = SplitDatLine(header, colDelim, quoteDelim);
        var headerIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < headers.Count; i++)
        {
            headerIndex.TryAdd(headers[i], i);
        }

        var requiredHeaders = contract.GetRequiredDatHeaders();
        foreach (string requiredHeader in requiredHeaders)
        {
            if (!headerIndex.ContainsKey(requiredHeader))
            {
                violated = true;
                AddError(
                    report,
                    "ESI_MISSING_FIELD",
                    $"Missing required {profile.Id} DAT field '{requiredHeader}'.");
            }
        }

        if (!violated && !headers.SequenceEqual(requiredHeaders, StringComparer.Ordinal))
        {
            violated = true;
            AddError(report, "ESI_INVALID_HEADER", $"DAT header must match the exact {profile.Id} field names and order.");
        }

        var fieldByHeader = contract.Fields.ToDictionary(f => f.DatHeader, StringComparer.OrdinalIgnoreCase);
        string imagesRoot = Path.Combine(root, "IMAGES");
        HashSet<string>? imageFilesLower = null;
        if (Directory.Exists(imagesRoot))
        {
            imageFilesLower = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(imagesRoot, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                imageFilesLower.Add(name);
                if (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    violated = true;
                    AddError(
                        report,
                        "ESI_IMAGE_POLICY",
                        $"PDF image '{Path.GetRelativePath(root, file)}' is not acceptable under {profile.Id}.");
                }
            }
        }

        headerIndex.TryGetValue("FIRSTBATES", out int firstBatesIdx);
        bool hasFirstBates = headerIndex.ContainsKey("FIRSTBATES");
        headerIndex.TryGetValue("FILE_EXTEN", out int fileExtenIdx);
        bool hasFileExten = headerIndex.ContainsKey("FILE_EXTEN");
        headerIndex.TryGetValue(contract.Rules.AllCustodians.FieldName, out int allCustodiansIdx);
        bool hasAllCustodians = headerIndex.ContainsKey(contract.Rules.AllCustodians.FieldName);
        headerIndex.TryGetValue("SHA256", out int sha256Idx);
        bool hasSha256 = headerIndex.ContainsKey("SHA256");
        headerIndex.TryGetValue("LINK", out int linkIdx);
        bool hasLink = headerIndex.ContainsKey("LINK");
        string productionRoot = Path.GetFullPath(root);

        for (int lineNum = 2; reader.ReadLine() is string line; lineNum++)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            List<string> values = SplitDatLine(line, colDelim, quoteDelim);

            foreach (var (colName, colPos) in headerIndex)
            {
                if (colPos >= values.Count || !fieldByHeader.TryGetValue(colName, out var spec))
                {
                    continue;
                }

                string val = values[colPos].Trim();
                if (string.IsNullOrEmpty(val))
                {
                    continue;
                }

                if (string.Equals(spec.ValueKind, "date", StringComparison.OrdinalIgnoreCase))
                {
                    if (!DateOnly.TryParseExact(val, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        violated = true;
                        AddError(
                            report,
                            "ESI_INVALID_DATE",
                            $"Row {lineNum} field '{colName}' value '{val}' must be a separate date in MM/dd/yyyy format.");
                    }
                }
                else if (string.Equals(spec.ValueKind, "time", StringComparison.OrdinalIgnoreCase))
                {
                    if (val.Contains('/', StringComparison.Ordinal) || val.Contains('-', StringComparison.Ordinal)
                        || !TimeOnly.TryParseExact(val, ValidTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        violated = true;
                        AddError(
                            report,
                            "ESI_INVALID_TIME",
                            $"Row {lineNum} field '{colName}' value '{val}' must be a separate time value.");
                    }
                }
                else if (string.Equals(spec.ValueKind, "timeZone", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TimeZonePattern.IsMatch(val))
                    {
                        violated = true;
                        AddError(
                            report,
                            "ESI_INVALID_TIMEZONE",
                            $"Row {lineNum} field '{colName}' value '{val}' is not a valid separate time zone.");
                    }
                }
            }

            if (hasAllCustodians && (allCustodiansIdx >= values.Count || string.IsNullOrWhiteSpace(values[allCustodiansIdx])))
            {
                violated = true;
                AddError(
                    report,
                    "ESI_MISSING_ALLCUSTODIANS",
                    $"Row {lineNum} field '{contract.Rules.AllCustodians.FieldName}' must not be empty.");
            }

            if (hasSha256)
            {
                string sha256 = sha256Idx < values.Count ? values[sha256Idx].Trim() : string.Empty;
                if (string.IsNullOrEmpty(sha256))
                {
                    violated = true;
                    AddError(report, "ESI_SHA256_MISMATCH", $"Row {lineNum} field 'SHA256' must be the SHA-256 hash of the Native File.");
                }
                else if (hasLink && linkIdx < values.Count)
                {
                    string link = values[linkIdx].Trim();
                    string normalizedLink = link.Replace('\\', '/');
                    if (normalizedLink.StartsWith("NATIVES/", StringComparison.OrdinalIgnoreCase))
                    {
                        string nativePath = Path.GetFullPath(Path.Combine(root, link.Replace('\\', Path.DirectorySeparatorChar)));
                        string rootPrefix = productionRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        if (nativePath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(nativePath))
                        {
                            string actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(nativePath)));
                            if (!string.Equals(sha256, actual, StringComparison.OrdinalIgnoreCase))
                            {
                                violated = true;
                                AddError(
                                    report,
                                    "ESI_SHA256_MISMATCH",
                                    $"Row {lineNum} field 'SHA256' value '{sha256}' does not match Native File '{link}'.");
                            }
                        }
                    }
                }
            }

            if (imageFilesLower is not null && hasFirstBates && hasFileExten
                && firstBatesIdx < values.Count && fileExtenIdx < values.Count)
            {
                string bates = values[firstBatesIdx].Trim();
                string ext = values[fileExtenIdx].Trim();
                if (!string.IsNullOrEmpty(bates) && !string.IsNullOrEmpty(ext))
                {
                    if (ProductionSetPlanner.IsSecColorImageType(ext) && !imageFilesLower.Contains($"{bates}.jpg"))
                    {
                        violated = true;
                        AddError(
                            report,
                            "ESI_IMAGE_POLICY",
                            $"Row {lineNum} color document '{bates}' (.{ext}) requires a JPEG image '{bates}.jpg' under {profile.Id}.");
                    }
                    else if (ProductionSetPlanner.IsExcelFileType(ext)
                        && !imageFilesLower.Contains($"{bates}.tif")
                        && !imageFilesLower.Contains($"{bates}.jpg"))
                    {
                        violated = true;
                        AddError(
                            report,
                            "ESI_IMAGE_POLICY",
                            $"Row {lineNum} Excel document '{bates}' requires a Bates-named placeholder image under {profile.Id}.");
                    }
                }
            }
        }

        report.Checks["field-contract"] = violated ? "failed" : "checked";
    }

    private static List<string> SplitDatLine(string line, char colDelim, char quoteDelim)
    {
        var parts = line.Split(colDelim);
        var result = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            string trimmed = part;
            if (quoteDelim != '\0' && trimmed.Length >= 2 && trimmed[0] == quoteDelim && trimmed[^1] == quoteDelim)
            {
                trimmed = trimmed.Substring(1, trimmed.Length - 2);
            }

            result.Add(trimmed);
        }

        return result;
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

    private static void CheckArchiveCompressionMethods(string root, EsiProtocolProfile profile, ProductionSetValidationReport report)
    {
        if (!string.Equals(profile.ArchiveReader, "7zip", StringComparison.OrdinalIgnoreCase))
        {
            report.Checks["archive-compression"] = "not-required";
            return;
        }

        var zips = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (zips.Count == 0)
        {
            report.Checks["archive-compression"] = "skipped-no-zip";
            return;
        }

        bool violated = false;
        bool incomplete = false;
        foreach (var zip in zips)
        {
            try
            {
                using var stream = File.OpenRead(zip);
                if (!TryReadCentralDirectoryCompressionMethods(stream, out var methods))
                {
                    incomplete = true;
                    continue;
                }

                foreach (ushort method in methods)
                {
                    // SEC DDS Aug 2026 forbids AES-256 JPEG (96) and AE-x AES (99) compression methods.
                    if (method is 96 or 99)
                    {
                        violated = true;
                        AddError(
                            report,
                            "ESI_FORBIDDEN_COMPRESSION",
                            $"Archive '{Path.GetFileName(zip)}' uses forbidden ZIP compression method {method} under {profile.Id}.");
                    }
                }
            }
            catch (IOException)
            {
                incomplete = true;
            }
        }

        report.Checks["archive-compression"] = violated
            ? "failed"
            : incomplete
                ? "skipped-unreadable"
                : "checked";
    }

    private static bool TryReadCentralDirectoryCompressionMethods(FileStream stream, out HashSet<ushort> methods)
    {
        methods = [];
        long length = stream.Length;
        if (length < 22)
        {
            return false;
        }

        int tailSize = (int)Math.Min(length, 65_557);
        byte[] tail = new byte[tailSize];
        stream.Seek(length - tailSize, SeekOrigin.Begin);
        stream.ReadExactly(tail);

        for (int eocdPos = tailSize - 22; eocdPos >= 0; eocdPos--)
        {
            if (tail[eocdPos] != 0x50 || tail[eocdPos + 1] != 0x4B || tail[eocdPos + 2] != 0x05 || tail[eocdPos + 3] != 0x06)
            {
                continue;
            }

            ushort commentLen = BitConverter.ToUInt16(tail, eocdPos + 20);
            if (eocdPos + 22 + commentLen != tailSize)
            {
                continue;
            }

            ulong totalEntries = BitConverter.ToUInt16(tail, eocdPos + 10);
            ulong cdOffset = BitConverter.ToUInt32(tail, eocdPos + 16);
            long eocdFileOffset = length - tailSize + eocdPos;

            if (totalEntries == ushort.MaxValue || cdOffset == uint.MaxValue)
            {
                if (!TryReadZip64DirectoryPointer(stream, eocdFileOffset, out ulong z64Entries, out ulong z64Offset))
                {
                    continue;
                }

                totalEntries = z64Entries;
                cdOffset = z64Offset;
            }

            if (cdOffset > (ulong)length)
            {
                continue;
            }

            if (TryScanCentralDirectory(stream, length, (long)cdOffset, totalEntries, out methods))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadZip64DirectoryPointer(FileStream stream, long eocdFileOffset, out ulong totalEntries, out ulong cdOffset)
    {
        totalEntries = 0;
        cdOffset = 0;
        if (eocdFileOffset < 20)
        {
            return false;
        }

        Span<byte> locator = stackalloc byte[20];
        stream.Seek(eocdFileOffset - 20, SeekOrigin.Begin);
        stream.ReadExactly(locator);
        if (locator[0] != 0x50 || locator[1] != 0x4B || locator[2] != 0x06 || locator[3] != 0x07)
        {
            return false;
        }

        ulong z64EocdOffset = BitConverter.ToUInt64(locator[8..16]);
        if (z64EocdOffset > (ulong)(stream.Length - 56))
        {
            return false;
        }

        Span<byte> record = stackalloc byte[56];
        stream.Seek((long)z64EocdOffset, SeekOrigin.Begin);
        stream.ReadExactly(record);
        if (record[0] != 0x50 || record[1] != 0x4B || record[2] != 0x06 || record[3] != 0x06)
        {
            return false;
        }

        totalEntries = BitConverter.ToUInt64(record[32..40]);
        cdOffset = BitConverter.ToUInt64(record[48..56]);
        return true;
    }

    private static bool TryScanCentralDirectory(FileStream stream, long length, long cdOffset, ulong totalEntries, out HashSet<ushort> methods)
    {
        methods = [];
        stream.Seek(cdOffset, SeekOrigin.Begin);
        Span<byte> header = stackalloc byte[46];
        for (ulong i = 0; i < totalEntries; i++)
        {
            if (stream.Position + 46 > length)
            {
                return false;
            }

            stream.ReadExactly(header);
            if (header[0] != 0x50 || header[1] != 0x4B || header[2] != 0x01 || header[3] != 0x02)
            {
                return false;
            }

            ushort method = BitConverter.ToUInt16(header[10..12]);
            methods.Add(method);

            ushort nameLen = BitConverter.ToUInt16(header[28..30]);
            ushort extraLen = BitConverter.ToUInt16(header[30..32]);
            ushort commentLen = BitConverter.ToUInt16(header[32..34]);
            long skip = nameLen + extraLen + commentLen;
            if (stream.Position + skip > length)
            {
                return false;
            }

            stream.Seek(skip, SeekOrigin.Current);
        }

        return true;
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
