namespace TunisiaEInvoicing.Compliance.Teif.UnitTests;

using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml;
using TunisiaEInvoicing.Modules.Compliance.Teif;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using Xunit;

public sealed class PlaceholderTeifSerializationAndSchemaTests
{
    private readonly PlaceholderTeifXmlSerializer _serializer = new();
    private readonly PlaceholderTeifSchemaValidator _validator = new();

    private static TeifInvoiceModel CreateGoldenInvoice() => new(
        Number: "FAC-2026-000001",
        Kind: TeifDocumentKind.Invoice,
        IssueDate: new DateOnly(2026, 6, 15),
        OriginalInvoiceNumber: null,
        Currency: "TND",
        Supplier: new TeifSupplierModel(
            MatriculeFiscal: "1234567/A/A/M/000",
            LegalName: "Tunisie Tech SARL",
            Address: "12 Rue de Carthage, Tunis"),
        Customer: new TeifCustomerModel(
            Name: "Client Alpha SA",
            Address: "45 Avenue Habib Bourguiba, Tunis",
            MatriculeFiscal: "7654321/B/B/M/000"),
        Lines:
        [
            new TeifInvoiceLineModel("Consulting Service", 2m, 150m, 0.19m, 300m, 57m)
        ],
        VatSummaries:
        [
            new TeifVatSummaryModel(0.19m, 300m, 57m)
        ],
        Totals: new TeifInvoiceTotalsModel(300m, 57m, 1m, 358m),
        ContentHash: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        ContentHashFormatVersion: "V2");

    private static TeifInvoiceModel CreateGoldenCreditNote() => new(
        Number: "AV-2026-000002",
        Kind: TeifDocumentKind.CreditNote,
        IssueDate: new DateOnly(2026, 6, 20),
        OriginalInvoiceNumber: "FAC-2026-000001",
        Currency: "TND",
        Supplier: new TeifSupplierModel(
            MatriculeFiscal: "1234567/A/A/M/000",
            LegalName: "Tunisie Tech SARL",
            Address: "12 Rue de Carthage, Tunis"),
        Customer: new TeifCustomerModel(
            Name: "Client Alpha SA",
            Address: "45 Avenue Habib Bourguiba, Tunis",
            MatriculeFiscal: "7654321/B/B/M/000"),
        Lines:
        [
            new TeifInvoiceLineModel("Partial Credit", 1m, 100m, 0.19m, 100m, 19m)
        ],
        VatSummaries:
        [
            new TeifVatSummaryModel(0.19m, 100m, 19m)
        ],
        Totals: new TeifInvoiceTotalsModel(100m, 19m, 0m, 119m),
        ContentHash: "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
        ContentHashFormatVersion: "V2");

