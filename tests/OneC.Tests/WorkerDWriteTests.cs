using System.Diagnostics;
using System.Text.Json.Nodes;
using OneC.Host;
using OneC.Sessions;
using Xunit;

namespace OneC.Tests;

/// <summary>W3: busy waits stay below the command deadline; a deadline before the start is Busy, never "started".</summary>
public class WriteWaitTests
{
    private static OneCBase Server(string name = "w3") => new() { Name = name, ConnectionString = "Srvr=\"s\";Ref=\"r\";" };

    [Fact]
    public void AStartDeadlineCutsEveryWriteBudgetOfItsRequestOnly()
    {
        var gate = TimeSpan.FromMinutes(2);
        var soon = DateTime.UtcNow.AddSeconds(5);
        using (WriteWait.StartBy(soon))
        {
            Assert.Equal(soon, WriteWait.Budget(gate));
            Assert.Equal(soon, WriteWait.Cap(DateTime.UtcNow.AddMinutes(10)));
            var earlier = DateTime.UtcNow.AddSeconds(1);
            Assert.Equal(earlier, WriteWait.Cap(earlier));                  // an earlier bound stays
        }
        Assert.True(WriteWait.Budget(gate) > DateTime.UtcNow.AddMinutes(1)); // the scope ended: back to the gate budget
        using (WriteWait.StartBy(null)) Assert.True(WriteWait.Budget(gate) > DateTime.UtcNow.AddMinutes(1));
    }

    [Fact]
    public void DeadlineDuringGateWait_IsBusyNotTimeout()
    {
        var gates = new WriteGates();
        var b = Server();
        using var release = new ManualResetEventSlim(false);
        using var holding = new ManualResetEventSlim(false);
        // Post has a limit of 1: hold it.
        var holder = Task.Run(() => WriteWait.Gated(gates, b, WriteKind.Post, DateTime.UtcNow.AddMinutes(1),
            s => { holding.Set(); release.Wait(); return 0; }, CancellationToken.None));
        Assert.True(holding.Wait(5000));

        using var deadline = new CancellationTokenSource(150);
        bool ran = false;
        var e = Assert.Throws<WriteRejected>(() => WriteWait.Gated(gates, b, WriteKind.Post, DateTime.UtcNow.AddMinutes(2),
            s => { ran = true; return 1; }, deadline.Token));
        Assert.True(e.InFlight);                 // Operations → layer Busy → CommandRunner started:false
        Assert.Contains("nothing was written", e.Message);
        Assert.False(ran);
        release.Set();
        holder.Wait(5000);
    }

    [Fact]
    public void DeadlineDuringStripeWait_IsBusy()
    {
        using var stripe = new SemaphoreSlim(0, 1);           // another write with the marker holds it
        using var deadline = new CancellationTokenSource(100);
        var e = Assert.Throws<WriteRejected>(() =>
            WriteWait.EnterStripe(stripe, "AIBA_BANK_7KQ2M3ABCD", DateTime.UtcNow.AddMinutes(2), deadline.Token));
        Assert.True(e.InFlight);
    }

    [Fact]
    public void StripeAndGateShareOneBudget()
    {
        // Before: stripe 2 min + gate 2 min = 4 min, past the 240 s command deadline. Now one budget.
        var gates = new WriteGates();
        var b = Server("w3-budget");
        using var stripe = new SemaphoreSlim(0, 1);
        _ = Task.Delay(300).ContinueWith(_ => stripe.Release());
        using var release = new ManualResetEventSlim(false);
        using var holding = new ManualResetEventSlim(false);
        var holder = Task.Run(() => WriteWait.Gated(gates, b, WriteKind.Post, DateTime.UtcNow.AddMinutes(1),
            s => { holding.Set(); release.Wait(); return 0; }, CancellationToken.None));
        Assert.True(holding.Wait(5000));

        var sw = Stopwatch.StartNew();
        var until = DateTime.UtcNow.AddMilliseconds(600);
        WriteWait.EnterStripe(stripe, "AIBA_BANK_7KQ2M3ABCD", until, CancellationToken.None);
        var e = Assert.Throws<WriteRejected>(() => WriteWait.Gated(gates, b, WriteKind.Post, until, s => 1, CancellationToken.None));
        sw.Stop();
        Assert.True(e.InFlight);
        Assert.InRange(sw.ElapsedMilliseconds, 450, 1100);   // ≈ 600 ms in all, not 2 × 600
        release.Set();
        holder.Wait(5000);
    }

