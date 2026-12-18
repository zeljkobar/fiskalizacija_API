using System.Reflection;
using Summa.Fiscal.Application.Invoices;
using Summa.Fiscal.Application.Onboarding;
using Summa.Fiscal.Domain.Invoices;
using Summa.Fiscal.Infrastructure.Audit;
using Summa.Fiscal.Infrastructure.Fiscalization.V5;
using Summa.Fiscal.Infrastructure.Persistence;

internal static class ItemNameChecks
{
    public static async Task RunAsync(string schemaPath, RegisterInvoiceRequestV5 sample)
    {
        var validator = new FiscalInvoiceValidator();
        var schema = new FiscalXmlSchemaValidatorV5(schemaPath);
        var builder = new RegisterInvoiceXmlBuilderV5();
        var cases = new (string Name, bool Valid)[]
        {
            (new('a', 49), true), (new('a', 50), true), (new('a', 51), false),
            ("AUTOCAD lisp routine for automatic creation of TROP table contours", false),
            (string.Concat(Enumerable.Repeat("čćšđž", 10)), true),
            (new string('a', 46) + " & B", true),
            (string.Concat(Enumerable.Repeat("😀", 25)), true),
            (string.Concat(Enumerable.Repeat("😀", 26)), false),
            (string.Concat(Enumerable.Repeat("e\u0301", 25)), true),
            (string.Concat(Enumerable.Repeat("e\u0301", 26)), false)
        };
        foreach (var (name, valid) in cases)
        {
            var invoice = Invoice(name);
            Check(validator.Validate(invoice).IsValid == valid, "Pogrešna validacija naziva dužine " + name.Length);
            // Test the actual persisted/normalized name and official .NET XSD behavior, including XML escaping.
            var request = sample with { Invoice = sample.Invoice with
            { Items = [sample.Invoice.Items.Single() with { Name = invoice.Items.Single().Name }] } };
            Check(schema.Validate(builder.BuildUnsigned(request)).IsValid == valid,
                "Pravilo naziva nije usklađeno sa zvaničnim XSD-om.");
        }
        foreach (var name in new[] { "", "   " })
            Check(validator.Validate(Invoice(name)).Errors.Any(x => x.Code == "ITEM_NAME_REQUIRED"), "Prazan naziv je prihvaćen.");
        Check(validator.Validate(Invoice("  " + new string('a', 50) + "  ")).IsValid,
            "Postojeće uklanjanje rubnih razmaka je promijenjeno.");
        var multi = Invoice("Ispravno");
        multi.AddItem(new(new string('b', 51), 1, 121, 21));
        var detail = validator.Validate(multi).Errors.Single(x => x.Code == "ITEM_NAME_TOO_LONG");
        Check(detail.Field == "items[1].name" && multi.Items.Last().Name.Length == 51 && multi.TotalGrossAmount == 242,
            "Greška mora označiti tačnu stavku bez skraćivanja i promjene iznosa.");

        await VerifyIntakeAsync();
        await VerifyStoredSubmissionAsync();
        await VerifyRecoveryAsync();
        Console.WriteLine("Nazivi stavki: 49/50/51/66, Unicode i XSD, prijem, stariji nacrti, audit i oporavak bez novog slanja su provjereni.");
    }

    private static FiscalInvoice Invoice(string name)
    {
        var invoice = new FiscalInvoice(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            InvoiceType.Normal, "1", new(2026, 10, 22, 10, 0, 0, TimeSpan.FromHours(2)), "EUR", Guid.NewGuid().ToString());
        invoice.AddItem(new(name, 1, 121, 21, null, "kom"));
        invoice.AddPayment(new(PaymentType.BankAccount, 121));
        return invoice;
    }

