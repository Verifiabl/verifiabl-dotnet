namespace Verifiabl.Transport;

/// <summary>Callbacks for each API request. Token requests are not reported.</summary>
internal interface ITransportObserver
{
    void OnRequest(string url, string path);

    void OnResponse(string url, string path, int status, double durationMs, string? requestId);

    void OnError(string url, string path, double durationMs, Exception exception);
}
