using System.Reflection;
using Zipper.Cli.Modules;

namespace Zipper;

public static class Program
{
    private const string Benchmark = "--benchmark";
    private const string ChaosList = "--chaos-list";

    public static async Task<int> Main(string[] args)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        args ??= [];

        if (ContainsFlag(args, "--conformance-suite", "--conformance-cases"))
            return Conformance.ConformanceCliWorkflow.Run(args);

        if (ContainsFlag(args, "--bisect-cmd", "--bisect-timeout", "--bisect-max-steps"))
            return await Bisect.BisectCliWorkflow.RunAsync(args).ConfigureAwait(false);

        if (ContainsFlag(args, "--audit-production"))
            return Validation.AuditProductionCliWorkflow.Run(args);

        if (ContainsFlag(args, "--score-answer-key"))
            return AnswerKey.AnswerKeyScorerCliWorkflow.Run(args);

        if (ContainsFlag(args, "--check-export"))
            return await Validation.CheckExportCliWorkflow.RunAsync(args).ConfigureAwait(false);

        if (ContainsFlag(args, "--explain-request") && ContainsFlag(args, Benchmark, "--zip-workload", ChaosList, "--compare-production-manifests", "--archive-test-suite", "--archive-test-cases", "--overlay-sequence", "--capture-shape", "--regenerate-from-shape", "--version", "--check-export", "--audit-production", "--score-answer-key"))
        {
            await Console.Error.WriteLineAsync("Error: --explain-request requires an ordinary generation request and cannot be combined with standalone commands.");
            return 1;
        }

