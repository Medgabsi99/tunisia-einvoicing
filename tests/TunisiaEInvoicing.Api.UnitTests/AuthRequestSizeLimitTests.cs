namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Api.Security;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class AuthRequestSizeLimitTests : IClassFixture<ApiUnitTestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _factory;

    public AuthRequestSizeLimitTests(ApiUnitTestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuthenticationService, StubSuccessAuthenticationService>();
            });
        });
    }

    [Fact]
    public void LoginEndpoint_Has4KiBRequestSizeLimitMetadata_AndInvoiceCreateKeeps64KiBLimit()
    {
        var endpointDataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var routes = endpointDataSource.Endpoints.OfType<RouteEndpoint>().ToList();

        var loginEndpoint = routes.Single(e =>
            string.Equals(e.RoutePattern.RawText?.TrimEnd('/'), "/api/v1/auth/login", StringComparison.OrdinalIgnoreCase) &&
            (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") ?? false));

        var loginLimit = loginEndpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata>();
        Assert.NotNull(loginLimit);
        Assert.Equal(AuthEndpoints.MaxLoginRequestBodyBytes, loginLimit!.MaxRequestBodySize);
        Assert.Equal(4_096, AuthEndpoints.MaxLoginRequestBodyBytes);

        var createInvoiceEndpoint = routes.Single(e =>
            string.Equals(e.RoutePattern.RawText?.TrimEnd('/'), "/api/v1/invoices", StringComparison.OrdinalIgnoreCase) &&
            (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") ?? false));

        var invoiceLimit = createInvoiceEndpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata>();
        Assert.NotNull(invoiceLimit);
        Assert.Equal(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes, invoiceLimit!.MaxRequestBodySize);
    }

    [Fact]
    public async Task ReadBoundedBodyAsync_OversizedStreamWithoutContentLength_StopsAtMaxBytesPlusOne()
    {
        var stream = new CountingRepeatingStream(totalAvailableBytes: 1_048_576);
        var context = new DefaultHttpContext();
        context.Request.Body = stream;

        var (bytes, tooLarge) = await StrictJsonBodyParser.ReadBoundedBodyAsync(
            context.Request,
            AuthEndpoints.MaxLoginRequestBodyBytes,
            CancellationToken.None);

        Assert.True(tooLarge);
        Assert.Empty(bytes);
        Assert.Equal(AuthEndpoints.MaxLoginRequestBodyBytes + 1, stream.TotalBytesRead);
    }

    [Fact]
    public async Task LoginEndpoint_NormalBody_Returns200Ok()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync(
            "/api/v1/auth/login",
            new LoginRequest("user@example.com", "ValidP@ssw0rd!"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(body);
        Assert.Equal("stub-access-token", body!.AccessToken);
    }

    [Fact]
    public async Task LoginEndpoint_ExactLimitBody_IsAcceptedForAuthProcessing()
    {
        var baseJson = "{\"email\":\"user@example.com\",\"password\":\"ValidP@ssw0rd!\"}";
        var padLength = AuthEndpoints.MaxLoginRequestBodyBytes - Encoding.UTF8.GetByteCount(baseJson);
        Assert.True(padLength > 0);
        var paddedJson = baseJson + new string(' ', padLength);
        Assert.Equal(AuthEndpoints.MaxLoginRequestBodyBytes, Encoding.UTF8.GetByteCount(paddedJson));

        var client = _factory.CreateClient();
        using var content = new StringContent(paddedJson, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/v1/auth/login", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task LoginEndpoint_OversizedBodyWithContentLength_Returns413PayloadTooLarge()
    {
        var baseJson = "{\"email\":\"user@example.com\",\"password\":\"ValidP@ssw0rd!\"}";
        var oversizedJson = baseJson + new string(' ', AuthEndpoints.MaxLoginRequestBodyBytes + 1 - Encoding.UTF8.GetByteCount(baseJson));

        var client = _factory.CreateClient();
        using var content = new StringContent(oversizedJson, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/v1/auth/login", content);

        await AssertPayloadTooLargeAsync(response);
    }

    [Fact]
    public async Task LoginEndpoint_OversizedChunkedBodyWithoutContentLength_Returns413PayloadTooLarge()
    {
        var oversizedBytes = Encoding.UTF8.GetBytes(
            "{\"email\":\"user@example.com\",\"password\":\"" +
            new string('a', AuthEndpoints.MaxLoginRequestBodyBytes + 256) +
            "\"}");

        var client = _factory.CreateClient();
        using var content = new UnknownLengthJsonContent(oversizedBytes);
        var response = await client.PostAsync("/api/v1/auth/login", content);

        await AssertPayloadTooLargeAsync(response);
    }

    [Fact]
    public async Task LoginEndpoint_UnsupportedMediaType_Returns415WithProblemCode()
    {
        var client = _factory.CreateClient();
        using var content = new StringContent("email=a&password=b", Encoding.UTF8, "text/plain");
        var response = await client.PostAsync("/api/v1/auth/login", content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("request.unsupported_media_type", doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
    }

    private static async Task AssertPayloadTooLargeAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(413, doc.RootElement.GetProperty("status").GetInt32());
        Assert.Equal("request.payload_too_large", doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("traceId").GetString()));
    }

    private sealed class StubSuccessAuthenticationService : IAuthenticationService
    {
        public Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default)
        {
            var user = new UserDto(
                Guid.NewGuid(),
                Guid.NewGuid(),
                command.Email,
                UserRole.Admin,
                true,
                DateTimeOffset.UtcNow);
            return Task.FromResult(new LoginResult(true, "stub-access-token", 900, user, null));
        }
    }

    private sealed class CountingRepeatingStream(int totalAvailableBytes) : Stream
    {
        private int _remaining = totalAvailableBytes;

        public long TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(buffer.Length, _remaining);
            buffer[..toCopy].Fill((byte)'x');
            _remaining -= toCopy;
            TotalBytesRead += toCopy;
            return toCopy;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class UnknownLengthJsonContent(byte[] payload) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(payload, 0, payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
