using System.Net;
using System.Security.Authentication;
using DeployAgent.Core.Deployment;

namespace DeployAgent.Infrastructure.Verification;

public sealed class WebProbe : IWebProbe, IDisposable
{
    private const int MaxLength = 4 * 1024 * 1024;

    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        // Every question must see the current state, not a connection to a website that is being restarted.
        PooledConnectionLifetime = TimeSpan.Zero
    })
    { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<WebAnswer> AskAsync(WebQuestion question, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(question.Origin is null ? HttpMethod.Get : HttpMethod.Options, question.Url);
        request.Headers.UserAgent.ParseAdd("GenixDeploy");
        if (question.Host is not null)
            request.Headers.Host = question.Host;
        if (question.Origin is not null)
        {
            request.Headers.Add("Origin", question.Origin);
            request.Headers.Add("Access-Control-Request-Method", "GET");
            request.Headers.Add("Access-Control-Request-Headers", "content-type");
        }
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
            var buffer = new char[MaxLength];
            var length = await reader.ReadBlockAsync(buffer, ct).ConfigureAwait(false);
            return new WebAnswer((int)response.StatusCode, new string(buffer, 0, length),
                response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins) ? string.Join(", ", origins) : null);
        }
        catch (HttpRequestException ex)
        {
            return new WebAnswer(0, Error: ex.InnerException is AuthenticationException ? "This computer does not trust the certificate"
                : ex.HttpRequestError == HttpRequestError.NameResolutionError ? "The name was not found" : "No connection");
        }
        catch (Exception ex) when (ex is IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new WebAnswer(0, Error: "No answer in time");
        }
    }

    public void Dispose() => _client.Dispose();
}
