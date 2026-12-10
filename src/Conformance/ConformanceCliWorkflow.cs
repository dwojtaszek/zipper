using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Zipper.Conformance;

internal static class ConformanceCliWorkflow
{
    private const string CaseKey = "smoke-text";

    internal static int Run(string[] args)
    {
        try
        {
            var options = Parse(args);
            if (!options.TryGetValue("--conformance-suite", out var suite) || !suite.Equals("smoke", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Expected --conformance-suite smoke.");
            if (options.TryGetValue("--conformance-cases", out var cases) && cases.Trim() != CaseKey)
                throw new ArgumentException($"The smoke suite contains one Case Key: {CaseKey}.");
            int seed = 42;
            if (options.TryGetValue("--seed", out var raw) && !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
                throw new ArgumentException("Expected an integer for --seed.");
            var destination = PathValidator.ResolveSecurePath(options.GetValueOrDefault("--output-path"), Directory.GetCurrentDirectory());
            if (destination is null || destination.Exists || File.Exists(destination.FullName))
                throw new ArgumentException("Expected a new directory under the working directory for --output-path.");
            Publish(destination, seed);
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

    private static void Publish(DirectoryInfo destination, int seed)
    {
        const string name = "sample.txt";
        const string claimId = "smoke-size";
        var payload = Encoding.UTF8.GetBytes(FormattableString.Invariant($"Conformance smoke seed: {seed}\n"));
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        var manifestDigest = Digest(FormattableString.Invariant($"{name}\ttext\t{payload.Length}\t{sha256}\n"));
        var fixtureId = "cfc-" + Digest(FormattableString.Invariant($"{CaseKey}\n1\n1\n{seed}\n{manifestDigest}\n"));
        var json = JsonSerializer.Serialize(new
        {
            fixtureId,
            caseKey = CaseKey,
            caseRevision = 1,
            expectationRevision = 1,
            seed,
            artifacts = new[] { new { path = name, type = "text", sha256, sizeBytes = payload.Length } },
            claims = new[] { new { id = claimId, category = "sizeBytes", subject = name, expected = payload.Length, disposition = "checked" } },
            expectations = new[] { claimId },
            budgets = new { maxFiles = 1, maxBytes = 128 },
        });
        var parent = destination.Parent!;
        parent.Create();
        var staging = parent.CreateSubdirectory($"cfc-staging-{Guid.NewGuid():N}");
        try
        {
            var directory = staging.CreateSubdirectory(fixtureId);
            File.WriteAllBytes(Path.Combine(directory.FullName, name), payload);
            File.WriteAllText(Path.Combine(staging.FullName, fixtureId + ".json"), json + "\n");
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
