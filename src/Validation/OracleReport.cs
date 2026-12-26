using System.Text.Json.Serialization;

namespace Zipper.Validation;

/// <summary>
/// Unified, schema-versioned pass/fail verification report shared across standalone
/// oracle workflows without merging their pipelines (ADR-0008–ADR-0010).
/// </summary>
internal sealed class OracleReport
{
    public int SchemaVersion { get; init; } = 1;

    public string Workflow { get; init; } = string.Empty;

    public string Status { get; set; } = "passed";

    public string? Subject { get; init; }

    public OracleCounts Counts { get; init; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, double>? Metrics { get; init; }

    public List<OracleFinding> Findings { get; } = [];

    internal void Add(string code, string severity, string? record, string? path, string detail)
    {
        this.Findings.Add(new OracleFinding
        {
            Code = code,
            Severity = severity,
            Record = record,
            Path = path,
            Detail = detail,
        });

        if (string.Equals(severity, "error", StringComparison.OrdinalIgnoreCase))
        {
            this.Counts.Failed++;
        }
        else if (string.Equals(severity, "unverified", StringComparison.OrdinalIgnoreCase))
        {
            this.Counts.Unverified++;
        }
        else
        {
            this.Counts.Info++;
        }
    }

    internal OracleReport FinalizeStatus()
    {
        this.Status = this.Counts.Failed > 0
            ? "failed"
            : this.Counts.Unverified > 0
                ? "unverified"
                : "passed";
        return this;
    }

    internal static OracleReport FromProductionAudit(ProductionSetValidationReport source, string subject)
    {
        ArgumentNullException.ThrowIfNull(source);

        var report = new OracleReport
        {
            Workflow = "audit-production",
            Subject = subject,
            Metrics = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["errorCount"] = source.ErrorCount,
                ["warningCount"] = source.WarningCount,
                ["checkCount"] = source.Checks.Count,
            },
        };

        foreach (var finding in source.Findings)
        {
            report.Add(finding.Code, finding.Severity, record: null, finding.ReferencedPath ?? finding.Path, finding.Message);
        }

        if (source.ErrorCount == 0)
        {
            report.Counts.Passed = source.Checks.Values.Count(v => string.Equals(v, "checked", StringComparison.OrdinalIgnoreCase));
        }

        report.Status = string.Equals(source.Status, "passed", StringComparison.OrdinalIgnoreCase)
            ? "passed"
            : "failed";
        return report;
    }

    internal static OracleReport FromCheckExport(CheckExportReport source, string subject)
    {
        ArgumentNullException.ThrowIfNull(source);

        var report = new OracleReport
        {
            Workflow = "check-export",
            Subject = subject,
            Counts = new OracleCounts
            {
                Passed = source.Counts.Passed,
                Failed = source.Counts.Failed,
                Unverified = source.Counts.Unverified,
                Info = source.Counts.Info,
            },
            Metrics = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["datRows"] = source.Checked.DatRows,
                ["natives"] = source.Checked.Natives,
                ["textFiles"] = source.Checked.TextFiles,
                ["pageImages"] = source.Checked.PageImages,
            },
        };

        foreach (var finding in source.Findings)
        {
            report.Findings.Add(new OracleFinding
            {
                Code = finding.Class,
                Severity = finding.Severity,
                Record = finding.Record,
                Path = finding.Path,
                Detail = finding.Detail,
            });
        }

        report.Status = source.Status;
        return report;
    }
}

internal sealed class OracleCounts
{
    public int Passed { get; set; }

    public int Failed { get; set; }

    public int Unverified { get; set; }

    public int Info { get; set; }
}

internal sealed class OracleFinding
{
    public string Code { get; init; } = string.Empty;

    public string Severity { get; init; } = string.Empty;

    public string? Record { get; init; }

    public string? Path { get; init; }

    public string Detail { get; init; } = string.Empty;
}
