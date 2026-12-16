using System.Net;
namespace MiSync.Core.Cloud;
internal sealed class StatusError(string message, HttpStatusCode status) : HttpRequestException(message)
{
    public HttpStatusCode ResponseCode { get; } = status;
}
