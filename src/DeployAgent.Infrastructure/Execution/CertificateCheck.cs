using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace DeployAgent.Infrastructure.Execution;

public static class CertificateCheck
{
    /// <summary>
    /// Whether this is the one certificate that the user accepted. It may have another name or an unknown issuer, but it
    /// must not have expired.
    /// </summary>
    public static bool IsAccepted(X509Certificate? certificate, string? thumbprint)
    {
        if (certificate is null || string.IsNullOrEmpty(thumbprint))
            return false;
        using var details = new X509Certificate2(certificate);
        return details.Thumbprint.Equals(thumbprint, StringComparison.OrdinalIgnoreCase) && DateTime.Now <= details.NotAfter;
    }
}
