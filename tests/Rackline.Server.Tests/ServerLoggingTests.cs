using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using Microsoft.Extensions.Options;
using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>The engine writes to the host's log (Windows event log, journald), not to a console nobody reads under a service.</summary>
public class ServerLoggingTests
{
    [Fact]
    public void Engine_writes_to_the_host_log()
    {
        var log = new TestServer.CapturedLog();
        using var s = new TestServer(log: log);
        try
        {
            s.CreateClient();
            Assert.Contains(log.Lines, l => l.Category == typeof(Engine).FullName && l.Text.Contains("started"));
        }
        finally { s.DeleteFiles(); }
    }

    [Fact]
    public async Task Session_token_in_the_address_is_not_written_to_the_log()
    {
        var log = new TestServer.CapturedLog();
        using var s = new TestServer(log: log);
        try
        {
            var http = s.CreateClient();
            await http.GetAsync("/api/health?access_token=tajny-token-123");
            await http.GetAsync("/hub?access_token=tajny-token-123");
            Assert.DoesNotContain(log.Lines, l => l.Text.Contains("tajny-token-123"));
        }
        finally { s.DeleteFiles(); }
    }

    [Fact]
    public void Background_loop_errors_reach_the_host_log()
    {
        var log = new TestServer.CapturedLog();
        using var s = new TestServer(log: log);
        try
        {
            s.CreateClient();
            BackgroundErrors.Report(new InvalidOperationException("petla-padla"), "polling");
            Assert.Contains(log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("petla-padla"));
        }
        finally { s.DeleteFiles(); }
    }

    [Fact]
    public void Recovery_key_and_setup_code_never_go_to_the_event_log()
    {
        var log = new TestServer.CapturedLog();
        using var s = new TestServer(log: log);
        try
        {
            s.CreateClient();
            Assert.Contains(log.Lines, l => l.Category == Engine.SecretsLogCategory && l.Text.Contains("RECOVERY KEY"));
            Assert.DoesNotContain(log.Lines, l => l.Category != Engine.SecretsLogCategory && (l.Text.Contains(s.Engine.SetupCode!) || l.Text.Contains("RECOVERY KEY")));
            var rules = s.Services.GetRequiredService<IOptions<LoggerFilterOptions>>().Value.Rules;
            Assert.Contains(rules, r => r.ProviderName == typeof(EventLogLoggerProvider).FullName && r.CategoryName == Engine.SecretsLogCategory && r.LogLevel == LogLevel.None);
        }
        finally { s.DeleteFiles(); }
    }
}
