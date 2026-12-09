using Zipper.Validation;

namespace Zipper;

/// <summary>
/// Loadfile-Only generation mode — emits a load file plus its properties sidecar without producing native files.
/// </summary>
internal sealed class LoadFileOnlyMode : IGenerationMode
{
    private readonly Func<FileGenerationRequest, CancellationToken, Task<LoadFileOnlyResult>> _generate;

    public LoadFileOnlyMode(Func<FileGenerationRequest, CancellationToken, Task<LoadFileOnlyResult>> generate)
    {
        ArgumentNullException.ThrowIfNull(generate);
        _generate = generate;
    }

    public async Task RunAsync(FileGenerationRequest request, CancellationToken cancellationToken = default)
    {
        Console.WriteLine("Starting loadfile-only generation...");
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Format: {0}", string.Join(", ", request.LoadFile.Formats)));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Count: {0:N0}", request.Output.FileCount));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Output Path: {0}", request.Output.OutputPath));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Encoding: {0}", request.LoadFile.Encoding));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  EOL: {0}", request.Delimiters.EndOfLine));

        if (request.Chaos.ChaosMode)
        {
            if (!string.IsNullOrEmpty(request.Chaos.ChaosScenario))
            {
                var scenario = ChaosScenarios.GetByName(request.Chaos.ChaosScenario);
                if (scenario != null)
                {
                    if (string.IsNullOrEmpty(request.Chaos.ChaosAmount))
                    {
                        request.Chaos = request.Chaos with { ChaosAmount = scenario.DefaultAmount };
                    }

                    if (!scenario.GenerateAdversarialValues)
                    {
                        request.Chaos = request.Chaos with { ChaosTypes = string.IsNullOrEmpty(scenario.ChaosTypes) ? null : scenario.ChaosTypes };
                    }

                    Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Chaos Scenario: {0} ({1})", scenario.Name, scenario.Description));
                }
                else
                {
                    Console.Error.WriteLine($"  Warning: Chaos scenario '{request.Chaos.ChaosScenario}' not found; falling back to the supplied --chaos-types/--chaos-amount (if any).");
                }
            }

            Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Chaos Mode: Enabled (amount: {0})", request.Chaos.ChaosAmount ?? "1%"));
            if (!string.IsNullOrEmpty(request.Chaos.ChaosTypes) && !ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario))
            {
                Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Chaos Types: {0}", request.Chaos.ChaosTypes));
            }
            else if (ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario))
            {
                Console.WriteLine("  Adversarial Values: enabled");
            }
        }

        var result = await _generate(request, cancellationToken).ConfigureAwait(false);

        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "\n\nGeneration complete in {0:F1} seconds.", result.GenerationTime.TotalSeconds));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Load file: {0}", result.LoadFilePath));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Properties: {0}", result.PropertiesFilePath));
        Console.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "  Records: {0:N0}", result.TotalRecords));

        bool adversarialValues = ChaosScenarios.GeneratesAdversarialValues(request.Chaos.ChaosScenario);
        if (!string.IsNullOrEmpty(result.LoadFilePath))
        {
            ValidateGeneratedLoadFiles(request, result, adversarialValues);
        }
    }

    private static void ValidateGeneratedLoadFiles(
        FileGenerationRequest request,
        LoadFileOnlyResult result,
        bool adversarialValues)
    {
        bool isChaosMode = request.Chaos.ChaosMode && !adversarialValues;
        var (loadFiles, extraStandardLoadFiles) = CollectGeneratedLoadFiles(request, result.LoadFilePath, isChaosMode);

        if (loadFiles.Count > 0 || !isChaosMode)
        {
            ValidationOrchestrator.RunAfterGeneration(new ValidationContext
            {
                LoadFiles = loadFiles,
                Request = request,
                IsChaosMode = isChaosMode,
            });
        }

        if (extraStandardLoadFiles.Count > 0)
        {
            ValidationOrchestrator.RunAfterGeneration(new ValidationContext
            {
                LoadFiles = extraStandardLoadFiles,
                Request = request,
                IsChaosMode = false,
                OnlyExtraCrossFormatLoadFiles = true,
            });
        }
    }

    private static (Dictionary<string, string> Primary, Dictionary<string, string> ExtraStandard) CollectGeneratedLoadFiles(
        FileGenerationRequest request,
        string primaryLoadFilePath,
        bool isChaosMode)
    {
        var formats = request.LoadFile.Formats.Count > 0 ? request.LoadFile.Formats : new[] { LoadFileFormat.Dat };
        bool isCrossFormat = ChaosScenarios.IsCrossFormat(request.Chaos.ChaosScenario);
        string primaryExtension = isCrossFormat ? ".dat" : GetLoadFileExtension(formats[0]);
        string? basePath = primaryLoadFilePath.EndsWith(primaryExtension, StringComparison.OrdinalIgnoreCase)
            ? primaryLoadFilePath[..^primaryExtension.Length]
            : null;

        var loadFiles = new Dictionary<string, string>();
        var extraStandardLoadFiles = new Dictionary<string, string>();

        if (isCrossFormat)
        {
            AddCrossFormatPair(loadFiles, primaryLoadFilePath, basePath);
        }

        CollectRequestedFormats(formats, isCrossFormat, isChaosMode, primaryLoadFilePath, basePath, loadFiles, extraStandardLoadFiles);
        return (loadFiles, extraStandardLoadFiles);
    }

    private static void CollectRequestedFormats(
        IReadOnlyList<LoadFileFormat> formats,
        bool isCrossFormat,
        bool isChaosMode,
        string primaryLoadFilePath,
        string? basePath,
        Dictionary<string, string> loadFiles,
        Dictionary<string, string> extraStandardLoadFiles)
    {
        for (int i = 0; i < formats.Count; i++)
        {
            if (i > 0 && basePath is null)
            {
                continue;
            }

            var format = formats[i];
            bool isExtraCrossFormat = isCrossFormat && format is not LoadFileFormat.Dat and not LoadFileFormat.Opt;
            string? filePath = ResolveFormatFilePath(format, i, primaryLoadFilePath, basePath, isCrossFormat, isExtraCrossFormat);
            if (filePath is null || !File.Exists(filePath))
            {
                continue;
            }

            var targetMap = isChaosMode && isExtraCrossFormat ? extraStandardLoadFiles : loadFiles;
            targetMap[GetLoadFileName(format)] = filePath;
        }
    }

    // Cross-format generation always emits the DAT/OPT pair, even when only an extra format
    // was requested, so validate the pair whenever the generator produced it.
    private static void AddCrossFormatPair(
        Dictionary<string, string> loadFiles,
        string primaryLoadFilePath,
        string? basePath)
    {
        if (basePath is null)
        {
            return;
        }

        if (File.Exists(primaryLoadFilePath))
        {
            loadFiles[GetLoadFileName(LoadFileFormat.Dat)] = primaryLoadFilePath;
        }

        string optPath = basePath + GetLoadFileExtension(LoadFileFormat.Opt);
        if (File.Exists(optPath))
        {
            loadFiles[GetLoadFileName(LoadFileFormat.Opt)] = optPath;
        }
    }

    private static string? ResolveFormatFilePath(
        LoadFileFormat format,
        int index,
        string primaryLoadFilePath,
        string? basePath,
        bool isCrossFormat,
        bool isExtraCrossFormat)
    {
        if (isExtraCrossFormat)
        {
            return basePath is null ? null : $"{basePath}_{format.ToString().ToLowerInvariant()}{GetLoadFileExtension(format)}";
        }

        if (index == 0 && (!isCrossFormat || format == LoadFileFormat.Dat))
        {
            return primaryLoadFilePath;
        }

        return basePath is null ? null : basePath + GetLoadFileExtension(format);
    }

    private static string GetLoadFileName(LoadFileFormat format) => format switch
    {
        LoadFileFormat.Opt => "opt",
        LoadFileFormat.Csv => "csv",
        LoadFileFormat.EdrmXml => "edrmxml",
        LoadFileFormat.Concordance => "concordance",
        _ => "dat",
    };

    private static string GetLoadFileExtension(LoadFileFormat format) => format switch
    {
        LoadFileFormat.Opt => ".opt",
        LoadFileFormat.Csv => ".csv",
        LoadFileFormat.EdrmXml => ".xml",
        LoadFileFormat.Concordance => ".concordance.dat",
        _ => ".dat",
    };
}
