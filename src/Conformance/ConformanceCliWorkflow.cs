using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Zipper.Conformance;

internal static class ConformanceCliWorkflow
{
    private const string CaseKey = "smoke-text";
    private static readonly Dictionary<string, string[]> Suites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["smoke"] = [CaseKey],
        ["containers"] = RecursiveContainerConformanceSuite.Keys,
        ["rsmf"] = RsmfConformanceSuite.Keys,
        ["cloud"] = CloudAttachmentConformanceSuite.Keys,
        ["genai"] = GenAiConformanceSuite.Keys,
        ["metamorphic"] = ["metamorphic-bom", "metamorphic-eol", "metamorphic-compression", "metamorphic-format", "metamorphic-volumes", "metamorphic-source-paths"],
        ["paradox"] = ["paradox-timestamp-triad", "paradox-dst-excel-1900", "paradox-opt-ansi-lossy", "paradox-unicode-bidi"],
    };

    internal static int Run(string[] args)
    {
        try
        {
            var options = Parse(args);
            if (!options.TryGetValue("--conformance-suite", out var suite) || !Suites.TryGetValue(suite, out var members))
                throw new ArgumentException("Expected a Conformance Suite: smoke, metamorphic, paradox, containers, rsmf, cloud or genai.");
            var keys = options.TryGetValue("--conformance-cases", out var cases) ? cases.Split(',', StringSplitOptions.TrimEntries) : members;
            if (keys.Except(members, StringComparer.Ordinal).Any() || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
                throw new ArgumentException("Expected distinct Case Keys belonging to the selected Conformance Suite.");
            int seed = 42;
            if (options.TryGetValue("--seed", out var raw) && !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
                throw new ArgumentException("Expected an integer for --seed.");
            var destination = PathValidator.ResolveSecurePath(options.GetValueOrDefault("--output-path"), Directory.GetCurrentDirectory());
            if (destination is null || destination.Exists || File.Exists(destination.FullName))
                throw new ArgumentException("Expected a new directory under the working directory for --output-path.");
            Publish(destination, seed, keys);
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            var flag = args[i].ToLowerInvariant();
            if (flag is not ("--conformance-suite" or "--conformance-cases" or "--seed" or "--output-path")
                || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(flag, args[i + 1]))
                throw new ArgumentException("Conformance Suites accept only --conformance-suite, --conformance-cases, --seed and --output-path, each once with a value.");
        }
        return options;
    }

    private static void PublishCase(DirectoryInfo staging, int seed, string key)
    {
        var smoke = key == CaseKey;
        object expected = true;
        var files = key switch
        {
            CaseKey => new Dictionary<string, byte[]> { ["sample.txt"] = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Conformance smoke seed: {seed}\n")) },
            _ when key.StartsWith("metamorphic-", StringComparison.Ordinal) => MetamorphicCases.Build(key, seed),
            _ when key.StartsWith("containers-", StringComparison.Ordinal) => RecursiveContainerConformanceSuite.Build(key, seed, out expected),
            _ when key.StartsWith("rsmf-", StringComparison.Ordinal) => RsmfConformanceSuite.Build(key, seed, out expected),
            _ when key.StartsWith("cloud-", StringComparison.Ordinal) => CloudAttachmentConformanceSuite.Build(key, seed, out expected),
            _ when key.StartsWith("genai-", StringComparison.Ordinal) => GenAiConformanceSuite.Build(key, seed, out expected),
            _ => ParadoxCases.Build(key, seed),
        };
        var artifacts = files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => new
        {
            path = f.Key,
            type = Path.GetExtension(f.Key) == ".txt" ? "text" : Path.GetExtension(f.Key)[1..],
            sha256 = Convert.ToHexStringLower(SHA256.HashData(f.Value)),
            sizeBytes = f.Value.Length,
        }).ToArray();
        var manifestDigest = Digest(string.Concat(artifacts.Select(a => string.Create(CultureInfo.InvariantCulture, $"{a.path}\t{a.type}\t{a.sizeBytes}\t{a.sha256}\n"))));
        var fixtureId = "cfc-" + Digest(string.Create(CultureInfo.InvariantCulture, $"{key}\n1\n1\n{seed}\n{manifestDigest}\n"));
        var claimId = smoke ? "smoke-size" : key;
        var json = JsonSerializer.Serialize(new
        {
            fixtureId,
            caseKey = key,
            caseRevision = 1,
            expectationRevision = 1,
            seed,
            artifacts,
            claims = new[] { new { id = claimId, category = smoke ? "sizeBytes" : key.Split('-')[0], subject = smoke ? "sample.txt" : key, expected = smoke ? files["sample.txt"].Length : expected, disposition = "checked" } },
            expectations = new[] { claimId },
            budgets = new { maxFiles = smoke ? 1 : 32, maxBytes = smoke ? 128 : 1048576 },
        });
        var directory = staging.CreateSubdirectory(fixtureId);
        foreach (var (relative, bytes) in files)
        {
            var path = Path.Combine(directory.FullName, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
        File.WriteAllText(Path.Combine(staging.FullName, fixtureId + ".json"), json + "\n");
    }

    private static void Publish(DirectoryInfo destination, int seed, string[] keys)
    {
        var parent = destination.Parent!;
        parent.Create();
        var staging = parent.CreateSubdirectory($"cfc-staging-{Guid.NewGuid():N}");
        try
        {
            foreach (var key in keys.Order(StringComparer.Ordinal))
                PublishCase(staging, seed, key);
            Directory.Move(staging.FullName, destination.FullName);
        }
        finally
        {
            if (Directory.Exists(staging.FullName))
                staging.Delete(recursive: true);
        }
    }

    private static string Digest(string descriptor) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(descriptor)));
}
