using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace JitaWatch;

/// <summary>
/// Строка итога. Alive — вилка на следующий день ещё плюсовая. Profit — купили вчера по лучшей покупке,
/// продаём сегодня по лучшей продаже: доля в плюсе и медиана маржи. Bought / Sold — на следующий день сделки
/// региона доходили до нашей цены покупки / продажи с допуском 1% (мин/макс дня ESI), Both — до обеих.
/// </summary>
public sealed record BacktestRow(
    string Name,
    int Count,
    [property: JsonPropertyName("alive_pct")] double AlivePct,
    [property: JsonPropertyName("profit_pct")] double ProfitPct,
    [property: JsonPropertyName("margin_was")] double MarginWas,
    [property: JsonPropertyName("margin_day")] double MarginDay,
    [property: JsonPropertyName("bought_pct")] double BoughtPct,
    [property: JsonPropertyName("sold_pct")] double SoldPct,
    [property: JsonPropertyName("both_pct")] double BothPct);

public sealed record BacktestTable(string Title, IReadOnlyList<BacktestRow> Rows);

public sealed record BacktestDto(
    int Days, int Snapshots, int Moments, string? From, string? To, IReadOnlyList<BacktestTable> Tables);

/// <summary>Проверка порогов «Крика» на накопленных снимках: только то, что было известно в тот момент.</summary>
public static class Backtest
{
    /// <summary>Между моментами проверки: чаще — те же вилки считались бы по многу раз.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromHours(12);
    public static readonly TimeSpan AfterMin = TimeSpan.FromHours(22);
    public static readonly TimeSpan AfterMax = TimeSpan.FromHours(30);

    public readonly record struct Quote(double Buy, double Sell, long BuyVolume, long SellVolume, int BuyOrders, int SellOrders);

    public readonly record struct Bar(DateOnly Day, long Volume, double Average, double Low, double High);

    /// <summary>Вилка в момент проверки и её исход через сутки.</summary>
    public sealed record Sample(
        double Margin, int Hours, double DailyIsk, double Place, int WorkedDays, bool Alive, double MarginDay, bool? Bought, bool? Sold)
    {
        /// <summary>
        /// Place — где средняя сделок: 0 — у покупки, 1 — у продажи. WorkedDays — в скольких из 7 прошлых дней
        /// сделки доходили до обеих нынешних цен.
        /// </summary>
        public bool Inside => Place is >= 0 and <= 1;
    }

    private sealed record Open(DateTime At, int TypeId, Quote Quote, double Margin, int Hours, double DailyIsk, double Place, int WorkedDays);

    /// <summary>Лучшая цена за день сдвигается на шаг-другой: точного касания ждать нельзя.</summary>
    private const double Near = 0.01;

    public sealed class Engine(double salesTax, double brokerFee, IReadOnlyDictionary<int, Bar[]> history)
    {
        private readonly Dictionary<int, List<DateTime>> _live = [];
        private readonly List<DateTime> _snapshots = [];
        private readonly List<(DateTime At, List<Open> Items)> _open = [];
        private DateTime? _lastMoment;

        public List<Sample> Samples { get; } = [];
        public int Moments { get; private set; }

        private double Margin(double buy, double sell) =>
            sell * (1 - brokerFee - salesTax) - buy * (1 + brokerFee);

        private double Fraction(double buy, double sell) => Margin(buy, sell) / (buy * (1 + brokerFee));

        /// <summary>Снимки подавать по возрастанию времени.</summary>
        public void Add(DateTime at, IReadOnlyDictionary<int, Quote> quotes)
        {
            Close(at, quotes);
            _snapshots.Add(at);
            _snapshots.RemoveAll(t => t < at - SignalRule.Lookback);
            foreach (var (typeId, q) in quotes)
            {
                if (!_live.TryGetValue(typeId, out var run))
                    _live[typeId] = run = [];
                if (q.Buy <= 0 || Margin(q.Buy, q.Sell) <= 0
                    || q.BuyVolume < SignalRule.MinTouch || q.SellVolume < SignalRule.MinTouch)
                {
                    run.Clear();
                    continue;
                }

                run.Add(at);
                run.RemoveAll(t => t < at - SignalRule.Lookback);
            }

            if (_snapshots.Count < SignalRule.MinSnapshots || _lastMoment is DateTime last && at - last < Step)
                return;
            _lastMoment = at;
            _open.Add((at, quotes.Select(q => Look(at, q.Key, q.Value)).OfType<Open>().ToList()));
        }

