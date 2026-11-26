namespace TunisiaEInvoicing.Api.UnitTests;

using System.Collections.Generic;
using Serilog.Events;
using Serilog.Parsing;
using TunisiaEInvoicing.Api.Logging;
using Xunit;

public sealed class SensitiveDataEnricherTests
{
    private readonly SensitiveDataEnricher _enricher = new();
    private readonly MessageTemplate _template = new MessageTemplateParser().Parse("Test log message");

    [Theory]
    [InlineData("Password", "secret123")]
    [InlineData("password", "secret123")]
    [InlineData("PASSWORD", "secret123")]
    [InlineData("PasswordHash", "$2a$12$somehashvalue")]
    [InlineData("password_hash", "$2a$12$somehashvalue")]
    [InlineData("ClientSecret", "my-secret")]
    [InlineData("client_secret", "my-secret")]
    [InlineData("CLIENT_SECRET", "my-secret")]
    [InlineData("PrivateKey", "-----BEGIN RSA PRIVATE KEY-----")]
    [InlineData("private_key", "-----BEGIN RSA PRIVATE KEY-----")]
    [InlineData("Token", "jwt-token-value")]
    [InlineData("AuthToken", "auth-token-value")]
    [InlineData("AccessToken", "access-token-value")]
    [InlineData("RefreshToken", "refresh-token-value")]
    [InlineData("IdToken", "id-token-value")]
    [InlineData("BearerToken", "bearer-token-value")]
    [InlineData("Bearer", "Bearer xyz")]
    [InlineData("Jwt", "eyJhbGciOi...")]
    [InlineData("ApiKey", "api-key-value")]
    [InlineData("api_key", "api-key-value")]
    [InlineData("Authorization", "Bearer xyz")]
    [InlineData("AuthorizationHeader", "Bearer xyz")]
    [InlineData("authorization_header", "Bearer xyz")]
    [InlineData("CertPassword", "cert-pass")]
    [InlineData("MatriculeFiscalSecret", "mf-secret")]
    public void Enrich_TopLevelSensitiveProperty_IsRedacted(string propertyName, string secretValue)
    {
        // Arrange
        var properties = new List<LogEventProperty>
        {
            new(propertyName, new ScalarValue(secretValue))
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            _template,
            properties);

        // Act
        _enricher.Enrich(logEvent, new SimplePropertyFactory());

        // Assert
        Assert.True(logEvent.Properties.TryGetValue(propertyName, out var propertyValue));
        var scalar = Assert.IsType<ScalarValue>(propertyValue);
        Assert.Equal("***REDACTED***", scalar.Value);
    }

    [Fact]
    public void Enrich_NestedStructure_RedactsSensitiveChildPropertyOnly()
    {
        // Arrange
        var structure = new StructureValue([
            new LogEventProperty("Username", new ScalarValue("tax_officer")),
            new LogEventProperty("Password", new ScalarValue("p@ssword!"))
        ]);

        var properties = new List<LogEventProperty>
        {
            new("Credentials", structure)
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            _template,
            properties);

        // Act
        _enricher.Enrich(logEvent, new SimplePropertyFactory());

        // Assert
        Assert.True(logEvent.Properties.TryGetValue("Credentials", out var credsValue));
        var resultStructure = Assert.IsType<StructureValue>(credsValue);

        // Username should be unchanged
        var usernameProp = Assert.Single(resultStructure.Properties, p => p.Name == "Username");
        var usernameScalar = Assert.IsType<ScalarValue>(usernameProp.Value);
        Assert.Equal("tax_officer", usernameScalar.Value);

        // Password should be redacted
        var passwordProp = Assert.Single(resultStructure.Properties, p => p.Name == "Password");
        var passwordScalar = Assert.IsType<ScalarValue>(passwordProp.Value);
        Assert.Equal("***REDACTED***", passwordScalar.Value);
    }

