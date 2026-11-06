using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace KaikatsuMcp;

/// <summary>快活CLUB の 1 店舗。Prefecture は店舗一覧の都道府県の見出し（例: 東京都）。</summary>
public sealed record Store(
    string Code,
    string Name,
    string NameKana,
    string Prefecture,
    string City,
    string CityKana,
    string Address,
    string Tel,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> RoomTypes,
    DateTime? PublishStart,
    DateTime? PublishEnd)
{
    public bool HasPrivateRoom => Services.Contains("鍵付完全個室");
    public bool HasWebReservation => Services.Contains("鍵付完全個室 WEB予約");
    public string VacancyPageUrl => $"https://www.kaikatsu.jp/shop/detail/vacancy.html?store_code={Code}";
    public string DetailPageUrl => $"https://www.kaikatsu.jp/shop/detail/{Code}.html";
}

/// <summary>空席照会の 1 席種。Status は「残3席」「残10席以上」「満席」のような表示そのまま。</summary>
public sealed record Seat(string Name, string Status);

/// <summary>空席照会の結果。取れなかったときは Error に理由が入る。</summary>
public sealed record Vacancy(IReadOnlyList<Seat> Seats, string? Error);

/// <summary>
/// 快活CLUB 公式サイト（www.kaikatsu.jp）の店舗一覧と空席照会を読むクライアント。
/// 店舗一覧は公式サイトの店舗検索が読む shop.js、空席は公式サイトの空席照会ページが呼ぶ API を使う。
/// どちらも公開された API ではないので、サイトが変わると動かなくなることがある。
/// </summary>
public sealed partial class KaikatsuClient(IHttpClientFactory httpClientFactory, ILogger<KaikatsuClient> logger)
{
    public const string HttpClientName = "kaikatsu";

    // テストでモックサーバーに向けられるよう、環境変数で接続先を変えられるようにしておく
    private static readonly string SiteUrl = Env("KAIKATSU_SITE_URL", "https://www.kaikatsu.jp").TrimEnd('/');
    private static readonly string VacancyUrl = Env("KAIKATSU_VACANCY_URL",
        "https://jx5rl6ilkg.execute-api.ap-northeast-1.amazonaws.com/prd/empty_seat");
    // 公式サイトの空席照会ページ（/common/js/shop_vacancy.js）に書かれているキー
    private static readonly string ApiKey = Env("KAIKATSU_API_KEY", "VBVkOEaMZR5WKLi7mpKiAaFS5INR2rAR6Bgw7aOs");

