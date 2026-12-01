#if DEBUG
using System.Net;
using System.Text;

namespace KansasWeedId.App.Services;

/// <summary>
/// Development aid, compiled into debug builds only: answers every HTTP request with the contents
/// of a file instead of calling the identification service.
/// </summary>
public sealed class CannedReplyHandler(string path) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        new(HttpStatusCode.OK) { Content = new StringContent(await File.ReadAllTextAsync(path, cancellationToken), Encoding.UTF8, "application/json") };
}
#endif
