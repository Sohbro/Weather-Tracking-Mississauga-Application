using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

// Mississauga, Ontario
const string Latitude = "43.5890";
const string Longitude = "-79.6441";

const string Url =
    "https://api.open-meteo.com/v1/forecast" +
    $"?latitude={Latitude}&longitude={Longitude}" +
    "&current=temperature_2m,apparent_temperature,relative_humidity_2m," +
    "precipitation,weather_code,wind_speed_10m,wind_direction_10m" +
    "&timezone=America%2FToronto";

var refreshInterval = TimeSpan.FromMinutes(10);

// Database lives in your user profile so it survives rebuilds
var dbPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "MississaugaWeather", "weather.db");
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
var connString = $"Data Source={dbPath}";
InitDb(connString);

// Usage: dotnet run -- --history [count]
var historyIdx = Array.IndexOf(args, "--history");
if (historyIdx >= 0)
{
    var count = historyIdx + 1 < args.Length && int.TryParse(args[historyIdx + 1], out var n) ? n : 20;
    ShowHistory(connString, count);
    return;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

Console.WriteLine("Mississauga Weather Tracker (Ctrl+C to quit)");
Console.WriteLine($"Logging to: {dbPath}\n");

await ShowWeatherAsync(http, connString, cts.Token);

using var timer = new PeriodicTimer(refreshInterval);
try
{
    while (await timer.WaitForNextTickAsync(cts.Token))
    {
        await ShowWeatherAsync(http, connString, cts.Token);
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine("\nGoodbye!");
}

static async Task ShowWeatherAsync(HttpClient http, string connString, CancellationToken ct)
{
    try
    {
        var data = await http.GetFromJsonAsync<WeatherResponse>(Url, ct);
        var c = data?.Current ?? throw new InvalidOperationException("No data returned.");

        Console.WriteLine($"--- Updated {DateTime.Now:yyyy-MM-dd HH:mm:ss} (observation: {c.Time}) ---");
        Console.WriteLine($"Conditions:  {DescribeCode(c.WeatherCode)}");
        Console.WriteLine($"Temperature: {c.Temperature:F1}°C (feels like {c.ApparentTemperature:F1}°C)");
        Console.WriteLine($"Humidity:    {c.Humidity}%");
        Console.WriteLine($"Wind:        {c.WindSpeed:F0} km/h from {ToCompass(c.WindDirection)}");
        Console.WriteLine($"Precip:      {c.Precipitation:F1} mm");

        var saved = SaveReading(connString, c);
        Console.WriteLine(saved ? "Logged:      new reading saved" : "Logged:      already have this observation");
        Console.WriteLine();
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        throw;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Error: {ex.Message}\n");
    }
}

static void InitDb(string connString)
{
    using var conn = new SqliteConnection(connString);
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS readings (
            observed_at   TEXT PRIMARY KEY,   -- Open-Meteo observation time (America/Toronto)
            temperature_c REAL NOT NULL,
            apparent_c    REAL NOT NULL,
            humidity      INTEGER NOT NULL,
            precip_mm     REAL NOT NULL,
            wind_kmh      REAL NOT NULL,
            wind_dir      REAL NOT NULL,
            weather_code  INTEGER NOT NULL
        );
        """;
    cmd.ExecuteNonQuery();
}

// Returns true if a new row was inserted. Open-Meteo updates about every 15 min,
// so polling every 10 min can return the same observation twice; the primary key skips dupes.
static bool SaveReading(string connString, CurrentWeather c)
{
    using var conn = new SqliteConnection(connString);
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = """
        INSERT OR IGNORE INTO readings
            (observed_at, temperature_c, apparent_c, humidity, precip_mm, wind_kmh, wind_dir, weather_code)
        VALUES
            ($time, $temp, $app, $hum, $precip, $wind, $dir, $code);
        """;
    cmd.Parameters.AddWithValue("$time", c.Time);
    cmd.Parameters.AddWithValue("$temp", c.Temperature);
    cmd.Parameters.AddWithValue("$app", c.ApparentTemperature);
    cmd.Parameters.AddWithValue("$hum", c.Humidity);
    cmd.Parameters.AddWithValue("$precip", c.Precipitation);
    cmd.Parameters.AddWithValue("$wind", c.WindSpeed);
    cmd.Parameters.AddWithValue("$dir", c.WindDirection);
    cmd.Parameters.AddWithValue("$code", c.WeatherCode);
    return cmd.ExecuteNonQuery() > 0;
}

static void ShowHistory(string connString, int count)
{
    using var conn = new SqliteConnection(connString);
    conn.Open();

    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = """
            SELECT observed_at, temperature_c, apparent_c, humidity, wind_kmh, weather_code
            FROM readings
            ORDER BY observed_at DESC
            LIMIT $n;
            """;
        cmd.Parameters.AddWithValue("$n", count);

        using var r = cmd.ExecuteReader();
        Console.WriteLine($"Last {count} readings (newest first)\n");
        Console.WriteLine($"{"Observed",-18}{"Temp °C",8}{"Feels",8}{"Hum %",7}{"Wind",7}  Conditions");

        var any = false;
        while (r.Read())
        {
            any = true;
            Console.WriteLine(
                $"{r.GetString(0),-18}{r.GetDouble(1),8:F1}{r.GetDouble(2),8:F1}" +
                $"{r.GetInt32(3),7}{r.GetDouble(4),7:F0}  {DescribeCode(r.GetInt32(5))}");
        }

        if (!any)
        {
            Console.WriteLine("(no readings yet - run the tracker first)");
            return;
        }
    }

    using var summary = conn.CreateCommand();
    summary.CommandText = "SELECT COUNT(*), MIN(temperature_c), MAX(temperature_c), AVG(temperature_c), MIN(observed_at) FROM readings;";
    using var s = summary.ExecuteReader();
    if (s.Read())
    {
        Console.WriteLine();
        Console.WriteLine($"All time: {s.GetInt32(0)} readings since {s.GetString(4)}");
        Console.WriteLine($"          min {s.GetDouble(1):F1}°C, max {s.GetDouble(2):F1}°C, avg {s.GetDouble(3):F1}°C");
    }
}

static string ToCompass(double degrees)
{
    string[] dirs = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];
    return dirs[(int)Math.Round(degrees / 45.0) % 8];
}

// WMO weather interpretation codes used by Open-Meteo
static string DescribeCode(int code) => code switch
{
    0 => "Clear sky",
    1 => "Mainly clear",
    2 => "Partly cloudy",
    3 => "Overcast",
    45 or 48 => "Fog",
    51 or 53 or 55 => "Drizzle",
    56 or 57 => "Freezing drizzle",
    61 or 63 or 65 => "Rain",
    66 or 67 => "Freezing rain",
    71 or 73 or 75 => "Snow",
    77 => "Snow grains",
    80 or 81 or 82 => "Rain showers",
    85 or 86 => "Snow showers",
    95 => "Thunderstorm",
    96 or 99 => "Thunderstorm with hail",
    _ => $"Unknown ({code})"
};

record WeatherResponse(
    [property: JsonPropertyName("current")] CurrentWeather? Current);

record CurrentWeather(
    [property: JsonPropertyName("time")] string Time,
    [property: JsonPropertyName("temperature_2m")] double Temperature,
    [property: JsonPropertyName("apparent_temperature")] double ApparentTemperature,
    [property: JsonPropertyName("relative_humidity_2m")] int Humidity,
    [property: JsonPropertyName("precipitation")] double Precipitation,
    [property: JsonPropertyName("weather_code")] int WeatherCode,
    [property: JsonPropertyName("wind_speed_10m")] double WindSpeed,
    [property: JsonPropertyName("wind_direction_10m")] double WindDirection);