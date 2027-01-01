using FamilyDashboard.Web.Components;
using FamilyDashboard.Web.Data;
using FamilyDashboard.Web.Data.Entities;
using FamilyDashboard.Web.Services;
using FamilyDashboard.Web.Services.Calendar;
using FamilyDashboard.Web.Services.FamilyLocations;
using FamilyDashboard.Web.Services.HomeStatus;
using FamilyDashboard.Web.Services.MinecraftMap;
using FamilyDashboard.Web.Services.Photos;
using FamilyDashboard.Web.Services.SchoolMenus;
using FamilyDashboard.Web.Services.Weather;
using FamilyDashboard.Web.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using System.Net;

var builder = WebApplication.CreateBuilder(args);

// ---- Blazor Server (interactive server-side render mode) ----
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// ---- Config-backed storage ----
var dataDir = builder.Configuration["DataDirectory"];
if (string.IsNullOrWhiteSpace(dataDir))
{
    dataDir = Path.Combine(AppContext.BaseDirectory, "App_Data");
}
else if (!Path.IsPathRooted(dataDir))
{
    dataDir = Path.Combine(AppContext.BaseDirectory, dataDir);
}
Directory.CreateDirectory(dataDir);
var dbPath = Path.Combine(dataDir, "dashboard.db");
builder.Configuration.AddJsonFile(
    Path.Combine(dataDir, "google-oauth.json"),
    optional: true,
    reloadOnChange: false);
builder.Configuration.AddJsonFile(
    Path.Combine(dataDir, "home-assistant.json"),
    optional: true,
    reloadOnChange: false);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "Keys")));

builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));

// ---- Shared live-update notifier ----
// Blazor Server already keeps a persistent circuit open per browser tab, so
// widgets get "live push" simply by subscribing to this singleton's events
// and calling StateHasChanged() - no extra SignalR hub required.
builder.Services.AddSingleton<DashboardStateService>();

// ---- Domain services ----
//builder.Services.AddHttpClient<ICalendarService, CalendarService>();
builder.Services.AddHttpClient<ICalendarService, CalendarService>(client =>
{
    // Some calendar providers (Outlook.com in particular) reject requests that
    // have no User-Agent header at all with a 400/401/403, since HttpClient sends
    // none by default. A plain, honest UA string avoids that without pretending
    // to be a browser.
    client.DefaultRequestHeaders.UserAgent.ParseAdd("FamilyDashboard/1.0 (self-hosted family calendar dashboard)");
    client.DefaultRequestVersion = HttpVersion.Version11;
    client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
});
builder.Services.AddScoped<IGoogleCalendarService, GoogleCalendarService>();
builder.Services.AddHttpClient<IWeatherService, OpenMeteoWeatherService>();
builder.Services.AddSingleton<IPhotoService, LocalFolderPhotoService>();
builder.Services.AddSingleton(new SharedAlbumCacheLocation(Path.Combine(dataDir, "AlbumCache")));
builder.Services.AddHttpClient<IAppleSharedAlbumClient, AppleSharedAlbumClient>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("FamilyDashboard/1.0 (self-hosted family photo dashboard)");
});
builder.Services.AddScoped<SharedAlbumCache>();
builder.Services.AddHttpClient<ISchoolMenuService, SchoolNutritionAndFitnessMenuService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("FamilyDashboard/1.0 (self-hosted family dashboard)");
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddHttpClient<IFamilyLocationService, HomeAssistantFamilyLocationService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("FamilyDashboard/1.0 (self-hosted family dashboard)");
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddHttpClient<IHomeStatusService, HomeAssistantStatusService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("FamilyDashboard/1.0 (self-hosted family dashboard)");
    client.Timeout = TimeSpan.FromSeconds(15);
});

builder.Services.AddHttpClient<IMinecraftMapService, BlueMapService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("FamilyDashboard/1.0 (self-hosted family dashboard)");
    client.Timeout = TimeSpan.FromSeconds(10);
});

// ---- Background refresh workers ----
builder.Services.AddHostedService<CalendarRefreshWorker>();
builder.Services.AddHostedService<WeatherRefreshWorker>();
builder.Services.AddHostedService<PhotoScanWorker>();
builder.Services.AddHostedService<SchoolMenuRefreshWorker>();
builder.Services.AddHostedService<FamilyLocationRefreshWorker>();
builder.Services.AddHostedService<HomeStatusRefreshWorker>();
builder.Services.AddHostedService<MinecraftMapRefreshWorker>();

var app = builder.Build();

var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};

forwardedHeadersOptions.KnownIPNetworks.Clear();
forwardedHeadersOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardedHeadersOptions);

