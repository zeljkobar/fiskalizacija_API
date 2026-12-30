using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Summa.Fiscal.Api.Contracts;
using Summa.Fiscal.Api.Controllers;
using Summa.Fiscal.Api.Middleware;
using Summa.Fiscal.Api.Security;
using Summa.Fiscal.Application.Abstractions;
using Summa.Fiscal.Application.Invoices;
using Summa.Fiscal.Application.Onboarding;
using Summa.Fiscal.Domain.Invoices;
using Summa.Fiscal.Infrastructure.Audit;
using Summa.Fiscal.Infrastructure.Fiscalization.V5;
using Summa.Fiscal.Infrastructure.Persistence;

internal static class ItemNameApiChecks
{
    public static async Task RunAsync()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var repository = new InMemoryFiscalInvoiceRepository();
        var audit = new InMemoryAuditService();
        var application = new FiscalInvoiceApplicationService(repository, new FiscalInvoiceValidator(), audit,
            new InMemoryInvoiceNumberSequence());
        var company = Guid.NewGuid();
        var onboarding = DispatchProxy.Create<IFiscalOnboardingService, ItemNameApiProxy>();
        ((ItemNameApiProxy)(object)onboarding).InvokeMethod = method => method.Name switch
        {
            "GetCompanyAsync" => Task.FromResult(new CompanySummary(company, "12345678", "Test", null, null, null,
                "MNE", true, true, "Test", "https://efitest.tax.gov.me/fs-v1", "ee555ff666", "hh111ii222", "BankOnly")),
            _ => throw new InvalidOperationException("Nevažeći naziv mora biti zaustavljen prije sertifikata/transporta: " + method.Name)
        };
        var store = DispatchProxy.Create<IFiscalExchangeStoreV5, ItemNameApiProxy>();
        var submission = new FiscalInvoiceSubmissionServiceV5(repository, onboarding, new IicGeneratorV5(),
            new RegisterInvoiceXmlBuilderV5(), new FiscalXmlSignerV5(), new FiscalQrCodeGeneratorV5(),
            new SoapEnvelopeV5(), new RegisterInvoiceResponseParserV5(), store, audit);
        var controller = new FiscalInvoicesController(application, submission, new FiscalAccessAuthorizer(), onboarding);
        var request = new CreateFiscalInvoiceRequest(company, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            InvoiceType.Normal, "", DateTimeOffset.UtcNow, "EUR", null, null, null, null,
            [new("Ispravan naziv", 1, 121, 21), new(new string('x', 51), 1, 121, 21)],
            [new(PaymentType.BankAccount, 242)]);
        var context = Context();
        controller.ControllerContext = new() { HttpContext = context };
        await VerifyBadRequestAsync(context, async () => { await controller.Create(request, default); }, "items[1].name");
        Check(await repository.GetByIdempotencyKeyAsync(company, "name-api-test", default) is null,
            "API je sačuvao odbijeni nacrt.");

        // The same controller and middleware path used by POST /{id}/fiscalize must protect historical drafts.
        var old = new FiscalInvoice(company, request.BusinessUnitId, request.DeviceId, request.OperatorId,
            InvoiceType.Normal, "1", request.IssueDateTime, "EUR", "old-name-api-test");
        old.AddItem(new(new string('x', 66), 1, 121, 21));
        old.AddPayment(new(PaymentType.BankAccount, 121));
        old.MarkValidated(); old.MarkReadyForFiscalization();
        await repository.AddAsync(old, default);
        context = Context();
        controller.ControllerContext = new() { HttpContext = context };
        await VerifyBadRequestAsync(context, async () =>
        { await controller.Fiscalize(old.Id, new($"FISCALIZE_TEST:{old.Id:D}"), default); }, "items[0].name");
        Check((await repository.GetByIdAsync(old.Id, default))!.Status == FiscalStatus.ReadyForFiscalization,
            "API je promijenio status starog nacrta.");
        Check(audit.Entries.Single().CorrelationId == "item-name-api-correlation", "Audit nema correlation ID.");

