using System.Globalization;

namespace JitaWatch;

/// <summary>
/// Прореживание снимков: свежие — все, старше <see cref="FullDays"/> — первый в каждой четверти суток UTC.
/// Почасовые старые снимки никто не читает, а растёт база на них.
/// </summary>
public static class SnapshotThinning
{
    public const int FullDays = 14;
    public const int SlotHours = 6;

    public static IReadOnlyList<long> Extra(IReadOnlyList<(long Id, DateTime At)> snapshots, DateTime nowUtc)
    {
        var taken = new HashSet<(DateOnly Day, int Slot)>();
        return snapshots
            .Where(s => s.At < nowUtc.AddDays(-FullDays))
            .OrderBy(s => s.At).ThenBy(s => s.Id)
            .Where(s => !taken.Add((DateOnly.FromDateTime(s.At), s.At.Hour / SlotHours)))
            .Select(s => s.Id).ToList();
    }
}

public sealed partial class MarketDb
{
    public Task<IReadOnlyList<long>> ExtraSnapshotsAsync(CancellationToken ct = default) =>
        WithAsync(async conn =>
        {
            var list = new List<(long, DateTime)>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, taken_at FROM snapshot";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                list.Add((reader.GetInt64(0), DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            return SnapshotThinning.Extra(list, DateTime.UtcNow);
        }, ct);

    /// <summary>По одному снимку на транзакцию: между ними база свободна для стола.</summary>
    public async Task<int> ThinSnapshotsAsync(CancellationToken ct = default)
    {
        var extra = await ExtraSnapshotsAsync(ct);
        foreach (var id in extra)
        {
            await WithAsync(conn => ExecAsync(conn, """
                BEGIN IMMEDIATE;
                DELETE FROM location_quote WHERE snapshot_id = $id;
                DELETE FROM quote WHERE snapshot_id = $id;
                DELETE FROM snapshot WHERE id = $id;
                COMMIT;
                """, ("$id", id)), ct);
        }

        return extra.Count;
    }

    public Task CompactAsync(CancellationToken ct = default) =>
        WithAsync(conn => ExecAsync(conn, "PRAGMA wal_checkpoint(TRUNCATE); VACUUM; PRAGMA wal_checkpoint(TRUNCATE);"), ct);
}