        private Open? Look(DateTime at, int typeId, Quote q)
        {
            if (q.Buy <= 0 || !history.TryGetValue(typeId, out var bars))
                return null;
            var margin = Fraction(q.Buy, q.Sell);
            if (margin < (double)SignalRule.MinMarginFrac || margin > (double)SignalRule.MaxMarginFrac)
                return null;
            // Вчерашний день ESI выкладывает около 11:00 UTC: раньше его никто не видел.
            var known = DateOnly.FromDateTime(at - HistoryClock.PublishedAfter);
            var past = bars.Where(b => b.Day < known).TakeLast(7).ToArray();
            if (past.Length == 0)
                return null;
            var sorted = past.Select(b => b.Volume).Order().ToArray();
            var median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
            if (median < SignalRule.MinDailyVolume)
                return null;
            var lately = past.TakeLast(SignalRule.AverageDays).ToArray();
            var sold = lately.Sum(b => b.Volume);
            var average = sold > 0 ? lately.Sum(b => b.Average * b.Volume) / sold : lately.Average(b => b.Average);
            var take = Math.Max(1, median / Math.Max(1, Math.Max(q.BuyOrders, q.SellOrders)));
            var run = _live[typeId];
            return new Open(at, typeId, q, margin,
                run.Count == 0 ? 0 : (int)(at - run[0]).TotalHours,
                Margin(q.Buy, q.Sell) * Math.Min(take, Math.Min(q.BuyVolume, q.SellVolume)),
                (average - q.Buy) / (q.Sell - q.Buy),
                past.Count(b => Reached(b, q)));
        }

        private static bool Reached(Bar bar, Quote q) => bar.Low <= q.Buy * (1 + Near) && bar.High >= q.Sell * (1 - Near);

        private void Close(DateTime at, IReadOnlyDictionary<int, Quote> quotes)
        {
            _open.RemoveAll(o => at - o.At > AfterMax);
            foreach (var (_, items) in _open.Where(o => at - o.At >= AfterMin).ToList())
            {
                Moments++;
                foreach (var o in items)
                {
                    var found = quotes.TryGetValue(o.TypeId, out var q) && q.Buy > 0;
                    bool? bought = null, sold = null;
                    var next = DateOnly.FromDateTime(o.At).AddDays(1);
                    foreach (var bar in history[o.TypeId])
                    {
                        if (bar.Day != next)
                            continue;
                        bought = bar.Low <= o.Quote.Buy * (1 + Near);
                        sold = bar.High >= o.Quote.Sell * (1 - Near);
                    }

                    Samples.Add(new Sample(o.Margin, o.Hours, o.DailyIsk, o.Place, o.WorkedDays,
                        found && Margin(q.Buy, q.Sell) > 0,
                        found ? Fraction(o.Quote.Buy, q.Sell) : double.NaN,
                        bought, sold));
                }
            }

            _open.RemoveAll(o => at - o.At >= AfterMin);
        }
    }

