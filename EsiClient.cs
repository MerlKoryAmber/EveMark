using System.Globalization;
using System.Text.Json.Serialization;

namespace JitaWatch;

public sealed class Book
{
    private const decimal Band = 0.01m;
    /// <summary>Сколько уровней стакана хранить с каждой стороны (для рейса).</summary>
    public const int MaxLevels = 10;
    private readonly List<(bool IsBuy, decimal Price, long Volume, DateTime? Issued, long MinVolume)> _orders = [];

    /// <summary>Уровни стакана от лучшей цены; пусто, если <see cref="Finish"/> вызван без них.</summary>
    public IReadOnlyList<BookLevel> SellLevels { get; private set; } = [];
    public IReadOnlyList<BookLevel> BuyLevels { get; private set; } = [];

    public decimal? BestBuy { get; private set; }
    public decimal BestSell { get; private set; }
    public long BuyVolume { get; private set; }
    public long SellVolume { get; private set; }
    public long BuyTouch { get; private set; }
    public long SellTouch { get; private set; }
    public int BuyOrders { get; private set; }
    public int SellOrders { get; private set; }
    public bool HasSell { get; private set; }
    /// <summary>Самый старый issued среди ордеров ровно по best buy (UTC).</summary>
    public DateTime? BestBuyIssued { get; private set; }
    /// <summary>Самый старый issued среди ордеров ровно по best sell (UTC).</summary>
    public DateTime? BestSellIssued { get; private set; }

    public void Add(bool isBuy, decimal price, long volume, long orderId = 0, DateTime? issued = null, long minVolume = 1)
    {
        if (price <= 0 || volume <= 0)
            return;
        _orders.Add((isBuy, price, volume, issued, Math.Max(1, minVolume)));
        _ = orderId;
    }

    public void Finish(bool levels = false)
    {
        foreach (var (isBuy, price, _, _, _) in _orders)
        {
            if (isBuy)
            {
                if (BestBuy is null || price > BestBuy)
                    BestBuy = price;
            }
            else if (!HasSell || price < BestSell)
            {
                BestSell = price;
                HasSell = true;
            }
        }

        foreach (var (isBuy, price, volume, issued, _) in _orders)
        {
            if (isBuy && BestBuy is decimal buy && price >= buy * (1m - Band))
            {
                BuyVolume += volume;
                BuyOrders++;
            }
            else if (!isBuy && HasSell && price <= BestSell * (1m + Band))
            {
                SellVolume += volume;
                SellOrders++;
            }

            if (isBuy && BestBuy is decimal touchBuy && price == touchBuy)
            {
                BuyTouch += volume;
                if (issued is DateTime ib && (BestBuyIssued is null || ib < BestBuyIssued))
                    BestBuyIssued = ib;
            }
            else if (!isBuy && HasSell && price == BestSell)
            {
                SellTouch += volume;
                if (issued is DateTime isell && (BestSellIssued is null || isell < BestSellIssued))
                    BestSellIssued = isell;
            }
        }

        if (levels)
        {
            SellLevels = Levels(false);
            BuyLevels = Levels(true);
        }

        _orders.Clear();
    }

    /// <summary>Скупщики с разной минимальной партией по одной цене — разные уровни: складывать их нельзя.</summary>
    private List<BookLevel> Levels(bool isBuy)
    {
        var grouped = _orders
            .Where(o => o.IsBuy == isBuy)
            .GroupBy(o => (o.Price, Min: isBuy ? o.MinVolume : 1L))
            .Select(g => new BookLevel(g.Key.Price, g.Sum(o => o.Volume), g.Key.Min));
        var ordered = isBuy
            ? grouped.OrderByDescending(l => l.Price).ThenBy(l => l.MinVolume)
            : grouped.OrderBy(l => l.Price).ThenBy(l => l.MinVolume);
        return ordered.Take(MaxLevels).ToList();
    }
}

public sealed class HistoryBar
{
    [JsonPropertyName("average")]
    public decimal Average { get; set; }

    [JsonPropertyName("date")]
    public DateOnly Date { get; set; }

    [JsonPropertyName("highest")]
    public decimal Highest { get; set; }

    [JsonPropertyName("lowest")]
    public decimal Lowest { get; set; }

    [JsonPropertyName("order_count")]
    public long OrderCount { get; set; }

    [JsonPropertyName("volume")]
    public long Volume { get; set; }
}

public sealed class EsiClient
{
    private readonly HttpClient _http;
    private readonly ILogger<EsiClient> _log;

