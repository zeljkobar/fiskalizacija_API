using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using Summa.Fiscal.Api.Contracts;
using Summa.Fiscal.Api.Middleware;
using Summa.Fiscal.Application.Invoices;
using Summa.Fiscal.Application.Abstractions;
using Summa.Fiscal.Api.Security;
using Summa.Fiscal.Domain.Invoices;
using Summa.Fiscal.Infrastructure.Fiscalization.V5;
using Summa.Fiscal.Application.Onboarding;
using Summa.Fiscal.Application.Admin;

namespace Summa.Fiscal.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/fiscal/invoices")]
public sealed class FiscalInvoicesController(
    IFiscalInvoiceApplicationService applicationService,
    IFiscalInvoiceSubmissionServiceV5 submissionService,
    IFiscalAccessAuthorizer accessAuthorizer,
    IFiscalOnboardingService onboardingService) : ControllerBase
{
    private const string IdempotencyHeader = "Idempotency-Key";

    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<FiscalInvoiceResult>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create(
        [FromBody] CreateFiscalInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesCreate, request.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        var idempotencyKey = Request.Headers[IdempotencyHeader].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
        {
            var error = new ApiError(
                "IDEMPOTENCY_KEY_REQUIRED",
                $"Header {IdempotencyHeader} je obavezan i može imati najviše 200 znakova.",
                []);
            return BadRequest(ApiResponse<object>.Fail(error, correlationId));
        }

        var command = new CreateFiscalInvoiceCommand(
            request.CompanyId,
            request.BusinessUnitId,
            request.DeviceId,
            request.OperatorId,
            request.InvoiceType,
            request.InvoiceNumber,
            request.IssueDateTime,
            request.Currency,
            request.Buyer is null ? null : new CreateFiscalBuyer(
                request.Buyer.IdentificationType,
                request.Buyer.IdentificationNumber,
                request.Buyer.Name,
                request.Buyer.Address,
                request.Buyer.Town,
                request.Buyer.Country,
                request.Buyer.TaxIdentificationCode),
            request.SupplyPeriodStart,
            request.SupplyPeriodEnd,
            request.PaymentDeadline,
            (request.Items ?? [])
                .Select(item => new CreateFiscalInvoiceItem(
                    item.Name,
                    item.Quantity,
                    item.UnitPrice,
                    item.VatRate,
                    item.ItemCode,
                    item.UnitOfMeasure,
                    item.DiscountAmount))
                .ToArray(),
            (request.Payments ?? [])
                .Select(payment => new CreateFiscalPayment(
                    payment.PaymentType,
                    payment.Amount,
                    payment.Reference,
                    payment.AdvanceInvoiceId))
                .ToArray(),
            idempotencyKey,
            correlationId,
            Actor());

        var result = await applicationService.CreateAsync(command, cancellationToken);
        return AcceptedAtAction(
            nameof(GetById),
            new { id = result.Id },
            ApiResponse<FiscalInvoiceResult>.Ok(result, correlationId));
    }

    [HttpGet("{id:guid}")]
    [AllowPlatformFiscalReader]
    [ProducesResponseType(typeof(ApiResponse<FiscalInvoiceResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var result = await applicationService.GetAsync(id, cancellationToken);

        if (result is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }

        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesRead, result.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        await AttachDiagnosticsAsync(result, result.Id, result.CompanyId, full: true, cancellationToken);
        return Ok(ApiResponse<FiscalInvoiceResult>.Ok(result, correlationId));
    }

    [HttpGet("{id:guid}/status")]
    [AllowPlatformFiscalReader]
    [ProducesResponseType(typeof(ApiResponse<FiscalInvoiceStatusResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStatus(Guid id, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var result = await applicationService.GetStatusAsync(id, cancellationToken);

        if (result is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }

        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesRead, result.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        await AttachDiagnosticsAsync(result, result.Id, result.CompanyId, full: false, cancellationToken);
        return Ok(ApiResponse<FiscalInvoiceStatusResult>.Ok(result, correlationId));
    }

    [HttpGet("{id:guid}/storno")]
    [ProducesResponseType(typeof(ApiResponse<FiscalInvoiceResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStorno(Guid id, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var original = await applicationService.GetAsync(id, cancellationToken);
        if (original is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesRead, original.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        var storno = await applicationService.GetStornoForOriginalAsync(id, cancellationToken);
        return storno is null
            ? NotFound(ApiResponse<object>.Fail(
                new("STORNO_NOT_FOUND", "Za ovaj račun još ne postoji storno dokument.", []),
                correlationId))
            : Ok(ApiResponse<FiscalInvoiceResult>.Ok(storno, correlationId));
    }

    [HttpGet("{id:guid}/advance-balance")]
    [ProducesResponseType(typeof(ApiResponse<AdvanceBalanceResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> GetAdvanceBalance(
        Guid id,
        CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var invoice = await applicationService.GetAsync(id, cancellationToken);
        if (invoice is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesRead, invoice.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }
        if (invoice.InvoiceType != InvoiceType.Advance || string.IsNullOrWhiteSpace(invoice.Iic))
        {
            return Conflict(ApiResponse<object>.Fail(
                new(
                    "ADVANCE_BALANCE_NOT_AVAILABLE",
                    "Stanje korišćenja dostupno je samo za fiskalizovani avansni račun.",
                    []),
                correlationId));
        }

        var result = await applicationService.GetAdvanceBalanceAsync(id, cancellationToken);
        return result is null
            ? NotFound(NotFoundResponse(correlationId))
            : Ok(ApiResponse<AdvanceBalanceResult>.Ok(result, correlationId));
    }

    [HttpGet("{id:guid}/qr")]
    [AllowPlatformFiscalReader]
    [ProducesResponseType(typeof(ApiResponse<FiscalInvoiceQrResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> GetQrCodeData(Guid id, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var result = await applicationService.GetAsync(id, cancellationToken);

        if (result is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }

        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesRead, result.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        if (result.Status != FiscalStatus.Fiscalized ||
            string.IsNullOrWhiteSpace(result.QrCodeData))
        {
            return Conflict(ApiResponse<object>.Fail(
                new(
                    "FISCAL_QR_NOT_AVAILABLE",
                    "QR podatak još nije dostupan za ovaj račun.",
                    []),
                correlationId));
        }

        return Ok(ApiResponse<FiscalInvoiceQrResult>.Ok(
            new(result.Id, result.Iic!, result.Jikr!, result.QrCodeData),
            correlationId));
    }

    [HttpPost("{id:guid}/check-fiscalization")]
    public async Task<IActionResult> CheckFiscalization(Guid id, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var existing = await applicationService.GetAsync(id, cancellationToken);
        if (existing == null) return NotFound(NotFoundResponse(correlationId));
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesFiscalize, existing.CompanyId))
            return ForbiddenResponse(correlationId);
        var review = await submissionService.ReviewAsync(id, correlationId, cancellationToken);
        return review == null ? NotFound(NotFoundResponse(correlationId)) :
            Ok(ApiResponse<FiscalReviewV5>.Ok(review, correlationId));
    }

    [HttpPost("{id:guid}/fiscalize")]
    [ProducesResponseType(
        typeof(ApiResponse<FiscalInvoiceSubmissionResultV5>),
        StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Fiscalize(
        Guid id,
        [FromBody] FiscalizeStoredInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var existing = await applicationService.GetAsync(id, cancellationToken);
        if (existing is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }
        if (!accessAuthorizer.HasAccess(
                User,
                FiscalApiPermissions.InvoicesFiscalize,
                existing.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        var company = await onboardingService.GetCompanyAsync(existing.CompanyId, cancellationToken);
        var expectedConfirmation = string.Equals(company.Environment, "Production", StringComparison.Ordinal)
            ? $"FISCALIZE_PRODUCTION:{company.Tin}:{id:D}"
            : $"FISCALIZE_TEST:{id:D}";
        if (request.RetryExchangeId is Guid previous)
            expectedConfirmation = $"RETRY:{previous:D}:{expectedConfirmation}";
        if (!string.Equals(request.Confirmation, expectedConfirmation, StringComparison.Ordinal))
        {
            return BadRequest(ApiResponse<object>.Fail(
                new(
                    string.Equals(company.Environment, "Production", StringComparison.Ordinal)
                        ? "PRODUCTION_FISCALIZATION_CONFIRMATION_REQUIRED"
                        : "TEST_FISCALIZATION_CONFIRMATION_REQUIRED",
                    $"Za slanje računa confirmation mora biti {expectedConfirmation}.",
                    []),
                correlationId));
        }

        var result = await submissionService.SubmitAsync(id, correlationId, cancellationToken, request.RetryExchangeId);
        if (result is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }

        return Ok(ApiResponse<FiscalInvoiceSubmissionResultV5>.Ok(result, correlationId));
    }

    [HttpPost("{id:guid}/recover-fiscal-exchange")]
    [ProducesResponseType(
        typeof(ApiResponse<FiscalInvoiceSubmissionResultV5>),
        StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RecoverFiscalExchange(
        Guid id,
        [FromBody] RecoverFiscalExchangeRequest request,
        CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var existing = await applicationService.GetAsync(id, cancellationToken);
        if (existing is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }
        if (!accessAuthorizer.HasAccess(
                User,
                FiscalApiPermissions.InvoicesFiscalize,
                existing.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        var expectedConfirmation =
            $"RECOVER_FISCAL_EXCHANGE:{id:D}:{request.ExchangeId:D}";
        if (!string.Equals(request.Confirmation, expectedConfirmation, StringComparison.Ordinal))
        {
            return BadRequest(ApiResponse<object>.Fail(
                new(
                    "FISCAL_EXCHANGE_RECOVERY_CONFIRMATION_REQUIRED",
                    $"Za oporavak confirmation mora biti {expectedConfirmation}.",
                    []),
                correlationId));
        }

        var result = await submissionService.RecoverAsync(
            id,
            request.ExchangeId,
            correlationId,
            Actor(),
            cancellationToken);
        return result is null
            ? NotFound(NotFoundResponse(correlationId))
            : Ok(ApiResponse<FiscalInvoiceSubmissionResultV5>.Ok(result, correlationId));
    }

    [HttpPost("{id:guid}/storno")]
    [ProducesResponseType(typeof(ApiResponse<FiscalInvoiceResult>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateStorno(
        Guid id,
        [FromBody] CreateStornoRequest request,
        CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var original = await applicationService.GetAsync(id, cancellationToken);
        if (original is null)
        {
            return NotFound(NotFoundResponse(correlationId));
        }
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesStorno, original.CompanyId))
        {
            return ForbiddenResponse(correlationId);
        }

        var idempotencyKey = Request.Headers[IdempotencyHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 200)
        {
            return BadRequest(ApiResponse<object>.Fail(
                new("IDEMPOTENCY_KEY_REQUIRED", $"Header {IdempotencyHeader} je obavezan i može imati najviše 200 znakova.", []),
                correlationId));
        }

        var expectedConfirmation = $"CREATE_STORNO:{id:D}";
        if (!string.Equals(request.Confirmation, expectedConfirmation, StringComparison.Ordinal))
        {
            return BadRequest(ApiResponse<object>.Fail(
                new("STORNO_CONFIRMATION_REQUIRED", $"Za kreiranje storna confirmation mora biti {expectedConfirmation}.", []),
                correlationId));
        }

        var result = await applicationService.CreateStornoAsync(
            new(id, request.InvoiceNumber, request.IssueDateTime, request.Reason, idempotencyKey, correlationId, Actor()),
            cancellationToken);
        return AcceptedAtAction(nameof(GetById), new { id = result.Id }, ApiResponse<FiscalInvoiceResult>.Ok(result, correlationId));
    }

    [HttpPost("{id:guid}/advance-settlements")]
    public async Task<IActionResult> CreateAdvanceSettlement(Guid id,
        [FromBody] CreateAdvanceSettlementRequest request, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var invoice = await applicationService.GetAsync(id, cancellationToken);
        if (invoice is null) return NotFound(NotFoundResponse(correlationId));
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesStorno, invoice.CompanyId))
            return ForbiddenResponse(correlationId);
        var key = Request.Headers[IdempotencyHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
            return BadRequest(ApiResponse<object>.Fail(new("IDEMPOTENCY_KEY_REQUIRED", "Idempotency-Key je obavezan (najviše 200 znakova).", []), correlationId));
        var confirmation = $"CREATE_ADVANCE_SETTLEMENT:{id:D}:{request.FinalInvoiceId:D}";
        if (request.Confirmation != confirmation)
            return BadRequest(ApiResponse<object>.Fail(new("ADVANCE_SETTLEMENT_CONFIRMATION_REQUIRED", $"confirmation mora biti {confirmation}.", []), correlationId));
        var result = await applicationService.CreateAdvanceSettlementAsync(new(id,
            request.FinalInvoiceId, request.IssueDateTime, request.Allocations ?? [], key, correlationId, Actor()), cancellationToken);
        return AcceptedAtAction(nameof(GetById), new { id = result.Id }, ApiResponse<FiscalInvoiceResult>.Ok(result, correlationId));
    }

    [HttpPost("{id:guid}/cancel-unsubmitted")]
    public async Task<IActionResult> CancelUnsubmitted(Guid id,
        [FromBody] CancelUnsubmittedInvoiceRequest request, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var invoice = await applicationService.GetAsync(id, cancellationToken);
        if (invoice is null) return NotFound(NotFoundResponse(correlationId));
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesStorno, invoice.CompanyId))
            return ForbiddenResponse(correlationId);
        var confirmation = $"CANCEL_UNSUBMITTED:{id:D}";
        if (request.Confirmation != confirmation)
            return BadRequest(ApiResponse<object>.Fail(new("CANCELLATION_CONFIRMATION_REQUIRED", $"confirmation mora biti {confirmation}.", []), correlationId));
        await applicationService.CancelUnsubmittedAsync(id, correlationId, Actor(), cancellationToken);
        return Ok(ApiResponse<FiscalInvoiceResult>.Ok((await applicationService.GetAsync(id, cancellationToken))!, correlationId));
    }

    [HttpGet("{id:guid}/advance-storno")]
    public async Task<IActionResult> GetAdvanceStornoWorkflow(Guid id, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var invoice = await applicationService.GetAsync(id, cancellationToken);
        if (invoice is null) return NotFound(NotFoundResponse(correlationId));
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesRead, invoice.CompanyId))
            return ForbiddenResponse(correlationId);
        return Ok(ApiResponse<AdvanceStornoWorkflowResult>.Ok(
            await applicationService.GetAdvanceStornoWorkflowAsync(id, cancellationToken), correlationId));
    }

    [HttpPost("{id:guid}/advance-restorations")]
    public async Task<IActionResult> CreateAdvanceRestoration(Guid id,
        [FromBody] CreateAdvanceRestorationRequest request, CancellationToken cancellationToken)
    {
        var correlationId = GetCorrelationId();
        var invoice = await applicationService.GetAsync(id, cancellationToken);
        if (invoice is null) return NotFound(NotFoundResponse(correlationId));
        if (!accessAuthorizer.HasAccess(User, FiscalApiPermissions.InvoicesStorno, invoice.CompanyId))
            return ForbiddenResponse(correlationId);
        var key = Request.Headers[IdempotencyHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
            return BadRequest(ApiResponse<object>.Fail(new("IDEMPOTENCY_KEY_REQUIRED", "Idempotency-Key je obavezan (najviše 200 znakova).", []), correlationId));
        var confirmation = $"CREATE_ADVANCE_RESTORATION:{id:D}";
        if (request.Confirmation != confirmation)
            return BadRequest(ApiResponse<object>.Fail(new("ADVANCE_RESTORATION_CONFIRMATION_REQUIRED", $"confirmation mora biti {confirmation}.", []), correlationId));
        var result = await applicationService.CreateAdvanceRestorationAsync(new(id, request.IssueDateTime, key, correlationId, Actor()), cancellationToken);
        return AcceptedAtAction(nameof(GetById), new { id = result.Id }, ApiResponse<FiscalInvoiceResult>.Ok(result, correlationId));
    }

    private string GetCorrelationId() =>
        HttpContext.Items[CorrelationIdMiddleware.ItemName]?.ToString()
        ?? HttpContext.TraceIdentifier;

    private async Task AttachDiagnosticsAsync(InvoiceDiagnosticFields target, Guid id, Guid companyId, bool full, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (HttpContext.RequestServices?.GetService<IAdminReadStore>() is not { } store) return;
        var allowed = AdminReadAccess.HasPermission(User, FiscalApiPermissions.ExchangesRead) &&
                      AdminReadAccess.HasPermission(User, FiscalApiPermissions.InvoicesRead);
        var detail = await store.InvoiceDetailAsync(new(false, [companyId]), id, allowed, ct);
        if (detail is not null) target.AttachDiagnostics(detail, allowed, full);
    }

    private string Actor()
    {
        var clientId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown";
        var clientName = User.Identity?.Name ?? "unknown";
        return $"api-client:{clientId}:{clientName}";
    }

    private static ApiResponse<object> NotFoundResponse(string correlationId)
    {
        var error = new ApiError(
            "FISCAL_INVOICE_NOT_FOUND",
            "Fiskalni račun nije pronađen.",
            []);
        return ApiResponse<object>.Fail(error, correlationId);
    }

    private ObjectResult ForbiddenResponse(string correlationId) => StatusCode(
        StatusCodes.Status403Forbidden,
        ApiResponse<object>.Fail(
            new(
                "COMPANY_ACCESS_DENIED",
                "Aplikacija nema dozvolu za ovu firmu ili operaciju.",
                []),
            correlationId));
}

public sealed record FiscalizeStoredInvoiceRequest(string Confirmation, Guid? RetryExchangeId = null);

public sealed record CreateAdvanceSettlementRequest(
    Guid FinalInvoiceId, DateTimeOffset IssueDateTime,
    IReadOnlyCollection<AdvanceSettlementAllocation>? Allocations, string Confirmation);

public sealed record CancelUnsubmittedInvoiceRequest(string Confirmation);
public sealed record CreateAdvanceRestorationRequest(DateTimeOffset IssueDateTime, string Confirmation);

public sealed record RecoverFiscalExchangeRequest(
    Guid ExchangeId,
    string Confirmation);

public sealed record FiscalInvoiceQrResult(
    Guid InvoiceId,
    string Iic,
    string Jikr,
    string VerificationUrl);