    public static IReadOnlyList<BacktestTable> Tables(IReadOnlyList<Sample> all)
    {
        bool Hours(Sample s) => s.Hours >= SignalRule.MinHours;
        bool Isk(Sample s) => s.DailyIsk >= (double)SignalRule.MinDailyIsk;
        BacktestTable Split(string title, Func<Sample, bool> gate, Func<Sample, double> key, params (string Name, double From, double To)[] bands)
        {
            var pool = all.Where(gate).ToList();
            return new BacktestTable(title, bands.Select(b => Row(b.Name, pool.Where(s => key(s) >= b.From && key(s) < b.To).ToList())).ToList());
        }

        return
        [
            new BacktestTable("Итог",
            [
                Row("Крик", all.Where(s => Hours(s) && Isk(s) && s.Inside).ToList()),
                Row("Мимо цены", all.Where(s => Hours(s) && Isk(s) && !s.Inside).ToList()),
                Row("Прочие вилки 3–100%", all.Where(s => !Hours(s) || !Isk(s)).ToList())
            ]),
            Split("Крик по марже", s => Hours(s) && Isk(s) && s.Inside, s => s.Margin,
                ("3–5%", 0.03, 0.05), ("5–10%", 0.05, 0.10), ("10–20%", 0.10, 0.20), ("20–50%", 0.20, 0.50), ("50–100%", 0.50, 1.01)),
            Split("Крик по месту средней цены в спреде", s => Hours(s) && Isk(s) && s.Inside, s => s.Place,
                ("у покупки, до 20%", 0, 0.2), ("20–40%", 0.2, 0.4), ("40–60%", 0.4, 0.6), ("60–80%", 0.6, 0.8), ("у продажи, от 80%", 0.8, 1.01)),
            Split("Крик по прошлой неделе: дней, когда сделки доходили до обеих цен", s => Hours(s) && Isk(s) && s.Inside, s => s.WorkedDays,
                ("ни одного", 0, 1), ("1–2 дня", 1, 3), ("3–4 дня", 3, 5), ("5–7 дней", 5, 8)),
            Split("Все вилки 3–100% по прошлой неделе", _ => true, s => s.WorkedDays,
                ("ни одного", 0, 1), ("1–2 дня", 1, 3), ("3–4 дня", 3, 5), ("5–7 дней", 5, 8)),
            Split("По часам жизни (остальное как в Крике)", s => Isk(s) && s.Inside, s => s.Hours,
                ("меньше 6 ч", 0, 6), ("6–12 ч", 6, 12), ("12–24 ч", 12, 24), ("24–48 ч", 24, 49)),
            Split("По оценке в сутки (остальное как в Крике)", s => Hours(s) && s.Inside, s => s.DailyIsk,
                ("до 3 млн", double.MinValue, 3e6), ("3–10 млн", 3e6, 1e7), ("10–30 млн", 1e7, 3e7), ("30–100 млн", 3e7, 1e8), ("от 100 млн", 1e8, double.MaxValue))
        ];
    }

    public static BacktestRow Row(string name, IReadOnlyList<Sample> list)
    {
        static double Median(IEnumerable<double> values)
        {
            var v = values.Where(x => !double.IsNaN(x)).Order().ToArray();
            return v.Length == 0 ? 0 : v.Length % 2 == 1 ? v[v.Length / 2] : (v[v.Length / 2 - 1] + v[v.Length / 2]) / 2;
        }

        static double Share(int part, int whole) => whole == 0 ? 0 : Math.Round(100.0 * part / whole, 1);
        var known = list.Where(s => s.Bought is not null).ToList();
        return new BacktestRow(name, list.Count,
            Share(list.Count(s => s.Alive), list.Count),
            Share(list.Count(s => s.MarginDay > 0), list.Count),
            Math.Round(Median(list.Select(s => s.Margin)) * 100, 1),
            Math.Round(Median(list.Select(s => s.MarginDay)) * 100, 1),
            Share(known.Count(s => s.Bought == true), known.Count),
            Share(known.Count(s => s.Sold == true), known.Count),
            Share(known.Count(s => s.Bought == true && s.Sold == true), known.Count));
    }
}

/// <summary>Когда ESI обновляет дневную историю. Раньше этого часа вчерашнего дня ещё нет.</summary>
public static class HistoryClock
{
    /// <summary>ESI обновляет историю в 11:05 UTC (14:05 МСК); десять минут — запас.</summary>
    public static readonly TimeSpan PublishedAfter = new(11, 15, 0);

