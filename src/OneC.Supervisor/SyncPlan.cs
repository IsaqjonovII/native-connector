using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OneC.Ipc;
using OneC.Sessions;

namespace OneC.Supervisor;

/// <summary>
/// <c>sync-plan --bases F --sync-config F</c>: fills in the tables of every base in the config that names
/// none — which of the datasets AIBA uses this base's own configuration has, and of what kind each is. One
/// connect per base, once (or after a 1C configuration update): nobody picks tables for 200 bases by hand.
/// </summary>
internal static class SyncPlan
{
    /// <summary>
    /// The tables AIBA's onec module gives a meaning to (its <c>canonical_mappings</c> and aliases) plus the
    /// ones the old Connector's table list adds. A base has some of them; the rest are skipped.
    /// </summary>
    public static readonly IReadOnlyList<string> Datasets = """
        ChartOfAccounts_Хозрасчетный AccountingRegister_Хозрасчетный
        AccumulationRegister_СебестоимостьПродажи AccumulationRegister_РозничнаяВыручка
        InformationRegister_УчетнаяПолитика InformationRegister_ДокументыФизическихЛиц InformationRegister_РегламентированныйПроизводственныйКалендарь
        Catalog_Контрагенты Catalog_ДоговорыКонтрагентов Catalog_Банки Catalog_БанковскиеСчета Catalog_Организации Catalog_Валюты Catalog_Склады
        Catalog_Номенклатура Catalog_НоменклатураПродаж Catalog_РасходыПериода Catalog_ТорговыеТочки Catalog_ИсточникиИнформацииПриОбращенииПокупателей
        Catalog_НомераГТД Catalog_СтраныМира Catalog_Сотрудники Catalog_СотрудникиОрганизаций Catalog_ФизическиеЛица Catalog_ПодразделенияОрганизаций
        Catalog_ГрафикиРаботыСотрудников Catalog_ГрафикиРаботы Catalog_ПроизводственныеКалендари
        Document_РеализацияТоваровУслуг Document_ПоступлениеТоваровУслуг Document_ПлатежноеПоручениеИсходящее Document_ПлатежноеПоручениеВходящее
        Document_СписаниеСРасчетногоСчета Document_ПоступлениеНаРасчетныйСчет Document_ВыпискаБанка Document_ЗаказПокупателя Document_ГТДИмпорт
        Document_РеализацияНоменклатурыПродаж Document_РеализацияУслуг Document_ПоступлениеНоменклатурыПродаж Document_ПоступлениеНоменклатуры
        Document_ПоступлениеНоменклатурыПродажВалютныйСписками Document_ОтчетОРозничныхПродажах Document_АктСверкиВзаиморасчетов
        Document_Операция Document_ОперацияБух Document_ВводНачальныхОстатков Document_ВводНачальныхОстатковПоВзаиморасчетамСКонтрагентами
        Document_ВводОстатковПоВзаиморасчетамСКонтрагентами Document_ВводОстатков
        Document_ПриемНаРаботу Document_ПриемНаРаботуВОрганизацию Document_Увольнение Document_УвольнениеИзОрганизаций
        Document_НачислениеЗарплаты Document_НачислениеЗарплатыРаботникамОрганизаций Document_ВедомостьНаВыплатуЗарплатыВБанк Document_ЗарплатаКВыплатеОрганизаций
        Document_НазначениеПлановогоНачисления Document_НазначениеПлановогоУдержания Document_ВводСведенийОПлановыхНачисленияхРаботниковОрганизаций
        Document_ВводСведенийОПлановыхУдержанияхРаботниковОрганизаций Document_Отпуск Document_ОтпускаОрганизаций Document_Командировка Document_КомандировкиОрганизаций
        Document_ОтсутствиеНаРаботе Document_ОтсутствиеНаРаботеОрганизаций Document_ВозвратНаРаботу Document_ВозвратНаРаботуОрганизаций
        Document_ТабельУчетаРабочегоВремени Document_ТабельУчетаРабочегоВремениОрганизации Document_БольничныйЛист
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Document and register history before <paramref name="from"/> is not copied (null = everything).</summary>
    public static async Task<int> Run(List<OneCBase> bases, SupervisorOptions options, string configPath, string? from)
    {
        var cfg = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        var todo = cfg["bases"]!.AsArray().OfType<JsonObject>().Where(b => b["tables"] is not JsonArray { Count: > 0 }).ToList();
        var names = todo.Select(b => (string)b["name"]!).ToHashSet(StringComparer.Ordinal);
        using var sup = new Supervisor(options);
        sup.Start(bases.Where(b => names.Contains(b.Name)));
        int failed = 0;
        await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (b, ct) =>
        {
            string name = (string)b["name"]!;
            var r = await sup.SendAsync(name, Ops.Tables, new JsonObject { ["details"] = new JsonArray(Datasets.Select(d => (JsonNode)d).ToArray()) }, 300_000, ct);
            if (!r.Ok) { Interlocked.Increment(ref failed); Console.Error.WriteLine($"{name}: {r.Error!.Layer}: {r.Error.Message}"); return; }
            var tables = new JsonArray();
            foreach (var t in r.Result!["tables"]!.AsArray().OfType<JsonObject>())
            {
                string family = (string)t["family"]!;
                var o = new JsonObject { ["table"] = (string)t["table"]!, ["name"] = (string)t["name"]!, ["family"] = family };
                if (from is not null && family is ("document" or "reg_accounting" or "reg_accumulation")) o["from"] = from;
                tables.Add(o);
            }
            lock (cfg) b["tables"] = tables;
            Console.WriteLine($"{name}: {tables.Count} tables");
        });
        string tmp = configPath + ".tmp";
        File.WriteAllText(tmp, cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.Move(tmp, configPath, overwrite: true);
        return failed == 0 ? 0 : 2;
    }
}