    [Fact]
    public void QueuedWorkCanNeverStartAfterBusyWasReported()
    {
        var gates = new WriteGates();
        using var cts = new CancellationTokenSource();
        WriteStart? seen = null;
        var e = Assert.Throws<WriteRejected>(() => WriteWait.Gated<int>(gates, Server("w3-queued"), WriteKind.Create, DateTime.UtcNow.AddMinutes(1),
            s => { seen = s; cts.Cancel(); throw new OperationCanceledException(cts.Token); }, cts.Token));
        Assert.True(e.InFlight);
        // The work item still queued on the session thread runs later: it must not start.
        Assert.False(seen!.TryStart(CancellationToken.None));
        Assert.False(seen.HasStarted);
    }

    [Fact]
    public void StartedWorkKeepsTimeout()
    {
        var gates = new WriteGates();
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => WriteWait.Gated(gates, Server("w3-started"), WriteKind.Create, DateTime.UtcNow.AddMinutes(1),
            s =>
            {
                Assert.True(s.TryStart(cts.Token));
                cts.Cancel();                                      // the deadline fires while 1C works
                cts.Token.ThrowIfCancellationRequested();
                return 0;
            }, cts.Token));
    }
}

/// <summary>D-VED-1 identity (GPT): a coded НомераГТД found by its Наименование is reused only when its Код holds that
/// declaration number; the Код lookup and an uncoded catalog need no such check.</summary>
public class GtdNumberIdentityTests
{
    [Theory]
    [InlineData("Справочник.НомераГТД", true, null, true)]
    [InlineData("Справочник.НомераГТД", true, "Код", false)]
    [InlineData("Справочник.НомераГТД", false, null, false)]
    [InlineData("Справочник.Номенклатура", true, null, false)]
    public void OnlyACodedCatalogFoundByName_IsChecked(string table, bool hasCode, string? keyField, bool check) =>
        Assert.Equal(check, RefResolver.GtdFoundByName(table, hasCode, keyField));

    [Theory]
    [InlineData("27019/30.10.2026/0096140", "27019/30.10.2026/0096140", true)]
    [InlineData(" 27019/30.10.2026/0096140 ", "27019/30.10.2026/0096140  ", true)]
    [InlineData("27019/30.10.2026/0096140", "000000012", false)]
    [InlineData("27019/30.10.2026/0096140", "", false)]
    [InlineData("27019/30.10.2026/0096140", null, false)]
    [InlineData("", "", false)]
    public void TheElementsCode_MustHoldTheNumber(string number, string? code, bool holds) =>
        Assert.Equal(holds, RefResolver.GtdCodeHolds(number, code));
}

/// <summary>W2: a pinned id that does not exist is an error for a write v2 body, never a name fall back.</summary>
public class PinnedIdTests
{
    [Fact]
    public void MissingPinnedId_IsErrorWhenFinal()
    {
        var d = RefResolver.StaleId("Контрагент", "Справочник.Контрагенты", "8f0e0c1a-0000-0000-0000-000000000001", final: true);
        Assert.Equal(WriteDiagnostic.Error, d.Level);
        Assert.Equal("pinned_ref_missing", d.Code);
    }

    [Fact]
    public void MissingPinnedId_StaysWarnForFirstGeneration()
    {
        var d = RefResolver.StaleId("Контрагент", "Справочник.Контрагенты", "8f0e0c1a-0000-0000-0000-000000000001", final: false);
        Assert.Equal(WriteDiagnostic.Warn, d.Level);
        Assert.Equal("stale_ref_id_ignored", d.Code);
    }

