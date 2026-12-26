namespace JitaWatch;

public static class Anomaly
{
    public static bool IsSuspicious(BoardRow row, IReadOnlyList<(string Day, long Vol, decimal Avg)>? hist30)
    {
        if (hist30 is { Count: >= 5 })
        {
            var avgs = hist30.Select(h => h.Avg).ToList();
            var mean = avgs.Average();
            var variance = avgs.Average(a => (double)((a - mean) * (a - mean)));
            var sigma = (decimal)Math.Sqrt(variance);
            if (sigma > 0)
            {
                var mid = (row.BestBuy + row.BestSell) / 2m;
                if (Math.Abs(mid - mean) > 3m * sigma)
                    return true;
            }

            // всплеск: последний полный день против среднего по предыдущим (DailyVolume — медиана, всплеска не видит)
            var vMean = hist30.Take(hist30.Count - 1).Average(h => (double)h.Vol);
            if (vMean > 0 && hist30[^1].Vol > vMean * 4)
                return true;
        }

        // стена: одна сторона крошечная относительно другой при огромной марже
        if (row.MarginFrac > 0.5m && row.BuyTouch is long bt && row.SellVolume > 0 && bt * 20 < row.SellVolume)
            return true;
        if (row.MarginFrac > 0.5m && row.SellTouch is long st && row.BuyVolume > 0 && st * 20 < row.BuyVolume)
            return true;

        return false;
    }
}
