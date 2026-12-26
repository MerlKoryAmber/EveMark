using System.Globalization;
using System.Text.Json.Serialization;

namespace JitaWatch;

public sealed record OverviewDay(string Day, double Turnover, long Units, [property: JsonIgnore] int Types);

/// <summary>Types — предметов в расчёте; TypesTotal — всего с историей The Forge.</summary>
public sealed record OverviewDto(IReadOnlyList<OverviewDay> Days, int Types, int TypesTotal);

public sealed partial class MarketDb
{
    /// <summary>
    /// Оборот The Forge по дням (штук × средняя цена) по предметам, история которых сверена сегодня или вчера.
    /// Остальные после простоя обрываются раньше и рисовали бы ложный спад.
    /// </summary>
    public async Task<OverviewDto> GetOverviewAsync(int days, CancellationToken ct = default)
    {
        // Полный проход по истории — секунды под общим замком базы, а данные меняются раз в сутки.
        if (_overview is { } hit && hit.Days == days && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(15))
            return hit.Dto;
        var dto = await LoadOverviewAsync(days, ct);
        _overview = (days, DateTime.UtcNow, dto);
        return dto;
    }

    private (int Days, DateTime At, OverviewDto Dto)? _overview;

    private Task<OverviewDto> LoadOverviewAsync(int days, CancellationToken ct) =>
        WithAsync(async conn =>
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            string Text(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            await using var count = conn.CreateCommand();
            count.CommandText = """
                SELECT COUNT(*), COALESCE(SUM(synced_on >= $fresh), 0)
                FROM history_sync WHERE region_id = $forge
                """;
            count.Parameters.AddWithValue("$fresh", Text(today.AddDays(-1)));
            count.Parameters.AddWithValue("$forge", TradeHubs.ForgeRegionId);
            await using var counted = await count.ExecuteReaderAsync(ct);
            await counted.ReadAsync(ct);
            var total = ReadInt(counted, 0);
            var fresh = ReadInt(counted, 1);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT h.day, SUM(h.volume * CAST(h.average AS REAL)), SUM(h.volume), COUNT(*)
                FROM history_sync s
                JOIN daily_history h ON h.region_id = s.region_id AND h.type_id = s.type_id
                WHERE s.region_id = $forge AND s.synced_on >= $fresh AND h.day >= $from AND h.day < $today
                GROUP BY h.day ORDER BY h.day
                """;
            cmd.Parameters.AddWithValue("$forge", TradeHubs.ForgeRegionId);
            cmd.Parameters.AddWithValue("$fresh", Text(today.AddDays(-1)));
            cmd.Parameters.AddWithValue("$from", Text(today.AddDays(-Math.Clamp(days, 7, 90))));
            cmd.Parameters.AddWithValue("$today", Text(today));
            var list = new List<OverviewDay>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                list.Add(new OverviewDay(reader.GetString(0), reader.GetDouble(1), ReadLong(reader, 2), ReadInt(reader, 3)));
            return new OverviewDto(TrimPartialTail(list), fresh, total);
        }, ct);

    /// <summary>
    /// ESI выкладывает вчерашний день около 11:00 UTC: пока он есть не у всех предметов, сумма занижена.
    /// Такой хвост отрезаем — предметов меньше 85% от медианы предыдущих дней.
    /// </summary>
    internal static IReadOnlyList<OverviewDay> TrimPartialTail(IReadOnlyList<OverviewDay> days)
    {
        var take = days.Count;
        while (take > 3)
        {
            var median = MedianLong(days.Take(take - 1).TakeLast(7).Select(d => (long)d.Types).ToList()) ?? 0;
            if (days[take - 1].Types >= median * 0.85)
                break;
            take--;
        }

        return days.Take(take).ToList();
    }
}
