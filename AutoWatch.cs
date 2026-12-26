namespace JitaWatch;

/// <summary>Предмет, за которым стоит следить, и станции, где он котируется.</summary>
public sealed record WatchWish(int TypeId, IReadOnlyList<long> Locations);

/// <summary>Правила автослежения. Ручные записи сюда не входят и под лимит не попадают.</summary>
public static class AutoWatch
{
    public const string LimitKey = "watch_auto_max";
    public const int DefaultLimit = 80;
    /// <summary>80 предметов — около 5% лимита ESI; 200 — разумный потолок для опроса раз в 5 минут.</summary>
    public const int MaxLimit = 200;
    /// <summary>Выпавший из нужных держим столько: иначе сутки наблюдений не накопятся никогда.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromHours(48);

    /// <summary>
    /// Половина лимита — нужные сейчас, остальное — недавно выпавшие, от свежих к старым.
    /// existing: предмет → когда был нужен в последний раз.
    /// </summary>
    public static HashSet<int> Plan(
        IReadOnlyDictionary<int, DateTime> existing, IReadOnlyList<int> wanted, int limit, DateTime nowUtc)
    {
        if (limit <= 0)
            return [];
        var result = wanted.Distinct().Take((limit + 1) / 2).ToHashSet();
        foreach (var (typeId, _) in existing
            .Where(e => !result.Contains(e.Key) && nowUtc - e.Value < Keep)
            .OrderByDescending(e => e.Value).ThenBy(e => e.Key)
            .Take(limit - result.Count).ToList())
            result.Add(typeId);
        return result;
    }

    /// <summary>Сначала портфель (до 60% мест), потом верх закупа, потом остаток портфеля.</summary>
    public static IReadOnlyList<int> Rank(IReadOnlyList<int> portfolio, IReadOnlyList<int> board, int places)
    {
        var first = portfolio.Take(places * 3 / 5).ToList();
        return first.Concat(board.Except(first).Take(places - first.Count)).Concat(portfolio).Distinct().Take(places).ToList();
    }
}

/// <summary>Сколько времени за станцией реально смотрели: опросы с разрывом больше 30 минут — простой.</summary>
public static class WatchCoverage
{
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(30);
    /// <summary>Окно, по которому меряем объём станции.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(72);
    /// <summary>Меньше — объёму станции ещё не верим.</summary>
    public const double MinHours = 24;

    /// <summary>pollsAsc — все опросы по возрастанию; считаем с первого опроса не раньше from.</summary>
    public static double Hours(IReadOnlyList<DateTime> pollsAsc, DateTime fromUtc)
    {
        var total = TimeSpan.Zero;
        DateTime? prev = null;
        foreach (var at in pollsAsc)
        {
            if (at < fromUtc)
                continue;
            if (prev is DateTime p && at - p <= MaxGap)
                total += at - p;
            prev = at;
        }

        return total.TotalHours;
    }
}
