namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using System;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Schema;

internal sealed class XmlPayloadSecurityException : InvalidOperationException
{
    public string Code { get; }

    public XmlPayloadSecurityException(string code, string message)
        : base(message)
    {
        Code = code;
    }
}

/// <summary>
/// Centralized XML parsing, serialization, and schema-hardening configuration for Compliance.Teif.
/// Prohibits DTDs, entity expansion, unbounded depth, oversized payloads, and external URI resolution.
/// </summary>
internal static class PlaceholderXmlSecurity
{
    public const string PlaceholderNamespace = "urn:example:einvoicing:placeholder:v0";
    public const string RootElementName = "PlaceholderTeifInvoice";

    /// <summary>
    /// Byte and character cap derived from domain limits: 500 max lines x (~500 char description worst-case
    /// XML-escaped to ~3,000 chars + ~200 chars tags/decimals) ≈ 1.6M chars, plus party/header/summary bounds
    /// (~10 KB) and enveloped XMLDSig certificate (~12 KB). 2 MiB (2,097,152 bytes / chars) covers worst-case
    /// UTF-8 multi-byte or XML-escaped legal invoices cleanly while bounding memory against DoS.
    /// </summary>
    public const int MaxXmlBytes = 2_097_152;
    public const long MaxXmlCharacters = 2_097_152;
    public const int MaxXmlElementDepth = 64;