    private static readonly TimeZoneInfo Jst = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    // 店舗一覧はめったに変わらないので半日。空席は 10 分ごとに更新されるので 5 分覚えておき、同じ店舗を何度も問い合わせない
    private static readonly TimeSpan StoresTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan VacancyTtl = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, Task<object> Value)> _cache = new();

    // 空席 API を同時に叩きすぎないように
    private readonly SemaphoreSlim _vacancyGate = new(3);

    public static DateTime NowJst() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Jst).DateTime;

    /// <summary>空席データの基準時刻。公式ページと同じく、今から 2 分前を 10 分単位で切り捨てた時刻。</summary>
    public static DateTime VacancyAsOf()
    {
        var t = NowJst().AddMinutes(-2);
        return new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute / 10 * 10, 0);
    }

    /// <summary>公開中の全店舗。</summary>
    public async Task<IReadOnlyList<Store>> StoresAsync(CancellationToken ct)
    {
        var all = await CachedAsync<IReadOnlyList<Store>>("stores", StoresTtl, ct, LoadStoresAsync);
        var now = NowJst();
        return all.Where(s => (s.PublishStart is null || s.PublishStart <= now) && (s.PublishEnd is null || now < s.PublishEnd)).ToList();
    }

    /// <summary>店舗の今の空席。</summary>
    public Task<Vacancy> VacancyAsync(string storeCode, CancellationToken ct) =>
        CachedAsync($"vacancy:{storeCode}", VacancyTtl, ct, () => LoadVacancyAsync(storeCode));

    private async Task<IReadOnlyList<Store>> LoadStoresAsync()
    {
        var http = httpClientFactory.CreateClient(HttpClientName);
        string js;
        try
        {
            js = await http.GetStringAsync($"{SiteUrl}/shop/data/shop.js");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new McpException($"快活CLUB の店舗一覧を取得できませんでした: {e.Message}");
        }

        // shop.js は「var stores = { "北海道": [ {...}, ... ], ... };」の形で、中身は JSON として読める
        const string marker = "var stores =";
        var start = js.IndexOf(marker, StringComparison.Ordinal);
        var end = js.LastIndexOf('}');
        if (start < 0 || end < start) throw new McpException("快活CLUB の店舗一覧の形式が変わったようで、読めませんでした。");
        var json = js[(start + marker.Length)..(end + 1)];

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var stores = new List<Store>();
        foreach (var pref in doc.RootElement.EnumerateObject())
        {
            foreach (var s in pref.Value.EnumerateArray())
            {
                var code = Str(s, "store_code");
                if (string.IsNullOrEmpty(code)) continue;
                stores.Add(new Store(
                    code,
                    Str(s, "store_name"),
                    Str(s, "name_kana"),
                    pref.Name,
                    Str(s, "cf_store_city"),
                    Str(s, "cf_store_city_kana"),
                    BrTag().Replace(Str(s, "address"), " ").Trim(),
                    Str(s, "tel"),
                    Strs(s, "service"),
                    Strs(s, "roomtype"),
                    Date(Str(s, "publish_start")),
                    Date(Str(s, "publish_end"))));
            }
        }
        logger.LogInformation("快活CLUB の店舗一覧を読み込みました（{Count} 店舗）", stores.Count);
        return stores;
    }

    private async Task<Vacancy> LoadVacancyAsync(string storeCode)
    {
        var http = httpClientFactory.CreateClient(HttpClientName);

        // 公式ページと同じく、メンテナンス中の告知があれば空席は出さない
        var maintenance = await CachedAsync("maintenance", VacancyTtl, CancellationToken.None, async () =>
        {
            try
            {
                using var res = await http.GetAsync($"{SiteUrl}/shop/detail/maintenance.txt");
                return res.IsSuccessStatusCode ? (await res.Content.ReadAsStringAsync()).Trim() : "";
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                return "";
            }
        });
        if (maintenance.Length > 0) return new Vacancy([], $"空席照会はメンテナンス中です: {maintenance}");

        await _vacancyGate.WaitAsync();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{VacancyUrl}?store_cd={Uri.EscapeDataString(storeCode)}");
            req.Headers.TryAddWithoutValidation("x-api-key", ApiKey);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var res = await http.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
            {
                logger.LogWarning("空席照会が失敗しました（{Store}: HTTP {Status}）", storeCode, (int)res.StatusCode);
                return new Vacancy([], $"空席を取得できませんでした（HTTP {(int)res.StatusCode}）。");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Number)
                return new Vacancy([], "空席を正しく取得できませんでした。");
            if (status.GetInt32() != 0)
                return new Vacancy([], Str(root, "message") is { Length: > 0 } m ? m : "空席を取得できませんでした。");

            var seats = root.TryGetProperty("seat_type", out var types) && types.ValueKind == JsonValueKind.Array
                ? types.EnumerateArray().Select(t => new Seat(Str(t, "seat_name"), Str(t, "seat_status"))).ToList()
                : [];
            return new Vacancy(seats, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(e, "空席照会が失敗しました（{Store}）", storeCode);
            return new Vacancy([], $"空席を取得できませんでした: {e.Message}");
        }
        finally
        {
            _vacancyGate.Release();
        }
    }

    private async Task<T> CachedAsync<T>(string key, TimeSpan ttl, CancellationToken ct, Func<Task<T>> load)
    {
        var now = DateTimeOffset.UtcNow;
        var entry = _cache.AddOrUpdate(key,
            _ => (now + ttl, Box(load)),
            (_, old) => old.Expires > now && !old.Value.IsFaulted ? old : (now + ttl, Box(load)));
        return (T)await entry.Value.WaitAsync(ct);

        static async Task<object> Box(Func<Task<T>> f) => (await f())!;
    }

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    private static IReadOnlyList<string> Strs(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).ToList()
            : [];

    private static DateTime? Date(string s) =>
        DateTime.TryParseExact(s, "yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    [GeneratedRegex(@"\s*<br\s*/?>\s*", RegexOptions.IgnoreCase)]
    private static partial Regex BrTag();
}
