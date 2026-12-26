using System.Globalization;
using Microsoft.Data.Sqlite;

namespace JitaWatch;

/// <summary>Объём станции: Low — точно прошедшие сделки, High — вместе с исчезнувшими у края стакана ордерами.</summary>
public sealed record StationFlow(double Hours, long LowDay, long HighDay);

public sealed partial class MarketDb
{
    public Task<int> GetAutoWatchLimitAsync(CancellationToken ct = default) =>
        WithAsync(async conn => AutoWatchLimit(await ReadSettingMapAsync(conn)), ct);

    private static int AutoWatchLimit(Dictionary<string, string> map) =>
        Math.Clamp(ParseInt(map, AutoWatch.LimitKey, AutoWatch.DefaultLimit), 0, AutoWatch.MaxLimit);

    public Task SaveAutoWatchLimitAsync(int limit, CancellationToken ct = default) =>
        WithAsync(conn => UpsertSettingAsync(conn, AutoWatch.LimitKey,
            Math.Clamp(limit, 0, AutoWatch.MaxLimit).ToString(CultureInfo.InvariantCulture)), ct);

    /// <summary>Пересобрать автослежение по последнему снимку. Ручные записи не меняются.</summary>
    public async Task<int> RefreshAutoWatchAsync(CancellationToken ct = default)
    {
        var limit = await GetAutoWatchLimitAsync(ct);
        IReadOnlyList<int> wanted = [];
        if (limit > 0)
        {
            var fees = await GetSettingsAsync(ct);
            // Часы не требуем: за вилкой надо следить раньше, чем она дорастёт до порога портфеля.
            // Конкурентов тоже: пока слежения нет, их число — грубая оценка по полосе.
            var settings = await GetPortfolioSettingsAsync(ct) with { MinHours = 0, MaxCompetitors = 0 };
            var sourced = new List<(BoardRow Row, string Location)>();
            if (settings.SourceJita)
                sourced.AddRange((await LoadBoardRowsAsync(new BoardSources(true, false), ct)).Select(r => (r, "jita")));
            if (settings.SourcePerimeter)
                sourced.AddRange((await LoadBoardRowsAsync(new BoardSources(false, true), ct)).Select(r => (r, "perimeter")));
            var portfolio = PortfolioBuilder.Candidates(settings, sourced, fees.BrokerFee).List
                .OrderByDescending(c => c.ProfitMax).ThenBy(c => c.TypeId).Select(c => c.TypeId).ToList();
            var board = sourced
                .Where(s => SignalRule.RealSpread(s.Row) && s.Row.DailyVolume >= SignalRule.MinDailyVolume
                    && s.Row.WorkedDays >= SignalRule.MinWorkedDays)
                .OrderByDescending(s => s.Row.DailyIsk ?? 0).ThenBy(s => s.Row.TypeId)
                .Select(s => s.Row.TypeId).Distinct().ToList();
            wanted = AutoWatch.Rank(portfolio, board, (limit + 1) / 2);
        }

        return await WithAsync(async conn =>
        {
            var now = DateTime.UtcNow;
            var existing = new Dictionary<int, DateTime>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT type_id, MAX(wanted_at) FROM watchlist WHERE source = 'auto' GROUP BY type_id";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    existing[ReadInt(reader, 0)] = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            }

            var plan = AutoWatch.Plan(existing, wanted, limit, now);
            var wantedSet = wanted.ToHashSet();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            async Task<int> Run(string sql, int typeId)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$t", typeId);
                cmd.Parameters.AddWithValue("$now", Stamp(now));
                cmd.Parameters.AddWithValue("$forge", TradeHubs.ForgeRegionId);
                cmd.Parameters.AddWithValue("$etag", OrdersEtagKey(TradeHubs.ForgeRegionId, typeId));
                return await cmd.ExecuteNonQueryAsync(ct);
            }

            foreach (var typeId in existing.Keys.Where(t => !plan.Contains(t)))
            {
                await Run("""
                    DELETE FROM watch_order WHERE type_id = $t AND location_id IN
                        (SELECT location_id FROM watchlist WHERE type_id = $t AND source = 'auto');
                    DELETE FROM watchlist WHERE type_id = $t AND source = 'auto';
                    """, typeId);
            }

            foreach (var typeId in plan.Where(wantedSet.Contains))
            {
                await Run("UPDATE watchlist SET wanted_at = $now WHERE type_id = $t AND source = 'auto'", typeId);
                // Все станции Jita и Perimeter, где предмет есть: ESI отдаёт их одним запросом.
                var added = await Run("""
                    INSERT OR IGNORE INTO watchlist (type_id, location_id, region_id, note, created_at, source, wanted_at)
                    SELECT lq.type_id, lq.location_id, $forge, '', $now, 'auto', $now
                    FROM location_quote lq
                    JOIN location_meta m ON m.location_id = lq.location_id AND m.hub IN ('jita', 'perimeter')
                    WHERE lq.type_id = $t AND lq.snapshot_id = (SELECT id FROM snapshot ORDER BY taken_at DESC LIMIT 1)
                    """, typeId);
                // Новой станции нужна полная книга, а не 304 по старому ETag.
                if (added > 0)
                    await Run("DELETE FROM esi_etag WHERE cache_key = $etag", typeId);
            }

            await tx.CommitAsync(ct);
            return plan.Count;
        }, ct);
    }

    private static string OrdersEtagKey(int regionId, int typeId) =>
        $"orders:{regionId.ToString(CultureInfo.InvariantCulture)}:{typeId.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Отметить опрос. false — перед ним был простой: книга в базе старая, разницу с ней сделками не считаем.</summary>
    public Task<bool> BeginWatchPollAsync(CancellationToken ct = default) =>
        WithAsync(async conn =>
        {
            var now = DateTime.UtcNow;
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(at) FROM watch_poll";
            var last = await cmd.ExecuteScalarAsync(ct) as string;
            await ExecAsync(conn, """
                INSERT OR IGNORE INTO watch_poll (at) VALUES ($now);
                DELETE FROM watch_poll WHERE at < $cut;
                """, ("$now", Stamp(now)), ("$cut", Stamp(now.AddDays(-14))));
            return last is not null
                && now - DateTime.Parse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) <= WatchCoverage.MaxGap;
        }, ct);

    private static async Task<List<DateTime>> LoadPollsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var polls = new List<DateTime>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT at FROM watch_poll WHERE at >= $since ORDER BY at";
        cmd.Parameters.AddWithValue("$since", Stamp(DateTime.UtcNow - WatchCoverage.Window));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            polls.Add(DateTime.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        return polls;
    }

    /// <summary>Объём станций по предметам, приведённый к суткам наблюдения. Только Jita / Perimeter из sources.</summary>
    private static async Task<Dictionary<int, StationFlow>> LoadStationFlowAsync(
        SqliteConnection conn, BoardSources sources, List<DateTime> polls, CancellationToken ct)
    {
        const string hubs = """
            location_id IN (
                SELECT location_id FROM location_meta
                WHERE (hub = 'jita' AND $jita) OR (hub = 'perimeter' AND $perimeter))
            """;
        await using var cmd = conn.CreateCommand();
        // Сделки до добавления в слежение не берём: за то время нет часов наблюдения.
        cmd.CommandText = $"""
            WITH w AS (SELECT type_id, location_id, created_at FROM watchlist WHERE {hubs})
            SELECT type_id, MAX(created_at),
                (SELECT COALESCE(SUM(f.volume), 0) FROM watch_fill f JOIN w x ON x.type_id = f.type_id AND x.location_id = f.location_id
                 WHERE f.type_id = w.type_id AND f.filled_at >= $since AND f.filled_at >= x.created_at),
                (SELECT COALESCE(SUM(g.volume), 0) FROM watch_gone g JOIN w x ON x.type_id = g.type_id AND x.location_id = g.location_id
                 WHERE g.type_id = w.type_id AND g.gone_at >= $since AND g.gone_at >= x.created_at)
            FROM w GROUP BY type_id
            """;
        cmd.Parameters.AddWithValue("$jita", sources.Jita ? 1 : 0);
        cmd.Parameters.AddWithValue("$perimeter", sources.Perimeter ? 1 : 0);
        cmd.Parameters.AddWithValue("$since", Stamp(DateTime.UtcNow - WatchCoverage.Window));
        var map = new Dictionary<int, StationFlow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var from = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var hours = WatchCoverage.Hours(polls, from);
            var low = ReadLong(reader, 2);
            var high = low + ReadLong(reader, 3);
            map[ReadInt(reader, 0)] = hours <= 0
                ? new StationFlow(0, 0, 0)
                : new StationFlow(hours, (long)Math.Round(low / hours * 24), (long)Math.Round(high / hours * 24));
        }

        return map;
    }
}
