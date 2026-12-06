using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace Rackline.Server.Tests;

/// <summary>The generated certificate must work for a real TLS handshake (Windows Schannel refuses ephemeral keys).</summary>
public class ServerCertificateTests
{
    [Fact]
    public async Task Generated_certificate_completes_a_real_tls_handshake()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rl-cert-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "server.pfx");
            ServerCertificate.LoadOrCreate(path, "haslo").Dispose();            // first start: generate
            using var cert = ServerCertificate.LoadOrCreate(path, "haslo");     // next start: load

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverSide = Task.Run(async () =>
            {
                using var tcp = await listener.AcceptTcpClientAsync();
                using var ssl = new SslStream(tcp.GetStream());
                await ssl.AuthenticateAsServerAsync(cert);
            });
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var clientSsl = new SslStream(client.GetStream(), false, (_, c, _, _) => c != null && ServerCertificate.Fingerprint(new(c)) == ServerCertificate.Fingerprint(cert));
            await clientSsl.AuthenticateAsClientAsync("localhost");
            await serverSide;
            listener.Stop();
            Assert.True(clientSsl.IsAuthenticated);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
