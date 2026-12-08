namespace TunisiaEInvoicing.ArchitectureTests;

using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

public sealed class ModuleBoundaryTests
{
    private static readonly Assembly InvoicingAssembly = typeof(Modules.Invoicing.InvoicingModuleExtensions).Assembly;
    private static readonly Assembly TaxationAssembly = typeof(Modules.Taxation.TaxationModuleExtensions).Assembly;
    private static readonly Assembly ComplianceTeifAssembly = typeof(Modules.Compliance.Teif.ComplianceTeifModuleExtensions).Assembly;
    private static readonly Assembly SubmissionAssembly = typeof(Modules.Submission.SubmissionModuleExtensions).Assembly;
    private static readonly Assembly DocumentsAssembly = typeof(Modules.Documents.DocumentsModuleExtensions).Assembly;
    private static readonly Assembly AuditAssembly = typeof(Modules.Audit.AuditModuleExtensions).Assembly;
    private static readonly Assembly IdentityAssembly = typeof(Modules.Identity.IdentityModuleExtensions).Assembly;

    private static readonly Assembly[] ModuleAssemblies =
    [
        InvoicingAssembly,
        TaxationAssembly,
        ComplianceTeifAssembly,
        SubmissionAssembly,
        DocumentsAssembly,
        AuditAssembly,
        IdentityAssembly
    ];

    private static readonly Assembly[] ContractAssemblies =
    [
        typeof(Modules.Invoicing.Contracts.IInvoicingModule).Assembly,
        typeof(Modules.Taxation.Contracts.ITaxationModule).Assembly,
        typeof(Modules.Compliance.Teif.Contracts.IComplianceTeifModule).Assembly,
        typeof(Modules.Submission.Contracts.ISubmissionModule).Assembly,
        typeof(Modules.Documents.Contracts.IDocumentsModule).Assembly,
        typeof(Modules.Audit.Contracts.IAuditModule).Assembly,
        typeof(Modules.Identity.Contracts.IIdentityModule).Assembly
    ];

    // =========================================================================
    // Architecture Rules 1 - 5
    // =========================================================================

    [Fact]
    public void Rule1_ModuleImplementationAssemblies_MustNotReferenceOtherModuleImplementationAssemblies()
    {
        // ADR 0001: A module implementation assembly must not reference another module's implementation assembly.
        // Referencing another module's *.Contracts assembly is explicitly allowed.
        var violations = FindRule1Violations(ModuleAssemblies);
        Assert.Empty(violations);
    }

    [Fact]
    public void Rule2_ContractsAssemblies_MustNotReferenceForbiddenAssemblies()
    {
        // ADR 0001: A Contracts assembly must be pure and must NOT reference:
        // - Any module implementation assembly
        // - Infrastructure.Shared
        // - Microsoft.EntityFrameworkCore*
        // - Microsoft.AspNetCore*
        var violations = FindRule2Violations(ContractAssemblies, ModuleAssemblies);
        Assert.Empty(violations);
    }

    [Fact]
    public void Rule3_ModuleImplementationAssemblies_MustNotReferenceApiHost()
    {
        // ADR 0001: Module implementations must not depend on the API host application.
        var violations = FindRule3Violations(ModuleAssemblies);
        Assert.Empty(violations);
    }

    [Fact]
    public void Rule4_AllModuleImplementationTypes_MustBeInternalExceptModuleExtensions()
    {
        // ADR 0001: All module implementation types must be internal to protect module encapsulation.
        // Only the service registration extension class (e.g. InvoicingModuleExtensions) is allowed to be public.
        var violations = FindRule4Violations(ModuleAssemblies);
        Assert.Empty(violations);
    }

    [Fact]
    public void Rule5_IgnoreQueryFiltersMustBeConfinedToExplicitAllowList()
    {
        var allowedCallers = new HashSet<string>(StringComparer.Ordinal)
        {
            "TunisiaEInvoicing.Modules.Invoicing.Persistence.AdministrativeInvoiceQueryHandler",
            "TunisiaEInvoicing.Modules.Identity.Services.AuthenticationService"
        };

        Assert.Equal(2, allowedCallers.Count);
        var violations = FindRule5Violations(ModuleAssemblies, allowedCallers);
        Assert.Empty(violations);
    }

