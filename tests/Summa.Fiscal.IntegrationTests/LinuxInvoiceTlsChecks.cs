using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Summa.Fiscal.Infrastructure.Fiscalization.V5;

internal static class LinuxInvoiceTlsChecks
{
    private static CertificateRequest Request(string name, RSA key, bool ca = false)
    {
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        return request;
    }

    private static X509ChainPolicy TrustOnly(X509Certificate2 anchor) => new()
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        CustomTrustStore = { anchor },
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck
    };

    public static async Task RunAsync()
    {
        if (!OperatingSystem.IsLinux()) return;
        // A listening but unresponsive AIA endpoint reproduces an unreachable issuer.
        using var aia = new TcpListener(IPAddress.Loopback, 0);
        aia.Start();
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        using var root = Request("Test root", rootKey, true).CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
        using var issuerKey = RSA.Create(2048);
        using var intermediate = Request("Test issuer", issuerKey, true).Create(root, now.AddDays(-1), now.AddDays(1), [1]);
        using var issuer = intermediate.CopyWithPrivateKey(issuerKey);
        using var clientKey = RSA.Create(2048);
        var clientRequest = Request("Test client", clientKey);
        clientRequest.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [$"http://{aia.LocalEndpoint}/issuer.crt"]));
        using var clientPublic = clientRequest.Create(issuer, now.AddHours(-1), now.AddHours(1), [2]);
        using var client = clientPublic.CopyWithPrivateKey(clientKey);
        using var serverKey = RSA.Create(2048);
        var serverRequest = Request("Test server", serverKey);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        serverRequest.CertificateExtensions.Add(names.Build());
        using var server = serverRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));

        await Exchange(mutual: false);
        await Exchange(mutual: true);
        await Exchange(mutual: false, trusted: false);
        await Exchange(mutual: false, wrongHost: true);

        async Task Exchange(bool mutual, bool trusted = true, bool wrongHost = false)
        {
            var validServer = trusted && !wrongHost;
            var bundle = new X509Certificate2Collection(client);
            if (mutual) bundle.Add(intermediate);
            var pfx = bundle.Export(X509ContentType.Pfx, "test")!;
            using var signing = X509CertificateLoader.LoadPkcs12(pfx, "test", X509KeyStorageFlags.EphemeralKeySet);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var clock = Stopwatch.StartNew();
            using var handler = (SocketsHttpHandler)PuClientCertificateHandlerV5.CreateForInvoice(signing, pfx, "test");
            if (handler.AllowAutoRedirect || handler.SslOptions.RemoteCertificateValidationCallback != null ||
                handler.SslOptions.CertificateChainPolicy != null || handler.SslOptions.ClientCertificateContext?.TargetCertificate.Equals(signing) != true)
                throw new InvalidOperationException("Unexpected invoice TLS policy or client identity.");
            handler.UseProxy = false;
            handler.SslOptions.CertificateChainPolicy = TrustOnly(trusted ? server : root);
            using var http = new HttpClient(handler);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ct = deadline.Token;
            var url = $"https://{listener.LocalEndpoint}/fs-v1";
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("test") };
            if (wrongHost) request.Headers.Host = "other.invalid";
            var pending = http.SendAsync(request, ct);
            using var socket = await listener.AcceptTcpClientAsync(ct);
            using var stream = new SslStream(socket.GetStream());
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = server,
                    EnabledSslProtocols = SslProtocols.Tls12,
                    ClientCertificateRequired = mutual,
                    CertificateChainPolicy = TrustOnly(root)
                }, ct);
                if (mutual && !client.Equals(stream.RemoteCertificate))
                    throw new InvalidOperationException("Client identity mismatch.");
                using var reader = new StreamReader(stream);
                var line = await reader.ReadLineAsync(ct);
                if (line != (validServer ? "POST /fs-v1 HTTP/1.1" : null))
                    throw new InvalidOperationException("Unexpected HTTP request.");
                if (validServer)
                {
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
                    var body = new char[4];
                    if (await reader.ReadBlockAsync(body, ct) != 4 || new string(body) != "test")
                        throw new InvalidOperationException("Unexpected POST body.");
                    await stream.WriteAsync("HTTP/1.1 307 Temporary Redirect\r\nLocation: /again\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                }
            }
            catch (Exception e) when (!validServer && e is AuthenticationException or IOException) { }

            try
            {
                using var result = await pending;
                if (!validServer || result.StatusCode != HttpStatusCode.TemporaryRedirect)
                    throw new InvalidOperationException("Untrusted server accepted or redirect followed.");
            }
            catch (HttpRequestException e) when (!validServer && e.HttpRequestError == HttpRequestError.SecureConnectionError) { }
            if (aia.Pending() || listener.Pending()) throw new InvalidOperationException("Unexpected AIA or second connection.");
            Console.WriteLine($"Linux TLS mutual={mutual} trusted={trusted} wrongHost={wrongHost} elapsed={clock.ElapsedMilliseconds}ms, no AIA or redirect.");
        }
    }
}
