using System.Management.Automation;
using System.Management.Automation.Remoting;
using System.Management.Automation.Runspaces;
using System.Net.Security;
using System.Net.Sockets;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using DeployAgent.Core.Targets;

namespace DeployAgent.Infrastructure.Execution;

/// <summary>A Windows PowerShell 5.1 session on another computer, over WinRM.</summary>
public sealed class WinRmSessionSource(TargetConnection connection) : ISessionSource
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);

    // This endpoint name always means Windows PowerShell 5.1, even when PowerShell 7 is installed too.
    private const string Endpoint = "http://schemas.microsoft.com/powershell/Microsoft.PowerShell";

    public async Task<Session> OpenAsync(CancellationToken ct)
    {
        // WinRM needs about 25 seconds to report a closed port, and its certificate errors are vague. Look first.
        var isAccepted = await CheckEndpointAsync(ct).ConfigureAwait(false);

        var info = new WSManConnectionInfo(connection.UseHttps, connection.Host, connection.Port, "/wsman", Endpoint, ToPSCredential(connection.Credential))
        {
            OpenTimeout = 30_000,
            // After a lost connection, the server ends the session and with it the deployment lock. The default is two hours.
            IdleTimeout = 5 * 60_000,
            // WinRM cannot be told to accept one certificate, so its own check is skipped only after the one above succeeded.
            SkipCACheck = isAccepted,
            SkipCNCheck = isAccepted,
            SkipRevocationCheck = isAccepted
        };
        var runspace = RunspaceFactory.CreateRunspace(info);
        var open = Task.Run(runspace.Open, CancellationToken.None);
        try
        {
            await open.WaitAsync(ct).ConfigureAwait(false);
            return new Session(runspace);
        }
        catch (OperationCanceledException)
        {
            // Opening cannot be interrupted, so clean up when it ends.
            _ = open.ContinueWith(t => { _ = t.Exception; runspace.Dispose(); }, TaskScheduler.Default);
            throw;
        }
        catch (PSRemotingTransportException ex)
        {
            runspace.Dispose();
            throw new TargetException(Classify(ex.ErrorCode), ex.Message, ex);
        }
        catch (RuntimeException ex)
        {
            runspace.Dispose();
            throw new TargetException(TargetProblem.ConnectionFailed, ex.Message, ex);
        }
    }

    /// <summary>Translates Windows and WinRM error codes.</summary>
    public static TargetProblem Classify(int code) => unchecked((uint)code) switch
    {
        5 or 1326 or 0x80070005 or 0x8007052E => TargetProblem.AccessDenied,
        0x803380E4 => TargetProblem.HostNotTrusted,
        0x80338012 or 0x80338126 => TargetProblem.Unreachable,
        12175 or 0x80072F8F => TargetProblem.CertificateNotTrusted,
        _ => TargetProblem.ConnectionFailed
    };

    /// <summary>
    /// Looks at the port and the certificate without signing in. Returns whether the server showed the accepted certificate,
    /// which Windows itself cannot verify.
    /// </summary>
    public async Task<bool> CheckEndpointAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(connection.Host, connection.Port, timeout.Token).ConfigureAwait(false);
            return connection.UseHttps && await CheckCertificateAsync(tcp, timeout.Token).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            var problem = ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? TargetProblem.NameNotFound : TargetProblem.Unreachable;
            throw new TargetException(problem, ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TargetException(TargetProblem.Unreachable, $"No answer within {ConnectTimeout.TotalSeconds:0} seconds.", ex);
        }
    }

    private async Task<bool> CheckCertificateAsync(TcpClient tcp, CancellationToken ct)
    {
        string? problem = null;
        string? refused = null;
        var isAccepted = false;
        // Any problem found here is reported and ends the attempt, unless the user accepted exactly this certificate.
        await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, certificate, _, errors) =>
        {
            if (errors == SslPolicyErrors.None)
                return true;
            if (CertificateCheck.IsAccepted(certificate, connection.AcceptedCertificate))
                return isAccepted = true;
            problem = Describe(errors, certificate);
            // An expired certificate cannot be accepted: WinRM would refuse it anyway.
            using var details = certificate is null ? null : new X509Certificate2(certificate);
            refused = details is not null && DateTime.Now <= details.NotAfter ? details.Thumbprint : null;
            return false;
        });
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = connection.Host }, ct).ConfigureAwait(false);
            return isAccepted;
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            throw problem is null
                ? new TargetException(TargetProblem.ConnectionFailed, $"The port answers, but not with HTTPS. {ex.Message}", ex)
                : new TargetException(connection.AcceptedCertificate.Length > 0 ? TargetProblem.CertificateChanged : TargetProblem.CertificateNotTrusted, problem, ex)
                {
                    Certificate = refused
                };
        }
    }

    private static string Describe(SslPolicyErrors errors, X509Certificate? certificate)
    {
        if (certificate is null)
            return "The server sent no certificate.";
        using var details = new X509Certificate2(certificate);
        var reasons = new List<string>();
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
            reasons.Add("it was issued for a different name");
        if (DateTime.Now > details.NotAfter)
            reasons.Add("it has expired");
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
            reasons.Add("its issuer is not trusted");
        return $"Problem: {string.Join(", ", reasons)}.\nIssued to: {details.Subject}\nIssued by: {details.Issuer}\n"
            + $"Valid until: {details.NotAfter:d}\nThumbprint: {details.Thumbprint}";
    }

    private static PSCredential? ToPSCredential(TargetCredential? credential)
    {
        if (credential is null)
            return null;
        var password = new SecureString();
        foreach (var c in credential.Password)
            password.AppendChar(c);
        password.MakeReadOnly();
        return new PSCredential(credential.UserName, password);
    }
}
