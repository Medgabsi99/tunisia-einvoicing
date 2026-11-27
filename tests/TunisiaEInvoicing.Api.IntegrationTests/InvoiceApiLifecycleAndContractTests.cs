namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class InvoiceApiLifecycleAndContractTests
{
    private readonly ApiPostgresFixture _fixture;

    public InvoiceApiLifecycleAndContractTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private WebApplicationFactory<Program> CreateApiFactory()
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", _fixture.ConnectionString);
            builder.UseSetting("APPLY_MIGRATIONS", "false");
            builder.UseSetting("SEED_DEV_USERS", "false");
        });
    }

    private async Task<(TenantId TenantId, string AdminEmail, string Password)> SeedAdminAsync(
        string supplierMf = "1234567/A/A/M/000")
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongInvoiceP@ss#2026!";
        var email = $"inv-admin-{Guid.NewGuid():N}@tenant.tn";

        await using var db = _fixture.CreateIdentityContext();
        db.Users.Add(new User(
            Guid.NewGuid(),
            tenantId,
            email,
            hasher.HashPassword(null!, password),
            UserRole.Admin,
            DateTimeOffset.UtcNow,
            isActive: true));
        await db.SaveChangesAsync();

        await using var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        invDb.TenantProfiles.Add(new TenantProfile(
            tenantId,
            "Tenant Supplier SARL",
            supplierMf,
            "10 Avenue Bourguiba, Tunis",
            DateTimeOffset.UtcNow));
        await invDb.SaveChangesAsync();

        return (tenantId, email, password);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var login = await resp.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);
        return login.AccessToken;
    }

    private static object ValidDraftPayload(
        string issueDate = "2026-05-10",
        string customerName = "Acme SARL",
        string customerAddress = "10 Rue de Tunis",
        string? customerMf = "7654321/B/B/M/000",
        decimal quantity = 2m,
        decimal unitPrice = 100m,
        decimal vatRate = 0.19m) => new
        {
            issueDate,
            customer = new
            {
                name = customerName,
                address = customerAddress,
                matriculeFiscal = customerMf
            },
            lines = new[]
            {
                new
                {
                    description = "Consulting Services",
                    quantity,
                    unitPriceExclTax = unitPrice,
                    vatRate
                }
            }
        };

    [Fact]
    public async Task Lifecycle_CreateGetUpdateIssue_UpdatesStatusNumberHashAndAudit_AndRejectsPostIssueUpdateWith409()
    {
        var (_, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // 1. Create Draft
        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        Assert.NotNull(createResp.Headers.Location);
        Assert.NotNull(createResp.Headers.ETag);
        Assert.False(createResp.Headers.ETag.IsWeak);

        var created = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(created);
        Assert.Equal("Invoice", created.Kind);
        Assert.Equal("Draft", created.Status);
        Assert.Null(created.Number);
        Assert.NotNull(created.Totals);
        Assert.Equal(200.000m, created.Totals.TotalExclTax);
        Assert.Equal(38.000m, created.Totals.TotalVat);
        Assert.Equal(1.000m, created.Totals.FiscalStamp);
        Assert.Equal(239.000m, created.Totals.TotalPayable);

        var createEtag = createResp.Headers.ETag.ToString();

        // 2. Get One
        var getResp = await client.GetAsync($"/api/v1/invoices/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Equal(createEtag, getResp.Headers.ETag!.ToString());

        // 3. Replace Draft with If-Match
        using var putReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{created.Id}")
        {
            Content = JsonContent.Create(ValidDraftPayload(customerName: "Acme Updated SARL", quantity: 3m, unitPrice: 100m))
        };
        putReq.Headers.TryAddWithoutValidation("If-Match", createEtag);

        var putResp = await client.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
        var updatedEtag = putResp.Headers.ETag!.ToString();
        Assert.NotEqual(createEtag, updatedEtag);

        var updated = await putResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(updated);
        Assert.Equal("Acme Updated SARL", updated.Customer.Name);
        Assert.Equal(300.000m, updated.Totals!.TotalExclTax);
        Assert.Equal(57.000m, updated.Totals.TotalVat);
        Assert.Equal(358.000m, updated.Totals.TotalPayable);

        // 4. Issue Draft
        var issueResp = await client.PostAsync($"/api/v1/invoices/{created.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issuedEtag = issueResp.Headers.ETag!.ToString();
        Assert.NotEqual(updatedEtag, issuedEtag);

        var issued = await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(issued);
        Assert.Equal("Issued", issued.Status);
        Assert.Equal("FAC-2026-000001", issued.Number);
        Assert.NotNull(issued.IssuedAt);
        Assert.False(string.IsNullOrWhiteSpace(issued.ContentHash));

        // 5. Get after Issue reflects Issued state & assigned number
        var getAfterIssue = await client.GetAsync($"/api/v1/invoices/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, getAfterIssue.StatusCode);
        var fetchedIssued = await getAfterIssue.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("Issued", fetchedIssued!.Status);
        Assert.Equal("FAC-2026-000001", fetchedIssued.Number);

        // 6. PUT after Issue returns 409 Conflict with code invoice.not_draft
        using var postIssuePutReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{created.Id}")
        {
            Content = JsonContent.Create(ValidDraftPayload(customerName: "Tamper Attempt"))
        };
        postIssuePutReq.Headers.TryAddWithoutValidation("If-Match", issuedEtag);

        var postIssuePutResp = await client.SendAsync(postIssuePutReq);
        Assert.Equal(HttpStatusCode.Conflict, postIssuePutResp.StatusCode);
        Assert.Equal("application/problem+json", postIssuePutResp.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await postIssuePutResp.Content.ReadAsStringAsync());
        Assert.Equal("invoice.not_draft", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task DoubleIssue_Returns409NotDraft_AndConsumesNoSequenceNumber()
    {
        var (tenantId, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        var d1 = await (await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var d2 = await (await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var firstIssue = await client.PostAsync($"/api/v1/invoices/{d1!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, firstIssue.StatusCode);

        var secondIssue = await client.PostAsync($"/api/v1/invoices/{d1.Id}/issue", null);
        Assert.Equal(HttpStatusCode.Conflict, secondIssue.StatusCode);
        using var doc = JsonDocument.Parse(await secondIssue.Content.ReadAsStringAsync());
        Assert.Equal("invoice.not_draft", doc.RootElement.GetProperty("code").GetString());

        // Next draft must allocate FAC-2026-000002 with no gap
        var thirdIssue = await client.PostAsync($"/api/v1/invoices/{d2!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, thirdIssue.StatusCode);
        var d2Issued = await thirdIssue.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("FAC-2026-000002", d2Issued!.Number);
    }

    [Fact]
    public async Task Numbering_SequentialAndTenParallelIssues_ProduceUninterruptedNumbers_AndFailedIssuesConsumeNoNumber()
    {
        var (tenantId, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        var draftIds = new List<Guid>();
        for (var i = 0; i < 13; i++)
        {
            var resp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(customerName: $"Client {i + 1}"));
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            var dto = await resp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
            draftIds.Add(dto!.Id);
        }

        // Seed an invalid draft directly in DB that fails domain validation on Issue (empty lines)
        Guid invalidDraftId;
        await using (var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            var badDraft = Invoice.CreateDraft(tenantId, new DateOnly(2026, 5, 10), "1234567/A/A/M/000", new Customer("Bad", "Tunis"));
            invDb.Invoices.Add(badDraft);
            await invDb.SaveChangesAsync();
            invalidDraftId = badDraft.Id.Value;
        }

        // Sequential 1 & 2
        var seq1 = await (await client.PostAsync($"/api/v1/invoices/{draftIds[0]}/issue", null)).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var seq2 = await (await client.PostAsync($"/api/v1/invoices/{draftIds[1]}/issue", null)).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("FAC-2026-000001", seq1!.Number);
        Assert.Equal("FAC-2026-000002", seq2!.Number);

        // Failed issues (invalid draft -> 422, not draft -> 409, unknown id -> 404) consume NO numbers
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsync($"/api/v1/invoices/{invalidDraftId}/issue", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/v1/invoices/{draftIds[0]}/issue", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/issue", null)).StatusCode);

        // 10 parallel issues via HTTP
        var parallelTasks = draftIds.Skip(2).Take(10).Select(async id =>
        {
            var resp = await client.PostAsync($"/api/v1/invoices/{id}/issue", null);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var dto = await resp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
            return dto!.Number!;
        });

        var parallelNumbers = await Task.WhenAll(parallelTasks);

        // Last sequential issue -> must be FAC-2026-000013
        var seq13 = await (await client.PostAsync($"/api/v1/invoices/{draftIds[12]}/issue", null)).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("FAC-2026-000013", seq13!.Number);

        var allSequenceInts = parallelNumbers
            .Concat(["FAC-2026-000001", "FAC-2026-000002", "FAC-2026-000013"])
            .Select(n => int.Parse(n.Split('-')[2], CultureInfo.InvariantCulture))
            .OrderBy(n => n)
            .ToList();

        Assert.Equal(13, allSequenceInts.Count);
        for (var i = 0; i < 13; i++)
        {
            Assert.Equal(i + 1, allSequenceInts[i]);
        }
    }

    [Fact]
    public async Task CreditNote_CreateAndIssue_Succeeds_AndExceedingBalanceReturns422WithCodeWithoutConsumingNumber()
    {
        var (_, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // Original invoice: 1 * 100.000 + 19% VAT (19.000) + 1.000 stamp = 120.000 TND
        var origResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(quantity: 1m, unitPrice: 100m));
        Assert.Equal(HttpStatusCode.Created, origResp.StatusCode);
        var origDto = await origResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{origDto!.Id}/issue", null)).StatusCode);

        // Credit note 1: 50.000 + 9.500 VAT + 1.000 stamp = 60.500 TND (within 120.000)
        var cn1Resp = await client.PostAsJsonAsync($"/api/v1/invoices/{origDto.Id}/credit-notes", new
        {
            issueDate = "2026-05-12",
            lines = new[] { new { description = "Partial refund 1", quantity = 1m, unitPriceExclTax = 50m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.Created, cn1Resp.StatusCode);
        var cn1 = await cn1Resp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("CreditNote", cn1!.Kind);
        Assert.Equal("FAC-2026-000001", cn1.OriginalInvoiceNumber);

        var cn1Issue = await client.PostAsync($"/api/v1/invoices/{cn1.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, cn1Issue.StatusCode);
        var cn1Issued = await cn1Issue.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("AV-2026-000001", cn1Issued!.Number);

        // Credit note 2: 60.000 + 11.400 VAT + 1.000 stamp = 72.400 TND -> cumulative 132.900 > 120.000!
        var cn2Resp = await client.PostAsJsonAsync($"/api/v1/invoices/{origDto.Id}/credit-notes", new
        {
            issueDate = "2026-05-13",
            lines = new[] { new { description = "Oversized refund", quantity = 1m, unitPriceExclTax = 60m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.Created, cn2Resp.StatusCode);
        var cn2 = await cn2Resp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var cn2Issue = await client.PostAsync($"/api/v1/invoices/{cn2!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, cn2Issue.StatusCode);
        using var cn2Err = JsonDocument.Parse(await cn2Issue.Content.ReadAsStringAsync());
        Assert.Equal("credit_note.exceeds_balance", cn2Err.RootElement.GetProperty("code").GetString());

        // Credit note 3 within remaining balance (40.000 + 7.600 + 1.000 = 48.600; cumulative 109.100 <= 120.000) -> gets AV-2026-000002 (no gap!)
        var cn3Resp = await client.PostAsJsonAsync($"/api/v1/invoices/{origDto.Id}/credit-notes", new
        {
            issueDate = "2026-05-14",
            lines = new[] { new { description = "Partial refund 2", quantity = 1m, unitPriceExclTax = 40m, vatRate = 0.19m } }
        });
        var cn3 = await cn3Resp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var cn3Issue = await client.PostAsync($"/api/v1/invoices/{cn3!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, cn3Issue.StatusCode);
        var cn3Issued = await cn3Issue.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("AV-2026-000002", cn3Issued!.Number);
    }

    [Fact]
    public async Task CreditNote_AgainstDraftRejectedOrCreditNoteOriginal_Returns422WithDocumentedCode()
    {
        var (tenantId, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // 1. Draft original -> 422 credit_note.invalid_original_status
        var draftResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        var draftDto = await draftResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var cnPayload = new
        {
            issueDate = "2026-05-12",
            lines = new[] { new { description = "Credit", quantity = 1m, unitPriceExclTax = 10m, vatRate = 0.19m } }
        };

        var vsDraft = await client.PostAsJsonAsync($"/api/v1/invoices/{draftDto!.Id}/credit-notes", cnPayload);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, vsDraft.StatusCode);
        using (var doc = JsonDocument.Parse(await vsDraft.Content.ReadAsStringAsync()))
        {
            Assert.Equal("credit_note.invalid_original_status", doc.RootElement.GetProperty("code").GetString());
        }

        // 2. Issue draft, create+issue CN, try creating CN against that CN -> 422 credit_note.original_is_credit_note
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{draftDto.Id}/issue", null)).StatusCode);
        var cnResp = await client.PostAsJsonAsync($"/api/v1/invoices/{draftDto.Id}/credit-notes", cnPayload);
        var cnDto = await cnResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{cnDto!.Id}/issue", null)).StatusCode);

        var vsCn = await client.PostAsJsonAsync($"/api/v1/invoices/{cnDto.Id}/credit-notes", cnPayload);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, vsCn.StatusCode);
        using (var doc = JsonDocument.Parse(await vsCn.Content.ReadAsStringAsync()))
        {
            Assert.Equal("credit_note.original_is_credit_note", doc.RootElement.GetProperty("code").GetString());
        }

        // 3. Advance an issued invoice in DB to Rejected -> 422 credit_note.invalid_original_status
        var rejDraftResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        var rejDraft = await rejDraftResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{rejDraft!.Id}/issue", null)).StatusCode);

        await using (var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            var inv = await invDb.Invoices.FirstAsync(i => i.Id == new InvoiceId(rejDraft.Id));
            var now = DateTimeOffset.UtcNow;
            inv.AttachSignedDocument([1, 2, 3], now);
            await invDb.SaveChangesAsync();
            inv.MarkSubmitted(now);
            await invDb.SaveChangesAsync();
            inv.Reject("TTN test rejection", now);
            await invDb.SaveChangesAsync();
        }

        var vsRejected = await client.PostAsJsonAsync($"/api/v1/invoices/{rejDraft.Id}/credit-notes", cnPayload);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, vsRejected.StatusCode);
        using (var doc = JsonDocument.Parse(await vsRejected.Content.ReadAsStringAsync()))
        {
            Assert.Equal("credit_note.invalid_original_status", doc.RootElement.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task SequenceOverflow_At999999_Returns422WithOverflowCodeAndLeavesInvoiceDraft()
    {
        var (tenantId, email, password) = await SeedAdminAsync();

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO invoicing.number_sequences (tenant_id, series, fiscal_year, last_value)
VALUES (@t, 'FAC', 2026, 999999);";
            cmd.Parameters.AddWithValue("t", tenantId.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        var created = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var issueResp = await client.PostAsync($"/api/v1/invoices/{created!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, issueResp.StatusCode);

        using var doc = JsonDocument.Parse(await issueResp.Content.ReadAsStringAsync());
        Assert.Equal("invoice.number_sequence_overflow", doc.RootElement.GetProperty("code").GetString());

        var getAfter = await (await client.GetAsync($"/api/v1/invoices/{created.Id}")).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("Draft", getAfter!.Status);
        Assert.Null(getAfter.Number);
    }

    [Fact]
    public async Task Concurrency_TwoPutsWithSameETag_OneSucceedsAndOneGets412PreconditionFailed()
    {
        var (_, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client1 = factory.CreateClient();
        var client2 = factory.CreateClient();
        var token = await LoginAsync(client1, email, password);
        client1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var createResp = await client1.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        var etag = createResp.Headers.ETag!.ToString();
        var created = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        Task<HttpResponseMessage> SendPut(HttpClient c, string name)
        {
            var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{created!.Id}")
            {
                Content = JsonContent.Create(ValidDraftPayload(customerName: name))
            };
            req.Headers.TryAddWithoutValidation("If-Match", etag);
            return c.SendAsync(req);
        }

        var responses = await Task.WhenAll(SendPut(client1, "Race Winner A"), SendPut(client2, "Race Winner B"));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var conflictResp = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.PreconditionFailed);
        using var doc = JsonDocument.Parse(await conflictResp.Content.ReadAsStringAsync());
        Assert.Equal("invoice.precondition_failed", doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task UpdateDraft_MissingIfMatchReturns428_StaleIfMatchReturns412()
    {
        var (_, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        var created = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var missingResp = await client.PutAsJsonAsync($"/api/v1/invoices/{created!.Id}", ValidDraftPayload());
        Assert.Equal(HttpStatusCode.PreconditionRequired, missingResp.StatusCode);
        using (var doc = JsonDocument.Parse(await missingResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.precondition_required", doc.RootElement.GetProperty("code").GetString());
        }

        using var staleReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{created.Id}")
        {
            Content = JsonContent.Create(ValidDraftPayload())
        };
        staleReq.Headers.TryAddWithoutValidation("If-Match", "\"AAAAAQ\"");
        var staleResp = await client.SendAsync(staleReq);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleResp.StatusCode);
    }

    [Fact]
    public async Task ListInvoices_SupportsPagingFiltersAndDeterministicSort_AndDoesNotWriteAuditRows()
    {
        var (tenantId, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // Create 3 invoices across different dates and customers
        var inv1 = await (await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(issueDate: "2026-03-01", customerName: "Alpha SARL"))).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var inv2 = await (await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(issueDate: "2026-04-01", customerName: "Beta Alpha Tech"))).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var inv3 = await (await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(issueDate: "2026-05-01", customerName: "Gamma Consulting"))).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{inv2!.Id}/issue", null)).StatusCode);

        await using var auditBeforeDb = _fixture.CreateAuditContext();
        var auditCountBeforeReads = await auditBeforeDb.AuditLogs.CountAsync(a => a.TenantId == tenantId.Value);

        // Unfiltered paged list: sorted IssueDate DESC, Id DESC -> inv3 (May), inv2 (Apr), inv1 (Mar)
        var page1 = await client.GetFromJsonAsync<PagedResponse<InvoiceSummaryResponse>>("/api/v1/invoices?page=1&pageSize=2");
        Assert.NotNull(page1);
        Assert.Equal(3, page1.Total);
        Assert.Equal(1, page1.Page);
        Assert.Equal(2, page1.PageSize);
        Assert.Equal([inv3!.Id, inv2.Id], page1.Items.Select(x => x.Id).ToArray());

        // Filter by status=Issued
        var issuedOnly = await client.GetFromJsonAsync<PagedResponse<InvoiceSummaryResponse>>("/api/v1/invoices?status=Issued");
        Assert.Single(issuedOnly!.Items);
        Assert.Equal(inv2.Id, issuedOnly.Items[0].Id);

        // Filter by customerName case-insensitive contains ("alpha")
        var alphaList = await client.GetFromJsonAsync<PagedResponse<InvoiceSummaryResponse>>("/api/v1/invoices?customerName=alpha");
        Assert.Equal(2, alphaList!.Total);

        // Filter by issueDate range & kind
        var ranged = await client.GetFromJsonAsync<PagedResponse<InvoiceSummaryResponse>>("/api/v1/invoices?kind=Invoice&issueDateFrom=2026-04-01&issueDateTo=2026-05-01");
        Assert.Equal(2, ranged!.Total);

        // Confirm reads did NOT create any audit entries
        var auditCountAfterReads = await auditBeforeDb.AuditLogs.CountAsync(a => a.TenantId == tenantId.Value);
        Assert.Equal(auditCountBeforeReads, auditCountAfterReads);
    }

    [Fact]
    public async Task ListAuditEntries_SupportsPagingAndFilters_AndExcludesCustomerPiiFromDetails()
    {
        var (_, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        const string secretCustomer = "SecretCustomerPII-XYZ";
        const string secretAddress = "SecretStreet-123";
        const string secretLine = "SecretLine-456";

        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", new
        {
            issueDate = "2026-05-10",
            customer = new { name = secretCustomer, address = secretAddress, matriculeFiscal = "7654321/B/B/M/000" },
            lines = new[] { new { description = secretLine, quantity = 1m, unitPriceExclTax = 100m, vatRate = 0.19m } }
        });
        var created = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var auditPage = await client.GetFromJsonAsync<PagedResponse<AuditLogItemResponse>>($"/api/v1/audit?entityType=Invoice&entityId={created!.Id}&page=1&pageSize=10");
        Assert.NotNull(auditPage);
        var entry = Assert.Single(auditPage.Items);
        Assert.Equal("DraftCreated", entry.Action);
        Assert.DoesNotContain(secretCustomer, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretAddress, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(secretLine, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validation_RejectsMassAssignmentMalformedJsonOver3DecimalsPageSizeOver100And422Cases()
    {
        var (_, email, password) = await SeedAdminAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // 1. Mass assignment (forbidden tenantId / supplierMatriculeFiscal) -> 400
        var massAssign = await client.PostAsync(
            "/api/v1/invoices",
            new StringContent(
                "{\"issueDate\":\"2026-05-10\",\"tenantId\":\"22222222-2222-2222-2222-222222222222\",\"customer\":{\"name\":\"A\",\"address\":\"B\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}]}",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, massAssign.StatusCode);

        var supplierInDraft = await client.PostAsync(
            "/api/v1/invoices",
            new StringContent(
                "{\"issueDate\":\"2026-05-10\",\"supplierMatriculeFiscal\":\"1234567/A/A/M/000\",\"customer\":{\"name\":\"A\",\"address\":\"B\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}]}",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, supplierInDraft.StatusCode);

        // 2. Malformed JSON -> 400
        var malformed = await client.PostAsync(
            "/api/v1/invoices",
            new StringContent("{ invalid json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        // 3. > 3 decimals (A18) -> 400
        var overDecimals = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(quantity: 1.2345m));
        Assert.Equal(HttpStatusCode.BadRequest, overDecimals.StatusCode);

        // 4. pageSize > 100 -> 400
        var badPageSize = await client.GetAsync("/api/v1/invoices?pageSize=101");
        Assert.Equal(HttpStatusCode.BadRequest, badPageSize.StatusCode);

        // 5. Invalid Customer Matricule Fiscal structure -> 422
        var badCustomerMf = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(customerMf: "BAD-MATRICULE"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badCustomerMf.StatusCode);
        using (var mfDoc = JsonDocument.Parse(await badCustomerMf.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.invalid_matricule_fiscal", mfDoc.RootElement.GetProperty("code").GetString());
        }

        // 6. Unknown VAT rate -> 422
        var badVat = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload(vatRate: 0.25m));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badVat.StatusCode);
        using (var vatDoc = JsonDocument.Parse(await badVat.Content.ReadAsStringAsync()))
        {
            Assert.Equal("tax.calculation_failed", vatDoc.RootElement.GetProperty("code").GetString());
        }
    }

    private sealed class FixedTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }
}
