namespace TunisiaEInvoicing.MockTtnGateway.IntegrationTests;

using System;
using System.Buffers.Text;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

public sealed class MockTtnGatewayTests
{
    private static byte[] BuildPlaceholderXml(string invoiceNumber, string customerName = "Client Test SARL")
    {
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <PlaceholderTeifInvoice xmlns="urn:example:einvoicing:placeholder:v0">
              <documentHeader>
                <number>{invoiceNumber}</number>
                <kind>Invoice</kind>
                <issueDate>2026-12-04</issueDate>
                <currency>TND</currency>
              </documentHeader>
              <supplier>
                <matriculeFiscal>1234567/A/A/M/000</matriculeFiscal>
              </supplier>
              <customer>
                <name>{customerName}</name>
                <address>Tunis</address>
              </customer>
            </PlaceholderTeifInvoice>
            """;
        return Encoding.UTF8.GetBytes(xml);
    }

    private static HttpRequestMessage CreateSubmitRequest(
        byte[] xmlBytes,
        Guid idempotencyKey,
        string? apiKey = MockTtnGatewayWebApplicationFactory.DefaultApiKey,
        string contentType = "application/xml")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mock-ttn/v0/invoices")
        {
            Content = new ByteArrayContent(xmlBytes)
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.ToString("D"));
        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Mock-Ttn-Api-Key", apiKey);
        }

        return request;
    }

    [Fact]
    public async Task Submit_MissingOrWrongApiKey_Returns401()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        var xml = BuildPlaceholderXml("FAC-2026-000001");

        // Missing API key
        using var missingReq = CreateSubmitRequest(xml, Guid.NewGuid(), apiKey: null);
        var missingResp = await client.SendAsync(missingReq);
        Assert.Equal(HttpStatusCode.Unauthorized, missingResp.StatusCode);

        // Wrong API key
        using var wrongReq = CreateSubmitRequest(xml, Guid.NewGuid(), apiKey: "wrong-key-value");
        var wrongResp = await client.SendAsync(wrongReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);
        var body = await wrongResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(MockTtnGatewayWebApplicationFactory.DefaultApiKey, body, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("mock_ttn.unauthorized", doc.RootElement.GetProperty("code").GetString());
        Assert.False(doc.RootElement.TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Submit_UnconfiguredApiKeyEnvironmentVariable_FailsClosedWith401()
    {
        const string missingVarName = "NONEXISTENT_MOCK_TTN_KEY_VAR_999";
        Environment.SetEnvironmentVariable(missingVarName, null);

        using var factory = MockTtnGatewayTestFactory.Create(builder =>
            builder.UseSetting("MockTtn:Auth:ApiKeyEnvironmentVariable", missingVarName));
        var client = factory.CreateClient();
        var xml = BuildPlaceholderXml("FAC-2026-000001");

        using var req = CreateSubmitRequest(xml, Guid.NewGuid(), apiKey: "anything");
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Submit_MissingOrInvalidIdempotencyKey_Returns400()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        var xml = BuildPlaceholderXml("FAC-2026-000001");

        using var missingKeyReq = new HttpRequestMessage(HttpMethod.Post, "/mock-ttn/v0/invoices")
        {
            Content = new ByteArrayContent(xml)
        };
        missingKeyReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml");
        missingKeyReq.Headers.TryAddWithoutValidation("X-Mock-Ttn-Api-Key", MockTtnGatewayWebApplicationFactory.DefaultApiKey);

        var resp1 = await client.SendAsync(missingKeyReq);
        Assert.Equal(HttpStatusCode.BadRequest, resp1.StatusCode);

        using var badKeyReq = new HttpRequestMessage(HttpMethod.Post, "/mock-ttn/v0/invoices")
        {
            Content = new ByteArrayContent(xml)
        };
        badKeyReq.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/xml");
        badKeyReq.Headers.TryAddWithoutValidation("X-Mock-Ttn-Api-Key", MockTtnGatewayWebApplicationFactory.DefaultApiKey);
        badKeyReq.Headers.TryAddWithoutValidation("Idempotency-Key", "not-a-guid");

        var resp2 = await client.SendAsync(badKeyReq);
        Assert.Equal(HttpStatusCode.BadRequest, resp2.StatusCode);
    }

    [Fact]
    public async Task Submit_UnsupportedMediaType_Returns415()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        using var req = CreateSubmitRequest(BuildPlaceholderXml("FAC-2026-000001"), Guid.NewGuid(), contentType: "application/json");

        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, resp.StatusCode);
    }

    [Fact]
    public async Task Submit_OversizedXmlOver2MiB_Returns413()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        var oversized = new byte[MockTtnProtocolConstants.MaxXmlBytes + 1];
        Array.Fill(oversized, (byte)' ');

        using var req = CreateSubmitRequest(oversized, Guid.NewGuid());
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
    }

    [Theory]
    [InlineData("<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\"><documentHeader><number>FAC-2026-000001</number></documentHeader></PlaceholderTeifInvoice>")]
    [InlineData("<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\"><!-- comment --><documentHeader><number>FAC-2026-000001</number></documentHeader></PlaceholderTeifInvoice>")]
    [InlineData("<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\"><?xml-stylesheet type=\"text/xsl\" href=\"bad.xsl\"?><documentHeader><number>FAC-2026-000001</number></documentHeader></PlaceholderTeifInvoice>")]
    [InlineData("<WrongRoot xmlns=\"urn:example:einvoicing:placeholder:v0\"><documentHeader><number>FAC-2026-000001</number></documentHeader></WrongRoot>")]
    [InlineData("<PlaceholderTeifInvoice xmlns=\"urn:wrong:namespace\"><documentHeader><number>FAC-2026-000001</number></documentHeader></PlaceholderTeifInvoice>")]
    public async Task Submit_UnsafeOrWrongRootXml_Returns400WithoutEcho(string badXml)
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();

        using var req = CreateSubmitRequest(Encoding.UTF8.GetBytes(badXml), Guid.NewGuid());
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("FAC-2026-000001", body, StringComparison.Ordinal);
        Assert.DoesNotContain("WrongRoot", body, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.TryGetProperty("code", out _));
        Assert.False(doc.RootElement.TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Submit_XmlExceedingDepth64_Returns400()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();

        var sb = new StringBuilder("<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\"><documentHeader><number>FAC-2026-000001</number></documentHeader>");
        for (var i = 0; i < 70; i++)
        {
            sb.Append("<a>");
        }
        for (var i = 0; i < 70; i++)
        {
            sb.Append("</a>");
        }
        sb.Append("</PlaceholderTeifInvoice>");

        using var req = CreateSubmitRequest(Encoding.UTF8.GetBytes(sb.ToString()), Guid.NewGuid());
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Submit_NormalInvoice_Returns200_WithVerifiableRS256ReceiptAndPublishedKey()
    {
        var fixedTime = new DateTimeOffset(2026, 12, 4, 15, 30, 0, TimeSpan.Zero);
        var fakeClock = new MutableTestTimeProvider(fixedTime);

        using var factory = MockTtnGatewayTestFactory.Create(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(fakeClock);
            }));

        var client = factory.CreateClient();
        var xml = BuildPlaceholderXml("FAC-2026-000101");
        var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(xml));

        using var req = CreateSubmitRequest(xml, Guid.NewGuid());
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("mock-v0", resp.Headers.GetValues("X-Mock-Ttn-Profile").Single());
        Assert.Contains("MOCK receipt", resp.Headers.GetValues("X-Mock-Ttn-Notice").Single(), StringComparison.Ordinal);

        var bodyJson = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var regRef = bodyJson.GetProperty("registrationReference").GetString()!;
        var docSha = bodyJson.GetProperty("documentSha256").GetString()!;
        var regAt = bodyJson.GetProperty("registeredAt").GetString()!;
        var receipt = bodyJson.GetProperty("receipt").GetString()!;

        Assert.Matches("^MOCK-[0-9A-Fa-f]{16}$", regRef);
        Assert.Equal(expectedSha256, docSha);
        Assert.Equal(fixedTime.UtcDateTime.ToString("O"), regAt);

        // Fetch public key from GET /mock-ttn/v0/keys and verify signature
        var jwks = await client.GetFromJsonAsync<JsonElement>("/mock-ttn/v0/keys");
        var jwk = jwks.GetProperty("keys")[0];
        var kid = jwk.GetProperty("kid").GetString()!;
        Assert.Equal("RS256", jwk.GetProperty("alg").GetString());

        var parts = receipt.Split('.');
        Assert.Equal(3, parts.Length);

        var header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0])).RootElement;
        Assert.Equal("RS256", header.GetProperty("alg").GetString());
        Assert.Equal(kid, header.GetProperty("kid").GetString());

        var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
        Assert.Equal("mock-ttn-receipt-v0", payload.GetProperty("v").GetString());
        Assert.Equal(regRef, payload.GetProperty("registrationReference").GetString());
        Assert.Equal(expectedSha256, payload.GetProperty("documentSha256").GetString());
        Assert.Equal(regAt, payload.GetProperty("registeredAt").GetString());
        Assert.Equal(kid, payload.GetProperty("gatewayKeyId").GetString());

        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Base64Url.DecodeFromChars(jwk.GetProperty("n").GetString()!),
            Exponent = Base64Url.DecodeFromChars(jwk.GetProperty("e").GetString()!)
        });

        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var sigBytes = Base64Url.DecodeFromChars(parts[2]);
        Assert.True(rsa.VerifyData(signingInput, sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        // Tamper receipt signature -> must fail verification
        sigBytes[0] ^= 0xFF;
        Assert.False(rsa.VerifyData(signingInput, sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public async Task Submit_SameKeySameBody_ReplaysStoredResult_AndDifferentBody_Returns422()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        var key = Guid.NewGuid();
        var xml1 = BuildPlaceholderXml("FAC-2026-000201");
        var xml2 = BuildPlaceholderXml("FAC-2026-000202");

        using var req1 = CreateSubmitRequest(xml1, key);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        Assert.False(resp1.Headers.Contains("Idempotent-Replayed"));
        var json1 = await resp1.Content.ReadAsStringAsync();

        // Replay exact same body
        using var req2 = CreateSubmitRequest(xml1, key);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.Equal("true", resp2.Headers.GetValues("Idempotent-Replayed").Single());
        var json2 = await resp2.Content.ReadAsStringAsync();
        Assert.Equal(json1, json2);

        // Reuse same key with different body
        using var req3 = CreateSubmitRequest(xml2, key);
        var resp3 = await client.SendAsync(req3);
        Assert.Equal((HttpStatusCode)422, resp3.StatusCode);
        var errJson = await resp3.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("mock_ttn.idempotency_key_reuse", errJson.GetProperty("code").GetString());
        Assert.False(errJson.TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Submit_Suffix9999_Returns422RejectedInvalidSupplier_MessageFree_AndReplays()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        var key = Guid.NewGuid();
        var xml = BuildPlaceholderXml("FAC-2026-009999");

        using var req1 = CreateSubmitRequest(xml, key);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal((HttpStatusCode)422, resp1.StatusCode);
        var body1 = await resp1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("mock_ttn.rejected_invalid_supplier", body1.GetProperty("code").GetString());
        Assert.False(body1.TryGetProperty("message", out _));

        using var req2 = CreateSubmitRequest(xml, key);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal((HttpStatusCode)422, resp2.StatusCode);
        Assert.Equal("true", resp2.Headers.GetValues("Idempotent-Replayed").Single());
    }

    [Fact]
    public async Task Submit_Suffix9998_Returns503TwiceThen200()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        var key = Guid.NewGuid();
        var xml = BuildPlaceholderXml("FAC-2026-009998");

        using var req1 = CreateSubmitRequest(xml, key);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp1.StatusCode);

        using var req2 = CreateSubmitRequest(xml, key);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp2.StatusCode);

        using var req3 = CreateSubmitRequest(xml, key);
        var resp3 = await client.SendAsync(req3);
        Assert.Equal(HttpStatusCode.OK, resp3.StatusCode);
        Assert.False(resp3.Headers.Contains("Idempotent-Replayed"));

        using var req4 = CreateSubmitRequest(xml, key);
        var resp4 = await client.SendAsync(req4);
        Assert.Equal(HttpStatusCode.OK, resp4.StatusCode);
        Assert.Equal("true", resp4.Headers.GetValues("Idempotent-Replayed").Single());
    }

    [Fact]
    public async Task Submit_Suffix9997_DelaysPastClientTimeout_ThenRetryReplaysStoredRegisteredResult()
    {
        using var factory = MockTtnGatewayTestFactory.Create(builder =>
            builder.UseSetting("MockTtn:Delay:AmbiguousTimeoutMilliseconds", "5000"));
        var client = factory.CreateClient();
        client.Timeout = TimeSpan.FromMilliseconds(250);

        var key = Guid.NewGuid();
        var xml = BuildPlaceholderXml("FAC-2026-009997");

        using var req1 = CreateSubmitRequest(xml, key);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(req1));

        // Second attempt with longer timeout immediately replays the stored Registered outcome.
        var retryClient = factory.CreateClient();
        retryClient.Timeout = TimeSpan.FromSeconds(5);
        using var req2 = CreateSubmitRequest(xml, key);
        var resp2 = await retryClient.SendAsync(req2);

        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.Equal("true", resp2.Headers.GetValues("Idempotent-Replayed").Single());
        var payload = await resp2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Matches("^MOCK-[0-9A-Fa-f]{16}$", payload.GetProperty("registrationReference").GetString()!);
    }

    [Fact]
    public async Task Submit_Suffix9996_Returns429WithRetryAfter1()
    {
        using var factory = MockTtnGatewayTestFactory.Create();
        var client = factory.CreateClient();
        var xml = BuildPlaceholderXml("FAC-2026-009996");

        using var req = CreateSubmitRequest(xml, Guid.NewGuid());
        var resp = await client.SendAsync(req);

        Assert.Equal((HttpStatusCode)429, resp.StatusCode);
        Assert.Equal("1", resp.Headers.GetValues("Retry-After").Single());
    }

    [Fact]
    public void ProductionEnvironment_WithoutConfiguredPfx_FailsClosedOnStartup()
    {
        using var factory = MockTtnGatewayTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("MockTtn:Signing:PfxPath", "");
        });

        Assert.Throws<InvalidOperationException>(() => _ = factory.CreateClient());
    }

    [Fact]
    public async Task ProductionEnvironment_WithConfigured3072BitPfx_StartsAndSigns()
    {
        var pfxDir = Path.Combine(Path.GetTempPath(), $"mock-ttn-pfx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pfxDir);
        var pfxPath = Path.Combine(pfxDir, "gateway.pfx");
        const string envVar = "TEST_MOCK_TTN_GATEWAY_PFX_PWD";
        const string pwd = "pfx-test-password-3072";

        try
        {
            using var rsa = RSA.Create(3072);
            var req = new CertificateRequest("CN=MOCK-TTN-PROD-TEST", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
            File.WriteAllBytes(pfxPath, cert.Export(X509ContentType.Pfx, pwd));
            Environment.SetEnvironmentVariable(envVar, pwd);

            using var factory = MockTtnGatewayTestFactory.Create(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("MockTtn:Signing:PfxPath", pfxPath);
                builder.UseSetting("MockTtn:Signing:PfxPasswordEnvironmentVariable", envVar);
            });

            var client = factory.CreateClient();
            using var submitReq = CreateSubmitRequest(BuildPlaceholderXml("FAC-2026-000555"), Guid.NewGuid());
            var resp = await client.SendAsync(submitReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
            if (Directory.Exists(pfxDir))
            {
                Directory.Delete(pfxDir, recursive: true);
            }
        }
    }
}