    [Fact]
    public void Serialize_GoldenInvoice_ProducesExactExpectedBytesWithoutBomAndPassesSchema()
    {
        var model = CreateGoldenInvoice();
        var actualBytes = _serializer.Serialize(model);

        const string expectedXml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\">" +
            "<documentHeader>" +
            "<number>FAC-2026-000001</number>" +
            "<kind>Invoice</kind>" +
            "<issueDate>2026-06-15</issueDate>" +
            "<currency>TND</currency>" +
            "</documentHeader>" +
            "<supplier>" +
            "<matriculeFiscal>1234567/A/A/M/000</matriculeFiscal>" +
            "<legalName>Tunisie Tech SARL</legalName>" +
            "<address>12 Rue de Carthage, Tunis</address>" +
            "</supplier>" +
            "<customer>" +
            "<name>Client Alpha SA</name>" +
            "<address>45 Avenue Habib Bourguiba, Tunis</address>" +
            "<matriculeFiscal>7654321/B/B/M/000</matriculeFiscal>" +
            "</customer>" +
            "<lines><line>" +
            "<description>Consulting Service</description>" +
            "<quantity>2.000</quantity>" +
            "<unitPriceExclTax>150.000</unitPriceExclTax>" +
            "<vatRate>0.190</vatRate>" +
            "<netAmount>300.000</netAmount>" +
            "<vatAmount>57.000</vatAmount>" +
            "</line></lines>" +
            "<vatSummaries><vatSummary>" +
            "<vatRate>0.190</vatRate>" +
            "<taxableAmount>300.000</taxableAmount>" +
            "<vatAmount>57.000</vatAmount>" +
            "</vatSummary></vatSummaries>" +
            "<totals>" +
            "<totalExclTax>300.000</totalExclTax>" +
            "<totalVat>57.000</totalVat>" +
            "<fiscalStamp>1.000</fiscalStamp>" +
            "<totalPayable>358.000</totalPayable>" +
            "</totals>" +
            "<integrity>" +
            "<contentHash>0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef</contentHash>" +
            "<contentHashFormatVersion>V2</contentHashFormatVersion>" +
            "</integrity>" +
            "</PlaceholderTeifInvoice>";

        var expectedBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(expectedXml);

        Assert.Equal((byte)'<', actualBytes[0]); // Verify no UTF-8 BOM
        Assert.Equal(expectedBytes, actualBytes);

        var validation = _validator.Validate(actualBytes);
        Assert.True(validation.IsValid);
        Assert.Empty(validation.Errors);

        var roundTripped = PlaceholderTeifXmlSerializer.Deserialize(actualBytes);
        Assert.Equal(model.Number, roundTripped.Number);
        Assert.Equal(model.Kind, roundTripped.Kind);
        Assert.Equal(model.IssueDate, roundTripped.IssueDate);
        Assert.Equal(model.Totals, roundTripped.Totals);
        Assert.Equal(model.ContentHash, roundTripped.ContentHash);
    }

    [Fact]
    public void Serialize_GoldenCreditNote_ProducesExactExpectedBytesAndPassesSchema()
    {
        var model = CreateGoldenCreditNote();
        var actualBytes = _serializer.Serialize(model);

        const string expectedXml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\">" +
            "<documentHeader>" +
            "<number>AV-2026-000002</number>" +
            "<kind>CreditNote</kind>" +
            "<issueDate>2026-06-20</issueDate>" +
            "<originalInvoiceNumber>FAC-2026-000001</originalInvoiceNumber>" +
            "<currency>TND</currency>" +
            "</documentHeader>" +
            "<supplier>" +
            "<matriculeFiscal>1234567/A/A/M/000</matriculeFiscal>" +
            "<legalName>Tunisie Tech SARL</legalName>" +
            "<address>12 Rue de Carthage, Tunis</address>" +
            "</supplier>" +
            "<customer>" +
            "<name>Client Alpha SA</name>" +
            "<address>45 Avenue Habib Bourguiba, Tunis</address>" +
            "<matriculeFiscal>7654321/B/B/M/000</matriculeFiscal>" +
            "</customer>" +
            "<lines><line>" +
            "<description>Partial Credit</description>" +
            "<quantity>1.000</quantity>" +
            "<unitPriceExclTax>100.000</unitPriceExclTax>" +
            "<vatRate>0.190</vatRate>" +
            "<netAmount>100.000</netAmount>" +
            "<vatAmount>19.000</vatAmount>" +
            "</line></lines>" +
            "<vatSummaries><vatSummary>" +
            "<vatRate>0.190</vatRate>" +
            "<taxableAmount>100.000</taxableAmount>" +
            "<vatAmount>19.000</vatAmount>" +
            "</vatSummary></vatSummaries>" +
            "<totals>" +
            "<totalExclTax>100.000</totalExclTax>" +
            "<totalVat>19.000</totalVat>" +
            "<fiscalStamp>0.000</fiscalStamp>" +
            "<totalPayable>119.000</totalPayable>" +
            "</totals>" +
            "<integrity>" +
            "<contentHash>fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210</contentHash>" +
            "<contentHashFormatVersion>V2</contentHashFormatVersion>" +
            "</integrity>" +
            "</PlaceholderTeifInvoice>";

        var expectedBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(expectedXml);

        Assert.Equal(expectedBytes, actualBytes);
        Assert.True(_validator.Validate(actualBytes).IsValid);
    }

