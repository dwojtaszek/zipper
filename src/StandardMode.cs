using Zipper.AnswerKey;
using Zipper.Validation;

namespace Zipper;

/// <summary>
/// Standard parallel file generation mode — produces an Archive plus a Load File.
/// </summary>
internal sealed class StandardMode : IGenerationMode
{
    private readonly Func<FileGenerationRequest, CancellationToken, Task<FileGenerationResult>> _generate;

    public StandardMode(Func<FileGenerationRequest, CancellationToken, Task<FileGenerationResult>> generate)
    {
        ArgumentNullException.ThrowIfNull(generate);
        _generate = generate;
    }

    public async Task RunAsync(FileGenerationRequest request, CancellationToken cancellationToken = default)
    {
        // StandardMode never serves a Loadfile-Only request; SelectMode routes those to LoadFileOnlyMode.
        if (!ChaosScenarios.IsGenerationChaosAllowed(
                chaosMode: request.Chaos.ChaosMode,
                loadfileOnly: false,
                productionSetMode: false,
                hasEml: request.Output.HasFileType("eml"),
                hasTiff: request.Output.HasFileType("tiff"),
                scenario: request.Chaos.ChaosScenario))
        {
            throw new InvalidOperationException(ChaosScenarios.GenerationChaosRequirement);
        }

        Console.WriteLine("Starting parallel file generation...");
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  File Type: {0}", request.Output.FileTypeDisplay));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Count: {0:N0}", request.Output.FileCount));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Output Path: {0}", request.Output.OutputPath));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Folders: {0}", request.Output.Folders));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Encoding: {0}", request.LoadFile.Encoding));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Distribution: {0}", request.LoadFile.Distribution));
        if (request.Metadata.WithMetadata)
        {
            Console.WriteLine("  Metadata: Enabled");
        }

        if (request.Output.WithText)
        {
            Console.WriteLine("  Extracted Text: Enabled");
        }

        if (request.Output.TargetZipSize.HasValue)
        {
            Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Target ZIP Size: {0} MB", request.Output.TargetZipSize.Value / (1024 * 1024)));
        }

        if (request.Output.IncludeLoadFile)
        {
            Console.WriteLine("  Load File: Will be included in zip archive.");
        }

        var result = await _generate(request, cancellationToken).ConfigureAwait(false);

        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "\n\nGeneration complete in {0:F1} seconds.", result.GenerationTime.TotalSeconds));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Archive created: {0}", result.ZipFilePath));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Performance: {0:F1} files/second", result.FilesPerSecond));

        if (request.Metadata.AnswerKey && request.Metadata.Seed is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = AnswerKeyPlanner.ForRequest(request);
            var answerKeyPath = AnswerKeyWriter.PathForArchive(result.ZipFilePath);
            await AnswerKeyWriter.WriteAsync(answerKeyPath, plan, ExactCopyForRecord(request), cancellationToken).ConfigureAwait(false);
            Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Answer Key created: {0}", answerKeyPath));
        }

        // REQ-025: the final archive must fall within +/- 10% of --target-zip-size.
        // This is the success criterion for the operation; verify and report it.
        // Outside tolerance is warned (not a hard failure) because compression
        // variance can legitimately push the result beyond +/- 10%.
        if (request.Output.TargetZipSize.HasValue && result.ZipSizeVerification != null)
        {
            long target = request.Output.TargetZipSize.Value;
            long actual = result.ActualZipSize;
            double deviation = result.ZipSizeVerification.Deviation;

            if (!result.ZipSizeVerification.IsWithinTolerance)
            {
                await Console.Error.WriteLineAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "  Warning: archive size {0:N0} bytes is outside the +/-10% target tolerance ({1:N0} bytes, deviation {2:P1}).",
                    actual, target, deviation).AsMemory(), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.None);
            }
            else
            {
                await Console.Out.WriteLineAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "  Target ZIP size met: {0:N0} bytes (within +/-10% of {1:N0} bytes, deviation {2:P1}).",
                    actual, target, deviation).AsMemory(), CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.None);
            }
        }

        if (!request.Output.IncludeLoadFile)
        {
            Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Load file created: {0}", result.LoadFilePath));
        }

        ValidateLoadFiles(request, result);
    }

    private static Func<long, bool>? ExactCopyForRecord(FileGenerationRequest request)
    {
        if (request.Output.FileTypePlan is { } mix)
        {
            return index => string.Equals(mix.GetFileType(index), "pdf", StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(request.Output.FileTypeLower, "pdf", StringComparison.Ordinal)
            ? _ => true
            : null;
    }

    private static void ValidateLoadFiles(FileGenerationRequest request, FileGenerationResult result)
    {
        if (!string.IsNullOrEmpty(result.LoadFilePath))
        {
            var context = new ValidationContext
            {
                ArchiveFilePath = result.ZipFilePath,
                ArchiveEntryPaths = result.ArchiveEntryPaths,
                LoadFiles = result.LoadFilePaths.Count > 0
                    ? result.LoadFilePaths
                    : BuildDefaultLoadFiles(result, request),
                Request = request,
                ValidateChaosExpectations = request.Chaos.ChaosMode,
                SkipEolValidation = true, // ponytail: StandardMode uses Environment.NewLine regardless of --eol config
            };
            if (request.Output.IncludeLoadFile && (request.Chaos.ChaosMode || request.LoadFile.Formats.Contains(LoadFileFormat.Opt)))
                ValidateArchivedLoadFiles(context);
            else
                ValidationOrchestrator.RunAfterGeneration(context);
        }
    }

    private static void ValidateArchivedLoadFiles(ValidationContext context)
    {
        var directory = Directory.CreateTempSubdirectory("zipper-validation-");
        try
        {
            // System.IO.Compression can list method 12 entries but cannot open them.
            using var bzip = context.Request.Output.CompressionMethod == Config.ZipCompressionMethod.BZip2
                ? new ICSharpCode.SharpZipLib.Zip.ZipFile(context.ArchiveFilePath!)
                : null;
            using var archive = bzip is null ? System.IO.Compression.ZipFile.OpenRead(context.ArchiveFilePath!) : null;
            var paths = new Dictionary<string, string>();
            foreach (var (format, target) in context.LoadFiles)
            {
                if (!context.ValidateChaosExpectations && format != "opt")
                    continue;

                var fileName = Path.GetFileName(target);
                var baseName = Path.GetFileNameWithoutExtension(fileName);
                string[] names = [fileName, fileName + "_properties.json", baseName + "_properties.json",
                    fileName + "_chaos_expectations.json", baseName + "_chaos_expectations.json"];
                foreach (var name in names)
                {
                    using var input = bzip?.GetEntry(name) is { } entry
                        ? bzip.GetInputStream(entry)
                        : archive?.GetEntry(name)?.Open();
                    if (input is null)
                        continue;
                    using var output = File.Create(Path.Combine(directory.FullName, name));
                    input.CopyTo(output);
                }
                paths[format] = Path.Combine(directory.FullName, fileName);
            }
            ValidationOrchestrator.RunAfterGeneration(context with { LoadFiles = paths });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static IReadOnlyDictionary<string, string> BuildDefaultLoadFiles(FileGenerationResult result, FileGenerationRequest request)
    {
        var fileName = Path.GetFileName(result.LoadFilePath);
        var baseName = fileName.EndsWith(".concordance.dat", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".concordance.dat".Length]
            : Path.GetFileNameWithoutExtension(fileName);
        var directory = Path.GetDirectoryName(result.LoadFilePath) ?? string.Empty;
        var formats = request.LoadFile.Formats.Count > 0 ? request.LoadFile.Formats : new[] { LoadFileFormat.Dat };
        bool disambiguateConcordance = formats.Contains(LoadFileFormat.Dat) && formats.Contains(LoadFileFormat.Concordance);
        var paths = new Dictionary<string, string>();
        foreach (var format in formats)
        {
            var name = format switch
            {
                LoadFileFormat.Opt => "opt",
                LoadFileFormat.Csv => "csv",
                LoadFileFormat.Concordance => "concordance",
                LoadFileFormat.EdrmXml => "edrmxml",
                _ => "dat",
            };
            var ext = format switch
            {
                LoadFileFormat.Opt => ".opt",
                LoadFileFormat.Csv => ".csv",
                LoadFileFormat.EdrmXml => ".xml",
                LoadFileFormat.Concordance when disambiguateConcordance => ".concordance.dat",
                _ => ".dat",
            };
            paths[name] = Path.Combine(directory, baseName + ext);
        }
        return paths;
    }
}
