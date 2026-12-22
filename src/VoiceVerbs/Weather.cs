using System.Globalization;
using System.Text.Json;

namespace WakeMuse.VoiceVerbs;

public sealed record WeatherLocation(string Place, double Latitude, double Longitude, string Timezone = "Asia/Tokyo")
{
    public bool SameSpotAs(WeatherLocation other) =>
        Math.Abs(Latitude - other.Latitude) < 0.0001
        && Math.Abs(Longitude - other.Longitude) < 0.0001
        && string.Equals(Timezone, other.Timezone, StringComparison.Ordinal);
}

/// <summary>
/// 天気の定期取得。鍵の要らない Open-Meteo を30分ごとに取って、メモリと
/// ディスクの両方に置く。命令の瞬間に外へ出ると1秒以上かかるので、
/// 切断中も温めておくのがアプリ側に置く理由になる。
///
/// 地点はアプリの設定ではなく、args で渡された緯度経度を覚える形にしてある。
/// 台帳が正本で、アプリは最後に渡された地点を温めているだけだ。地点が
/// 変わったら即座に取り直す。初回の地点は統合側が渡す（wake-muse は導入で決まった地点で、
/// 決まる前は取りに行かない）。
///
/// 取得に失敗したら古いキャッシュを残し、cache_age_sec と stale_cache で
/// 正直に返す。壊れた応答で良いキャッシュを潰さないよう、保存の前に
/// 形を確かめる。weather_code は WMO の数値のままで、日本語化は手元がやる。
/// Open-Meteo の利用条件は非商用無償・出典表示なので、戻り値に provider を
/// 入れてあり、wake-muse の README にも1行要る。
/// </summary>
public sealed class WeatherCache
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);

    readonly string _directory;
    readonly Func<string, CancellationToken, Task<string>> _fetch;
    readonly Func<DateTimeOffset> _now;
    readonly object _lock = new();
    readonly SemaphoreSlim _fetchGate = new(1, 1);

    WeatherLocation _location;
    string? _raw;
    DateTimeOffset? _fetchedAt;
    string? _lastError;

    public WeatherCache(string directory, WeatherLocation initial,
        Func<string, CancellationToken, Task<string>>? fetch = null,
        Func<DateTimeOffset>? now = null)
    {
        _directory = directory;
        _location = initial;
        _fetch = fetch ?? FetchHttpAsync;
        _now = now ?? (() => DateTimeOffset.Now);
        LoadFromDisk();
    }

    public WeatherLocation Location { get { lock (_lock) return _location; } }
    /// <summary>地点が決まっているか。導入で決まる前（0,0）は取りに行かない。</summary>
    public bool HasLocation => Location is not { Latitude: 0, Longitude: 0 };
    public DateTimeOffset? FetchedAt { get { lock (_lock) return _fetchedAt; } }

    string CachePath => Path.Combine(_directory, "weather.json");
    string LocationPath => Path.Combine(_directory, "weather-location.json");

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    static async Task<string> FetchHttpAsync(string url, CancellationToken token) =>
        await Http.GetStringAsync(url, token).ConfigureAwait(false);

    public static string Url(WeatherLocation w)
    {
        string N(double v) => v.ToString("0.#####", CultureInfo.InvariantCulture);
        return "https://api.open-meteo.com/v1/forecast"
               + $"?latitude={N(w.Latitude)}&longitude={N(w.Longitude)}"
               + "&current=temperature_2m,relative_humidity_2m,apparent_temperature,precipitation,weather_code,wind_speed_10m"
               + "&hourly=temperature_2m,precipitation_probability,weather_code"
               + "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max"
               + $"&timezone={Uri.EscapeDataString(w.Timezone)}&forecast_days=3";
    }

    void LoadFromDisk()
    {
        try
        {
            if (File.Exists(LocationPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(LocationPath));
                var r = doc.RootElement;
                _location = new WeatherLocation(
                    r.GetProperty("place").GetString() ?? _location.Place,
                    r.GetProperty("latitude").GetDouble(),
                    r.GetProperty("longitude").GetDouble(),
                    r.TryGetProperty("timezone", out var tz) ? tz.GetString() ?? "Asia/Tokyo" : "Asia/Tokyo");
            }

            if (File.Exists(CachePath))
            {
                var raw = File.ReadAllText(CachePath);
                if (LooksLikeForecast(raw))
                {
                    _raw = raw;
                    _fetchedAt = new DateTimeOffset(File.GetLastWriteTime(CachePath));
                }
            }
        }
        catch
        {
            // 壊れたキャッシュは無いものとして始める。次の取得で埋まる
            _raw = null;
            _fetchedAt = null;
        }
    }

    static bool LooksLikeForecast(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("daily", out var daily)
                   && daily.TryGetProperty("time", out var time)
                   && time.ValueKind == JsonValueKind.Array && time.GetArrayLength() > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>鮮度判定。定期ループと動詞の両方がここを見る。</summary>
    public bool IsStale(DateTimeOffset? now = null)
    {
        lock (_lock)
            return _raw is null || _fetchedAt is null
                   || (now ?? _now()) - _fetchedAt.Value >= RefreshInterval;
    }

    /// <summary>1回取りに行く。失敗しても古い分は消さず、理由だけ残す。</summary>
    public async Task<bool> RefreshAsync(CancellationToken token = default)
    {
        if (!HasLocation) return false;
        await _fetchGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var location = Location;
            var raw = await _fetch(Url(location), token).ConfigureAwait(false);
            if (!LooksLikeForecast(raw))
            {
                lock (_lock) _lastError = "Open-Meteo の応答が予報の形ではありませんでした";
                return false;
            }

            var at = _now();
            lock (_lock)
            {
                // 取得の間に地点が変わっていたら、この応答は古い地点のもの
                if (!_location.SameSpotAs(location)) return false;
                _raw = raw;
                _fetchedAt = at;
                _lastError = null;
            }

            try
            {
                Directory.CreateDirectory(_directory);
                await File.WriteAllTextAsync(CachePath, raw, token).ConfigureAwait(false);
                File.SetLastWriteTime(CachePath, at.LocalDateTime);
            }
            catch
            {
                // ディスクに書けなくてもメモリの分は使える
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_lock) _lastError = ex.Message;
            return false;
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    /// <summary>地点を覚える。変わっていたら古い地点のキャッシュを捨てて即座に取り直す。</summary>
    public async Task NoteLocationAsync(WeatherLocation location, CancellationToken token = default)
    {
        bool changed;
        lock (_lock)
        {
            changed = !_location.SameSpotAs(location);
            _location = location;
            if (changed)
            {
                _raw = null;
                _fetchedAt = null;
            }
        }

        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllTextAsync(LocationPath, VerbJson.Serialize(new Dictionary<string, object?>
            {
                ["place"] = location.Place,
                ["latitude"] = location.Latitude,
                ["longitude"] = location.Longitude,
                ["timezone"] = location.Timezone,
            }), token).ConfigureAwait(false);
            if (changed && File.Exists(CachePath)) File.Delete(CachePath);
        }
        catch
        {
            // 覚えられなくても今の起動中は効く
        }

        if (changed) await RefreshAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// 動詞の中身。when（0=今日）が無ければ3日分を全部返す。文面を作るのは
    /// Muse の仕事なので、ここは数値を揃えるところまでにする。
    /// </summary>
    public async Task<VerbResult> GetAsync(int? when, bool fresh = false, CancellationToken token = default)
    {
        if (when is < 0 or > 2)
            throw new BadArgsException("when は 0（今日）/ 1（明日）/ 2（明後日）のどれかにしてください");
        if (fresh || IsStale()) await RefreshAsync(token).ConfigureAwait(false);

        string? raw;
        DateTimeOffset? fetchedAt;
        string? error;
        WeatherLocation location;
        lock (_lock)
        {
            raw = _raw;
            fetchedAt = _fetchedAt;
            error = _lastError;
            location = _location;
        }

        if (raw is null || fetchedAt is null)
            return VerbResult.Fail("weather", "app_error",
                "天気をまだ取れていません" + (error is null ? "" : $": {error}"),
                hint: "ネットワークが戻れば定期取得で埋まります", retryable: true,
                data: new() { ["place"] = location.Place, ["provider"] = "Open-Meteo" });

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var daily = root.GetProperty("daily");
        var days = new List<object?>();
        var count = daily.GetProperty("time").GetArrayLength();
        for (var i = 0; i < count; i++)
        {
            object? At(string name) => daily.TryGetProperty(name, out var array)
                                       && array.ValueKind == JsonValueKind.Array
                                       && i < array.GetArrayLength()
                ? JsonValue(array[i]) : null;
            days.Add(new Dictionary<string, object?>
            {
                ["when"] = i,
                ["date"] = At("time"),
                ["weather_code"] = At("weather_code"),
                ["temp_max"] = At("temperature_2m_max"),
                ["temp_min"] = At("temperature_2m_min"),
                ["precip_prob_max"] = At("precipitation_probability_max"),
            });
        }

        var age = Math.Max(0, (int)(_now() - fetchedAt.Value).TotalSeconds);
        var degraded = new List<string>();
        // 定期取得の間隔を過ぎている、または直近の取得が転んだ分は古い値として申告する
        if (age >= RefreshInterval.TotalSeconds || error is not null) degraded.Add("stale_cache");
        var data = new Dictionary<string, object?>
        {
            ["place"] = location.Place,
            ["latitude"] = location.Latitude,
            ["longitude"] = location.Longitude,
            ["timezone"] = location.Timezone,
            ["provider"] = "Open-Meteo",
            ["fetched_at"] = fetchedAt.Value.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["cache_age_sec"] = age,
            ["current"] = root.TryGetProperty("current", out var current) ? JsonValue(current) : null,
            ["days"] = days,
        };
        if (error is not null) data["last_fetch_error"] = error;
        if (when is { } index)
        {
            data["when"] = index;
            data["day"] = index < days.Count ? days[index] : null;
            if (index >= days.Count) degraded.Add("day_out_of_range");
        }

        return VerbResult.Success("weather", data, degraded);
    }

    static object? JsonValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var i) ? i : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Object => element.EnumerateObject()
            .ToDictionary(p => p.Name, p => JsonValue(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(JsonValue).ToList(),
        _ => null,
    };
}
