using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DimensionalRadio.Plugins.DynamicWeather;

/// <summary>天气视觉大类，用于驱动粒子渲染器和昼夜主题渐变。</summary>
internal enum WeatherKind
{
    Clear,
    PartlyCloudy,
    Cloudy,
    Fog,
    LightRain,
    HeavyRain,
    Thunderstorm,
    Snow,
    Sleet
}

/// <summary>未来单日预报。</summary>
internal sealed record DailyForecastItem(
    string DayLabel,
    WeatherKind Kind,
    string Summary,
    int TempMax,
    int TempMin,
    int PrecipChance);

/// <summary>完整的天气快照，支持本地缓存序列化。</summary>
internal sealed record WeatherSnapshot(
    string CityName,
    double Latitude,
    double Longitude,
    double Temperature,
    double ApparentTemperature,
    int Humidity,
    double WindSpeedKmh,
    string WindDirection,
    int WeatherCode,
    WeatherKind Kind,
    string ConditionText,
    bool IsDay,
    int TodayMax,
    int TodayMin,
    int PrecipChance,
    int? Aqi,
    string AqiLabel,
    IReadOnlyList<DailyForecastItem> Daily,
    DateTime UpdatedAt);

/// <summary>
/// 面向中国内地优化的免 Key 天气数据服务：
/// 1. 内置全国 3200+ 地级与县级行政区速查表（ChinaCityTable），中文城市名本地解析，带所属省份；
/// 2. 默认优先走腾讯天气（wis.qq.com，国内直连、免 Key）：实况 + 空气质量 + 逐日预报；
/// 3. 城市未识别、海外城市或腾讯失败时回退 Open-Meteo（CC BY 4.0）；自动定位优先国内节点；均保留本地缓存秒开。
/// </summary>
internal sealed class WeatherService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly string CachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DimensionalRadio", "plugins-data", "dynamic-weather-cache.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DimensionalRadio-DynamicWeather/1.0");
        return client;
    }

    public WeatherSnapshot? LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            return JsonSerializer.Deserialize<WeatherSnapshot>(File.ReadAllText(CachePath));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCache(WeatherSnapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch
        {
            // 缓存落盘失败不影响界面展示
        }
    }

    /// <summary>
    /// 拉取最新天气；支持「自动」定位或任意中文/英文城市名。
    /// 源：自动（小米天气 → 腾讯天气 → Open-Meteo）、小米天气、腾讯天气、Open-Meteo。
    /// 小米按经纬度取数（县级坐标也能直接查，实况带体感、逐小时与 15 天）；腾讯按省份 + 城市名（只认地级）。
    /// </summary>
    public async Task<WeatherSnapshot> FetchAsync(string cityQuery, string source, Action<string>? log, CancellationToken ct)
    {
        var normalized = source.Trim();
        var preferXiaomi = normalized.Length == 0 || normalized is "自动" or "小米天气";
        var preferTencent = normalized.Length == 0 || normalized is "自动" or "腾讯天气";
        var openMeteoOnly = normalized.Equals("Open-Meteo", StringComparison.OrdinalIgnoreCase);

        if (!openMeteoOnly && TryMatchChinaCity(cityQuery, out var matched))
        {
            if (preferXiaomi)
            {
                var xiaomi = await TryFetchXiaomiAsync(matched.Name, matched.Lat, matched.Lon, ct).ConfigureAwait(false);
                if (xiaomi is not null)
                {
                    SaveCache(xiaomi);
                    return xiaomi;
                }
                log?.Invoke($"小米天气没拉到「{cityQuery}」");
            }

            if (preferTencent && !matched.County)
            {
                var tencent = await TryFetchTencentAsync(
                    (matched.Name, matched.Province, matched.Lat, matched.Lon), ct).ConfigureAwait(false);
                if (tencent is not null)
                {
                    SaveCache(tencent);
                    return tencent;
                }
                log?.Invoke($"腾讯天气没拉到「{cityQuery}」");
            }
        }

        var location = await ResolveLocationAsync(cityQuery, log, ct).ConfigureAwait(false);

        // 自动定位出的是国内城市：同样按坐标走小米（再腾讯），国内直连更稳。
        if (!openMeteoOnly && TryMatchChinaCity(location.Name, out var located))
        {
            if (preferXiaomi)
            {
                var xiaomi = await TryFetchXiaomiAsync(located.Name, located.Lat, located.Lon, ct).ConfigureAwait(false);
                if (xiaomi is not null)
                {
                    SaveCache(xiaomi);
                    return xiaomi;
                }
            }

            if (preferTencent && !located.County)
            {
                var tencent = await TryFetchTencentAsync(
                    (located.Name, located.Province, located.Lat, located.Lon), ct).ConfigureAwait(false);
                if (tencent is not null)
                {
                    SaveCache(tencent);
                    return tencent;
                }
            }
        }

        var snapshot = await FetchOpenMeteoAsync(location.Name, location.Lat, location.Lon, ct).ConfigureAwait(false);
        SaveCache(snapshot);
        return snapshot;
    }

    private async Task<(string Name, double Lat, double Lon)> ResolveLocationAsync(
        string cityQuery, Action<string>? log, CancellationToken ct)
    {
        var trimmed = cityQuery.Trim();
        var isAuto = trimmed.Length == 0 ||
                     trimmed.Equals("自动", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase);

        if (!isAuto)
        {
            if (TryMatchChinaCity(trimmed, out var hit))
                return (hit.Name, hit.Lat, hit.Lon);

            var geocoded = await GeocodeCityAsync(trimmed, ct).ConfigureAwait(false);
            if (geocoded is not null)
                return geocoded.Value;

            log?.Invoke($"未找到城市「{trimmed}」，回退到自动定位");
        }

        // 自动 IP 定位：优先国内直连极快节点（纯 UTF-8）
        var uaInfo = await TryUserAgentInfoIpAsync(ct).ConfigureAwait(false);
        if (uaInfo is not null)
        {
            if (TryMatchChinaCity(uaInfo, out var hit))
                return (hit.Name, hit.Lat, hit.Lon);

            var geocoded = await GeocodeCityAsync(uaInfo, ct).ConfigureAwait(false);
            if (geocoded is not null)
                return geocoded.Value;
        }

        var ipip = await TryIpipNetAsync(ct).ConfigureAwait(false);
        if (ipip is not null)
        {
            if (TryMatchChinaCity(ipip, out var hit))
                return (hit.Name, hit.Lat, hit.Lon);

            var geocoded = await GeocodeCityAsync(ipip, ct).ConfigureAwait(false);
            if (geocoded is not null)
                return geocoded.Value;
        }

        var ipWho = await TryIpWhoAsync(ct).ConfigureAwait(false);
        if (ipWho is not null)
            return ipWho.Value;

        // 所有定位节点均超时时，保底返回北京，避免挂件空白
        return ("北京", 39.9042, 116.4074);
    }

    private static bool TryMatchChinaCity(
        string raw, out (string Name, string Province, double Lat, double Lon, bool County) result)
    {
        var key = NormalizeCityName(raw);
        if (key.Length == 0)
        {
            result = default;
            return false;
        }

        // 先地级 / 省级，再县级；先短名完全一致，再看输入里包含的短名（取最长，避免「吉林」误配）。
        if (TryFind(key, county: false, exactOnly: true, out var hit) ||
            TryFind(key, county: true, exactOnly: true, out hit) ||
            TryFind(key, county: false, exactOnly: false, out hit) ||
            TryFind(key, county: true, exactOnly: false, out hit))
        {
            result = (hit.Name, hit.Province, hit.Lat, hit.Lon, hit.County);
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryFind(
        string key, bool county, bool exactOnly,
        out (string Short, string Name, string Province, double Lat, double Lon, bool County) hit)
    {
        var best = default((string Short, string Name, string Province, double Lat, double Lon, bool County));
        var bestLength = 0;

        foreach (var city in ChinaCityTable.All)
        {
            if (city.County != county) continue;

            var matched = exactOnly
                ? string.Equals(city.Short, key, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(city.Name, key, StringComparison.OrdinalIgnoreCase)
                : city.Short.Length >= 2 && key.Contains(city.Short, StringComparison.OrdinalIgnoreCase) ||
                  city.Short.Length >= 2 && key.Contains(city.Name, StringComparison.OrdinalIgnoreCase);
            if (!matched) continue;

            if (best.Name is null || city.Short.Length > bestLength)
            {
                best = city;
                bestLength = city.Short.Length;
            }
        }

        hit = best;
        return best.Name is not null && best.Province is not null;
    }

    private static string NormalizeCityName(string raw)
    {
        var s = raw.Trim();

        // "贵州省遵义市" 这类带省前缀的写法先截到省名后面。
        var provinceIndex = s.IndexOf('省');
        if (provinceIndex >= 0 && provinceIndex < s.Length - 1) s = s[(provinceIndex + 1)..];

        s = s.Replace(" ", string.Empty).Replace("　", string.Empty);

        foreach (var suffix in new[] { "特别行政区", "自治州", "自治县", "自治旗", "地区", "林区", "新区", "市", "县", "区", "盟", "旗" })
        {
            if (s.EndsWith(suffix, StringComparison.Ordinal) && s.Length > suffix.Length)
            {
                s = s[..^suffix.Length];
                break;
            }
        }

        return s;
    }

    private static async Task<string?> TryIpipNetAsync(CancellationToken ct)
    {
        try
        {
            // IPIP.NET 国内节点，纯 UTF-8：{"ret":"ok","data":{"location":["中国","上海","上海","","电信"]}}
            var text = await Http.GetStringAsync("https://myip.ipip.net/json", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("location", out var loc) &&
                loc.ValueKind == JsonValueKind.Array)
            {
                if (loc.GetArrayLength() >= 3)
                {
                    var city = loc[2].GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(city)) return city;
                }
                if (loc.GetArrayLength() >= 2)
                {
                    var pro = loc[1].GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(pro)) return pro;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> TryUserAgentInfoIpAsync(CancellationToken ct)
    {
        try
        {
            var text = await Http.GetStringAsync("https://ip.useragentinfo.com/json", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var city = root.TryGetProperty("city", out var c) ? c.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(city)) return city;
            var province = root.TryGetProperty("province", out var p) ? p.GetString()?.Trim() : null;
            return string.IsNullOrWhiteSpace(province) ? null : province;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(string Name, double Lat, double Lon)?> TryIpWhoAsync(CancellationToken ct)
    {
        try
        {
            var text = await Http.GetStringAsync("https://ipwho.is/", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var ok) && !ok.GetBoolean())
                return null;
            var lat = root.GetProperty("latitude").GetDouble();
            var lon = root.GetProperty("longitude").GetDouble();
            var city = root.TryGetProperty("city", out var c) ? c.GetString()?.Trim() : "本地";
            if (!string.IsNullOrWhiteSpace(city) && TryMatchChinaCity(city, out var cn))
                return (cn.Name, lat, lon);
            return (string.IsNullOrWhiteSpace(city) ? "本地" : city, lat, lon);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(string Name, double Lat, double Lon)?> GeocodeCityAsync(string name, CancellationToken ct)
    {
        try
        {
            var encoded = Uri.EscapeDataString(name);
            var url = $"https://geocoding-api.open-meteo.com/v1/search?name={encoded}&count=1&language=zh&format=json";
            var text = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return null;
            var first = results[0];
            var display = first.TryGetProperty("name", out var n) ? n.GetString() : name;
            var lat = first.GetProperty("latitude").GetDouble();
            var lon = first.GetProperty("longitude").GetDouble();
            return (string.IsNullOrWhiteSpace(display) ? name : display, lat, lon);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<WeatherSnapshot> FetchOpenMeteoAsync(
        string cityName, double lat, double lon, CancellationToken ct)
    {
        var latStr = lat.ToString("F4", CultureInfo.InvariantCulture);
        var lonStr = lon.ToString("F4", CultureInfo.InvariantCulture);

        var weatherUrl =
            $"https://api.open-meteo.com/v1/forecast?latitude={latStr}&longitude={lonStr}" +
            "&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,weather_code,wind_speed_10m,wind_direction_10m" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max" +
            "&forecast_days=5&timezone=auto";

        var aqiUrl =
            $"https://air-quality-api.open-meteo.com/v1/air-quality?latitude={latStr}&longitude={lonStr}" +
            "&current=us_aqi&timezone=auto";

        var weatherTask = Http.GetStringAsync(weatherUrl, ct);
        var aqiTask = TryFetchAqiAsync(aqiUrl, ct);

        var weatherJson = await weatherTask.ConfigureAwait(false);
        var aqi = await aqiTask.ConfigureAwait(false);

        using var doc = JsonDocument.Parse(weatherJson);
        var root = doc.RootElement;
        var current = root.GetProperty("current");

        var temp = current.GetProperty("temperature_2m").GetDouble();
        var apparent = current.GetProperty("apparent_temperature").GetDouble();
        var humidity = (int)Math.Round(current.GetProperty("relative_humidity_2m").GetDouble());
        var isDay = current.GetProperty("is_day").GetInt32() == 1;
        var code = current.GetProperty("weather_code").GetInt32();
        var windSpeed = current.GetProperty("wind_speed_10m").GetDouble();
        var windDirDeg = current.GetProperty("wind_direction_10m").GetDouble();

        var (kind, conditionText) = MapWmoCode(code);

        var dailyList = new List<DailyForecastItem>();
        var todayMax = (int)Math.Round(temp + 2);
        var todayMin = (int)Math.Round(temp - 2);
        var todayPrecip = 0;

        if (root.TryGetProperty("daily", out var daily))
        {
            var times = daily.GetProperty("time");
            var codes = daily.GetProperty("weather_code");
            var maxs = daily.GetProperty("temperature_2m_max");
            var mins = daily.GetProperty("temperature_2m_min");
            var precips = daily.TryGetProperty("precipitation_probability_max", out var p) ? p : default;

            var count = times.GetArrayLength();
            for (var i = 0; i < count; i++)
            {
                var dMax = (int)Math.Round(maxs[i].GetDouble());
                var dMin = (int)Math.Round(mins[i].GetDouble());
                var dCode = codes[i].GetInt32();
                var dPrecip = precips.ValueKind == JsonValueKind.Array && i < precips.GetArrayLength() &&
                              precips[i].ValueKind == JsonValueKind.Number
                    ? precips[i].GetInt32()
                    : 0;

                if (i == 0)
                {
                    todayMax = dMax;
                    todayMin = dMin;
                    todayPrecip = dPrecip;
                    continue;
                }

                var dateStr = times[i].GetString() ?? "";
                var dayLabel = FormatDayLabel(dateStr, i);
                var (dKind, dText) = MapWmoCode(dCode);
                dailyList.Add(new DailyForecastItem(dayLabel, dKind, dText, dMax, dMin, dPrecip));
            }
        }

        return new WeatherSnapshot(
            CityName: cityName,
            Latitude: lat,
            Longitude: lon,
            Temperature: temp,
            ApparentTemperature: apparent,
            Humidity: humidity,
            WindSpeedKmh: windSpeed,
            WindDirection: FormatWindDirection(windDirDeg),
            WeatherCode: code,
            Kind: kind,
            ConditionText: conditionText,
            IsDay: isDay,
            TodayMax: todayMax,
            TodayMin: todayMin,
            PrecipChance: todayPrecip,
            Aqi: aqi,
            AqiLabel: FormatAqiLabel(aqi),
            Daily: dailyList,
            UpdatedAt: DateTime.Now);
    }

    private static async Task<int?> TryFetchAqiAsync(string url, CancellationToken ct)
    {
        try
        {
            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("current", out var cur) &&
                cur.TryGetProperty("us_aqi", out var val) &&
                val.ValueKind == JsonValueKind.Number)
            {
                return (int)Math.Round(val.GetDouble());
            }
        }
        catch
        {
            // AQI 是增强项，失败不影响主天气
        }
        return null;
    }

    private static string FormatDayLabel(string isoDate, int offset)
    {
        if (offset == 1) return "明天";
        if (DateTime.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt.DayOfWeek switch
            {
                DayOfWeek.Monday => "周一",
                DayOfWeek.Tuesday => "周二",
                DayOfWeek.Wednesday => "周三",
                DayOfWeek.Thursday => "周四",
                DayOfWeek.Friday => "周五",
                DayOfWeek.Saturday => "周六",
                DayOfWeek.Sunday => "周日",
                _ => isoDate[5..]
            };
        }
        return offset == 2 ? "后天" : $"+{offset}天";
    }

    private static string FormatWindDirection(double degrees)
    {
        var dirs = new[] { "北风", "东北风", "东风", "东南风", "南风", "西南风", "西风", "西北风" };
        var idx = (int)Math.Round(((degrees % 360) + 360) % 360 / 45.0) % 8;
        return dirs[idx];
    }

    private static string FormatAqiLabel(int? aqi) => aqi switch
    {
        null => "",
        <= 50 => "优",
        <= 100 => "良",
        <= 150 => "轻度",
        <= 200 => "中度",
        <= 300 => "重度",
        _ => "严重"
    };

    /// <summary>
    /// 小米天气（wtr-v3，免 Key，国内直连）：按经纬度取实况（含体感 / 风 / 湿度）、空气质量与逐日预报。
    /// 不用 locationKey（县级坐标也能直接查），城市表里任何地点都能走这条路。
    /// </summary>
    private async Task<WeatherSnapshot?> TryFetchXiaomiAsync(string cityName, double lat, double lon, CancellationToken ct)
    {
        try
        {
            var latStr = lat.ToString("F4", CultureInfo.InvariantCulture);
            var lonStr = lon.ToString("F4", CultureInfo.InvariantCulture);
            var url =
                "https://weatherapi.market.xiaomi.com/wtr-v3/weather/all?appKey=weather20151024&sign=zUFJoAR2ZVrDy1vF3D07" +
                $"&isGlobal=false&locale=zh_cn&days=5&latitude={latStr}&longitude={lonStr}";

            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("current", out var current) || current.ValueKind != JsonValueKind.Object) return null;
            if (!TryReadMetric(current, "temperature", out var temp)) return null;

            if (!TryReadMetric(current, "feelsLike", out var feelsLike)) feelsLike = temp;
            var humidity = TryReadMetric(current, "humidity", out var humidValue) ? (int)Math.Round(humidValue) : 0;

            var windSpeed = 0.0;
            var windDirection = string.Empty;
            if (current.TryGetProperty("wind", out var wind) && wind.ValueKind == JsonValueKind.Object)
            {
                if (wind.TryGetProperty("speed", out var speedMetric) && speedMetric.ValueKind == JsonValueKind.Object &&
                    speedMetric.TryGetProperty("value", out var speedValue))
                    windSpeed = ParseDouble(speedValue);

                if (wind.TryGetProperty("direction", out var directionMetric) && directionMetric.ValueKind == JsonValueKind.Object &&
                    directionMetric.TryGetProperty("value", out var directionValue))
                    windDirection = FormatWindDirection(ParseDouble(directionValue));
            }

            var codeText = ReadText(current, "weather");
            var code = ParseInt(codeText);
            var (kind, condition) = MapXiaomiWeather(code);

            int? aqi = null;
            if (root.TryGetProperty("aqi", out var aqiObject) && aqiObject.ValueKind == JsonValueKind.Object)
            {
                var aqiText = ReadText(aqiObject, "aqi");
                if (int.TryParse(aqiText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aqiValue)) aqi = aqiValue;
            }

            var pubTime = DateTimeOffset.Now;
            if (DateTimeOffset.TryParse(ReadText(current, "pubTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedPub))
                pubTime = parsedPub;

            var isDay = pubTime.Hour is >= 6 and < 19;
            var todayMax = (int)Math.Round(temp);
            var todayMin = (int)Math.Round(temp);
            var todayPrecip = 0;
            var daily = new List<DailyForecastItem>();

            if (root.TryGetProperty("forecastDaily", out var forecast) && forecast.ValueKind == JsonValueKind.Object)
            {
                var temps = ArrayOf(forecast, "temperature");
                var weathers = ArrayOf(forecast, "weather");
                var precips = ArrayOf(forecast, "precipitationProbability");
                var suns = ArrayOf(forecast, "sunRiseSet");

                // 用今天的日出日落判昼夜
                if (suns is not null && suns.Value.GetArrayLength() > 0 && TryDayRange(suns.Value[0], out var sunrise, out var sunset))
                {
                    var minute = pubTime.Hour * 60 + pubTime.Minute;
                    isDay = minute >= sunrise && minute <= sunset;
                }

                for (var i = 0; i < 5; i++)
                {
                    if (temps is null || i >= temps.Value.GetArrayLength()) break;

                    var item = temps.Value[i];
                    var max = ParseInt(ReadText(item, "from"));
                    var min = ParseInt(ReadText(item, "to"));
                    var precip = precips is not null && i < precips.Value.GetArrayLength()
                        ? ParseInt(TextOf(precips.Value[i]))
                        : 0;

                    if (i == 0)
                    {
                        todayMax = max;
                        todayMin = min;
                        todayPrecip = precip;
                        continue;
                    }

                    var date = DateTime.Today.AddDays(i);
                    if (suns is not null && i < suns.Value.GetArrayLength() &&
                        DateTimeOffset.TryParse(ReadText(suns.Value[i], "from"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var rise))
                        date = rise.Date;

                    var dayCode = 0;
                    if (weathers is not null && i < weathers.Value.GetArrayLength())
                        dayCode = ParseInt(ReadText(weathers.Value[i], "from"));
                    var (dayKind, dayText) = MapXiaomiWeather(dayCode);

                    daily.Add(new DailyForecastItem(
                        FormatDayLabel(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            Math.Max(1, (int)(date.Date - DateTime.Today).TotalDays)),
                        dayKind, dayText, max, min, precip));
                }
            }

            return new WeatherSnapshot(
                CityName: cityName,
                Latitude: lat,
                Longitude: lon,
                Temperature: temp,
                ApparentTemperature: feelsLike,
                Humidity: humidity,
                WindSpeedKmh: windSpeed,
                WindDirection: windDirection,
                WeatherCode: code,
                Kind: kind,
                ConditionText: condition,
                IsDay: isDay,
                TodayMax: todayMax,
                TodayMin: todayMin,
                PrecipChance: todayPrecip,
                Aqi: aqi,
                AqiLabel: FormatAqiLabel(aqi),
                Daily: daily,
                UpdatedAt: DateTime.Now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static JsonElement? ArrayOf(JsonElement forecast, string name)
    {
        if (!forecast.TryGetProperty(name, out var metric) || metric.ValueKind != JsonValueKind.Object) return null;
        if (!metric.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array) return null;
        return value;
    }

    private static bool TryDayRange(JsonElement sun, out int riseMinutes, out int setMinutes)
    {
        riseMinutes = 0;
        setMinutes = 1440;
        if (!DateTimeOffset.TryParse(ReadText(sun, "from"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var rise) ||
            !DateTimeOffset.TryParse(ReadText(sun, "to"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var set))
            return false;

        riseMinutes = rise.Hour * 60 + rise.Minute;
        setMinutes = set.Hour * 60 + set.Minute;
        return true;
    }

    private static bool TryReadMetric(JsonElement element, string name, out double value)
    {
        value = 0;
        if (!element.TryGetProperty(name, out var metric) || metric.ValueKind != JsonValueKind.Object) return false;
        if (!metric.TryGetProperty("value", out var raw)) return false;

        var text = raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.GetRawText();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static double ParseDouble(JsonElement element)
    {
        var text = element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    private static string TextOf(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText();

    /// <summary>小米天气的天气现象码 → 粒子视觉大类（0 晴、1 多云、2 阴、7 小雨、18 雾……）。</summary>
    public static (WeatherKind Kind, string Text) MapXiaomiWeather(int code) => code switch
    {
        0 => (WeatherKind.Clear, "晴"),
        1 => (WeatherKind.PartlyCloudy, "多云"),
        2 => (WeatherKind.Cloudy, "阴"),
        3 => (WeatherKind.LightRain, "阵雨"),
        4 => (WeatherKind.Thunderstorm, "雷阵雨"),
        5 => (WeatherKind.Thunderstorm, "雷阵雨伴冰雹"),
        6 => (WeatherKind.Sleet, "雨夹雪"),
        7 => (WeatherKind.LightRain, "小雨"),
        8 => (WeatherKind.LightRain, "中雨"),
        9 => (WeatherKind.HeavyRain, "大雨"),
        10 => (WeatherKind.HeavyRain, "暴雨"),
        11 => (WeatherKind.HeavyRain, "大暴雨"),
        12 => (WeatherKind.HeavyRain, "特大暴雨"),
        13 => (WeatherKind.Snow, "阵雪"),
        14 => (WeatherKind.Snow, "小雪"),
        15 => (WeatherKind.Snow, "中雪"),
        16 => (WeatherKind.Snow, "大雪"),
        17 => (WeatherKind.Snow, "暴雪"),
        18 or 32 or 33 or 34 or 39 => (WeatherKind.Fog, "雾"),
        19 => (WeatherKind.Sleet, "冻雨"),
        20 or 29 or 30 or 31 => (WeatherKind.Fog, "沙尘"),
        21 => (WeatherKind.LightRain, "小到中雨"),
        22 => (WeatherKind.HeavyRain, "中到大雨"),
        23 => (WeatherKind.HeavyRain, "大到暴雨"),
        24 or 25 => (WeatherKind.HeavyRain, "暴雨"),
        26 or 27 or 28 => (WeatherKind.Snow, "降雪"),
        35 or 36 or 37 or 38 => (WeatherKind.Fog, "霾"),
        _ => (WeatherKind.PartlyCloudy, "多云")
    };

    /// <summary>腾讯天气（国内直连、免 Key）：按省份 + 城市名取实况、空气质量与逐日预报。</summary>
    private async Task<WeatherSnapshot?> TryFetchTencentAsync(
        (string Name, string Province, double Lat, double Lon) city, CancellationToken ct)
    {
        try
        {
            var url =
                "https://wis.qq.com/weather/common?source=pc&weather_type=observe%7Cforecast_24h%7Cair" +
                $"&province={Uri.EscapeDataString(city.Province)}&city={Uri.EscapeDataString(city.Name)}";

            var json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            if (!data.TryGetProperty("observe", out var observe) || observe.ValueKind != JsonValueKind.Object) return null;

            var degreeText = ReadText(observe, "degree");
            if (string.IsNullOrWhiteSpace(degreeText) ||
                !double.TryParse(degreeText, NumberStyles.Float, CultureInfo.InvariantCulture, out var temp))
                return null;

            var weatherText = ReadText(observe, "weather_short");
            if (string.IsNullOrWhiteSpace(weatherText)) weatherText = ReadText(observe, "weather");
            weatherText = string.IsNullOrWhiteSpace(weatherText) ? "多云" : weatherText.Trim();
            var (kind, condition) = MapTencentWeather(weatherText);

            var humidity = int.TryParse(ReadText(observe, "humidity"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var humidityValue)
                ? humidityValue
                : 0;
            var windDirection = ReadText(observe, "wind_direction_name") ?? string.Empty;

            var iconHint = (ReadText(observe, "weather_url") ?? string.Empty) + (ReadText(observe, "weather_pag") ?? string.Empty);
            var isDay = !iconHint.Contains("heiye", StringComparison.OrdinalIgnoreCase);

            int? aqi = null;
            var aqiLabel = string.Empty;
            if (data.TryGetProperty("air", out var air) && air.ValueKind == JsonValueKind.Object)
            {
                if (air.TryGetProperty("aqi", out var aqiElement) &&
                    aqiElement.ValueKind == JsonValueKind.Number && aqiElement.TryGetInt32(out var aqiValue))
                    aqi = aqiValue;
                aqiLabel = ReadText(air, "aqi_name") ?? string.Empty;
            }
            if (string.IsNullOrWhiteSpace(aqiLabel)) aqiLabel = FormatAqiLabel(aqi);

            var today = DateTime.Today;
            var daily = new List<DailyForecastItem>();
            var todayMax = (int)Math.Round(temp) + 2;
            var todayMin = (int)Math.Round(temp) - 2;

            if (data.TryGetProperty("forecast_24h", out var forecast) && forecast.ValueKind == JsonValueKind.Object)
            {
                var parsed = new List<(DateTime Date, JsonElement Item)>();
                foreach (var entry in forecast.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                    if (DateTime.TryParseExact(ReadText(entry.Value, "time"), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        parsed.Add((date, entry.Value));
                }

                foreach (var (date, item) in parsed.OrderBy(pair => pair.Date))
                {
                    var offset = (int)(date.Date - today).TotalDays;
                    var max = ParseInt(ReadText(item, "max_degree"));
                    var min = ParseInt(ReadText(item, "min_degree"));

                    if (offset == 0)
                    {
                        todayMax = max;
                        todayMin = min;
                        continue;
                    }
                    if (offset < 1 || daily.Count >= 4) continue;

                    var dayText = ReadText(item, "day_weather_short");
                    if (string.IsNullOrWhiteSpace(dayText)) dayText = ReadText(item, "day_weather");
                    dayText = string.IsNullOrWhiteSpace(dayText) ? weatherText : dayText.Trim();
                    var (dayKind, dayCondition) = MapTencentWeather(dayText);
                    daily.Add(new DailyForecastItem(
                        FormatDayLabel(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), offset),
                        dayKind, dayCondition, max, min, 0));
                }
            }

            return new WeatherSnapshot(
                CityName: city.Name,
                Latitude: city.Lat,
                Longitude: city.Lon,
                Temperature: temp,
                ApparentTemperature: temp,
                Humidity: humidity,
                WindSpeedKmh: WindPowerToKmh(ReadText(observe, "wind_power")),
                WindDirection: windDirection,
                WeatherCode: ParseInt(ReadText(observe, "weather_code")),
                Kind: kind,
                ConditionText: condition,
                IsDay: isDay,
                TodayMax: todayMax,
                TodayMin: todayMin,
                PrecipChance: 0,
                Aqi: aqi,
                AqiLabel: aqiLabel,
                Daily: daily,
                UpdatedAt: DateTime.Now);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadText(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int ParseInt(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    /// <summary>风力等级（如 "3-4" 级）换算成大致风速 km/h。</summary>
    private static double WindPowerToKmh(string? power)
    {
        if (string.IsNullOrWhiteSpace(power)) return 0;

        var level = 0;
        foreach (var part in power.Split(['-', '~', '～'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part.Trim(), out var parsed) && parsed > level) level = parsed;
        }

        double[] kmh = [0.2, 3, 9, 16, 24, 34, 44, 57, 70, 84, 97, 111, 126, 140, 158, 175, 196];
        return level >= 0 && level < kmh.Length ? kmh[level] : 0;
    }

    /// <summary>腾讯天气的中文天气名 → 粒子视觉大类。</summary>
    private static (WeatherKind Kind, string Text) MapTencentWeather(string text)
    {
        var name = string.IsNullOrWhiteSpace(text) ? "多云" : text.Trim();
        var kind = name switch
        {
            _ when name.Contains("雷") => WeatherKind.Thunderstorm,
            _ when name.Contains("雨夹雪") || name.Contains("冻雨") => WeatherKind.Sleet,
            _ when name.Contains("雪") => WeatherKind.Snow,
            _ when name.Contains("雾") || name.Contains("霾") || name.Contains("沙") || name.Contains("尘") => WeatherKind.Fog,
            _ when name.Contains("暴雨") || name.Contains("大雨") || name.Contains("中雨") => WeatherKind.HeavyRain,
            _ when name.Contains("雨") => WeatherKind.LightRain,
            _ when name.Contains("阴") => WeatherKind.Cloudy,
            _ when name.Contains("云") => WeatherKind.PartlyCloudy,
            _ when name.Contains("晴") => WeatherKind.Clear,
            _ => WeatherKind.PartlyCloudy
        };
        return (kind, name);
    }

    public static (WeatherKind Kind, string Text) MapWmoCode(int code) => code switch
    {
        0 => (WeatherKind.Clear, "晴"),
        1 => (WeatherKind.PartlyCloudy, "晴间多云"),
        2 => (WeatherKind.PartlyCloudy, "多云"),
        3 => (WeatherKind.Cloudy, "阴"),
        45 or 48 => (WeatherKind.Fog, "雾"),
        51 or 53 => (WeatherKind.LightRain, "毛毛雨"),
        55 => (WeatherKind.LightRain, "细雨"),
        56 or 57 => (WeatherKind.Sleet, "冻雨"),
        61 => (WeatherKind.LightRain, "小雨"),
        63 => (WeatherKind.LightRain, "中雨"),
        65 => (WeatherKind.HeavyRain, "大雨"),
        66 or 67 => (WeatherKind.Sleet, "冻雨"),
        71 => (WeatherKind.Snow, "小雪"),
        73 => (WeatherKind.Snow, "中雪"),
        75 => (WeatherKind.Snow, "大雪"),
        77 => (WeatherKind.Snow, "雪粒"),
        80 => (WeatherKind.LightRain, "阵雨"),
        81 => (WeatherKind.HeavyRain, "中阵雨"),
        82 => (WeatherKind.HeavyRain, "暴雨"),
        85 or 86 => (WeatherKind.Snow, "阵雪"),
        95 => (WeatherKind.Thunderstorm, "雷阵雨"),
        96 or 99 => (WeatherKind.Thunderstorm, "雷阵雨伴冰雹"),
        _ => (WeatherKind.PartlyCloudy, "多云")
    };
}
