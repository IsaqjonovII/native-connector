using System.Text.Json.Nodes;
using OneC.Host;
using OneC.Ipc;
using OneC.Supervisor;
using Xunit;

namespace OneC.Tests;

/// <summary>The cloud's adapter_read QUERY on a native base: reply shape and the select-only guard.</summary>
public class AdapterReadTests
{
    [Theory]
    [InlineData("ВЫБРАТЬ 1", true)]
    [InlineData("  выбрать Т.Ссылка ИЗ Справочник.Х КАК Т", true)]
    [InlineData("select 1", true)]
    [InlineData("// note\n// more\nВЫБРАТЬ 1", true)]
    [InlineData("ВЫБРАТЬРАЗЛИЧНЫЕ 1", false)]
    [InlineData("УНИЧТОЖИТЬ Т", false)]
    [InlineData("// only a comment", false)]
    [InlineData("", false)]
    public void Only_a_select_is_run(string text, bool ok) => Assert.Equal(ok, QueryService.IsSelect(text));

    [Fact]
    public void Rows_come_back_in_the_old_adapter_shape()
    {
        var rows = new JsonArray(new JsonObject { ["m"] = "AIBA_SENTINEL", ["Счет"] = "20208000105290030001" });
        var r = CommandRunner.AdapterReadReply(IpcResponse.Success(1, new JsonObject { ["rows"] = rows }, 5));
        Assert.True((bool)r["ok"]!);
        Assert.Equal(200, (int)r["status"]!);
        Assert.True((bool)r["body"]!["success"]!);
        Assert.Equal("20208000105290030001", (string?)r["body"]!["data"]![0]!["Счет"]);
    }

    [Fact]
    public void A_failed_query_is_an_error_never_an_empty_success()
    {
        var r = CommandRunner.AdapterReadReply(IpcResponse.Failure(1, IpcError.Of(Layers.Runtime, "Поле не найдено"), 5));
        Assert.True((bool)r["ok"]!);
        Assert.False((bool)r["body"]!["success"]!);
        Assert.Equal("Поле не найдено", (string?)r["body"]!["error"]);
        Assert.Null(r["body"]!["data"]);
    }

    [Fact]
    public void A_refused_request_did_not_run()
    {
        var r = CommandRunner.AdapterReadReply(IpcResponse.Failure(1, IpcError.Of(Layers.Validation, "'query' must start with ВЫБРАТЬ or SELECT"), 1));
        Assert.False((bool)r["ok"]!);
        Assert.Equal("validation", (string?)r["error_code"]);
    }

    [Fact]
    public void An_answer_too_big_for_the_result_route_is_refused()
    {
        var rows = new JsonArray();
        var cell = new string('x', 1024);
        for (int i = 0; i < 8 * 1024; i++) rows.Add(new JsonObject { ["v"] = cell });
        var r = CommandRunner.AdapterReadReply(IpcResponse.Success(1, new JsonObject { ["rows"] = rows }, 5));
        Assert.False((bool)r["ok"]!);
        Assert.Equal("too_large", (string?)r["error_code"]);
    }

    [Fact]
    public void Core_catalog_rows_ride_the_metadata_snapshot_and_reconcile_by_catalog()
    {
        var rows = new List<JsonObject>
        {
            new() { ["id"] = "c-860", ["code"] = "860", ["name"] = "сум.", ["catalogName"] = "Валюты" },
            new() { ["id"] = "c-860", ["code"] = "860", ["name"] = "сум.", ["catalogName"] = "Валюты" },
            new() { ["code"] = "x", ["catalogName"] = "Валюты" }
        };
        var tables = CommandRunner.MetadataRows(new JsonObject(), [], DateTimeOffset.UnixEpoch, "b", rows);
        var core = tables.Single(t => t.Table == "Meta1C_Write_CatalogCore").Rows;
        Assert.Equal("catalog:Валюты:c-860", Assert.Single(core).Key);
        var read = CommandRunner.ReadNamespaces(new JsonObject(), [], ["Валюты"]);
        Assert.True(CommandRunner.InReadScope("catalog:Валюты:gone", read));
        Assert.False(CommandRunner.InReadScope("catalog:Склады:kept", read));
    }

    [Fact]
    public void The_build_announces_adapter_read() =>
        Assert.Contains(CommandRunner.AdapterReadCapability, CommandRunner.Capabilities);
}
