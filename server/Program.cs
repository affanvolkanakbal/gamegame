using System.Text.Json;
using System.Globalization;
using Microsoft.Extensions.Caching.Memory;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:4173");
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient("api-football", client =>
{
    client.BaseAddress = new Uri("https://v3.football.api-sports.io/");
    client.Timeout = TimeSpan.FromSeconds(15);
});

var app = builder.Build();
var projectRoot = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, ".."));
var indexPath = Path.Combine(projectRoot, "index.html");
var newsDataPath = Path.Combine(projectRoot, "data", "news.json");

var leagues = new Dictionary<string, League>(StringComparer.Ordinal)
{
    ["super-lig"] = new("Türkiye Süper Ligi", 203),
    ["premier-league"] = new("İngiltere Premier League", 39),
    ["la-liga"] = new("İspanya La Liga", 140),
    ["bundesliga"] = new("Almanya Bundesliga", 78),
    ["serie-a"] = new("İtalya Serie A", 135),
    ["ligue-1"] = new("Fransa Ligue 1", 61)
};

app.MapGet("/", () =>
{
    if (!File.Exists(indexPath))
    {
        return Results.Problem("index.html bulunamadı. Sunucuyu proje kök dizininden başlatın.");
    }

    return Results.File(indexPath, "text/html; charset=utf-8");
});

