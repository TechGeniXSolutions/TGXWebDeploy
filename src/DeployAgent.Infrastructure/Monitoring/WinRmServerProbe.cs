using System.Net.Security;
using DeployAgent.Core;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Infrastructure.Execution;

namespace DeployAgent.Infrastructure.Monitoring;

/// <summary>
/// Checks that a server's WinRM port answers and reads its clock from the standard HTTP Date header. It sends no
/// credentials, so it proves only that the server can be reached, not that a deployment would be allowed.
/// </summary>
public sealed class WinRmServerProbe : IServerProbe, IDisposable
{
    private readonly TimeProvider _time;
    private readonly HttpClient _client = CreateClient(null);

    private static HttpClient CreateClient(string? acceptedCertificate)
    {
        var handler = new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        if (acceptedCertificate is not null)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => errors == SslPolicyErrors.None || CertificateCheck.IsAccepted(certificate, acceptedCertificate);
        return new HttpClient(handler);
    }

    public WinRmServerProbe(TimeProvider time) => _time = time;

    public async Task<ServerProbeResult> ProbeAsync(ServerSummary server, CancellationToken ct)
    {
        var url = SiteUrl.Build(server.UseHttps ? WebProtocol.Https : WebProtocol.Http, server.Host, server.Port, "wsman");
        // A client of its own, so that the exception for one server never applies to another.
        using var own = server.AcceptedCertificate is null ? null : CreateClient(server.AcceptedCertificate);
        try
        {
            var sent = _time.GetUtcNow();
            using var response = await (own ?? _client).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            var received = _time.GetUtcNow();
            // The header has whole seconds, so on average the real time is half a second later.
            var offset = response.Headers.Date is { } date
                ? date + TimeSpan.FromSeconds(0.5) - (sent + (received - sent) / 2)
                : (TimeSpan?)null;
            return new ServerProbeResult(new CheckResult(CheckState.Passed, "Reachable",
                Help: "The server answers on its WinRM port. Sign-in has not been tested."), offset);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return new ServerProbeResult(new CheckResult(CheckState.Warning, "Certificate not trusted",
                Help: "The server answers, but this computer cannot verify its HTTPS certificate."));
        }
        catch (HttpRequestException ex)
        {
            var detail = ex.HttpRequestError == HttpRequestError.NameResolutionError ? "Name not found" : "Not reachable";
            return new ServerProbeResult(new CheckResult(CheckState.Failed, detail, Help: ex.Message));
        }
    }

    public void Dispose() => _client.Dispose();
}
