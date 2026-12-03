namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using System.Xml.Schema;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

/// <summary>
/// Validates placeholder XML bytes against the embedded placeholder XSD (urn:example:einvoicing:placeholder:v0).
/// Enforces byte cap before parsing, nesting depth cap, structural DTD rejection, and sanitized messages.
/// </summary>
internal sealed class PlaceholderTeifSchemaValidator : ITeifSchemaValidator
{
    private const string EmbeddedSchemaResourceSuffix = "PlaceholderTeifInvoice.v0.xsd";
    private const int MaxErrorsPerValidation = 25;

    private static readonly Lazy<XmlSchemaSet> CompiledSchemaSet = new(LoadEmbeddedSchemaSet, isThreadSafe: true);

    public TeifValidationResult Validate(byte[] xmlBytes)
    {
        if (xmlBytes is null || xmlBytes.Length == 0)
        {
            return new TeifValidationResult(false, [new TeifValidationError("xml.empty", "XML payload must not be empty.")]);
        }

        if (xmlBytes.Length > PlaceholderXmlSecurity.MaxXmlBytes)
        {
            return new TeifValidationResult(
                false,
                [new TeifValidationError("xml.too_large", $"XML payload exceeds maximum permitted size of {PlaceholderXmlSecurity.MaxXmlBytes} bytes.")]);
        }

        var errors = new List<TeifValidationError>();
        using var ms = new MemoryStream(xmlBytes, writable: false);

        var settings = PlaceholderXmlSecurity.CreateSchemaValidatingReaderSettings(
            CompiledSchemaSet.Value,
            (_, args) =>
            {
                if (errors.Count < MaxErrorsPerValidation)
                {
                    errors.Add(SanitizeValidationEvent(args));
                }
            });

        try
        {
            using var reader = XmlReader.Create(ms, settings);
            while (reader.Read())
            {
                PlaceholderXmlSecurity.EnforceNodeSecurity(reader);
            }
        }
        catch (XmlPayloadSecurityException ex)
        {
            errors.Add(new TeifValidationError(ex.Code, ex.Message));
        }
        catch (XmlException ex)
        {
            errors.Add(ClassifyXmlException(xmlBytes, ex));
        }
        catch (XmlSchemaException ex)
        {
            errors.Add(new TeifValidationError(
                "xsd.schema_violation",
                $"XML schema validation failed at line {ex.LineNumber}, position {ex.LinePosition}."));
        }
        catch (ArgumentException)
        {
            errors.Add(new TeifValidationError(
                "xml.malformed",
                "XML payload contains invalid byte encoding (raw content omitted)."));
        }

        return errors.Count == 0
            ? TeifValidationResult.Valid()
            : new TeifValidationResult(false, errors);
    }

    private static XmlSchemaSet LoadEmbeddedSchemaSet()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(EmbeddedSchemaResourceSuffix, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Embedded schema resource '{EmbeddedSchemaResourceSuffix}' was not found.");

        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Unable to open embedded schema resource '{resourceName}'.");

        using var reader = XmlReader.Create(stream, PlaceholderXmlSecurity.CreateReaderSettings());

        var schemaSet = new XmlSchemaSet
        {
            XmlResolver = null
        };
        schemaSet.Add(PlaceholderXmlSecurity.PlaceholderNamespace, reader);
        schemaSet.Compile();
        return schemaSet;
    }

    private static TeifValidationError ClassifyXmlException(byte[] xmlBytes, XmlException ex)
    {
        if (PlaceholderXmlSecurity.ContainsDoctypeDeclaration(xmlBytes))
        {
            return new TeifValidationError("xml.dtd_prohibited", "DTD processing is prohibited.");
        }

        return new TeifValidationError(
            "xml.malformed",
            $"XML parsing failed at line {ex.LineNumber}, position {ex.LinePosition} (raw content omitted).");
    }

    private static TeifValidationError SanitizeValidationEvent(ValidationEventArgs args)
    {
        var line = args.Exception?.LineNumber ?? 0;
        var pos = args.Exception?.LinePosition ?? 0;
        var rawMessage = args.Message ?? string.Empty;

        // Classify error without ever echoing element text values, attributes, or XML snippets.
        if (rawMessage.Contains("invalid child element", StringComparison.OrdinalIgnoreCase) ||
            rawMessage.Contains("incomplete content", StringComparison.OrdinalIgnoreCase))
        {
            return new TeifValidationError(
                "xsd.element_structure",
                $"Schema structure violation (missing or out-of-order element) at line {line}, position {pos}.");
        }

        if (rawMessage.Contains("Could not find schema information", StringComparison.OrdinalIgnoreCase))
        {
            return new TeifValidationError(
                "xsd.undeclared_element",
                $"Undeclared root or namespace element encountered at line {line}, position {pos}.");
        }

        if (rawMessage.Contains("invalid according to its datatype", StringComparison.OrdinalIgnoreCase) ||
            rawMessage.Contains("Pattern constraint failed", StringComparison.OrdinalIgnoreCase) ||
            rawMessage.Contains("Enumeration constraint failed", StringComparison.OrdinalIgnoreCase) ||
            rawMessage.Contains("length", StringComparison.OrdinalIgnoreCase))
        {
            return new TeifValidationError(
                "xsd.invalid_value",
                $"Schema datatype or facet violation at line {line}, position {pos} (value omitted).");
        }

        return new TeifValidationError(
            "xsd.validation_failed",
            $"Schema validation failed at line {line}, position {pos} (content omitted).");
    }
}
