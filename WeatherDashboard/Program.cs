using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.OpenApi.Models;
using System.Globalization;
using System.Text.Json;
using System.Linq; // for DistinctBy, Select, etc.

// ----------------------------------------------------
// Bootstrapping
// ----------------------------------------------------
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();

// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Weather API",
        Version = "v1",
        Description = "Current weather and 7-day forecast via Open-Meteo"
    });
});

// Caching
builder.Services.AddMemoryCache();

// HttpClients
builder.Services.AddHttpClient("open-meteo", c =>
{
    c.BaseAddress = new Uri("https://api.open-meteo.com/");
});
builder.Services.AddHttpClient("geocoding", c =>
{
    c.BaseAddress = new Uri("https://geocoding-api.open-meteo.com/");
});
builder.Services.AddHttpClient("restcountries", c =>
{
    c.BaseAddress = new Uri("https://restcountries.com/");
});

// Weather service
builder.Services.AddScoped<IWeatherClient, WeatherClient>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

// Make Weather the landing page
app.MapGet("/", () => Results.Redirect("/Weather"));

app.MapRazorPages();

// ----------------------------------------------------
// Minimal APIs
// ----------------------------------------------------

// 1) Weather endpoint
app.MapGet("/api/weather", async (
    [FromQuery] string city,
    [FromQuery] string? country,
    IWeatherClient client) =>
{
    if (string.IsNullOrWhiteSpace(city))
        return Results.BadRequest(new { error = "city is required" });

    var data = await client.GetWeatherAsync(city.Trim(), country?.Trim());
    return Results.Ok(data);
})
.WithName("GetWeather")
.Produces<WeatherApiResponse>(200)
.Produces(400);

// 2) City autosuggest (Open-Meteo Geocoding)
app.MapGet("/api/geo/suggest", async (
    [FromQuery] string name,
    [FromQuery] string? country,
    IHttpClientFactory factory) =>
{
    if (string.IsNullOrWhiteSpace(name) || name.Trim().Length < 2)
        return Results.Ok(Array.Empty<object>());

    var http = factory.CreateClient("geocoding");
    var q = Uri.EscapeDataString(name.Trim());
    var url = $"v1/search?name={q}&count=10&language=en";

    if (!string.IsNullOrWhiteSpace(country))
    {
        var c = country.Trim();
        url += (c.Length == 2)
            ? $"&country_code={Uri.EscapeDataString(c.ToUpperInvariant())}"
            : $"&country={Uri.EscapeDataString(c)}";
    }

    using var res = await http.GetAsync(url);
    if (!res.IsSuccessStatusCode) return Results.Ok(Array.Empty<object>());

    var data = await res.Content.ReadFromJsonAsync<GeoSuggestResult>() ?? new();
    var items = (data.results ?? Array.Empty<GeoItem>()).Select(r => new
    {
        name = r.name,
        admin = r.admin1,
        country = r.country_code,
        lat = r.latitude,
        lon = r.longitude,
        label = string.IsNullOrWhiteSpace(r.admin1)
            ? $"{r.name}, {r.country_code}"
            : $"{r.name}, {r.admin1}, {r.country_code}"
    });

    return Results.Ok(items);
})
.WithName("SuggestCities");

// 3) Country autosuggest (REST Countries, cached)
app.MapGet("/api/countries", async (
    [FromQuery] string? s,
    IHttpClientFactory factory,
    IMemoryCache cache) =>
{
    var all = await cache.GetOrCreateAsync("countries:all", async entry =>
    {
        entry.SetAbsoluteExpiration(TimeSpan.FromDays(7));

        var http = factory.CreateClient("restcountries");
        var url = "v3.1/all?fields=cca2,name"; // small payload
        using var res = await http.GetAsync(url);
        res.EnsureSuccessStatusCode();

        var data = await res.Content.ReadFromJsonAsync<RcCountry[]>() ?? Array.Empty<RcCountry>();

        var items = data
            .Where(c => !string.IsNullOrWhiteSpace(c.cca2) && c.name is not null)
            .Select(c => new CountrySimple(
                c.cca2!.Trim().ToUpperInvariant(),
                c.name!.common ?? c.cca2!.Trim().ToUpperInvariant()))
            .DistinctBy(x => x.Code)
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return items;
    });

    var term = (s ?? "").Trim().ToLowerInvariant();
    var filtered = string.IsNullOrEmpty(term)
        ? all
        : all.Where(c => c.Code.ToLower().Contains(term) || c.Name.ToLower().Contains(term));

    return Results.Ok(filtered.Select(c => new { code = c.Code, name = c.Name, label = $"{c.Name} ({c.Code})" }));
})
.WithName("SuggestCountries");

app.Run();

// ----------------------------------------------------
// Models & Service
// ----------------------------------------------------
public record WeatherApiResponse(
    string City,
    string Country,
    CurrentWeather Current,
    IReadOnlyList<DailyForecast> Daily);

public record CurrentWeather(
    DateTime Timestamp,
    double TemperatureC,
    double WindSpeedMs,
    double WindDirectionDeg);

public record DailyForecast(
    DateTime Date,
    double TMinC,
    double TMaxC,
    double PrecipProbPct);

public interface IWeatherClient
{
    Task<WeatherApiResponse> GetWeatherAsync(string city, string? country);
}

