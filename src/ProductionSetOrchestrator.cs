using System.Text;
using Zipper.Profiles.Data;
using Zipper.Redaction;
using Zipper.RoundTrip;

namespace Zipper;

/// <summary>
/// Orchestrates production set generation by delegating all disk I/O to an <see cref="IFileMaterializer"/>
/// and all hash computation to a <see cref="IHashComputer"/>. This makes the production set logic
/// testable without the filesystem and concentrates I/O bugs in a single seam.
/// </summary>
internal static class ProductionSetOrchestrator
{
    private static readonly System.Text.Json.JsonSerializerOptions ValidationReportSerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] RedactionReasons =
    [
        "Privileged",
        "Attorney Work Product",
        "Settlement Communication",
        "Trade Secret",
        "Personal Privacy",
    ];

    /// <summary>
    /// Generates a complete production set with injected seams for testing.
    /// </summary>
    public static async Task<ProductionSetResult> GenerateAsync(
        FileGenerationRequest request,
        IFileMaterializer materializer,
        IHashComputer hashComputer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(materializer);
        ArgumentNullException.ThrowIfNull(hashComputer);

        bool hasEml = request.Output.HasFileType("eml");
        bool hasTiff = request.Output.HasFileType("tiff");
        if (!ChaosScenarios.IsGenerationChaosAllowed(
                chaosMode: request.Chaos.ChaosMode,
                loadfileOnly: request.LoadfileOnly,
                productionSetMode: true,
                hasEml: hasEml,
                hasTiff: hasTiff,
                scenario: request.Chaos.ChaosScenario))
        {
            throw new InvalidOperationException(ChaosScenarios.GenerationChaosRequirement);
        }

        if (!ChaosScenarios.IsNativeScenarioAllowed(
                scenario: request.Chaos.ChaosScenario,
                chaosMode: request.Chaos.ChaosMode,
                loadfileOnly: request.LoadfileOnly,
                hasEml: hasEml,
                hasTiff: hasTiff,
                productionSetMode: true))
        {
            throw new InvalidOperationException(ChaosScenarios.NativeScenarioRequirement);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        int rollingCount = request.Production.RollingCount;
        if (rollingCount < 1)
        {
            rollingCount = 1;
        }

        var prodIds = Cli.Modules.ProductionModule.GenerateProductionIds(request.Production.ProductionId, rollingCount);
        ProductionSetResult? lastResult = null;
        long currentBatesStart = request.Bates?.Start ?? 1;

        // Upfront check: reject existing output before generation
        for (int i = 0; i < rollingCount; i++)
        {
            var prodName = prodIds[i];
            var prodPath = Path.Combine(request.Output.OutputPath, prodName);

            if (await materializer.DirectoryExistsAsync(prodPath, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Production directory already exists: '{prodPath}'");
            }

            if (request.Production.ProductionZip)
            {
                var prodZip = Path.Combine(request.Output.OutputPath, $"{prodName}.zip");
                if (await materializer.FileExistsAsync(prodZip, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"Production zip already exists: '{prodZip}'");
                }
            }
        }

        var createdDirectories = new List<string>();
        var createdZips = new List<string>();

        for (int i = 0; i < rollingCount; i++)
        {
            var productionName = prodIds[i];
            var productionPath = Path.Combine(request.Output.OutputPath, productionName);

            try
            {
                if (await materializer.DirectoryExistsAsync(productionPath, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"Production directory already exists: '{productionPath}'");
                }

                if (request.Production.ProductionZip)
                {
                    var zipPath = Path.Combine(request.Output.OutputPath, $"{productionName}.zip");
                    if (await materializer.FileExistsAsync(zipPath, cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException($"Production zip already exists: '{zipPath}'");
                    }
                }
                long startToUse;
                if (request.Production.RollingBatesMode == Config.RollingBatesMode.Restart)
                {
                    startToUse = request.Bates?.Starts is not null && request.Bates.Starts.Count > i
                        ? request.Bates.Starts[i]
                        : request.Bates?.Start ?? 1;
                }
                else
                {
                    startToUse = request.Bates?.Starts is not null && request.Bates.Starts.Count > i
                        ? request.Bates.Starts[i]
                        : currentBatesStart;
                }

                string prefixToUse = request.Bates?.Prefixes is not null && request.Bates.Prefixes.Count > i
                    ? request.Bates.Prefixes[i]
                    : request.Bates?.Prefix ?? string.Empty;

                var effectiveBates = request.Bates is not null
                    ? request.Bates with
                    {
                        Prefix = prefixToUse,
                        Start = startToUse,
                        Prefixes = null,
                        Starts = null,
                    }
                    : null;

                var setRequest = request.Clone();
                setRequest.Bates = effectiveBates;
                setRequest.Production = request.Production with { ProductionId = productionName };

                var stepStopwatch = System.Diagnostics.Stopwatch.StartNew();
                int batesConsumed = 0;
                lastResult = await GenerateCoreAsync(
                    setRequest,
                    materializer,
                    hashComputer,
                    productionPath,
                    productionName,
                    i,
                    count => batesConsumed = count,
                    stepStopwatch,
                    createdDirectories,
                    createdZips,
                    cancellationToken).ConfigureAwait(false);

                if (ShouldComputeNextBatesStart(request, i, rollingCount))
                {
                    currentBatesStart = ComputeNextBatesStart(
                        startToUse,
                        batesConsumed,
                        request.Bates?.Increment ?? 1,
                        i + 2);
                }
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, "Error: Rolling Production Set '{0}' ({1} of {2}) failed: {3}", productionName, i + 1, rollingCount, ex.Message)).ConfigureAwait(false);

                if (ex is not Validation.ValidationFailedException)
                {
                    foreach (var zipToDelete in createdZips)
                    {
                        try
                        {
                            await materializer.DeleteFileAsync(zipToDelete, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (IOException cleanupEx)
                        {
                            System.Diagnostics.Debug.WriteLine($"Best-effort ZIP cleanup failed for {zipToDelete}: {cleanupEx.Message}");
                        }
                        catch (UnauthorizedAccessException cleanupEx)
                        {
                            System.Diagnostics.Debug.WriteLine($"Best-effort ZIP cleanup failed for {zipToDelete}: {cleanupEx.Message}");
                        }
                    }

                    foreach (var dirToDelete in createdDirectories)
                    {
                        try
                        {
                            await materializer.DeleteDirectoryAsync(dirToDelete, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (IOException cleanupEx)
                        {
                            System.Diagnostics.Debug.WriteLine($"Best-effort directory cleanup failed for {dirToDelete}: {cleanupEx.Message}");
                        }
                        catch (UnauthorizedAccessException cleanupEx)
                        {
                            System.Diagnostics.Debug.WriteLine($"Best-effort directory cleanup failed for {dirToDelete}: {cleanupEx.Message}");
                        }
                    }
                }

                throw;
            }
        }

        stopwatch.Stop();
        if (lastResult is not null)
        {
            lastResult.GenerationTime = stopwatch.Elapsed;
            return lastResult;
        }

        throw new InvalidOperationException("No production sets were generated.");
    }

    private static bool ShouldComputeNextBatesStart(FileGenerationRequest request, int setIndex, int rollingCount)
    {
        // Nothing consumes the value after the final set, or when the next set supplies its own start.
        return request.Production.RollingBatesMode == Config.RollingBatesMode.Continuous
            && setIndex + 1 < rollingCount
            && (request.Bates?.Starts is null || request.Bates.Starts.Count <= setIndex + 1);
    }

    private static long ComputeNextBatesStart(long start, int consumed, long increment, int nextSetNumber)
    {
        try
        {
            // The cast documents the 64-bit widening; checked turns a silent wrap into a failure.
            return checked(start + ((long)consumed * increment));
        }
        catch (OverflowException ex)
        {
            throw new InvalidOperationException($"Bates Number range for rolling set {nextSetNumber} is outside the supported 64-bit range.", ex);
        }
    }

    private static async Task<ProductionSetResult> GenerateCoreAsync(
        FileGenerationRequest request,
        IFileMaterializer materializer,
        IHashComputer hashComputer,
        string productionPath,
        string productionName,
        int rollingIndex,
        Action<int> onPlansGenerated,
        System.Diagnostics.Stopwatch stopwatch,
        List<string> createdDirectories,
        List<string> createdZips,
        CancellationToken cancellationToken)
    {
        // Plan document layout (no I/O)
        var plans = ProductionSetPlanner.Plan(request);
        onPlansGenerated(plans.Count);
        ProductionSetPlanner.ThrowIfOriginalsExceedFolderCap(request, plans);
        if (CustodianIdentity.TryGetClusterNumber(request.Chaos.ChaosCluster, out _))
        {
            CustodianIdentity.EnsureSeededForCluster(request);
        }

        // Run supplemental validation before any output is created
        Validation.SupplementalValidationReport? supplementalReport = null;
        if (request.Production.SupplementalProduction)
        {
            supplementalReport = await Validation.SupplementalValidator.ValidateAsync(
                request, plans[0].BatesNumber, plans[^1].BatesNumber).ConfigureAwait(false);
        }

        var dataDir = Path.Combine(productionPath, "DATA");
        int volumeCount = (int)Math.Ceiling((double)request.Output.FileCount / request.Production.VolumeSize);

        createdDirectories.Add(productionPath);

        // Create directory structure
        await SetupDirectoriesAsync(productionPath, request, volumeCount, plans, materializer, cancellationToken).ConfigureAwait(false);

        ChaosEngine? emailChaosEngine = ChaosEngineBuilder.BuildForProductionEmail(request, plans);
        ChaosEngine? tiffChaosEngine = ChaosEngineBuilder.BuildForProductionTiff(request, plans);

        // Generate files using the plan, enforcing Volume Size across materialized parent + attachment Native Files
        var (fileDataList, actualVolumeCount) = await GenerateVolumeFilesAsync(
            productionPath, request, plans, volumeCount, materializer, hashComputer, cancellationToken, emailChaosEngine, tiffChaosEngine).ConfigureAwait(false);
        volumeCount = actualVolumeCount;

        // Write DAT + OPT load files and their audits through the shared orchestrator
        var nativeAnomalies = emailChaosEngine is null && tiffChaosEngine is null
            ? null
            : ChaosEngine.NativeAnomalies(emailChaosEngine, tiffChaosEngine);
        var (datPath, optPath) = await EmitLoadFilesAsync(dataDir, request, fileDataList, materializer, cancellationToken, nativeAnomalies).ConfigureAwait(false);

        if (request.Production.PlantRedactionLeaks)
        {
            long seed = request.Metadata.Seed ?? 0;
            var leaks = new List<RedactionLeakEntry>();
            var clean = new List<RedactionCleanEntry>();
            foreach (var p in plans)
            {
                string secret = RealRedactionService.BuildSecret(seed, p.BatesNumber);
                var kind = RealRedactionService.GetLeakKindForIndex(p.Index, plans.Count);
                if (kind == RedactionLeakKind.None)
                {
                    clean.Add(new RedactionCleanEntry(p.BatesNumber, secret));
                }
                else
                {
                    string artifactPath = kind switch
                    {
                        RedactionLeakKind.TextUnderBoxPdf => Path.ChangeExtension(p.RedactedImageRelPath!, ".pdf").Replace('\\', '/'),
                        RedactionLeakKind.UnredactedTextLeft => p.TextRelPath.Replace('\\', '/'),
                        RedactionLeakKind.MetadataLeak => "DATA/loadfile.dat",
                        _ => string.Empty,
                    };
                    leaks.Add(new RedactionLeakEntry(p.BatesNumber, RealRedactionService.LeakKindName(kind), secret, artifactPath));
                }
            }

            string sidecarDir = Path.GetDirectoryName(productionPath) ?? request.Output.OutputPath;
            string sidecarPath = Path.Combine(sidecarDir, $"{Path.GetFileName(productionPath)}_redaction_answer_key.json");
            await RealRedactionService.WriteAnswerKeySidecarAsync(
                sidecarPath,
                new RedactionAnswerKey(1, seed, leaks, clean),
                cancellationToken).ConfigureAwait(false);
        }

        // Write manifest
        var manifestPath = await WriteManifestAsync(
            productionPath,
            request,
            plans,
            volumeCount,
            stopwatch.Elapsed,
            fileDataList,
            supplementalReport,
            productionName,
            rollingIndex,
            materializer).ConfigureAwait(false);

        // Run validation when running against real file system
        await ValidateProductionSetAsync(productionPath, request, fileDataList, materializer, cancellationToken).ConfigureAwait(false);

        // Optionally wrap in ZIP
        var zipPath = await CreateZipArchiveAsync(productionPath, productionName, request, materializer, createdZips, cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();

        return new ProductionSetResult
        {
            ProductionPath = productionPath,
            ZipFilePath = zipPath,
            DatFilePath = datPath,
            OptFilePath = optPath,
            ManifestPath = manifestPath,
            TotalDocuments = request.Output.FileCount,
            BatesRange = $"{plans[0].BatesNumber} - {plans[^1].BatesNumber}",
            VolumeCount = volumeCount,
            GenerationTime = stopwatch.Elapsed,
        };
    }

    private static async Task SetupDirectoriesAsync(
        string productionPath,
        FileGenerationRequest request,
        int volumeCount,
        IReadOnlyList<ProductionNativeFilePlan> plans,
        IFileMaterializer materializer,
        CancellationToken cancellationToken)
    {
        var dataDir = Path.Combine(productionPath, "DATA");
        var nativesDir = Path.Combine(productionPath, "NATIVES");
        var textDir = Path.Combine(productionPath, "TEXT");
        var imagesDir = Path.Combine(productionPath, "IMAGES");

        await materializer.CreateDirectoryAsync(dataDir, cancellationToken).ConfigureAwait(false);
        await materializer.CreateDirectoryAsync(nativesDir, cancellationToken).ConfigureAwait(false);
        await materializer.CreateDirectoryAsync(textDir, cancellationToken).ConfigureAwait(false);
        await materializer.CreateDirectoryAsync(imagesDir, cancellationToken).ConfigureAwait(false);

        bool isRedacted = request.Production.RedactedProduction;
        string? redactedImagesDir = null;
        string? redactedTextDir = null;
        if (isRedacted)
        {
            redactedImagesDir = Path.Combine(productionPath, "REDACTED", "IMAGES");
            redactedTextDir = Path.Combine(productionPath, "REDACTED", "TEXT");
            await materializer.CreateDirectoryAsync(redactedImagesDir, cancellationToken).ConfigureAwait(false);
            await materializer.CreateDirectoryAsync(redactedTextDir, cancellationToken).ConfigureAwait(false);
        }

        // Pre-create initial volume subdirectories
        for (int v = 1; v <= volumeCount; v++)
        {
            await CreateVolumeDirectoriesAsync(productionPath, isRedacted, v, materializer, cancellationToken).ConfigureAwait(false);
        }

        // Source-Driven Generation with Originals mode places Native Files in Volume-independent
        // source directories; PreserveSubdirs folders depend on final post-rollover Volume assignment
        // and are created on demand in GenerateDocumentFilesAsync.
        if (request.Production.SourcePathMode == Config.SourcePathMode.Originals && request.SourceRecords is not null)
        {
            foreach (var dir in plans.Select(p => Path.GetDirectoryName(p.NativeRelPath)).Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.Ordinal))
            {
                await materializer.CreateDirectoryAsync(Path.Combine(productionPath, dir!), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task CreateVolumeDirectoriesAsync(
        string productionPath,
        bool isRedacted,
        int volumeIndex,
        IFileMaterializer materializer,
        CancellationToken cancellationToken)
    {
        var volName = $"VOL{volumeIndex:D3}";
        await materializer.CreateDirectoryAsync(Path.Combine(productionPath, "NATIVES", volName), cancellationToken).ConfigureAwait(false);
        await materializer.CreateDirectoryAsync(Path.Combine(productionPath, "TEXT", volName), cancellationToken).ConfigureAwait(false);
        await materializer.CreateDirectoryAsync(Path.Combine(productionPath, "IMAGES", volName), cancellationToken).ConfigureAwait(false);
        if (isRedacted)
        {
            await materializer.CreateDirectoryAsync(Path.Combine(productionPath, "REDACTED", "IMAGES", volName), cancellationToken).ConfigureAwait(false);
            await materializer.CreateDirectoryAsync(Path.Combine(productionPath, "REDACTED", "TEXT", volName), cancellationToken).ConfigureAwait(false);
        }
    }

    internal sealed class VolumeAllocator
    {
        private readonly int _volumeSize;

        public VolumeAllocator(int volumeSize)
        {
            _volumeSize = volumeSize;
            CurrentVolumeIndex = 1;
            CurrentVolumeCount = 0;
        }

        public int CurrentVolumeIndex { get; private set; }

        public int CurrentVolumeCount { get; private set; }

        public (int ParentVolumeIndex, int[] ChildVolumeIndices) AllocateFamily(int materializedChildCount)
        {
            int familySize = 1 + materializedChildCount;
            if (CurrentVolumeCount > 0 && CurrentVolumeCount + familySize > _volumeSize)
            {
                CurrentVolumeIndex++;
                CurrentVolumeCount = 0;
            }

            int parentVol = CurrentVolumeIndex;
            CurrentVolumeCount++;
            if (materializedChildCount == 0)
            {
                return (parentVol, Array.Empty<int>());
            }

            var childVols = new int[materializedChildCount];
            for (int c = 0; c < materializedChildCount; c++)
            {
                if (CurrentVolumeCount >= _volumeSize)
                {
                    CurrentVolumeIndex++;
                    CurrentVolumeCount = 0;
                }

                childVols[c] = CurrentVolumeIndex;
                CurrentVolumeCount++;
            }

            return (parentVol, childVols);
        }
    }

    internal static IReadOnlyList<long> EligibleWorkItemIndexesInVolume(
        FileGenerationRequest request,
        IReadOnlyList<ProductionNativeFilePlan> plans,
        int volumeNumber,
        string fileType)
    {
        var allocator = new VolumeAllocator(request.Production.VolumeSize);
        var indexes = new List<long>();
        foreach (var plan in plans)
        {
            bool materializeChildren = request.Metadata.WithFamilies
                && string.Equals(plan.FileType, "eml", StringComparison.Ordinal);
            int childCount = materializeChildren && LoadFiles.FamilyPlan.HasAttachment(request, plan.Index + 1)
                ? 1
                : 0;
            var (parentVolume, _) = allocator.AllocateFamily(childCount);
            if (parentVolume == volumeNumber
                && string.Equals(plan.FileType, fileType, StringComparison.OrdinalIgnoreCase))
            {
                indexes.Add(plan.Index + 1);
            }
        }

        return indexes;
    }

    private static async Task<(List<FileData> FileDataList, int VolumeCount)> GenerateVolumeFilesAsync(
        string productionPath,
        FileGenerationRequest request,
        IReadOnlyList<ProductionNativeFilePlan> plans,
        int precreatedVolumeCount,
        IFileMaterializer materializer,
        IHashComputer hashComputer,
        CancellationToken cancellationToken,
        ChaosEngine? emailChaosEngine = null,
        ChaosEngine? tiffChaosEngine = null)
    {
        var encoding = EncodingHelper.GetEncodingOrDefault(request.LoadFile.Encoding);
        var fileGenerators = FileGeneratorFactory.CreateMap(request);

#pragma warning disable S2245 // Pseudo-randomness is safe for mock metadata generation
        var random = request.Metadata.Seed.HasValue ? new Random(request.Metadata.Seed.Value) : new Random();
#pragma warning restore S2245

        var selected = request.Output.RecordIndexes is { Count: > 0 } indexes ? indexes.ToHashSet() : null;
        int maxDegreeOfParallelism = ResolveMaxDegreeOfParallelism(request, materializer, plans.Count);
        if (maxDegreeOfParallelism == 1)
        {
            return await GenerateVolumeFilesSequentialAsync(
                productionPath,
                request,
                plans,
                precreatedVolumeCount,
                encoding,
                fileGenerators,
                random,
                selected,
                materializer,
                hashComputer,
                cancellationToken,
                emailChaosEngine,
                tiffChaosEngine).ConfigureAwait(false);
        }

        return await GenerateVolumeFilesParallelAsync(
            productionPath,
            request,
            plans,
            precreatedVolumeCount,
            encoding,
            fileGenerators,
            random,
            selected,
            maxDegreeOfParallelism,
            materializer,
            hashComputer,
            cancellationToken,
            emailChaosEngine,
            tiffChaosEngine).ConfigureAwait(false);
    }

    private static int ResolveMaxDegreeOfParallelism(
        FileGenerationRequest request,
        IFileMaterializer materializer,
        int planCount)
    {
        if (!materializer.SupportsParallelWrites || planCount <= 1)
        {
            return 1;
        }

        int requested = request.Output.Concurrency;
        int target = requested <= 0 || requested == PerformanceConstants.DefaultConcurrency
            ? Environment.ProcessorCount
            : requested;
        return Math.Max(1, Math.Min(Environment.ProcessorCount, target));
    }

    private static async Task<(List<FileData> FileDataList, int VolumeCount)> GenerateVolumeFilesSequentialAsync(
        string productionPath,
        FileGenerationRequest request,
        IReadOnlyList<ProductionNativeFilePlan> plans,
        int precreatedVolumeCount,
        Encoding encoding,
        IReadOnlyDictionary<string, IFileGenerator> fileGenerators,
        Random random,
        HashSet<long>? selected,
        IFileMaterializer materializer,
        IHashComputer hashComputer,
        CancellationToken cancellationToken,
        ChaosEngine? emailChaosEngine,
        ChaosEngine? tiffChaosEngine)
    {
        var fileDataList = new List<FileData>(selected?.Count ?? plans.Count);
        var allocator = new VolumeAllocator(request.Production.VolumeSize);
        var createdNativeSubdirs = new HashSet<string>(StringComparer.Ordinal);
        int maxCreatedVolume = precreatedVolumeCount;

        for (int i = 0; i < plans.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var plan = plans[i];

            // Skipped records draw too: every record shares one sequence, so a sparse
            // --record-indexes replay must advance it exactly as the full run does.
            var (textParagraph, redactedTextParagraph) = DrawTextParagraphs(request, plan, random);

            if (selected is not null && !selected.Contains(plan.Index + 1))
            {
                bool materializeChildren = request.Metadata.WithFamilies
                    && string.Equals(plan.FileType, "eml", StringComparison.Ordinal);
                int childCount = materializeChildren && LoadFiles.FamilyPlan.HasAttachment(request, plan.Index + 1)
                    ? 1
                    : 0;
                allocator.AllocateFamily(childCount);
                continue;
            }

            var (fileData, newMaxCreatedVolume) = await GenerateDocumentFilesAsync(
                productionPath,
                request,
                plan,
                allocator,
                createdNativeSubdirs,
                maxCreatedVolume,
                fileGenerators,
                encoding,
                textParagraph,
                redactedTextParagraph,
                materializer,
                hashComputer,
                cancellationToken,
                emailChaosEngine,
                tiffChaosEngine).ConfigureAwait(false);
            maxCreatedVolume = newMaxCreatedVolume;

            materializer.AddFileData(fileData);
            fileDataList.Add(fileData);

            // Progress reporting
            if ((plan.Index + 1) % 1000 == 0 || plan.Index == request.Output.FileCount - 1)
            {
                Console.Write($"\r  Progress: {plan.Index + 1:N0} / {request.Output.FileCount:N0} documents");
            }
        }

        Console.WriteLine();
        return (fileDataList, Math.Max(precreatedVolumeCount, allocator.CurrentVolumeIndex));
    }

    private readonly record struct PreparedDocumentWork(
        int PlanIndex,
        int ResultSlot,
        ProductionNativeFilePlan Plan,
        string TextParagraph,
        string? RedactedTextParagraph,
        bool Selected,
        bool MaterializeChildren);

    private readonly record struct AllocatedDocumentWork(
        int ResultSlot,
        ProductionNativeFilePlan Plan,
        FileWorkItem WorkItem,
        GeneratedFileContent Generated,
        IReadOnlyList<(string filename, byte[] content)> Attachments,
        int[] ChildVolumeIndices,
        bool MaterializeChildren,
        string TextParagraph,
        string? RedactedTextParagraph);

    private static async Task<(List<FileData> FileDataList, int VolumeCount)> GenerateVolumeFilesParallelAsync(
        string productionPath,
        FileGenerationRequest request,
        IReadOnlyList<ProductionNativeFilePlan> plans,
        int precreatedVolumeCount,
        Encoding encoding,
        IReadOnlyDictionary<string, IFileGenerator> fileGenerators,
        Random random,
        HashSet<long>? selected,
        int maxDegreeOfParallelism,
        IFileMaterializer materializer,
        IHashComputer hashComputer,
        CancellationToken cancellationToken,
        ChaosEngine? emailChaosEngine,
        ChaosEngine? tiffChaosEngine)
    {
        // Phase 1 (sequential): draw all shared RNG text paragraphs in exact 0..plans.Count-1 order.
        var prepared = new PreparedDocumentWork[plans.Count];
        int selectedCount = 0;
        bool anyMaterializeChildren = false;

        for (int i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            var (textParagraph, redactedTextParagraph) = DrawTextParagraphs(request, plan, random);
            bool isSelected = selected is null || selected.Contains(plan.Index + 1);
            bool materializeChildren = request.Metadata.WithFamilies
                && string.Equals(plan.FileType, "eml", StringComparison.Ordinal);
            if (isSelected && materializeChildren)
            {
                anyMaterializeChildren = true;
            }

            prepared[i] = new PreparedDocumentWork(
                i,
                isSelected ? selectedCount++ : -1,
                plan,
                textParagraph,
                redactedTextParagraph,
                isSelected,
                materializeChildren);
        }

        var results = new FileData[selectedCount];
        var allocator = new VolumeAllocator(request.Production.VolumeSize);
        var createdNativeSubdirs = new HashSet<string>(StringComparer.Ordinal);
        int maxCreatedVolume = precreatedVolumeCount;
        int completedCount = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism,
            CancellationToken = cancellationToken,
        };

        if (!anyMaterializeChildren)
        {
            // No EML family attachments: volume allocation is 100% known up front.
            // Process volume-by-volume so future volume directories remain untouched until prior volumes complete.
            var volumeBuckets = new SortedDictionary<int, List<(PreparedDocumentWork Work, ProductionNativeFilePlan ResolvedPlan)>>();

            for (int i = 0; i < prepared.Length; i++)
            {
                var item = prepared[i];
                if (!item.Selected)
                {
                    int childCount = item.MaterializeChildren && LoadFiles.FamilyPlan.HasAttachment(request, item.Plan.Index + 1)
                        ? 1
                        : 0;
                    allocator.AllocateFamily(childCount);
                    continue;
                }

                var (parentVolumeIndex, _) = allocator.AllocateFamily(0);
                while (maxCreatedVolume < parentVolumeIndex)
                {
                    maxCreatedVolume++;
                    await CreateVolumeDirectoriesAsync(productionPath, request.Production.RedactedProduction, maxCreatedVolume, materializer, cancellationToken).ConfigureAwait(false);
                }

                var resolvedPlan = ResolvePlanVolume(request, item.Plan, parentVolumeIndex);
                if (request.Production.SourcePathMode == Config.SourcePathMode.PreserveSubdirs
                    && Path.GetDirectoryName(resolvedPlan.NativeRelPath) is { Length: > 0 } nativeParentDir
                    && createdNativeSubdirs.Add(nativeParentDir))
                {
                    await materializer.CreateDirectoryAsync(Path.Combine(productionPath, nativeParentDir), cancellationToken).ConfigureAwait(false);
                }

                if (!volumeBuckets.TryGetValue(parentVolumeIndex, out var bucket))
                {
                    bucket = new List<(PreparedDocumentWork, ProductionNativeFilePlan)>();
                    volumeBuckets[parentVolumeIndex] = bucket;
                }

                bucket.Add((item, resolvedPlan));
            }

            foreach (var bucket in volumeBuckets.Values)
            {
                await Parallel.ForEachAsync(bucket, parallelOptions, async (entry, ct) =>
                {
                    var (item, resolvedPlan) = entry;
                    var workItem = CreateWorkItem(request, resolvedPlan);
                    var generated = fileGenerators[resolvedPlan.FileType].Generate(workItem, request);
                    var cleanAttachments = generated.GetAttachments();
                    if (emailChaosEngine is not null)
                    {
                        generated = emailChaosEngine.ApplyEmailChaos(workItem, generated);
                    }

                    if (tiffChaosEngine is not null)
                    {
                        generated = tiffChaosEngine.ApplyTiffChaos(workItem, generated);
                    }

                    results[item.ResultSlot] = await WriteDocumentFilesAsync(
                        productionPath,
                        request,
                        resolvedPlan,
                        workItem,
                        generated,
                        cleanAttachments,
                        Array.Empty<int>(),
                        materializeChildren: false,
                        encoding,
                        item.TextParagraph,
                        item.RedactedTextParagraph,
                        materializer,
                        hashComputer,
                        ct).ConfigureAwait(false);

                    int done = Interlocked.Increment(ref completedCount);
                    if (done % 1000 == 0 || done == selectedCount)
                    {
                        Console.Write($"\r  Progress: {done:N0} / {request.Output.FileCount:N0} documents");
                    }
                }).ConfigureAwait(false);
            }
        }
        else
        {
            // EML families: batch parallel generation -> sequential volume allocation -> parallel disk writes.
            const int BatchSize = 512;
            var batchItems = new List<PreparedDocumentWork>(BatchSize);
            var batchAllocated = new List<AllocatedDocumentWork>(BatchSize);

            for (int batchStart = 0; batchStart < prepared.Length; batchStart += BatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int batchEnd = Math.Min(batchStart + BatchSize, prepared.Length);
                int batchLen = batchEnd - batchStart;
                var generatedBatch = new (FileWorkItem WorkItem, GeneratedFileContent Generated, IReadOnlyList<(string filename, byte[] content)> CleanAttachments)?[batchLen];

                batchItems.Clear();
                for (int i = batchStart; i < batchEnd; i++)
                {
                    if (prepared[i].Selected)
                    {
                        batchItems.Add(prepared[i]);
                    }
                }

                await Parallel.ForEachAsync(batchItems, parallelOptions, (item, _) =>
                {
                    var workItem = CreateWorkItem(request, item.Plan);
                    var generated = fileGenerators[item.Plan.FileType].Generate(workItem, request);
                    var cleanAttachments = generated.GetAttachments();
                    if (emailChaosEngine is not null)
                    {
                        generated = emailChaosEngine.ApplyEmailChaos(workItem, generated);
                    }

                    if (tiffChaosEngine is not null)
                    {
                        generated = tiffChaosEngine.ApplyTiffChaos(workItem, generated);
                    }

                    generatedBatch[item.PlanIndex - batchStart] = (workItem, generated, cleanAttachments);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);

                batchAllocated.Clear();
                for (int i = batchStart; i < batchEnd; i++)
                {
                    var item = prepared[i];
                    if (!item.Selected)
                    {
                        int childCount = item.MaterializeChildren && LoadFiles.FamilyPlan.HasAttachment(request, item.Plan.Index + 1)
                            ? 1
                            : 0;
                        allocator.AllocateFamily(childCount);
                        continue;
                    }

                    var (workItem, generated, cleanAttachments) = generatedBatch[i - batchStart]!.Value;
                    var (parentVolumeIndex, childVolumeIndices) = allocator.AllocateFamily(item.MaterializeChildren ? cleanAttachments.Count : 0);
                    int highestNeededVolume = childVolumeIndices.Length > 0 ? childVolumeIndices[^1] : parentVolumeIndex;
                    while (maxCreatedVolume < highestNeededVolume)
                    {
                        maxCreatedVolume++;
                        await CreateVolumeDirectoriesAsync(productionPath, request.Production.RedactedProduction, maxCreatedVolume, materializer, cancellationToken).ConfigureAwait(false);
                    }

                    var resolvedPlan = ResolvePlanVolume(request, item.Plan, parentVolumeIndex);
                    if (parentVolumeIndex != item.Plan.VolumeIndex)
                    {
                        workItem.FolderNumber = parentVolumeIndex;
                        workItem.FolderName = resolvedPlan.VolumeName;
                        workItem.FilePathInZip = resolvedPlan.NativeRelPath;
                    }

                    if (request.Production.SourcePathMode == Config.SourcePathMode.PreserveSubdirs
                        && Path.GetDirectoryName(resolvedPlan.NativeRelPath) is { Length: > 0 } nativeParentDir
                        && createdNativeSubdirs.Add(nativeParentDir))
                    {
                        await materializer.CreateDirectoryAsync(Path.Combine(productionPath, nativeParentDir), cancellationToken).ConfigureAwait(false);
                    }

                    batchAllocated.Add(new AllocatedDocumentWork(
                        item.ResultSlot,
                        resolvedPlan,
                        workItem,
                        generated,
                        cleanAttachments,
                        childVolumeIndices,
                        item.MaterializeChildren,
                        item.TextParagraph,
                        item.RedactedTextParagraph));
                }

                await Parallel.ForEachAsync(batchAllocated, parallelOptions, async (work, ct) =>
                {
                    results[work.ResultSlot] = await WriteDocumentFilesAsync(
                        productionPath,
                        request,
                        work.Plan,
                        work.WorkItem,
                        work.Generated,
                        work.Attachments,
                        work.ChildVolumeIndices,
                        work.MaterializeChildren,
                        encoding,
                        work.TextParagraph,
                        work.RedactedTextParagraph,
                        materializer,
                        hashComputer,
                        ct).ConfigureAwait(false);

                    int done = Interlocked.Increment(ref completedCount);
                    if (done % 1000 == 0 || done == selectedCount)
                    {
                        Console.Write($"\r  Progress: {done:N0} / {request.Output.FileCount:N0} documents");
                    }
                }).ConfigureAwait(false);
            }
        }

        var fileDataList = new List<FileData>(selectedCount);
        for (int i = 0; i < results.Length; i++)
        {
            var fileData = results[i];
            materializer.AddFileData(fileData);
            fileDataList.Add(fileData);
        }

        Console.WriteLine();
        return (fileDataList, Math.Max(precreatedVolumeCount, allocator.CurrentVolumeIndex));
    }

    private static FileWorkItem CreateWorkItem(FileGenerationRequest request, ProductionNativeFilePlan plan)
        => new()
        {
            Index = plan.Index + 1,
            FolderNumber = plan.VolumeIndex,
            FolderName = plan.VolumeName,
            FileName = Path.GetFileName(plan.NativeRelPath),
            FilePathInZip = plan.NativeRelPath,
            FileType = plan.FileType,
            BatesNumberOverride = plan.BatesNumber,
            SourceMetadata = request.SourceRecords?[(int)plan.Index].Metadata,
        };

    private static ProductionNativeFilePlan ResolvePlanVolume(
        FileGenerationRequest request,
        ProductionNativeFilePlan plan,
        int parentVolumeIndex)
    {
        if (parentVolumeIndex == plan.VolumeIndex)
        {
            return plan;
        }

        var newVolName = $"VOL{parentVolumeIndex:D3}";
        var sourceRecord = request.SourceRecords?[(int)plan.Index];
        bool isRedacted = request.Production.RedactedProduction;
        return new ProductionNativeFilePlan
        {
            Index = plan.Index,
            VolumeIndex = parentVolumeIndex,
            VolumeName = newVolName,
            BatesNumber = plan.BatesNumber,
            FileType = plan.FileType,
            NativeRelPath = ProductionSetPlanner.BuildNativeRelPath(request.Production.SourcePathMode, newVolName, plan.BatesNumber, plan.FileType, sourceRecord),
            TextRelPath = Path.Combine("TEXT", newVolName, $"{plan.BatesNumber}.txt"),
            ImageRelPath = Path.Combine("IMAGES", newVolName, $"{plan.BatesNumber}{ProductionSetPlanner.GetImageExtension(request, plan.FileType)}"),
            RedactedImageRelPath = isRedacted ? Path.Combine("REDACTED", "IMAGES", newVolName, $"{plan.BatesNumber}.tif") : null,
            RedactedTextRelPath = isRedacted ? Path.Combine("REDACTED", "TEXT", newVolName, $"{plan.BatesNumber}.txt") : null,
        };
    }

    private static async Task<FileData> WriteDocumentFilesAsync(
        string productionPath,
        FileGenerationRequest request,
        ProductionNativeFilePlan plan,
        FileWorkItem workItem,
        GeneratedFileContent generated,
        IReadOnlyList<(string filename, byte[] content)> attachments,
        int[] childVolumeIndices,
        bool materializeChildren,
        Encoding encoding,
        string textParagraph,
        string? redactedTextParagraph,
        IFileMaterializer materializer,
        IHashComputer hashComputer,
        CancellationToken cancellationToken)
    {
        var nativeContent = generated.Content;

        var attachmentMetadata = FileAttachmentMetadata.FromPayloads(attachments, request, workItem);
        if (materializeChildren && childVolumeIndices.Length == attachmentMetadata.Length)
        {
            for (int c = 0; c < attachmentMetadata.Length; c++)
            {
                attachmentMetadata[c] = attachmentMetadata[c] with { VolumeName = $"VOL{childVolumeIndices[c]:D3}" };
            }
        }

        bool realRedaction = request.Production.RealRedaction;
        bool omitUnredacted = realRedaction
            && string.Equals(request.Production.WithheldNativePolicy, "omit-native-path", StringComparison.OrdinalIgnoreCase);
        var leakKind = realRedaction && request.Production.PlantRedactionLeaks
            ? RealRedactionService.GetLeakKindForIndex(plan.Index, request.Output.FileCount)
            : RedactionLeakKind.None;
        string? realSecret = realRedaction
            ? RealRedactionService.BuildSecret(request.Metadata.Seed ?? 0, plan.BatesNumber)
            : null;

        if (!omitUnredacted)
        {
            await materializer.WriteBytesAsync(Path.Combine(productionPath, plan.NativeRelPath), nativeContent, cancellationToken).ConfigureAwait(false);
        }

        if (!omitUnredacted || leakKind == RedactionLeakKind.UnredactedTextLeft)
        {
            var textContent = leakKind == RedactionLeakKind.UnredactedTextLeft && realSecret is not null
                ? RealRedactionService.BuildUnredactedText(plan.BatesNumber, realSecret)
                : DocumentExtractedText(request, plan, generated, textParagraph);
            await materializer.WriteTextAsync(Path.Combine(productionPath, plan.TextRelPath), textContent, encoding, cancellationToken).ConfigureAwait(false);
        }

        // Write TIFF page images (placeholder stub or realistic page image)
        await WriteTiffImagesAsync(
            productionPath,
            plan.ImageRelPath,
            generated.PageCount,
            materializer,
            cancellationToken,
            request.Bates?.PageSuffix == true,
            plan.BatesNumber,
            request.Tiff,
            workItem.Index,
            request).ConfigureAwait(false);

        // Write redacted image/text files when redacted mode is on
        var (nativePathOverride, redactionReason) = await WriteRedactedDocumentFilesAsync(
            productionPath,
            request,
            plan,
            encoding,
            redactedTextParagraph,
            materializer,
            cancellationToken).ConfigureAwait(false);

        var (fileDataHash, fileDataHashes) = ComputeFileDataHashes(nativeContent, workItem, request, hashComputer);
        string? nativeSha256 = request.Production.EsiProtocolProfile?.FieldContract is not null
            ? Config.HashUtility.ComputeHashHex(nativeContent, Config.HashAlgorithm.SHA256)
            : null;

        var fileData = new FileData
        {
            WorkItem = workItem,
            DataLength = nativeContent.Length,
            Attachment = generated.Attachment.HasValue
                ? (generated.Attachment.Value.filename, Array.Empty<byte>())
                : null,
            AttachmentLength = generated.Attachment?.content.Length ?? 0,
            AttachmentMetadata = attachmentMetadata,
            PageCount = generated.PageCount,
            Email = generated.Email,
            Hash = fileDataHash,
            Hashes = fileDataHashes,
            NativeSha256 = nativeSha256,
            RedactedImageRelPath = plan.RedactedImageRelPath,
            RedactedTextRelPath = plan.RedactedTextRelPath,

            // Only source-driven runs (or real-redaction with omitted unredacted text) override
            // composer path derivation; legacy runs keep historical NATIVES-rooted derivation byte-for-byte.
            TextRelPath = omitUnredacted && plan.RedactedTextRelPath is not null
                ? plan.RedactedTextRelPath
                : (request.SourceRecords is not null ? plan.TextRelPath : null),
            ImageRelPath = request.SourceRecords is not null ? plan.ImageRelPath : null,
            NativePathOverride = nativePathOverride,
            RedactionReason = redactionReason,
        };

        if (materializeChildren)
        {
            for (int attachmentIndex = 0; attachmentIndex < attachments.Count; attachmentIndex++)
            {
                var childVolName = $"VOL{childVolumeIndices[attachmentIndex]:D3}";
                await WriteChildAttachmentFilesAsync(
                    productionPath,
                    request,
                    plan,
                    childVolName,
                    attachments[attachmentIndex],
                    attachmentIndex + 1,
                    encoding,
                    materializer,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return fileData;
    }

    /// <summary>
    /// Draws the Extracted Text paragraph and, for a redacted set with text output, the
    /// Redacted Text paragraph, in the order the full run draws them. Called for every
    /// planned record so a sparse --record-indexes replay advances the shared sequence
    /// exactly as the full run does.
    /// </summary>
    private static (string TextParagraph, string? RedactedTextParagraph) DrawTextParagraphs(
        FileGenerationRequest request,
        ProductionNativeFilePlan plan,
        Random random)
    {
        var textParagraph = LoremIpsum.GetParagraph(random);
        var redactedTextParagraph = plan.RedactedTextRelPath is not null && request.Output.WithText
            ? LoremIpsum.GetParagraph(random)
            : null;
        return (textParagraph, redactedTextParagraph);
    }

    private static async Task<(FileData FileData, int MaxCreatedVolume)> GenerateDocumentFilesAsync(
        string productionPath,
        FileGenerationRequest request,
        ProductionNativeFilePlan plan,
        VolumeAllocator allocator,
        HashSet<string> createdNativeSubdirs,
        int maxCreatedVolume,
        IReadOnlyDictionary<string, IFileGenerator> fileGenerators,
        Encoding encoding,
        string textParagraph,
        string? redactedTextParagraph,
        IFileMaterializer materializer,
        IHashComputer hashComputer,
        CancellationToken cancellationToken,
        ChaosEngine? emailChaosEngine = null,
        ChaosEngine? tiffChaosEngine = null)
    {
        var workItem = CreateWorkItem(request, plan);
        var generated = fileGenerators[plan.FileType].Generate(workItem, request);
        var cleanAttachments = generated.GetAttachments();
        bool materializeChildren = request.Metadata.WithFamilies && string.Equals(plan.FileType, "eml", StringComparison.Ordinal);
        var (parentVolumeIndex, childVolumeIndices) = allocator.AllocateFamily(materializeChildren ? cleanAttachments.Count : 0);
        if (emailChaosEngine is not null)
        {
            generated = emailChaosEngine.ApplyEmailChaos(workItem, generated);
        }

        if (tiffChaosEngine is not null)
        {
            generated = tiffChaosEngine.ApplyTiffChaos(workItem, generated);
        }

        int highestNeededVolume = childVolumeIndices.Length > 0 ? childVolumeIndices[^1] : parentVolumeIndex;
        while (maxCreatedVolume < highestNeededVolume)
        {
            maxCreatedVolume++;
            await CreateVolumeDirectoriesAsync(productionPath, request.Production.RedactedProduction, maxCreatedVolume, materializer, cancellationToken).ConfigureAwait(false);
        }

        if (parentVolumeIndex != plan.VolumeIndex)
        {
            plan = ResolvePlanVolume(request, plan, parentVolumeIndex);
            workItem.FolderNumber = parentVolumeIndex;
            workItem.FolderName = plan.VolumeName;
            workItem.FilePathInZip = plan.NativeRelPath;
        }

        if (request.Production.SourcePathMode == Config.SourcePathMode.PreserveSubdirs
            && Path.GetDirectoryName(plan.NativeRelPath) is { Length: > 0 } nativeParentDir
            && createdNativeSubdirs.Add(nativeParentDir))
        {
            await materializer.CreateDirectoryAsync(Path.Combine(productionPath, nativeParentDir), cancellationToken).ConfigureAwait(false);
        }

        var fileData = await WriteDocumentFilesAsync(
            productionPath,
            request,
            plan,
            workItem,
            generated,
            cleanAttachments,
            childVolumeIndices,
            materializeChildren,
            encoding,
            textParagraph,
            redactedTextParagraph,
            materializer,
            hashComputer,
            cancellationToken).ConfigureAwait(false);

        return (fileData, maxCreatedVolume);
    }

    private static string DocumentExtractedText(
        FileGenerationRequest request,
        ProductionNativeFilePlan plan,
        GeneratedFileContent generated,
        string textParagraph)
    {
        if (!request.Metadata.RoundTripIdentity)
        {
            return $"Extracted text for document {plan.BatesNumber}. {textParagraph}";
        }

        var body = !string.IsNullOrEmpty(generated.ExtractedText)
            ? generated.ExtractedText
            : $"Extracted text for document {plan.BatesNumber}. {textParagraph}";
        return RoundTripIdentity.StampExtractedText(body, RoundTripIdentity.ForText(request, plan.Index + 1));
    }

    private static string? PageIdentityPayload(FileGenerationRequest request, long recordNumber, int page)
        => request.Metadata.RoundTripIdentity
            ? RoundTripIdentity.ForPage(request, recordNumber, page)
            : null;

    private static async Task WriteTiffImagesAsync(
        string productionPath,
        string imageRelPath,
        int pageCount,
        IFileMaterializer materializer,
        CancellationToken cancellationToken,
        bool pageSuffix,
        string? batesNumber,
        Config.TiffConfig? tiffConfig,
        long recordNumber,
        FileGenerationRequest request)
    {
        // Page suffix mode names one-page documents' images with _001 too, matching their OPT page key (REQ-239).
        if (pageCount > 1 || pageSuffix)
        {
            var imageExt = Path.GetExtension(imageRelPath) ?? string.Empty;
            var imagePathWithoutExt = imageRelPath[..^imageExt.Length];

            for (int pageIdx = 1; pageIdx <= pageCount; pageIdx++)
            {
                var pageImageRelPath = $"{imagePathWithoutExt}_{pageIdx:D3}{imageExt}";
                var pageBates = batesNumber is not null ? BatesSequence.FormatPageBates(batesNumber, pageIdx) : null;
                byte[] content = TiffMultiPageGenerator.GeneratePage(
                    pageBates,
                    pageIdx,
                    pageCount,
                    tiffConfig,
                    PageIdentityPayload(request, recordNumber, pageIdx));
                await materializer.WriteBytesAsync(Path.Combine(productionPath, pageImageRelPath), content, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (imageRelPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            await materializer.WriteBytesAsync(Path.Combine(productionPath, imageRelPath), MinimalJpegBytes, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            byte[] content = TiffMultiPageGenerator.GeneratePage(
                batesNumber,
                1,
                1,
                tiffConfig,
                PageIdentityPayload(request, recordNumber, 1));
            await materializer.WriteBytesAsync(Path.Combine(productionPath, imageRelPath), content, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Minimal valid 1x1 baseline JPEG (SOI..EOI) emitted for SEC 2026 color page images.
    /// </summary>
    private static readonly byte[] MinimalJpegBytes =
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x48,
        0x00, 0x48, 0x00, 0x00, 0xFF, 0xDB, 0x00, 0x43, 0x00, 0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08,
        0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14, 0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12,
        0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A, 0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20,
        0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C, 0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27,
        0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01,
        0x00, 0x01, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xC4, 0x00, 0x14, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x09, 0xFF, 0xC4, 0x00, 0x14,
        0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0xD2, 0xCF, 0x20, 0xFF,
        0xD9,
    ];

    private static async Task<(string? NativePathOverride, string? RedactionReason)> WriteRedactedDocumentFilesAsync(
        string productionPath,
        FileGenerationRequest request,
        ProductionNativeFilePlan plan,
        Encoding encoding,
        string? redactedTextParagraph,
        IFileMaterializer materializer,
        CancellationToken cancellationToken)
    {
        if (!request.Production.RedactedProduction)
        {
            return (null, null);
        }

        var redactionReason = RedactionReasons[plan.Index % RedactionReasons.Length];
        bool realRedaction = request.Production.RealRedaction;
        var leakKind = realRedaction && request.Production.PlantRedactionLeaks
            ? RealRedactionService.GetLeakKindForIndex(plan.Index, request.Output.FileCount)
            : RedactionLeakKind.None;
        string? realSecret = realRedaction
            ? RealRedactionService.BuildSecret(request.Metadata.Seed ?? 0, plan.BatesNumber)
            : null;

        if (plan.RedactedImageRelPath is not null)
        {
            byte[] content = TiffMultiPageGenerator.GeneratePage(plan.BatesNumber, 1, 1, request.Tiff);
            await materializer.WriteBytesAsync(Path.Combine(productionPath, plan.RedactedImageRelPath), content, cancellationToken).ConfigureAwait(false);

            if (leakKind == RedactionLeakKind.TextUnderBoxPdf && realSecret is not null)
            {
                string leakPdfRelPath = Path.ChangeExtension(plan.RedactedImageRelPath, ".pdf");
                byte[] pdfBytes = RealRedactionService.BuildTextUnderBoxPdf(plan.BatesNumber, realSecret);
                await materializer.WriteBytesAsync(Path.Combine(productionPath, leakPdfRelPath), pdfBytes, cancellationToken).ConfigureAwait(false);
            }
        }

        if (plan.RedactedTextRelPath is not null && (realRedaction || redactedTextParagraph is not null))
        {
            var redactedText = realRedaction && realSecret is not null
                ? RealRedactionService.RedactText(RealRedactionService.BuildUnredactedText(plan.BatesNumber, realSecret), realSecret)
                : $"Redacted text for document {plan.BatesNumber}. {redactedTextParagraph}";
            await materializer.WriteTextAsync(Path.Combine(productionPath, plan.RedactedTextRelPath), redactedText, encoding, cancellationToken).ConfigureAwait(false);
        }

        if (leakKind == RedactionLeakKind.MetadataLeak && realSecret is not null)
        {
            redactionReason = $"{redactionReason} [{realSecret}]";
        }

        // Apply withheld native policy
        var nativePathOverride = request.Production.WithheldNativePolicy switch
        {
            "omit-native-path" => string.Empty,
            "replace-with-placeholder" => $"PLACEHOLDER/{plan.VolumeName}/{plan.BatesNumber}.{plan.FileType}",
            _ => null,
        };

        return (nativePathOverride, redactionReason);
    }

    private static (string Hash, IReadOnlyDictionary<Config.HashAlgorithm, string>? Hashes) ComputeFileDataHashes(
        byte[] nativeContent,
        FileWorkItem workItem,
        FileGenerationRequest request,
        IHashComputer hashComputer)
    {
        var hashConfig = request.Hash;
        if (!hashConfig.IsEnabled)
        {
            return (string.Empty, null);
        }

        var hashes = hashComputer.ComputeHashes(nativeContent, hashConfig, workItem, request);
        if (hashes is null)
        {
            return (string.Empty, null);
        }

        var fileDataHash = hashes.TryGetValue(Config.HashAlgorithm.MD5, out var md5) ? md5 : string.Empty;
        return (fileDataHash, hashes);
    }

    private static async Task WriteChildAttachmentFilesAsync(
        string productionPath,
        FileGenerationRequest request,
        ProductionNativeFilePlan plan,
        string childVolumeName,
        (string filename, byte[] content) attach,
        int attachmentNumber,
        Encoding encoding,
        IFileMaterializer materializer,
        CancellationToken cancellationToken)
    {
        var childBates = LoadFiles.FamilyPlan.GetChildId(plan.BatesNumber, attachmentNumber);
        var childExt = Path.GetExtension(attach.filename) ?? string.Empty;

        var childNativeRelPath = Path.Combine("NATIVES", childVolumeName, $"{childBates}{childExt}");
        var childTextRelPath = Path.Combine("TEXT", childVolumeName, $"{childBates}.txt");
        var childImageExt = ProductionSetPlanner.GetImageExtension(request, childExt);
        var childImageRelPath = Path.Combine("IMAGES", childVolumeName, $"{childBates}{childImageExt}");

        await materializer.WriteChildAttachmentAsync(Path.Combine(productionPath, childNativeRelPath), attach, cancellationToken).ConfigureAwait(false);

        var childTextContent = $"Extracted text for attachment {childBates}.";
        await materializer.WriteTextAsync(Path.Combine(productionPath, childTextRelPath), childTextContent, encoding, cancellationToken).ConfigureAwait(false);

        byte[] childImageContent = childImageExt.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            ? MinimalJpegBytes
            : TiffMultiPageGenerator.GeneratePage(
                childBates,
                1,
                1,
                request.Tiff,
                PageIdentityPayload(request, plan.Index + 1, page: 1 + attachmentNumber));
        await materializer.WriteBytesAsync(Path.Combine(productionPath, childImageRelPath), childImageContent, cancellationToken).ConfigureAwait(false);

        // Write redacted child files when redacted mode is on
        if (request.Production.RedactedProduction)
        {
            var childRedactedImageRelPath = Path.Combine("REDACTED", "IMAGES", childVolumeName, $"{childBates}.tif");
            byte[] childRedactedContent = TiffMultiPageGenerator.GeneratePage(childBates, 1, 1, request.Tiff);
            await materializer.WriteBytesAsync(Path.Combine(productionPath, childRedactedImageRelPath), childRedactedContent, cancellationToken).ConfigureAwait(false);

            if (request.Output.WithText)
            {
                var childRedactedTextRelPath = Path.Combine("REDACTED", "TEXT", childVolumeName, $"{childBates}.txt");
                var childRedactedText = $"Redacted text for attachment {childBates}.";
                await materializer.WriteTextAsync(Path.Combine(productionPath, childRedactedTextRelPath), childRedactedText, encoding, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<(string DatPath, string OptPath)> EmitLoadFilesAsync(
        string dataDir,
        FileGenerationRequest request,
        IReadOnlyList<FileData> fileDataList,
        IFileMaterializer materializer,
        CancellationToken cancellationToken,
        IReadOnlyList<ChaosAnomaly>? nativeAnomalies = null)
    {
        var datPath = Path.Combine(dataDir, "loadfile.dat");
        var optPath = Path.Combine(dataDir, "loadfile.opt");

        if (ChaosScenarios.IsCrossFormatChaos(request.Chaos.ChaosMode, request.Chaos.ChaosScenario))
        {
            await LoadFiles.LoadFileOrchestrator.EmitCrossFormatAsync(
                request, request, fileDataList, LoadFiles.WriterMode.ProductionSet,
                datPath, optPath, Path.Combine(dataDir, "loadfile_properties.json"), optPath + "_properties.json",
                materializer.OpenWriteStream, cancellationToken).ConfigureAwait(false);

            return (datPath, optPath);
        }

        await LoadFiles.LoadFileOrchestrator.EmitAllAsync(
            request,
            fileDataList,
            new List<LoadFileFormat> { LoadFileFormat.Dat, LoadFileFormat.Opt },
            LoadFiles.WriterMode.ProductionSet,
            (format, writer) =>
            {
                var loadTarget = Path.Combine(dataDir, "loadfile" + writer.FileExtension);
                var auditTarget = format == LoadFileFormat.Dat
                    ? Path.Combine(dataDir, "loadfile_properties.json")
                    : loadTarget + "_properties.json";
                return (loadTarget, auditTarget);
            },
            target => materializer.OpenWriteStream(target),
            cancellationToken,
            anomalies: nativeAnomalies).ConfigureAwait(false);

        return (datPath, optPath);
    }

    private static async Task<string> WriteManifestAsync(
        string productionPath,
        FileGenerationRequest request,
        IReadOnlyList<ProductionNativeFilePlan> plans,
        int volumeCount,
        TimeSpan generationTime,
        IReadOnlyList<FileData> fileDataList,
        Validation.SupplementalValidationReport? supplementalReport,
        string productionName,
        int rollingIndex,
        IFileMaterializer materializer)
    {
        var batesStart = plans[0].BatesNumber;
        var batesEnd = plans[^1].BatesNumber;
        var batesConfig = request.Bates;
        string prefix = batesConfig?.Prefixes is not null && batesConfig.Prefixes.Count > rollingIndex
            ? batesConfig.Prefixes[rollingIndex]
            : batesConfig?.Prefix ?? string.Empty;

        return await ProductionManifestWriter.WriteAsync(
            productionPath,
            request,
            batesStart,
            batesEnd,
            volumeCount,
            generationTime,
            fileDataList,
            request.Production.PriorManifests,
            supplementalReport,
            productionId: productionName,
            rollingSequenceNumber: rollingIndex + 1,
            batesRangeMode: request.Production.RollingBatesMode.ToString().ToLowerInvariant(),
            batesPrefix: prefix,
            materializer: materializer).ConfigureAwait(false);
    }

    private static async Task ValidateProductionSetAsync(
        string productionPath,
        FileGenerationRequest request,
        IReadOnlyList<FileData> fileDataList,
        IFileMaterializer materializer,
        CancellationToken cancellationToken)
    {
        // shortcut: sparse --record-indexes inventories fail full-set validators; bisect probes need a successful generate.
        if (!materializer.ShouldValidate || request.Output.RecordIndexes is { Count: > 0 })
        {
            return;
        }

        var reportPath = Path.Combine(productionPath, "_validation_report.json");
        var context = new Validation.ValidationContext
        {
            ProductionSetPath = productionPath,
            LoadFiles = new Dictionary<string, string>
            {
                ["dat"] = Path.Combine(productionPath, "DATA", "loadfile.dat"),
                ["opt"] = Path.Combine(productionPath, "DATA", "loadfile.opt"),
            },
            Request = request,
            ProductionEvidence = fileDataList,
            // Cross-format chaos deliberately breaks DAT↔OPT structure, so its report
            // findings are expected; Native File chaos keeps the structural contract.
            IsChaosMode = ChaosScenarios.IsCrossFormatChaos(request.Chaos.ChaosMode, request.Chaos.ChaosScenario),
            ValidateChaosExpectations = request.Chaos.ChaosMode,
        };
        try
        {
            Validation.ValidationOrchestrator.RunAfterGeneration(context);
        }
        catch (InvalidOperationException exception)
        {
            if (context.ProductionSetReport is { } failedReport)
            {
                if (failedReport.Status != "failed")
                {
                    failedReport.Status = "failed";
                    failedReport.ErrorCount++;
                    failedReport.Findings.Add(Validation.ValidationReportFinding.Error(
                        "PostGeneration", productionPath, exception.Message));
                }
                var failedJson = System.Text.Json.JsonSerializer.Serialize(failedReport, ValidationReportSerializerOptions);
                try
                {
                    await materializer.WriteTextAsync(reportPath, failedJson, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception writeException) when (writeException is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    throw new Validation.ValidationFailedException("Production Set validation failed; could not save the failed Validation Report.", writeException);
                }
            }
            // Keep failed Production Sets for inspection, matching structural validation failures.
            throw new Validation.ValidationFailedException("Production Set validation failed. See '_validation_report.json' for details.", exception);
        }

        var reportJson = System.Text.Json.JsonSerializer.Serialize(context.ProductionSetReport, ValidationReportSerializerOptions);
        await materializer.WriteTextAsync(reportPath, reportJson, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> CreateZipArchiveAsync(
        string productionPath,
        string productionName,
        FileGenerationRequest request,
        IFileMaterializer materializer,
        List<string> createdZips,
        CancellationToken cancellationToken)
    {
        if (!request.Production.ProductionZip)
        {
            return null;
        }

        var zipPath = Path.Combine(request.Output.OutputPath, $"{productionName}.zip");
        if (await materializer.FileExistsAsync(zipPath, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Production zip already exists: '{zipPath}'");
        }

        Console.Write("  Creating ZIP archive...");
        await materializer.CreateZipAsync(productionPath, zipPath, request.Output.CompressionMethod, cancellationToken).ConfigureAwait(false);
        createdZips.Add(zipPath);
        Console.WriteLine(" done.");
        return zipPath;
    }
}