    [Theory]
    [InlineData("""{ "Date": "2026-10-14", "Комментарий": "AIBA_BANK_1: x" }""", false)]
    [InlineData("""{ "Date": "2026-10-14", "Комментарий": "AIBA_BANK_1: x", "_strict": true }""", true)]
    [InlineData("""{ "Date": "2026-10-14", "Комментарий": "AIBA_BANK_1: x", "_autofill": false }""", true)]
    [InlineData("""{ "Date": "2026-10-14", "Комментарий": "To'lov AIBA_BANK_7KQ2M3ABCD", "_idempotencyMarker": "AIBA_BANK_7KQ2M3ABCD" }""", true)]
    public void V2BodiesPinIds(string json, bool v2)
        => Assert.Equal(v2, DocumentWriter.IsV2(DocumentWriteBody.Parse(JsonNode.Parse(json)!.AsObject(), "AIBA_")));
}

/// <summary>W1: the pre-create marker check reads a date window, not the whole document table.</summary>
public class MarkerWindowTests
{
    [Fact]
    public void CreateCheck_IsBoundedByTheBodyDate()
    {
        var (text, from, to) = DocumentWriter.MarkerQuery("СписаниеСРасчетногоСчета", token: true, new DateTime(2026, 10, 14, 15, 30, 0));
        Assert.Contains("Т.Дата >= &from И Т.Дата < &to", text);
        Assert.Equal(new DateTime(2026, 10, 13), from);
        Assert.Equal(new DateTime(2026, 10, 16), to);              // the whole of day+1 is inside
        Assert.Contains("ПОДОБНО &m", text);
    }

    [Fact]
    public void DuplicateCardHistoryIsBoundedToTheCandidatesTheOrganizationAndTheDocumentsYear()
    {
        string q = RefResolver.LastUsedAccountQuery("Документ.ПлатежноеПоручениеВходящее", "СчетОрганизации");
        Assert.StartsWith("ВЫБРАТЬ РАЗЛИЧНЫЕ ПЕРВЫЕ 2 ", q);               // two distinct cards = no single answer
        Assert.Contains("Д.Проведен", q);
        Assert.Contains("Д.Дата >= &from И Д.Дата < &to", q);
        Assert.Contains("Д.СчетОрганизации В (&cards)", q);
        Assert.Contains("Д.Организация = &org", q);
        Assert.DoesNotContain("УПОРЯДОЧИТЬ", q);                           // never "the latest wins"

        // Every bound or no history: no organization resolved is no read, never a query over every organization.
        var day = new DateTime(2026, 12, 2);
        object org = new();
        Assert.True(RefResolver.CanReadHistory("Документ.X", day, "СчетОрганизации", org));
        Assert.False(RefResolver.CanReadHistory("Документ.X", day, "СчетОрганизации", organization: null));
        Assert.False(RefResolver.CanReadHistory(null, day, "СчетОрганизации", org));
        Assert.False(RefResolver.CanReadHistory("Документ.X", null, "СчетОрганизации", org));
        Assert.False(RefResolver.CanReadHistory("Документ.X", day, "Счет; ВЫБРАТЬ", org));
    }

    [Fact]
    public void DeletionMarkedOnesAreReadButSortedAfterActiveOnes()
    {
        // Read so a create can say it is replacing a deleted one (Q5); sorted last so they never push an active one out.
        var (text, _, _) = DocumentWriter.MarkerQuery("СписаниеСРасчетногоСчета", token: true, around: null);
        Assert.DoesNotContain("НЕ Т.ПометкаУдаления", text);
        Assert.Contains("Т.ПометкаУдаления КАК x", text);
        Assert.EndsWith("УПОРЯДОЧИТЬ ПО Т.ПометкаУдаления, Т.Дата УБЫВ", text);
    }

    [Fact]
    public void ExplicitFindWithoutDate_IsTheFullScan()
    {
        var (text, from, to) = DocumentWriter.MarkerQuery("СписаниеСРасчетногоСчета", token: false, around: null);
        Assert.DoesNotContain("&from", text);
        Assert.Null(from);
        Assert.Null(to);
    }
}