// Ensure the SQLite schema exists (fine for a small single-instance home app;
// switch to EF migrations if you outgrow this).
using (var scope = app.Services.CreateScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
    using var db = dbFactory.CreateDbContext();
    db.Database.EnsureCreated();
    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS Screens (
            Id INTEGER NOT NULL CONSTRAINT PK_Screens PRIMARY KEY AUTOINCREMENT,
            Name TEXT NOT NULL,
            DisplayOrder INTEGER NOT NULL,
            DurationSeconds INTEGER NOT NULL,
            Enabled INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS Widgets (
            Id INTEGER NOT NULL CONSTRAINT PK_Widgets PRIMARY KEY AUTOINCREMENT,
            DashboardScreenId INTEGER NOT NULL,
            WidgetType TEXT NOT NULL,
            DisplayOrder INTEGER NOT NULL,
            Enabled INTEGER NOT NULL,
            PositionX INTEGER NOT NULL DEFAULT 1,
            PositionY INTEGER NOT NULL DEFAULT 1,
            Width INTEGER NOT NULL DEFAULT 6,
            Height INTEGER NOT NULL DEFAULT 4,
            CONSTRAINT FK_Widgets_Screens_DashboardScreenId FOREIGN KEY (DashboardScreenId) REFERENCES Screens (Id) ON DELETE CASCADE
        );
        """);

    var feedColumns = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('CalendarFeeds')").ToList();
    foreach (var column in new[] { "SourceType", "ExternalId", "Icon" })
    {
        if (!feedColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
        {
            switch (column)
            {
                case "SourceType":
                    db.Database.ExecuteSqlRaw("ALTER TABLE CalendarFeeds ADD COLUMN SourceType TEXT NOT NULL DEFAULT 'Ics'");
                    break;
                case "ExternalId":
                    db.Database.ExecuteSqlRaw("ALTER TABLE CalendarFeeds ADD COLUMN ExternalId TEXT NOT NULL DEFAULT ''");
                    break;
                case "Icon":
                    db.Database.ExecuteSqlRaw("ALTER TABLE CalendarFeeds ADD COLUMN Icon TEXT NOT NULL DEFAULT 'calendar-days'");
                    break;
            }
        }
    }

    foreach (var (legacyIcon, iconName) in new[]
    {
        ("📅", "calendar-days"), ("🏠", "house"), ("🎂", "cake-candles"), ("🏫", "school"),
        ("⚽", "futbol"), ("🎵", "music"), ("✈️", "plane"), ("💼", "briefcase"),
        ("🩺", "stethoscope"), ("🛒", "cart-shopping"), ("🐾", "paw"), ("🎉", "flag"),
        ("⭐", "star"), ("🌿", "leaf"), ("🚗", "car"), ("👪", "people-group")
    })
    {
        db.Database.ExecuteSqlInterpolated($"UPDATE CalendarFeeds SET Icon = {iconName} WHERE Icon = {legacyIcon}");
    }

    db.Database.ExecuteSqlRaw("""
        CREATE TABLE IF NOT EXISTS GoogleCalendarConnections (
            Id INTEGER NOT NULL CONSTRAINT PK_GoogleCalendarConnections PRIMARY KEY AUTOINCREMENT,
            Email TEXT NOT NULL,
            ProtectedRefreshToken TEXT NOT NULL,
            ConnectedAtUtc TEXT NOT NULL
        );
        """);

    // These Settings columns are no longer mapped (weather is configured per widget), but they are
    // still ensured so the one-time copy into Widgets below always has values to read.
    var settingsColumns = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Settings')").ToList();
    foreach (var column in new[] { "WeatherLatitude", "WeatherLongitude", "WeatherTemperatureUnit", "WeatherRefreshMinutes" })
    {
        if (!settingsColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
        {
            switch (column)
            {
                case "WeatherLatitude":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Settings ADD COLUMN WeatherLatitude REAL NOT NULL DEFAULT 38.9894");
                    break;
                case "WeatherLongitude":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Settings ADD COLUMN WeatherLongitude REAL NOT NULL DEFAULT -77.4794");
                    break;
                case "WeatherTemperatureUnit":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Settings ADD COLUMN WeatherTemperatureUnit TEXT NOT NULL DEFAULT 'fahrenheit'");
                    break;
                case "WeatherRefreshMinutes":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Settings ADD COLUMN WeatherRefreshMinutes INTEGER NOT NULL DEFAULT 30");
                    break;
            }
        }
    }

    var widgetColumns = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Widgets')").ToList();
    var addedWidgetWeatherColumns = false;
    foreach (var column in new[] { "PositionX", "PositionY", "Width", "Height", "CalendarNames", "CalendarWeeks", "PhotoPath",
                 "WeatherLatitude", "WeatherLongitude", "WeatherTemperatureUnit", "WeatherRefreshMinutes" })
    {
        if (!widgetColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
        {
            switch (column)
            {
                case "PositionX":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN PositionX INTEGER NOT NULL DEFAULT 1");
                    break;
                case "PositionY":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN PositionY INTEGER NOT NULL DEFAULT 1");
                    break;
                case "Width":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN Width INTEGER NOT NULL DEFAULT 6");
                    break;
                case "Height":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN Height INTEGER NOT NULL DEFAULT 4");
                    break;
                case "CalendarNames":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN CalendarNames TEXT NOT NULL DEFAULT ''");
                    break;
                case "CalendarWeeks":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN CalendarWeeks INTEGER NOT NULL DEFAULT 5");
                    break;
                case "PhotoPath":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN PhotoPath TEXT NOT NULL DEFAULT ''");
                    break;
                case "WeatherLatitude":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN WeatherLatitude REAL NOT NULL DEFAULT 38.9894");
                    addedWidgetWeatherColumns = true;
                    break;
                case "WeatherLongitude":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN WeatherLongitude REAL NOT NULL DEFAULT -77.4794");
                    addedWidgetWeatherColumns = true;
                    break;
                case "WeatherTemperatureUnit":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN WeatherTemperatureUnit TEXT NOT NULL DEFAULT 'fahrenheit'");
                    addedWidgetWeatherColumns = true;
                    break;
                case "WeatherRefreshMinutes":
                    db.Database.ExecuteSqlRaw("ALTER TABLE Widgets ADD COLUMN WeatherRefreshMinutes INTEGER NOT NULL DEFAULT 30");
                    addedWidgetWeatherColumns = true;
                    break;
            }
        }
    }

    // Photo widget options are one JSON object. EF reads properties missing from it as zero/false
    // rather than the class defaults, so existing widgets get the full default object. Braces are
    // doubled because ExecuteSqlRaw formats the string.
    const string defaultSchoolMenuSettings = """'{{"DaysToShow":3,"MenuName":"","MenuTypeId":"","OrganizationId":"1678132657639","ShowSides":true}}'""";
    const string defaultFamilyLocationSettings = """'{{"EntityIds":"","ShowBattery":true,"Title":"Family"}}'""";
    const string defaultFamilyMapSettings = """'{{"EntityIds":"","ShowBattery":true,"Title":"Family map"}}'""";
    const string defaultCountdownSettings = """'{{"EndsAt":"2027-01-01T00:00:00","Title":"Countdown"}}'""";
    const string defaultHomeStatusSettings = """'{{"AttentionEntityId":"sensor.needs_attention","EntityIds":"","ShowAttention":true,"Title":"Home"}}'""";
    const string defaultMinecraftMapSettings = """'{{"BlocksWide":400,"ShowPlayers":true,"Title":"Minecraft"}}'""";
    const string defaultPhotoSettings ="""'{{"AlbumUrl":"","Brightness":100,"ChangeIntervalSeconds":300,"ClickToRotate":false,"HiRes":false,"ShowMeta":false,"Style":"Crop","Transitions":true,"Vignette":false}}'""";

    // Weather display options. Defaults keep the widget's original look (current conditions plus a 5-day forecast).
    foreach (var (column, definition) in new[]
             {
                 ("WeatherLocationName", "TEXT NOT NULL DEFAULT ''"),
                 ("WeatherShowCurrent", "INTEGER NOT NULL DEFAULT 1"),
                 ("WeatherShowFeelsLike", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowSummary", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowSunriseSunset", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowMoonPhase", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowWind", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowUvIndex", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowHumidity", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowPressure", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowVisibility", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherForecastMode", "TEXT NOT NULL DEFAULT 'Daily'"),
                 ("WeatherForecastLength", "INTEGER NOT NULL DEFAULT 5"),
                 ("WeatherShowPrecipitationAmount", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherShowPrecipitationChance", "INTEGER NOT NULL DEFAULT 0"),
                 ("WeatherCondensed", "INTEGER NOT NULL DEFAULT 0"),
                 ("PhotoSettings", $"TEXT NOT NULL DEFAULT {defaultPhotoSettings}"),
                 ("SchoolMenuSettings", $"TEXT NOT NULL DEFAULT {defaultSchoolMenuSettings}"),
                 ("FamilyLocationSettings", $"TEXT NOT NULL DEFAULT {defaultFamilyLocationSettings}"),
                 ("FamilyMapSettings", $"TEXT NOT NULL DEFAULT {defaultFamilyMapSettings}"),
                 ("CountdownSettings", $"TEXT NOT NULL DEFAULT {defaultCountdownSettings}"),
                 ("HomeStatusSettings", $"TEXT NOT NULL DEFAULT {defaultHomeStatusSettings}"),
                 ("MinecraftMapSettings", $"TEXT NOT NULL DEFAULT {defaultMinecraftMapSettings}"),
             })
    {
        if (!widgetColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
        {
            // Column names and definitions are the constants above, never user input.
#pragma warning disable EF1002
            db.Database.ExecuteSqlRaw($"ALTER TABLE Widgets ADD COLUMN {column} {definition}");
#pragma warning restore EF1002
        }
    }

    var screenColumns = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('Screens')").ToList();
    if (!screenColumns.Contains("AspectRatio", StringComparer.OrdinalIgnoreCase))
    {
        db.Database.ExecuteSqlRaw("ALTER TABLE Screens ADD COLUMN AspectRatio TEXT NOT NULL DEFAULT '9:16'");
    }

    if (!settingsColumns.Contains("DisplayRotation", StringComparer.OrdinalIgnoreCase))
    {
        db.Database.ExecuteSqlRaw("ALTER TABLE Settings ADD COLUMN DisplayRotation INTEGER NOT NULL DEFAULT 0");
        // The kiosk is portrait, so this upgrade also moves screens off the old 16:9 default.
        // It runs once, with the column, so a later deliberate 16:9 choice is kept.
        db.Database.ExecuteSqlRaw("UPDATE Screens SET AspectRatio = '9:16' WHERE AspectRatio = '16:9'");
    }

    // Weather used to be configured once in Settings. When the per-widget columns first appear,
    // carry the old global values over so existing Weather widgets keep their location.
    if (addedWidgetWeatherColumns)
    {
        db.Database.ExecuteSqlRaw("""
            UPDATE Widgets SET
                WeatherLatitude = (SELECT WeatherLatitude FROM Settings WHERE Id = 1),
                WeatherLongitude = (SELECT WeatherLongitude FROM Settings WHERE Id = 1),
                WeatherTemperatureUnit = (SELECT WeatherTemperatureUnit FROM Settings WHERE Id = 1),
                WeatherRefreshMinutes = (SELECT WeatherRefreshMinutes FROM Settings WHERE Id = 1)
            WHERE EXISTS (SELECT 1 FROM Settings WHERE Id = 1)
            """);
    }

    var existingScreens = db.Screens.Include(screen => screen.Widgets).ToList();
    foreach (var screen in existingScreens)
    {
        var needsLegacyLayout = screen.Widgets.Count > 0 &&
            (screen.Widgets.All(widget => widget.PositionX == 1 && widget.PositionY == 1 && widget.Width == 6 && widget.Height == 4) ||
             (screen.DisplayOrder < 2 && screen.Widgets.Any(widget => widget.WidgetType == "Clock" && widget.PositionX == 9)));
        if (!needsLegacyLayout)
        {
            continue;
        }

        foreach (var widget in screen.Widgets)
        {
            (widget.PositionX, widget.PositionY, widget.Width, widget.Height) = (screen.DisplayOrder % 3, widget.WidgetType) switch
            {
                (0, "Clock") => (1, 1, 5, 4),
                (0, "Weather") => (1, 9, 12, 3),
                (0, "Calendar") => (8, 1, 5, 8),
                (1, "Clock") => (1, 1, 5, 4),
                (1, "Weather") => (1, 9, 12, 3),
                (1, "Calendar") => (1, 5, 7, 4),
                (2, "Photos") => (1, 1, 7, 12),
                (2, "Clock") => (9, 1, 4, 4),
                (2, "Weather") => (9, 9, 4, 3),
                (2, "Calendar") => (9, 5, 4, 4),
                _ => (1, 1, 6, 4)
            };
        }
    }
    db.SaveChanges();

        if (!db.Screens.Any())
        {
            db.Screens.AddRange(
                new DashboardScreen
                {
                    Name = "Calendar overview",
                    DisplayOrder = 0,
                    Widgets = [
                        new DashboardWidget { WidgetType = "Clock", DisplayOrder = 0, PositionX = 1, PositionY = 1, Width = 5, Height = 4 },
                        new DashboardWidget { WidgetType = "Weather", DisplayOrder = 1, PositionX = 1, PositionY = 9, Width = 12, Height = 3 },
                        new DashboardWidget { WidgetType = "Calendar", DisplayOrder = 2, PositionX = 8, PositionY = 1, Width = 5, Height = 8 }
                    ]
                },
                new DashboardScreen
                {
                    Name = "Daily details",
                    DisplayOrder = 1,
                    Widgets = [
                        new DashboardWidget { WidgetType = "Clock", DisplayOrder = 0, PositionX = 1, PositionY = 1, Width = 5, Height = 4 },
                        new DashboardWidget { WidgetType = "Weather", DisplayOrder = 1, PositionX = 1, PositionY = 9, Width = 12, Height = 3 },
                        new DashboardWidget { WidgetType = "Calendar", DisplayOrder = 2, PositionX = 1, PositionY = 5, Width = 7, Height = 4 }
                    ]
                },
                new DashboardScreen
                {
                    Name = "Family photos",
                    DisplayOrder = 2,
                    Widgets = [
                        new DashboardWidget { WidgetType = "Photos", DisplayOrder = 0, PositionX = 1, PositionY = 1, Width = 7, Height = 12 },
                        new DashboardWidget { WidgetType = "Clock", DisplayOrder = 1, PositionX = 9, PositionY = 1, Width = 4, Height = 4 },
                        new DashboardWidget { WidgetType = "Weather", DisplayOrder = 2, PositionX = 9, PositionY = 9, Width = 4, Height = 3 },
                        new DashboardWidget { WidgetType = "Calendar", DisplayOrder = 3, PositionX = 9, PositionY = 5, Width = 4, Height = 4 }
                    ]
                });
            db.SaveChanges();
        }
}

app.MapGet("/auth/google/start", (HttpContext context, IGoogleCalendarService googleCalendar) =>
{
    var redirectUri = $"{context.Request.Scheme}://{context.Request.Host}/auth/google/callback";
    return Results.Redirect(googleCalendar.CreateAuthorizationUrl(redirectUri));
});

app.MapGet("/auth/google/callback", async (
    HttpContext context,
    IGoogleCalendarService googleCalendar,
    ILogger<Program> logger,
    string? code,
    string? state,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
    {
        return Results.Redirect("/admin?googleError=Authorization+was+cancelled");
    }

    try
    {
        googleCalendar.ValidateState(state);
        var redirectUri = $"{context.Request.Scheme}://{context.Request.Host}/auth/google/callback";
        await googleCalendar.CompleteAuthorizationAsync(code, redirectUri, cancellationToken);
        return Results.Redirect("/admin?google=connected");
    }
    // Anything that goes wrong here (Google unreachable, a rejected code, a tampered state) goes back
    // to admin with the reason rather than to the generic error page.
    catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
        logger.LogWarning(exception, "Google Calendar authorization failed");
        return Results.Redirect($"/admin?googleError={Uri.EscapeDataString(exception.Message)}");
    }
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

app.UseAntiforgery();

// Serve the family photo folder as static files under /photos.
var photoDir = builder.Configuration["PhotoDirectory"];
if (string.IsNullOrWhiteSpace(photoDir))
{
    photoDir = Path.Combine(AppContext.BaseDirectory, "App_Data", "Photos");
}
else if (!Path.IsPathRooted(photoDir))
{
    photoDir = Path.Combine(AppContext.BaseDirectory, photoDir);
}
Directory.CreateDirectory(photoDir);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(photoDir),
    RequestPath = "/photos"
});

// Cached iCloud Shared Album photos. Only image types are served, so each folder's album.json
// (which holds the album token) stays private. File names are content checksums, so they never change.
var albumCache = app.Services.GetRequiredService<SharedAlbumCacheLocation>();
Directory.CreateDirectory(albumCache.RootPath);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(albumCache.RootPath),
    RequestPath = SharedAlbumCacheLocation.RequestPath,
    ContentTypeProvider = new FileExtensionContentTypeProvider(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif"
    }),
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "public, max-age=604800, immutable"
});

// Minecraft map tiles, fetched from BlueMap on the home network. See BlueMapService for why they pass through here.
app.MapGet("/minecraft-map/tiles/{level:int:range(1,3)}/{x:int:range(-9999,9999)}/{z:int:range(-9999,9999)}", async (
    int level, int x, int z, HttpContext context, IMinecraftMapService map, CancellationToken cancellationToken) =>
{
    if (!map.IsConfigured)
    {
        return Results.NotFound();
    }
    try
    {
        var tile = await map.GetTileAsync(level, x, z, cancellationToken);
        context.Response.Headers.CacheControl = "private, max-age=60";
        return tile is null ? Results.NoContent() : Results.Bytes(tile, "image/png");
    }
    catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
    {
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }
});

app.UseStaticFiles();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();
                             
app.Run();
