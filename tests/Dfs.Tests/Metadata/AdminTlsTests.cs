using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Dfs.Client.Core;
using Dfs.MetadataServer.Config;
using Dfs.MetadataServer.Hosting;
using Dfs.Shared.Messages;

namespace Dfs.Tests.Metadata;

public sealed class AdminTlsTests
{
    [Fact]
    public async Task RequiredTls_DoesNotSendCredentialsBeforeHandshake()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "dfs-admin-tls-capture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var caPath = Path.Combine(dataDir, "ca.cer");
        try
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=Capture CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            await File.WriteAllBytesAsync(caPath, ca.Export(X509ContentType.Cert));

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                await using var client = new DfsClient(new DfsClientOptions
                {
                    MetadataEndpoints = [$"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"],
                    TlsCaCertificatePath = caPath,
                    RequireTls = true,
                    ConnectTimeout = TimeSpan.FromSeconds(2)
                });
                var login = client.LoginAsync("credential-sentinel-user", "credential-sentinel-password");
                using var peer = await listener.AcceptTcpClientAsync();
                var bytes = new byte[4096];
                var count = await peer.GetStream().ReadAsync(bytes);
                Assert.True(count > 0);
                var firstBytes = Encoding.UTF8.GetString(bytes, 0, count);
                Assert.DoesNotContain("credential-sentinel-user", firstBytes);
                Assert.DoesNotContain("credential-sentinel-password", firstBytes);
                peer.Close();
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<DfsException>(() => login)).Code);
            }
            finally
            {
                listener.Stop();
            }
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public void RequiredTls_RejectsMissingCertificatesBeforeConnecting()
    {
        var config = new MetadataServerConfig("metadata", "m-tls", 0, "127.0.0.1", ["127.0.0.1:0"],
            Path.Combine(Path.GetTempPath(), "dfs-tls-missing-" + Guid.NewGuid().ToString("N")),
            "test-token-key-0123456789abcdef", "admin", "AdminPassword123!", RequireTls: true);
        Assert.Throws<ArgumentException>(() => new MetadataServerHost(config));
        Assert.Throws<ArgumentException>(() => new DfsClient(new DfsClientOptions { RequireTls = true }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredTls_AdminTrafficUsesTrustedCertificate_AndExpiredCertificateFails(bool expired)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "dfs-admin-tls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            var caPath = Path.Combine(dataDir, "ca.cer");
            var certPath = Path.Combine(dataDir, "server.pfx");
            using var caKey = RSA.Create(2048);
            var caRequest = new CertificateRequest("CN=DFS Admin test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(2));

            using var serverKey = RSA.Create(2048);
            var serverRequest = new CertificateRequest("CN=127.0.0.1", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            serverRequest.CertificateExtensions.Add(san.Build());
            serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
            var notBefore = DateTimeOffset.UtcNow.AddDays(-2);
            var notAfter = expired ? DateTimeOffset.UtcNow.AddDays(-1) : DateTimeOffset.UtcNow.AddDays(1);
            using var signed = serverRequest.Create(ca, notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
            using var certificate = signed.CopyWithPrivateKey(serverKey);
            await File.WriteAllBytesAsync(caPath, ca.Export(X509ContentType.Cert));
            await File.WriteAllBytesAsync(certPath, certificate.Export(X509ContentType.Pkcs12));

            var config = new MetadataServerConfig("metadata", "m-tls", 0, "127.0.0.1", ["127.0.0.1:0"],
                dataDir, "test-token-key-0123456789abcdef", "admin", "AdminPassword123!",
                TlsCertificatePath: certPath, TlsCaCertificatePath: caPath, RequireTls: true);
            await using var host = new MetadataServerHost(config);
            await host.StartAsync();
            await using var client = new DfsClient(new DfsClientOptions
            {
                MetadataEndpoints = [$"127.0.0.1:{host.BoundPort}"],
                TlsCaCertificatePath = caPath,
                RequireTls = true,
                ConnectTimeout = TimeSpan.FromSeconds(2)
            });

            if (expired)
            {
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<DfsException>(
                    () => client.LoginAsync("admin", "AdminPassword123!"))).Code);
            }
            else
            {
                await client.LoginAsync("admin", "AdminPassword123!");
                Assert.NotNull(await client.CreateUserAsync("tls-user", "Password123!"));

                using var wrongKey = RSA.Create(2048);
                var wrongRequest = new CertificateRequest("CN=Wrong CA", wrongKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                wrongRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                using var wrongCa = wrongRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
                var wrongCaPath = Path.Combine(dataDir, "wrong-ca.cer");
                await File.WriteAllBytesAsync(wrongCaPath, wrongCa.Export(X509ContentType.Cert));
                await using var untrustedClient = new DfsClient(new DfsClientOptions
                {
                    MetadataEndpoints = [$"127.0.0.1:{host.BoundPort}"],
                    TlsCaCertificatePath = wrongCaPath,
                    RequireTls = true,
                    ConnectTimeout = TimeSpan.FromSeconds(2)
                });
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<DfsException>(
                    () => untrustedClient.LoginAsync("admin", "AdminPassword123!"))).Code);

                await using var plaintextClient = new DfsClient(new DfsClientOptions
                {
                    MetadataEndpoints = [$"127.0.0.1:{host.BoundPort}"],
                    ConnectTimeout = TimeSpan.FromSeconds(2)
                });
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<DfsException>(
                    () => plaintextClient.LoginAsync("admin", "AdminPassword123!"))).Code);

                var plainConfig = config with
                {
                    DataDir = Path.Combine(dataDir, "plaintext-server"),
                    TlsCertificatePath = null,
                    TlsCaCertificatePath = null,
                    RequireTls = false
                };
                await using var plainHost = new MetadataServerHost(plainConfig);
                await plainHost.StartAsync();
                await using var secureClient = new DfsClient(new DfsClientOptions
                {
                    MetadataEndpoints = [$"127.0.0.1:{plainHost.BoundPort}"],
                    TlsCaCertificatePath = caPath,
                    RequireTls = true,
                    ConnectTimeout = TimeSpan.FromSeconds(2)
                });
                Assert.Equal(ErrorCode.Unavailable, (await Assert.ThrowsAsync<DfsException>(
                    () => secureClient.LoginAsync("admin", "AdminPassword123!"))).Code);
            }
        }
        finally
        {
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }
}
