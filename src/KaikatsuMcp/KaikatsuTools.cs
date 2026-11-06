using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace KaikatsuMcp;

/// <summary>快活CLUB の店舗と、店舗ごとの今の空席を調べるツール。</summary>
[McpServerToolType]
public sealed partial class KaikatsuTools(KaikatsuClient client)
{
    private const int MaxVacancyStores = 10;

    [McpServerTool(Name = "search_stores", ReadOnly = true, Idempotent = true)]
    [Description("""
        快活CLUB の店舗を、店名・駅名・市区町村・住所・都道府県で探す。鍵付完全個室やシャワーなどの設備でも絞れる。
        返した store_code は get_vacancy の store にそのまま使える。空席は分からないので、空きを知りたいときは get_vacancy か search_vacancies を使う。
        店舗一覧に緯度経度や最寄り駅はないので、駅名で探すときは店名や住所に含まれる地名で当たる（例: 「新宿」「梅田」「博多」）。
        """)]
    public async Task<object> SearchStores(
        [Description("店名・地名・市区町村・住所の一部。空白区切りで複数書くとすべてを含む店舗（例: 新宿、札幌 すすきの、横浜市西区）。省略時は prefecture だけで絞る")] string? query = null,
        [Description("都道府県（例: 東京、大阪府、北海道）。省略時は全国")] string? prefecture = null,
        [Description("鍵付完全個室がある店舗だけにする")] bool private_room_only = false,
        [Description("鍵付完全個室を Web 予約できる店舗だけにする")] bool web_reservation_only = false,
        [Description("必要な設備（例: シャワー、コインランドリー、駐車場、飲み放題カフェ、フィットネスジム）。複数指定するとすべてある店舗")] string[]? services = null,
        [Description("返す件数 (1〜100)。既定 20")] int limit = 20,
        CancellationToken ct = default)
    {
        var matches = await FindStoresAsync(query, prefecture, private_room_only, web_reservation_only, services, ct);
        limit = Math.Clamp(limit, 1, 100);
        return new
        {
            total = matches.Count,
            stores = matches.Take(limit).Select(StoreSummary).ToList(),
            note = matches.Count == 0
                ? "見つかりませんでした。地名を短くする、別の呼び方（市区町村名、ひらがな）にする、絞り込みを外すなどで試してください。"
                : matches.Count > limit ? $"{matches.Count} 店舗のうち {limit} 店舗を返しました。query や prefecture で絞ってください。" : null,
        };
    }

    [McpServerTool(Name = "get_vacancy", ReadOnly = true, Idempotent = true)]
    [Description("""
        快活CLUB の 1 店舗の今の空席を、席の種類（鍵付個室（チェア）・鍵付個室（マット）・ブース・マッサージシート・カラオケ・ダーツなど）ごとの残席数で返す。
        「今から○○店に行って個室は空いてる？」のようなときに使う。分かるのは今の空きだけで、何時間後の空きや予約の空きは分からない。
        データは 10 分ごとに更新される（as_of がその時点）。
        """)]
    public async Task<object> GetVacancy(
        [Description("店舗コード（search_stores の store_code、例: 20176）か店名（例: 旭川大町店、新宿西口）")] string store,
        CancellationToken ct = default)
    {
        var s = await ResolveStoreAsync(store, ct);
        var vacancy = await client.VacancyAsync(s.Code, ct);
        return new
        {
            store = StoreSummary(s),
            as_of = KaikatsuClient.VacancyAsOf().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            seats = vacancy.Seats.Select(SeatView).ToList(),
            error = vacancy.Error,
            note = vacancy.Error is null && vacancy.Seats.Count == 0 ? "この店舗の空席情報はありませんでした。" : null,
        };
    }