    [Fact]
    public void Enrich_Dictionary_RedactsSensitiveEntries()
    {
        // Arrange
        var dictionary = new DictionaryValue([
            new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                new ScalarValue("client_secret"),
                new ScalarValue("top-secret-val")),
            new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                new ScalarValue("client_id"),
                new ScalarValue("client-12345"))
        ]);

        var properties = new List<LogEventProperty>
        {
            new("Payload", dictionary)
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            _template,
            properties);

        // Act
        _enricher.Enrich(logEvent, new SimplePropertyFactory());

        // Assert
        Assert.True(logEvent.Properties.TryGetValue("Payload", out var dictValue));
        var resultDictionary = Assert.IsType<DictionaryValue>(dictValue);

        var secretEntry = Assert.Single(resultDictionary.Elements, e => (string?)e.Key.Value == "client_secret");
        var secretScalar = Assert.IsType<ScalarValue>(secretEntry.Value);
        Assert.Equal("***REDACTED***", secretScalar.Value);

        var idEntry = Assert.Single(resultDictionary.Elements, e => (string?)e.Key.Value == "client_id");
        var idScalar = Assert.IsType<ScalarValue>(idEntry.Value);
        Assert.Equal("client-12345", idScalar.Value);
    }

    [Fact]
    public void Enrich_Sequence_RecursivelyRedactsElements()
    {
        // Arrange
        var item1 = new StructureValue([
            new LogEventProperty("Token", new ScalarValue("secret-token-1")),
            new LogEventProperty("Id", new ScalarValue("id-1"))
        ]);
        var item2 = new StructureValue([
            new LogEventProperty("Token", new ScalarValue("secret-token-2")),
            new LogEventProperty("Id", new ScalarValue("id-2"))
        ]);

        var sequence = new SequenceValue([item1, item2]);
        var properties = new List<LogEventProperty>
        {
            new("Items", sequence)
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            _template,
            properties);

        // Act
        _enricher.Enrich(logEvent, new SimplePropertyFactory());

        // Assert
        Assert.True(logEvent.Properties.TryGetValue("Items", out var seqValue));
        var resultSequence = Assert.IsType<SequenceValue>(seqValue);
        Assert.Equal(2, resultSequence.Elements.Count);

        foreach (var elem in resultSequence.Elements)
        {
            var structElem = Assert.IsType<StructureValue>(elem);
            var tokenProp = Assert.Single(structElem.Properties, p => p.Name == "Token");
            var tokenScalar = Assert.IsType<ScalarValue>(tokenProp.Value);
            Assert.Equal("***REDACTED***", tokenScalar.Value);

            var idProp = Assert.Single(structElem.Properties, p => p.Name == "Id");
            Assert.StartsWith("id-", (string?)((ScalarValue)idProp.Value).Value);
        }
    }

    [Theory]
    [InlineData("TokenCount", 42)]
    [InlineData("token_count", 100)]
    [InlineData("CancellationToken", "IsCancellationRequested=false")]
    [InlineData("cancellation_token", "active")]
    public void Enrich_TokenCountAndCancellationToken_AreNotOverRedacted(string propertyName, object safeValue)
    {
        // Arrange
        var properties = new List<LogEventProperty>
        {
            new(propertyName, new ScalarValue(safeValue))
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            _template,
            properties);

        // Act
        _enricher.Enrich(logEvent, new SimplePropertyFactory());

        // Assert
        Assert.True(logEvent.Properties.TryGetValue(propertyName, out var propValue));
        var scalar = Assert.IsType<ScalarValue>(propValue);
        Assert.Equal(safeValue, scalar.Value);
    }

    [Theory]
    [InlineData("InvoiceNumber", "FAC-2026-000001")]
    [InlineData("CustomerName", "Société Tunisienne de Services")]
    [InlineData("TotalAmount", 1250.500)]
    [InlineData("TaxRate", 19.0)]
    public void Enrich_NonSensitiveProperty_IsLeftUnchanged(string propertyName, object safeValue)
    {
        // Arrange
        var properties = new List<LogEventProperty>
        {
            new(propertyName, new ScalarValue(safeValue))
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            _template,
            properties);

        // Act
        _enricher.Enrich(logEvent, new SimplePropertyFactory());

        // Assert
        Assert.True(logEvent.Properties.TryGetValue(propertyName, out var propValue));
        var scalar = Assert.IsType<ScalarValue>(propValue);
        Assert.Equal(safeValue, scalar.Value);
    }

    [Theory]
    [InlineData("QueryString", "?customerName=SecretCustomer&entityId=123", "?***REDACTED***")]
    [InlineData("QueryString", "", "")]
    [InlineData("RequestPath", "/api/v1/invoices?customerName=Secret", "/api/v1/invoices?***REDACTED***")]
    [InlineData("RequestPath", "/api/v1/invoices", "/api/v1/invoices")]
    public void Enrich_QueryStringOrUrlWithQuery_IsRedactedSafely(
        string propertyName,
        string rawValue,
        string expectedValue)
    {
        var properties = new List<LogEventProperty>
        {
            new(propertyName, new ScalarValue(rawValue))
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            exception: null,
            _template,
            properties);

        _enricher.Enrich(logEvent, new SimplePropertyFactory());

        Assert.True(logEvent.Properties.TryGetValue(propertyName, out var propValue));
        var scalar = Assert.IsType<ScalarValue>(propValue);
        Assert.Equal(expectedValue, scalar.Value);
    }

    private sealed class SimplePropertyFactory : Serilog.Core.ILogEventPropertyFactory
    {
        public LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false)
        {
            return new LogEventProperty(name, new ScalarValue(value));
        }
    }
}