    [Fact]
    public void Serialize_IsByteIdenticalAcrossCultures_EnUs_FrFr_TrTr_ArTn()
    {
        var model = CreateGoldenInvoice();
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            byte[] SerializeUnder(string cultureName)
            {
                var culture = CultureInfo.GetCultureInfo(cultureName);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;
                return _serializer.Serialize(model);
            }

            var enBytes = SerializeUnder("en-US");
            var frBytes = SerializeUnder("fr-FR");
            var trBytes = SerializeUnder("tr-TR");
            var arBytes = SerializeUnder("ar-TN");

            Assert.Equal(enBytes, frBytes);
            Assert.Equal(enBytes, trBytes);
            Assert.Equal(enBytes, arBytes);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void SchemaValidator_NonVacuity_RejectsWellFormedXmlThatViolatesXsdRules()
    {
        var validXml = Encoding.UTF8.GetString(_serializer.Serialize(CreateGoldenInvoice()));

        // Currency EUR violates TND enumeration constraint while remaining well-formed XML
        var wrongCurrencyXml = validXml.Replace("<currency>TND</currency>", "<currency>EUR</currency>", StringComparison.Ordinal);

        // Verify raw parser considers it well-formed XML first (non-vacuous XSD enforcement proof)
        var wellFormedCheck = new XmlDocument { XmlResolver = null };
        wellFormedCheck.LoadXml(wrongCurrencyXml);

        var validation = _validator.Validate(Encoding.UTF8.GetBytes(wrongCurrencyXml));
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, e => e.Code == "xsd.invalid_value");
    }

    [Fact]
    public void SchemaValidator_RejectsMissingElement_WrongDecimalScale_AndWrongElementOrder()
    {
        var validXml = Encoding.UTF8.GetString(_serializer.Serialize(CreateGoldenInvoice()));

        // 1. Missing required element (<fiscalStamp>)
        var missingElement = validXml.Replace("<fiscalStamp>1.000</fiscalStamp>", string.Empty, StringComparison.Ordinal);
        var missingResult = _validator.Validate(Encoding.UTF8.GetBytes(missingElement));
        Assert.False(missingResult.IsValid);
        Assert.Contains(missingResult.Errors, e => e.Code == "xsd.element_structure");

        // 2. Wrong decimal scale (2 or 4 decimals instead of 3)
        var twoDecimals = validXml.Replace("<totalPayable>358.000</totalPayable>", "<totalPayable>358.00</totalPayable>", StringComparison.Ordinal);
        var scaleResult2 = _validator.Validate(Encoding.UTF8.GetBytes(twoDecimals));
        Assert.False(scaleResult2.IsValid);
        Assert.Contains(scaleResult2.Errors, e => e.Code == "xsd.invalid_value");

        var fourDecimals = validXml.Replace("<totalPayable>358.000</totalPayable>", "<totalPayable>358.0000</totalPayable>", StringComparison.Ordinal);
        var scaleResult4 = _validator.Validate(Encoding.UTF8.GetBytes(fourDecimals));
        Assert.False(scaleResult4.IsValid);
        Assert.Contains(scaleResult4.Errors, e => e.Code == "xsd.invalid_value");

        // 3. Wrong element order (<customer> placed before <supplier>)
        var supplierBlock = "<supplier><matriculeFiscal>1234567/A/A/M/000</matriculeFiscal><legalName>Tunisie Tech SARL</legalName><address>12 Rue de Carthage, Tunis</address></supplier>";
        var customerBlock = "<customer><name>Client Alpha SA</name><address>45 Avenue Habib Bourguiba, Tunis</address><matriculeFiscal>7654321/B/B/M/000</matriculeFiscal></customer>";
        var reordered = validXml.Replace(supplierBlock + customerBlock, customerBlock + supplierBlock, StringComparison.Ordinal);
        var orderResult = _validator.Validate(Encoding.UTF8.GetBytes(reordered));
        Assert.False(orderResult.IsValid);
        Assert.Contains(orderResult.Errors, e => e.Code == "xsd.element_structure");
    }

