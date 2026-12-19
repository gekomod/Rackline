using System.Net;
using System.Text;

namespace Rackline.Mobile.Tests;

/// <summary>Answers every request with the next queued response (or throws the queued exception) and keeps the requests.</summary>
public sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();

    public FakeHandler Reply(HttpStatusCode status, string body, string mediaType = "application/json")
    {
        _responses.Enqueue(() => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) });
        return this;
    }

    public FakeHandler Throw(Exception ex)
    {
        _responses.Enqueue(() => throw ex);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request, body));
        return _responses.Dequeue()();
    }
}
