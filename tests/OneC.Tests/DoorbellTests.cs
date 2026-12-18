using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>M3: the device doorbell's address and what counts as a ring.</summary>
public class DoorbellTests
{
    [Fact]
    public void The_bff_socket_is_under_ws_and_names_the_connections()
    {
        var u = Doorbell.SocketUri(new Uri("https://dev-next.aiba.uz/"), Doorbell.Paths[0], "{G-1}", ["1", "22"]);
        Assert.Equal("wss", u.Scheme);
        Assert.Equal("/ws/sync/devices/%7BG-1%7D/socket", u.AbsolutePath);
        Assert.Equal("?connections=1%2C22", u.Query);
    }

    [Fact]
    public void A_local_module_is_dialled_on_its_own_path_over_ws()
    {
        var u = Doorbell.SocketUri(new Uri("http://127.0.0.1:18112/"), Doorbell.Paths[1], "dev", ["1"]);
        Assert.Equal("ws://127.0.0.1:18112/api/sync/v1/devices/dev/socket?connections=1", u.ToString());
    }

    [Fact]
    public void A_dropped_doorbell_redials_within_fifteen_seconds()
    {
        var t = TimeSpan.Zero;
        var seen = new List<double>();
        for (int i = 0; i < 7; i++) seen.Add((t = Doorbell.Backoff(t)).TotalSeconds);
        Assert.Equal([1, 2, 4, 8, 15, 15, 15], seen);
    }

    [Theory]
    [InlineData("{\"t\":\"wake\",\"oneCId\":\"1\"}", true)]
    [InlineData("{\"t\":\"hello\",\"connections\":[\"1\"]}", true)]
    [InlineData("{\"t\":\"other\"}", false)]
    [InlineData("not json", false)]
    [InlineData("{\"t\":1}", false)]
    public void Only_a_wake_or_hello_rings(string frame, bool ring) => Assert.Equal(ring, Doorbell.IsRing(frame));
}
