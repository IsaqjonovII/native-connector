using OneC.Host;
using OneC.Interop;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// A session that fell behind a dynamic configuration update (old Connector 06627e3, the daily bank-write failure):
/// recognised from 1C's text, session-fatal, and a read retried once on a fresh session — never a write.
/// </summary>
public class StaleSessionTests
{
    private const string Real = "Ошибка при выполнении файловой операции 'v8srvr://srv-1c/kan/Config/3f9a2c1e-5b7d-4e21-9a0b-1c2d3e4f5a6b.2'";

    [Fact]
    public void StaleConfigTextIsRecognised()
    {
        Assert.True(OneCException.LooksLikeStaleConfig(Real));
        Assert.True(OneCException.LooksLikeStaleConfig("Error performing file operation 'V8SRVR://srv/b/config/x.2'"));
        Assert.False(OneCException.LooksLikeStaleConfig("Ошибка при выполнении файловой операции 'C:\\1C\\kan\\1Cv8.1CD'"));
        Assert.False(OneCException.LooksLikeStaleConfig("Поле не найдено \"Config\""));
    }

    private static OneCException Stale() => new(Real) { Layer = OneCLayer.Runtime, IsStaleConfig = true, IsSessionFatal = true };

    [Fact]
    public void ReadIsRetriedOnceAfterAStaleSession()
    {
        int calls = 0;
        int rows = QueryKit.Healing("b", () => ++calls == 1 ? throw Stale() : 42);
        Assert.Equal(42, rows);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ReadIsNotRetriedTwice()
    {
        int calls = 0;
        Assert.Throws<OneCException>(() => QueryKit.Healing<int>("b", () => { calls++; throw Stale(); }));
        Assert.Equal(2, calls);
    }
}
