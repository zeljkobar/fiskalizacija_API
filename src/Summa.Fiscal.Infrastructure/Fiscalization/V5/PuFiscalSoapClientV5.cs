using Summa.Fiscal.Application.Invoices;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using Summa.Fiscal.Application.Admin;

namespace Summa.Fiscal.Infrastructure.Fiscalization.V5;

public sealed record PuFiscalTransportResultV5(
    Guid ExchangeId,
    HttpStatusCode StatusCode,
    RegisterInvoiceResponseV5 Response,
    string RawResponseXml);

public interface IPuFiscalSoapClientV5
{
    Task<PuFiscalTransportResultV5> RegisterInvoiceAsync(
        Uri endpoint,
        XDocument signedRequest,
        string correlationId,
        CancellationToken cancellationToken);
}

public sealed class PuFiscalSoapClientV5(
    HttpClient httpClient,
    ISoapEnvelopeV5 envelope,
    IRegisterInvoiceResponseParserV5 responseParser,
    IFiscalExchangeStoreV5 exchangeStore) : IPuFiscalSoapClientV5
{
    public async Task<PuFiscalTransportResultV5> RegisterInvoiceAsync(
        Uri endpoint,
        XDocument signedRequest,
        string correlationId,
        CancellationToken cancellationToken) => await RegisterInvoiceAsync(endpoint, signedRequest, correlationId, null, cancellationToken);

    public async Task<PuFiscalTransportResultV5> RegisterInvoiceAsync(
        Uri endpoint, XDocument signedRequest, string correlationId, ExchangeContext? context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(signedRequest);

        if (endpoint.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("PU endpoint mora koristiti HTTPS.");
        }

        var soapEnvelope = envelope.Wrap(signedRequest);
        var soapXml = soapEnvelope.ToString(SaveOptions.DisableFormatting);
        var requestUuid = TryReadRequestUuid(signedRequest);
        var exchangeId = await exchangeStore.SaveRequestWithContextAsync(
            soapXml,
            requestUuid,
            correlationId,
            endpoint,
            PuFiscalContractV5.RegisterInvoiceSoapAction,
            context,
            cancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add(
            "SOAPAction",
            $"\"{PuFiscalContractV5.RegisterInvoiceSoapAction}\"");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/xml"));
        request.Content = new StringContent(
            soapXml,
            Encoding.UTF8,
            "text/xml");

        try
        {
            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            var responseXml = await response.Content.ReadAsStringAsync(cancellationToken);
            await exchangeStore.SaveResponseAsync(
                exchangeId,
                responseXml,
                (int)response.StatusCode,
                cancellationToken);
            var parsed = responseParser.Parse(responseXml);

            return new(exchangeId, response.StatusCode, parsed, responseXml);
        }
        catch (Exception exception)
        {
            await exchangeStore.SaveFailureAsync(
                exchangeId,
                exception is OperationCanceledException && !cancellationToken.IsCancellationRequested
                    ? new TimeoutException("Istek čekanja na PU.", exception) : exception,
                CancellationToken.None);
            if (exception is HttpRequestException http)
            {
                var tls = http.HttpRequestError == HttpRequestError.SecureConnectionError;
                throw new FiscalInvoiceOperationException(tls ? "FISCAL_TLS_ERROR" : "FISCAL_TRANSPORT_ERROR",
                    tls ? "Veza sa Poreskom upravom prekinuta je tokom uspostavljanja bezbjedne veze. Provjerite status istog računa."
                        : "Veza sa Poreskom upravom je prekinuta. Ishod nije potvrđen. Provjerite status istog računa.", 502);
            }
            if (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new FiscalInvoiceOperationException("FISCAL_SOAP_TIMEOUT", "Isteklo je čekanje na Poresku upravu. Provjerite status istog računa.", 504);
            throw;
        }
    }

    private static Guid? TryReadRequestUuid(XDocument signedRequest)
    {
        var header = signedRequest.Root?.Element(PuFiscalContractV5.Schema + "Header");
        return Guid.TryParse(header?.Attribute("UUID")?.Value, out var requestUuid)
            ? requestUuid
            : null;
    }
}