app.MapGet("/data/news.json", () =>
{
    if (!File.Exists(newsDataPath))
    {
        return Results.Json(new
        {
            code = "NEWS_DATA_MISSING",
            message = "Haber verisi dosyası bulunamadı."
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.File(newsDataPath, "application/json; charset=utf-8");
});

app.MapGet("/api/sports/{key}", async (
    string key,
    IMemoryCache cache,
    IHttpClientFactory clientFactory,
    IConfiguration configuration,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    if (!leagues.TryGetValue(key, out var league))
    {
        return Results.NotFound(new { code = "UNKNOWN_LEAGUE", message = "Lig bulunamadı." });
    }

    var apiKey = configuration["API_FOOTBALL_KEY"];
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Json(new
        {
            code = "API_KEY_MISSING",
            message = "API_FOOTBALL_KEY ortam değişkeni tanımlı değil. Anahtarı sunucu ortamında ayarlayıp yeniden başlatın."
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var season = GetCurrentSeason();
    var cacheKey = "sports:" + league.Id + ":" + season;

    try
    {
        var data = await cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
            var client = clientFactory.CreateClient("api-football");
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var resultsFrom = today.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var todayText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var fixturesTo = today.AddDays(14).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var standingsTask = FetchAsync(
                client, "standings?league=" + league.Id + "&season=" + season, apiKey, cancellationToken);
            var resultsTask = FetchAsync(
                client, "fixtures?league=" + league.Id + "&season=" + season +
                "&from=" + resultsFrom + "&to=" + todayText, apiKey, cancellationToken);
            var fixturesTask = FetchAsync(
                client, "fixtures?league=" + league.Id + "&season=" + season +
                "&from=" + today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) +
                "&to=" + fixturesTo, apiKey, cancellationToken);

            await Task.WhenAll(standingsTask, resultsTask, fixturesTask);
            using var standingsDocument = await standingsTask;
            using var resultsDocument = await resultsTask;
            using var fixturesDocument = await fixturesTask;

            return new SportsData(
                league.Name,
                league.Id,
                season,
                ExtractStandings(standingsDocument),
                ExtractCompletedFixtures(resultsDocument),
                ExtractUpcomingFixtures(fixturesDocument),
                DateTimeOffset.UtcNow);
        });

        return Results.Ok(data);
    }
    catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
    {
        logger.LogError(exception, "API-Football zaman aşımı: {League}", key);
        return Results.Json(new
        {
            code = "UPSTREAM_TIMEOUT",
            message = "Spor veri sağlayıcısından yanıt zamanında alınamadı. Lütfen daha sonra tekrar deneyin."
        }, statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (HttpRequestException exception)
    {
        logger.LogError(exception, "API-Football isteği başarısız: {League}", key);
        return Results.Json(new
        {
            code = "UPSTREAM_ERROR",
            message = "Spor verisi alınamadı. API anahtarını, günlük kotayı ve lig/sezon kapsamını kontrol edin."
        }, statusCode: StatusCodes.Status502BadGateway);
    }
    catch (JsonException exception)
    {
        logger.LogError(exception, "API-Football yanıtı çözümlenemedi: {League}", key);
        return Results.Json(new
        {
            code = "INVALID_PROVIDER_RESPONSE",
            message = "Spor veri sağlayıcısından beklenmeyen bir yanıt geldi."
        }, statusCode: StatusCodes.Status502BadGateway);
    }
});

app.MapFallback(() => Results.NotFound(new { code = "NOT_FOUND", message = "Sayfa bulunamadı." }));
await app.RunAsync();

static int GetCurrentSeason()
{
    var now = DateTime.UtcNow;
    return now.Month >= 7 ? now.Year : now.Year - 1;
}

static async Task<JsonDocument> FetchAsync(
    HttpClient client,
    string path,
    string apiKey,
    CancellationToken cancellationToken)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, path);
    request.Headers.TryAddWithoutValidation("x-apisports-key", apiKey);
    using var response = await client.SendAsync(request, cancellationToken);
    if (!response.IsSuccessStatusCode)
    {
        throw new HttpRequestException("API-Football HTTP " + (int)response.StatusCode);
    }

    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
    var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    if (document.RootElement.TryGetProperty("errors", out var errors) &&
        errors.ValueKind == JsonValueKind.Object &&
        errors.EnumerateObject().Any())
    {
        document.Dispose();
        throw new HttpRequestException("API-Football reported an API error.");
    }

    return document;
}

static JsonElement ExtractResponse(JsonDocument document)
{
    if (document.RootElement.TryGetProperty("response", out var response) &&
        response.ValueKind == JsonValueKind.Array)
    {
        return response.Clone();
    }

    return EmptyArray();
}

static JsonElement ExtractStandings(JsonDocument document)
{
    var response = ExtractResponse(document);
    if (response.GetArrayLength() > 0 &&
        response[0].TryGetProperty("league", out var league) &&
        league.TryGetProperty("standings", out var groups) &&
        groups.ValueKind == JsonValueKind.Array &&
        groups.GetArrayLength() > 0)
    {
        return groups[0].Clone();
    }

    return EmptyArray();
}

static JsonElement ExtractCompletedFixtures(JsonDocument document)
{
    var completedStatuses = new[] { "FT", "AET", "PEN", "AWD", "WO" };
    var fixtures = ExtractResponse(document).EnumerateArray().Where(item =>
        item.TryGetProperty("fixture", out var fixture) &&
        fixture.TryGetProperty("status", out var status) &&
        status.TryGetProperty("short", out var shortStatus) &&
        completedStatuses.Contains(shortStatus.GetString(), StringComparer.Ordinal));
    return JsonSerializer.SerializeToElement(fixtures).Clone();
}

static JsonElement ExtractUpcomingFixtures(JsonDocument document)
{
    var fixtures = ExtractResponse(document).EnumerateArray().Where(item =>
        item.TryGetProperty("fixture", out var fixture) &&
        fixture.TryGetProperty("status", out var status) &&
        status.TryGetProperty("short", out var shortStatus) &&
        (shortStatus.GetString() == "NS" || shortStatus.GetString() == "TBD"));
    return JsonSerializer.SerializeToElement(fixtures).Clone();
}

static JsonElement EmptyArray()
{
    using var document = JsonDocument.Parse("[]");
    return document.RootElement.Clone();
}

sealed record League(string Name, int Id);

sealed record SportsData(
    string League,
    int LeagueId,
    int Season,
    JsonElement Standings,
    JsonElement RecentResults,
    JsonElement UpcomingFixtures,
    DateTimeOffset UpdatedAt);