    private static async Task VerifyIntakeAsync()
    {
        var repository = new InMemoryFiscalInvoiceRepository();
        var service = new FiscalInvoiceApplicationService(repository, new FiscalInvoiceValidator(),
            new InMemoryAuditService(), new InMemoryInvoiceNumberSequence());
        var command = new CreateFiscalInvoiceCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            InvoiceType.Normal, "", DateTimeOffset.UtcNow, "EUR",
            new(BuyerIdentificationType.Tin, "12345678", "Kupac", null, null, "MNE", null), null, null, null,
            [new(new string('x', 51), 1, 121, 21, null, "kom", 0)], [new(PaymentType.BankAccount, 121, null)],
            "item-name-intake", "item-name-correlation", "test");
        foreach (var type in new[] { InvoiceType.Normal, InvoiceType.Advance })
        {
            var invalid = command with { InvoiceType = type, IdempotencyKey = type.ToString() };
            await ExpectValidationAsync(() => service.CreateAsync(invalid, default));
            Check(await repository.GetByIdempotencyKeyAsync(command.CompanyId, invalid.IdempotencyKey, default) is null,
                "Nevažeći račun je sačuvan.");
        }
        var valid = command with { Items = [new(new string('x', 50), 1, 121, 21, null, "kom", 0)] };
        var created = await service.CreateAsync(valid, default);
        Check(created.InvoiceNumber == "1" && created.TotalGrossAmount == 121, "Odbijen račun je rezervisao broj ili promijenio iznos.");
        Check((await service.CreateAsync(valid, default)).Id == created.Id, "Idempotentnost ispravnog računa je promijenjena.");
        await AdvanceWorkflowChecks.MarkFiscalizedAsync(repository, created.Id);
        var storno = await service.CreateStornoAsync(new(created.Id, "", command.IssueDateTime.AddHours(1),
            "Povrat", "item-name-storno", "test", "test"), default);
        Check(storno.Items.Single().Name.Length == 50 && storno.TotalGrossAmount == -121 &&
            storno.TotalVatAmount == -21 && storno.Payments.Single().Amount == -121,
            "Ispravan storno ili njegovi negativni iznosi su promijenjeni.");
    }

    private static async Task VerifyStoredSubmissionAsync()
    {
        var repository = new InMemoryFiscalInvoiceRepository();
        var audit = new InMemoryAuditService();
        var onboarding = DispatchProxy.Create<IFiscalOnboardingService, AdvanceOnboardingProxy>();
        var store = DispatchProxy.Create<IFiscalExchangeStoreV5, AdvanceOnboardingProxy>();
        var lookups = 0;
        ((AdvanceOnboardingProxy)(object)store).InvokeMethod = method => method.Name switch
        {
            "FindSuccessfulInvoicesByIicAsync" => EmptySuccesses(),
            _ => throw new InvalidOperationException("Nevažeći naziv ne smije kreirati exchange: " + method.Name)
        };
        Task<IReadOnlyCollection<FiscalInvoiceExchangeEvidenceV5>> EmptySuccesses()
        { lookups++; return Task.FromResult<IReadOnlyCollection<FiscalInvoiceExchangeEvidenceV5>>([]); }
        ((AdvanceOnboardingProxy)(object)onboarding).InvokeMethod = method =>
            throw new InvalidOperationException("Validacija mora prethoditi profilu, sertifikatu i transportu: " + method.Name);
        var submission = Submission(repository, onboarding, store, audit);
        foreach (var failed in new[] { false, true })
        {
            var invoice = Invoice(new string('x', 66));
            invoice.MarkValidated(); invoice.MarkReadyForFiscalization();
            if (failed) { invoice.MarkFiscalizationPending(new string('A', 32), new string('B', 512)); invoice.MarkFiscalizationFailed(); }
            await repository.AddAsync(invoice, default);
            for (var retry = 0; retry < 2; retry++)
                await ExpectValidationAsync(() => submission.SubmitAsync(invoice.Id, "stored-name-test", default));
            var stored = (await repository.GetByIdAsync(invoice.Id, default))!;
            Check(stored.Status == invoice.Status && stored.Iic == invoice.Iic && stored.Items.Single().Name.Length == 66 &&
                stored.TotalGrossAmount == 121 && stored.Payments.Single().Amount == 121,
                "Validacija je izmijenila postojeći račun.");
        }
        Check(lookups == 2, "Neuspjeli račun mora prvo provjeriti postojeći uspješan odgovor.");
        Check(audit.Entries.Count == 4 && audit.Entries.All(x => x.Action == "FISCAL_INVOICE_VALIDATION_FAILED" &&
            x.CorrelationId == "stored-name-test" && x.Data["errorCodes"] == "ITEM_NAME_TOO_LONG" &&
            x.Data["fields"] == "items[0].name"), "Nedostaje bezbjedan audit validacije.");
        var pending = Invoice(new string('x', 66));
        pending.MarkValidated(); pending.MarkReadyForFiscalization();
        pending.MarkFiscalizationPending(new string('C', 32), new string('B', 512));
        await repository.AddAsync(pending, default);
        try { await submission.SubmitAsync(pending.Id, "unknown", default); }
        catch (FiscalInvoiceOperationException e) when (e.Code == "FISCALIZATION_OUTCOME_UNKNOWN") { return; }
        throw new InvalidOperationException("Nerazriješen pokušaj ne smije biti zamijenjen greškom naziva niti ponovo poslat.");
    }

    private static async Task VerifyRecoveryAsync()
    {
        var repository = new InMemoryFiscalInvoiceRepository();
        var invoice = Invoice(new string('x', 66));
        invoice.MarkValidated(); invoice.MarkReadyForFiscalization();
        var configuration = new PuFiscalizationOptionsV5 { Environment = "Test", Endpoint = "https://efitest.tax.gov.me/fs-v1",
            IssuerTin = "12345678", BusinessUnitCode = "aa111bb222", TcrCode = "cc333dd444",
            SoftwareCode = "ee555ff666", OperatorCode = "gg777hh888", SellerName = "Test" };
        var request = FiscalInvoiceRequestFactoryV5.Build(invoice, configuration, invoice.IssueDateTime,
            "aa111bb222/1/2026/cc333dd444", 1, new(new string('A', 32), new string('B', 512), "test", "test", "test"));
        invoice.MarkFiscalizationPending(new string('A', 32), new string('B', 512));
        await repository.AddAsync(invoice, default);
        var directory = Path.Combine(Path.GetTempPath(), "summa-item-name-recovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileFiscalExchangeStoreV5(new() { RootPath = directory });
            var exchange = await store.SaveRequestAsync(new RegisterInvoiceXmlBuilderV5().BuildUnsigned(request).ToString(),
                request.Header.Uuid, "old-success", new(configuration.Endpoint), PuFiscalContractV5.RegisterInvoiceSoapAction, default);
            var fic = Guid.NewGuid().ToString();
            await store.SaveResponseAsync(exchange,
                $"""<soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/"><soap:Body><RegisterInvoiceResponse xmlns="https://efi.tax.gov.me/fs/schema" Id="Response" Version="1"><Header UUID="{Guid.NewGuid()}" RequestUUID="{request.Header.Uuid}" SendDateTime="2026-10-22T14:00:00+02:00"/><FIC>{fic}</FIC></RegisterInvoiceResponse></soap:Body></soap:Envelope>""", 200, default);
            var onboarding = DispatchProxy.Create<IFiscalOnboardingService, AdvanceOnboardingProxy>();
            ((AdvanceOnboardingProxy)(object)onboarding).InvokeMethod = method => method.Name switch
            {
                "GetCompanyAsync" => Task.FromResult(new CompanySummary(invoice.CompanyId, configuration.IssuerTin, "Test", null, null, null, "MNE", true, true, "Test", configuration.Endpoint, configuration.SoftwareCode, "hh111ii222", "BankOnly")),
                "GetBusinessUnitAsync" => Task.FromResult(new BusinessUnitSummary(invoice.BusinessUnitId, invoice.CompanyId, "Test", configuration.BusinessUnitCode, "Test", null, null, true)),
                "GetDeviceAsync" => Task.FromResult(new FiscalDeviceSummary(invoice.DeviceId, invoice.CompanyId, invoice.BusinessUnitId, configuration.TcrCode, "Test", "Registered", null, true)),
                "GetOperatorAsync" => Task.FromResult(new FiscalOperatorSummary(invoice.OperatorId, invoice.CompanyId, "Test", configuration.OperatorCode, null, null, true)),
                _ => throw new InvalidOperationException("Oporavak ne smije učitavati sertifikat niti slati PU: " + method.Name)
            };
            var submission = Submission(repository, onboarding, store, new InMemoryAuditService());
            // Simulate already accepted historical data; do not send or revalidate the historical request.
            var result = await submission.SubmitAsync(invoice.Id, "recover-long-name", default);
            Check(result?.Jikr == fic && result.Status == FiscalStatus.Fiscalized &&
                (await repository.GetByIdAsync(invoice.Id, default))!.Items.Single().Name.Length == 66,
                "Nova validacija je blokirala oporavak već prihvaćenog odgovora.");
            Check((await submission.RecoverAsync(invoice.Id, exchange, "recover-again", "test", default))?.Jikr == fic,
                "Ponovljeni oporavak više nije idempotentan.");
            Check(Directory.GetDirectories(directory).Length == 1, "Oporavak je napravio novu razmjenu.");
        }
        finally
        {
            if (Path.GetFileName(directory).StartsWith("summa-item-name-recovery-", StringComparison.Ordinal) && Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    private static FiscalInvoiceSubmissionServiceV5 Submission(InMemoryFiscalInvoiceRepository repository,
        IFiscalOnboardingService onboarding, IFiscalExchangeStoreV5 store, InMemoryAuditService audit) =>
        new(repository, onboarding, new IicGeneratorV5(), new RegisterInvoiceXmlBuilderV5(), new FiscalXmlSignerV5(),
            new FiscalQrCodeGeneratorV5(), new SoapEnvelopeV5(), new RegisterInvoiceResponseParserV5(), store, audit);

    private static async Task ExpectValidationAsync(Func<Task> action)
    {
        try { await action(); }
        catch (FiscalValidationException e) when (e.Errors.Any(x => x.Code == "ITEM_NAME_TOO_LONG" && x.Field == "items[0].name")) { return; }
        throw new InvalidOperationException("Očekivana je strukturisana greška naziva, ne HTTP 500.");
    }

    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
