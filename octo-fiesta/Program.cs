using octo_fiesta.Models.Settings;
using octo_fiesta.Services;
using octo_fiesta.Services.Deezer;
using octo_fiesta.Services.Qobuz;
using octo_fiesta.Services.Tidal;
using octo_fiesta.Services.Yandex;
using octo_fiesta.Services.AppleMusic;
using octo_fiesta.Services.NetEase;
using octo_fiesta.Services.YouTubeMusic;
using octo_fiesta.Services.Local;
using octo_fiesta.Services.Lyrics;
using octo_fiesta.Services.Validation;
using octo_fiesta.Services.Subsonic;
using octo_fiesta.Services.Common;
using octo_fiesta.Middleware;

var builder = WebApplication.CreateBuilder(args);

// Interactive Tidal OAuth login. Runs the device authorization flow and exits without
// starting the server, so the tokens can be minted before the first real run.
if (TidalLoginCommand.IsRequested(args))
{
    return await TidalLoginCommand.RunAsync(builder.Configuration);
}

// Add services to the container.

builder.Services.AddControllers();
builder.Services.AddHttpClient();
builder.Services.AddTransient<ClientAddressHandler>();
builder.Services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler<ClientAddressHandler>());
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpContextAccessor();

// Exception handling
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

// Configuration
builder.Services.Configure<SubsonicSettings>(
    builder.Configuration.GetSection("Subsonic"));
builder.Services.Configure<DeezerSettings>(
    builder.Configuration.GetSection("Deezer"));
builder.Services.Configure<QobuzSettings>(
    builder.Configuration.GetSection("Qobuz"));
builder.Services.Configure<TidalSettings>(
    builder.Configuration.GetSection("Tidal"));
builder.Services.Configure<YandexSettings>(
    builder.Configuration.GetSection("Yandex"));
builder.Services.Configure<AppleMusicSettings>(
    builder.Configuration.GetSection("AppleMusic"));
builder.Services.Configure<NetEaseSettings>(
    builder.Configuration.GetSection("NetEase"));
builder.Services.Configure<LyricsSettings>(
    builder.Configuration.GetSection("Lyrics"));

DownloadPathResolver.EnsureRootsExist(builder.Configuration);

if (string.Equals(builder.Configuration["Subsonic:MusicService"], "SquidWTF", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("The SquidWTF provider has been removed. To keep using a self-hosted hifi-api instance, "
        + "set MUSIC_SERVICE=Tidal and TIDAL_HIFI_API_URL to its address.");
    return 1;
}

// Get the configured music service from bound settings (to respect default values)
var subsonicSettings = new SubsonicSettings();
builder.Configuration.GetSection("Subsonic").Bind(subsonicSettings);
var musicService = subsonicSettings.MusicService;
var enableExternalPlaylists = subsonicSettings.EnableExternalPlaylists;

var trustedProxies = subsonicSettings.TrustedProxies;
if (!string.IsNullOrWhiteSpace(trustedProxies))
{
    builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(
        options => TrustedProxies.Configure(options, trustedProxies));
}

// Business services
// Registered as Singleton to share state (mappings cache, scan debounce, download tracking, rate limiting)
builder.Services.AddSingleton<ILocalLibraryService, LocalLibraryService>();

// Subsonic services
builder.Services.AddSingleton<SubsonicRequestParser>();
builder.Services.AddSingleton<SubsonicResponseBuilder>();
builder.Services.AddSingleton<SubsonicModelMapper>();
builder.Services.AddSingleton<ExternalCoverArtService>();
builder.Services.AddScoped<SubsonicProxyService>();

// Lyrics lookup (LRCLIB). Always registered; gated at runtime by Lyrics:Enabled.
var lyricsSettings = new LyricsSettings();
builder.Configuration.GetSection("Lyrics").Bind(lyricsSettings);
builder.Services.AddSingleton<ILyricsService, LrclibLyricsService>();
builder.Services.AddHttpClient(LrclibLyricsService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(lyricsSettings.TimeoutSeconds);
    // LRCLIB etiquette: identify the app with a contact/repo URL.
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "octo-fiesta (https://github.com/V1ck3s/octo-fiesta)");
});

