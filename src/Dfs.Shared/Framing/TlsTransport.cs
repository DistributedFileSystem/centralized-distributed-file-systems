using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Dfs.Shared.Framing;

/// <summary>Wraps a TCP stream in TLS before the DFS Hello exchange when TLS is configured.</summary>
public static class TlsTransport
{
    /// <summary>Authenticates the remote endpoint against the configured CA and endpoint hostname.</summary>
    public static async Task<Stream> OpenClientAsync(Stream stream, string host, string? caCertificatePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(caCertificatePath)) return stream;

        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
        try
        {
            using var root = X509CertificateLoader.LoadCertificateFromFile(caCertificatePath);
            var chainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            chainPolicy.CustomTrustStore.Add(root);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateChainPolicy = chainPolicy
            }, cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Authenticates an incoming connection with the configured PKCS#12 server certificate.</summary>
    public static async Task<Stream> OpenServerAsync(Stream stream, string? certificatePath, string? certificatePassword, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(certificatePath)) return stream;

        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
        try
        {
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, certificatePassword);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, cancellationToken).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Rejects a server configuration that would mix encrypted and plain DFS connections.</summary>
    public static void ValidateServerConfiguration(string? certificatePath, string? caCertificatePath, bool requireTls = false)
    {
        if (requireTls && (string.IsNullOrWhiteSpace(certificatePath) || string.IsNullOrWhiteSpace(caCertificatePath)))
            throw new ArgumentException("REQUIRE_TLS requires TLS_CERT_PATH and TLS_CA_CERT_PATH.");
        if (string.IsNullOrWhiteSpace(certificatePath) != string.IsNullOrWhiteSpace(caCertificatePath))
            throw new ArgumentException("TLS_CERT_PATH and TLS_CA_CERT_PATH must be configured together.");
    }
}
