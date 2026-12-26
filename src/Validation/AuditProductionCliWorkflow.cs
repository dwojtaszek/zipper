using System.Text.Json;
using Zipper.Protocols;

namespace Zipper.Validation;

/// <summary>
/// Pre-dispatch CLI short-circuit for standalone external Production Set auditing (--audit-production).
/// </summary>
internal static class AuditProductionCliWorkflow
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions OracleJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    internal static int Run(string[] args)
    {
        string? directory = null;
        string? protocolId = null;
        string? protocolFile = null;
        string? oracleReportPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            if (string.Equals(flag, "--audit-production", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                directory = args[++i];
            }
            else if (string.Equals(flag, "--esi-protocol", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                protocolId = args[++i];
            }
            else if (string.Equals(flag, "--esi-protocol-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                protocolFile = args[++i];
            }
            else if (string.Equals(flag, "--oracle-report", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                oracleReportPath = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Error: --audit-production accepts only --audit-production <dir>, --esi-protocol <id>, --esi-protocol-file <path>, and --oracle-report <path>. Unexpected: '{flag}'.");
                return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(directory))
        {
            Console.Error.WriteLine("Error: --audit-production requires a directory path.");
            return 1;
        }

        if (!EsiProtocolProfile.TryResolve(protocolId, protocolFile, out var profile, out var error))
        {
            Console.Error.WriteLine($"Error: {error}");
            return 1;
        }

        var report = EsiProtocolValidator.AuditDirectory(directory, profile);
        Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
        if (!string.IsNullOrWhiteSpace(oracleReportPath))
        {
            var oracle = OracleReport.FromProductionAudit(report, directory);
            File.WriteAllText(oracleReportPath, JsonSerializer.Serialize(oracle, OracleJsonOptions));
        }
        return report.ErrorCount == 0 ? 0 : 1;
    }
}