    /// <summary>
    /// Метка выпуска истории. Суффикс T11 ставит её после старой метки того же дня без часа:
    /// скачанное до 11:15 UTC считается устаревшим и докачивается.
    /// </summary>
    public static string Edition(DateTime utcNow) =>
        DateOnly.FromDateTime(utcNow - PublishedAfter).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T11";
}

public sealed partial class MarketDb
{
    private (int Days, DateTime At, BacktestDto Dto)? _backtest;
    private readonly SemaphoreSlim _backtestGate = new(1, 1);

    /// <summary>Своё соединение только на чтение: расчёт идёт десятки секунд и не должен держать стол.</summary>
    public async Task<BacktestDto> BacktestShoutAsync(int days, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 2, 120);
        await _backtestGate.WaitAsync(ct);
        try
        {
            if (_backtest is { } hit && hit.Days == days && DateTime.UtcNow - hit.At < TimeSpan.FromHours(1))
                return hit.Dto;
            var fees = await GetSettingsAsync(ct);
            var dto = await Task.Run(() => RunBacktest(days, fees, ct), ct);
            _backtest = (days, DateTime.UtcNow, dto);
            return dto;
        }
        finally
        {
            _backtestGate.Release();
        }
    }

    private BacktestDto RunBacktest(int days, FeeSettings fees, CancellationToken ct)
    {
        using var conn = new SqliteConnection($"Data Source={_path};Mode=ReadOnly");
        conn.Open();
        var since = DateTime.UtcNow.AddDays(-days);
        var history = new Dictionary<int, Backtest.Bar[]>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT type_id, day, volume, CAST(average AS REAL), CAST(lowest AS REAL), CAST(highest AS REAL)
                FROM daily_history WHERE region_id = $forge AND day >= $from ORDER BY type_id, day
                """;
            cmd.Parameters.AddWithValue("$forge", TradeHubs.ForgeRegionId);
            cmd.Parameters.AddWithValue("$from", since.AddDays(-14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            using var reader = cmd.ExecuteReader();
            var current = 0;
            var bars = new List<Backtest.Bar>();
            void Flush()
            {
                if (bars.Count > 0)
                    history[current] = bars.ToArray();
                bars.Clear();
            }

            while (reader.Read())
            {
                var typeId = ReadInt(reader, 0);
                if (typeId != current)
                {
                    Flush();
                    current = typeId;
                }

                bars.Add(new Backtest.Bar(DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ReadLong(reader, 2), reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5)));
            }

            Flush();
        }

        var snapshots = new List<(long Id, DateTime At)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, taken_at FROM snapshot WHERE taken_at >= $since ORDER BY taken_at";
            cmd.Parameters.AddWithValue("$since", Stamp(since));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                snapshots.Add((reader.GetInt64(0), DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        var engine = new Backtest.Engine((double)fees.SalesTax, (double)fees.BrokerFee, history);
        using var quotes = conn.CreateCommand();
        quotes.CommandText = """
            SELECT type_id, CAST(best_buy AS REAL), CAST(best_sell AS REAL), buy_volume, sell_volume, buy_orders, sell_orders
            FROM quote WHERE snapshot_id = $id AND best_buy IS NOT NULL
            """;
        var pId = quotes.Parameters.Add("$id", SqliteType.Integer);
        foreach (var (id, at) in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            pId.Value = id;
            var map = new Dictionary<int, Backtest.Quote>();
            using var reader = quotes.ExecuteReader();
            while (reader.Read())
                map[ReadInt(reader, 0)] = new Backtest.Quote(reader.GetDouble(1), reader.GetDouble(2),
                    ReadLong(reader, 3), ReadLong(reader, 4), ReadInt(reader, 5), ReadInt(reader, 6));
            engine.Add(at, map);
        }

        return new BacktestDto(days, snapshots.Count, engine.Moments,
            snapshots.Count > 0 ? Stamp(snapshots[0].At) : null, snapshots.Count > 0 ? Stamp(snapshots[^1].At) : null,
            Backtest.Tables(engine.Samples));
    }
}