    [Fact]
    public void Rule8_BackgroundTenantContextSetTenantMustBeConfinedToExplicitAllowList()
    {
        // ADR 0008 (R8): BackgroundTenantContext.SetTenant replaces HTTP-claim tenant scoping for
        // non-HTTP workers and may only be called from an explicit allow-list of production classes.
        var allowedCallers = new HashSet<string>(StringComparer.Ordinal)
        {
            "TunisiaEInvoicing.Modules.Submission.SubmissionWorker"
        };

        Assert.Single(allowedCallers);

        var productionAssemblies = ModuleAssemblies
            .Concat(ContractAssemblies)
            .Append(typeof(Program).Assembly)
            .Append(typeof(TunisiaEInvoicing.MockTtnGateway.Program).Assembly)
            .Append(typeof(TunisiaEInvoicing.Infrastructure.Shared.BackgroundTenantContext).Assembly)
            .ToArray();

        var violations = FindRule8Violations(productionAssemblies, allowedCallers);
        Assert.Empty(violations);
    }

    [Fact]
    public void ProofOfRule8_DetectsUnauthorizedBackgroundTenantSetTenant()
    {
        var allowedCallers = new HashSet<string>(StringComparer.Ordinal)
        {
            "TunisiaEInvoicing.Modules.Submission.SubmissionWorker"
        };

        var violations = FindRule8Violations([typeof(ViolatingSetTenantCaller).Assembly], allowedCallers);

        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains("ViolatingSetTenantCaller.BadMethod"));
    }

    [Fact]
    public void Rule8_NonVacuity_DetectsSetTenantInSubmissionWorker()
    {
        var workerType = SubmissionAssembly.GetType(
            "TunisiaEInvoicing.Modules.Submission.SubmissionWorker",
            throwOnError: true)!;

        var typesToInspect = new List<Type> { workerType };
        typesToInspect.AddRange(workerType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));

        var detected = false;
        foreach (var type in typesToInspect)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is not null && CallsMethodOnDeclaringType(
                    il,
                    method.Module,
                    typeof(TunisiaEInvoicing.Infrastructure.Shared.BackgroundTenantContext),
                    "SetTenant"))
                {
                    detected = true;
                }
            }
        }

        Assert.True(detected);
    }

    private static readonly HashSet<string> AllowedNonJwtTimeProviderFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        Path.Combine("src", "Apps", "TunisiaEInvoicing.MockTtnGateway", "Program.cs"),
        Path.Combine("src", "Apps", "TunisiaEInvoicing.MockTtnGateway", "MockTtnReceiptFactory.cs"),
        Path.Combine("src", "Modules", "Submission", "TunisiaEInvoicing.Modules.Submission", "MockTtnGatewayClient.cs"),
        Path.Combine("src", "Modules", "Submission", "TunisiaEInvoicing.Modules.Submission", "MockTtnReceiptVerifier.cs"),
        Path.Combine("src", "Modules", "Submission", "TunisiaEInvoicing.Modules.Submission", "SubmissionService.cs"),
        Path.Combine("src", "Modules", "Submission", "TunisiaEInvoicing.Modules.Submission", "SubmissionWorker.cs"),
        Path.Combine("src", "Modules", "Submission", "TunisiaEInvoicing.Modules.Submission", "SubmissionModuleExtensions.cs")
    };

    [Fact]
    public void Rule6_ProductionSource_MustNotDisableJwtLifetimeValidationOrOverrideTimeProvider()
    {
        var repoRoot = LocateSolutionRoot();
        var srcRoot = Path.Combine(repoRoot, "src");
        Assert.True(Directory.Exists(srcRoot), $"Expected src directory at '{srcRoot}'.");

        var sourceFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.NotEmpty(sourceFiles);

        var violations = new List<string>();
        foreach (var file in sourceFiles)
        {
            var text = File.ReadAllText(file);
            violations.AddRange(FindJwtLifetimeRuleViolations(Path.GetRelativePath(repoRoot, file), text));
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void ProofOfRule6_DetectsLifetimeDisableAndTimeProviderOverride()
    {
        const string badSource = """
            options.TokenValidationParameters.ValidateLifetime = false;
            options.TokenValidationParameters.LifetimeValidator = (_, _, _, _) => true;
            options.TimeProvider = new FakeTimeProvider();
            """;

        var violations = FindJwtLifetimeRuleViolations("Mock.cs", badSource);
        Assert.Equal(3, violations.Count);

        var allowListedViolations = FindJwtLifetimeRuleViolations(
            Path.Combine("src", "Modules", "Submission", "TunisiaEInvoicing.Modules.Submission", "SubmissionWorker.cs"),
            "options.TimeProvider = new FakeTimeProvider();");
        Assert.Equal(2, allowListedViolations.Count);
    }

    internal static List<string> FindJwtLifetimeRuleViolations(string fileLabel, string sourceText)
    {
        var violations = new List<string>();
        string[] jwtPatterns =
        [
            "ValidateLifetime = false",
            "RequireExpirationTime = false",
            "LifetimeValidator"
        ];

        foreach (var pattern in jwtPatterns)
        {
            if (sourceText.Contains(pattern, StringComparison.Ordinal))
            {
                violations.Add($"Forbidden JWT lifetime pattern '{pattern}' found in production file '{fileLabel}'.");
            }
        }

        if (AllowedNonJwtTimeProviderFiles.Contains(fileLabel))
        {
            foreach (var pattern in new[] { ".TimeProvider =", "FakeTimeProvider" })
            {
                if (sourceText.Contains(pattern, StringComparison.Ordinal))
                {
                    violations.Add($"Forbidden TimeProvider override pattern '{pattern}' found in production file '{fileLabel}'.");
                }
            }
        }
        else if (sourceText.Contains("TimeProvider", StringComparison.Ordinal))
        {
            violations.Add($"Forbidden JWT lifetime pattern 'TimeProvider' found in production file '{fileLabel}'.");
        }

        return violations;
    }

    private static string LocateSolutionRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TunisiaEInvoicing.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Unable to locate TunisiaEInvoicing.sln from test base directory.");
    }

    // =========================================================================
    // Rule Proof Tests (Executing Rule Helpers on Deliberately Violating Inputs)
    // =========================================================================

    [Fact]
    public void ProofOfRule1_DetectsDirectModuleReferenceViolation()
    {
        // ArchitectureTests references InvoicingAssembly; treating both as modules exercises the real Rule 1 helper.
        var violatingSet = new[] { typeof(ModuleBoundaryTests).Assembly, InvoicingAssembly };
        var violations = FindRule1Violations(violatingSet);

        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains("references module implementation 'TunisiaEInvoicing.Modules.Invoicing'"));
    }

    [Fact]
    public void ProofOfRule2_DetectsForbiddenContractDependency()
    {
        // InvoicingAssembly references Infrastructure.Shared and EF Core; treating it as a contract exercises Rule 2.
        var violations = FindRule2Violations([InvoicingAssembly], ModuleAssemblies);

        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains("must not reference 'TunisiaEInvoicing.Infrastructure.Shared'"));
    }

    [Fact]
    public void ProofOfRule3_DetectsApiHostReferenceViolation()
    {
        // InvoicingAssembly references Infrastructure.Shared; setting that as the forbidden target exercises Rule 3.
        var violations = FindRule3Violations([InvoicingAssembly], forbiddenApiHostName: "TunisiaEInvoicing.Infrastructure.Shared");

        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains("has an invalid dependency on the API host 'TunisiaEInvoicing.Infrastructure.Shared'"));
    }

    [Fact]
    public void ProofOfRule4_DetectsPublicNonModuleExtensionsType()
    {
        // ArchitectureTests contains public classes not ending in 'ModuleExtensions'.
        var violations = FindRule4Violations([typeof(DeliberatelyPublicTestClass).Assembly]);

        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains(nameof(DeliberatelyPublicTestClass)));
    }

    [Fact]
    public void ProofOfRule5_DetectsUnauthorizedIgnoreQueryFilters()
    {
        // ArchitectureTests contains ViolatingQueryFiltersCaller which invokes IgnoreQueryFilters().
        var allowedCallers = new HashSet<string>(StringComparer.Ordinal)
        {
            "TunisiaEInvoicing.Modules.Invoicing.Persistence.AdministrativeInvoiceQueryHandler",
            "TunisiaEInvoicing.Modules.Identity.Services.AuthenticationService"
        };

        var violations = FindRule5Violations([typeof(ViolatingQueryFiltersCaller).Assembly], allowedCallers);

        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains("ViolatingQueryFiltersCaller.BadMethod"));
    }

    [Fact]
    public void Rule5_NonVacuity_DetectsIgnoreQueryFiltersInAdministrativeHandler()
    {
        var handlerType = InvoicingAssembly.GetType(
            "TunisiaEInvoicing.Modules.Invoicing.Persistence.AdministrativeInvoiceQueryHandler",
            throwOnError: true)!;

        var targetMethod = handlerType.GetMethod("GetAllInvoicesUnfilteredAsync")!;

        var stateMachineType = handlerType.GetNestedTypes(BindingFlags.NonPublic)
            .First(t => t.Name.Contains(targetMethod.Name, StringComparison.Ordinal));

        var moveNextMethod = stateMachineType
            .GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var il = moveNextMethod.GetMethodBody()!.GetILAsByteArray()!;
        Assert.True(CallsMethodNamed(il, moveNextMethod.Module, "IgnoreQueryFilters"));
    }

    [Fact]
    public void Rule5_NonVacuity_DetectsIgnoreQueryFiltersInAuthenticationService()
    {
        var serviceType = IdentityAssembly.GetType(
            "TunisiaEInvoicing.Modules.Identity.Services.AuthenticationService",
            throwOnError: true)!;

        var targetMethod = serviceType.GetMethod("LoginAsync")!;

        var stateMachineType = serviceType.GetNestedTypes(BindingFlags.NonPublic)
            .First(t => t.Name.Contains(targetMethod.Name, StringComparison.Ordinal));

        var moveNextMethod = stateMachineType
            .GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var il = moveNextMethod.GetMethodBody()!.GetILAsByteArray()!;
        Assert.True(CallsMethodNamed(il, moveNextMethod.Module, "IgnoreQueryFilters"));
    }

    [Fact]
    public void Rule4_And_Rule5_IdempotencyCleanupWorker_IsInternalAndDoesNotBypassQueryFilters()
    {
        var workerType = InvoicingAssembly.GetType(
            "TunisiaEInvoicing.Modules.Invoicing.Persistence.IdempotencyKeyCleanupWorker",
            throwOnError: true)!;

        Assert.True(workerType.IsNotPublic, "IdempotencyKeyCleanupWorker must remain internal (Rule 4).");

        var typesToInspect = new List<Type> { workerType };
        typesToInspect.AddRange(workerType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));

        foreach (var type in typesToInspect)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is null)
                {
                    continue;
                }

                Assert.False(
                    CallsMethodNamed(il, method.Module, "IgnoreQueryFilters"),
                    $"IdempotencyKeyCleanupWorker.{method.Name} must not call IgnoreQueryFilters (Rule 5).");
            }
        }
    }

    [Fact]
    public void Rule4_And_Rule5_SignInvoiceService_IsInternalAndDoesNotBypassQueryFilters()
    {
        var signServiceType = InvoicingAssembly.GetType(
            "TunisiaEInvoicing.Modules.Invoicing.Persistence.SignInvoiceService",
            throwOnError: true)!;

        Assert.True(signServiceType.IsNotPublic, "SignInvoiceService must remain internal (Rule 4).");

        var typesToInspect = new List<Type> { signServiceType };
        typesToInspect.AddRange(signServiceType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic));

        foreach (var type in typesToInspect)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is null)
                {
                    continue;
                }

                Assert.False(
                    CallsMethodNamed(il, method.Module, "IgnoreQueryFilters"),
                    $"SignInvoiceService.{method.Name} must not call IgnoreQueryFilters (Rule 5).");
            }
        }
    }

    [Fact]
    public void Rule7_TestHostFactories_MustDisableCleanupWorkerThroughSharedFactories()
    {
        var repoRoot = LocateSolutionRoot();
        var testsRoot = Path.Combine(repoRoot, "tests");
        Assert.True(Directory.Exists(testsRoot), $"Expected tests directory at '{testsRoot}'.");

        var testFiles = Directory.GetFiles(testsRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.NotEmpty(testFiles);

        var allowedSharedApiFactories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("tests", "TunisiaEInvoicing.Api.UnitTests", "ApiUnitTestFactory.cs"),
            Path.Combine("tests", "TunisiaEInvoicing.Api.IntegrationTests", "ApiPostgresFixture.cs"),
            Path.Combine("tests", "TunisiaEInvoicing.Submission.IntegrationTests", "SubmissionPostgresFixture.cs")
        };

        var allowedSharedMockFactories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("tests", "TunisiaEInvoicing.MockTtnGateway.IntegrationTests", "MockTtnGatewayTestFactory.cs")
        };

        var allAllowedFactories = new HashSet<string>(allowedSharedApiFactories, StringComparer.OrdinalIgnoreCase);
        allAllowedFactories.UnionWith(allowedSharedMockFactories);

        var violations = new List<string>();
        foreach (var file in testFiles)
        {
            var relPath = Path.GetRelativePath(repoRoot, file);
            var text = File.ReadAllText(file);
            violations.AddRange(FindTestHostFactoryViolations(relPath, text, allAllowedFactories));
        }

        Assert.Empty(violations);

        foreach (var sharedRelPath in allowedSharedApiFactories)
        {
            var fullPath = Path.Combine(repoRoot, sharedRelPath);
            Assert.True(File.Exists(fullPath), $"Expected shared factory '{sharedRelPath}' to exist.");
            var text = File.ReadAllText(fullPath);
            Assert.Contains("\"Invoicing:Idempotency:Cleanup:Enabled\"", text, StringComparison.Ordinal);
            Assert.Contains("\"Submission:Worker:Enabled\"", text, StringComparison.Ordinal);
            Assert.Contains("\"false\"", text, StringComparison.Ordinal);
        }

        foreach (var mockFactoryRelPath in allowedSharedMockFactories)
        {
            var fullPath = Path.Combine(repoRoot, mockFactoryRelPath);
            Assert.True(File.Exists(fullPath), $"Expected mock shared factory '{mockFactoryRelPath}' to exist.");
        }
    }

    [Fact]
    public void MockTtnGateway_FollowsRules1_3_4_AndIsNotReferencedByAnyProductionProject()
    {
        var mockAssembly = typeof(TunisiaEInvoicing.MockTtnGateway.Program).Assembly;
        var apiAssembly = typeof(Program).Assembly;
        var sharedAssembly = typeof(TunisiaEInvoicing.Infrastructure.Shared.ITenantContext).Assembly;

        // Rule 1 + Rule 3: MockTtnGateway must reference NO module implementation and NOT Api.
        var refs = mockAssembly.GetReferencedAssemblies().Select(a => a.Name!).ToHashSet(StringComparer.Ordinal);
        foreach (var mod in ModuleAssemblies)
        {
            Assert.DoesNotContain(mod.GetName().Name!, refs);
        }
        Assert.DoesNotContain(apiAssembly.GetName().Name!, refs);

        // Rule 4: All types in MockTtnGateway are internal.
        Assert.Empty(mockAssembly.GetExportedTypes());

        // No production assembly or src csproj may reference MockTtnGateway.
        var mockName = mockAssembly.GetName().Name!;
        foreach (var prodAsm in ModuleAssemblies.Concat(ContractAssemblies).Append(apiAssembly).Append(sharedAssembly))
        {
            var prodRefs = prodAsm.GetReferencedAssemblies().Select(a => a.Name!).ToHashSet(StringComparer.Ordinal);
            Assert.DoesNotContain(mockName, prodRefs);
        }

        var repoRoot = LocateSolutionRoot();
        var srcCsprojs = Directory.GetFiles(Path.Combine(repoRoot, "src"), "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(srcCsprojs);
        foreach (var csproj in srcCsprojs)
        {
            if (string.Equals(Path.GetFileName(csproj), "TunisiaEInvoicing.MockTtnGateway.csproj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var text = File.ReadAllText(csproj);
            Assert.DoesNotContain("TunisiaEInvoicing.MockTtnGateway", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ProductionSource_MustUseIHttpClientFactory_NotDirectNewHttpClient_AndNeverReadGatewaySecretsFromRequests()
    {
        var repoRoot = LocateSolutionRoot();
        var srcRoot = Path.Combine(repoRoot, "src");
        var sourceFiles = Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.NotEmpty(sourceFiles);
        var directHttpClientRegex = new Regex(@"\bnew\s+(?:global::)?(?:System\.Net\.Http\.)?HttpClient\s*\(", RegexOptions.CultureInvariant);

        foreach (var file in sourceFiles)
        {
            var rel = Path.GetRelativePath(repoRoot, file);
            var text = File.ReadAllText(file);
            Assert.False(directHttpClientRegex.IsMatch(text), $"Direct 'new HttpClient()' is forbidden in production file '{rel}'. Use IHttpClientFactory / typed HttpClient.");

            // Gateway BaseUrl / ApiKey config must not be sourced from incoming HTTP requests.
            if (rel.StartsWith(Path.Combine("src", "Modules", "Submission"), StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain("HttpContext", text, StringComparison.Ordinal);
                Assert.DoesNotContain("IHttpContextAccessor", text, StringComparison.Ordinal);
            }
            else if (rel.StartsWith(Path.Combine("src", "Apps", "TunisiaEInvoicing.Api"), StringComparison.OrdinalIgnoreCase))
            {
                Assert.DoesNotContain("SubmissionGatewayOptions", text, StringComparison.Ordinal);
                Assert.DoesNotContain("Submission:Gateway", text, StringComparison.Ordinal);
                Assert.DoesNotContain("X-Mock-Ttn-Api-Key", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Submission references only Contracts of other modules + Infrastructure.Shared (never other module implementations).
        var submissionRefs = SubmissionAssembly.GetReferencedAssemblies().Select(a => a.Name!).ToHashSet(StringComparer.Ordinal);
        foreach (var mod in ModuleAssemblies.Where(m => m != SubmissionAssembly))
        {
            Assert.DoesNotContain(mod.GetName().Name!, submissionRefs);
        }
        Assert.Contains("TunisiaEInvoicing.Infrastructure.Shared", submissionRefs);
        Assert.Contains("TunisiaEInvoicing.Modules.Invoicing.Contracts", submissionRefs);
        Assert.Contains("TunisiaEInvoicing.Modules.Compliance.Teif.Contracts", submissionRefs);
        Assert.Contains("TunisiaEInvoicing.Modules.Audit.Contracts", submissionRefs);
    }

    [Fact]
    public void ProofOfRule7_DetectsUnwrappedWebApplicationFactoryUsage()
    {
        var allowedSharedFactories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine("tests", "TunisiaEInvoicing.Api.UnitTests", "ApiUnitTestFactory.cs"),
            Path.Combine("tests", "TunisiaEInvoicing.Api.IntegrationTests", "ApiPostgresFixture.cs")
        };

        var badSource =
            "public sealed class BypassTests : IClassFixture<" + "WebApplicationFactory<Program>> { " +
            "var f = new " + "WebApplicationFactory<Program>(); }";

        var violations = FindTestHostFactoryViolations(
            Path.Combine("tests", "TunisiaEInvoicing.Api.UnitTests", "BypassTests.cs"),
            badSource,
            allowedSharedFactories);

        Assert.Equal(2, violations.Count);
    }

    internal static List<string> FindTestHostFactoryViolations(
        string fileLabel,
        string sourceText,
        ISet<string> allowedSharedFactories)
    {
        var violations = new List<string>();
        if (allowedSharedFactories.Contains(fileLabel))
        {
            return violations;
        }

        var patterns = new (string Description, Regex Regex)[]
        {
            ("direct instantiation 'new WebApplicationFactory'", new Regex(@"\bnew\s+WebApplicationFactory<", RegexOptions.CultureInvariant)),
            ("unwrapped class fixture 'IClassFixture<WebApplicationFactory>'", new Regex(@"IClassFixture\s*<\s*WebApplicationFactory<", RegexOptions.CultureInvariant)),
            ("direct subclass of WebApplicationFactory", new Regex(@":\s*WebApplicationFactory<", RegexOptions.CultureInvariant))
        };

        foreach (var (description, regex) in patterns)
        {
            if (regex.IsMatch(sourceText))
            {
                violations.Add(
                    $"Test file '{fileLabel}' uses {description} instead of the shared factory disabling 'Invoicing:Idempotency:Cleanup:Enabled'.");
            }
        }

        return violations;
    }

    // =========================================================================
    // Reusable Static Rule Helpers
    // =========================================================================

    internal static List<string> FindRule1Violations(IEnumerable<Assembly> moduleAssemblies)
    {
        var modules = moduleAssemblies.ToList();
        var violations = new List<string>();

        foreach (var sourceModule in modules)
        {
            var referencedAssemblyNames = sourceModule.GetReferencedAssemblies()
                .Select(a => a.Name!)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var targetModule in modules)
            {
                if (sourceModule == targetModule)
                {
                    continue;
                }

                var targetImplementationName = targetModule.GetName().Name!;

                if (referencedAssemblyNames.Contains(targetImplementationName))
                {
                    violations.Add(
                        $"ADR 0001 Violation: Module '{sourceModule.GetName().Name}' references module implementation '{targetImplementationName}'. " +
                        $"Modules must only communicate via '*.Contracts'.");
                }
            }
        }

        return violations;
    }

    internal static List<string> FindRule2Violations(
        IEnumerable<Assembly> contractAssemblies,
        IEnumerable<Assembly> moduleAssemblies)
    {
        var modules = moduleAssemblies.ToList();
        var violations = new List<string>();

        foreach (var contractAssembly in contractAssemblies)
        {
            var referencedAssemblyNames = contractAssembly.GetReferencedAssemblies()
                .Select(a => a.Name!)
                .ToHashSet(StringComparer.Ordinal);

            // (i) Must not reference any module implementation assembly
            foreach (var module in modules)
            {
                var implName = module.GetName().Name!;
                if (referencedAssemblyNames.Contains(implName))
                {
                    violations.Add($"ADR 0001 Violation: Contract '{contractAssembly.GetName().Name}' must not reference module implementation '{implName}'.");
                }
            }

            // (ii) Must not reference Infrastructure.Shared
            if (referencedAssemblyNames.Contains("TunisiaEInvoicing.Infrastructure.Shared"))
            {
                violations.Add($"ADR 0001 Violation: Contract '{contractAssembly.GetName().Name}' must not reference 'TunisiaEInvoicing.Infrastructure.Shared'.");
            }

            // (iii) Must not reference Microsoft.EntityFrameworkCore*
            foreach (var refName in referencedAssemblyNames.Where(name => name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.OrdinalIgnoreCase)))
            {
                violations.Add($"ADR 0001 Violation: Contract '{contractAssembly.GetName().Name}' references '{refName}'.");
            }

            // (iv) Must not reference Microsoft.AspNetCore*
            foreach (var refName in referencedAssemblyNames.Where(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase)))
            {
                violations.Add($"ADR 0001 Violation: Contract '{contractAssembly.GetName().Name}' references '{refName}'.");
            }
        }

        return violations;
    }

    internal static List<string> FindRule3Violations(
        IEnumerable<Assembly> moduleAssemblies,
        string forbiddenApiHostName = "TunisiaEInvoicing.Api")
    {
        var violations = new List<string>();

        foreach (var module in moduleAssemblies)
        {
            var referencedAssemblyNames = module.GetReferencedAssemblies()
                .Select(a => a.Name!)
                .ToHashSet(StringComparer.Ordinal);

            if (referencedAssemblyNames.Contains(forbiddenApiHostName))
            {
                violations.Add($"ADR 0001 Violation: Module '{module.GetName().Name}' has an invalid dependency on the API host '{forbiddenApiHostName}'.");
            }
        }

        return violations;
    }

    internal static List<string> FindRule4Violations(IEnumerable<Assembly> moduleAssemblies)
    {
        var violations = new List<string>();

        foreach (var module in moduleAssemblies)
        {
            var exportedTypes = module.GetExportedTypes();

            foreach (var type in exportedTypes)
            {
                if (!type.Name.EndsWith("ModuleExtensions", StringComparison.Ordinal))
                {
                    violations.Add(
                        $"ADR 0001 Encapsulation Violation: Type '{type.FullName}' in '{module.GetName().Name}' is public. " +
                        $"All module implementation types must be internal except the '*ModuleExtensions' DI registration class.");
                }
            }
        }

        return violations;
    }

    internal static List<string> FindRule5Violations(
        IEnumerable<Assembly> assemblies,
        ISet<string> allowedCallers)
    {
        var violations = new List<string>();

        foreach (var assembly in assemblies)
        {
            foreach (var type in assembly.GetTypes())
            {
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    var body = method.GetMethodBody();
                    if (body is null) continue;

                    var il = body.GetILAsByteArray();
                    if (il is null) continue;

                    if (CallsMethodNamed(il, method.Module, "IgnoreQueryFilters"))
                    {
                        var effectiveType = type.IsNested ? type.DeclaringType! : type;
                        var callerTypeName = effectiveType.FullName ?? effectiveType.Name;

                        if (!allowedCallers.Contains(callerTypeName))
                        {
                            violations.Add(
                                $"Unauthorized call to 'IgnoreQueryFilters' detected in '{callerTypeName}.{method.Name}'. " +
                                "Tenant query filters may only be bypassed in approved administrative audit handlers.");
                        }
                    }
                }
            }
        }

        return violations;
    }

    internal static List<string> FindRule8Violations(
        IEnumerable<Assembly> assemblies,
        ISet<string> allowedCallers)
    {
        var violations = new List<string>();
        var targetType = typeof(TunisiaEInvoicing.Infrastructure.Shared.BackgroundTenantContext);

        foreach (var assembly in assemblies)
        {
            foreach (var type in assembly.GetTypes())
            {
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    var body = method.GetMethodBody();
                    if (body is null) continue;

                    var il = body.GetILAsByteArray();
                    if (il is null) continue;

                    if (CallsMethodOnDeclaringType(il, method.Module, targetType, "SetTenant"))
                    {
                        var effectiveType = type.IsNested ? type.DeclaringType! : type;
                        var callerTypeName = effectiveType.FullName ?? effectiveType.Name;

                        if (!allowedCallers.Contains(callerTypeName))
                        {
                            violations.Add(
                                $"Unauthorized call to 'BackgroundTenantContext.SetTenant' detected in '{callerTypeName}.{method.Name}'. " +
                                "Background tenant overrides may only be invoked from approved worker classes (Rule 8).");
                        }
                    }
                }
            }
        }

        return violations;
    }

    internal static bool CallsMethodNamed(byte[] il, Module module, string targetMethodName)
        => CallsMethodOnDeclaringType(il, module, declaringType: null, targetMethodName);

    internal static bool CallsMethodOnDeclaringType(
        byte[] il,
        Module module,
        Type? declaringType,
        string targetMethodName)
    {
        for (var i = 0; i < il.Length - 4; i++)
        {
            var op = il[i];
            if (op == 0x28 || op == 0x6f) // call or callvirt
            {
                var token = BitConverter.ToInt32(il, i + 1);
                try
                {
                    var resolved = module.ResolveMethod(token);
                    if (resolved is not null &&
                        resolved.Name.Equals(targetMethodName, StringComparison.Ordinal) &&
                        (declaringType is null || resolved.DeclaringType == declaringType))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore unresolvable metadata tokens
                }
            }
        }
        return false;
    }
}

// Test-only types used to exercise rule violations in proof tests
public sealed class DeliberatelyPublicTestClass
{
}

internal sealed class ViolatingQueryFiltersCaller
{
    public static void BadMethod()
    {
        TestQueryFilterExtensions.IgnoreQueryFilters();
    }
}

internal static class TestQueryFilterExtensions
{
    public static void IgnoreQueryFilters()
    {
    }
}

internal sealed class ViolatingSetTenantCaller
{
    public static void BadMethod()
    {
        var ctx = new TunisiaEInvoicing.Infrastructure.Shared.BackgroundTenantContext();
        ctx.SetTenant(TunisiaEInvoicing.Infrastructure.Shared.TenantId.New());
    }
}
