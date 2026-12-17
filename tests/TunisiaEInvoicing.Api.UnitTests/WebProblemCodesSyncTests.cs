namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

public sealed partial class WebProblemCodesSyncTests
{
    [Fact]
    public void CheckedInWebProblemCodesJson_MatchesApiSourcesInBothDirections()
    {
        var repoRoot = LocateRepoRoot();
        var checkedInPath = Path.Combine(
            repoRoot,
            "src",
            "Web",
            "tunisia-einvoicing-web",
            "openapi",
            "problem-codes.json");

        Assert.True(File.Exists(checkedInPath), $"Expected problem-codes.json at '{checkedInPath}'.");

        var jsonCodesRaw = JsonSerializer.Deserialize<string[]>(File.ReadAllText(checkedInPath));
        Assert.NotNull(jsonCodesRaw);
        Assert.NotEmpty(jsonCodesRaw);

        var sortedUniqueJsonCodes = jsonCodesRaw
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static c => c, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(sortedUniqueJsonCodes, jsonCodesRaw);

        var apiCodes = CollectApiProblemCodes(repoRoot);
        var jsonCodeSet = new HashSet<string>(jsonCodesRaw, StringComparer.Ordinal);

        var missingFromJson = apiCodes.Except(jsonCodeSet, StringComparer.Ordinal)
            .OrderBy(static c => c, StringComparer.Ordinal)
            .ToArray();
        var extraInJson = jsonCodeSet.Except(apiCodes, StringComparer.Ordinal)
            .OrderBy(static c => c, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            missingFromJson.Length == 0 && extraInJson.Length == 0,
            $"problem-codes.json is out of sync with API sources. " +
            $"Missing from problem-codes.json: [{string.Join(", ", missingFromJson)}]. " +
            $"Extra in problem-codes.json: [{string.Join(", ", extraInJson)}].");
    }

    private static HashSet<string> CollectApiProblemCodes(string repoRoot)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var apiRoot = Path.Combine(repoRoot, "src", "Apps", "TunisiaEInvoicing.Api");

        var apiSourceFiles = new List<string>
        {
            Path.Combine(apiRoot, "Program.cs"),
            Path.Combine(apiRoot, "Errors", "InvoiceProblemDetailsMapper.cs"),
            Path.Combine(apiRoot, "Security", "ApiRateLimitingServiceCollectionExtensions.cs"),
            Path.Combine(apiRoot, "Security", "StrictJsonBodyParser.cs")
        };

        var endpointsDir = Path.Combine(apiRoot, "Endpoints");
        if (Directory.Exists(endpointsDir))
        {
            apiSourceFiles.AddRange(Directory.EnumerateFiles(endpointsDir, "*.cs", SearchOption.AllDirectories));
        }

        foreach (var filePath in apiSourceFiles.Where(File.Exists))
        {
            var content = File.ReadAllText(filePath);
            foreach (Match match in DottedCodeLiteralRegex().Matches(content))
            {
                var candidate = match.Groups[1].Value;
                if (IsIgnoredNonProblemLiteral(candidate))
                {
                    continue;
                }

                codes.Add(candidate);
            }
        }

        var modulesRoot = Path.Combine(repoRoot, "src", "Modules");
        if (Directory.Exists(modulesRoot))
        {
            foreach (var filePath in Directory.EnumerateFiles(modulesRoot, "*.cs", SearchOption.AllDirectories))
            {
                if (!filePath.Contains(".Contracts", StringComparison.Ordinal) ||
                    filePath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                    filePath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                var content = File.ReadAllText(filePath);
                foreach (Match match in ContractErrorCodeConstRegex().Matches(content))
                {
                    codes.Add(match.Groups[1].Value);
                }
            }
        }

        return codes;
    }

    private static bool IsIgnoredNonProblemLiteral(string candidate)
    {
        return candidate.Contains("ietf.org", StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith("v1.", StringComparison.OrdinalIgnoreCase);
    }

    private static string LocateRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "TunisiaEInvoicing.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Unable to locate repository root containing TunisiaEInvoicing.sln.");
    }

    [GeneratedRegex("\"([a-z][a-z0-9_]*\\.[a-z0-9_.]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex DottedCodeLiteralRegex();

    [GeneratedRegex("public\\s+const\\s+string\\s+ErrorCode\\s*=\\s*\"([a-z][a-z0-9_]*\\.[a-z0-9_.]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex ContractErrorCodeConstRegex();
}
