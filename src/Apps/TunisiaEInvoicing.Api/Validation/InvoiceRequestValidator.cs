namespace TunisiaEInvoicing.Api.Validation;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.AspNetCore.Http;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

public static class InvoiceRequestValidator
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;
    private const int MaxLinesPerDocument = 500;
    private const decimal MaxMonetaryOrQuantityValue = 999_999_999m;

    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Draft", "Issued", "Signed", "Submitted", "Registered", "Rejected"
    };

    private static readonly HashSet<string> AllowedKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "Invoice", "CreditNote"
    };

    public static Dictionary<string, string[]> ValidateCreateDraft(CreateDraftInvoiceHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ValidateDraftCore(request.IssueDate, request.Customer, request.Lines);
    }

    public static Dictionary<string, string[]> ValidateReplaceDraft(ReplaceDraftInvoiceHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ValidateDraftCore(request.IssueDate, request.Customer, request.Lines);
    }

    public static Dictionary<string, string[]> ValidateUpsertTenantProfile(UpsertTenantProfileHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(request.LegalName))
        {
            AddError(errors, "legalName", "Legal name is required.");
        }
        else if (request.LegalName.Trim().Length > 200)
        {
            AddError(errors, "legalName", "Legal name must not exceed 200 characters.");
        }

        if (string.IsNullOrWhiteSpace(request.MatriculeFiscal))
        {
            AddError(errors, "matriculeFiscal", "Matricule Fiscal is required.");
        }
        else if (request.MatriculeFiscal.Trim().Length > 20)
        {
            AddError(errors, "matriculeFiscal", "Matricule Fiscal must not exceed 20 characters.");
        }

        if (string.IsNullOrWhiteSpace(request.Address))
        {
            AddError(errors, "address", "Address is required.");
        }
        else if (request.Address.Trim().Length > 250)
        {
            AddError(errors, "address", "Address must not exceed 250 characters.");
        }

        return errors;
    }

    public static Dictionary<string, string[]> ValidateCreateCreditNote(CreateCreditNoteDraftHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        ValidateIssueDate(request.IssueDate, errors);
        ValidateLines(request.Lines, errors);
        return errors;
    }

    public static bool TryParseInvoiceListQuery(
        IQueryCollection query,
        out InvoiceListQuery? parsedQuery,
        out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(query);

        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        parsedQuery = null;

        TryParsePaging(query, errors, out var page, out var pageSize);

        string? status = null;
        var rawStatus = query["status"].ToString();
        if (!string.IsNullOrWhiteSpace(rawStatus))
        {
            var trimmedStatus = rawStatus.Trim();
            if (!AllowedStatuses.Contains(trimmedStatus))
            {
                AddError(errors, "status", "Status filter must be one of: Draft, Issued, Signed, Submitted, Registered, Rejected.");
            }
            else
            {
                status = trimmedStatus;
            }
        }

        string? kind = null;
        var rawKind = query["kind"].ToString();
        if (!string.IsNullOrWhiteSpace(rawKind))
        {
            var trimmedKind = rawKind.Trim();
            if (!AllowedKinds.Contains(trimmedKind))
            {
                AddError(errors, "kind", "Kind filter must be one of: Invoice, CreditNote.");
            }
            else
            {
                kind = trimmedKind;
            }
        }

        DateOnly? issueDateFrom = null;
        var rawFrom = query["issueDateFrom"].ToString();
        if (!string.IsNullOrWhiteSpace(rawFrom))
        {
            if (!DateOnly.TryParseExact(rawFrom.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedFrom))
            {
                AddError(errors, "issueDateFrom", "issueDateFrom must be an ISO 8601 date (YYYY-MM-DD).");
            }
            else
            {
                issueDateFrom = parsedFrom;
            }
        }

        DateOnly? issueDateTo = null;
        var rawTo = query["issueDateTo"].ToString();
        if (!string.IsNullOrWhiteSpace(rawTo))
        {
            if (!DateOnly.TryParseExact(rawTo.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTo))
            {
                AddError(errors, "issueDateTo", "issueDateTo must be an ISO 8601 date (YYYY-MM-DD).");
            }
            else
            {
                issueDateTo = parsedTo;
            }
        }

        if (issueDateFrom.HasValue && issueDateTo.HasValue && issueDateFrom.Value > issueDateTo.Value)
        {
            AddError(errors, "issueDateFrom", "issueDateFrom must not be later than issueDateTo.");
        }

        string? customerName = null;
        var rawCustomerName = query["customerName"].ToString();
        if (!string.IsNullOrWhiteSpace(rawCustomerName))
        {
            var trimmedCustomer = rawCustomerName.Trim();
            if (trimmedCustomer.Length > 200)
            {
                AddError(errors, "customerName", "customerName filter must not exceed 200 characters.");
            }
            else
            {
                customerName = trimmedCustomer;
            }
        }

        if (errors.Count > 0)
        {
            return false;
        }

        parsedQuery = new InvoiceListQuery(status, kind, issueDateFrom, issueDateTo, customerName, page, pageSize);
        return true;
    }

    public static bool TryParseAuditListQuery(
        IQueryCollection query,
        out AuditLogQuery? parsedQuery,
        out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(query);

        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        parsedQuery = null;

        TryParsePaging(query, errors, out var page, out var pageSize);

        string? entityType = null;
        var rawEntityType = query["entityType"].ToString();
        if (!string.IsNullOrWhiteSpace(rawEntityType))
        {
            var trimmed = rawEntityType.Trim();
            if (trimmed.Length > 100)
            {
                AddError(errors, "entityType", "entityType must not exceed 100 characters.");
            }
            else
            {
                entityType = trimmed;
            }
        }

        string? entityId = null;
        var rawEntityId = query["entityId"].ToString();
        if (!string.IsNullOrWhiteSpace(rawEntityId))
        {
            var trimmed = rawEntityId.Trim();
            if (trimmed.Length > 100)
            {
                AddError(errors, "entityId", "entityId must not exceed 100 characters.");
            }
            else
            {
                entityId = trimmed;
            }
        }

        DateTimeOffset? from = null;
        var rawFrom = query["from"].ToString();
        if (!string.IsNullOrWhiteSpace(rawFrom))
        {
            if (!DateTimeOffset.TryParse(
                rawFrom.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal,
                out var parsedFrom))
            {
                AddError(errors, "from", "from must be a valid ISO 8601 timestamp.");
            }
            else
            {
                from = parsedFrom.ToUniversalTime();
            }
        }

        DateTimeOffset? to = null;
        var rawTo = query["to"].ToString();
        if (!string.IsNullOrWhiteSpace(rawTo))
        {
            if (!DateTimeOffset.TryParse(
                rawTo.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal,
                out var parsedTo))
            {
                AddError(errors, "to", "to must be a valid ISO 8601 timestamp.");
            }
            else
            {
                to = parsedTo.ToUniversalTime();
            }
        }

        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            AddError(errors, "from", "from timestamp must not be later than to timestamp.");
        }

        if (errors.Count > 0)
        {
            return false;
        }

        parsedQuery = new AuditLogQuery(entityType, entityId, from, to, page, pageSize);
        return true;
    }

    private static Dictionary<string, string[]> ValidateDraftCore(
        DateOnly? issueDate,
        InvoiceCustomerRequest? customer,
        IReadOnlyList<InvoiceLineRequest>? lines)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        ValidateIssueDate(issueDate, errors);

        if (customer is null)
        {
            AddError(errors, "customer", "Customer details are required.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(customer.Name))
            {
                AddError(errors, "customer.name", "Customer name is required.");
            }
            else if (customer.Name.Trim().Length > 200)
            {
                AddError(errors, "customer.name", "Customer name must not exceed 200 characters.");
            }

            if (string.IsNullOrWhiteSpace(customer.Address))
            {
                AddError(errors, "customer.address", "Customer address is required.");
            }
            else if (customer.Address.Trim().Length > 250)
            {
                AddError(errors, "customer.address", "Customer address must not exceed 250 characters.");
            }

            if (!string.IsNullOrWhiteSpace(customer.MatriculeFiscal) &&
                customer.MatriculeFiscal.Trim().Length > 20)
            {
                AddError(errors, "customer.matriculeFiscal", "Customer Matricule Fiscal must not exceed 20 characters.");
            }
        }

        ValidateLines(lines, errors);
        return errors;
    }

    private static void ValidateIssueDate(DateOnly? issueDate, Dictionary<string, string[]> errors)
    {
        if (!issueDate.HasValue || issueDate.Value == default)
        {
            AddError(errors, "issueDate", "Issue date is required.");
            return;
        }

        if (issueDate.Value.Year is < 2000 or > 2999)
        {
            AddError(errors, "issueDate", "Issue date year must be between 2000 and 2999.");
        }
    }

    private static void ValidateLines(IReadOnlyList<InvoiceLineRequest>? lines, Dictionary<string, string[]> errors)
    {
        if (lines is null || lines.Count == 0)
        {
            AddError(errors, "lines", "At least one invoice line is required.");
            return;
        }

        if (lines.Count > MaxLinesPerDocument)
        {
            AddError(errors, "lines", $"An invoice cannot contain more than {MaxLinesPerDocument} lines.");
            return;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line is null)
            {
                AddError(errors, $"lines[{i}]", "Line item must not be null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(line.Description))
            {
                AddError(errors, $"lines[{i}].description", "Line description is required.");
            }
            else if (line.Description.Trim().Length > 500)
            {
                AddError(errors, $"lines[{i}].description", "Line description must not exceed 500 characters.");
            }

            if (!line.Quantity.HasValue)
            {
                AddError(errors, $"lines[{i}].quantity", "Quantity is required.");
            }
            else
            {
                var qty = line.Quantity.Value;
                if (qty <= 0m)
                {
                    AddError(errors, $"lines[{i}].quantity", "Quantity must be greater than zero.");
                }
                else if (qty > MaxMonetaryOrQuantityValue)
                {
                    AddError(errors, $"lines[{i}].quantity", "Quantity exceeds allowed maximum.");
                }
                else if (!HasAtMostThreeDecimals(qty))
                {
                    AddError(errors, $"lines[{i}].quantity", "Quantity cannot have more than 3 decimal places (ASSUMPTION A18).");
                }
            }

            if (!line.UnitPriceExclTax.HasValue)
            {
                AddError(errors, $"lines[{i}].unitPriceExclTax", "Unit price excluding tax is required.");
            }
            else
            {
                var price = line.UnitPriceExclTax.Value;
                if (price < 0m)
                {
                    AddError(errors, $"lines[{i}].unitPriceExclTax", "Unit price excluding tax cannot be negative.");
                }
                else if (price > MaxMonetaryOrQuantityValue)
                {
                    AddError(errors, $"lines[{i}].unitPriceExclTax", "Unit price excluding tax exceeds allowed maximum.");
                }
                else if (!HasAtMostThreeDecimals(price))
                {
                    AddError(errors, $"lines[{i}].unitPriceExclTax", "Unit price excluding tax cannot have more than 3 decimal places (ASSUMPTION A18).");
                }
            }

            if (!line.VatRate.HasValue)
            {
                AddError(errors, $"lines[{i}].vatRate", "VAT rate is required.");
            }
            else
            {
                var vat = line.VatRate.Value;
                if (vat < 0m || vat > 1m)
                {
                    AddError(errors, $"lines[{i}].vatRate", "VAT rate must be between 0 and 1.");
                }
                else if (!HasAtMostThreeDecimals(vat))
                {
                    AddError(errors, $"lines[{i}].vatRate", "VAT rate cannot have more than 3 decimal places.");
                }
            }
        }
    }

    private static void TryParsePaging(
        IQueryCollection query,
        Dictionary<string, string[]> errors,
        out int page,
        out int pageSize)
    {
        page = 1;
        pageSize = DefaultPageSize;

        var rawPage = query["page"].ToString();
        if (!string.IsNullOrWhiteSpace(rawPage))
        {
            if (!int.TryParse(rawPage.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPage) || parsedPage < 1)
            {
                AddError(errors, "page", "page must be an integer greater than or equal to 1.");
            }
            else
            {
                page = parsedPage;
            }
        }

        var rawPageSize = query["pageSize"].ToString();
        if (!string.IsNullOrWhiteSpace(rawPageSize))
        {
            if (!int.TryParse(rawPageSize.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPageSize) ||
                parsedPageSize < 1 ||
                parsedPageSize > MaxPageSize)
            {
                AddError(errors, "pageSize", $"pageSize must be an integer between 1 and {MaxPageSize}.");
            }
            else
            {
                pageSize = parsedPageSize;
            }
        }
    }

    private static bool HasAtMostThreeDecimals(decimal value) => decimal.Round(value, 3) == value;

    private static void AddError(Dictionary<string, string[]> errors, string field, string message)
    {
        if (errors.TryGetValue(field, out var existing))
        {
            errors[field] = [.. existing, message];
        }
        else
        {
            errors[field] = [message];
        }
    }
}