    public EsiClient(HttpClient http, ILogger<EsiClient> log)
    {
        _http = http;
        _log = log;
    }

    public async Task<RegionOrderScan> FetchRegionBooksAsync(
        int regionId,
        string regionLabel,
        Action<string> progress,
        CancellationToken ct)
    {
        var byLocation = new Dictionary<long, Dictionary<int, Book>>();
        var page = 1;
        var pages = 1;
        do
        {
            var url =
                $"https://esi.evetech.net/latest/markets/{regionId}/orders/?datasource=tranquility&order_type=all&page={page.ToString(CultureInfo.InvariantCulture)}";
            using var resp = await SendAsync(url, ct);
            if (page == 1 && resp.Headers.TryGetValues("X-Pages", out var values) &&
                int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                pages = Math.Max(1, parsed);
            }

            var orders = await resp.Content.ReadFromJsonAsync<List<OrderDto>>(cancellationToken: ct) ?? [];
            foreach (var order in orders)
            {
                if (order.VolumeRemain <= 0 || order.Price <= 0 || order.LocationId <= 0)
                    continue;
                if (!byLocation.TryGetValue(order.LocationId, out var books))
                {
                    books = new Dictionary<int, Book>();
                    byLocation[order.LocationId] = books;
                }

                if (!books.TryGetValue(order.TypeId, out var book))
                {
                    book = new Book();
                    books[order.TypeId] = book;
                }

                DateTime? issued = null;
                if (!string.IsNullOrWhiteSpace(order.Issued)
                    && DateTime.TryParse(order.Issued, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var issuedAt))
                    issued = issuedAt.ToUniversalTime();
                book.Add(order.IsBuyOrder, order.Price, order.VolumeRemain, order.OrderId, issued, order.MinVolume);
            }

            progress($"{regionLabel}, страница {page} из {pages}");
            page++;
        }
        while (page <= pages);

        foreach (var (locationId, books) in byLocation)
        {
            // Уровни — только станциям, которые могут попасть в развоз: хабы и NPC-станции The Forge (Perimeter).
            var levels = TradeHubs.NpcByLocation(locationId) is not null
                || (regionId == TradeHubs.ForgeRegionId && locationId <= int.MaxValue);
            foreach (var book in books.Values)
                book.Finish(levels);
        }

        _log.LogInformation("Ордера {Region}: локаций {Loc}, типов {Types}",
            regionLabel, byLocation.Count, byLocation.Sum(kv => kv.Value.Count));
        return new RegionOrderScan(regionId, byLocation);
    }

