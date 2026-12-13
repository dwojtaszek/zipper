using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Zipper.Tests;

/// <summary>
/// Enforces that subprocess invocations redirecting stdout or stderr drain every
/// redirected stream before calling <c>WaitForExit</c>/<c>WaitForExitAsync</c>,
/// preventing OS pipe-buffer deadlocks (such as 7-Zip timing out on verbose output).
/// </summary>
public sealed class SubprocessSafetyTests
{
    [Fact]
    public void SourceFiles_RedirectedSubprocessStreams_MustBeDrainedBeforeWaitForExit()
    {
        var repoRoot = RepoRootFinder.Find();
        var srcDir = Path.Combine(repoRoot, "src");
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            if (relativePath.Contains("/obj/", StringComparison.Ordinal)
                || relativePath.Contains("/bin/", StringComparison.Ordinal)
                || string.Equals(relativePath, "src/Zipper.Tests/SubprocessSafetyTests.cs", StringComparison.Ordinal))
            {
                continue;
            }

            var source = File.ReadAllText(file);
            if (!source.Contains("RedirectStandard", StringComparison.Ordinal))
            {
                continue;
            }

            violations.AddRange(FindPipeDeadlockViolations(source, relativePath));
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FindPipeDeadlockViolations_ShouldCatchUndrainedAndSynchronousDualStreamWaits()
    {
        const string undrainedBoth = """
            class Bad
            {
                void Run()
                {
                    var psi = new ProcessStartInfo
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using var proc = Process.Start(psi)!;
                    proc.WaitForExit(15_000);
                }
            }
            """;

        const string undrainedStderr = """
            class BadStderr
            {
                void Run()
                {
                    var psi = new ProcessStartInfo
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using var proc = Process.Start(psi)!;
                    proc.BeginOutputReadLine();
                    proc.WaitForExit(15_000);
                }
            }
            """;

        const string drainedAfterWait = """
            class BadOrder
            {
                void Run()
                {
                    var psi = new ProcessStartInfo
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using var proc = Process.Start(psi)!;
                    proc.WaitForExit(15_000);
                    _ = proc.StandardOutput.ReadToEnd();
                    _ = proc.StandardError.ReadToEnd();
                }
            }
            """;

        const string goodBeginReadLine = """
            class GoodAsyncEvents
            {
                void Run()
                {
                    var psi = new ProcessStartInfo
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using var proc = Process.Start(psi)!;
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    proc.WaitForExit(15_000);
                }
            }
            """;

        const string goodAsyncReadToEnd = """
            class GoodReadTasks
            {
                async Task Run()
                {
                    var psi = new ProcessStartInfo
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    using var proc = Process.Start(psi)!;
                    var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                    var stderrTask = proc.StandardError.ReadToEndAsync();
                    await proc.WaitForExitAsync();
                    await stdoutTask;
                    await stderrTask;
                }
            }
            """;

        Assert.Single(FindPipeDeadlockViolations(undrainedBoth, "Bad.cs"));
        Assert.Single(FindPipeDeadlockViolations(undrainedStderr, "BadStderr.cs"));
        Assert.Single(FindPipeDeadlockViolations(drainedAfterWait, "BadOrder.cs"));
        Assert.Empty(FindPipeDeadlockViolations(goodBeginReadLine, "GoodAsyncEvents.cs"));
        Assert.Empty(FindPipeDeadlockViolations(goodAsyncReadToEnd, "GoodReadTasks.cs"));
    }

    internal static List<string> FindPipeDeadlockViolations(string source, string relativePath)
    {
        var violations = new List<string>();
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();

        IEnumerable<SyntaxNode> scopes = root.DescendantNodes()
            .Where(n => n is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax);

        foreach (var scope in scopes)
        {
            var directNodes = DescendantsWithinScope(scope).ToList();

            bool redirectsStdout = directNodes.OfType<AssignmentExpressionSyntax>()
                .Any(a => IsRedirectEnabled(a, "RedirectStandardOutput"));
            bool redirectsStderr = directNodes.OfType<AssignmentExpressionSyntax>()
                .Any(a => IsRedirectEnabled(a, "RedirectStandardError"));

            if (!redirectsStdout && !redirectsStderr)
            {
                continue;
            }

            var waitCalls = directNodes.OfType<InvocationExpressionSyntax>()
                .Where(IsWaitForExitInvocation)
                .ToList();

            if (waitCalls.Count == 0)
            {
                continue;
            }

            int firstWaitPos = waitCalls.Min(w => w.SpanStart);
            var memberAccessesBeforeWait = directNodes.OfType<MemberAccessExpressionSyntax>()
                .Where(m => m.SpanStart < firstWaitPos)
                .ToList();

            bool drainsStdout = memberAccessesBeforeWait.Any(m =>
                m.Name.Identifier.ValueText is "BeginOutputReadLine" or "StandardOutput");
            bool drainsStderr = memberAccessesBeforeWait.Any(m =>
                m.Name.Identifier.ValueText is "BeginErrorReadLine" or "StandardError");

            var missing = new List<string>();
            if (redirectsStdout && !drainsStdout)
            {
                missing.Add("stdout (call BeginOutputReadLine() or read StandardOutput asynchronously before WaitForExit)");
            }

            if (redirectsStderr && !drainsStderr)
            {
                missing.Add("stderr (call BeginErrorReadLine() or read StandardError asynchronously before WaitForExit)");
            }

            if (missing.Count > 0)
            {
                var scopeName = scope switch
                {
                    MethodDeclarationSyntax m => m.Identifier.ValueText,
                    LocalFunctionStatementSyntax lf => lf.Identifier.ValueText,
                    ConstructorDeclarationSyntax c => c.Identifier.ValueText,
                    _ => "<method>",
                };

                violations.Add(
                    $"{relativePath}: {scopeName} redirects subprocess streams and calls WaitForExit without draining " +
                    string.Join(" and ", missing) +
                    ". Undrained redirected pipes deadlock when child output exceeds the OS pipe buffer.");
            }
        }

        return violations;
    }

    private static IEnumerable<SyntaxNode> DescendantsWithinScope(SyntaxNode scope)
    {
        foreach (var child in scope.ChildNodes())
        {
            if (child is LocalFunctionStatementSyntax or BaseMethodDeclarationSyntax)
            {
                continue;
            }

            yield return child;
            foreach (var nested in DescendantsWithinScope(child))
            {
                yield return nested;
            }
        }
    }

    private static bool IsRedirectEnabled(AssignmentExpressionSyntax assignment, string propertyName)
    {
        if (assignment.Right is not LiteralExpressionSyntax literal
            || !literal.IsKind(SyntaxKind.TrueLiteralExpression))
        {
            return false;
        }

        var leftName = assignment.Left switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            _ => null,
        };

        return string.Equals(leftName, propertyName, StringComparison.Ordinal);
    }

    private static bool IsWaitForExitInvocation(InvocationExpressionSyntax invocation) =>
        invocation.Expression is MemberAccessExpressionSyntax ma
        && ma.Name.Identifier.ValueText is "WaitForExit" or "WaitForExitAsync";
}
