namespace TunisiaEInvoicing.Modules.Documents;

using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

internal sealed partial class InvoicePdfService : IInvoicePdfService
{
    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogPdfGenerationFailed =
        LoggerMessage.Define<Guid, Guid, string>(
            LogLevel.Error,
            new EventId(8001, nameof(InvoicePdfService)),
            "PDF generation failed for invoice {InvoiceId} in tenant {TenantId} with exception type {ExceptionType}.");

    private readonly IInvoicePdfReadService _invoicePdfReadService;
    private readonly ITenantContext _tenantContext;
    private readonly IOptions<DocumentsOptions> _options;
    private readonly ILogger<InvoicePdfService> _logger;
    private readonly Func<InvoicePdfProjectionDto, byte[], DocumentsOptions, byte[]> _renderPdf;

    [ActivatorUtilitiesConstructor]
    public InvoicePdfService(
        IInvoicePdfReadService invoicePdfReadService,
        ITenantContext tenantContext,
        IOptions<DocumentsOptions> options,
        ILogger<InvoicePdfService> logger)
        : this(
            invoicePdfReadService,
            tenantContext,
            options,
            logger,
            QuestPdfInvoiceDocumentRenderer.Render)
    {
    }

    internal InvoicePdfService(
        IInvoicePdfReadService invoicePdfReadService,
        ITenantContext tenantContext,
        IOptions<DocumentsOptions> options,
        ILogger<InvoicePdfService> logger,
        Func<InvoicePdfProjectionDto, byte[], DocumentsOptions, byte[]> renderPdf)
    {
        _invoicePdfReadService = invoicePdfReadService ?? throw new ArgumentNullException(nameof(invoicePdfReadService));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _renderPdf = renderPdf ?? throw new ArgumentNullException(nameof(renderPdf));
    }

    public async Task<GeneratedInvoicePdfDto?> GenerateInvoicePdfAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantContext.CurrentTenantId.Value;

        var projection = await _invoicePdfReadService.GetPdfProjectionAsync(invoiceId, cancellationToken);
        if (projection is null)
        {
            return null;
        }

        if (!SafeInvoiceNumberRegex().IsMatch(projection.Number))
        {
            throw new InvoicePdfGenerationException("Invoice number format is invalid for attachment filename.");
        }

        var cfg = _options.Value;
        if (projection.Lines.Count > cfg.MaxLines)
        {
            throw new InvoicePdfLineLimitExceededException(cfg.MaxLines);
        }

        try
        {
            var qrPayloadJson = MockQrPayloadBuilder.Serialize(projection);
            var qrPngBytes = MockQrCodeGenerator.GeneratePng(qrPayloadJson);

            // QuestPDF GeneratePdf() is synchronous and does not accept a CancellationToken.
            // Task.Run + WaitAsync bounds request wait latency (returning a generic 500 on TimeoutException),
            // while abandoned synchronous Skia render work continues until completion.
            var pdfBytes = await Task.Run(
                () => _renderPdf(projection, qrPngBytes, cfg),
                CancellationToken.None)
                .WaitAsync(cfg.MaxGenerationTime, cancellationToken);

            if (pdfBytes.Length == 0 || pdfBytes.Length > cfg.MaxPdfBytes)
            {
                throw new InvoicePdfGenerationException($"Generated PDF byte size {pdfBytes.Length} is out of bounds.");
            }

            return new GeneratedInvoicePdfDto(
                projection.Number,
                $"{projection.Number}.pdf",
                pdfBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            LogPdfGenerationFailed(_logger, invoiceId, tenantId, ex.GetType().FullName ?? ex.GetType().Name, null);
            throw new InvoicePdfGenerationException("PDF generation timed out.", ex);
        }
        catch (InvoicePdfLineLimitExceededException)
        {
            throw;
        }
        catch (InvoicePdfGenerationException ex)
        {
            LogPdfGenerationFailed(_logger, invoiceId, tenantId, ex.GetType().FullName ?? ex.GetType().Name, null);
            throw;
        }
        catch (Exception ex)
        {
            LogPdfGenerationFailed(_logger, invoiceId, tenantId, ex.GetType().FullName ?? ex.GetType().Name, null);
            throw new InvoicePdfGenerationException("Unexpected failure while generating the invoice PDF.", ex);
        }
    }

    [GeneratedRegex("^[A-Z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeInvoiceNumberRegex();
}
