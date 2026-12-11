using System.Reflection;
using System.Text.RegularExpressions;
using FsCheck.Xunit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Zipper.Tests.Properties;

/// <summary>
/// Enforces the mechanically checkable Guideline §6 property-test contracts across
/// <c>src/Zipper.Tests/Properties/</c>: class sealing, <c>[Trait("Category", "Property")]</c>,
/// <c>[Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)]</c>, and bans on
/// <c>Math.Abs(int)</c>, modulo seed folding, and per-iteration temp-root allocation inside
/// <c>[Property]</c> bodies.
/// </summary>
[Trait("Category", "Property")]
public sealed class PropertyTestConventionsTests
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly Regex ModuloSeedFoldRegex = new(
        @"Math\.Abs\s*\(\s*\(\s*long\s*\)[^)]+\)\s*%",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly CSharpCompilation PropertyCompilation = CSharpCompilation.Create(
        "PropertyTestConventions",
        [CSharpSyntaxTree.ParseText("global using System; global using System.IO; global using System.Linq; global using System.Collections.Generic;")],
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)));

    private static readonly Regex PropertyAttributeLineRegex = new(
        @"^\s*\[Property(?:\s*\(.*\))?\]\s*$",
        RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex MemberHeaderRegex = new(
        @"^\s*(?:public|private|internal|protected)\s+",
        RegexOptions.Compiled,
        RegexTimeout);

    [Fact]
    public void PropertyTestClasses_ShouldBeSealedWithRequiredTraitAndPropertiesAttributes()
    {
        var violations = new List<string>();
        var properties = typeof(PropertyTestConventionsTests).Assembly
            .GetTypes()
            .Where(t => string.Equals(t.Namespace, typeof(PropertyTestConventionsTests).Namespace, StringComparison.Ordinal))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<PropertyAttribute>() is not null)
            .ToArray();

        // JUnit inherits the class trait on ordinary facts and theories too.
        if (Environment.GetEnvironmentVariable("ZIPPER_PROPERTY_METHODS") is { Length: > 0 } path)
        {
            File.WriteAllLines(path, properties.Select(m => $"{m.ReflectedType!.FullName}.{m.Name}"));
        }

        foreach (var type in properties.Select(m => m.ReflectedType!).Distinct())
        {
            if (!type.IsSealed)
            {
                violations.Add($"{type.Name}: mark property test class 'sealed'.");
            }

            if (!HasPropertyCategoryTrait(type))
            {
                violations.Add($"{type.Name}: add [Trait(\"Category\", \"Property\")] so '--filter \"Category=Property\"' discovers the suite.");
            }

            if (!HasRequiredPropertiesAttribute(type))
            {
                violations.Add($"{type.Name}: add [Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)].");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void PropertyTestSources_ShouldNotViolateGuidelineSection6()
    {
        var propertiesDir = Path.Combine(RepoRootFinder.Find(), "src", "Zipper.Tests", "Properties");
        var files = Directory.GetFiles(propertiesDir, "*PropertyTests.cs", SearchOption.TopDirectoryOnly);
        Assert.NotEmpty(files);

        var violations = new List<string>();
        foreach (var file in files)
        {
            var source = File.ReadAllText(file);
            violations.AddRange(FindGuidelineViolations(source, Path.GetFileName(file)));
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void FindGuidelineViolations_ShouldCatchHistoricalGuidelineSection6MistakesAndAllowValidPatterns()
    {
        const string historicalViolations = """
            public sealed class SamplePropertyTests
            {
                public SamplePropertyTests()
                {
                    var root = Path.GetTempPath();
                }

                [Property]
                public void Bad_SeedFolding_ShouldFail(int commaSeed, int rawSeed, (int Seed, double Delta) input)
                {
                    int count = (int)(Math.Abs((long)commaSeed) % 20) + 1;
                    int seed = Math.Abs(rawSeed);
                    int memberSeed = Math.Abs(input.Seed);
                    var dir = Path.Combine(Path.GetTempPath(), "iter");
                }

                [Property]
                public void Good_DeltaAbs_ShouldPass(double count, double exactQuota)
                {
                    Assert.True(Math.Abs(count - exactQuota) < 1.0);
                    var delta = count - exactQuota;
                    Assert.True(Math.Abs(delta) < 1.0);
                    long wideSeed = (long)count;
                    decimal amount = (decimal)exactQuota;
                    Assert.True(Math.Abs(wideSeed) >= 0 && Math.Abs(amount) >= 0);
                }

                private static string HelperAfterProperty() => Path.GetTempPath();
            }
            """;

        var findings = FindGuidelineViolations(historicalViolations, "SamplePropertyTests.cs");

        Assert.Equal(4, findings.Count);
        Assert.Contains(findings, f => f.Contains("Gen.Choose", StringComparison.Ordinal));
        Assert.Equal(2, findings.Count(f => f.Contains("int.MinValue", StringComparison.Ordinal)));
        Assert.Contains(findings, f => f.Contains("Dispose()", StringComparison.Ordinal));
    }

    internal static List<string> FindGuidelineViolations(string source, string fileName)
    {
        var violations = new List<string>();
        AddIntMathAbsViolations(source, fileName, violations);
        var lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var inPropertyMethod = false;
        var hasEnteredBody = false;
        var seenPropertyAttribute = false;
        var braceDepth = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            var codeOnly = StripLineComment(lines[i]);
            if (PropertyAttributeLineRegex.IsMatch(codeOnly))
            {
                seenPropertyAttribute = true;
                continue;
            }

            if (seenPropertyAttribute && !inPropertyMethod && MemberHeaderRegex.IsMatch(codeOnly))
            {
                inPropertyMethod = true;
                hasEnteredBody = false;
                seenPropertyAttribute = false;
                braceDepth = 0;
            }

            if (!inPropertyMethod)
            {
                continue;
            }

            CheckPropertyLine(codeOnly, fileName, i + 1, violations);
            UpdatePropertyBodyState(codeOnly, ref inPropertyMethod, ref hasEnteredBody, ref braceDepth);
        }

        return violations;
    }

    private static void CheckPropertyLine(string codeOnly, string fileName, int lineNumber, List<string> violations)
    {
        if (ModuloSeedFoldRegex.IsMatch(codeOnly))
        {
            violations.Add($"{fileName}:{lineNumber}: Draw bounded ranges in ZipperArbitraries with Gen.Choose instead of folding a seed with Math.Abs((long)...) % N (Guideline §6).");
        }
        if (codeOnly.Contains("Path.GetTempPath(", StringComparison.Ordinal))
        {
            violations.Add($"{fileName}:{lineNumber}: Do not allocate per-iteration temp roots via Path.GetTempPath() inside a [Property] method — create one temp root in the class constructor and clean up in Dispose() (Guideline §6).");
        }
    }

    private static void AddIntMathAbsViolations(string source, string fileName, List<string> violations)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: fileName);
        var model = PropertyCompilation.AddSyntaxTrees(tree).GetSemanticModel(tree, ignoreAccessibility: true);
        var properties = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Where(method =>
            method.AttributeLists.SelectMany(list => list.Attributes)
                .Any(attribute => attribute.Name.GetLastToken().ValueText is "Property" or "PropertyAttribute"));
        foreach (var invocation in properties.SelectMany(method => method.DescendantNodes().OfType<InvocationExpressionSyntax>()))
        {
            if (invocation.Expression.GetLastToken().ValueText == nameof(Math.Abs)
                && model.GetSymbolInfo(invocation).Symbol is IMethodSymbol symbol
                && symbol.ContainingType.ToDisplayString() == "System.Math"
                && symbol.Parameters is [{ Type.SpecialType: SpecialType.System_Int32 }])
            {
                var lineNumber = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                violations.Add($"{fileName}:{lineNumber}: Avoid Math.Abs(int) in [Property] bodies — it throws OverflowException when FsCheck shrinks to int.MinValue. Draw a bounded seed in ZipperArbitraries with Gen.Choose (Guideline §6).");
            }
        }
    }

    private static void UpdatePropertyBodyState(
        string codeOnly,
        ref bool inPropertyMethod,
        ref bool hasEnteredBody,
        ref int braceDepth)
    {
        braceDepth += CountBraces(codeOnly, out var sawOpenBrace);
        if (sawOpenBrace)
        {
            hasEnteredBody = true;
        }

        if (hasEnteredBody && braceDepth <= 0)
        {
            inPropertyMethod = false;
            hasEnteredBody = false;
        }
        else if (!hasEnteredBody && braceDepth == 0 && codeOnly.Contains("=>", StringComparison.Ordinal) && codeOnly.TrimEnd().EndsWith(';'))
        {
            inPropertyMethod = false;
        }
    }

    private static string StripLineComment(string line)
    {
        var idx = line.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? line[..idx] : line;
    }

    private static int CountBraces(string line, out bool sawOpenBrace)
    {
        var delta = 0;
        sawOpenBrace = false;
        foreach (var ch in line)
        {
            if (ch == '{')
            {
                delta++;
                sawOpenBrace = true;
            }
            else if (ch == '}')
            {
                delta--;
            }
        }

        return delta;
    }

    private static bool HasPropertyCategoryTrait(Type type)
    {
        foreach (var attr in type.GetCustomAttributesData())
        {
            if (!string.Equals(attr.AttributeType.FullName, typeof(TraitAttribute).FullName, StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Count == 2
                && string.Equals(attr.ConstructorArguments[0].Value as string, "Category", StringComparison.Ordinal)
                && string.Equals(attr.ConstructorArguments[1].Value as string, "Property", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRequiredPropertiesAttribute(Type type)
    {
        foreach (var attr in type.GetCustomAttributesData())
        {
            if (!string.Equals(attr.AttributeType.FullName, typeof(PropertiesAttribute).FullName, StringComparison.Ordinal))
            {
                continue;
            }

            var hasMaxTest100 = false;
            var hasZipperArbitraries = false;

            foreach (var named in attr.NamedArguments)
            {
                if (string.Equals(named.MemberName, nameof(PropertiesAttribute.MaxTest), StringComparison.Ordinal)
                    && named.TypedValue.Value is int maxTest
                    && maxTest == 100)
                {
                    hasMaxTest100 = true;
                }
                else if (string.Equals(named.MemberName, nameof(PropertiesAttribute.Arbitrary), StringComparison.Ordinal)
                    && named.TypedValue.Value is IReadOnlyCollection<CustomAttributeTypedArgument> arbTypes)
                {
                    hasZipperArbitraries = arbTypes.Any(arg => Equals(arg.Value, typeof(ZipperArbitraries)));
                }
            }

            if (hasMaxTest100 && hasZipperArbitraries)
            {
                return true;
            }
        }

        return false;
    }
}