    [Fact]
    public void Serializer_XmlSpecialCharactersAndMarkupInDescription_EscapesSafelyAndRoundTrips()
    {
        const string trickyDescription = "<script>alert('xss')</script> & \"Services\" > Consulting '2026'";
        var baseline = CreateGoldenInvoice();
        var model = baseline with
        {
            Lines = [new TeifInvoiceLineModel(trickyDescription, 1m, 100m, 0.19m, 100m, 19m)]
        };

        var bytes = _serializer.Serialize(model);
        var xmlText = Encoding.UTF8.GetString(bytes);

        Assert.DoesNotContain("<script>", xmlText, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", xmlText, StringComparison.Ordinal);
        Assert.True(_validator.Validate(bytes).IsValid);

        var roundTripped = PlaceholderTeifXmlSerializer.Deserialize(bytes);
        Assert.Equal(trickyDescription, roundTripped.Lines[0].Description);
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("\u0001")]
    [InlineData("\u0007")]
    [InlineData("\u001B")]
    [InlineData("\u007F")]
    [InlineData("\u0085")]
    public void Serializer_ControlCharacters_ThrowsDeterministicallyWithoutEchoingContent(string badChar)
    {
        const string secretMarker = "MARKER-DESC-CONTROL-TEST";
        var badDescription = $"{secretMarker}{badChar}end";
        var model = CreateGoldenInvoice() with
        {
            Lines = [new TeifInvoiceLineModel(badDescription, 1m, 100m, 0.19m, 100m, 19m)]
        };

        var ex = Assert.Throws<ArgumentException>(() => _serializer.Serialize(model));
        Assert.DoesNotContain(secretMarker, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// XML 1.0 rule: lone high/low surrogates, reversed surrogate pairs, and Unicode noncharacters
    /// U+FFFE / U+FFFF are illegal in XML 1.0 and MUST be rejected without echoing input; valid
    /// supplementary scalar values encoded as UTF-16 surrogate pairs (U+10000..U+10FFFF, e.g. U+1F600)
    /// are valid XML 1.0 characters and are accepted and round-tripped cleanly.
    /// </summary>
    [Fact]
    public void Serializer_LoneAndReversedSurrogatesAndNonCharacters_ThrowWithoutEchoingContent()
    {
        const string secretMarker = "MARKER-SURROGATE-TEST";
        string[] invalidStrings =
        [
            new string(['\uD800']),
            new string(['\uDC00']),
            "\uDC00\uD800",
            new string(['\uFFFE']),
            new string(['\uFFFF'])
        ];

        foreach (var badChars in invalidStrings)
        {
            var badDescription = $"{secretMarker}{badChars}end";
            var model = CreateGoldenInvoice() with
            {
                Lines = [new TeifInvoiceLineModel(badDescription, 1m, 100m, 0.19m, 100m, 19m)]
            };

            var ex = Assert.Throws<ArgumentException>(() => _serializer.Serialize(model));
            Assert.DoesNotContain(secretMarker, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Serializer_ValidSupplementarySurrogatePair_IsAcceptedValidatedAndRoundTrips()
    {
        const string validEmojiDescription = "Consulting \U0001F600 Service";
        var model = CreateGoldenInvoice() with
        {
            Lines = [new TeifInvoiceLineModel(validEmojiDescription, 1m, 100m, 0.19m, 100m, 19m)]
        };

        var bytes = _serializer.Serialize(model);
        var validation = _validator.Validate(bytes);
        Assert.True(validation.IsValid);
        Assert.Empty(validation.Errors);

        var roundTripped = PlaceholderTeifXmlSerializer.Deserialize(bytes);
        Assert.Equal(validEmojiDescription, roundTripped.Lines[0].Description);
    }

    [Fact]
    public void SerializerAndValidator_TextAtExactFieldLimitsPasses_AndAboveLimitFails()
    {
        var maxDesc = new string('D', 500);
        var maxCustomerName = new string('C', 200);
        var maxCustomerAddr = new string('A', 250);
        var maxSupplierName = new string('S', 200);
        var maxSupplierAddr = new string('R', 300);

        var maxModel = CreateGoldenInvoice() with
        {
            Supplier = new TeifSupplierModel("1234567/A/A/M/000", maxSupplierName, maxSupplierAddr),
            Customer = new TeifCustomerModel(maxCustomerName, maxCustomerAddr, "7654321/B/B/M/000"),
            Lines = [new TeifInvoiceLineModel(maxDesc, 1m, 100m, 0.19m, 100m, 19m)]
        };

        var bytes = _serializer.Serialize(maxModel);
        Assert.True(_validator.Validate(bytes).IsValid);

        // Exceeding 500 characters in Description fails in serializer AND XSD validator
        var tooLongModel = maxModel with
        {
            Lines = [new TeifInvoiceLineModel(new string('X', 501), 1m, 100m, 0.19m, 100m, 19m)]
        };
        Assert.Throws<ArgumentException>(() => _serializer.Serialize(tooLongModel));

        var rawXmlTooLong = Encoding.UTF8.GetString(bytes).Replace(maxDesc, new string('X', 501), StringComparison.Ordinal);
        var schemaRes = _validator.Validate(Encoding.UTF8.GetBytes(rawXmlTooLong));
        Assert.False(schemaRes.IsValid);
        Assert.DoesNotContain(new string('X', 501), string.Join(" ", schemaRes.Errors.Select(e => e.Message)), StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaValidator_ErrorsContainNoPiiOrXmlBodyContent()
    {
        const string markerCustomer = "MARKER-PII-CUSTOMER-8844";
        const string markerAddress = "MARKER-PII-ADDRESS-5522";
        const string markerMatricule = "MARKER-MF-9911";
        const string markerBogusElement = "SECRET_ROGUE_ELEMENT";

        var badXml =
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            $"<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\">" +
            $"<documentHeader><number>BAD-NUM</number><kind>Invoice</kind><issueDate>not-a-date</issueDate><currency>BAD</currency></documentHeader>" +
            $"<supplier><matriculeFiscal>{markerMatricule}</matriculeFiscal></supplier>" +
            $"<customer><name>{markerCustomer}</name><address>{markerAddress}</address></customer>" +
            $"<{markerBogusElement}>raw-xml-content</{markerBogusElement}>" +
            $"</PlaceholderTeifInvoice>";

        var result = _validator.Validate(Encoding.UTF8.GetBytes(badXml));
        Assert.False(result.IsValid);
        Assert.NotEmpty(result.Errors);

        foreach (var err in result.Errors)
        {
            Assert.False(string.IsNullOrWhiteSpace(err.Code));
            Assert.DoesNotContain(markerCustomer, err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(markerAddress, err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(markerMatricule, err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(markerBogusElement, err.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<", err.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(">", err.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ValidatorAndDeserialize_RejectOversizedAndDeeplyNested_AndAcceptDocumentAtCap()
    {
        var goldenBytes = _serializer.Serialize(CreateGoldenInvoice());
        var goldenXml = Encoding.UTF8.GetString(goldenBytes);

        // 1. Cap + 1 arbitrary bytes rejected BEFORE XML parsing
        var oversizedBytes = new byte[PlaceholderXmlSecurity.MaxXmlBytes + 1];
        Array.Fill(oversizedBytes, (byte)'!');

        var oversizedValidation = _validator.Validate(oversizedBytes);
        Assert.False(oversizedValidation.IsValid);
        Assert.Contains(oversizedValidation.Errors, e => e.Code == "xml.too_large");

        var deserializeTooLargeEx = Assert.Throws<XmlPayloadSecurityException>(() => PlaceholderTeifXmlSerializer.Deserialize(oversizedBytes));
        Assert.Equal("xml.too_large", deserializeTooLargeEx.Code);

        // 2. Document padded with trailing whitespace AFTER document element to exact MaxXmlBytes validates & parses cleanly
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";
        var padNeeded = PlaceholderXmlSecurity.MaxXmlBytes - goldenBytes.Length;
        var atCapXml = goldenXml + new string(' ', padNeeded);
        var atCapBytes = Encoding.UTF8.GetBytes(atCapXml);
        Assert.Equal(PlaceholderXmlSecurity.MaxXmlBytes, atCapBytes.Length);

        var atCapValidation = _validator.Validate(atCapBytes);
        Assert.DoesNotContain(atCapValidation.Errors, e => e.Code == "xml.too_large");
        Assert.True(atCapValidation.IsValid);

        var roundTrippedAtCap = PlaceholderTeifXmlSerializer.Deserialize(atCapBytes);
        Assert.Equal("FAC-2026-000001", roundTrippedAtCap.Number);

        // 3. Deep nesting (depth 10,000, well under byte cap) rejected safely without StackOverflowException
        const int depth = 10_000;
        var deepXml =
            $"{declaration}<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\">" +
            string.Concat(Enumerable.Repeat("<a>", depth)) +
            string.Concat(Enumerable.Repeat("</a>", depth)) +
            "</PlaceholderTeifInvoice>";
        var deepBytes = Encoding.UTF8.GetBytes(deepXml);
        Assert.True(deepBytes.Length < PlaceholderXmlSecurity.MaxXmlBytes);

        var deepValidation = _validator.Validate(deepBytes);
        Assert.False(deepValidation.IsValid);
        Assert.Contains(deepValidation.Errors, e => e.Code == "xml.depth_exceeded");

        var deserializeDeepEx = Assert.Throws<XmlPayloadSecurityException>(() => PlaceholderTeifXmlSerializer.Deserialize(deepBytes));
        Assert.Equal("xml.depth_exceeded", deserializeDeepEx.Code);
    }

    [Fact]
    public void ValidatorAndDeserialize_RejectDtdWithIdenticalCodeAcrossCultures()
    {
        var goldenXml = Encoding.UTF8.GetString(_serializer.Serialize(CreateGoldenInvoice()));
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";
        var xxePayload = $"{declaration}<!DOCTYPE PlaceholderTeifInvoice [ <!ENTITY xxe \"test\"> ]>{goldenXml[declaration.Length..]}";
        var xxeBytes = Encoding.UTF8.GetBytes(xxePayload);

        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var cultureName in new[] { "en-US", "fr-FR", "ar-TN" })
            {
                var culture = CultureInfo.GetCultureInfo(cultureName);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;

                var val = _validator.Validate(xxeBytes);
                Assert.False(val.IsValid);
                Assert.Contains(val.Errors, e => e.Code == "xml.dtd_prohibited");

                var ex = Assert.Throws<XmlPayloadSecurityException>(() => PlaceholderTeifXmlSerializer.Deserialize(xxeBytes));
                Assert.Equal("xml.dtd_prohibited", ex.Code);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void ValidatorAndDeserialize_RejectCommentsProcessingInstructionsAndEpilogContent()
    {
        var goldenXml = Encoding.UTF8.GetString(_serializer.Serialize(CreateGoldenInvoice()));
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";

        string[] prohibitedCommentOrPiXmls =
        [
            $"{declaration}<!-- prolog comment -->{goldenXml[declaration.Length..]}",
            goldenXml.Replace("<totals>", "<!-- body comment --><totals>", StringComparison.Ordinal),
            $"{declaration}<?xml-stylesheet type=\"text/xsl\" href=\"evil.xsl\"?>{goldenXml[declaration.Length..]}",
            goldenXml.Replace("<totals>", "<?custom-pi data?><totals>", StringComparison.Ordinal)
        ];

        foreach (var xml in prohibitedCommentOrPiXmls)
        {
            var bytes = Encoding.UTF8.GetBytes(xml);
            var valResult = _validator.Validate(bytes);
            Assert.False(valResult.IsValid);
            Assert.Contains(valResult.Errors, e => e.Code == "xml.comments_prohibited");

            var deserializeEx = Assert.Throws<XmlPayloadSecurityException>(() => PlaceholderTeifXmlSerializer.Deserialize(bytes));
            Assert.Equal("xml.comments_prohibited", deserializeEx.Code);
        }

        // Non-whitespace content outside document element
        var trailingTextBytes = Encoding.UTF8.GetBytes(goldenXml + "trailing-non-whitespace");
        var trailingValidation = _validator.Validate(trailingTextBytes);
        Assert.False(trailingValidation.IsValid);
        Assert.Contains(trailingValidation.Errors, e => e.Code == "xml.malformed");

        var trailingDeserializeEx = Assert.Throws<XmlPayloadSecurityException>(() => PlaceholderTeifXmlSerializer.Deserialize(trailingTextBytes));
        Assert.Equal("xml.malformed", trailingDeserializeEx.Code);
    }
}