    public static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static XmlReaderSettings CreateReaderSettings()
    {
        return new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxXmlCharacters,
            ConformanceLevel = ConformanceLevel.Document,
            CloseInput = false,
            IgnoreComments = false,
            IgnoreProcessingInstructions = false
        };
    }

    public static XmlReaderSettings CreateSchemaValidatingReaderSettings(
        XmlSchemaSet schemaSet,
        ValidationEventHandler validationHandler)
    {
        ArgumentNullException.ThrowIfNull(schemaSet);
        ArgumentNullException.ThrowIfNull(validationHandler);

        var settings = CreateReaderSettings();
        settings.ValidationType = ValidationType.Schema;
        settings.Schemas = schemaSet;
        // Explicitly do NOT set ProcessSchemaLocation or AllowXmlAttributes
        settings.ValidationFlags = XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += validationHandler;
        return settings;
    }

    public static void EnsureWithinByteCap(byte[] xmlBytes)
    {
        if (xmlBytes.Length > MaxXmlBytes)
        {
            throw new XmlPayloadSecurityException(
                "xml.too_large",
                $"XML payload exceeds the maximum permitted size of {MaxXmlBytes} bytes.");
        }
    }

    /// <summary>
    /// Structural DTD detection without inspecting localized exception message text.
    /// Called only after the strict <see cref="CreateReaderSettings"/> (<c>DtdProcessing.Prohibit</c>)
    /// pass rejects an input, so disabling DTD prohibition causes tests to fail non-vacuously.
    /// </summary>
    public static bool ContainsDoctypeDeclaration(byte[] xmlBytes)
    {
        if (xmlBytes.Length == 0 || xmlBytes.Length > MaxXmlBytes)
        {
            return false;
        }

        var detectSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = MaxXmlCharacters,
            ConformanceLevel = ConformanceLevel.Document,
            CloseInput = false
        };

        try
        {
            using var ms = new MemoryStream(xmlBytes, writable: false);
            using var reader = XmlReader.Create(ms, detectSettings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.DocumentType)
                {
                    return true;
                }

                if (reader.NodeType == XmlNodeType.Element)
                {
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException)
        {
            return false;
        }

        return false;
    }

    public static void EnforceNodeSecurity(XmlReader reader, int maxDepth = MaxXmlElementDepth)
    {
        if (reader.NodeType is XmlNodeType.Comment or XmlNodeType.ProcessingInstruction)
        {
            throw new XmlPayloadSecurityException(
                "xml.comments_prohibited",
                "XML comments and processing instructions are prohibited.");
        }

        if (reader.Depth > maxDepth)
        {
            throw new XmlPayloadSecurityException(
                "xml.depth_exceeded",
                $"XML nesting depth exceeds maximum permitted depth of {maxDepth}.");
        }

        if (reader.Depth == 0 &&
            reader.NodeType is not (XmlNodeType.XmlDeclaration
                or XmlNodeType.Element
                or XmlNodeType.EndElement
                or XmlNodeType.Whitespace
                or XmlNodeType.SignificantWhitespace
                or XmlNodeType.None))
        {
            throw new XmlPayloadSecurityException(
                "xml.malformed",
                "Unexpected non-whitespace content outside the document element.");
        }
    }

    public static XmlDocument LoadHardenedXmlDocument(byte[] xmlBytes)
    {
        EnsureWithinByteCap(xmlBytes);

        using var ms = new MemoryStream(xmlBytes, writable: false);
        using var innerReader = XmlReader.Create(ms, CreateReaderSettings());
        using var depthReader = new DepthBoundedXmlReader(innerReader, MaxXmlElementDepth);

        var doc = new XmlDocument
        {
            PreserveWhitespace = true,
            XmlResolver = null
        };

        try
        {
            doc.Load(depthReader);
        }
        catch (XmlException)
        {
            if (ContainsDoctypeDeclaration(xmlBytes))
            {
                throw new XmlPayloadSecurityException("xml.dtd_prohibited", "DTD processing is prohibited.");
            }

            throw new XmlPayloadSecurityException("xml.malformed", "XML document is malformed.");
        }

        foreach (XmlNode topLevelNode in doc.ChildNodes)
        {
            if (topLevelNode.NodeType is XmlNodeType.Comment or XmlNodeType.ProcessingInstruction)
            {
                throw new XmlPayloadSecurityException(
                    "xml.comments_prohibited",
                    "XML comments and processing instructions are prohibited.");
            }

            if (ReferenceEquals(topLevelNode, doc.DocumentElement) ||
                topLevelNode.NodeType is XmlNodeType.XmlDeclaration
                    or XmlNodeType.Whitespace
                    or XmlNodeType.SignificantWhitespace)
            {
                continue;
            }

            throw new XmlPayloadSecurityException(
                "xml.malformed",
                "Unexpected non-whitespace content outside the document element.");
        }

        return doc;
    }

    /// <summary>
    /// Validates text content against XML 1.0 character rules:
    /// permits printable BMP Unicode, \t (0x09), \n (0x0A), \r (0x0D), and well-formed UTF-16 surrogate pairs
    /// (supplementary scalar values U+10000..U+10FFFF); deterministically rejects C0/C1 controls (except \t/\n/\r),
    /// DEL (0x7F), XML noncharacters U+FFFE/U+FFFF, and any lone or reversed UTF-16 surrogates.
    /// </summary>
    public static void ValidateSafeText(string? value, string fieldName, int maxLength, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
            {
                throw new ArgumentException($"Field '{fieldName}' is required.", nameof(value));
            }

            return;
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentException($"Field '{fieldName}' exceeds maximum length of {maxLength} characters.", nameof(value));
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw new ArgumentException($"Field '{fieldName}' contains an unpaired UTF-16 surrogate.", nameof(value));
                }

                i++;
                continue;
            }

            if (char.IsLowSurrogate(ch))
            {
                throw new ArgumentException($"Field '{fieldName}' contains an unpaired UTF-16 surrogate.", nameof(value));
            }

            if (IsDisallowedXmlCharacter(ch))
            {
                throw new ArgumentException($"Field '{fieldName}' contains disallowed XML or control characters.", nameof(value));
            }
        }
    }

    private static bool IsDisallowedXmlCharacter(char ch)
    {
        if (ch < 0x20)
        {
            return ch is not ('\t' or '\n' or '\r');
        }

        return (ch is >= '\x7F' and <= '\x9F') || ch is '\uFFFE' or '\uFFFF';
    }

    private sealed class DepthBoundedXmlReader : XmlReader
    {
        private readonly XmlReader _inner;
        private readonly int _maxDepth;

        public DepthBoundedXmlReader(XmlReader inner, int maxDepth)
        {
            _inner = inner;
            _maxDepth = maxDepth;
        }

        public override bool Read()
        {
            if (!_inner.Read())
            {
                return false;
            }

            EnforceNodeSecurity(_inner, _maxDepth);
            return true;
        }

        public override int AttributeCount => _inner.AttributeCount;
        public override string BaseURI => _inner.BaseURI;
        public override int Depth => _inner.Depth;
        public override bool EOF => _inner.EOF;
        public override bool IsEmptyElement => _inner.IsEmptyElement;
        public override string LocalName => _inner.LocalName;
        public override string NamespaceURI => _inner.NamespaceURI;
        public override XmlNameTable NameTable => _inner.NameTable;
        public override XmlNodeType NodeType => _inner.NodeType;
        public override string Prefix => _inner.Prefix;
        public override ReadState ReadState => _inner.ReadState;
        public override string Value => _inner.Value;
        public override string GetAttribute(int i) => _inner.GetAttribute(i);
        public override string? GetAttribute(string name) => _inner.GetAttribute(name);
        public override string? GetAttribute(string name, string? namespaceURI) => _inner.GetAttribute(name, namespaceURI);
        public override string? LookupNamespace(string prefix) => _inner.LookupNamespace(prefix);
        public override bool MoveToAttribute(string name) => _inner.MoveToAttribute(name);
        public override bool MoveToAttribute(string name, string? ns) => _inner.MoveToAttribute(name, ns);
        public override bool MoveToElement() => _inner.MoveToElement();
        public override bool MoveToFirstAttribute() => _inner.MoveToFirstAttribute();
        public override bool MoveToNextAttribute() => _inner.MoveToNextAttribute();
        public override bool ReadAttributeValue() => _inner.ReadAttributeValue();
        public override void ResolveEntity() => _inner.ResolveEntity();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
