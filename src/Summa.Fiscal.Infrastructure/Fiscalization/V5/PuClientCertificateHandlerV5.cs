using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Summa.Fiscal.Infrastructure.Certificates;

namespace Summa.Fiscal.Infrastructure.Fiscalization.V5;

public sealed class PuClientCertificateHandlerV5 : HttpClientHandler
{
    private readonly LoadedFiscalCertificate? _loadedCertificate;
    private readonly X509Certificate2 _certificate;
    private X509Certificate2? _storeCertificate;

    public PuClientCertificateHandlerV5(LoadedFiscalCertificate loadedCertificate)
    {
        _loadedCertificate =
            loadedCertificate ?? throw new ArgumentNullException(nameof(loadedCertificate));
        _certificate = loadedCertificate.Certificate;
        Configure();
    }

    public PuClientCertificateHandlerV5(X509Certificate2 certificate)
    {
        _certificate = certificate ?? throw new ArgumentNullException(nameof(certificate));
        Configure();
    }

    public static HttpMessageHandler CreateForInvoice(X509Certificate2 signingCertificate, byte[] pfx, string password)
    {
        if (!OperatingSystem.IsLinux())
            return new PuClientCertificateHandlerV5(signingCertificate) { AllowAutoRedirect = false };

        // On Linux the default handler can fetch a missing issuer via AIA after TCP
        // connect, before ClientHello. Build only the client chain offline. Keep
        // LoadPkcs12's original signing identity even for PFXs with multiple keys.
        var bundle = X509CertificateLoader.LoadPkcs12Collection(pfx, password, X509KeyStorageFlags.EphemeralKeySet);
        try
        {
            var issuers = new X509Certificate2Collection();
            foreach (var certificate in bundle)
                if (!certificate.HasPrivateKey && !certificate.Equals(signingCertificate))
                    issuers.Add(certificate);

            var context = SslStreamCertificateContext.Create(signingCertificate, issuers, offline: true);
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                SslOptions = new SslClientAuthenticationOptions { ClientCertificateContext = context }
            };
        }
        finally
        {
            foreach (var certificate in bundle) certificate.Dispose();
        }
    }

    private void Configure()
    {
        ClientCertificateOptions = ClientCertificateOption.Manual;

        if (OperatingSystem.IsWindows())
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            var matches = store.Certificates.Find(
                X509FindType.FindByThumbprint,
                _certificate.Thumbprint,
                validOnly: false);
            _storeCertificate = matches
                .OfType<X509Certificate2>()
                .FirstOrDefault(certificate => certificate.HasPrivateKey);
        }

        ClientCertificates.Add(_storeCertificate ?? _certificate);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _loadedCertificate?.Dispose();
            if (_loadedCertificate is null) _certificate.Dispose();
            _storeCertificate?.Dispose();
        }
    }
}
