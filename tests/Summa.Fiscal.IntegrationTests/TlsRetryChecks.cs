using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Summa.Fiscal.Application.Invoices;
using Summa.Fiscal.Application.Onboarding;
using Summa.Fiscal.Infrastructure.Fiscalization.V5;
using Summa.Fiscal.Persistence;
using Summa.Fiscal.Persistence.Repositories;

internal static class TlsRetryChecks
{
    private sealed class Factory(DbContextOptions<SummaFiscalDbContext> options) : IDbContextFactory<SummaFiscalDbContext>
    {
        public SummaFiscalDbContext CreateDbContext() => new(options);
    }

    private sealed class Transport(Func<XElement, HttpResponseMessage> receive) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri!.Host == "local.invalid", "Neočekivano odredište.");
            return receive(ExchangeEvidenceReader.Payload(await request.Content!.ReadAsStringAsync(ct)));
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(DbContextOptions<SummaFiscalDbContext> options, CreateFiscalInvoiceCommand command)
    {
        var dir = Directory.CreateTempSubdirectory("summa-tls-");
        try
        {
            var writer = new PostgreSqlAdminDiagnosticWriter(new Factory(options));
            var files = new FileFiscalExchangeStoreV5(new() { RootPath = dir.FullName });
            var store = new IndexedFiscalExchangeStoreV5(files, writer, TimeProvider.System, NullLogger<IndexedFiscalExchangeStoreV5>.Instance);
            using var rsa = RSA.Create(2048);
            using var cert = new CertificateRequest("CN=Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var password = Guid.NewGuid().ToString();
            var profile = new CompanyFiscalContext(
                new(command.CompanyId, "12345678", "Test", null, null, null, "MNE", true, true, "Test", "https://local.invalid/fs-v1", "gg777hh888", "hh111ii222", "BankOnly"),
                new(command.BusinessUnitId, command.CompanyId, "Test", "aa111bb222", "Test", null, null, true),
                new(command.DeviceId, command.CompanyId, command.BusinessUnitId, "cc333dd444", "Test", "Registered", null, true),
                new(command.OperatorId, command.CompanyId, "Test", "ee555ff666", null, null, true),
                null!, cert.Export(X509ContentType.Pfx, password), password);
            var onboarding = DispatchProxy.Create<IFiscalOnboardingService, ItemNameApiProxy>();
            ((ItemNameApiProxy)(object)onboarding).InvokeMethod = method => method.Name switch
            {
                "ResolveContextAsync" => Task.FromResult(profile),
                "GetCompanyAsync" => Task.FromResult(profile.Company),
                "GetBusinessUnitAsync" => Task.FromResult(profile.BusinessUnit),
                "GetDeviceAsync" => Task.FromResult(profile.Device),
                "GetOperatorAsync" => Task.FromResult(profile.Operator),
                _ => throw new InvalidOperationException(method.Name)
            };
            int calls = 0;
            var mode = "tls";
            var fic = Guid.NewGuid();
            var ns = PuFiscalContractV5.Schema;
            XElement? first = null;
            HttpResponseMessage Send(XElement request)
            {
                Interlocked.Increment(ref calls);
                var header = request.Element(ns + "Header")!;
                if (mode == "lost") throw new HttpRequestException("Response ended prematurely.");
                if (mode == "timeout") throw new TaskCanceledException("Timeout.");
                if (first == null) first = request;
                else
                {
                    Check(XNode.DeepEquals(first.Element(ns + "Invoice"), request.Element(ns + "Invoice")), "Promijenjen račun.");
                    Check(header.Attribute("SubseqDelivType")?.Value == "TECHNICALERROR" &&
                        header.Attribute("UUID")!.Value != first.Element(ns + "Header")!.Attribute("UUID")!.Value, "Zaglavlje naknadne isporuke.");
                }
                if (mode == "tls")
                    throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                        "The SSL connection could not be established, see inner exception.",
                        new IOException("Received an unexpected EOF or 0 bytes from the transport stream."));
                return new(HttpStatusCode.OK) { Content = new StringContent(
                    $"""<soap:Envelope xmlns:soap="http://schemas.xmlsoap.org/soap/envelope/"><soap:Body><RegisterInvoiceResponse xmlns="{ns}" Id="Response" Version="1"><Header UUID="{Guid.NewGuid()}" RequestUUID="{header.Attribute("UUID")!.Value}" SendDateTime="2026-10-22T14:00:00+02:00"/><FIC>{fic}</FIC></RegisterInvoiceResponse></soap:Body></soap:Envelope>""") };
            }
            FiscalInvoiceSubmissionServiceV5 Service(SummaFiscalDbContext db) => new(new PostgreSqlFiscalInvoiceRepository(db),
                onboarding, new IicGeneratorV5(), new RegisterInvoiceXmlBuilderV5(), new FiscalXmlSignerV5(),
                new FiscalQrCodeGeneratorV5(), new SoapEnvelopeV5(), new RegisterInvoiceResponseParserV5(),
                store, new PostgreSqlAuditService(db), _ => new Transport(Send), _ => new X509Certificate2(cert));
            async Task<Guid> Create()
            {
                await using var db = new SummaFiscalDbContext(options);
                var app = new FiscalInvoiceApplicationService(new PostgreSqlFiscalInvoiceRepository(db),
                    new FiscalInvoiceValidator(), new PostgreSqlAuditService(db), new PostgreSqlInvoiceNumberSequence(db));
                return (await app.CreateAsync(command with { IdempotencyKey = Guid.NewGuid().ToString() }, default)).Id;
            }
            var id = await Create();
            async Task<string> Submit(Guid? token = null)
            {
                await using var db = new SummaFiscalDbContext(options);
                try { return (await Service(db).SubmitAsync(id, Guid.NewGuid().ToString(), default, token))!.Jikr!; }
                catch (FiscalInvoiceOperationException e) { return e.Code; }
            }
            async Task<FiscalReviewV5> Review()
            {
                await using var db = new SummaFiscalDbContext(options);
                return (await Service(db).ReviewAsync(id, "check", default))!;
            }
            Check(await Submit() == "FISCAL_TLS_ERROR", "TLS greška.");
            var review = await Review();
            var previous = review.RetryExchangeId ?? throw new InvalidOperationException("Nema dozvole za retry.");
            Check((await Review()).RetryExchangeId == previous && calls == 1, "Provjera je ponovila slanje.");
            Check(await Submit() == "FISCALIZATION_OUTCOME_UNKNOWN" && await Submit(Guid.NewGuid()) == "FISCAL_RETRY_STALE",
                "Obično slanje ili pogrešan identifikator.");
            var archive = Path.Combine(dir.FullName, previous.ToString("N"));
            var failurePath = Path.Combine(archive, "failure.metadata.json");
            var failure = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(failurePath))!.AsObject();
            File.Move(failurePath, failurePath + ".test");
            Check((await Review()).RetryExchangeId == null, "Nedostaje dokaz o prekidu.");
            failure.Remove("HttpRequestError");
            await File.WriteAllTextAsync(failurePath, failure.ToJsonString());
            Check((await Review()).RetryExchangeId == previous, "Stara arhiva nije prepoznata.");
            var requestPath = Path.Combine(archive, "request.xml");
            var savedXml = await File.ReadAllTextAsync(requestPath);
            await File.AppendAllTextAsync(requestPath, " ");
            Check((await Review()).RetryExchangeId == null && await Submit(previous) == "FISCAL_RETRY_STALE", "Izmijenjena arhiva.");
            await File.WriteAllTextAsync(requestPath, savedXml);
            Check(await writer.LatestInterruptedAsync(Guid.NewGuid(), id, default) == null, "Tuđa firma.");
            var original = profile;
            profile = original with { Company = original.Company with { LegalName = "Druga firma" } };
            Check(await Submit(previous) == "FISCAL_RETRY_MISMATCH" && calls == 1, "Promijenjen profil.");
            profile = original with { Company = original.Company with { Environment = "Production" } };
            Check(await Submit(previous) == "FISCAL_RETRY_MISMATCH" && calls == 1, "Promijenjeno okruženje.");
            profile = original;
            Check(await Submit(previous) == "FISCAL_TLS_ERROR" && calls == 2, "Drugi TLS prekid.");
            var second = await Review();
            var latest = second.RetryExchangeId ?? throw new InvalidOperationException("Nema nove potvrde.");
            Check(second.Iic == review.Iic && latest != previous &&
                await Submit(previous) == "FISCAL_RETRY_STALE" && calls == 2, "Stara potvrda nakon drugog prekida.");
            mode = "success";
            var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Submit(latest)));
            Check(calls == 3 && attempts.Contains(fic.ToString()) &&
                attempts.All(x => x == fic.ToString() || x == "FISCAL_RETRY_STALE"), "Paralelna slanja: " + string.Join(",", attempts));
            Check(await Submit(latest) == fic.ToString() && (await Review()).RetryExchangeId == null && calls == 3,
                "Ponovljena fiskalizacija.");
            await using (var db = new SummaFiscalDbContext(options))
            {
                var row = await db.FiscalInvoices.SingleAsync(x => x.Id == id);
                Check(row.Iic == review.Iic && row.Jikr == fic.ToString() &&
                    await db.FiscalExchanges.CountAsync(x => x.InvoiceId == id) == 3, "Identitet računa.");
                // Simulate lost local completion after the response was archived.
                row.Status = "FiscalizationPending"; row.Jikr = null;
                await db.SaveChangesAsync();
            }
            Check((await Review()).Status.ToString() == "Fiscalized" && calls == 3, "Oporavak bez slanja.");
            id = await Create();
            first = null;
            mode = "tls";
            Check(await Submit() == "FISCAL_TLS_ERROR", "Prvi prekid prije neizvjesnog ishoda.");
            var used = (await Review()).RetryExchangeId ?? throw new InvalidOperationException("Nema potvrde.");
            mode = "lost";
            Check(await Submit(used) == "FISCAL_TRANSPORT_ERROR" && (await Review()).RetryExchangeId == null &&
                await Submit(used) == "FISCAL_RETRY_STALE" && await Submit() == "FISCALIZATION_OUTCOME_UNKNOWN" &&
                calls == 5, "Izgubljeni odgovor ne smije ponovo aktivirati prethodnu potvrdu.");
            id = await Create();
            mode = "timeout";
            Check(await Submit() == "FISCAL_SOAP_TIMEOUT" && (await Review()).RetryExchangeId == null &&
                await Submit() == "FISCALIZATION_OUTCOME_UNKNOWN" && calls == 6, "Istek čekanja ne dozvoljava ponavljanje.");
            Console.WriteLine("TLS retry: 2 prekida, 8 paralelnih potvrda, 1 slanje nakon potvrde, isti IKOF i oporavak iz arhive.");
        }
        finally { dir.Delete(true); }
    }
}
