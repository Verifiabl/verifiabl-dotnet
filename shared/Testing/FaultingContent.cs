using System.Net;
using System.Net.Http;

namespace Verifiabl.Testing;

/// <summary>A response body whose connection resets after the headers arrive.</summary>
internal sealed class FaultingContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        throw new IOException("connection reset while reading the body");

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