        context = Context();
        controller.ControllerContext = new() { HttpContext = context };
        var valid = request with { Items = [new(new string('x', 50), 1, 121, 21)], Payments = [new(PaymentType.BankAccount, 121)] };
        var accepted = await controller.Create(valid, default) as AcceptedAtActionResult;
        Check(accepted?.StatusCode == 202 && accepted.Value is ApiResponse<FiscalInvoiceResult> { Success: true },
            "Naziv od 50 znakova nije prihvaćen kroz postojeći API ugovor.");
        var exchangeId = Guid.NewGuid();
        Check(await controller.Fiscalize(old.Id, new($"FISCALIZE_TEST:{old.Id:D}", exchangeId), default)
            is BadRequestObjectResult, "Obična potvrda ne smije odobriti ponavljanje.");
        Check(await controller.CheckFiscalization(old.Id, default) is OkObjectResult
            { Value: ApiResponse<FiscalReviewV5> { Data.RetryExchangeId: null } }, "Provjera nepotvrđenog nacrta.");
        context.User = new(new ClaimsIdentity([
            new(ApiKeyAuthenticationHandler.PermissionClaim, FiscalApiPermissions.InvoicesFiscalize),
            new(ApiKeyAuthenticationHandler.CompanyClaim, Guid.NewGuid().ToString())], ApiKeyAuthenticationHandler.SchemeName));
        Check(await controller.CheckFiscalization(old.Id, default) is ObjectResult { StatusCode: 403 } &&
              await controller.Fiscalize(old.Id, new($"RETRY:{exchangeId:D}:FISCALIZE_TEST:{old.Id:D}", exchangeId), default)
                  is ObjectResult { StatusCode: 403 }, "Druga firma ne smije provjeriti niti ponoviti fiskalizaciju.");
        Console.WriteLine("API controller/middleware: predug naziv vraća HTTP 400, VALIDATION_ERROR, polje i correlation ID; 50 znakova ostaje HTTP 202.");

        DefaultHttpContext Context()
        {
            var ctx = new DefaultHttpContext { RequestServices = services };
            ctx.Request.Headers[CorrelationIdMiddleware.HeaderName] = "item-name-api-correlation";
            ctx.Request.Headers["Idempotency-Key"] = "name-api-test";
            ctx.User = new(new ClaimsIdentity([
                new(ClaimTypes.NameIdentifier, "name-api-test"),
                new(ApiKeyAuthenticationHandler.PermissionClaim, FiscalApiPermissions.InvoicesCreate),
                new(ApiKeyAuthenticationHandler.PermissionClaim, FiscalApiPermissions.InvoicesFiscalize),
                new(ApiKeyAuthenticationHandler.CompanyClaim, company.ToString())], ApiKeyAuthenticationHandler.SchemeName));
            return ctx;
        }
    }

    private static async Task VerifyBadRequestAsync(DefaultHttpContext context, Func<Task> action, string field)
    {
        using var body = new MemoryStream();
        context.Response.Body = body;
        var exceptionMiddleware = new ApiExceptionMiddleware(_ => action(), NullLogger<ApiExceptionMiddleware>.Instance);
        await new CorrelationIdMiddleware(exceptionMiddleware.InvokeAsync).InvokeAsync(context);
        body.Position = 0;
        using var json = await JsonDocument.ParseAsync(body);
        var root = json.RootElement;
        var error = root.GetProperty("error");
        var detail = error.GetProperty("details").EnumerateArray().Single();
        Check(context.Response.StatusCode == 400 && !root.GetProperty("success").GetBoolean() &&
            root.GetProperty("correlationId").GetString() == "item-name-api-correlation" &&
            error.GetProperty("code").GetString() == "VALIDATION_ERROR" &&
            detail.GetProperty("code").GetString() == "ITEM_NAME_TOO_LONG" &&
            detail.GetProperty("field").GetString() == field && detail.GetProperty("message").GetString()!.Contains("50"),
            "API nije vratio očekivanu strukturisanu grešku umjesto 500.");
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}

public class ItemNameApiProxy : DispatchProxy
{
    public Func<MethodInfo, object?> InvokeMethod { get; set; } = method =>
        throw new InvalidOperationException("Ne smije biti novog zahtjeva/arhiviranja: " + method.Name);
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => InvokeMethod(targetMethod!);
}
