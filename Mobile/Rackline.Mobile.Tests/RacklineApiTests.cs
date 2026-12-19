using System.Globalization;
using System.Net;
using System.Text.Json;
using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

public class RacklineApiTests
{
    private const string LoginOk = """
        {"token":"tok123","expires":"2026-12-20T10:00:00Z","user":{"email":"a@b.pl","name":"Ala","role":"Administrator","scope":null,"initials":"AL"}}
        """;

    private const string Summary = """
        {"version":"3.21.1","user":"Ala","language":"pl","time":"2026-12-19T10:00:00","devices":2,"ok":1,"warn":0,"down":1,
         "deviceList":[
           {"host":"sw-core","ip":"10.0.0.2","client":"Acme","type":"Switch","model":"CRS326","location":"","status":"Down","uptime":"",
            "cpu":null,"mem":null,"temp":null,"wanIn":null,"wanOut":null,"clients":0,"top":[],"seen":null},
           {"host":"gw","ip":"10.0.0.1","client":"Acme","type":"Router","model":"RB5009","location":"Szafa","status":"Ok","uptime":"3d",
            "cpu":12.5,"mem":40,"temp":48,"wanIn":1000000,"wanOut":200000,"clients":3,"top":[{"name":"PC1","down":5000,"up":100}],"seen":"2026-12-19T09:59:00"}],
         "alerts":[{"time":"2026-12-19 09:58","severity":"Down","host":"sw-core","client":"Acme","message":"Brak odpowiedzi","state":"Otwarty"}],
         "quality":[],"speed":null}
        """;

    private static (RacklineApi Api, FakeHandler Handler) Make(string? token = null)
    {
        var h = new FakeHandler();
        var api = new RacklineApi(new HttpClient(h)) { BaseAddress = new Uri("https://cloud.rackline.pl"), Token = token };
        return (api, h);
    }

    [Fact]
    public async Task Login_posts_credentials_and_keeps_token_for_next_calls()
    {
        var (api, h) = Make();
        h.Reply(HttpStatusCode.OK, LoginOk).Reply(HttpStatusCode.OK, Summary);

        var r = await api.LoginAsync("a@b.pl", "secret");
        await api.SummaryAsync();

        Assert.Equal("tok123", r.Token);
        Assert.Equal("tok123", api.Token);
        Assert.Equal("Administrator", r.User.Role);
        var (login, body) = h.Requests[0];
        Assert.Equal(HttpMethod.Post, login.Method);
        Assert.Equal("https://cloud.rackline.pl/api/login", login.RequestUri!.ToString());
        using var doc = JsonDocument.Parse(body!);
        Assert.Equal("a@b.pl", doc.RootElement.GetProperty("email").GetString());
        Assert.Equal("secret", doc.RootElement.GetProperty("password").GetString());
        Assert.Null(login.Headers.Authorization);
        Assert.Equal(body!.Length, login.Content!.Headers.ContentLength);   // not chunked
        Assert.Equal("Bearer", h.Requests[1].Request.Headers.Authorization!.Scheme);
        Assert.Equal("tok123", h.Requests[1].Request.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Login_401_is_ApiException_with_server_message_not_session_expired()
    {
        var (api, h) = Make();
        h.Reply(HttpStatusCode.Unauthorized, """{"error":"Nieprawidłowy e-mail lub hasło."}""");

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.LoginAsync("a@b.pl", "x"));

        Assert.IsNotType<SessionExpiredException>(ex);
        Assert.Equal("Nieprawidłowy e-mail lub hasło.", ex.Message);
        Assert.Equal(401, ex.Status);
    }

    [Fact]
    public async Task Login_403_unverified_carries_reason()
    {
        var (api, h) = Make();
        h.Reply(HttpStatusCode.Forbidden, """{"error":"Potwierdź adres e-mail kodem z wiadomości.","reason":"unverified"}""");

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.LoginAsync("a@b.pl", "x"));

        Assert.Equal("unverified", ex.Reason);
        Assert.Equal(403, ex.Status);
    }

    [Fact]
    public async Task Summary_401_with_token_is_session_expired()
    {
        var (api, h) = Make("old");
        h.Reply(HttpStatusCode.Unauthorized, """{"error":"Sesja wygasła"}""");

        await Assert.ThrowsAsync<SessionExpiredException>(() => api.SummaryAsync());
    }

    [Fact]
    public async Task Html_502_from_proxy_gives_general_message()
    {
        var (api, h) = Make("t");
        h.Reply(HttpStatusCode.BadGateway, "<html>Bad Gateway</html>", "text/html");

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.SummaryAsync());

