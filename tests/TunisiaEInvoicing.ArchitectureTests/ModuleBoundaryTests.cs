namespace TunisiaEInvoicing.ArchitectureTests;

using System.Reflection;
using Xunit;

public sealed class ModuleBoundaryTests
{
    private static readonly Assembly InvoicingAssembly = typeof(Modules.Invoicing.InvoicingModuleExtensions).Assembly;
    private static readonly Assembly TaxationAssembly = typeof(Modules.Taxation.TaxationModuleExtensions).Assembly;
    private static readonly Assembly ComplianceTeifAssembly = typeof(Modules.Compliance.Teif.ComplianceTeifModuleExtensions).Assembly;
    private static readonly Assembly SubmissionAssembly = typeof(Modules.Submission.SubmissionModuleExtensions).Assembly;
    private static readonly Assembly AuditAssembly = typeof(Modules.Audit.AuditModuleExtensions).Assembly;
    private static readonly Assembly IdentityAssembly = typeof(Modules.Identity.IdentityModuleExtensions).Assembly;

    private static readonly Assembly[] ModuleAssemblies =
    [
        InvoicingAssembly,
        TaxationAssembly,
        ComplianceTeifAssembly,
        SubmissionAssembly,
        AuditAssembly,
        IdentityAssembly
    ];

    private static readonly Assembly[] ContractAssemblies =
    [
        typeof(Modules.Invoicing.Contracts.IInvoicingModule).Assembly,
        typeof(Modules.Taxation.Contracts.ITaxationModule).Assembly,
        typeof(Modules.Compliance.Teif.Contracts.IComplianceTeifModule).Assembly,
        typeof(Modules.Submission.Contracts.ISubmissionModule).Assembly,
        typeof(Modules.Audit.Contracts.IAuditModule).Assembly,
        typeof(Modules.Identity.Contracts.IIdentityModule).Assembly
    ];

    [Fact]
    public void Rule1_ModuleImplementationAssemblies_MustNotReferenceOtherModuleImplementationAssemblies()
    {
        // ADR 0001: A module implementation assembly must not reference another module's implementation assembly.
        // Referencing another module's *.Contracts assembly is explicitly allowed.
        foreach (var sourceModule in ModuleAssemblies)
        {
            var referencedAssemblyNames = sourceModule.GetReferencedAssemblies()
                .Select(a => a.Name!)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var targetModule in ModuleAssemblies)
            {
                if (sourceModule == targetModule)
                {
                    continue;
                }

                var targetImplementationName = targetModule.GetName().Name!;

                Assert.False(
                    referencedAssemblyNames.Contains(targetImplementationName),
                    $"ADR 0001 Violation: Module '{sourceModule.GetName().Name}' references module implementation '{targetImplementationName}'. " +
                    $"Modules must only communicate via '*.Contracts'.");
            }
        }
    }

    [Fact]
    public void Rule2_ContractsAssemblies_MustNotReferenceForbiddenAssemblies()
    {
        // ADR 0001: A Contracts assembly must be pure and must NOT reference:
        // - Any module implementation assembly
        // - Infrastructure.Shared
        // - Microsoft.EntityFrameworkCore*
        // - Microsoft.AspNetCore*
        foreach (var contractAssembly in ContractAssemblies)
        {
            var referencedAssemblyNames = contractAssembly.GetReferencedAssemblies()
                .Select(a => a.Name!)
                .ToHashSet(StringComparer.Ordinal);

            // (i) Must not reference any module implementation assembly
            foreach (var module in ModuleAssemblies)
            {
                var implName = module.GetName().Name!;
                Assert.False(
                    referencedAssemblyNames.Contains(implName),
                    $"ADR 0001 Violation: Contract '{contractAssembly.GetName().Name}' must not reference module implementation '{implName}'.");
            }

            // (ii) Must not reference Infrastructure.Shared
            Assert.False(
                referencedAssemblyNames.Contains("TunisiaEInvoicing.Infrastructure.Shared"),
                $"ADR 0001 Violation: Contract '{contractAssembly.GetName().Name}' must not reference 'TunisiaEInvoicing.Infrastructure.Shared'.");

            // (iii) Must not reference Microsoft.EntityFrameworkCore*
            Assert.DoesNotContain(
                referencedAssemblyNames,
                name => name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.OrdinalIgnoreCase));

            // (iv) Must not reference Microsoft.AspNetCore*
            Assert.DoesNotContain(
                referencedAssemblyNames,
                name => name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Rule3_ModuleImplementationAssemblies_MustNotReferenceApiHost()
    {
        // ADR 0001: Module implementations must not depend on the API host application.
        const string apiHostAssemblyName = "TunisiaEInvoicing.Api";

        foreach (var module in ModuleAssemblies)
        {
            var referencedAssemblyNames = module.GetReferencedAssemblies()
                .Select(a => a.Name!)
                .ToHashSet(StringComparer.Ordinal);

            Assert.False(
                referencedAssemblyNames.Contains(apiHostAssemblyName),
                $"ADR 0001 Violation: Module '{module.GetName().Name}' has an invalid dependency on the API host '{apiHostAssemblyName}'.");
        }
    }

    [Fact]
    public void Rule4_AllModuleImplementationTypes_MustBeInternalExceptModuleExtensions()
    {
        // ADR 0001: All module implementation types must be internal to protect module encapsulation.
        // Only the service registration extension class (e.g. InvoicingModuleExtensions) is allowed to be public.
        foreach (var module in ModuleAssemblies)
        {
            var exportedTypes = module.GetExportedTypes();

            foreach (var type in exportedTypes)
            {
                Assert.True(
                    type.Name.EndsWith("ModuleExtensions", StringComparison.Ordinal),
                    $"ADR 0001 Encapsulation Violation: Type '{type.FullName}' in '{module.GetName().Name}' is public. " +
                    $"All module implementation types must be internal except the '*ModuleExtensions' DI registration class.");
            }
        }
    }
}
