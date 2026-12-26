using System.Globalization;
using Microsoft.Data.Sqlite;

namespace JitaWatch;

/// <summary>Стакан вглубь для рейса. Хранится только последний снимок: setting.book_level_snapshot — чей он.</summary>
public sealed partial class MarketDb
{
    private const string BookLevelSnapshotKey = "book_level_snapshot";

    private static async Task ReplaceBookLevelsAsync(
        SqliteConnection conn, SqliteTransaction tx, long snapshotId,
        IReadOnlyList<LocationQuoteInsert> rows, CancellationToken ct)
    {
        await using var clear = conn.CreateCommand();
        clear.Transaction = tx;
        clear.CommandText = """
            DELETE FROM book_level;
            INSERT INTO setting (key, value) VALUES ($k, $v)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        clear.Parameters.AddWithValue("$k", BookLevelSnapshotKey);
        clear.Parameters.AddWithValue("$v", snapshotId.ToString(CultureInfo.InvariantCulture));
        await clear.ExecuteNonQueryAsync(ct);

        await using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO book_level (location_id, type_id, is_buy, level, price, volume, min_volume)
            VALUES ($l, $t, $b, $n, $p, $v, $m)
            """;
        var pLoc = ins.Parameters.Add("$l", SqliteType.Integer);
        var pType = ins.Parameters.Add("$t", SqliteType.Integer);
        var pBuy = ins.Parameters.Add("$b", SqliteType.Integer);
        var pLevel = ins.Parameters.Add("$n", SqliteType.Integer);
        var pPrice = ins.Parameters.Add("$p", SqliteType.Text);
        var pVolume = ins.Parameters.Add("$v", SqliteType.Integer);
        var pMin = ins.Parameters.Add("$m", SqliteType.Integer);

        // Предмет на одном хабе везти некуда — его стакан рейсу не нужен.
        var movable = rows.GroupBy(r => r.TypeId).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (var row in rows.Where(r => movable.Contains(r.TypeId)))
        {
            pLoc.Value = row.LocationId;
            pType.Value = row.TypeId;
            foreach (var (isBuy, levels) in new[] { (0, row.SellLevels), (1, row.BuyLevels) })
            {
                pBuy.Value = isBuy;
                for (var i = 0; i < (levels?.Count ?? 0); i++)
                {
                    pLevel.Value = i;
                    pPrice.Value = Dec(levels![i].Price);
                    pVolume.Value = levels[i].Remain;
                    pMin.Value = levels[i].MinVolume;
                    await ins.ExecuteNonQueryAsync(ct);
                }
            }
        }
    }

    /// <summary>Пусто, если уровни не от этого снимка (старая база): рейс считает по лучшей цене, как раньше.</summary>
    private static async Task<Dictionary<(long LocationId, int TypeId, bool IsBuy), List<BookLevel>>> LoadBookLevelsAsync(
        SqliteConnection conn, long snapshotId, int depth, CancellationToken ct)
    {
        var map = new Dictionary<(long, int, bool), List<BookLevel>>();
        await using var own = conn.CreateCommand();
        own.CommandText = "SELECT value FROM setting WHERE key = $k";
        own.Parameters.AddWithValue("$k", BookLevelSnapshotKey);
        if (await own.ExecuteScalarAsync(ct) as string != snapshotId.ToString(CultureInfo.InvariantCulture))
            return map;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT location_id, type_id, is_buy, price, volume, min_volume
            FROM book_level WHERE level < $depth
            ORDER BY location_id, type_id, is_buy, level
            """;
        cmd.Parameters.AddWithValue("$depth", Math.Clamp(depth, 1, Book.MaxLevels));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var key = (reader.GetInt64(0), ReadInt(reader, 1), reader.GetInt64(2) != 0);
            if (!map.TryGetValue(key, out var list))
                map[key] = list = [];
            list.Add(new BookLevel(ReadDec(reader, 3), ReadLong(reader, 4), ReadLong(reader, 5)));
        }

        return map;
    }
}