    [McpServerTool(Name = "search_vacancies", ReadOnly = true, Idempotent = true)]
    [Description("""
        地名・都道府県で快活CLUB の店舗を探し、それぞれの今の空席をまとめて返す。既定では鍵付完全個室のある店舗の、個室の空きだけを返す。
        「渋谷あたりで今個室が空いている快活は？」「旅行先の金沢で個室の空きは？」のようなときに使う。
        一度に調べるのは最大 10 店舗。個室が空いている店舗を先に並べる。データは 10 分ごとに更新される（as_of がその時点）。
        """)]
    public async Task<object> SearchVacancies(
        [Description("店名・地名・市区町村・住所の一部（例: 渋谷、金沢、札幌 中央区）。省略時は prefecture だけで絞る")] string? query = null,
        [Description("都道府県（例: 東京、石川）")] string? prefecture = null,
        [Description("true（既定）なら鍵付完全個室のある店舗だけを調べ、個室の席だけを返す。false ならすべての席の種類を返す")] bool private_room_only = true,
        [Description("調べる店舗数 (1〜10)。既定 5")] int limit = 5,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(prefecture))
            throw new McpException("query か prefecture のどちらかで場所を指定してください。");

        var matches = await FindStoresAsync(query, prefecture, private_room_only, false, null, ct);
        limit = Math.Clamp(limit, 1, MaxVacancyStores);
        var targets = matches.Take(limit).ToList();

        var results = await Task.WhenAll(targets.Select(async s =>
        {
            var v = await client.VacancyAsync(s.Code, ct);
            var seats = v.Seats.Where(x => !private_room_only || IsPrivateRoom(x.Name)).Select(SeatView).ToList();
            return new
            {
                store = StoreSummary(s),
                has_available = seats.Any(x => x.available),
                seats,
                error = v.Error,
            };
        }));