// MusicBrainz ids for downloaded tracks. Always registered; gated at runtime by MusicBrainzLookup.
builder.Services.AddSingleton<octo_fiesta.Services.MusicBrainz.MusicBrainzService>();
builder.Services.AddHttpClient(octo_fiesta.Services.MusicBrainz.MusicBrainzService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    // MusicBrainz etiquette: name the app, its version and a contact
    var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        $"octo-fiesta/{version} ( https://github.com/V1ck3s/octo-fiesta )");
});

// Register music service based on configuration
// IMPORTANT: Primary service MUST be registered LAST because ASP.NET Core DI
// will use the last registered implementation when injecting IMusicMetadataService/IDownloadService
if (musicService == MusicService.Qobuz)
{
    // If playlists enabled, register Deezer FIRST (secondary provider)
    if (enableExternalPlaylists)
    {
        builder.Services.AddSingleton<IMusicMetadataService, DeezerMetadataService>();
        builder.Services.AddSingleton<IDownloadService, DeezerDownloadService>();
        builder.Services.AddSingleton<PlaylistSyncService>();
    }
    
    // Qobuz services (primary) - registered LAST to be injected by default
    builder.Services.AddSingleton<QobuzBundleService>();
    builder.Services.AddSingleton<IMusicMetadataService, QobuzMetadataService>();
    builder.Services.AddSingleton<IDownloadService, QobuzDownloadService>();
}
else if (musicService == MusicService.Tidal)
{
    if (enableExternalPlaylists)
    {
        builder.Services.AddSingleton<PlaylistSyncService>();
    }

    if (!string.IsNullOrWhiteSpace(builder.Configuration["Tidal:HifiApiUrl"]))
    {
        builder.Services.AddSingleton<ITidalApi, TidalHifiApi>();
    }
    else
    {
        // Shared OAuth state: token renewal and the account's country code.
        builder.Services.AddSingleton<TidalTokenStore>();
        builder.Services.AddSingleton<TidalAuthService>();
        builder.Services.AddSingleton<ITidalApi, TidalOfficialApi>();
    }

    builder.Services.AddSingleton<IMusicMetadataService, TidalMetadataService>();
    builder.Services.AddSingleton<IDownloadService, TidalDownloadService>();
}
else if (musicService == MusicService.Yandex)
{
    if (enableExternalPlaylists)
    {
        builder.Services.AddSingleton<PlaylistSyncService>();
    }
    builder.Services.AddSingleton<IMusicMetadataService, YandexMetadataService>();
    builder.Services.AddSingleton<IDownloadService, YandexDownloadService>();
}
else if (musicService == MusicService.AppleMusic)
{
    if (enableExternalPlaylists)
    {
        builder.Services.AddSingleton<PlaylistSyncService>();
    }
    builder.Services.AddSingleton<AlacarteClient>();
    builder.Services.AddSingleton<IMusicMetadataService, AppleMusicMetadataService>();
    builder.Services.AddSingleton<IDownloadService, AppleMusicDownloadService>();
}
else if (musicService == MusicService.NetEase)
{
    if (enableExternalPlaylists)
    {
        builder.Services.AddSingleton<PlaylistSyncService>();
    }
    builder.Services.AddSingleton<NetEaseClient>();
    builder.Services.AddSingleton<IMusicMetadataService, NetEaseMetadataService>();
    builder.Services.AddSingleton<IDownloadService, NetEaseDownloadService>();
}
else if (musicService == MusicService.YouTubeMusic)
{
    if (enableExternalPlaylists)
    {
        builder.Services.AddSingleton<PlaylistSyncService>();
    }
    builder.Services.AddSingleton<YouTubeMusicClient>();
    builder.Services.AddSingleton<YouTubeVisitorSession>();
    builder.Services.AddSingleton<IMusicMetadataService, YouTubeMusicMetadataService>();
    builder.Services.AddSingleton<IDownloadService, YouTubeMusicDownloadService>();
}
else
{
    // If playlists enabled, register Qobuz FIRST (secondary provider)
    if (enableExternalPlaylists)
    {
        builder.Services.AddSingleton<QobuzBundleService>();
        builder.Services.AddSingleton<IMusicMetadataService, QobuzMetadataService>();
        builder.Services.AddSingleton<IDownloadService, QobuzDownloadService>();
        builder.Services.AddSingleton<PlaylistSyncService>();
    }
    
    // Deezer services (primary, default) - registered LAST to be injected by default
    builder.Services.AddSingleton<IMusicMetadataService, DeezerMetadataService>();
    builder.Services.AddSingleton<IDownloadService, DeezerDownloadService>();
}

