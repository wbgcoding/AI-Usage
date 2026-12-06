using System.Net.Http;

namespace AiUsage.Services;

/// <summary>
/// Sits in front of an HTTP handler and notes the host of every request in the
/// <see cref="NetworkActivityLog"/>, then passes the request on untouched. It never reads or keeps
/// the request or the response.
/// </summary>
internal sealed class ActivityHandler(HttpMessageHandler inner, NetworkActivityLog? log = null) : DelegatingHandler(inner)
{
    private readonly NetworkActivityLog _log = log ?? NetworkActivityLog.Shared;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _log.Record(request.RequestUri);
        return base.SendAsync(request, cancellationToken);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _log.Record(request.RequestUri);
        return base.Send(request, cancellationToken);
    }
}