    public async Task<StationInfo?> FetchStationAsync(long stationId, CancellationToken ct)
    {
        if (stationId <= 0 || stationId > int.MaxValue)
            return null;
        var url =
            $"https://esi.evetech.net/latest/universe/stations/{stationId.ToString(CultureInfo.InvariantCulture)}/?datasource=tranquility";
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (!resp.IsSuccessStatusCode)
        {
            await PauseIfNeededAsync(resp, ct);
            if (!resp.IsSuccessStatusCode)
                return null;
        }

        await PauseIfNeededAsync(resp, ct);
        var dto = await resp.Content.ReadFromJsonAsync<StationDto>(cancellationToken: ct);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Name) || dto.SystemId <= 0)
            return null;
        return new StationInfo(stationId, dto.Name, dto.SystemId);
    }

    public async Task<int> FetchRouteJumpsAsync(int fromSystemId, int toSystemId, CancellationToken ct)
    {
        var systems = await FetchRouteSystemsAsync(fromSystemId, toSystemId, secure: false, ct);
        return systems is null ? 99 : Math.Max(0, systems.Count - 1);
    }

    public async Task<(string Name, decimal Security)?> FetchSystemAsync(int systemId, CancellationToken ct)
    {
        var url =
            $"https://esi.evetech.net/latest/universe/systems/{systemId.ToString(CultureInfo.InvariantCulture)}/?datasource=tranquility";
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (!resp.IsSuccessStatusCode)
        {
            await PauseIfNeededAsync(resp, ct);
            if (!resp.IsSuccessStatusCode)
                return null;
        }

        await PauseIfNeededAsync(resp, ct);
        var dto = await resp.Content.ReadFromJsonAsync<SystemDto>(cancellationToken: ct);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Name))
            return null;
        return (dto.Name, dto.SecurityStatus);
    }

    /// <summary>null = маршрута нет (часто при flag=secure).</summary>
    public async Task<IReadOnlyList<int>?> FetchRouteSystemsAsync(
        int fromSystemId, int toSystemId, bool secure, CancellationToken ct)
    {
        if (fromSystemId == toSystemId)
            return [fromSystemId];
        var flag = secure ? "secure" : "shortest";
        var url =
            $"https://esi.evetech.net/latest/route/{fromSystemId.ToString(CultureInfo.InvariantCulture)}/{toSystemId.ToString(CultureInfo.InvariantCulture)}/?datasource=tranquility&flag={flag}";
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (!resp.IsSuccessStatusCode)
        {
            await PauseIfNeededAsync(resp, ct);
            if (!resp.IsSuccessStatusCode)
                return null;
        }

        await PauseIfNeededAsync(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<int>>(cancellationToken: ct) ?? [];
    }

    public async Task<IReadOnlyList<PublicContract>> FetchPublicContractsAsync(int regionId, CancellationToken ct)
    {
        var list = new List<PublicContract>();
        var page = 1;
        var pages = 1;
        do
        {
            var url =
                $"https://esi.evetech.net/latest/contracts/public/{regionId.ToString(CultureInfo.InvariantCulture)}/?datasource=tranquility&page={page.ToString(CultureInfo.InvariantCulture)}";
            using var resp = await SendAsync(url, ct);
            if (page == 1 && resp.Headers.TryGetValues("X-Pages", out var values) &&
                int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                pages = Math.Clamp(parsed, 1, 5); // ограничиваем глубину
            var rows = await resp.Content.ReadFromJsonAsync<List<PublicContract>>(cancellationToken: ct) ?? [];
            list.AddRange(rows);
            page++;
        }
        while (page <= pages);

        return list;
    }

    public async Task<IReadOnlyList<ContractItem>> FetchContractItemsAsync(int contractId, CancellationToken ct)
    {
        var url =
            $"https://esi.evetech.net/latest/contracts/public/items/{contractId.ToString(CultureInfo.InvariantCulture)}/?datasource=tranquility";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return [];
        await PauseIfNeededAsync(resp, ct);
        return await resp.Content.ReadFromJsonAsync<List<ContractItem>>(cancellationToken: ct) ?? [];
    }

    public async Task<decimal?> FetchTypeVolumeAsync(int typeId, CancellationToken ct)
    {
        var url =
            $"https://esi.evetech.net/latest/universe/types/{typeId.ToString(CultureInfo.InvariantCulture)}/?datasource=tranquility";
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (!resp.IsSuccessStatusCode)
        {
            await PauseIfNeededAsync(resp, ct);
            resp.EnsureSuccessStatusCode();
        }

        await PauseIfNeededAsync(resp, ct);
        var dto = await resp.Content.ReadFromJsonAsync<TypeDto>(cancellationToken: ct);
        return dto?.PackagedVolume ?? dto?.VolumeRaw;
    }

    public async Task<Dictionary<int, string>> FetchNamesAsync(IReadOnlyList<int> typeIds, CancellationToken ct)
    {
        var names = new Dictionary<int, string>();
        foreach (var chunk in typeIds.Distinct().Chunk(500))
            await ReadNamesAsync(chunk, names, ct);
        return names;
    }

    private async Task ReadNamesAsync(IReadOnlyList<int> typeIds, Dictionary<int, string> names, CancellationToken ct)
    {
        if (typeIds.Count == 0)
            return;

        using var resp = await PostNamesAsync(typeIds, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (typeIds.Count == 1)
            {
                _log.LogWarning("ESI не отдал имя {TypeId}: {Body}", typeIds[0], body);
                return;
            }

            var mid = typeIds.Count / 2;
            await ReadNamesAsync(typeIds.Take(mid).ToArray(), names, ct);
            await ReadNamesAsync(typeIds.Skip(mid).ToArray(), names, ct);
            return;
        }

        resp.EnsureSuccessStatusCode();
        var rows = await resp.Content.ReadFromJsonAsync<List<NameDto>>(cancellationToken: ct) ?? [];
        foreach (var row in rows)
        {
            if (row.Id > 0 && !string.IsNullOrWhiteSpace(row.Name))
                names[row.Id] = row.Name;
        }
    }

    public async Task<string?> FetchTypeNameAsync(int typeId, CancellationToken ct)
    {
        var url =
            $"https://esi.evetech.net/latest/universe/types/{typeId.ToString(CultureInfo.InvariantCulture)}/?datasource=tranquility&language=ru";
        using var resp = await _http.GetAsync(url, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (!resp.IsSuccessStatusCode)
        {
            await PauseIfNeededAsync(resp, ct);
            resp.EnsureSuccessStatusCode();
        }

        await PauseIfNeededAsync(resp, ct);
        var dto = await resp.Content.ReadFromJsonAsync<TypeDto>(cancellationToken: ct);
        return string.IsNullOrWhiteSpace(dto?.Name) ? null : dto.Name;
    }

    /// <summary>Ордера типа в регионе. 304 → NotModified=true, Orders пустой.</summary>
    public async Task<TypeOrdersResult> FetchTypeOrdersAsync(
        int regionId,
        int typeId,
        string? etag,
        CancellationToken ct, int attempt = 1)
    {
        var url =
            $"https://esi.evetech.net/latest/markets/{regionId}/orders/?datasource=tranquility&order_type=all&type_id={typeId.ToString(CultureInfo.InvariantCulture)}";
        var all = new List<WatchOrderSnap>();
        string? newEtag = etag;
        var page = 1;
        var pages = 1;
        do
        {
            var pageUrl = page == 1
                ? url
                : url + "&page=" + page.ToString(CultureInfo.InvariantCulture);
            using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            if (page == 1 && !string.IsNullOrEmpty(etag))
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var resp = await _http.SendAsync(req, ct);
            if (page == 1 && resp.StatusCode == System.Net.HttpStatusCode.NotModified)
                return new TypeOrdersResult(true, etag, []);

            if ((int)resp.StatusCode is 420 or 429 or 502 or 503 or 504)
            {
                if (attempt >= 4)
                    resp.EnsureSuccessStatusCode();
                var wait = RetryWait(resp, attempt);
                resp.Dispose();
                await Task.Delay(wait, ct);
                return await FetchTypeOrdersAsync(regionId, typeId, null, ct, attempt + 1);
            }

            resp.EnsureSuccessStatusCode();
            if (page == 1)
            {
                if (resp.Headers.ETag is { } tag)
                    newEtag = tag.Tag;
                else if (resp.Headers.TryGetValues("ETag", out var raw))
                    newEtag = raw.FirstOrDefault();
                if (resp.Headers.TryGetValues("X-Pages", out var values) &&
                    int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    pages = Math.Max(1, parsed);
            }

            await PauseIfNeededAsync(resp, ct);
            var orders = await resp.Content.ReadFromJsonAsync<List<OrderDto>>(cancellationToken: ct) ?? [];
            foreach (var order in orders)
            {
                if (order.VolumeRemain <= 0 || order.Price <= 0 || order.OrderId <= 0)
                    continue;
                all.Add(new WatchOrderSnap(
                    order.OrderId,
                    order.TypeId,
                    order.LocationId,
                    order.IsBuyOrder,
                    order.Price,
                    order.VolumeRemain));
            }

            page++;
        }
        while (page <= pages);

        return new TypeOrdersResult(false, newEtag, all);
    }

    public async Task<IReadOnlyList<HistoryBar>> FetchHistoryAsync(int regionId, int typeId, CancellationToken ct)
    {
        var url =
            $"https://esi.evetech.net/latest/markets/{regionId}/history/?datasource=tranquility&type_id={typeId.ToString(CultureInfo.InvariantCulture)}";
        for (var attempt = 1; ; attempt++)
        {
            using var resp = await _http.GetAsync(url, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return [];
            // Только этот текст: любой другой 400 — сбой, а пустая история помечает тип no_trade и чистит его данные.
            if (resp.StatusCode == System.Net.HttpStatusCode.BadRequest
                && (await resp.Content.ReadAsStringAsync(ct)).Contains("not tradable", StringComparison.OrdinalIgnoreCase))
                return [];
            if ((int)resp.StatusCode is 420 or 429 or 502 or 503 or 504 && attempt < 6)
            {
                var wait = RetryWait(resp, attempt);
                _log.LogWarning("ESI {Status}, история, пауза {Seconds} с", (int)resp.StatusCode, wait.TotalSeconds);
                await Task.Delay(wait, ct);
                continue;
            }

            resp.EnsureSuccessStatusCode();
            await PauseIfNeededAsync(resp, ct);
            return await resp.Content.ReadFromJsonAsync<List<HistoryBar>>(cancellationToken: ct) ?? [];
        }
    }

    /// <summary>420 — исчерпан лимит ошибок: ждать до сброса окна, иначе повтор бьётся в ту же стену.</summary>
    private static TimeSpan RetryWait(HttpResponseMessage resp, int attempt)
    {
        if (resp.Headers.RetryAfter?.Delta is TimeSpan after)
            return after;
        if ((int)resp.StatusCode == 420
            && resp.Headers.TryGetValues("X-Esi-Error-Limit-Reset", out var values)
            && int.TryParse(values.FirstOrDefault(), out var reset))
            return TimeSpan.FromSeconds(Math.Clamp(reset + 1, 1, 61));
        return TimeSpan.FromSeconds(2 * attempt);
    }

    private Task<HttpResponseMessage> PostNamesAsync(IReadOnlyList<int> typeIds, CancellationToken ct) =>
        PostIdsAsync(typeIds.Select(id => (long)id).ToArray(), ct);

    private async Task<HttpResponseMessage> PostIdsAsync(IReadOnlyList<long> ids, CancellationToken ct)
    {
        var url = "https://esi.evetech.net/latest/universe/names/?datasource=tranquility";
        var json = System.Text.Json.JsonSerializer.Serialize(ids);
        for (var attempt = 1; ; attempt++)
        {
            using var body = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var resp = await _http.PostAsync(url, body, ct);
            if ((int)resp.StatusCode is 420 or 429 or 502 or 503 or 504 && attempt < 6)
            {
                var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
                resp.Dispose();
                await Task.Delay(wait, ct);
                continue;
            }

            if (resp.IsSuccessStatusCode)
                await PauseIfNeededAsync(resp, ct);
            return resp;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var resp = await _http.GetAsync(url, ct);
            if ((int)resp.StatusCode is 420 or 429 or 502 or 503 or 504 && attempt < 6)
            {
                var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
                resp.Dispose();
                _log.LogWarning("ESI {Status}, пауза {Seconds} с", (int)resp.StatusCode, wait.TotalSeconds);
                await Task.Delay(wait, ct);
                continue;
            }

            resp.EnsureSuccessStatusCode();
            await PauseIfNeededAsync(resp, ct);
            return resp;
        }
    }

    private static async Task PauseIfNeededAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.Headers.TryGetValues("X-Esi-Error-Limit-Remain", out var values) &&
            int.TryParse(values.FirstOrDefault(), out var remain) &&
            remain < 20)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
        }
    }

    private sealed class OrderDto
    {
        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("is_buy_order")]
        public bool IsBuyOrder { get; set; }

        [JsonPropertyName("location_id")]
        public long LocationId { get; set; }

        [JsonPropertyName("price")]
        public decimal Price { get; set; }

        [JsonPropertyName("type_id")]
        public int TypeId { get; set; }

        [JsonPropertyName("volume_remain")]
        public long VolumeRemain { get; set; }

        [JsonPropertyName("min_volume")]
        public long MinVolume { get; set; } = 1;

        [JsonPropertyName("issued")]
        public string? Issued { get; set; }
    }

    private sealed class NameDto
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    private sealed class TypeDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("packaged_volume")]
        public decimal? PackagedVolume { get; set; }

        [JsonPropertyName("volume")]
        public decimal? VolumeRaw { get; set; }
    }

    private sealed class StationDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("system_id")]
        public int SystemId { get; set; }
    }

    private sealed class SystemDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("security_status")]
        public decimal SecurityStatus { get; set; }
    }
}

public sealed record RegionOrderScan(int RegionId, Dictionary<long, Dictionary<int, Book>> ByLocation);

public sealed record StationInfo(long StationId, string Name, int SystemId);

public sealed record TypeOrdersResult(bool NotModified, string? Etag, IReadOnlyList<WatchOrderSnap> Orders);

public sealed class PublicContract
{
    [JsonPropertyName("contract_id")]
    public int ContractId { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("price")]
    public decimal Price { get; set; }

    [JsonPropertyName("buyout")]
    public decimal? Buyout { get; set; }

    [JsonPropertyName("start_location_id")]
    public long StartLocationId { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("date_expired")]
    public DateTimeOffset? DateExpired { get; set; }
}

public sealed class ContractItem
{
    [JsonPropertyName("type_id")]
    public int TypeId { get; set; }

    [JsonPropertyName("quantity")]
    public long Quantity { get; set; }

    [JsonPropertyName("is_included")]
    public bool IsIncluded { get; set; }

    [JsonPropertyName("is_singleton")]
    public bool IsSingleton { get; set; }
}