        if (args.Length == 1 && string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase))
        {
            var asm = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(Program).Assembly;
            var infoVer = asm.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var fileVer = asm.GetCustomAttribute<System.Reflection.AssemblyFileVersionAttribute>()?.Version;
            var asmVer = asm.GetName().Version?.ToString();
            var version = !string.IsNullOrEmpty(infoVer) ? infoVer : (fileVer ?? asmVer ?? "2.0.0");
            Console.WriteLine($"Zipper v{version} https://github.com/dwojtaszek/zipper/");
            return 0;
        }

        var rawFlag = args.FirstOrDefault(arg => Cli.Modules.RawCollectionModule.Flags.Contains(arg, StringComparer.OrdinalIgnoreCase));
        if (rawFlag is not null && ContainsFlag(args, Benchmark, "--zip-workload", ChaosList))
        {
            await Console.Error.WriteLineAsync($"Error: {rawFlag} cannot be combined with --benchmark, --zip-workload or --chaos-list.");
            return 1;
        }

        if (ContainsFlag(args, "--zip-workload") && ContainsFlag(args, Benchmark, ChaosList))
        {
            await Console.Error.WriteLineAsync("Error: --zip-workload must be a standalone command.");
            return 1;
        }

        if (args.Length > 0 && string.Equals(args[0], "--zip-workload", StringComparison.OrdinalIgnoreCase))
        {
            return await RunWithCancellationAsync(
                ct => PerformanceBenchmarkRunner.RunZipWorkloadAsync(args[1..], ct)).ConfigureAwait(false);
        }

        // ADR-0008 / REQ-208: the Archive Test workflow is a closed flag set, but
        // --benchmark and --chaos-list short-circuit before parsing — detect their
        // combination with the Archive Test flags here, before either early exit wins.
        if (ContainsFlag(args, "--archive-test-suite", "--archive-test-cases")
            && ContainsFlag(args, Benchmark, ChaosList))
        {
            Console.Error.WriteLine("Error: --archive-test-suite cannot be combined with --benchmark or --chaos-list.");
            return 1;
        }

        if (ContainsFlag(args, "--overlay-sequence")
            && ContainsFlag(args, Benchmark, ChaosList))
        {
            Console.Error.WriteLine("Error: --overlay-sequence cannot be combined with --benchmark or --chaos-list.");
            return 1;
        }

        if (ContainsFlag(args, "--capture-shape", "--regenerate-from-shape")
            && ContainsFlag(args, Benchmark, ChaosList))
        {
            Console.Error.WriteLine("Error: --capture-shape cannot be combined with --benchmark or --chaos-list.");
            return 1;
        }

        if (args.Contains(Benchmark, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var report = await PerformanceBenchmarkRunner.RunBenchmarksAsync().ConfigureAwait(false);
                return report.OverallPassed ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"\nBenchmark error: {ex.Message}");
                return 1;
            }
        }

        if (args.Contains(ChaosList, StringComparer.OrdinalIgnoreCase))
        {
            ChaosScenarios.PrintScenarioList();
            return 0;
        }

        var modules = CliModules.Create();
        if (args.Length == 0)
        {
            Cli.HelpTextGenerator.Show();
            return 1;
        }

        if (!modules.Parse(args))
        {
            return 1;
        }

        return await RunWithCancellationAsync(ct => RunGenerationCliAsync(modules, ct)).ConfigureAwait(false);
    }

    private static async Task<int> RunWithCancellationAsync(Func<CancellationToken, Task<int>> run)
    {
        using var cts = new CancellationTokenSource();
        using var sigInt = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGINT,
            context =>
            {
                context.Cancel = true;
                cts.Cancel();
            });
        using var sigTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM,
            context =>
            {
                context.Cancel = true;
                cts.Cancel();
            });

        return await run(cts.Token).ConfigureAwait(false);
    }

    private static async Task<int> RunGenerationCliAsync(CliModuleSet modules, CancellationToken cancellationToken)
    {
        // ADR-0008: the Archive Test workflow short-circuits before comparison and
        // Pipeline.Build. Its closed flag set is enforced inside the workflow, so a
        // mixed comparison/generation invocation is rejected before anything writes.
        if (modules.ArchiveTest.IsRequested)
        {
            return await ArchiveTests.ArchiveTestCliWorkflow.RunAsync(modules, cancellationToken).ConfigureAwait(false);
        }

        if (modules.OverlaySequence.IsRequested)
        {
            return await OverlaySequences.OverlaySequenceCliWorkflow.RunAsync(modules, cancellationToken).ConfigureAwait(false);
        }

        if (modules.ShapeCapture.IsRequested)
        {
            return await ShapeCapture.ShapeCaptureCliWorkflow.RunAsync(modules, cancellationToken).ConfigureAwait(false);
        }

        if (!modules.Comparison.TryBuild(out var comparison))
        {
            return 1;
        }

        if (comparison is not null)
        {
            try
            {
                var success = await ManifestComparison.ProductionManifestComparer.CompareAndReportAsync(
                    comparison.ManifestPaths, comparison.Mode, comparison.OutputPath).ConfigureAwait(false);
                return success ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        }

        if (modules.RawCollection.IsRequested)
        {
            return RawCollections.RawCollectionCliWorkflow.Run(modules);
        }

        var request = Cli.Pipeline.Build(modules);
        if (request is null)
        {
            return 1;
        }

        IGenerationMode mode = SelectMode(request);
        if (modules.Output.ExplainRequest)
        {
            ExplainRequest(request, modules, mode);
            return 0;
        }
        return await GenerationRunner.RunAsync(mode, request, cancellationToken).ConfigureAwait(false);
    }

    private static bool ContainsFlag(string[] args, params string[] flags) =>
        args.Any(arg => flags.Any(flag => string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase)));

    private static void ExplainRequest(FileGenerationRequest request, CliModuleSet modules, IGenerationMode mode)
    {
        const string supplied = "explicit";
        const string fallback = "defaulted";
        var typeOrigin = modules.Output.FileType is not null || modules.Output.FileTypes is not null ? supplied : fallback;
        if (request.SourceRecords is not null)
            typeOrigin = "implied by source input";
        var formats = string.Join(",", request.LoadFile.Formats).ToLowerInvariant();
        var formatOrigin = modules.LoadFile.IsLoadFileFormatExplicit ? supplied : fallback;
        if (request.Production.ProductionSet)
        {
            formats = "dat,opt";
            formatOrigin = "implied by Production Set";
        }
        else if (!modules.LoadFile.IsLoadFileFormatExplicit && request.LoadFile.Formats.Count > 1)
            formatOrigin = "implied by image type or cross-format Chaos";

        Console.WriteLine($"Generation Mode: {mode.GetType().Name} ({(request.LoadfileOnly || request.Production.ProductionSet ? supplied : fallback)})");
        Console.WriteLine($"File Type: {request.Output.FileTypeDisplay} ({typeOrigin})");
        Console.WriteLine($"Load File formats: {formats} ({formatOrigin})");
        Console.WriteLine($"Output encoding: {modules.Output.Encoding} ({(modules.Output.IsEncodingExplicit ? supplied : fallback)})");
        Console.WriteLine($"Metadata Columns: {ExplainMetadata(request)}");
    }

    private static string ExplainMetadata(FileGenerationRequest request)
    {
        if (request.Metadata.ColumnProfile is not null)
            return "selected by explicit Column Profile";
        if (request.Metadata.WithMetadata)
            return "enabled (explicit)";
        return request.Metadata.ShouldIncludeMetadataColumns(request.Output) ? "enabled (implied by EML)" : "disabled (defaulted)";
    }

    /// <summary>
    /// Picks the appropriate generation mode based on flags on the request.
    /// CrossCuttingRules ensures LoadfileOnly and ProductionSet are mutually exclusive.
    /// </summary>
    internal static IGenerationMode SelectMode(FileGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return (request.LoadfileOnly, request.Production?.ProductionSet ?? false) switch
        {
            (true, _) => new LoadFileOnlyMode((req, ct) => LoadFileOnlyGenerator.GenerateAsync(req, ct)),
            (_, true) => new ProductionSetMode((req, ct) => ProductionSetGenerator.GenerateAsync(req, ct)),
            _ => new StandardMode((req, ct) => new ParallelFileGenerator().GenerateFilesAsync(req, ct)),
        };
    }
}