public class WeatherClient : IWeatherClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WeatherClient> _logger;
    private readonly IMemoryCache _cache;

    public WeatherClient(IHttpClientFactory httpClientFactory,
                         ILogger<WeatherClient> logger,
                         IMemoryCache cache)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _cache = cache;
    }

    public async Task<WeatherApiResponse> GetWeatherAsync(string city, string? country)
    {
        var geoKey = $"geo:{city.ToLowerInvariant()}:{country?.ToLowerInvariant()}";
        var geo = await _cache.GetOrCreateAsync(geoKey, async entry =>
        {
            entry.SetAbsoluteExpiration(TimeSpan.FromHours(12));
            return await GeocodeAsync(city, country);
        });

        var forecastKey =
            $"forecast:{geo.lat.ToString("F4", CultureInfo.InvariantCulture)}:{geo.lon.ToString("F4", CultureInfo.InvariantCulture)}";

        var forecast = await _cache.GetOrCreateAsync(forecastKey, async entry =>
        {
            entry.SetAbsoluteExpiration(TimeSpan.FromMinutes(10));
            return await GetForecastAsync(geo.lat, geo.lon, geo.name, geo.country);
        });

        return forecast;
    }

    private async Task<(double lat, double lon, string name, string country)> GeocodeAsync(string city, string? country)
    {
        var http = _httpClientFactory.CreateClient("geocoding");

        var q = Uri.EscapeDataString(city);
        string ccParam = "";
        if (!string.IsNullOrWhiteSpace(country))
        {
            var trimmed = country.Trim();
            ccParam = (trimmed.Length == 2)
                ? $"&country_code={Uri.EscapeDataString(trimmed.ToUpperInvariant())}"
                : $"&country={Uri.EscapeDataString(trimmed)}";
        }

        var url = $"v1/search?name={q}&count=1{ccParam}";
        using var res = await http.GetAsync(url);

        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Geocoding failed ({(int)res.StatusCode} {res.ReasonPhrase}). {body}");
        }

        var data = await res.Content.ReadFromJsonAsync<GeocodeResult>()
                   ?? throw new InvalidOperationException("Failed to parse geocoding response.");

        if (data.results == null || data.results.Length == 0)
            throw new InvalidOperationException($"No results for '{city}'{(string.IsNullOrWhiteSpace(country) ? "" : $" ({country})")}");

        var r = data.results[0];
        return (r.latitude, r.longitude, r.name, r.country_code);
    }

    private async Task<WeatherApiResponse> GetForecastAsync(double lat, double lon, string name, string country)
    {
        var http = _httpClientFactory.CreateClient("open-meteo");

        var url =
            $"v1/forecast?latitude={lat.ToString(CultureInfo.InvariantCulture)}" +
            $"&longitude={lon.ToString(CultureInfo.InvariantCulture)}" +
            $"&current=temperature_2m,wind_speed_10m,wind_direction_10m" +
            $"&daily=temperature_2m_max,temperature_2m_min,precipitation_probability_mean" +
            $"&timezone=auto";

        using var res = await http.GetAsync(url);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Forecast failed: {(int)res.StatusCode} {res.ReasonPhrase}. URL: {http.BaseAddress}{url}. Response: {body}");
        }

        var data = await res.Content.ReadFromJsonAsync<ForecastResult>()
                   ?? throw new InvalidOperationException("Failed to parse forecast response.");

        var ts = DateTimeOffset.TryParse(data.current.time, out var dto)
                 ? dto.UtcDateTime
                 : DateTime.UtcNow;

        var current = new CurrentWeather(
            Timestamp: DateTime.SpecifyKind(ts, DateTimeKind.Utc),
            TemperatureC: data.current.temperature_2m,
            WindSpeedMs: data.current.wind_speed_10m,
            WindDirectionDeg: data.current.wind_direction_10m
        );

        var daily = new List<DailyForecast>();
        for (int i = 0; i < data.daily.time.Length; i++)
        {
            daily.Add(new DailyForecast(
                Date: DateTime.Parse(data.daily.time[i]).Date,
                TMinC: data.daily.temperature_2m_min[i],
                TMaxC: data.daily.temperature_2m_max[i],
                PrecipProbPct: data.daily.precipitation_probability_mean != null &&
                               i < data.daily.precipitation_probability_mean.Length
                                   ? data.daily.precipitation_probability_mean[i]
                                   : 0
            ));
        }

        return new WeatherApiResponse(
            City: name,
            Country: country,
            Current: current,
            Daily: daily
        );
    }

    // DTOs specific to forecast JSON
    private sealed class ForecastResult
    {
        public Current current { get; set; } = new();
        public DailyBlock daily { get; set; } = new();
    }
    private sealed class Current
    {
        public string time { get; set; } = "";         // ISO
        public double temperature_2m { get; set; }     // °C
        public double wind_speed_10m { get; set; }     // m/s
        public double wind_direction_10m { get; set; } // °
    }
    private sealed class DailyBlock
    {
        public string[] time { get; set; } = Array.Empty<string>();
        public double[] temperature_2m_max { get; set; } = Array.Empty<double>();
        public double[] temperature_2m_min { get; set; } = Array.Empty<double>();
        public double[]? precipitation_probability_mean { get; set; }
    }
}

// ----------------------------------------------------
// Shared DTOs in file scope (used by endpoints AND WeatherClient)
// ----------------------------------------------------
file sealed class GeocodeResult { public GeoItem[]? results { get; set; } }
file sealed class GeoSuggestResult { public GeoItem[]? results { get; set; } }
file sealed class GeoItem
{
    public string name { get; set; } = "";
    public string? admin1 { get; set; } = "";
    public string country_code { get; set; } = "";
    public double latitude { get; set; }
    public double longitude { get; set; }
}

// REST Countries DTOs + simple record
file sealed class RcCountry { public string? cca2 { get; set; } public RcName? name { get; set; } }
file sealed class RcName { public string? common { get; set; } }
file readonly record struct CountrySimple(string Code, string Name);
