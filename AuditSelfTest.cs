using System.Globalization;
using Microsoft.Data.Sqlite;

namespace JitaWatch;

/// <summary>Самотест правок аудита: перестановки, частичная партия, сдвиги в сутки, аномалии, отсев no_trade.</summary>
public static class AuditSelfTest
{
    private static async Task<(long Fill, long Gone)> SumsAsync(string path)
    {
        await using var conn = new SqliteConnection($"Data Source={path}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT (SELECT COALESCE(SUM(volume),0) FROM watch_fill), (SELECT COALESCE(SUM(volume),0) FROM watch_gone)";
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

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
        var live = real with { DailyVolume = 100, BuyVolume = 9, SellVolume = 9, WorkedDays = 3 };
        var mixed = PortfolioBuilder.Build(set with { MinVolumeDay = 1 },
            [(live, "jita"), (live with { TypeId = 2, MarginFrac = 2.76m }, "jita")], 0.015m, null);
        Check("spread-portfolio", mixed.Rows.Count == 1 && mixed.RejectedCount.UnrealSpread == 1,
            $"rows={mixed.Rows.Count} unreal={mixed.RejectedCount.UnrealSpread}");

        // Обзор: недокачанный последний день отрезается, обычные выходные — нет.
        List<OverviewDay> Turn(params int[] types) => types.Select((n, i) => new OverviewDay($"2026-01-{i + 1:00}", n, n, n)).ToList();
        Check("overview-partial", MarketDb.TrimPartialTail(Turn(100, 98, 101, 99, 40)).Count == 4, "неполный день остался");
        Check("overview-weekend", MarketDb.TrimPartialTail(Turn(100, 98, 101, 99, 90)).Count == 5, "обычный день отрезан");

        var idle = PortfolioBuilder.Build(set with { MinVolumeDay = 1 },
            [(live with { WorkedDays = 2 }, "jita"), (live with { TypeId = 2, WorkedDays = null }, "jita")], 0.015m, null);
        Check("worked-portfolio", idle.Rows.Count == 0 && idle.RejectedCount.FewDays == 2, $"rows={idle.Rows.Count} few={idle.RejectedCount.FewDays}");
        Check("worked-day", SignalRule.Worked(100.9, 198.1, 100, 200) && !SignalRule.Worked(101.1, 200, 100, 200) && !SignalRule.Worked(100, 197.9, 100, 200),
            "допуск 1% с обеих сторон");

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

        // Портфель: измеренная станция ограничивает объём региона, но не поднимает его.
        var vol = live;
        (long Volume, bool Station) Take(long? station)
        {
            var got = PortfolioBuilder.Candidates(set with { MinVolumeDay = 1 }, [(vol with { StationDay = station }, "jita")], 0.015m).List;
            return got.Count == 0 ? (0, false) : (got[0].VolumeDay, got[0].StationVolume);
        }

        Check("station-none", Take(null) == (100, false), Take(null).ToString());
        Check("station-cap", Take(40) == (40, true), Take(40).ToString());
        Check("station-above", Take(500) == (100, true), Take(500).ToString());
        Check("station-dead", Take(0) == (0, false), "по измерению сделок нет, а позиция осталась");

        // Часы наблюдения: простой не в счёт.
        var p0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var polls = Enumerable.Range(0, 13).Select(i => p0.AddMinutes(i * 5))
            .Concat(Enumerable.Range(0, 13).Select(i => p0.AddHours(10).AddMinutes(i * 5))).ToList();
        Check("coverage", WatchCoverage.Hours(polls, p0) == 2 && WatchCoverage.Hours(polls, p0.AddHours(10)) == 1,
            WatchCoverage.Hours(polls, p0).ToString(CultureInfo.InvariantCulture));

        // Автослежение: половина мест — нужным, дальше недавно выпавшие, старше 48 часов — вон.
        var plan = AutoWatch.Plan(new Dictionary<int, DateTime>
        {
            [1] = p0, [2] = p0.AddHours(-1), [3] = p0.AddHours(-30), [4] = p0.AddHours(-49), [5] = p0.AddHours(-2)
        }, [1, 10, 11, 12], 4, p0);
        Check("auto-plan", plan.SetEquals([1, 10, 2, 5]), string.Join(',', plan));
        Check("auto-off", AutoWatch.Plan(new Dictionary<int, DateTime> { [1] = p0 }, [1], 0, p0).Count == 0, "лимит 0");
        Check("auto-rank", AutoWatch.Rank([1, 2, 3, 4], [3, 9, 8, 7], 5).SequenceEqual([1, 2, 3, 9, 8]),
            string.Join(',', AutoWatch.Rank([1, 2, 3, 4], [3, 9, 8, 7], 5)));

        // Прореживание: свежие целиком, старые — первый в каждой четверти суток.
        {
            var now = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
            var old = new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc);
            var snaps = Enumerable.Range(0, 24).Select(h => ((long)h, old.AddHours(h).AddMinutes(5)))
                .Concat(Enumerable.Range(0, 24).Select(h => (100L + h, now.AddDays(-13).AddHours(h)))).ToList();
            var extra = SnapshotThinning.Extra(snaps, now);
            Check("thin", extra.Count == 20 && extra.All(id => id < 24) && !extra.Intersect([0L, 6, 12, 18]).Any(), string.Join(',', extra));
        }

        // Выпуск истории: до 11:15 UTC — вчерашний; старая метка того же дня считается устаревшей.
        var early = HistoryClock.Edition(new DateTime(2026, 1, 5, 11, 14, 0, DateTimeKind.Utc));
        var late = HistoryClock.Edition(new DateTime(2026, 1, 5, 11, 15, 0, DateTimeKind.Utc));
        Check("edition", early == "2026-01-04T11" && late == "2026-01-05T11"
            && string.CompareOrdinal("2026-01-05", late) < 0 && string.CompareOrdinal("2026-01-05", early) > 0, early + " " + late);

        // Бэктест: 1 — выжила, 2 — продажа упала, 3 — пропала, 4 — средняя вне спреда.
        {
            var start = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
            Backtest.Bar[] Bars(double avg) => Enumerable.Range(1, 11)
                .Select(i => new Backtest.Bar(new DateOnly(2026, 1, i), 1000, avg, 10.05e6, 11e6)).ToArray();
            var engine = new Backtest.Engine(0, 0, new Dictionary<int, Backtest.Bar[]>
                { [1] = Bars(11e6), [2] = Bars(11e6), [3] = Bars(11e6), [4] = Bars(20e6) });
            var fork = new Backtest.Quote(10e6, 12e6, 100, 100, 1, 1);
            for (var i = -7; i <= 0; i++)
                engine.Add(start.AddHours(i), new Dictionary<int, Backtest.Quote> { [1] = fork, [2] = fork, [3] = fork, [4] = fork });
            engine.Add(start.AddHours(23), new Dictionary<int, Backtest.Quote>
                { [1] = fork, [2] = fork with { Sell = 9e6 }, [4] = fork });
            // момент — второй снимок, за 6 часов до start; исход — через 29 часов
            Check("bt-moment", engine.Moments == 1 && engine.Samples.Count == 4 && engine.Samples.All(s => s.Hours == 1),
                $"m={engine.Moments} n={engine.Samples.Count}");
            var one = Backtest.Row("x", engine.Samples.Where(s => s.Inside).ToList());
            Check("bt-row", one is { Count: 3, AlivePct: 33.3, ProfitPct: 33.3, MarginWas: 20, BoughtPct: 100, SoldPct: 0, BothPct: 0 }, one.ToString());
            Check("bt-worked", engine.Samples.All(s => s.WorkedDays == 0) && Backtest.Tables(engine.Samples.Select(s => s with { WorkedDays = 3 }).ToList())
                .Single(t => t.Title.StartsWith("По рабочим дням", StringComparison.Ordinal)).Rows[2].Count == 3, "до продажи 12 млн дни не доходили");
            Check("bt-place", engine.Samples.Count(s => s.Inside && Math.Abs(s.Place - 0.5) < 1e-9) == 3, "11 млн между 10 и 12 — середина");
            Check("bt-shout", Backtest.Tables(engine.Samples)[0].Rows[0].Count == 0
                && Backtest.Tables(engine.Samples.Select(s => s with { WorkedDays = 3 }).ToList())[0].Rows is [{ Count: 3 }, { Count: 0 }, { Count: 1 }, { Count: 4 }],
                "Крик / старые пороги / Мимо / все");
        }

        // Отсев по имени не стирает no_trade.
        var path = Path.Combine(Path.GetTempPath(), "jita-audit-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var db = new MarketDb(path);
            await db.InitAsync();
            await db.UpsertNamesAsync([(1, "Boots idle"), (2, "Boots live"), (3, "Ore idle")]);
            await db.RejectAsync([1, 3], "no_trade", "2026-01-01");
            static string? Boots(string n) => n.StartsWith("Boots", StringComparison.Ordinal) ? "cosmetic" : null;
            Check("reject-fresh", await db.SyncNameRejectsAsync(Boots, "2026-01-02") == 2
                && await db.SyncNameRejectsAsync(Boots, "2026-01-02") == 0, "второй проход должен быть пустым");
            var on = await db.RejectedIdsAsync();
            Check("reject-on", on.SetEquals([1, 2, 3]), string.Join(',', on));
            var recheck = await db.RejectsToRecheckAsync("2026-01-03");
            Check("reject-recheck", recheck.SequenceEqual([3]), string.Join(',', recheck));
            await db.SyncNameRejectsAsync(_ => null, "2026-01-02");
            var off = await db.RejectedIdsAsync();
            Check("reject-off", off.SetEquals([1, 3]), string.Join(',', off));

            // Сделки станции: обычная, со сменой цены, выкупленный у края, снятый в глубине, после простоя.
            const long jita = TradeHubs.JitaStationId;
            await db.UpsertLocationsAsync([new LocationMetaRow(jita, "Jita", TradeHubs.JitaSystemId, "Jita", TradeHubs.ForgeRegionId, "jita")]);
            await db.AddWatchAsync(34, jita, TradeHubs.ForgeRegionId, "");
            WatchOrderSnap Sell(long id, decimal price, long left) => new(id, 34, jita, false, price, left);
            await db.ApplyWatchBookAsync(34, jita, [Sell(1, 10, 100), Sell(2, 11, 50), Sell(3, 12, 30), Sell(4, 20, 900)]);
            await db.ApplyWatchBookAsync(34, jita, [Sell(1, 10, 90), Sell(2, 10.5m, 45), Sell(3, 12, 30)]);
            await db.ApplyWatchBookAsync(34, jita, [Sell(3, 12, 30)]);
            var sums = await SumsAsync(path);
            Check("fills", sums.Fill == 15, $"10 + 5 со сменой цены: {sums.Fill}");
            Check("gone", sums.Gone == 135, $"90 + 45 у края, 900 в глубине не в счёт: {sums.Gone}");
            await db.ApplyWatchBookAsync(34, jita, [Sell(3, 12, 1)], record: false);
            Check("after-gap", await SumsAsync(path) == sums, "разница за простой записана как сделки");
            Check("poll-gap", !await db.BeginWatchPollAsync() && await db.BeginWatchPollAsync(), "первый опрос — после простоя, второй — нет");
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