// Every provider's answers are kept a while, the secondary playlist provider's included
if (subsonicSettings.MetadataCacheMinutes > 0)
{
    var cacheDuration = TimeSpan.FromMinutes(subsonicSettings.MetadataCacheMinutes);
    for (var i = 0; i < builder.Services.Count; i++)
    {
        var registration = builder.Services[i];
        if (registration.ServiceType == typeof(IMusicMetadataService) && registration.ImplementationType is { } provider)
        {
            builder.Services[i] = ServiceDescriptor.Singleton<IMusicMetadataService>(sp => new CachedMetadataService(
                (IMusicMetadataService)ActivatorUtilities.CreateInstance(sp, provider), cacheDuration));
        }
    }
}

// Read by the Deezer services and validator, whichever role Deezer has
builder.Services.AddSingleton<DeezerAccount>();

// Startup validation - register validators
builder.Services.AddSingleton<IStartupValidator, SubsonicStartupValidator>();
builder.Services.AddSingleton<IStartupValidator, DeezerStartupValidator>();
builder.Services.AddSingleton<IStartupValidator, QobuzStartupValidator>();
builder.Services.AddSingleton<IStartupValidator, TidalStartupValidator>();
builder.Services.AddSingleton<IStartupValidator, YandexStartupValidator>();
builder.Services.AddSingleton<IStartupValidator, AppleMusicStartupValidator>();
builder.Services.AddSingleton<IStartupValidator, YouTubeMusicStartupValidator>();
builder.Services.AddSingleton<IStartupValidator, NetEaseStartupValidator>();

// Configure custom HTTP clients for services
builder.Services.AddHttpClient(TidalHttpClientConfiguration.AuthClientName, TidalHttpClientConfiguration.ConfigureApiClient);
builder.Services.AddHttpClient(TidalHttpClientConfiguration.MediaClientName, TidalHttpClientConfiguration.ConfigureMediaClient);
builder.Services.AddHttpClient(TidalHttpClientConfiguration.HifiApiClientName, TidalHttpClientConfiguration.ConfigureHifiApiClient);
builder.Services.AddHttpClient("Yandex", YandexHttpClientConfiguration.ConfigureClient);
builder.Services.AddHttpClient(AlacarteClient.HttpClientName, AlacarteClient.ConfigureClient);
builder.Services.AddHttpClient(YouTubeMusicClient.HttpClientName, YouTubeMusicClient.ConfigureClient);
builder.Services.AddHttpClient(NetEaseClient.HttpClientName, NetEaseClient.ConfigureClient);

// Register orchestrator as hosted service
builder.Services.AddHostedService<StartupValidationOrchestrator>();

// Register cache cleanup service (only runs when StorageMode is Cache)
builder.Services.AddHostedService<CacheCleanupService>();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader()
            .WithExposedHeaders("Content-Range", "X-Content-Duration", "X-Total-Count", "X-Nd-Authorization");
    });
});

var app = builder.Build();

// Configure the HTTP request pipeline.
// The client address behind a trusted reverse proxy is known before anything else runs
if (!string.IsNullOrWhiteSpace(trustedProxies))
{
    app.UseForwardedHeaders();
}

// Enable request body buffering FIRST to allow multiple reads (for proxy forwarding)
app.UseRequestBodyBuffering();

// Browsers send CORS preflights without Subsonic credentials.
app.UseCors();

// Validate Subsonic authentication BEFORE any endpoint processing
// This prevents unauthenticated access to external resources
app.UseSubsonicAuthentication();

app.UseExceptionHandler(_ => { }); // Global exception handler

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

// Start the application
app.Start();

// Display listening URL after startup
foreach (var url in app.Urls)
{
    Console.ForegroundColor = ConsoleColor.Green;
    Console.Write("✓ ");
    Console.ResetColor();
    Console.Write("Listening on: ");
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine(url);
    Console.ResetColor();
}

Console.WriteLine();

// Wait for shutdown, then dispose the services as app.Run() would
app.WaitForShutdown();
await app.DisposeAsync();

return 0;
