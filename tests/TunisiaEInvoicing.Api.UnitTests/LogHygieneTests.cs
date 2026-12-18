namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using Xunit;

public sealed class LogHygieneTests
{
    private sealed class InMemoryLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            Events.Add(logEvent);
        }
    }

    [Fact]
    public async Task Logging_DoesNotExposePasswords_Tokens_OrAuthorizationHeaders()
    {
        var sink = new InMemoryLogSink();
        const string secretPassword = "SuperSecretPassword#2026!";

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<IAuthenticationService, StubAuthServiceForLogTest>();
            });
        });

        var client = factory.CreateClient();

        // 1. Perform login request containing the raw secret password
        var loginPayload = new LoginRequest("audit-user@example.com", secretPassword);
        var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", loginPayload);
        Assert.True(loginResponse.IsSuccessStatusCode);

        var loginResult = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(loginResult);
        var rawJwtToken = loginResult.AccessToken;
        Assert.False(string.IsNullOrWhiteSpace(rawJwtToken));

        // 2. Perform authenticated request containing the Authorization header
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawJwtToken);
        var meResponse = await client.GetAsync("/api/v1/auth/me");
        Assert.True(meResponse.IsSuccessStatusCode);

        // 3. Ensure Serilog captured both request logs (non-vacuous check)
        Assert.NotEmpty(sink.Events);
        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/auth/login", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/auth/me", StringComparison.Ordinal));

        // 4. Inspect Serilog captured log events for sensitive data leaks
        foreach (var logEvent in sink.Events)
        {
            var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);

            Assert.DoesNotContain(secretPassword, message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(rawJwtToken, message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain($"Bearer {rawJwtToken}", message, StringComparison.OrdinalIgnoreCase);

            CheckProperties(logEvent.Properties, secretPassword, rawJwtToken);
        }
    }

    [Fact]
    public async Task InvoiceEndpoints_DoNotLogCustomerNames_Matricules_Addresses_OrLineDescriptions()
    {
        var sink = new InMemoryLogSink();
        const string markerCustomer = "MARKER-CUSTOMER-NAME-9988";
        const string markerAddress = "MARKER-STREET-ADDRESS-7766";
        const string markerCustomerMf = "7654321/B/B/M/000";
        const string markerLineDesc = "MARKER-COMMERCIAL-LINE-5544";
        const string idempotencyKey = "log-hygiene-idempotency-key-01";

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<IInvoiceApplicationService, StubInvoiceServiceForLogTest>();
                services.AddScoped<IIssueInvoiceService, StubIssueServiceForLogTest>();
            });
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "log-hygiene@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var draftBody = new
        {
            issueDate = "2026-05-15",
            customer = new
            {
                name = markerCustomer,
                address = markerAddress,
                matriculeFiscal = markerCustomerMf
            },
            lines = new[]
            {
                new
                {
                    description = markerLineDesc,
                    quantity = 2m,
                    unitPriceExclTax = 100m,
                    vatRate = 0.19m
                }
            }
        };

        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(draftBody)
        };
        createReq.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        var createResp = await client.SendAsync(createReq);
        Assert.Equal(System.Net.HttpStatusCode.Created, createResp.StatusCode);

        var createdEtag = createResp.Headers.ETag!.ToString();
        using var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{Guid.NewGuid()}")
        {
            Content = JsonContent.Create(draftBody)
        };
        putReq.Headers.TryAddWithoutValidation("If-Match", createdEtag);
        var putResp = await client.SendAsync(putReq);
        Assert.True(putResp.IsSuccessStatusCode);

        var issueResp = await client.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/issue", null);
        Assert.True(issueResp.IsSuccessStatusCode);

        var cnResp = await client.PostAsJsonAsync(
            $"/api/v1/invoices/{Guid.NewGuid()}/credit-notes",
            new
            {
                issueDate = "2026-05-16",
                lines = new[]
                {
                    new { description = markerLineDesc, quantity = 1m, unitPriceExclTax = 50m, vatRate = 0.19m }
                }
            });
        Assert.Equal(System.Net.HttpStatusCode.Created, cnResp.StatusCode);

        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/invoices", StringComparison.Ordinal));
        // Idempotency key may be logged cleanly without leaking any request body data
        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains(idempotencyKey, StringComparison.Ordinal));

        string[] forbiddenMarkers =
        [
            markerCustomer,
            markerAddress,
            markerCustomerMf,
            markerLineDesc,
            adminToken
        ];

        foreach (var logEvent in sink.Events)
        {
            var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            foreach (var marker in forbiddenMarkers)
            {
                Assert.DoesNotContain(marker, message, StringComparison.OrdinalIgnoreCase);
                foreach (var prop in logEvent.Properties.Values)
                {
                    Assert.DoesNotContain(marker, prop.ToString(), StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public async Task GetInvoicesAndAuditEndpoints_WithQueryStringFilters_DoNotLeakQueryMarkersIntoAnyLogSink()
    {
        var sink = new InMemoryLogSink();
        const string markerCustomerFilter = "MARKER-QS-CUST-7744";
        const string markerEntityIdFilter = "MARKER-QS-ENTITY-8855";
        const string markerDateFrom = "2026-05-13";
        const string markerDateTo = "2026-05-14";
        const string markerTsFrom = "2026-05-13T11:22:33Z";
        const string markerTsTo = "2026-05-14T22:11:00Z";

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<IInvoiceApplicationService, StubInvoiceServiceForLogTest>();
                services.AddScoped<IIssueInvoiceService, StubIssueServiceForLogTest>();
                services.AddScoped<IAuditLogQueryService, StubAuditQueryServiceForLogTest>();
            });
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "qs-hygiene@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var invoicesResp = await client.GetAsync(
            $"/api/v1/invoices?customerName={Uri.EscapeDataString(markerCustomerFilter)}&issueDateFrom={markerDateFrom}&issueDateTo={markerDateTo}");
        Assert.Equal(System.Net.HttpStatusCode.OK, invoicesResp.StatusCode);

        var auditResp = await client.GetAsync(
            $"/api/v1/audit?entityType=Invoice&entityId={Uri.EscapeDataString(markerEntityIdFilter)}&from={Uri.EscapeDataString(markerTsFrom)}&to={Uri.EscapeDataString(markerTsTo)}");
        Assert.Equal(System.Net.HttpStatusCode.OK, auditResp.StatusCode);

        // 1. Assert no query-string filter marker appears in any captured log message or property
        Assert.NotEmpty(sink.Events);

        string[] forbiddenMarkers =
        [
            markerCustomerFilter,
            markerEntityIdFilter,
            markerDateFrom,
            markerDateTo,
            markerTsFrom,
            markerTsTo,
            adminToken
        ];

        foreach (var logEvent in sink.Events)
        {
            var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            foreach (var marker in forbiddenMarkers)
            {
                Assert.DoesNotContain(marker, message, StringComparison.OrdinalIgnoreCase);
                foreach (var prop in logEvent.Properties.Values)
                {
                    Assert.DoesNotContain(marker, prop.ToString(), StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // 2. Keep Serilog request logging active without query strings (non-vacuity)
        Assert.Contains(
            sink.Events,
            e => e.MessageTemplate.Text.Contains("HTTP {RequestMethod} {RequestPath} responded", StringComparison.Ordinal)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/invoices", StringComparison.Ordinal));
        Assert.Contains(
            sink.Events,
            e => e.MessageTemplate.Text.Contains("HTTP {RequestMethod} {RequestPath} responded", StringComparison.Ordinal)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/audit", StringComparison.Ordinal));
    }

    [Fact]
    public void SigningWorkflow_WithPfxPasswordAndSensitiveMarkers_DoesNotLeakSecretOrXmlOrPiiToLogs()
    {
        var sink = new InMemoryLogSink();
        var tenantId = Guid.NewGuid();
        const string markerPassword = "SecretPfxPassword!LogHygiene#2026";
        const string markerCustomer = "MARKER-SIGN-LOG-CUST-7711";
        const string markerSupplier = "MARKER-SIGN-LOG-SUPP-8822";
        const string markerLineDesc = "MARKER-SIGN-LOG-LINE-9933";
        const string markerCustomerMf = "7654321/B/B/M/000";
        const string markerSupplierMf = "1234567/A/A/M/000";

        var tempDir = Path.Combine(Path.GetTempPath(), $"sign-log-hygiene-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var pfxPath = Path.Combine(tempDir, "marker-secret-cert-path-4455.pfx");

        try
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                $"CN={markerSupplier}",
                rsa,
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
                System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature,
                critical: true));
            var now = DateTimeOffset.UtcNow;
            using var created = req.CreateSelfSigned(now.AddHours(-1), now.AddDays(30));
            File.WriteAllBytes(pfxPath, created.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, markerPassword));

            var envVarName = $"TEST_PFX_PW_{Guid.NewGuid():N}";
            Environment.SetEnvironmentVariable(envVarName, markerPassword);

            try
            {
                using var factory = ApiUnitTestFactory.Create(builder =>
                {
                    builder.UseEnvironment("Production");
                    using var jwtRsa = System.Security.Cryptography.RSA.Create(2048);
                    builder.UseSetting("Identity:Jwt:PrivateKeyPem", jwtRsa.ExportRSAPrivateKeyPem());
                    builder.UseSetting($"Signing:Keys:{tenantId:D}:PfxPath", pfxPath);
                    builder.UseSetting($"Signing:Keys:{tenantId:D}:PfxPasswordEnvironmentVariable", envVarName);
                    builder.UseSetting($"Signing:Keys:{tenantId:D}:SignerKind", "Issuer");
                    builder.ConfigureServices(services =>
                    {
                        services.AddSingleton<ILogEventSink>(sink);
                    });
                });

                using var scope = factory.Services.CreateScope();
                var keyProvider = scope.ServiceProvider.GetRequiredService<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.ISigningKeyProvider>();
                var serializer = scope.ServiceProvider.GetRequiredService<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.ITeifXmlSerializer>();
                var validator = scope.ServiceProvider.GetRequiredService<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.ITeifSchemaValidator>();
                var signer = scope.ServiceProvider.GetRequiredService<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.IInvoiceSigner>();
                var verifier = scope.ServiceProvider.GetRequiredService<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.IInvoiceSignatureVerifier>();
                var appLogger = scope.ServiceProvider.GetRequiredService<Serilog.ILogger>();

                var model = new TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.TeifInvoiceModel(
                    "FAC-2026-000555",
                    TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.TeifDocumentKind.Invoice,
                    new DateOnly(2026, 7, 15),
                    null,
                    "TND",
                    new TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.TeifSupplierModel(markerSupplierMf, markerSupplier, "Tunis"),
                    new TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.TeifCustomerModel(markerCustomer, "Sfax", markerCustomerMf),
                    [new TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.TeifInvoiceLineModel(markerLineDesc, 1m, 100m, 0.19m, 100m, 19m)],
                    [new TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.TeifVatSummaryModel(0.19m, 100m, 19m)],
                    new TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.TeifInvoiceTotalsModel(100m, 19m, 1m, 120m),
                    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                    "V2");

                var unsigned = serializer.Serialize(model);
                Assert.True(validator.Validate(unsigned).IsValid);

                using var material = keyProvider.GetSigningKey(tenantId);
                var signed = signer.Sign(unsigned, material);
                var verified = verifier.Verify(signed, material.CertificateThumbprint);
                Assert.True(verified.IsValid);

                // Exercise logging path with safe metadata and verify SensitiveDataEnricher handles key fields too
                appLogger.Information(
                    "Signing check complete for {TenantId} with {SignerKind} {Thumbprint} {@Material}",
                    tenantId,
                    material.SignerKind,
                    material.CertificateThumbprint,
                    material);

                // Also trigger unavailable-key exception to confirm failure logs/messages stay clean
                Assert.Throws<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.SigningKeyUnavailableException>(
                    () => keyProvider.GetSigningKey(Guid.NewGuid()));

                var certRawB64Prefix = Convert.ToBase64String(created.RawData)[..24];
                string[] forbiddenMarkers =
                [
                    pfxPath,
                    "marker-secret-cert-path-4455.pfx",
                    markerPassword,
                    certRawB64Prefix,
                    "-----BEGIN",
                    "PRIVATE KEY",
                    "<PlaceholderTeifInvoice",
                    "<Signature",
                    "<SignedInfo",
                    markerCustomer,
                    markerSupplier,
                    markerLineDesc,
                    markerCustomerMf,
                    markerSupplierMf
                ];

                Assert.NotEmpty(sink.Events);
                foreach (var logEvent in sink.Events)
                {
                    var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
                    foreach (var marker in forbiddenMarkers)
                    {
                        Assert.DoesNotContain(marker, message, StringComparison.OrdinalIgnoreCase);
                        foreach (var prop in logEvent.Properties.Values)
                        {
                            Assert.DoesNotContain(marker, prop.ToString(), StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(envVarName, null);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SignAndDownloadEndpoints_DoNotLogXmlBody_CustomerPii_PfxPath_Password_PemMarkers_OrJwtToken()
    {
        var sink = new InMemoryLogSink();
        const string markerCustomer = "MARKER-HTTP-SIGN-CUST-4411";
        const string markerCustomerMf = "7654321/B/B/M/000";
        const string markerPfxPath = @"C:\secrets\marker-http-sign-9922.pfx";
        const string markerPassword = "SecretHttpSignPassword!#2026";
        var xmlBody = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\"><customer><name>{markerCustomer}</name><matriculeFiscal>{markerCustomerMf}</matriculeFiscal></customer><Signature xmlns=\"http://www.w3.org/2000/09/xmldsig#\" /></PlaceholderTeifInvoice>";
        var signedBytes = Encoding.UTF8.GetBytes(xmlBody);
        var invoiceId = Guid.NewGuid();
        var shouldThrowKeyUnavailable = false;

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<IInvoiceApplicationService>(_ => new StubInvoiceServiceForSignLogTest(signedBytes));
                services.AddScoped<ISignInvoiceService>(_ => new StubSignServiceForLogTest(
                    () =>
                    {
                        if (shouldThrowKeyUnavailable)
                        {
                            throw new SigningKeyUnavailableException(
                                $"Missing PFX at '{markerPfxPath}' password '{markerPassword}' -----BEGIN PRIVATE KEY-----");
                        }

                        return new SignInvoiceResult(
                            invoiceId,
                            DateTimeOffset.UtcNow,
                            "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
                            "Issuer");
                    }));
            });
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "sign-log-hygiene@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var signResp = await client.PostAsync($"/api/v1/invoices/{invoiceId}/sign", null);
        Assert.Equal(System.Net.HttpStatusCode.OK, signResp.StatusCode);

        var downloadResp = await client.GetAsync($"/api/v1/invoices/{invoiceId}/signed-document");
        Assert.Equal(System.Net.HttpStatusCode.OK, downloadResp.StatusCode);

        shouldThrowKeyUnavailable = true;
        var unavailableResp = await client.PostAsync($"/api/v1/invoices/{invoiceId}/sign", null);
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, unavailableResp.StatusCode);

        string[] forbiddenMarkers =
        [
            "<PlaceholderTeifInvoice",
            markerCustomer,
            markerCustomerMf,
            markerPfxPath,
            markerPassword,
            "-----BEGIN",
            adminToken
        ];

        Assert.NotEmpty(sink.Events);
        foreach (var logEvent in sink.Events)
        {
            var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            foreach (var marker in forbiddenMarkers)
            {
                Assert.DoesNotContain(marker, message, StringComparison.OrdinalIgnoreCase);
                foreach (var prop in logEvent.Properties.Values)
                {
                    Assert.DoesNotContain(marker, prop.ToString(), StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    private sealed class StubSignServiceForLogTest(Func<SignInvoiceResult> handler) : ISignInvoiceService
    {
        public Task<SignInvoiceResult> SignAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult(handler());
    }

    private sealed class StubInvoiceServiceForSignLogTest(byte[] signedBytes) : IInvoiceApplicationService
    {
        private static InvoiceDetailContractDto MakeSignedDto(Guid id) => new(
            id,
            "Invoice",
            "Signed",
            "FAC-2026-000001",
            null,
            new DateOnly(2026, 5, 15),
            DateTimeOffset.UtcNow,
            "1234567/A/A/M/000",
            new InvoiceCustomerContractDto("C", "A", null),
            [new InvoiceLineContractDto(Guid.NewGuid(), "D", 1m, 100m, 0.19m, 100m, 19m)],
            new InvoiceTotalsContractDto([new InvoiceVatSummaryContractDto(0.19m, 100m, 19m)], 100m, 19m, 1m, 120m),
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            2u,
            SignedAt: DateTimeOffset.UtcNow);

        public Task<IdempotentCreateResult> CreateDraftAsync(CreateDraftInvoiceCommand command, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<InvoiceDetailContractDto?> GetByIdAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<InvoiceDetailContractDto?>(MakeSignedDto(invoiceId));

        public Task<SignedDocumentDownloadContractDto?> GetSignedDocumentAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<SignedDocumentDownloadContractDto?>(new SignedDocumentDownloadContractDto("FAC-2026-000001", signedBytes));

        public Task<InvoicePageContractDto> ListAsync(InvoiceListQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new InvoicePageContractDto([], 1, 20, 0));

        public Task<InvoiceDetailContractDto?> ReplaceDraftAsync(ReplaceDraftInvoiceCommand command, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IdempotentCreateResult?> CreateCreditNoteDraftAsync(CreateCreditNoteDraftCommand command, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    private sealed class StubInvoiceServiceForLogTest : IInvoiceApplicationService
    {
        private static InvoiceDetailContractDto MakeDto(Guid id, string kind = "Invoice", string status = "Draft") => new(
            id,
            kind,
            status,
            status == "Issued" ? "FAC-2026-000001" : null,
            kind == "CreditNote" ? "FAC-2026-000001" : null,
            new DateOnly(2026, 5, 15),
            status == "Issued" ? DateTimeOffset.UtcNow : null,
            "1234567/A/A/M/000",
            new InvoiceCustomerContractDto("C", "A", null),
            [new InvoiceLineContractDto(Guid.NewGuid(), "D", 1m, 100m, 0.19m, 100m, 19m)],
            new InvoiceTotalsContractDto([new InvoiceVatSummaryContractDto(0.19m, 100m, 19m)], 100m, 19m, 1m, 120m),
            null,
            1u);

        public Task<IdempotentCreateResult> CreateDraftAsync(CreateDraftInvoiceCommand command, CancellationToken cancellationToken = default)
            => Task.FromResult(new IdempotentCreateResult(MakeDto(Guid.NewGuid()), 201, false));

        public Task<InvoiceDetailContractDto?> GetByIdAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<InvoiceDetailContractDto?>(MakeDto(invoiceId, status: "Issued"));

        public Task<SignedDocumentDownloadContractDto?> GetSignedDocumentAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<SignedDocumentDownloadContractDto?>(null);

        public Task<InvoicePageContractDto> ListAsync(InvoiceListQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new InvoicePageContractDto([], 1, 20, 0));

        public Task<InvoiceDetailContractDto?> ReplaceDraftAsync(ReplaceDraftInvoiceCommand command, CancellationToken cancellationToken = default)
            => Task.FromResult<InvoiceDetailContractDto?>(MakeDto(command.InvoiceId));

        public Task<IdempotentCreateResult?> CreateCreditNoteDraftAsync(CreateCreditNoteDraftCommand command, CancellationToken cancellationToken = default)
            => Task.FromResult<IdempotentCreateResult?>(new IdempotentCreateResult(MakeDto(Guid.NewGuid(), kind: "CreditNote"), 201, false));
    }

    private sealed class StubIssueServiceForLogTest : IIssueInvoiceService
    {
        public Task<IssueInvoiceResult> IssueInvoiceAsync(IssueInvoiceCommand command, CancellationToken cancellationToken = default)
            => Task.FromResult(new IssueInvoiceResult(true, "FAC-2026-000001", null));
    }

    private sealed class StubAuditQueryServiceForLogTest : IAuditLogQueryService
    {
        public Task<AuditLogPage> QueryAsync(AuditLogQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new AuditLogPage([], 1, 20, 0));
    }

    private static void CheckProperties(
        IReadOnlyDictionary<string, LogEventPropertyValue> properties,
        string secretPassword,
        string rawJwtToken)
    {
        foreach (var (key, value) in properties)
        {
            var valueStr = value.ToString();

            Assert.DoesNotContain(secretPassword, valueStr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(rawJwtToken, valueStr, StringComparison.OrdinalIgnoreCase);

            if (string.Equals(key, "Password", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Token", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "AccessToken", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains("***REDACTED***", valueStr, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private sealed class StubAuthServiceForLogTest : IAuthenticationService
    {
        private readonly ITokenService _tokenService;

        public StubAuthServiceForLogTest(ITokenService tokenService)
        {
            _tokenService = tokenService;
        }

        public Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default)
        {
            var user = new UserDto(
                Id: Guid.NewGuid(),
                TenantId: Guid.NewGuid(),
                Email: command.Email,
                Role: UserRole.Admin,
                IsActive: true,
                CreatedAt: DateTimeOffset.UtcNow);

            var token = _tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);

            return Task.FromResult(new LoginResult(
                IsSuccess: true,
                AccessToken: token,
                ExpiresIn: _tokenService.ExpirationSeconds,
                User: user,
                Error: null));
        }
    }

    [Fact]
    public async Task MockTtnGateway_DoesNotLogApiKeys_XmlBodies_OrReceipts()
    {
        var sink = new InMemoryLogSink();
        const string envVarName = "LOG_HYGIENE_MOCK_TTN_API_KEY";
        const string secretApiKey = "mock-ttn-secret-api-key-998877";
        const string markerCustomer = "MARKER-MOCK-TTN-CUSTOMER-SECRET";
        const string markerMf = "7776665/C/C/M/000";

        Environment.SetEnvironmentVariable(envVarName, secretApiKey);
        try
        {
            using var factory = ApiUnitTestFactory.CreateMockTtnGateway(builder =>
            {
                builder.UseSetting("MockTtn:Auth:ApiKeyEnvironmentVariable", envVarName);
                builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(sink));
            });

            var client = factory.CreateClient();
            var xml = Encoding.UTF8.GetBytes($"""
                <?xml version="1.0" encoding="utf-8"?>
                <PlaceholderTeifInvoice xmlns="urn:example:einvoicing:placeholder:v0">
                  <documentHeader>
                    <number>FAC-2026-000777</number>
                    <kind>Invoice</kind>
                    <issueDate>2026-12-04</issueDate>
                    <currency>TND</currency>
                  </documentHeader>
                  <supplier>
                    <matriculeFiscal>{markerMf}</matriculeFiscal>
                  </supplier>
                  <customer>
                    <name>{markerCustomer}</name>
                    <address>Secret Street</address>
                  </customer>
                </PlaceholderTeifInvoice>
                """);

            using var req = new HttpRequestMessage(HttpMethod.Post, "/mock-ttn/v0/invoices")
            {
                Content = new ByteArrayContent(xml)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
            req.Headers.TryAddWithoutValidation("X-Mock-Ttn-Api-Key", secretApiKey);
            req.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));

            var resp = await client.SendAsync(req);
            resp.EnsureSuccessStatusCode();

            var json = await resp.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            var receipt = json.GetProperty("receipt").GetString()!;

            // Non-vacuous check: ensure gateway logged the outcome
            Assert.NotEmpty(sink.Events);
            Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("Mock TTN gateway", StringComparison.Ordinal));

            foreach (var logEvent in sink.Events)
            {
                var rendered = logEvent.RenderMessage(CultureInfo.InvariantCulture);
                Assert.DoesNotContain(secretApiKey, rendered, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(markerCustomer, rendered, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(markerMf, rendered, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("<PlaceholderTeifInvoice", rendered, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(receipt, rendered, StringComparison.Ordinal);

                foreach (var (_, propValue) in logEvent.Properties)
                {
                    var propStr = propValue.ToString();
                    Assert.DoesNotContain(secretApiKey, propStr, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(markerCustomer, propStr, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(markerMf, propStr, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(receipt, propStr, StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVarName, null);
        }
    }

    [Fact]
    public async Task SubmissionHttpEndpoints_DoNotLogReceipts_XmlBytes_OrInternalExceptions()
    {
        var sink = new InMemoryLogSink();
        var invoiceId = Guid.NewGuid();
        var submissionId = Guid.NewGuid();
        const string markerReceipt = "eyJhbGciOiJSUzI1NiJ9.eyJNT0NLIjoiU0VDUkVUX1JFQ0VJUFRfOTk4OCJ9.MOCKSIG9988";
        const string markerXml = "<PlaceholderTeifInvoice>SECRET_XML_9988</PlaceholderTeifInvoice>";
        const string markerExceptionMessage = "SENSITIVE_DB_CONN_STRING_OR_KEY_9988";

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<ISubmissionService>(_ => new StubSubmissionServiceForLogTest(submissionId, invoiceId, markerExceptionMessage));
                services.AddScoped<IInvoiceSubmissionStateService>(_ => new StubReceiptStateServiceForLogTest(markerReceipt, markerXml));
                services.AddScoped<IInvoiceApplicationService>(_ => new StubInvoiceServiceForSignLogTest(Encoding.UTF8.GetBytes(markerXml)));
            });
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "submit-log@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var submitResp = await client.PostAsync($"/api/v1/invoices/{invoiceId}/submit", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, submitResp.StatusCode);

        var statusResp = await client.GetAsync($"/api/v1/invoices/{invoiceId}/submission");
        Assert.Equal(System.Net.HttpStatusCode.OK, statusResp.StatusCode);

        var receiptResp = await client.GetAsync($"/api/v1/invoices/{invoiceId}/registration-receipt");
        Assert.Equal(System.Net.HttpStatusCode.OK, receiptResp.StatusCode);

        var failedSubmitResp = await client.PostAsync($"/api/v1/invoices/{Guid.Empty}/submit", null);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, failedSubmitResp.StatusCode);

        var resubmitResp = await client.PostAsync($"/api/v1/invoices/{invoiceId}/submission/resubmit", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, resubmitResp.StatusCode);

        var failedResubmitResp = await client.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/submission/resubmit", null);
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, failedResubmitResp.StatusCode);

        Assert.NotEmpty(sink.Events);
        foreach (var logEvent in sink.Events)
        {
            var msg = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            Assert.DoesNotContain(markerReceipt, msg, StringComparison.Ordinal);
            Assert.DoesNotContain(markerXml, msg, StringComparison.Ordinal);
            Assert.DoesNotContain(markerExceptionMessage, msg, StringComparison.Ordinal);
            Assert.DoesNotContain(adminToken, msg, StringComparison.Ordinal);

            foreach (var prop in logEvent.Properties.Values)
            {
                var propStr = prop.ToString();
                Assert.DoesNotContain(markerReceipt, propStr, StringComparison.Ordinal);
                Assert.DoesNotContain(markerXml, propStr, StringComparison.Ordinal);
                Assert.DoesNotContain(markerExceptionMessage, propStr, StringComparison.Ordinal);
                Assert.DoesNotContain(adminToken, propStr, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task PdfEndpoint_DoesNotLogCustomerPiiPdfPayloadOrInternalExceptionDetails()
    {
        var sink = new InMemoryLogSink();
        const string markerPdfBody = "%PDF-1.7-SENSITIVE-QR-AND-CUSTOMER-PII";
        const string markerExceptionMessage = "INTERNAL_QUESTPDF_SECRET_DO_NOT_LOG_9876";
        var okInvoiceId = Guid.NewGuid();
        var failInvoiceId = Guid.NewGuid();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<IInvoicePdfService>(_ => new StubPdfServiceForLogTest(okInvoiceId, markerPdfBody, markerExceptionMessage));
            });
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "pdf-log@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var okResp = await client.GetAsync($"/api/v1/invoices/{okInvoiceId}/pdf");
        Assert.Equal(System.Net.HttpStatusCode.OK, okResp.StatusCode);

        var errResp = await client.GetAsync($"/api/v1/invoices/{failInvoiceId}/pdf");
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, errResp.StatusCode);

        Assert.NotEmpty(sink.Events);
        foreach (var logEvent in sink.Events)
        {
            var msg = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            Assert.DoesNotContain(markerPdfBody, msg, StringComparison.Ordinal);
            Assert.DoesNotContain(markerExceptionMessage, msg, StringComparison.Ordinal);
            Assert.DoesNotContain(adminToken, msg, StringComparison.Ordinal);

            foreach (var prop in logEvent.Properties.Values)
            {
                var propStr = prop.ToString();
                Assert.DoesNotContain(markerPdfBody, propStr, StringComparison.Ordinal);
                Assert.DoesNotContain(markerExceptionMessage, propStr, StringComparison.Ordinal);
                Assert.DoesNotContain(adminToken, propStr, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task AuditVerifyEndpoint_DoesNotLogTokensOrHeadHashesOrExceptionDetails()
    {
        var sink = new InMemoryLogSink();
        const string markerHeadHash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
        const string markerExceptionMessage = "INTERNAL_AUDIT_VERIFY_SECRET_7766";
        var throwMode = false;

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<IAuditChainVerificationService>(_ => new StubAuditVerifyForLogTest(
                    () => throwMode,
                    markerHeadHash,
                    markerExceptionMessage));
            });
        });

        string auditorToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var auditor = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "audit-verify@tenant.tn", UserRole.Auditor, true, DateTimeOffset.UtcNow);
            auditorToken = tokenService.GenerateAccessToken(auditor, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auditorToken);

        var okResp = await client.GetAsync("/api/v1/audit/verify");
        Assert.Equal(System.Net.HttpStatusCode.OK, okResp.StatusCode);

        throwMode = true;
        var errResp = await client.GetAsync("/api/v1/audit/verify");
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, errResp.StatusCode);

        Assert.NotEmpty(sink.Events);
        foreach (var logEvent in sink.Events)
        {
            var msg = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            Assert.DoesNotContain(markerHeadHash, msg, StringComparison.Ordinal);
            Assert.DoesNotContain(markerExceptionMessage, msg, StringComparison.Ordinal);
            Assert.DoesNotContain(auditorToken, msg, StringComparison.Ordinal);

            foreach (var prop in logEvent.Properties.Values)
            {
                var propStr = prop.ToString();
                Assert.DoesNotContain(markerHeadHash, propStr, StringComparison.Ordinal);
                Assert.DoesNotContain(markerExceptionMessage, propStr, StringComparison.Ordinal);
                Assert.DoesNotContain(auditorToken, propStr, StringComparison.Ordinal);
            }
        }
    }

    private sealed class StubAuditVerifyForLogTest(Func<bool> shouldThrow, string headHash, string errorMarker) : IAuditChainVerificationService
    {
        public Task<AuditChainVerificationResult> VerifyCurrentTenantAsync(CancellationToken cancellationToken = default)
        {
            if (shouldThrow())
            {
                throw new InvalidOperationException(errorMarker);
            }

            return Task.FromResult(new AuditChainVerificationResult(
                Guid.NewGuid(),
                true,
                2,
                1,
                2,
                headHash,
                null,
                null));
        }
    }

    private sealed class StubPdfServiceForLogTest(Guid okInvoiceId, string markerPdfBody, string markerExceptionMessage) : IInvoicePdfService
    {
        public Task<GeneratedInvoicePdfDto?> GenerateInvoicePdfAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        {
            if (invoiceId != okInvoiceId)
            {
                throw new InvoicePdfGenerationException(markerExceptionMessage);
            }

            return Task.FromResult<GeneratedInvoicePdfDto?>(new GeneratedInvoicePdfDto(
                "FAC-2026-000001",
                "FAC-2026-000001.pdf",
                Encoding.UTF8.GetBytes(markerPdfBody)));
        }
    }

    private sealed class StubSubmissionServiceForLogTest(Guid submissionId, Guid expectedInvoiceId, string markerExceptionMessage) : ISubmissionService
    {
        public Task<SubmissionEnqueueResultDto> EnqueueAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        {
            if (invoiceId != expectedInvoiceId)
            {
                throw new InvalidOperationException(markerExceptionMessage);
            }

            return Task.FromResult(new SubmissionEnqueueResultDto(submissionId, invoiceId, "Pending", DateTimeOffset.UtcNow));
        }

        public Task<SubmissionResubmitResultDto> ResubmitAsync(Guid invoiceId, Guid actorUserId, CancellationToken cancellationToken = default)
        {
            if (invoiceId != expectedInvoiceId)
            {
                throw new InvalidOperationException(markerExceptionMessage);
            }

            return Task.FromResult(new SubmissionResubmitResultDto(submissionId, invoiceId, "Pending", 1, DateTimeOffset.UtcNow, actorUserId));
        }

        public Task<SubmissionStatusDto?> GetStatusAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<SubmissionStatusDto?>(new SubmissionStatusDto(
                submissionId,
                invoiceId,
                "Succeeded",
                1,
                null,
                null,
                null,
                DateTimeOffset.UtcNow.AddSeconds(-5),
                DateTimeOffset.UtcNow));
    }

    private sealed class StubReceiptStateServiceForLogTest(string markerReceipt, string markerXml) : IInvoiceSubmissionStateService
    {
        public Task<SignedInvoiceSubmissionDocumentDto?> GetSignedDocumentForSubmissionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<SignedInvoiceSubmissionDocumentDto?>(new SignedInvoiceSubmissionDocumentDto(
                invoiceId, "Submitted", "FAC-2026-000001", Encoding.UTF8.GetBytes(markerXml), DateTimeOffset.UtcNow, new string('a', 64), "Issuer"));

        public Task<string?> GetInvoiceStatusAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("Submitted");

        public Task MarkSubmittedAsync(Guid invoiceId, DateTimeOffset submittedAt, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkRegisteredAsync(RegisterInvoiceReceiptCommand command, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkRejectedAsync(RejectInvoiceSubmissionCommand command, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<InvoiceSubmissionProjectionDto?> GetSubmissionProjectionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<InvoiceSubmissionProjectionDto?>(new InvoiceSubmissionProjectionDto("MOCK-0123456789ABCDEF", DateTimeOffset.UtcNow, null));

        public Task<InvoiceRegistrationReceiptDto?> GetRegistrationReceiptAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<InvoiceRegistrationReceiptDto?>(new InvoiceRegistrationReceiptDto("MOCK-0123456789ABCDEF", DateTimeOffset.UtcNow, new string('b', 64), "k1", markerReceipt));
    }
}
