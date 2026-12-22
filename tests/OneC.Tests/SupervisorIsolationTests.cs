using System.Diagnostics;
using OneC.Interop;
using OneC.Ipc;
using OneC.Sessions;
using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>
/// D55 follow-up (GPT review 2026-12-03): an isolation is two-phase — the replacement hosts must be ready before any
/// route moves, a failed start leaves every route where it was — and one platform's budget is split between its
/// processes, not multiplied. Real OneC.Host processes on an installed platform; the bases are never connected.
/// </summary>
public sealed class SupervisorIsolationTests
{
    private static PlatformInstall? Install => PlatformCatalog.Discover().FirstOrDefault(i => i.Bitness == "x64");

    private static (OneC.Supervisor.Supervisor Sup, OneCBase A, OneCBase B)? Start(PlatformInstall install)
    {
        OneCBase Fake(string n) => new()
        {
            Name = n, ConnectionString = $"Srvr=\"127.0.0.1:1\";Ref=\"{n}\";", PlatformVersion = install.Version
        };
        var a = Fake("isoA" + Guid.NewGuid().ToString("N")[..6]);
        var b = Fake("isoB" + Guid.NewGuid().ToString("N")[..6]);
        var sup = new OneC.Supervisor.Supervisor(new SupervisorOptions
        {
            HostExe = Path.Combine(AppContext.BaseDirectory, "OneC.Host.exe"), RecycleIdleAboveMb = 0,
            MonitorInterval = TimeSpan.FromHours(1), HostGlobalMaxSessions = 8, HostMaxWorkingSetMb = 1200
        });
        sup.Start(new[] { a, b }, new[] { install });
        return (sup, a, b);
    }

    private static int BudgetSessions(OneC.Supervisor.Supervisor s, string baseName) =>
        s.Send(baseName, Ops.Stats).Result!["budgetSessions"]!.GetValue<int>();

    [Fact]
    public void RoutesMoveOnlyOnceBothReplacementsAreReadyAndTheBudgetIsSplitNotMultiplied()
    {
        if (Gate.Skip(Install is null, "no x64 1C platform installed")) return;
        var (sup, a, b) = Start(Install!)!.Value;
        using (sup)
        {
            var old = sup.HostFor(a.Name);
            Assert.Same(old, sup.HostFor(b.Name));

            sup.Isolate(old, b, "test");

            var rest = sup.HostFor(a.Name);
            var iso = sup.HostFor(b.Name);
            Assert.NotSame(old, rest);
            Assert.Equal(b.Name, iso.Assignment.IsolatedBase);
            Assert.Equal((HostState.Ready, HostState.Ready), (rest.State, iso.State));
            Assert.True(old.Draining);                                   // takes no new work
            Assert.Equal(TransportOrBusy(old.Send(Ops.Stats)), Layers.Busy);
            Assert.Equal((2, 300), iso.Budget);                          // a quarter of 8 sessions / 1200 MB
            Assert.Equal(6, rest.Budget.Sessions);                       // the rest, minus what the old host held (0)
            Assert.True(rest.Budget.WorkingSetMb <= 900);                // ... and its working set

            sup.Tick();                                                  // nothing in flight: the old host stops
            Assert.True(SpinWait.SpinUntil(() => old.State == HostState.Exited, TimeSpan.FromSeconds(15)));
            Assert.Equal((6, 900), rest.Budget);                         // its share comes back
            Assert.Equal(6, BudgetSessions(sup, a.Name));                // and the host itself runs under it
            Assert.Contains(sup.Events, e => e.What.StartsWith("routes moved"));
        }
    }

    private static string TransportOrBusy(IpcResponse r) => r.Ok ? "ok" : r.Error!.Layer;

    [Fact]
    public void AReplacementThatFailsToStartLeavesEveryRouteWhereItWas()
    {
        if (Gate.Skip(Install is null, "no x64 1C platform installed")) return;
        var (sup, a, b) = Start(Install!)!.Value;
        using (sup)
        {
            var old = sup.HostFor(a.Name);
            sup.FailStartForTest = x => x.IsolatedBase is not null;    // the rest starts, the isolated one does not

            sup.Isolate(old, b, "test");

            Assert.Same(old, sup.HostFor(a.Name));
            Assert.Same(old, sup.HostFor(b.Name));
            Assert.False(old.Draining);
            Assert.Single(sup.Hosts);                                    // the rest's replacement was stopped again
            Assert.True(sup.Send(a.Name, Ops.Stats).Ok);
            Assert.Contains(sup.Events, e => e.What.StartsWith($"isolation of '{b.Name}' abandoned"));
        }
    }

    [Fact]
    public void ShuttingDownStopsRetiredHostsToo()
    {
        if (Gate.Skip(Install is null, "no x64 1C platform installed")) return;
        var (sup, a, b) = Start(Install!)!.Value;
        int oldPid;
        using (sup)
        {
            var old = sup.HostFor(a.Name);
            oldPid = old.Pid!.Value;
            sup.Isolate(old, b, "test");                                 // retired, not stopped yet (no Tick)
            Assert.False(Process.GetProcessById(oldPid).HasExited);
        }
        Assert.True(Gone(oldPid));
    }

    private static bool Gone(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.WaitForExit(15_000); }
        catch (ArgumentException) { return true; }
    }
}
