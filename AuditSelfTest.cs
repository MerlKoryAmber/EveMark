using System.Globalization;
using Microsoft.Data.Sqlite;

namespace JitaWatch;

/// <summary>Самотест правок аудита: перестановки, частичная партия, сдвиги в сутки, аномалии, отсев no_trade.</summary>
public static class AuditSelfTest
{
    public static async Task<string> RunAsync()
    {
        var fails = new List<string>();
        var count = 0;
        void Check(string name, bool ok, string detail)
        {
            count++;
            if (!ok)
                fails.Add(name + ": " + detail);
        }

        // Перестановка: 10 млн и 12 млн, брокер 1.5%, по 2 в сутки на сторону.
        // На штуку остатка: (0.75% × 10 млн + 0.75% × 12 млн) × 2 = 330 000; в среднем остаётся полпартии → 165 000.
        var unit = FeeMath.RelistCostPerUnitDay(10_000_000m, 12_000_000m, 0.015m, 2m, 2m);
        Check("relist-unit", unit == 165_000m, unit.ToString(CultureInfo.InvariantCulture));

        var row = new BoardRow
        {
            TypeId = 1, Name = "t", BestBuy = 10_000_000m, BestSell = 12_000_000m, MarginIsk = 1_000_000m,
            Competitors = 4, BuyOrders = 9, SellOrders = 9, Hours = 48, BuyMovesDay = 2m, SellMovesDay = 2m
        };
        var set = new PortfolioSettings(Capital: 10_000_000_000, HorizonDays: 2m, MaxShareItem: 1m);
        // доля 1/(4+1) от 100 шт. = 20/сутки, партия 40: 20 × 1 млн − 40 × 165 000 = 13.4 млн
        var full = PortfolioBuilder.BuildCandidate(row, "jita", set, 0.015m, 100)!;
        Check("profit-batch", full.QtyMax == 40 && full.ProfitMax == 13_400_000m, $"q={full.QtyMax} p={full.ProfitMax}");
        Check("competitors-board", full.Competitors == 4, full.Competitors.ToString(CultureInfo.InvariantCulture));
        Check("profit-half", full.ProfitDay(20) == 6_700_000m, full.ProfitDay(20).ToString(CultureInfo.InvariantCulture));

        // Капитал режет партию до 10 шт.: это 5/сутки, а не прежние 10.
        var small = PortfolioBuilder.BuildCandidate(row, "jita", set with { Capital = 100_000_000 }, 0.015m, 100)!;
        Check("profit-capped", small.QtyMax == 10 && small.ProfitMax == 3_350_000m, $"q={small.QtyMax} p={small.ProfitMax}");

        // Фильтр вилки портфеля: 3–100% и средняя сделок внутри спреда.
        var real = row with { MarginFrac = 0.1m, Average = 11_000_000m };
        Check("spread-ok", SignalRule.RealSpread(real), "рабочая вилка отсеяна");
        Check("spread-wide", !SignalRule.RealSpread(real with { MarginFrac = 2.76m }), "276% прошло");
        Check("spread-outside", !SignalRule.RealSpread(real with { Average = 13_000_000m }), "средняя вне спреда прошла");
        Check("spread-no-average", !SignalRule.RealSpread(real with { Average = null }), "без средней прошла");
        var live = real with { DailyVolume = 100, BuyVolume = 9, SellVolume = 9 };
        var mixed = PortfolioBuilder.Build(set with { MinVolumeDay = 1 },
            [(live, "jita"), (live with { TypeId = 2, MarginFrac = 2.76m }, "jita")], 0.015m, null);
        Check("spread-portfolio", mixed.Rows.Count == 1 && mixed.RejectedCount.UnrealSpread == 1,
            $"rows={mixed.Rows.Count} unreal={mixed.RejectedCount.UnrealSpread}");

        // Обзор: недокачанный последний день отрезается, обычные выходные — нет.
        List<OverviewDay> Turn(params int[] types) => types.Select((n, i) => new OverviewDay($"2026-01-{i + 1:00}", n, n, n)).ToList();
        Check("overview-partial", MarketDb.TrimPartialTail(Turn(100, 98, 101, 99, 40)).Count == 4, "неполный день остался");
        Check("overview-weekend", MarketDb.TrimPartialTail(Turn(100, 98, 101, 99, 90)).Count == 5, "обычный день отрезан");

        // Часовые снимки: 4 шага, buy менялся 2 раза, sell 0; пара через ночь не считается.
        var t0 = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        List<(DateTime, decimal, decimal)> pts =
        [
            (t0, 3m, 9m), (t0.AddHours(-1), 2m, 9m), (t0.AddHours(-2), 2m, 9m),
            (t0.AddHours(-12), 7m, 8m), (t0.AddHours(-13), 6m, 8m), (t0.AddHours(-14), 6m, 8m)
        ];
        var (bd, sd) = MarketDb.MovesPerDay(pts);
        Check("moves-day", bd == 12m && sd == 0m, $"{bd}/{sd}");

        Check("moves-none", MarketDb.MovesPerDay([(t0, 1m, 2m), (t0.AddDays(-12), 3m, 4m)]) == (null, null), "нет пар — нет данных");
        var blind = PortfolioBuilder.BuildCandidate(row with { BuyMovesDay = null, SellMovesDay = null }, "jita", set, 0.015m, 100);
        Check("relist-unknown", blind is null, $"без данных перестановки не бесплатны: {blind?.ProfitMax}");

        // Аномалии по истории.
        var hist = Enumerable.Range(1, 20)
            .Select(i => (i.ToString("00", CultureInfo.InvariantCulture), 100L, 11_000_000m + (i % 2) * 200_000m)).ToList();
        Check("anomaly-normal", !Anomaly.IsSuspicious(row, hist), "обычная строка помечена");
        Check("anomaly-price", Anomaly.IsSuspicious(row with { BestBuy = 20_000_000m, BestSell = 22_000_000m }, hist), "цена");
        Check("anomaly-volume", Anomaly.IsSuspicious(row, [.. hist, ("21", 900L, 11_000_000m)]), "объём");

        // Отсев по имени не стирает no_trade.
        var path = Path.Combine(Path.GetTempPath(), "jita-audit-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var db = new MarketDb(path);
            await db.InitAsync();
            await db.UpsertNamesAsync([(1, "Boots idle"), (2, "Boots live"), (3, "Ore idle")]);
            await db.RejectAsync([1, 3], "no_trade", "2026-01-01");
            await db.RejectNamedAsync(n => n.StartsWith("Boots", StringComparison.Ordinal), "cosmetic", "2026-01-02");
            var on = await db.RejectedIdsAsync();
            Check("reject-on", on.SetEquals([1, 2, 3]), string.Join(',', on));
            var recheck = await db.RejectsToRecheckAsync("2026-01-03");
            Check("reject-recheck", recheck.SequenceEqual([3]), string.Join(',', recheck));
            await db.ClearRejectReasonsAsync(["cosmetic"]);
            var off = await db.RejectedIdsAsync();
            Check("reject-off", off.SetEquals([1, 3]), string.Join(',', off));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                File.Delete(path + suffix);
        }

        return fails.Count == 0
            ? "OK audit " + count.ToString(CultureInfo.InvariantCulture)
            : "FAIL\n" + string.Join("\n", fails);
    }
}
