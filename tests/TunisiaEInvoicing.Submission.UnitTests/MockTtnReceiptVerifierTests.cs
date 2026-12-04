namespace TunisiaEInvoicing.Submission.UnitTests;

using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

public sealed class MockTtnReceiptVerifierTests : IDisposable
{
    private readonly RSA _rsa;
    private readonly string _kid;
    private readonly string _publicPem;
    private readonly string _tempDir;
    private readonly string _jwkFilePath;

    public MockTtnReceiptVerifierTests()
    {
        _rsa = RSA.Create(3072);
        var spki = _rsa.ExportSubjectPublicKeyInfo();
        _kid = "mock-ttn-" + Convert.ToHexStringLower(SHA256.HashData(spki))[..16];
        _publicPem = _rsa.ExportSubjectPublicKeyInfoPem();

        _tempDir = Path.Combine(Path.GetTempPath(), $"submission-verifier-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _jwkFilePath = Path.Combine(_tempDir, "gateway-jwks.json");

        var p = _rsa.ExportParameters(includePrivateParameters: false);
        var jwks = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "RSA",
                    use = "sig",
                    alg = "RS256",
                    kid = _kid,
                    n = Base64Url.EncodeToString(p.Modulus!),
                    e = Base64Url.EncodeToString(p.Exponent!)
                }
            }
        });
        File.WriteAllText(_jwkFilePath, jwks, Encoding.UTF8);
    }

    public void Dispose()
    {
        _rsa.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class TestEnv(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Calls++;
            return new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost:5100") };
        }
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }

    private TunisiaEInvoicing.Modules.Submission.MockTtnReceiptVerifier CreateVerifier(
        DateTimeOffset now,
        string envName = "Production",
        bool useFilePath = true,
        bool fetchInDev = false,
        IHttpClientFactory? httpClientFactory = null,
        Dictionary<string, string>? pinnedPems = null)
    {
        var opts = new TunisiaEInvoicing.Modules.Submission.SubmissionGatewayOptions
        {
            BaseUrl = "https://mock-ttn.internal",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            Receipt = new TunisiaEInvoicing.Modules.Submission.SubmissionReceiptVerificationOptions
            {
                PublicKeyPath = useFilePath ? _jwkFilePath : string.Empty,
                PinnedPublicKeyPems = pinnedPems ?? new Dictionary<string, string>(StringComparer.Ordinal),
                FetchKeysFromGatewayInDevelopment = fetchInDev
            }
        };

        if (!useFilePath && opts.Receipt.PinnedPublicKeyPems.Count == 0)
        {
            opts.Receipt.PinnedPublicKeyPems[_kid] = _publicPem;
        }

        return new TunisiaEInvoicing.Modules.Submission.MockTtnReceiptVerifier(
            Options.Create(opts),
            new TestEnv(envName),
            new FixedTimeProvider(now),
            httpClientFactory);
    }

    private string SignReceipt(
        object headerObj,
        object payloadObj,
        RSA? rsaOverride = null)
    {
        var key = rsaOverride ?? _rsa;
        var hB64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(headerObj));
        var pB64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payloadObj));
        var input = $"{hB64}.{pB64}";
        var sig = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{input}.{Base64Url.EncodeToString(sig)}";
    }

    private object DefaultHeader(string? alg = "RS256", string? kid = null) => new
    {
        alg = alg ?? "RS256",
        typ = "mock-ttn-receipt+jwt",
        kid = kid ?? _kid
    };

    private object DefaultPayload(
        string docSha,
        DateTimeOffset registeredAt,
        string regRef = "MOCK-0123456789ABCDEF",
        string? kid = null,
        string version = "mock-ttn-receipt-v0") => new
        {
            v = version,
            registrationReference = regRef,
            documentSha256 = docSha,
            registeredAt = registeredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            gatewayKeyId = kid ?? _kid
        };

    [Fact]
    public async Task VerifyAsync_ValidReceiptWithPinnedJwksFile_ReturnsValid()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var signedAt = now.AddMinutes(-2);
        var sha = new string('a', 64);

        var receipt = SignReceipt(DefaultHeader(), DefaultPayload(sha, now));
        var verifier = CreateVerifier(now);

        var result = await verifier.VerifyAsync(receipt, sha.ToUpperInvariant(), signedAt);

        Assert.True(result.IsValid, result.FailureCode);
        Assert.Equal("MOCK-0123456789ABCDEF", result.RegistrationReference);
        Assert.Equal(sha, result.DocumentSha256);
        Assert.Equal(_kid, result.GatewayKeyId);
    }

    [Fact]
    public async Task VerifyAsync_Hs256AlgorithmConfusionSignedWithPublicKeyBytes_IsRejectedAsAlgNotAllowed()
    {
        // Mutation proof (b) target: attacker crafts HS256 token using public key bytes as HMAC secret.
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var signedAt = now.AddMinutes(-1);
        var sha = new string('c', 64);

        var headerB64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            alg = "HS256",
            typ = "mock-ttn-receipt+jwt",
            kid = _kid
        }));
        var payloadB64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(DefaultPayload(sha, now)));
        var signingInput = $"{headerB64}.{payloadB64}";

        var publicKeySecret = Encoding.UTF8.GetBytes(_publicPem);
        var hmacSig = HMACSHA256.HashData(publicKeySecret, Encoding.ASCII.GetBytes(signingInput));
        var forgedReceipt = $"{signingInput}.{Base64Url.EncodeToString(hmacSig)}";

        var verifier = CreateVerifier(now, useFilePath: false);
        var result = await verifier.VerifyAsync(forgedReceipt, sha, signedAt);

        Assert.False(result.IsValid);
        Assert.Equal("receipt.alg_not_allowed", result.FailureCode);
    }

    [Fact]
    public async Task VerifyAsync_AlgNone_IsRejectedAsAlgNotAllowed()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var sha = new string('d', 64);

        var hB64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { alg = "none", typ = "JWT", kid = _kid }));
        var pB64 = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(DefaultPayload(sha, now)));
        var sB64 = Base64Url.EncodeToString([1, 2, 3]);
        var receipt = $"{hB64}.{pB64}.{sB64}";

        var verifier = CreateVerifier(now);
        var result = await verifier.VerifyAsync(receipt, sha, now.AddMinutes(-1));

        Assert.False(result.IsValid);
        Assert.Equal("receipt.alg_not_allowed", result.FailureCode);
    }

    [Fact]
    public async Task VerifyAsync_DocumentSha256Mismatch_IsRejectedAsHashMismatch()
    {
        // Mutation proof (c) target: validly signed receipt but for a different document hash.
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var expectedSha = new string('1', 64);
        var differentSha = new string('2', 64);

        var receipt = SignReceipt(DefaultHeader(), DefaultPayload(differentSha, now));
        var verifier = CreateVerifier(now);

        var result = await verifier.VerifyAsync(receipt, expectedSha, now.AddMinutes(-1));

        Assert.False(result.IsValid);
        Assert.Equal("receipt.hash_mismatch", result.FailureCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("onlyonepart")]
    [InlineData("two.parts")]
    [InlineData("one.two.three.four")]
    [InlineData("a==.b.c")]
    [InlineData("a.b.c=")]
    [InlineData("a+b.c.d")]
    [InlineData("a/b.c.d")]
    [InlineData("a .b.c")]
    public async Task VerifyAsync_TruncatedOrInvalidCompactFormat_ReturnsMalformed(string badReceipt)
    {
        var now = DateTimeOffset.UtcNow;
        var verifier = CreateVerifier(now);

        var result = await verifier.VerifyAsync(badReceipt, new string('e', 64), now.AddMinutes(-1));

        Assert.False(result.IsValid);
        Assert.Equal("receipt.malformed", result.FailureCode);
    }

    [Fact]
    public async Task VerifyAsync_OversizedCompactReceipt_ReturnsMalformed()
    {
        var now = DateTimeOffset.UtcNow;
        var verifier = CreateVerifier(now);
        var huge = $"{new string('a', 4000)}.{new string('b', 4000)}.{new string('c', 500)}";

        var result = await verifier.VerifyAsync(huge, new string('e', 64), now.AddMinutes(-1));

        Assert.False(result.IsValid);
        Assert.Equal("receipt.malformed", result.FailureCode);
    }

    private static readonly string[] CriticalHeaders = ["exp"];

    [Fact]
    public async Task VerifyAsync_CriticalHeaderOrEmbeddedJwk_ReturnsMalformed()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var sha = new string('f', 64);
        var verifier = CreateVerifier(now);

        var withCrit = SignReceipt(
            new { alg = "RS256", typ = "mock-ttn-receipt+jwt", kid = _kid, crit = CriticalHeaders },
            DefaultPayload(sha, now));
        var res1 = await verifier.VerifyAsync(withCrit, sha, now.AddMinutes(-1));
        Assert.False(res1.IsValid);
        Assert.Equal("receipt.malformed", res1.FailureCode);

        var withEmbeddedJwk = SignReceipt(
            new { alg = "RS256", typ = "mock-ttn-receipt+jwt", kid = _kid, jwk = new { kty = "RSA" } },
            DefaultPayload(sha, now));
        var res2 = await verifier.VerifyAsync(withEmbeddedJwk, sha, now.AddMinutes(-1));
        Assert.False(res2.IsValid);
        Assert.Equal("receipt.malformed", res2.FailureCode);
    }

    [Fact]
    public async Task VerifyAsync_UnknownKeyOrWrongKeySignature_FailsCleanly()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var sha = new string('a', 64);
        var verifier = CreateVerifier(now);

        var unknownKid = SignReceipt(DefaultHeader(kid: "mock-ttn-unknown"), DefaultPayload(sha, now, kid: "mock-ttn-unknown"));
        var resUnknown = await verifier.VerifyAsync(unknownKid, sha, now.AddMinutes(-1));
        Assert.False(resUnknown.IsValid);
        Assert.Equal("receipt.key_unknown", resUnknown.FailureCode);

        using var otherRsa = RSA.Create(3072);
        var wrongSig = SignReceipt(DefaultHeader(), DefaultPayload(sha, now), rsaOverride: otherRsa);
        var resInvalidSig = await verifier.VerifyAsync(wrongSig, sha, now.AddMinutes(-1));
        Assert.False(resInvalidSig.IsValid);
        Assert.Equal("receipt.signature_invalid", resInvalidSig.FailureCode);
    }

    [Fact]
    public async Task VerifyAsync_RegisteredAtOutsideWindow_ReturnsTimeOutOfRange()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var signedAt = now.AddMinutes(-10);
        var sha = new string('b', 64);
        var verifier = CreateVerifier(now);

        // Before signed_at - 5 min
        var tooEarly = SignReceipt(DefaultHeader(), DefaultPayload(sha, signedAt.AddMinutes(-6)));
        var resEarly = await verifier.VerifyAsync(tooEarly, sha, signedAt);
        Assert.False(resEarly.IsValid);
        Assert.Equal("receipt.time_out_of_range", resEarly.FailureCode);

        // After now + 5 min
        var tooLate = SignReceipt(DefaultHeader(), DefaultPayload(sha, now.AddMinutes(6)));
        var resLate = await verifier.VerifyAsync(tooLate, sha, signedAt);
        Assert.False(resLate.IsValid);
        Assert.Equal("receipt.time_out_of_range", resLate.FailureCode);
    }

    [Fact]
    public async Task VerifyAsync_InvalidRegistrationReference_ReturnsReferenceInvalid()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var sha = new string('c', 64);
        var verifier = CreateVerifier(now);

        var receipt = SignReceipt(DefaultHeader(), DefaultPayload(sha, now, regRef: "BADREF-123"));
        var res = await verifier.VerifyAsync(receipt, sha, now.AddMinutes(-1));

        Assert.False(res.IsValid);
        Assert.Equal("receipt.reference_invalid", res.FailureCode);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Testing")]
    public async Task VerifyAsync_NeverFetchesKeysOverHttpOutsideDevelopment(string envName)
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var sha = new string('d', 64);
        var receipt = SignReceipt(DefaultHeader(), DefaultPayload(sha, now));
        var stubFactory = new StubHttpClientFactory(new StaticJsonHandler(File.ReadAllText(_jwkFilePath)));

        var opts = new TunisiaEInvoicing.Modules.Submission.SubmissionGatewayOptions
        {
            BaseUrl = "https://mock-ttn.internal",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            Receipt = new TunisiaEInvoicing.Modules.Submission.SubmissionReceiptVerificationOptions
            {
                FetchKeysFromGatewayInDevelopment = true // Misconfigured outside Dev
            }
        };

        var verifier = new TunisiaEInvoicing.Modules.Submission.MockTtnReceiptVerifier(
            Options.Create(opts),
            new TestEnv(envName),
            new FixedTimeProvider(now),
            stubFactory);

        var result = await verifier.VerifyAsync(receipt, sha, now.AddMinutes(-1));

        Assert.False(result.IsValid);
        Assert.Equal("receipt.key_unknown", result.FailureCode);
        Assert.Equal(0, stubFactory.Calls);
    }
}