        Assert.Equal(502, ex.Status);
        Assert.DoesNotContain("<html>", ex.Message);
        Assert.Contains("502", ex.Message);
    }

    [Fact]
    public async Task Network_failure_gives_connection_message()
    {
        var (api, h) = Make("t");
        h.Throw(new HttpRequestException("No such host"));

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.SummaryAsync());

        Assert.Null(ex.Status);
        Assert.Equal(ApiException.Text("connection"), ex.Message);
    }

    [Fact]
    public async Task Timeout_gives_timeout_message()
    {
        var (api, h) = Make("t");
        h.Throw(new TaskCanceledException("timeout"));

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.SummaryAsync());

        Assert.Equal(ApiException.Text("timeout"), ex.Message);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_wrapped()
    {
        var (api, h) = Make("t");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        h.Throw(new TaskCanceledException("cancelled"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.SummaryAsync(cts.Token));
    }

    [Fact]
    public async Task Summary_deserializes_statuses_and_missing_metrics()
    {
        var (api, h) = Make("t");
        h.Reply(HttpStatusCode.OK, Summary);

        var s = await api.SummaryAsync();

        Assert.Equal(1, s.Down);
        Assert.Equal("Down", s.DeviceList[0].Status);
        Assert.Null(s.DeviceList[0].Cpu);
        Assert.Null(s.DeviceList[0].Seen);
        Assert.Equal(12.5, s.DeviceList[1].Cpu);
        Assert.Equal("PC1", s.DeviceList[1].Top[0].Name);
        Assert.Equal("Brak odpowiedzi", s.Alerts[0].Message);
        Assert.Null(s.Speed);
    }

    [Fact]
    public async Task History_escapes_host_and_reads_samples()
    {
        var (api, h) = Make("t");
        h.Reply(HttpStatusCode.OK, """[{"t":1766138400,"cpu":10,"mem":50,"temp":null,"poe":null,"wanIn":null,"wanOut":null,"up":true}]""");

        var list = await api.HistoryAsync("sw 1", 60);

        Assert.Equal("https://cloud.rackline.pl/api/history/query?host=sw%201&minutes=60&maxPoints=120", h.Requests[0].Request.RequestUri!.AbsoluteUri);
        Assert.Single(list);
        Assert.Equal(1766138400, list[0].T);
        Assert.Equal(50, list[0].Mem);
    }

    [Fact]
    public async Task Events_sends_range_and_reads_string_severity()
    {
        var (api, h) = Make("t");
        h.Reply(HttpStatusCode.OK, """[{"id":7,"time":"2026-12-19T09:00:00","host":"gw","client":"Acme","kind":"Alert","severity":"Warn","message":"CPU 95%","detail":null}]""");
        var from = new DateTime(2026, 12, 18, 10, 0, 0);
        var to = new DateTime(2026, 12, 19, 10, 0, 0);

        var list = await api.EventsAsync(from, to, 200);

        var uri = h.Requests[0].Request.RequestUri!.AbsoluteUri;
        Assert.StartsWith("https://cloud.rackline.pl/api/history/events?", uri);
        Assert.Contains("from=2026-12-18T10%3A00%3A00", uri);
        Assert.Contains("to=2026-12-19T10%3A00%3A00", uri);
        Assert.Contains("limit=200", uri);
        Assert.Equal("Warn", list[0].Severity);
        Assert.Equal(7, list[0].Id);
    }

    [Fact]
    public async Task Poll_posts_and_403_carries_server_message()
    {
        var (api, h) = Make("t");
        h.Reply(HttpStatusCode.Accepted, "").Reply(HttpStatusCode.Forbidden, """{"error":"Brak uprawnień"}""");

        await api.PollAsync();
        var ex = await Assert.ThrowsAsync<ApiException>(() => api.PollAsync());

        Assert.Equal(HttpMethod.Post, h.Requests[0].Request.Method);
        Assert.Equal("/api/poll", h.Requests[0].Request.RequestUri!.AbsolutePath);
        Assert.Equal(403, ex.Status);
        Assert.Equal("Brak uprawnień", ex.Message);
    }

    [Fact]
    public void Texts_follow_ui_culture()
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("pl-PL");
            var pl = ApiException.Text("connection");
            CultureInfo.CurrentUICulture = new CultureInfo("en-US");
            var en = ApiException.Text("connection");
            Assert.NotEqual(pl, en);
        }
        finally { CultureInfo.CurrentUICulture = before; }
    }
}