        return new
        {
            as_of = KaikatsuClient.VacancyAsOf().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            checked_stores = targets.Count,
            matched_stores = matches.Count,
            stores = results
                .OrderByDescending(r => r.has_available)
                .ThenByDescending(r => r.seats.Sum(x => x.remaining ?? 0))
                .ToList(),
            note = matches.Count == 0
                ? "店舗が見つかりませんでした。地名を短くする、別の呼び方にする、都道府県だけで探すなどで試してください。"
                : matches.Count > limit
                    ? $"条件に合う {matches.Count} 店舗のうち {limit} 店舗だけ調べました。ほかの店舗は query を絞るか get_vacancy で調べてください。"
                    : null,
        };
    }

    // ---- 店舗の絞り込み ----

    private async Task<List<Store>> FindStoresAsync(
        string? query, string? prefecture, bool privateRoomOnly, bool webReservationOnly, string[]? services, CancellationToken ct)
    {
        var stores = await client.StoresAsync(ct);
        IEnumerable<Store> q = stores;

        if (!string.IsNullOrWhiteSpace(prefecture))
        {
            var p = Normalize(prefecture).TrimEnd('都', '府', '県');
            var hit = stores.Where(s => Normalize(s.Prefecture).StartsWith(p, StringComparison.Ordinal)).ToList();
            if (hit.Count == 0) throw new McpException($"「{prefecture}」に当たる都道府県の店舗がありません。都道府県名（例: 東京、大阪府）で指定してください。");
            q = hit;
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var tokens = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Length > 1 ? t.TrimEnd('店') : t)
                .ToList();
            q = q.Where(s =>
            {
                var hay = SearchText(s);
                return tokens.All(t => hay.Contains(t, StringComparison.Ordinal));
            });
        }

        if (privateRoomOnly) q = q.Where(s => s.HasPrivateRoom);
        if (webReservationOnly) q = q.Where(s => s.HasWebReservation);
        foreach (var want in services ?? [])
        {
            var w = Normalize(want);
            if (w.Length == 0) continue;
            q = q.Where(s => s.Services.Any(x => Normalize(x).Contains(w, StringComparison.Ordinal))
                          || s.RoomTypes.Any(x => Normalize(x).Contains(w, StringComparison.Ordinal)));
        }

        var list = q.ToList();
        if (!string.IsNullOrWhiteSpace(query))
        {
            // 店名に当たったものを先に並べる（「新宿」で住所に新宿を含む店より、新宿○○店を先に）
            var head = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].TrimEnd('店');
            list = list.OrderByDescending(s => Normalize(s.Name).Contains(head, StringComparison.Ordinal) || Normalize(s.NameKana).Contains(head, StringComparison.Ordinal))
                .ToList();
        }
        return list;
    }

    private async Task<Store> ResolveStoreAsync(string store, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(store)) throw new McpException("store に店舗コードか店名を指定してください。");
        var stores = await client.StoresAsync(ct);
        var key = Normalize(store);

        if (DigitsOnly().IsMatch(key))
            return stores.FirstOrDefault(s => s.Code == key)
                ?? throw new McpException($"店舗コード {key} の店舗はありません。search_stores で店舗を探してください。");

        var name = key.Replace("快活club", "").Replace("快活クラブ", "").Trim();
        if (name.Length > 1) name = name.TrimEnd('店');
        var exact = stores.Where(s => Normalize(s.Name).TrimEnd('店') == name || Normalize(s.NameKana) == name).ToList();
        if (exact.Count == 1) return exact[0];

        var partial = stores.Where(s => Normalize(s.Name).Contains(name, StringComparison.Ordinal) || Normalize(s.NameKana).Contains(name, StringComparison.Ordinal)).ToList();
        if (partial.Count == 1) return partial[0];
        if (partial.Count == 0) throw new McpException($"「{store}」という店舗が見つかりません。search_stores で店舗を探してください。");

        var candidates = string.Join("、", partial.Take(10).Select(s => $"{s.Name}（{s.Prefecture}{s.City}、{s.Code}）"));
        throw new McpException($"「{store}」に当たる店舗が {partial.Count} 件あります。店舗コードで指定してください: {candidates}");
    }

    // ---- 表示用 ----

    private static object StoreSummary(Store s) => new
    {
        store_code = s.Code,
        name = s.Name,
        prefecture = s.Prefecture,
        city = s.City,
        address = s.Address,
        tel = s.Tel,
        private_room = s.HasPrivateRoom,
        web_reservation = s.HasWebReservation,
        services = s.Services,
        room_types = s.RoomTypes,
        detail_url = s.DetailPageUrl,
        vacancy_url = s.VacancyPageUrl,
    };

    private sealed record SeatInfo(string name, string status, bool available, int? remaining, bool? or_more);

    private static SeatInfo SeatView(Seat seat)
    {
        // 「残3席」「残10席以上」「満席」
        var m = Remaining().Match(seat.Status);
        if (m.Success)
        {
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return new SeatInfo(seat.Name, seat.Status, n > 0, n, m.Groups[2].Success ? true : null);
        }
        var full = seat.Status.Contains("満");
        return new SeatInfo(seat.Name, seat.Status, !full && seat.Status.Length > 0, full ? 0 : null, null);
    }

    private static bool IsPrivateRoom(string seatName) => seatName.Contains("個室");

    private static string SearchText(Store s) =>
        Normalize($"{s.Name} {s.NameKana} {s.Prefecture} {s.City} {s.CityKana} {s.Address}");

    /// <summary>全角英数を半角に、カタカナをひらがなに、英字を小文字にそろえる。</summary>
    private static string Normalize(string s)
    {
        var n = s.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var sb = new StringBuilder(n.Length);
        foreach (var c in n)
        {
            if (c is >= 'ァ' and <= 'ヶ') sb.Append((char)(c - 0x60));
            else if (char.IsWhiteSpace(c) || c == '　') sb.Append(' ');
            else sb.Append(c);
        }
        return MultiSpace().Replace(sb.ToString(), " ").Trim();
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnly();

    [GeneratedRegex(@"(\d+)\s*席(以上)?")]
    private static partial Regex Remaining();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();
}
