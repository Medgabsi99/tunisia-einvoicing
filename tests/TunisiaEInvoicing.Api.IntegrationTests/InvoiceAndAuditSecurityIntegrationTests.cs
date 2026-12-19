namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Api.Security;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using Xunit;
using Xunit.Abstractions;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class InvoiceAndAuditSecurityIntegrationTests
{
    private readonly ApiPostgresFixture _fixture;

    public InvoiceAndAuditSecurityIntegrationTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class FixedTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    private sealed class InMemoryLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed record TwoTenantUsers(
        TenantId TenantA,
        TenantId TenantB,
        string AdminAEmail,
        string AccountantAEmail,
        string AuditorAEmail,
        string AdminBEmail,
        string Password);

    private async Task<TwoTenantUsers> SeedUsersAsync(bool seedProfiles = true)
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongRoleP@ss#2026!";

        var adminA = $"adm-a-{Guid.NewGuid():N}@a.tn";
        var acctA = $"act-a-{Guid.NewGuid():N}@a.tn";
        var audA = $"aud-a-{Guid.NewGuid():N}@a.tn";
        var adminB = $"adm-b-{Guid.NewGuid():N}@b.tn";

        await using var db = _fixture.CreateIdentityContext();
        var now = DateTimeOffset.UtcNow;
        db.Users.AddRange(
            new User(Guid.NewGuid(), tenantA, adminA, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
            new User(Guid.NewGuid(), tenantA, acctA, hasher.HashPassword(null!, password), UserRole.Accountant, now, true),
            new User(Guid.NewGuid(), tenantA, audA, hasher.HashPassword(null!, password), UserRole.Auditor, now, true),
            new User(Guid.NewGuid(), tenantB, adminB, hasher.HashPassword(null!, password), UserRole.Admin, now, true));
        await db.SaveChangesAsync();

        if (seedProfiles)
        {
            await using var invDbA = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantA));
            invDbA.TenantProfiles.Add(new TenantProfile(tenantA, "Tenant A Legal SARL", "1234567/A/A/M/000", "Tunis A", now));
            await invDbA.SaveChangesAsync();

            await using var invDbB = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantB));
            invDbB.TenantProfiles.Add(new TenantProfile(tenantB, "Tenant B Legal SARL", "1234567/A/A/M/000", "Tunis B", now));
            await invDbB.SaveChangesAsync();
        }

        return new TwoTenantUsers(tenantA, tenantB, adminA, acctA, audA, adminB, password);
    }

    private WebApplicationFactory<Program> CreateApiFactory(string? privateKeyPem = null, ILogEventSink? sink = null)
    {
        return _fixture.CreateApiFactory(builder =>
        {
            if (privateKeyPem is not null)
            {
                builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
            }

            if (sink is not null)
            {
                builder.ConfigureServices(s => s.AddSingleton(sink));
            }
        });
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var login = await resp.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);
        return login.AccessToken;
    }

    private static object SampleDraftBody(
        string customerName = "Tenant Client SARL",
        string address = "Rue du Lac, Tunis",
        string description = "Consulting") => new
        {
            issueDate = "2026-05-10",
            customer = new
            {
                name = customerName,
                address,
                matriculeFiscal = "7654321/B/B/M/000"
            },
            lines = new[]
            {
                new
                {
                    description,
                    quantity = 1m,
                    unitPriceExclTax = 100m,
                    vatRate = 0.19m
                }
            }
        };

    // =========================================================================
    // Cross-Tenant Isolation Proofs (Real Postgres + Real JWTs)
    // =========================================================================

    [Fact]
    public async Task CrossTenant_TenantA_CannotReadTenantBInvoice_Returns404ProblemDetails()
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, users.AdminAEmail, users.Password));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, users.AdminBEmail, users.Password));

        var bCreated = await (await clientB.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var crossGet = await clientA.GetAsync($"/api/v1/invoices/{bCreated!.Id}");
        Assert.Equal(HttpStatusCode.NotFound, crossGet.StatusCode);
        Assert.Equal("application/problem+json", crossGet.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task CrossTenant_TenantA_CannotUpdateTenantBInvoice_Returns404AndLeavesDbUnchanged()
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, users.AdminAEmail, users.Password));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, users.AdminBEmail, users.Password));

        var bResp = await clientB.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody(customerName: "Untouched Tenant B"));
        var bEtag = bResp.Headers.ETag!.ToString();
        var bCreated = await bResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        using var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{bCreated!.Id}")
        {
            Content = JsonContent.Create(SampleDraftBody(customerName: "Hijacked By Tenant A"))
        };
        putReq.Headers.TryAddWithoutValidation("If-Match", bEtag);

        var crossPut = await clientA.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.NotFound, crossPut.StatusCode);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(users.TenantB));
        var row = await db.Invoices.AsNoTracking().FirstAsync(i => i.Id == new InvoiceId(bCreated.Id));
        Assert.Equal("Untouched Tenant B", row.Customer.Name);
    }

    [Fact]
    public async Task CrossTenant_TenantA_CannotIssueTenantBInvoice_Returns404AndConsumesNoNumber()
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, users.AdminAEmail, users.Password));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, users.AdminBEmail, users.Password));

        var bCreated = await (await clientB.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var crossIssue = await clientA.PostAsync($"/api/v1/invoices/{bCreated!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.NotFound, crossIssue.StatusCode);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(users.TenantB));
        var row = await db.Invoices.AsNoTracking().FirstAsync(i => i.Id == new InvoiceId(bCreated.Id));
        Assert.Equal(InvoiceStatus.Draft, row.Status);
        Assert.Null(row.Number);
    }

    [Fact]
    public async Task CrossTenant_TenantA_CannotCreateCreditNoteOnTenantBInvoice_Returns404ProblemDetails()
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, users.AdminAEmail, users.Password));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, users.AdminBEmail, users.Password));

        var bCreated = await (await clientB.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(HttpStatusCode.OK, (await clientB.PostAsync($"/api/v1/invoices/{bCreated!.Id}/issue", null)).StatusCode);

        var crossCn = await clientA.PostAsJsonAsync($"/api/v1/invoices/{bCreated.Id}/credit-notes", new
        {
            issueDate = "2026-05-11",
            lines = new[] { new { description = "Spoof credit", quantity = 1m, unitPriceExclTax = 10m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.NotFound, crossCn.StatusCode);
    }

    [Fact]
    public async Task CrossTenant_TenantA_CannotSeeTenantBInvoiceInListOrAuditEntries()
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, users.AdminAEmail, users.Password));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, users.AdminBEmail, users.Password));

        var bCreated = await (await clientB.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody(customerName: "Invisible Tenant B"))).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var aCreated = await (await clientA.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody(customerName: "Visible Tenant A"))).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var listA = await clientA.GetFromJsonAsync<PagedResponse<InvoiceSummaryResponse>>("/api/v1/invoices?pageSize=100");
        Assert.Contains(listA!.Items, i => i.Id == aCreated!.Id);
        Assert.DoesNotContain(listA.Items, i => i.Id == bCreated!.Id);

        var auditA = await clientA.GetFromJsonAsync<PagedResponse<AuditLogItemResponse>>("/api/v1/audit?pageSize=100");
        Assert.Contains(auditA!.Items, a => a.EntityId == aCreated!.Id.ToString());
        Assert.DoesNotContain(auditA.Items, a => a.EntityId == bCreated!.Id.ToString());
    }

    [Fact]
    public async Task CrossTenant_ConflictingTenantIdInHeaderAndQuery_IsIgnored_AndBodyTenantIdRejected400()
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, users.AdminAEmail, users.Password));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, users.AdminBEmail, users.Password));

        var bCreated = await (await clientB.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        // 1. Conflicting X-Tenant-Id header and query parameter cannot leak Tenant B's invoice
        using var spoofGetB = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/invoices/{bCreated!.Id}?tenant_id={users.TenantB.Value}");
        spoofGetB.Headers.Add("X-Tenant-Id", users.TenantB.Value.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await clientA.SendAsync(spoofGetB)).StatusCode);

        // 2. Conflicting X-Tenant-Id header and query param on POST /invoices creates strictly under Tenant A
        using var spoofPostA = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices?tenantId={users.TenantB.Value}")
        {
            Content = JsonContent.Create(SampleDraftBody(customerName: "Owned By A Despite Headers"))
        };
        spoofPostA.Headers.Add("X-Tenant-Id", users.TenantB.Value.ToString());
        var postResp = await clientA.SendAsync(spoofPostA);
        Assert.Equal(HttpStatusCode.Created, postResp.StatusCode);
        var createdUnderA = await postResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        await using var dbA = _fixture.CreateInvoicingContext(new FixedTenantContext(users.TenantA));
        Assert.NotNull(await dbA.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == new InvoiceId(createdUnderA!.Id)));

        // 3. Passing tenantId in JSON body is rejected with 400 mass-assignment error
        var bodyTenantSpoof = await clientA.PostAsync(
            "/api/v1/invoices",
            new StringContent(
                $"{{\"issueDate\":\"2026-05-10\",\"tenantId\":\"{users.TenantB.Value}\",\"customer\":{{\"name\":\"Spoof\",\"address\":\"Tunis\"}},\"lines\":[{{\"description\":\"Item\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}}]}}",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, bodyTenantSpoof.StatusCode);
    }

    [Fact]
    public async Task CrossTenant_TenantA_CannotReadOrOverwriteTenantBProfile_AndHeaderQueryBodyIgnored()
    {
        var users = await SeedUsersAsync(seedProfiles: false);
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, users.AdminAEmail, users.Password));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, users.AdminBEmail, users.Password));

        // 1. Tenant B creates its own profile
        var bPut = await clientB.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Tenant B Secret Legal",
            matriculeFiscal = "7654321/B/B/M/000",
            address = "Secret B Address"
        });
        Assert.Equal(HttpStatusCode.Created, bPut.StatusCode);

        // 2. Tenant A has no profile -> GET returns 404 (even with X-Tenant-Id header / query spoof)
        using var spoofGetA = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tenant/profile?tenant_id={users.TenantB.Value}");
        spoofGetA.Headers.Add("X-Tenant-Id", users.TenantB.Value.ToString());
        var getAResp = await clientA.SendAsync(spoofGetA);
        Assert.Equal(HttpStatusCode.NotFound, getAResp.StatusCode);

        // 3. Tenant A PUT /api/v1/tenant/profile with spoof header/query writes ONLY Tenant A; B remains unchanged
        using var spoofPutA = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/tenant/profile?tenantId={users.TenantB.Value}")
        {
            Content = JsonContent.Create(new
            {
                legalName = "Tenant A Own Legal",
                matriculeFiscal = "1234567/A/A/M/000",
                address = "Tunis A"
            })
        };
        spoofPutA.Headers.Add("X-Tenant-Id", users.TenantB.Value.ToString());
        var putAResp = await clientA.SendAsync(spoofPutA);
        Assert.Equal(HttpStatusCode.Created, putAResp.StatusCode);

        var bGetAfter = await clientB.GetFromJsonAsync<TenantProfileResponse>("/api/v1/tenant/profile");
        Assert.Equal("Tenant B Secret Legal", bGetAfter!.LegalName);
        Assert.Equal("7654321/B/B/M/000", bGetAfter.MatriculeFiscal);

        // 4. Mass assignment of tenantId in profile body rejected with 400
        var massAssignProfile = await clientA.PutAsync(
            "/api/v1/tenant/profile",
            new StringContent(
                $"{{\"tenantId\":\"{users.TenantB.Value}\",\"legalName\":\"Hijack\",\"matriculeFiscal\":\"1234567/A/A/M/000\",\"address\":\"X\"}}",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, massAssignProfile.StatusCode);

        // 5. Direct InvoicingDbContext EF Core global query filter isolates TenantProfiles without explicit WHERE
        await using var dbA = _fixture.CreateInvoicingContext(new FixedTenantContext(users.TenantA));
        var visibleProfilesForA = await dbA.TenantProfiles.ToListAsync();
        Assert.Single(visibleProfilesForA);
        Assert.Equal(users.TenantA, visibleProfilesForA[0].TenantId);
    }

    // =========================================================================
    // Full Role Matrix Across All 9 Endpoints (Invoices, Audit, Profile) + Invalid JWT Checks
    // =========================================================================

    public sealed class RoleMatrixCase : IXunitSerializable
    {
        public string Role { get; private set; } = string.Empty;
        public string Operation { get; private set; } = string.Empty;
        public string DisplayEndpoint { get; private set; } = string.Empty;
        public HttpStatusCode ExpectedStatus { get; private set; }

        public RoleMatrixCase()
        {
        }

        public RoleMatrixCase(string role, string operation, string displayEndpoint, HttpStatusCode expectedStatus)
        {
            Role = role;
            Operation = operation;
            DisplayEndpoint = displayEndpoint;
            ExpectedStatus = expectedStatus;
        }

        public void Deserialize(IXunitSerializationInfo info)
        {
            Role = info.GetValue<string>(nameof(Role));
            Operation = info.GetValue<string>(nameof(Operation));
            DisplayEndpoint = info.GetValue<string>(nameof(DisplayEndpoint));
            ExpectedStatus = (HttpStatusCode)info.GetValue<int>(nameof(ExpectedStatus));
        }

        public void Serialize(IXunitSerializationInfo info)
        {
            info.AddValue(nameof(Role), Role);
            info.AddValue(nameof(Operation), Operation);
            info.AddValue(nameof(DisplayEndpoint), DisplayEndpoint);
            info.AddValue(nameof(ExpectedStatus), (int)ExpectedStatus);
        }

        public override string ToString() => $"{Role} {DisplayEndpoint} => {(int)ExpectedStatus}";
    }

    public static IEnumerable<object[]> Adr0005RoleMatrixCases()
    {
        // Expected statuses come directly from the ADR 0005 Section 4 role permission matrix
        // (and Default-Deny fallback policy for Anonymous).
        (string Operation, string DisplayEndpoint)[] endpoints =
        [
            ("POST_INVOICE", "POST /api/v1/invoices"),
            ("GET_INVOICE", "GET /api/v1/invoices/{id}"),
            ("LIST_INVOICES", "GET /api/v1/invoices"),
            ("PUT_INVOICE", "PUT /api/v1/invoices/{id}"),
            ("ISSUE_INVOICE", "POST /api/v1/invoices/{id}/issue"),
            ("POST_CREDIT_NOTE", "POST /api/v1/invoices/{id}/credit-notes"),
            ("GET_AUDIT", "GET /api/v1/audit"),
            ("GET_PROFILE", "GET /api/v1/tenant/profile"),
            ("PUT_PROFILE", "PUT /api/v1/tenant/profile")
        ];

        Dictionary<(string Role, string Operation), HttpStatusCode> matrix = new()
        {
            // Admin
            [("Admin", "POST_INVOICE")] = HttpStatusCode.Created,
            [("Admin", "GET_INVOICE")] = HttpStatusCode.OK,
            [("Admin", "LIST_INVOICES")] = HttpStatusCode.OK,
            [("Admin", "PUT_INVOICE")] = HttpStatusCode.OK,
            [("Admin", "ISSUE_INVOICE")] = HttpStatusCode.OK,
            [("Admin", "POST_CREDIT_NOTE")] = HttpStatusCode.Created,
            [("Admin", "GET_AUDIT")] = HttpStatusCode.OK,
            [("Admin", "GET_PROFILE")] = HttpStatusCode.OK,
            [("Admin", "PUT_PROFILE")] = HttpStatusCode.OK,
            // Accountant
            [("Accountant", "POST_INVOICE")] = HttpStatusCode.Created,
            [("Accountant", "GET_INVOICE")] = HttpStatusCode.OK,
            [("Accountant", "LIST_INVOICES")] = HttpStatusCode.OK,
            [("Accountant", "PUT_INVOICE")] = HttpStatusCode.OK,
            [("Accountant", "ISSUE_INVOICE")] = HttpStatusCode.OK,
            [("Accountant", "POST_CREDIT_NOTE")] = HttpStatusCode.Created,
            [("Accountant", "GET_AUDIT")] = HttpStatusCode.Forbidden,
            [("Accountant", "GET_PROFILE")] = HttpStatusCode.OK,
            [("Accountant", "PUT_PROFILE")] = HttpStatusCode.Forbidden,
            // Auditor (read-only)
            [("Auditor", "POST_INVOICE")] = HttpStatusCode.Forbidden,
            [("Auditor", "GET_INVOICE")] = HttpStatusCode.OK,
            [("Auditor", "LIST_INVOICES")] = HttpStatusCode.OK,
            [("Auditor", "PUT_INVOICE")] = HttpStatusCode.Forbidden,
            [("Auditor", "ISSUE_INVOICE")] = HttpStatusCode.Forbidden,
            [("Auditor", "POST_CREDIT_NOTE")] = HttpStatusCode.Forbidden,
            [("Auditor", "GET_AUDIT")] = HttpStatusCode.OK,
            [("Auditor", "GET_PROFILE")] = HttpStatusCode.OK,
            [("Auditor", "PUT_PROFILE")] = HttpStatusCode.Forbidden,
            // Anonymous
            [("Anonymous", "POST_INVOICE")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "GET_INVOICE")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "LIST_INVOICES")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "PUT_INVOICE")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "ISSUE_INVOICE")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "POST_CREDIT_NOTE")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "GET_AUDIT")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "GET_PROFILE")] = HttpStatusCode.Unauthorized,
            [("Anonymous", "PUT_PROFILE")] = HttpStatusCode.Unauthorized
        };

        foreach (var role in new[] { "Admin", "Accountant", "Auditor", "Anonymous" })
        {
            foreach (var (operation, displayEndpoint) in endpoints)
            {
                yield return [new RoleMatrixCase(role, operation, displayEndpoint, matrix[(role, operation)])];
            }
        }
    }

    [Theory]
    [MemberData(nameof(Adr0005RoleMatrixCases))]
    public async Task RoleMatrix_Adr0005_EnforcesExpectedStatus(RoleMatrixCase testCase)
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();

        // Setup seed draft and issued invoice inside Tenant A as Admin
        var setupClient = factory.CreateClient();
        setupClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(setupClient, users.AdminAEmail, users.Password));

        var profileResp = await setupClient.GetAsync("/api/v1/tenant/profile");
        var profileEtag = profileResp.Headers.ETag!.ToString();

        var draftResp = await setupClient.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody());
        var draftEtag = draftResp.Headers.ETag!.ToString();
        var draft = await draftResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var issuedResp = await setupClient.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody());
        var issuedDto = await issuedResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(HttpStatusCode.OK, (await setupClient.PostAsync($"/api/v1/invoices/{issuedDto!.Id}/issue", null)).StatusCode);

        var actorClient = factory.CreateClient();
        if (testCase.Role != "Anonymous")
        {
            var actorEmail = testCase.Role switch
            {
                "Admin" => users.AdminAEmail,
                "Accountant" => users.AccountantAEmail,
                "Auditor" => users.AuditorAEmail,
                _ => throw new InvalidOperationException(testCase.Role)
            };
            actorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(actorClient, actorEmail, users.Password));
        }

        HttpResponseMessage response = testCase.Operation switch
        {
            "POST_INVOICE" => await actorClient.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody()),
            "GET_INVOICE" => await actorClient.GetAsync($"/api/v1/invoices/{draft!.Id}"),
            "LIST_INVOICES" => await actorClient.GetAsync("/api/v1/invoices"),
            "PUT_INVOICE" => await SendPutAsync(actorClient, draft!.Id, draftEtag),
            "ISSUE_INVOICE" => await actorClient.PostAsync($"/api/v1/invoices/{draft!.Id}/issue", null),
            "POST_CREDIT_NOTE" => await actorClient.PostAsJsonAsync($"/api/v1/invoices/{issuedDto.Id}/credit-notes", new
            {
                issueDate = "2026-05-12",
                lines = new[] { new { description = "CN line", quantity = 1m, unitPriceExclTax = 10m, vatRate = 0.19m } }
            }),
            "GET_AUDIT" => await actorClient.GetAsync("/api/v1/audit"),
            "GET_PROFILE" => await actorClient.GetAsync("/api/v1/tenant/profile"),
            "PUT_PROFILE" => await SendPutProfileAsync(actorClient, profileEtag),
            _ => throw new InvalidOperationException(testCase.Operation)
        };

        Assert.Equal(testCase.ExpectedStatus, response.StatusCode);
    }

    private static Task<HttpResponseMessage> SendPutProfileAsync(HttpClient client, string etag)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new
            {
                legalName = "Tenant A Role Matrix Updated",
                matriculeFiscal = "1234567/A/A/M/000",
                address = "Tunis Role Matrix"
            })
        };
        req.Headers.TryAddWithoutValidation("If-Match", etag);
        return client.SendAsync(req);
    }

    private static Task<HttpResponseMessage> SendPutAsync(HttpClient client, Guid invoiceId, string etag)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{invoiceId}")
        {
            Content = JsonContent.Create(SampleDraftBody(customerName: "Role Matrix Updated"))
        };
        req.Headers.TryAddWithoutValidation("If-Match", etag);
        return client.SendAsync(req);
    }

    [Fact]
    public async Task InvalidTokens_TamperedExpiredWrongAudience_Return401OnInvoiceAndAuditEndpoints()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory(privateKeyPem);

        var client = factory.CreateClient();
        var validJwt = await LoginAsync(client, users.AdminAEmail, users.Password);

        var parts = validJwt.Split('.');
        var tamperedJwt = $"{parts[0]}.{parts[1]}.tampered_sig";

        var key = new RsaSecurityKey(rsa) { KeyId = "tunisia-einvoicing-key-1" };
        var creds = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);
        var handler = new JsonWebTokenHandler();

        var expiredJwt = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "tunisia-einvoicing",
            Audience = "tunisia-einvoicing-api",
            NotBefore = DateTime.UtcNow.AddHours(-2),
            Expires = DateTime.UtcNow.AddHours(-1),
            SigningCredentials = creds,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = Guid.NewGuid().ToString(),
                ["tenant_id"] = users.TenantA.Value.ToString(),
                ["role"] = "Admin"
            }
        });

        var wrongAudJwt = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "tunisia-einvoicing",
            Audience = "wrong-api-audience",
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddMinutes(15),
            SigningCredentials = creds,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = Guid.NewGuid().ToString(),
                ["tenant_id"] = users.TenantA.Value.ToString(),
                ["role"] = "Admin"
            }
        });

        foreach (var badJwt in new[] { tamperedJwt, expiredJwt, wrongAudJwt })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", badJwt);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/invoices")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/audit")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody())).StatusCode);
        }
    }

    // =========================================================================
    // End-to-End Log Hygiene With Real PostgreSQL
    // =========================================================================

    [Fact]
    public async Task InvoiceEndpoints_WithRealPostgres_LogsNoCustomerPiiMatriculesDescriptionsOrTokens()
    {
        var users = await SeedUsersAsync();
        var sink = new InMemoryLogSink();
        using var factory = CreateApiFactory(sink: sink);
        var client = factory.CreateClient();

        var jwt = await LoginAsync(client, users.AdminAEmail, users.Password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        const string markerCustomer = "E2E-UNIQUE-CUSTOMER-4411";
        const string markerAddress = "E2E-UNIQUE-ADDRESS-5522";
        const string markerSupplierMf = "1234567/A/A/M/000";
        const string markerCustomerMf = "7654321/B/B/M/000";
        const string markerLine = "E2E-UNIQUE-LINE-DESC-6633";
        const string markerQueryCustomer = "E2E-QS-CUSTOMER-7744";
        const string markerQueryEntityId = "E2E-QS-ENTITY-8855";
        const string markerDateFrom = "2026-05-13";
        const string markerDateTo = "2026-05-14";
        const string markerTsFrom = "2026-05-13T11:22:33Z";
        const string markerTsTo = "2026-05-14T22:11:00Z";

        const string markerIdempotencyKey = "e2e-log-hygiene-idemp-key-01";
        var draftBody = SampleDraftBody(markerCustomer, markerAddress, markerLine);

        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(draftBody)
        };
        createReq.Headers.TryAddWithoutValidation("Idempotency-Key", markerIdempotencyKey);
        var createResp = await client.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        using var replayReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(draftBody)
        };
        replayReq.Headers.TryAddWithoutValidation("Idempotency-Key", markerIdempotencyKey);
        var replayResp = await client.SendAsync(replayReq);
        Assert.Equal(HttpStatusCode.Created, replayResp.StatusCode);
        Assert.Equal("true", replayResp.Headers.GetValues("Idempotent-Replayed").Single());

        var issueResp = await client.PostAsync($"/api/v1/invoices/{created!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);

        var listResp = await client.GetAsync(
            $"/api/v1/invoices?customerName={Uri.EscapeDataString(markerQueryCustomer)}&issueDateFrom={markerDateFrom}&issueDateTo={markerDateTo}");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);

        var auditResp = await client.GetAsync(
            $"/api/v1/audit?entityType=Invoice&entityId={Uri.EscapeDataString(markerQueryEntityId)}&from={Uri.EscapeDataString(markerTsFrom)}&to={Uri.EscapeDataString(markerTsTo)}");
        Assert.Equal(HttpStatusCode.OK, auditResp.StatusCode);

        // 1. Assert none of the body PII markers or query-string markers appear in any captured log event
        Assert.NotEmpty(sink.Events);

        string[] forbidden =
        [
            markerCustomer,
            markerAddress,
            markerSupplierMf,
            markerCustomerMf,
            markerLine,
            markerQueryCustomer,
            markerQueryEntityId,
            markerDateFrom,
            markerDateTo,
            markerTsFrom,
            markerTsTo,
            jwt,
            users.Password
        ];
        foreach (var logEvent in sink.Events)
        {
            var rendered = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            foreach (var secret in forbidden)
            {
                Assert.DoesNotContain(secret, rendered, StringComparison.OrdinalIgnoreCase);
                foreach (var prop in logEvent.Properties.Values)
                {
                    Assert.DoesNotContain(secret, prop.ToString(), StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // 2. Verify all expected log sources were actively captured (non-vacuous):
        //    Serilog request logs (without query), EF Core SQL logs, and application logs
        Assert.Contains(sink.Events, e =>
            e.MessageTemplate.Text.Contains("HTTP {RequestMethod} {RequestPath} responded", StringComparison.Ordinal)
            && e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/invoices", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e =>
            e.MessageTemplate.Text.Contains("HTTP {RequestMethod} {RequestPath} responded", StringComparison.Ordinal)
            && e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/audit", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e =>
            e.Properties.TryGetValue("SourceContext", out var sc)
            && sc.ToString().Contains("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e =>
            e.Properties.TryGetValue("SourceContext", out var sc)
            && sc.ToString().Contains("TunisiaEInvoicing.Api.Endpoints.InvoiceEndpoints", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LoginSizeLimit_DoesNotRestrictInvoiceCreateAbove4KiB()
    {
        var users = await SeedUsersAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();

        var oversizedLogin = "{\"email\":\"" + users.AdminAEmail + "\",\"password\":\"" +
            new string('a', AuthEndpoints.MaxLoginRequestBodyBytes + 128) + "\"}";
        using var loginContent = new StringContent(oversizedLogin, Encoding.UTF8, "application/json");
        var loginResp = await client.PostAsync("/api/v1/auth/login", loginContent);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, loginResp.StatusCode);

        var jwt = await LoginAsync(client, users.AdminAEmail, users.Password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        // Build a valid invoice payload clearly larger than 4 KiB (~10 KiB) but well below the 64 KiB cap.
        var lines = Enumerable.Range(1, 50)
            .Select(i => new
            {
                description = $"Ligne prestation detaillee numero {i:00} - " + new string('A', 120),
                quantity = 1m,
                unitPriceExclTax = 10.000m,
                vatRate = 0.19m
            })
            .ToArray();

        var payloadJson = JsonSerializer.Serialize(new
        {
            issueDate = "2026-05-10",
            customer = new
            {
                name = "Large Payload Client SARL",
                address = "10 Rue du Lac, Tunis",
                matriculeFiscal = "7654321/B/B/M/000"
            },
            lines
        });
        Assert.True(Encoding.UTF8.GetByteCount(payloadJson) > AuthEndpoints.MaxLoginRequestBodyBytes);
        Assert.True(Encoding.UTF8.GetByteCount(payloadJson) < StrictJsonBodyParser.MaxInvoiceRequestBodyBytes);

        using var invoiceContent = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        var createResp = await client.PostAsync("/api/v1/invoices", invoiceContent);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
    }
}
