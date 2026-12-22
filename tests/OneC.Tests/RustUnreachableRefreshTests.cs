using System.Net;
using OneC.Sync.Abstractions;
using OneC.Sync.Targets.Rust;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// A 401 whose token refresh failed only because AIBA did not answer is a passing outage: the session is kept, so
/// sync must not show "sign in again" (it did, for about a minute, until the next refresh worked).
/// </summary>
public class RustUnreachableRefreshTests
{
    private sealed class Always401 : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":\"unauthorized\"}") });
    }

    [Theory]
    [InlineData(true, Outcome.Transient)]
    [InlineData(false, Outcome.Auth)]
    public async Task A401IsAnOutageOnlyWhenTheRefreshCouldNotReachAiba(bool unreachable, Outcome expected)
    {
        var credential = new BearerCredential(_ => Task.FromResult("t"), _ => Task.FromResult(false), () => unreachable);
        var target = new RustSyncTarget(new HttpClient(new Always401()) { BaseAddress = new Uri("http://127.0.0.1:9/") }, credential, "1");
        var r = await target.ReportStatusAsync(new BaseStatus("1", "active", null, null, null), CancellationToken.None);
        Assert.Equal(expected, r.Outcome);
    }
}
