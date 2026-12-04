namespace TunisiaEInvoicing.MockTtnGateway;

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

internal sealed record ParsedMockInvoiceXml(string InvoiceNumber, string DocumentSha256);

internal sealed class MockTtnXmlValidationException : Exception
{
    public string Code { get; }
    public int HttpStatusCode { get; }

    public MockTtnXmlValidationException(int httpStatusCode, string code)
        : base(code)
    {
        HttpStatusCode = httpStatusCode;
        Code = code;
    }
}

/// <summary>
/// Hardened XML parser for the Mock TTN Gateway (2 MiB cap, DTD prohibited, resolver null,
/// no comments or processing instructions, max element depth 64, placeholder root only).
/// Explicitly does NOT validate XMLDSig: the mock trusts the sender, while sender-side
/// verification is the Submission module's responsibility.
/// </summary>
internal static class MockTtnXmlParser
{
    private static readonly Encoding Utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static ParsedMockInvoiceXml Parse(byte[] xmlBytes)
    {
        ArgumentNullException.ThrowIfNull(xmlBytes);

        if (xmlBytes.Length == 0)
        {
            throw new MockTtnXmlValidationException(400, "mock_ttn.xml_empty");
        }

        if (xmlBytes.Length > MockTtnProtocolConstants.MaxXmlBytes)
        {
            throw new MockTtnXmlValidationException(413, "mock_ttn.payload_too_large");
        }

        try
        {
            _ = Utf8Strict.GetString(xmlBytes);
        }
        catch (DecoderFallbackException)
        {
            throw new MockTtnXmlValidationException(400, "mock_ttn.xml_malformed");
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MockTtnProtocolConstants.MaxXmlBytes,
            ConformanceLevel = ConformanceLevel.Document,
            IgnoreComments = false,
            IgnoreProcessingInstructions = false,
            CloseInput = false
        };

        var sawRoot = false;
        string? invoiceNumber = null;
        var inDocumentHeader = false;
        var headerDepth = -1;
        var readingNumber = false;
        var numberBuffer = new StringBuilder();

        try
        {
            using var ms = new MemoryStream(xmlBytes, writable: false);
            using var reader = XmlReader.Create(ms, settings);

            while (reader.Read())
            {
                if (reader.Depth > MockTtnProtocolConstants.MaxXmlElementDepth)
                {
                    throw new MockTtnXmlValidationException(400, "mock_ttn.xml_depth_exceeded");
                }

                switch (reader.NodeType)
                {
                    case XmlNodeType.DocumentType:
                        throw new MockTtnXmlValidationException(400, "mock_ttn.dtd_prohibited");

                    case XmlNodeType.Comment:
                    case XmlNodeType.ProcessingInstruction:
                        throw new MockTtnXmlValidationException(400, "mock_ttn.xml_comments_prohibited");

                    case XmlNodeType.Element:
                        if (reader.Depth == 0)
                        {
                            if (sawRoot)
                            {
                                throw new MockTtnXmlValidationException(400, "mock_ttn.xml_malformed");
                            }

                            sawRoot = true;
                            if (!string.Equals(reader.LocalName, MockTtnProtocolConstants.RootElementName, StringComparison.Ordinal) ||
                                !string.Equals(reader.NamespaceURI, MockTtnProtocolConstants.PlaceholderNamespace, StringComparison.Ordinal))
                            {
                                throw new MockTtnXmlValidationException(400, "mock_ttn.invalid_root_element");
                            }
                        }
                        else if (reader.Depth == 1 &&
                                 string.Equals(reader.LocalName, "documentHeader", StringComparison.Ordinal) &&
                                 string.Equals(reader.NamespaceURI, MockTtnProtocolConstants.PlaceholderNamespace, StringComparison.Ordinal))
                        {
                            if (!reader.IsEmptyElement)
                            {
                                inDocumentHeader = true;
                                headerDepth = reader.Depth;
                            }
                        }
                        else if (inDocumentHeader &&
                                 reader.Depth == headerDepth + 1 &&
                                 string.Equals(reader.LocalName, "number", StringComparison.Ordinal) &&
                                 string.Equals(reader.NamespaceURI, MockTtnProtocolConstants.PlaceholderNamespace, StringComparison.Ordinal))
                        {
                            if (!reader.IsEmptyElement && invoiceNumber is null)
                            {
                                readingNumber = true;
                                numberBuffer.Clear();
                            }
                        }
                        break;

                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                        if (!sawRoot || reader.Depth == 0)
                        {
                            throw new MockTtnXmlValidationException(400, "mock_ttn.xml_malformed");
                        }

                        if (readingNumber)
                        {
                            numberBuffer.Append(reader.Value);
                            if (numberBuffer.Length > 128)
                            {
                                throw new MockTtnXmlValidationException(400, "mock_ttn.invalid_invoice_number");
                            }
                        }
                        break;

                    case XmlNodeType.EndElement:
                        if (readingNumber && reader.Depth == headerDepth + 1)
                        {
                            readingNumber = false;
                            invoiceNumber = numberBuffer.ToString().Trim();
                        }
                        else if (inDocumentHeader && reader.Depth == headerDepth)
                        {
                            inDocumentHeader = false;
                            headerDepth = -1;
                        }
                        break;
                }
            }
        }
        catch (MockTtnXmlValidationException)
        {
            throw;
        }
        catch (XmlException ex)
        {
            // Structural DTD detection only for error classification after DtdProcessing.Prohibit triggers.
            if (ContainsDoctypeDeclaration(xmlBytes))
            {
                throw new MockTtnXmlValidationException(400, "mock_ttn.dtd_prohibited");
            }

            _ = ex;
            throw new MockTtnXmlValidationException(400, "mock_ttn.xml_malformed");
        }

        if (!sawRoot || string.IsNullOrWhiteSpace(invoiceNumber))
        {
            throw new MockTtnXmlValidationException(400, "mock_ttn.invalid_invoice_number");
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(xmlBytes));
        return new ParsedMockInvoiceXml(invoiceNumber, sha256);
    }

    private static bool ContainsDoctypeDeclaration(byte[] xmlBytes)
    {
        try
        {
            var probeSettings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Parse,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024,
                MaxCharactersInDocument = MockTtnProtocolConstants.MaxXmlBytes,
                ConformanceLevel = ConformanceLevel.Document
            };
            using var ms = new MemoryStream(xmlBytes, writable: false);
            using var reader = XmlReader.Create(ms, probeSettings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.DocumentType)
                {
                    return true;
                }
            }
        }
        catch (XmlException)
        {
            // Fallback raw prefix scan only after strict Parse failure
            var text = Encoding.UTF8.GetString(xmlBytes);
            return text.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
