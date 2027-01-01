#!/usr/bin/env -S dotnet run
#:sdk Microsoft.NET.Sdk.Web
#:package System.Text.Json@11.0.1
#:package ZiggyCreatures.FusionCache@2.11.0
#:package Microsoft.Extensions.Caching.Postgres@1.2.3
#:package ZiggyCreatures.FusionCache.Serialization.SystemTextJson@2.11.0
#:package TMDbLib@4.0.0
#:package Npgsql@11.0.0
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property PublishAot=false

// vodlib: the VOD catalog for the estate. Reads the IPTV provider's VOD M3U lists, matches them
// on TMDb, and publishes the result twice:
//   - a Jellyfin library of .strm + .nfo files (no Jellyfin or Dispatcharr plugin needed), and
//   - catalog tables in Postgres (vod_catalog_*) that xcproxy serves its Xtream API from.
//
// Flow (one pass every SYNC_INTERVAL, or POST /sync):
//   M3U list(s) --M3uReader/LibraryBuilder--> LibrarySnapshot (best variant per title + all variants)
//   + TmdbMetadata (TMDb lookups, cached in Postgres: tmdb_cache) --MergeSeries--> one series per TMDb show
//   + EpisodeResolver --> final season/episode numbers (dated talk shows placed by air date)
//   --LibraryPlanner--> desired files (relative path -> content)
//   --StreamChecker--> minus .strm URLs the provider answers 404 for (vod_stream_check: 404s hit
//                      by someone pressing play, read by PlaybackWatcher and confirmed with one HEAD;
//                      checks nobody asked for, in a pass and by StreamSweeper, are optional)
//   --VodStore.PublishCatalog--> vod_catalog_movie / _series / _series_alias / _episode (for xcproxy),
//                                without those dead streams
//   + VodStore (Postgres: what was written last time) --LibraryWriter--> LIBRARY_DIR
//   --VodStore--> vod_item / vod_file / vod_sync_run / vod_change
//   --JellyfinNotifier--> POST /Library/Media/Updated for the folders that changed
//   --TunarrSync--> every movie and episode not in Jellyfin's own libraries, as Tunarr Remote Streams
//                      with a playlist per season, franchise and decade
//
// A title listed in vod_exclude (by kind and TMDb id) is left out of all of the above.
//
// Also serves Tunarr's guide to Dispatcharr with the episode numbers in it (/tunarr/xmltv.xml).
//
// The parsing, classification, de-duplication, TMDb matching, series merging and the
// vod_unmatched review queue used to live in xcproxy; they live here now, and xcproxy keeps
// only the Xtream wire format over the catalog tables.
//
// Layout (Jellyfin naming; the TMDb id in the folder makes the match exact). A movie or episode
// gets one file, its best live variant (Jellyfin cannot play a second .strm version). Always
// labelled with its quality, so a file keeps its name while its quality does:
//   movies/Title (Year) [tmdbid-603]/Title (Year) [tmdbid-603] - 1080p.strm + .nfo
//   series/Show (Year) [tmdbid-1396]/tvshow.nfo
//   series/Show (Year) [tmdbid-1396]/Season 01/Show (Year) S01E01 - 2160p.strm + .nfo
// A .strm holds the provider's own URL, so Jellyfin plays straight from the provider. That URL
// carries the provider credentials: the files (and vod_file, vod_change and the catalog) do too.
//
// Safety:
//   - Only .strm and .nfo files, and item folders vodlib planned before, are ever deleted.
//   - A .strm already on disk is dropped for a dead stream only after two 404s in a row, an hour
//     or more apart, or a failed play the provider confirms with a second 404; when most fresh
//     checks come back dead (the provider, not the titles) they count as unknown. One HEAD request
//     at a time, and few of them: the provider blocks the whole account, playback included, after a
//     few hundred.
//   - A title TMDb has not been asked about yet (or whose lookup failed) keeps the folder it
//     had last pass (vod_item); a series whose episodes could not be resolved is left as is.
//   - Deletes are skipped for a whole kind (movies or series) when they would remove more than
//     MAX_DELETE_FRACTION of its .strm files, or when the lists had none of that kind.
//   - DRY_RUN=true plans and logs the changes to vod_change without touching the disk. The catalog
//     is published either way: it is what xcproxy serves, not the library.
//   - A kind (movies or series) the lists had none of keeps its catalog rows from the last pass.
//   - Deletes caused by vod_exclude are not held back: they were asked for.
//   - No pass runs without Postgres (POSTGRES_HOST): the catalog and the change tracking live there.
//
// NOTE: this file ships as a ConfigMap that Flux runs postBuild substitution over, so a
// dollar sign directly followed by an opening brace is a substitution: never write one.

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using TMDbLib.Client;
using TMDbLib.Objects.Find;
using TMDbLib.Objects.Movies;
using TMDbLib.Objects.TvShows;
using ZiggyCreatures.Caching.Fusion;

var builder = WebApplication.CreateBuilder(args);
// The M3U request log lines carry the provider URL, and the URL carries the credentials:
// keep HttpClient at Warning. FusionCache logs every get/set at Information.
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Logging.AddFilter("ZiggyCreatures.Caching.Fusion", LogLevel.Warning);

var config = VodLibConfiguration.LoadFromEnvironment(builder.Configuration);
builder.Services.AddSingleton(config);
// TMDbClient rejects an empty key; with no key TmdbMetadata.Enabled is false and it is never called.
builder.Services.AddSingleton(_ => new TMDbClient(config.TmdbApiKey.Length > 0 ? config.TmdbApiKey : "disabled") { DefaultLanguage = config.TmdbLanguage, MaxRetryCount = 5 });
builder.Services.AddSingleton<TmdbMetadata>();
builder.Services.AddSingleton<VodLibrary>();
builder.Services.AddSingleton<UnmatchedStore>();
builder.Services.AddSingleton<VodStore>();
builder.Services.AddSingleton<JellyfinNotifier>();
builder.Services.AddSingleton<TunarrSync>();
builder.Services.AddSingleton<ProviderThrottle>();
builder.Services.AddSingleton<StreamChecker>();
builder.Services.AddSingleton<LibrarySync>();
builder.Services.AddHostedService<SyncScheduler>();
builder.Services.AddHostedService<StreamSweeper>();
builder.Services.AddHostedService<PlaybackWatcher>();
builder.Services.AddMemoryCache();
// TMDb lookups are cached in memory and in Postgres (table tmdb_cache in the vodlib database),
// so a restart does not re-ask TMDb about 18k titles. Without Postgres: memory only.
var fusion = builder.Services.AddFusionCache()
  .WithoutBackplane()
  .WithRegisteredMemoryCache()
  .WithSystemTextJsonSerializer();
if (config.PostgresConnectionString.Length > 0)
{
  builder.Services.AddDistributedPostgresCache(o =>
  {
    o.ConnectionString = config.PostgresConnectionString;
    o.SchemaName = "public";
    o.TableName = "tmdb_cache";
    o.CreateIfNotExists = true;
    o.ExpiredItemsDeletionInterval = TimeSpan.FromHours(1);
    // The package defaults to an UNLOGGED table, which a CNPG failover or crash empties.
    o.UseWAL = true;
  });
  fusion.WithRegisteredDistributedCache();
}
builder.Services.AddHttpClient(VodLibrary.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(5));
builder.Services.AddHttpClient(JellyfinNotifier.Name, c => c.Timeout = TimeSpan.FromMinutes(1));
builder.Services.AddHttpClient(TunarrSync.Name, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient(PlaybackWatcher.Name, c => c.Timeout = TimeSpan.FromSeconds(30));
// HEAD only, redirects followed by StreamChecker itself (the provider sends https -> http).
builder.Services.AddHttpClient(StreamChecker.Name, c => c.Timeout = TimeSpan.FromSeconds(20))
  .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

var app = builder.Build();

// ============================================
// ENDPOINTS
// ============================================

app.MapGet("/", () => Results.Ok("OK"));

// The last pass: counts, what was written and deleted, and why deletes were held back.
// The full history is in vod_sync_run and vod_change.
app.MapGet("/status", (LibrarySync sync, TunarrSync tunarr) =>
  Results.Ok(new { running = sync.Running, last = sync.Last, tunarrRunning = tunarr.Running, tunarr = tunarr.Last }));

// Start a pass now (after a vod_unmatched decision, say). 409 while one is running.
app.MapPost("/sync", (LibrarySync sync) =>
  sync.TryStartInBackground() ? Results.Accepted("/status") : Results.Conflict(new { error = "a sync is already running" }));

// Bring Tunarr up to date with the catalog now, without a pass. The answer is the outcome; a first
// fill takes minutes, and carries on if the caller goes away.
app.MapPost("/tunarr", async (TunarrSync tunarr, IHostApplicationLifetime lifetime) =>
  await tunarr.RunAsync(lifetime.ApplicationStopping) is { } report ? Results.Ok(report) : Results.NotFound(new { error = "TUNARR_URL is not set" }));

// Tunarr's guide with S02E12 written into the episode title and the description, for Dispatcharr.
app.MapGet("/tunarr/xmltv.xml", async (IHttpClientFactory http, VodLibConfiguration cfg, CancellationToken ct) =>
{
  if (cfg.TunarrUrl.Length == 0) return Results.NotFound(new { error = "TUNARR_URL is not set" });
  try
  {
    await using var guide = await http.CreateClient(TunarrSync.Name).GetStreamAsync(cfg.TunarrUrl + "/api/xmltv.xml", ct);
    return Results.Text(await TunarrGuide.WithEpisodeNumbersAsync(guide, ct), "application/xml", Encoding.UTF8);
  }
  // Fail the request rather than send a partial guide: Dispatcharr then keeps the one it has.
  catch (Exception ex) when (ex is HttpRequestException or XmlException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
  {
    return Results.Problem("Tunarr's guide could not be read: " + ex.Message, statusCode: StatusCodes.Status502BadGateway);
  }
});

// How the last load classified things; the quickest way to see whether parsing is right.
app.MapGet("/stats", async (VodLibrary library, TmdbMetadata metadata, CancellationToken ct) =>
{
  var lib = await library.GetAsync(ct);
  return Results.Ok(new
  {
    library = lib.Stats,
    metadata = metadata.Stats(),
    hidden = new
    {
      movies = lib.Movies.Count(metadata.IsMissing),
      series = lib.Series.Count(metadata.IsMissing),
      episodesWithoutNumber = lib.Unmatched.Count,
    },
  });
});

// What the last pass could not match, as written to vod_unmatched.
app.MapGet("/unmatched", (UnmatchedStore store) => Results.Ok(store.Last));

await app.RunAsync();

// ============================================
// CONFIGURATION
// ============================================

public sealed record VodLibConfiguration
{
  // ---- the lists and how they are read (same variables as xcproxy) ----
  /// <summary>One combined list (tvg-type decides movie vs series). Takes precedence over the two below.</summary>
  public required string M3uUrl { get; init; }
  public required string MovieM3uUrl { get; init; }
  public required string SeriesM3uUrl { get; init; }
  /// <summary>How old the in-memory library may get before a redirect reloads it; the sync reloads it every pass anyway.</summary>
  public required int CacheTtlSeconds { get; init; }
  public required string TmdbApiKey { get; init; }
  public required string TmdbLanguage { get; init; }
  public required int TmdbConcurrency { get; init; }
  public required bool Dedupe { get; init; }
  public required IReadOnlyList<string> PreferredQualities { get; init; }
  public required IReadOnlyList<string> PreferredSources { get; init; }
  /// <summary>Series groups that hold unrelated shows; the show name comes from the title there.</summary>
  public required IReadOnlySet<string> CatchAllGroups { get; init; }
  /// <summary>Empty when POSTGRES_HOST is unset: then no pass runs (the catalog and change tracking live there).</summary>
  public required string PostgresConnectionString { get; init; }

  // ---- the library ----
  public required string LibraryDirectory { get; init; }
  public required string MoviesFolder { get; init; }
  public required string SeriesFolder { get; init; }
  public required int SyncIntervalSeconds { get; init; }
  public required int StartupDelaySeconds { get; init; }
  public required double MaxDeleteFraction { get; init; }
  /// <summary>
  /// Parallel HEAD checks of .strm URLs against the provider. 0 turns every check off, and with them the
  /// removal of titles a play got a 404 for; to stop only the unprompted ones, set StreamSweepBatch and
  /// StreamCheckPassMax to 0.
  /// </summary>
  public required int StreamCheckConcurrency { get; init; }
  /// <summary>Hours before StreamSweeper asks again about a URL that answered (alive) last time.</summary>
  public required int StreamRecheckAfterHours { get; init; }
  /// <summary>Milliseconds between two stream checks, in a pass and in StreamSweeper.</summary>
  public required int StreamCheckPauseMs { get; init; }
  /// <summary>Seconds between two StreamSweeper runs.</summary>
  public required int StreamSweepIntervalSeconds { get; init; }
  /// <summary>URLs StreamSweeper asks about per run; 0 turns the sweeper off, and only failed plays find dead streams.</summary>
  public required int StreamSweepBatch { get; init; }
  /// <summary>New URLs a pass checks at most; the rest are written unchecked. 0: none are checked.</summary>
  public required int StreamCheckPassMax { get; init; }
  /// <summary>Loki's base URL, for PlaybackWatcher. Empty: 404s hit during playback are not noticed.</summary>
  public required string LokiUrl { get; init; }
  /// <summary>LogQL stream selector of the players whose ffmpeg/ffprobe errors PlaybackWatcher reads.</summary>
  public required string LokiSelector { get; init; }
  public required bool DryRun { get; init; }
  /// <summary>Empty: no scan is requested after a pass.</summary>
  public required string JellyfinUrl { get; init; }
  public required string JellyfinApiKey { get; init; }
  /// <summary>Tunarr's base URL. Empty: nothing is sent there and its guide is not served.</summary>
  public required string TunarrUrl { get; init; }
  /// <summary>Off: the VOD catalog is not sent to Tunarr (its guide is still served).</summary>
  public required bool TunarrSyncEnabled { get; init; }
  /// <summary>xcproxy's base URL, which Tunarr's streams point at. Empty: nothing is sent to Tunarr.</summary>
  public required string XcProxyUrl { get; init; }
  /// <summary>The Jellyfin libraries whose titles count as local and are not sent to Tunarr.</summary>
  public required IReadOnlyList<string> TunarrLocalLibraries { get; init; }
  public required int TunarrRequestsPerSecond { get; init; }

  public string MoviesRoot => Path.Combine(LibraryDirectory, MoviesFolder);
  public string SeriesRoot => Path.Combine(LibraryDirectory, SeriesFolder);

  public static VodLibConfiguration LoadFromEnvironment(IConfiguration env)
  {
    var syncInterval = int.TryParse(env["SYNC_INTERVAL"], out var si) && si > 0 ? si : 14400;
    return new()
    {
      PostgresConnectionString = string.IsNullOrWhiteSpace(env["POSTGRES_HOST"]) ? "" : new Npgsql.NpgsqlConnectionStringBuilder
      {
        Host = env["POSTGRES_HOST"],
        Port = int.TryParse(env["POSTGRES_PORT"], out var port) ? port : 5432,
        Database = env["POSTGRES_DB"],
        Username = env["POSTGRES_USER"],
        Password = env["POSTGRES_PASSWORD"],
        ApplicationName = "vodlib",
        CommandTimeout = 300,
      }.ConnectionString,
      M3uUrl = ( env["M3U_URL"] ?? "" ).Trim(),
      MovieM3uUrl = ( env["MOVIE_M3U_URL"] ?? "" ).Trim(),
      SeriesM3uUrl = ( env["SERIES_M3U_URL"] ?? "" ).Trim(),
      CacheTtlSeconds = int.TryParse(env["CACHE_TTL"], out var ttl) ? ttl : syncInterval,
      TmdbApiKey = ( env["TMDB_API_KEY"] ?? "" ).Trim(),
      TmdbLanguage = env["TMDB_LANG"] ?? "en-US",
      TmdbConcurrency = int.TryParse(env["TMDB_CONCURRENCY"], out var c) && c > 0 ? c : 4,
      Dedupe = IsTruthy(env["DEDUPE"] ?? "true"),
      PreferredQualities = ParseList(env["PREF_QUALITY"] ?? "2160p,1080p,720p,480p"),
      PreferredSources = ParseList(env["PREF_SOURCE"] ?? "remux,bluray,web,webrip,other"),
      CatchAllGroups = ParseList(env["SERIES_CATCHALL_GROUPS"] ?? "TV VOD").ToHashSet(StringComparer.OrdinalIgnoreCase),
      LibraryDirectory = env["LIBRARY_DIR"] ?? "/media/vod",
      MoviesFolder = env["MOVIES_FOLDER"] ?? "movies",
      SeriesFolder = env["SERIES_FOLDER"] ?? "series",
      SyncIntervalSeconds = syncInterval,
      StartupDelaySeconds = int.TryParse(env["STARTUP_DELAY"], out var d) && d >= 0 ? d : 300,
      MaxDeleteFraction = double.TryParse(env["MAX_DELETE_FRACTION"], CultureInfo.InvariantCulture, out var f) && f is > 0 and <= 1 ? f : 0.2,
      DryRun = IsTruthy(env["DRY_RUN"]),
      StreamCheckConcurrency = int.TryParse(env["STREAM_CHECK_CONCURRENCY"], out var sc) && sc >= 0 ? sc : 1,
      StreamRecheckAfterHours = int.TryParse(env["STREAM_RECHECK_AFTER"], out var ra) && ra > 0 ? ra : 24,
      StreamCheckPauseMs = int.TryParse(env["STREAM_CHECK_PAUSE_MS"], out var pm) && pm >= 0 ? pm : 3000,
      StreamSweepIntervalSeconds = int.TryParse(env["STREAM_SWEEP_INTERVAL"], out var swi) && swi > 0 ? swi : 900,
      StreamSweepBatch = int.TryParse(env["STREAM_SWEEP_BATCH"], out var swb) && swb >= 0 ? swb : 1,
      StreamCheckPassMax = int.TryParse(env["STREAM_CHECK_PASS_MAX"], out var spm) && spm >= 0 ? spm : 10,
      LokiUrl = ( env["LOKI_URL"] ?? "" ).Trim().TrimEnd('/'),
      LokiSelector = ( env["LOKI_SELECTOR"] ?? "" ).Trim() is { Length: > 0 } sel ? sel : """{namespace="equestria", app="jellyfin"}""",
      JellyfinUrl = ( env["JELLYFIN_URL"] ?? "" ).Trim().TrimEnd('/'),
      JellyfinApiKey = ( env["JELLYFIN_API_KEY"] ?? "" ).Trim(),
      TunarrUrl = ( env["TUNARR_URL"] ?? "" ).Trim().TrimEnd('/'),
      TunarrSyncEnabled = IsTruthy(env["TUNARR_SYNC"] ?? "true"),
      XcProxyUrl = ( env["XCPROXY_URL"] ?? "" ).Trim().TrimEnd('/'),
      TunarrLocalLibraries = ( env["TUNARR_LOCAL_LIBRARIES"] ?? "Movies,TV Shows" )
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
      TunarrRequestsPerSecond = int.TryParse(env["TUNARR_REQUESTS_PER_SECOND"], out var rps) && rps > 0 ? rps : 200,
    };
  }

  static bool IsTruthy(string? v) => v?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

  static IReadOnlyList<string> ParseList(string v) =>
    v.Split(',').Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).ToList();
}

// ============================================
// FROM XCPROXY: M3U reading, title parsing, the library model and builder, TMDb
// ============================================

// ============================================
// M3U READING
// ============================================

public enum EntryKind { Unknown, Movie, Series }

/// <summary>One #EXTINF entry exactly as the provider wrote it.</summary>
public sealed record M3uEntry(EntryKind Kind, string TvgId, string? Logo, string Group, string RawTitle, string Url)
{
  /// <summary>The provider's own id for the file: the last URL path segment.</summary>
  public string ProviderId => Url.TrimEnd('/').Split('/')[^1].Split('?')[0];
}

public static partial class M3u
{
  [GeneratedRegex(@"\G\s*([\w-]+)=""([^""]*)""")]
  private static partial Regex AttributeRegex();

  [GeneratedRegex(@"^#EXTINF:\s*-?[\d.]+")]
  private static partial Regex DurationRegex();

  public static async IAsyncEnumerable<M3uEntry> ReadAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
  {
    using var reader = new StreamReader(stream);
    (Dictionary<string, string> attrs, string title)? pending = null;
    while (await reader.ReadLineAsync(ct) is { } line)
    {
      line = line.Trim();
      if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
      {
        pending = ParseExtinf(line);
      }
      else if (line.Length > 0 && !line.StartsWith('#') && pending is { } p)
      {
        pending = null;
        var kind = p.attrs.GetValueOrDefault("tvg-type")?.ToLowerInvariant() switch
        {
          "movie" => EntryKind.Movie,
          "series" => EntryKind.Series,
          _ => line.Contains("/movie/", StringComparison.OrdinalIgnoreCase) ? EntryKind.Movie
             : line.Contains("/series/", StringComparison.OrdinalIgnoreCase) ? EntryKind.Series
             : EntryKind.Unknown,
        };
        var tvgId = p.attrs.GetValueOrDefault("tvg-id")?.Trim() ?? "";
        if (tvgId == "0") tvgId = "";
        var logo = p.attrs.GetValueOrDefault("tvg-logo") ?? p.attrs.GetValueOrDefault("tvg_logo");
        yield return new M3uEntry(kind, tvgId, string.IsNullOrWhiteSpace(logo) ? null : logo,
          p.attrs.GetValueOrDefault("group-title")?.Trim() ?? "", p.title, line);
      }
    }
  }

  /// <summary>
  /// Attributes are read one by one from after the duration, and the title is whatever
  /// follows the comma after the last attribute, so commas inside group-title are safe.
  /// </summary>
  static (Dictionary<string, string> attrs, string title) ParseExtinf(string line)
  {
    var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var pos = DurationRegex().Match(line) is { Success: true } d ? d.Length : "#EXTINF:".Length;
    for (var m = AttributeRegex().Match(line, pos); m.Success; m = AttributeRegex().Match(line, pos))
    {
      attrs[m.Groups[1].Value.ToLowerInvariant()] = m.Groups[2].Value;
      pos = m.Index + m.Length;
    }
    var comma = line.IndexOf(',', pos);
    var title = comma >= 0 ? line[( comma + 1 )..] : "";
    return (attrs, Sanitize(title));
  }

  static string Sanitize(string s)
  {
    var sb = new StringBuilder(s.Length);
    foreach (var ch in s)
      if (!char.IsControl(ch)) sb.Append(ch);
    return sb.ToString().Trim();
  }

  public static string Attr(string s) => s.Replace("\"", "'");
}

// ============================================
// TITLE PARSING
// ============================================

public enum Numbering { SeasonEpisode, Daily, SeasonPack, None }

/// <summary>What a release name says about itself.</summary>
public sealed record ParsedEpisode(Numbering Numbering, int? Season, int? Episode, DateOnly? AirDate, string ShowPart, string EpisodeTitle);

public static partial class Titles
{
  // S01E02, S2023E01, S01 E02, S01E01E02 (first episode wins)
  [GeneratedRegex(@"(?i)\bS(\d{1,4})\s?E(\d{1,4})")]
  private static partial Regex SeasonEpisodeRegex();

  // 1x02
  [GeneratedRegex(@"(?i)\b(\d{1,2})x(\d{2,3})\b")]
  private static partial Regex CrossRegex();

  // 2025 03 19, 2025.03.19, 2025-03-19
  [GeneratedRegex(@"\b((?:19|20)\d{2})[ .-](0[1-9]|1[0-2])[ .-](0[1-9]|[12]\d|3[01])\b")]
  private static partial Regex DailyRegex();

  // "S02" or "Season 2" with no episode number: a whole-season file
  [GeneratedRegex(@"(?i)\b(?:S(\d{1,2})|Season\s?(\d{1,2}))\b(?!\s?E\d)")]
  private static partial Regex SeasonPackRegex();

  // "Movie Title (2023) …"
  [GeneratedRegex(@"^(?<title>.+?)\s*\((?<year>(?:19|20)\d{2})\)")]
  private static partial Regex MovieYearRegex();

  // A trailing year on a show name: "A Different World 2026"
  [GeneratedRegex(@"^(?<name>.+?)\s+(?<year>(?:19|20)\d{2})$")]
  private static partial Regex TrailingYearRegex();

  // The release tail starts at the first technical token: "1080p HEVC x265-MeGusta …"
  [GeneratedRegex(@"(?i)(?:^|\s)(?:\d{3,4}p|4k|uhd|hdr\d*|hdtv|web(?:[- ]?(?:dl|rip))?|blu-?ray|bdrip|brrip|dvdrip|hevc|x26[45]|h\.?26[45]|avc|av1|aac\d?|ddp?\d|dts|remux|proper|repack|internal|amzn|nf|dsnp|hmax|atvp|pcok|hulu|multi|dual)\b.*$")]
  private static partial Regex ReleaseTailRegex();

  [GeneratedRegex(@"\[[^\]]*\]")]
  private static partial Regex BracketRegex();

  // The provider's bracket tags that come from a substring match on the title, not the release.
  [GeneratedRegex(@"(?i)\[(?:TS|TC|CAM)\]")]
  private static partial Regex BogusTagRegex();

  [GeneratedRegex(@"(?i)\b(?:hd-?cam|cam-?rip|cam|hd-?ts|telesync|ts|hd-?tc|telecine|tc|pdvd|predvd(?:rip)?|scr|screener|dvdscr)\b")]
  private static partial Regex LowQualityRegex();

  /// <summary>
  /// True only when the release tail ("1080p HEVC x265-GRP …", after the title and episode
  /// marker) names a cam/telesync/telecine/screener source. Titles such as "Court Cam" are safe.
  /// </summary>
  public static bool IsLowQuality(string raw)
  {
    var s = BracketRegex().Replace(raw, " ");
    var tail = ReleaseTailRegex().Match(s);
    return tail.Success && LowQualityRegex().IsMatch(tail.Value);
  }

  [GeneratedRegex(@"\s{2,}")]
  private static partial Regex SpacesRegex();

  [GeneratedRegex(@"[^a-z0-9]+")]
  private static partial Regex NonAlnumRegex();

  /// <summary>Removes "[1080p] [x265]" tags and everything from the first release token on.</summary>
  public static string StripRelease(string s)
  {
    s = BracketRegex().Replace(s, " ");
    s = ReleaseTailRegex().Replace(s, "");
    s = s.Replace('.', ' ').Replace('_', ' ');
    return SpacesRegex().Replace(s, " ").Trim(' ', '-', ':', '_');
  }

  /// <summary>Key for comparing names: "Brooklyn Nine-Nine" == "Brooklyn Nine Nine".</summary>
  public static string Key(string s) => NonAlnumRegex().Replace(s.ToLowerInvariant().Replace("&", "and"), "");

  public static (string Title, int? Year) ParseMovie(string raw)
  {
    var noBrackets = BracketRegex().Replace(raw, " ").Trim();
    if (MovieYearRegex().Match(noBrackets) is { Success: true } m)
      return (StripRelease(m.Groups["title"].Value), int.Parse(m.Groups["year"].Value));
    var title = StripRelease(noBrackets);
    if (TrailingYearRegex().Match(title) is { Success: true } t)
      return (t.Groups["name"].Value, int.Parse(t.Groups["year"].Value));
    return (title.Length > 0 ? title : raw, null);
  }

  public static bool LooksLikeMovie(string raw) => MovieYearRegex().IsMatch(BracketRegex().Replace(raw, " ").Trim());

  public static ParsedEpisode ParseEpisode(string raw)
  {
    var s = BracketRegex().Replace(raw, " ").Trim();
    if (SeasonEpisodeRegex().Match(s) is { Success: true } se)
      return new(Numbering.SeasonEpisode, int.Parse(se.Groups[1].Value), int.Parse(se.Groups[2].Value), null,
        s[..se.Index], StripRelease(s[( se.Index + se.Length )..]));
    if (DailyRegex().Match(s) is { Success: true } d)
    {
      var date = new DateOnly(int.Parse(d.Groups[1].Value), int.Parse(d.Groups[2].Value), int.Parse(d.Groups[3].Value));
      return new(Numbering.Daily, null, null, date, s[..d.Index], StripRelease(s[( d.Index + d.Length )..]));
    }
    if (CrossRegex().Match(s) is { Success: true } x)
      return new(Numbering.SeasonEpisode, int.Parse(x.Groups[1].Value), int.Parse(x.Groups[2].Value), null,
        s[..x.Index], StripRelease(s[( x.Index + x.Length )..]));
    if (SeasonPackRegex().Match(s) is { Success: true } p)
    {
      var season = int.Parse(p.Groups[1].Success ? p.Groups[1].Value : p.Groups[2].Value);
      return new(Numbering.SeasonPack, season, null, null, s[..p.Index], $"Season {season}");
    }
    var title = StripRelease(s);
    return new(Numbering.None, null, null, null, title, title);
  }

  /// <summary>Show name (and year, if the name ends in one) from the part of a title before the episode marker.</summary>
  public static (string Name, int? Year) ShowName(string showPart)
  {
    var name = StripRelease(showPart);
    if (TrailingYearRegex().Match(name) is { Success: true } m)
      return (m.Groups["name"].Value, int.Parse(m.Groups["year"].Value));
    return (name, null);
  }

  // A country marker on a show name: "Riverdale US", "Grand Designs Nz", "Survivor (AU)"
  [GeneratedRegex(@"^(?<name>.+?)\s+\(?(?<cc>US|UK|AU|NZ|CA|IE)\)?$", RegexOptions.IgnoreCase)]
  private static partial Regex CountrySuffixRegex();

  /// <summary>
  /// Splits a trailing country marker off a show name, as an ISO 3166-1 code (UK -> GB).
  /// "This Is Us" also splits, so callers must try the full name first.
  /// </summary>
  public static (string Name, string? Country) SplitCountry(string name)
  {
    if (CountrySuffixRegex().Match(name.Trim()) is not { Success: true } m) return (name, null);
    var cc = m.Groups["cc"].Value.ToUpperInvariant();
    return (m.Groups["name"].Value, cc == "UK" ? "GB" : cc);
  }

  [GeneratedRegex(@"\band\b", RegexOptions.IgnoreCase)]
  private static partial Regex AndRegex();

  // A capitalised word ending in a lone "s" ("Decs", "Bradys"): possibly a possessive that lost its apostrophe.
  [GeneratedRegex(@"\b([A-Z][a-z]*[^s\W])s\b")]
  private static partial Regex PossessiveRegex();

  /// <summary>
  /// The provider's titles lose their punctuation ("Ant and Decs Limitless Win" for
  /// "Ant &amp; Dec's Limitless Win"). Extra queries with "&amp;" and apostrophes put back;
  /// Key() ignores both, so an exact match still compares equal to the original name.
  /// </summary>
  public static IEnumerable<string> PunctuationVariants(string name)
  {
    var amp = AndRegex().Replace(name, "&");
    var apos = PossessiveRegex().Replace(name, "$1's");
    var both = PossessiveRegex().Replace(amp, "$1's");
    return new[] { amp, apos, both }.Where(v => v != name).Distinct();
  }

  public static string Quality(string raw)
  {
    var t = raw.ToLowerInvariant();
    if (t.Contains("2160p") || Regex.IsMatch(t, @"\b(4k|uhd)\b")) return "2160p";
    if (t.Contains("1080p")) return "1080p";
    if (t.Contains("720p")) return "720p";
    if (t.Contains("480p") || t.Contains("576p") || Regex.IsMatch(t, @"\bsd\b")) return "480p";
    return "other";
  }

  static readonly (string Name, Regex Rx)[] SourcePatterns =
  [
    ("remux", new Regex(@"(?i)\bremux\b")),
    ("bluray", new Regex(@"(?i)\bblu-?ray\b|\bbdrip\b|\bbrrip\b")),
    ("webrip", new Regex(@"(?i)\bweb-?rip\b")),
    ("web", new Regex(@"(?i)\bweb(-?dl)?\b")),
    ("hdtv", new Regex(@"(?i)\bhdtv\b")),
    ("dvd", new Regex(@"(?i)\bdvd(rip)?\b")),
    ("cam", new Regex(@"(?i)\bcam\b")),
    ("tc", new Regex(@"(?i)\btc\b")),
    ("ts", new Regex(@"(?i)\bts\b")),
  ];

  public static string Source(string raw)
  {
    raw = BogusTagRegex().Replace(raw, " ");
    foreach (var (name, rx) in SourcePatterns)
      if (rx.IsMatch(raw)) return name;
    return "other";
  }

  public static int Rank(string value, IReadOnlyList<string> preferred)
  {
    var i = preferred is List<string> l ? l.IndexOf(value) : preferred.ToList().IndexOf(value);
    return i >= 0 ? i : preferred.Count + 5;
  }

  public static int StableId(string s) =>
    Math.Abs(BitConverter.ToInt32(MD5.HashData(Encoding.UTF8.GetBytes(s)).AsSpan(12, 4)));
}

// ============================================
// LIBRARY MODEL
// ============================================

public enum IdSource { Provider, Borrowed, Search, Override }

/// <summary>One provider file for a movie or episode: a variant (quality, source) of the same title.</summary>
public sealed record MediaFile(int Id, string ProviderId, string Url, string Ext, string Quality, string Source);

public sealed record MovieItem(
  int StreamId, string ProviderId, string Title, int? Year, string? ImdbId, int? TmdbId, IdSource IdSource,
  string? Logo, string Quality, string Source, string RawTitle, string Url, string Ext, int Variants, string TvgId)
{
  /// <summary>Identity for de-duplication, the TMDb cache and vod_unmatched. Ignores overrides.</summary>
  public string MatchKey => ImdbId ?? ( IdSource == IdSource.Provider && TmdbId is { } t ? $"tmdb{t}" : $"{Titles.Key(Title)}:{Year}" );
  /// <summary>Cache key: changes when an override supplies an id, so the next lookup goes by id.</summary>
  public string MetaKey => IdSource == IdSource.Override && TmdbId is { } o ? $"tmdb{o}" : MatchKey;
  /// <summary>Every variant, best first (this item's own file is the first). The library writes one per quality.</summary>
  public IReadOnlyList<MediaFile> Files { get; init; } = [];
}

/// <summary>A reviewer's decision from vod_unmatched, keyed by (kind, match_key).</summary>
public sealed record UnmatchedOverride(int? TmdbId, bool Ignored);

/// <summary>One row of vod_unmatched.</summary>
public sealed record UnmatchedRecord(
  string Kind, string MatchKey, string Reason, string Title, int? Year, string RawTitle,
  string TvgId, string GroupTitle, string? SeriesName, int Files);

public sealed record EpisodeItem(
  int Id, int SeriesId, Numbering Numbering, int Season, int Episode, DateOnly? AirDate,
  string Title, string Quality, string Source, string? Logo, string Url, string Ext)
{
  public string Label => Numbering == Numbering.Daily && AirDate is { } d
    ? $"{d:yyyy-MM-dd}"
    : $"S{Season:00}E{Episode:00}";
  /// <summary>Every variant, best first (this item's own file is the first). The library writes one per quality.</summary>
  public IReadOnlyList<MediaFile> Files { get; init; } = [];
}

public sealed record SeriesItem(
  int SeriesId, string Key, string Name, int? TmdbId, string? ImdbId, int? Year, IdSource IdSource,
  string? Logo, IReadOnlyList<EpisodeItem> Episodes, string TvgId, string GroupTitle)
{
  /// <summary>Cache key: by TMDb id whenever we have one (provider, borrowed or override).</summary>
  public string MetaKey => TmdbId is { } t ? $"tmdb:{t}" : Key;
}

public sealed record LibraryStats(
  int Entries, int LowQualityDropped, int IgnoredByReview, int Movies, int MovieVariantsDropped, int MoviesWithImdb,
  int MoviesNeedingSearch, int MovieOverrides, int ReclassifiedAsMovie, int Series, int SeriesProviderId, int SeriesBorrowedId,
  int SeriesNeedingSearch, int SeriesOverrides, int Episodes, int EpisodeVariantsDropped, int EpisodesWithoutNumber,
  IReadOnlyDictionary<string, int> EpisodeNumbering, int UnknownKind, int SeriesMergedByTmdb = 0);

public sealed record LibrarySnapshot(
  DateTimeOffset LoadedAt,
  IReadOnlyList<MovieItem> Movies,
  FrozenDictionary<int, MovieItem> MoviesById,
  IReadOnlyList<SeriesItem> Series,
  FrozenDictionary<int, SeriesItem> SeriesById,
  FrozenDictionary<int, EpisodeItem> EpisodesById,
  /// <summary>" (1993)" or " (2000, GB)" for series whose display name another series also uses.</summary>
  FrozenDictionary<int, string> SeriesNameSuffix,
  /// <summary>Found unusable while building (episodes with no number); TMDb misses are added by the warmer.</summary>
  IReadOnlyList<UnmatchedRecord> Unmatched,
  LibraryStats Stats);

// ============================================
// LIBRARY BUILDING
// ============================================

public static class LibraryBuilder
{
  static int? TmdbId(string tvgId) => int.TryParse(tvgId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
  static string? ImdbId(string tvgId) => tvgId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? tvgId.ToLowerInvariant() : null;
  static string Ext(string url) =>
    new[] { "m3u8", "mp4", "mkv", "ts", "avi" }.FirstOrDefault(e => url.Split('?')[0].EndsWith("." + e, StringComparison.OrdinalIgnoreCase)) ?? "mp4";

  sealed record EpisodeDraft(string SeriesKey, string ShowName, int? ShowYear, int? TmdbId, string? ImdbId, IdSource IdSource, ParsedEpisode Parsed, M3uEntry Entry, bool FromCatchAll);

  public static LibrarySnapshot Build(IReadOnlyList<M3uEntry> entries, VodLibConfiguration cfg, DateTimeOffset now,
    IReadOnlyDictionary<(string Kind, string MatchKey), UnmatchedOverride>? overrides = null)
  {
    overrides ??= new Dictionary<(string, string), UnmatchedOverride>();
    var qualityOrder = cfg.PreferredQualities;
    var sourceOrder = cfg.PreferredSources;
    int Score(string raw) => Titles.Rank(Titles.Quality(raw), qualityOrder) * 100 + Titles.Rank(Titles.Source(raw), sourceOrder);
    bool IsCatchAll(M3uEntry e) => e.Group.Length == 0 || cfg.CatchAllGroups.Contains(e.Group);
    UnmatchedOverride? Override(string kind, string key) => overrides.GetValueOrDefault((kind, key));

    // Show name -> TMDb ids, from every series entry the provider did tag. Lets untagged
    // episodes in the catch-all group join the right show without a TMDb search.
    var idsByShowKey = entries
      .Where(e => e.Kind == EntryKind.Series && !IsCatchAll(e) && TmdbId(e.TvgId) is not null)
      .GroupBy(e => Titles.Key(e.Group))
      .ToDictionary(g => g.Key, g => g.Select(e => TmdbId(e.TvgId)!.Value).Distinct().ToList());

    var movieDrafts = new List<M3uEntry>();
    var episodeDrafts = new List<EpisodeDraft>();
    int reclassified = 0, unknown = 0, lowQuality = 0, ignored = 0;

    foreach (var e in entries)
    {
      if (Titles.IsLowQuality(e.RawTitle))
      {
        lowQuality++;
        continue;
      }
      var kind = e.Kind;
      ParsedEpisode? parsed = null;
      if (kind == EntryKind.Unknown)
      {
        unknown++;
        parsed = Titles.ParseEpisode(e.RawTitle);
        kind = parsed.Numbering == Numbering.None ? EntryKind.Movie : EntryKind.Series;
      }
      if (kind == EntryKind.Movie)
      {
        movieDrafts.Add(e);
        continue;
      }

      parsed ??= Titles.ParseEpisode(e.RawTitle);
      var catchAll = IsCatchAll(e);

      // A "Title (2016)" with no episode number, in the catch-all and without an id, is a movie filed as a series.
      if (parsed.Numbering == Numbering.None && catchAll && e.TvgId.Length == 0 && Titles.LooksLikeMovie(e.RawTitle))
      {
        reclassified++;
        movieDrafts.Add(e);
        continue;
      }

      var (showName, showYear) = catchAll ? Titles.ShowName(parsed.ShowPart) : (e.Group, (int?)null);
      if (showName.Length == 0) showName = e.Group.Length > 0 ? e.Group : parsed.EpisodeTitle;

      var tmdb = TmdbId(e.TvgId);
      var imdb = ImdbId(e.TvgId);
      var source = IdSource.Provider;
      if (tmdb is null && imdb is null)
      {
        if (idsByShowKey.TryGetValue(Titles.Key(showName), out var ids) && ids.Count == 1)
        {
          tmdb = ids[0];
          source = IdSource.Borrowed;
        }
        else
        {
          source = IdSource.Search;
        }
      }
      var key = tmdb is { } t ? $"tmdb:{t}" : imdb is { } i ? $"imdb:{i}" : $"name:{Titles.Key(showName)}:{showYear}";
      episodeDrafts.Add(new EpisodeDraft(key, showName, showYear, tmdb, imdb, source, parsed, e, catchAll));
    }

    var unmatched = new List<UnmatchedRecord>();

    // ---- Movies: one per title, best variant wins ----
    var movies = new List<MovieItem>();
    int movieVariantsDropped = 0, movieOverrides = 0;
    var movieGroups = movieDrafts
      .Select(e =>
      {
        var (title, year) = Titles.ParseMovie(e.RawTitle);
        var imdb = ImdbId(e.TvgId);
        var tmdb = e.Kind == EntryKind.Movie ? TmdbId(e.TvgId) : null;
        return new MovieItem(Titles.StableId("movie:" + e.ProviderId), e.ProviderId, title, year, imdb, tmdb,
          imdb is not null || tmdb is not null ? IdSource.Provider : IdSource.Search,
          e.Logo, Titles.Quality(e.RawTitle), Titles.Source(e.RawTitle), e.RawTitle, e.Url, Ext(e.Url), 1, e.TvgId);
      })
      .GroupBy(m => cfg.Dedupe ? m.MatchKey : m.StreamId.ToString(CultureInfo.InvariantCulture));
    foreach (var g in movieGroups)
    {
      var ordered = g.OrderBy(m => Score(m.RawTitle)).ThenBy(m => m.StreamId).ToList();
      var best = ordered[0];
      var count = ordered.Count;
      movieVariantsDropped += count - 1;
      best = best with
      {
        Variants = count,
        Logo = best.Logo ?? g.Select(m => m.Logo).FirstOrDefault(l => l is not null),
        Files = ordered.Select(m => new MediaFile(m.StreamId, m.ProviderId, m.Url, m.Ext, m.Quality, m.Source)).ToList(),
      };
      switch (Override("movie", best.MatchKey))
      {
        case { Ignored: true }:
          ignored++;
          continue;
        case { TmdbId: { } id }:
          movieOverrides++;
          best = best with { TmdbId = id, IdSource = IdSource.Override };
          break;
      }
      movies.Add(best);
    }
    movies.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));

    // ---- Series ----
    var series = new List<SeriesItem>();
    int episodeVariantsDropped = 0, seriesOverrides = 0, withoutNumber = 0;
    var numbering = new Dictionary<string, int>();
    foreach (var g in episodeDrafts.GroupBy(d => d.SeriesKey))
    {
      var drafts = g.ToList();
      var first = drafts[0];
      var seriesId = Titles.StableId("series:" + g.Key);
      // Prefer the provider's group-title over a name parsed out of a release title.
      var name = drafts.Where(d => !d.FromCatchAll).GroupBy(d => d.Entry.Group).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault()
        ?? drafts.GroupBy(d => d.ShowName).OrderByDescending(x => x.Count()).First().Key;
      var source = drafts.Any(d => d.IdSource == IdSource.Provider) ? IdSource.Provider : first.IdSource;

      foreach (var d in drafts)
        numbering[d.Parsed.Numbering.ToString()] = numbering.GetValueOrDefault(d.Parsed.Numbering.ToString()) + 1;

      // Season packs and unnumbered specials cannot be placed in a season: not served, sent for review.
      foreach (var d in drafts.Where(d => d.Parsed.Numbering is Numbering.SeasonPack or Numbering.None))
      {
        withoutNumber++;
        if (Override("episode", d.Entry.ProviderId) is { Ignored: true }) { ignored++; continue; }
        unmatched.Add(new UnmatchedRecord("episode", d.Entry.ProviderId,
          d.Parsed.Numbering == Numbering.SeasonPack ? "season_pack" : "no_episode_number",
          d.Parsed.EpisodeTitle, d.ShowYear, d.Entry.RawTitle, d.Entry.TvgId, d.Entry.Group, name, 1));
      }

      var episodes = new List<EpisodeItem>();
      var byNumber = drafts
        .Where(d => d.Parsed.Numbering is Numbering.SeasonEpisode or Numbering.Daily)
        .GroupBy(d => d.Parsed.Numbering == Numbering.Daily
          ? $"d:{d.Parsed.AirDate:yyyyMMdd}"
          : $"e:{d.Parsed.Season}:{d.Parsed.Episode}");
      foreach (var eg in byNumber)
      {
        var ordered = eg.OrderBy(d => Score(d.Entry.RawTitle)).ThenBy(d => d.Entry.ProviderId).ToList();
        var keep = cfg.Dedupe ? ordered.Take(1).ToList() : ordered;
        episodeVariantsDropped += ordered.Count - keep.Count;
        var files = ordered.Select(d => new MediaFile(
          Titles.StableId("ep:" + d.Entry.ProviderId), d.Entry.ProviderId, d.Entry.Url, Ext(d.Entry.Url),
          Titles.Quality(d.Entry.RawTitle), Titles.Source(d.Entry.RawTitle))).ToList();
        foreach (var d in keep)
        {
          var p = d.Parsed;
          var (season, episode) = p.Numbering == Numbering.Daily
            ? (p.AirDate!.Value.Year, p.AirDate.Value.Month * 100 + p.AirDate.Value.Day) // replaced from TMDb air dates when known
            : (p.Season!.Value, p.Episode!.Value);
          episodes.Add(NewEpisode(d, seriesId, season, episode) with { Files = cfg.Dedupe ? files : [files[ordered.IndexOf(d)]] });
        }
      }
      if (episodes.Count == 0)
        continue;

      var tmdbId = first.TmdbId;
      var idSource = source;
      switch (Override("series", g.Key))
      {
        case { Ignored: true }:
          ignored++;
          continue;
        case { TmdbId: { } id }:
          seriesOverrides++;
          tmdbId = id;
          idSource = IdSource.Override;
          break;
      }

      episodes.Sort((a, b) => a.Season != b.Season ? a.Season.CompareTo(b.Season) : a.Episode.CompareTo(b.Episode));
      series.Add(new SeriesItem(seriesId, g.Key, name, tmdbId, first.ImdbId, first.ShowYear, idSource,
        drafts.Select(d => d.Entry.Logo).FirstOrDefault(l => l is not null), episodes, first.Entry.TvgId, first.Entry.Group));
    }
    series.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

    var episodesById = new Dictionary<int, EpisodeItem>();
    foreach (var e in series.SelectMany(s => s.Episodes))
      episodesById.TryAdd(e.Id, e);
    var moviesById = new Dictionary<int, MovieItem>();
    foreach (var m in movies)
      moviesById.TryAdd(m.StreamId, m);
    var seriesById = new Dictionary<int, SeriesItem>();
    foreach (var s in series)
      seriesById.TryAdd(s.SeriesId, s);

    var stats = new LibraryStats(
      Entries: entries.Count,
      LowQualityDropped: lowQuality,
      IgnoredByReview: ignored,
      Movies: movies.Count,
      MovieVariantsDropped: movieVariantsDropped,
      MoviesWithImdb: movies.Count(m => m.ImdbId is not null),
      MoviesNeedingSearch: movies.Count(m => m.IdSource == IdSource.Search),
      MovieOverrides: movieOverrides,
      ReclassifiedAsMovie: reclassified,
      Series: series.Count,
      SeriesProviderId: series.Count(s => s.IdSource == IdSource.Provider),
      SeriesBorrowedId: series.Count(s => s.IdSource == IdSource.Borrowed),
      SeriesNeedingSearch: series.Count(s => s.IdSource == IdSource.Search),
      SeriesOverrides: seriesOverrides,
      Episodes: episodesById.Count,
      EpisodeVariantsDropped: episodeVariantsDropped,
      EpisodesWithoutNumber: withoutNumber,
      EpisodeNumbering: numbering,
      UnknownKind: unknown);

    return new LibrarySnapshot(now, movies, moviesById.ToFrozenDictionary(), series, seriesById.ToFrozenDictionary(),
      episodesById.ToFrozenDictionary(),
      NameSuffixes(series, new Dictionary<int, SeriesMeta>()),
      unmatched,
      stats);

    EpisodeItem NewEpisode(EpisodeDraft d, int seriesId, int season, int episode) => new(
      Titles.StableId("ep:" + d.Entry.ProviderId), seriesId, d.Parsed.Numbering, season, episode, d.Parsed.AirDate,
      d.Parsed.EpisodeTitle, Titles.Quality(d.Entry.RawTitle), Titles.Source(d.Entry.RawTitle), d.Entry.Logo, d.Entry.Url, Ext(d.Entry.Url));
  }

  /// <summary>
  /// Folds series that TMDb resolved to the same show into one: "Riverdale US" from the
  /// catch-all into the tagged "Riverdale", or two provider groups for one TMDb id. The series
  /// with the provider's own id (else the most episodes) survives and keeps its key, so its
  /// cache entry and review row are unchanged; the others' ids stay as aliases of it.
  /// </summary>
  /// <param name="resolved">TMDb metadata per series id, for the series that have any.</param>
  public static LibrarySnapshot MergeSeries(LibrarySnapshot raw, IReadOnlyDictionary<int, SeriesMeta> resolved, VodLibConfiguration cfg)
  {
    int Score(EpisodeItem e) => Titles.Rank(e.Quality, cfg.PreferredQualities) * 100 + Titles.Rank(e.Source, cfg.PreferredSources);
    var series = new List<SeriesItem>();
    var aliases = new Dictionary<int, SeriesItem>();
    var merged = 0;
    foreach (var g in raw.Series.GroupBy(s => resolved.TryGetValue(s.SeriesId, out var md) ? $"tmdb:{md.TmdbId}" : $"self:{s.SeriesId}"))
    {
      var members = g.OrderByDescending(s => s.IdSource == IdSource.Provider && s.TmdbId == resolved.GetValueOrDefault(s.SeriesId)?.TmdbId)
        .ThenByDescending(s => s.Episodes.Count).ThenBy(s => s.SeriesId).ToList();
      var primary = members[0];
      if (members.Count > 1)
      {
        merged += members.Count - 1;
        // One file per episode: numbered by (season, episode), dated by air date; best quality wins.
        var episodes = members.SelectMany((s, rank) => s.Episodes.Select(e => (e, rank)))
          .GroupBy(x => x.e.Numbering == Numbering.Daily ? $"d:{x.e.AirDate:yyyyMMdd}" : $"e:{x.e.Season}:{x.e.Episode}")
          .Select(eg => eg.OrderBy(x => Score(x.e)).ThenBy(x => x.rank).First().e with
          {
            SeriesId = primary.SeriesId,
            Files = eg.OrderBy(x => Score(x.e)).ThenBy(x => x.rank).SelectMany(x => x.e.Files).DistinctBy(f => f.Id)
              .OrderBy(f => Titles.Rank(f.Quality, cfg.PreferredQualities) * 100 + Titles.Rank(f.Source, cfg.PreferredSources)).ToList(),
          })
          .OrderBy(e => e.Season).ThenBy(e => e.Episode).ToList();
        primary = primary with { Episodes = episodes, Logo = primary.Logo ?? members.Select(s => s.Logo).FirstOrDefault(l => l is not null) };
      }
      series.Add(primary);
      foreach (var s in members)
        aliases[s.SeriesId] = primary;
    }
    series.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

    var episodesById = new Dictionary<int, EpisodeItem>();
    foreach (var e in series.SelectMany(s => s.Episodes))
      episodesById.TryAdd(e.Id, e);
    return raw with
    {
      Series = series,
      SeriesById = aliases.ToFrozenDictionary(),
      EpisodesById = episodesById.ToFrozenDictionary(),
      SeriesNameSuffix = NameSuffixes(series, resolved),
      Stats = raw.Stats with { Series = series.Count, Episodes = episodesById.Count, SeriesMergedByTmdb = merged },
    };
  }

  /// <summary>Disambiguators for series that would show the same name: the year, then year and country.</summary>
  public static FrozenDictionary<int, string> NameSuffixes(IReadOnlyList<SeriesItem> series, IReadOnlyDictionary<int, SeriesMeta> resolved)
  {
    var rows = series.Select(s =>
    {
      var md = resolved.GetValueOrDefault(s.SeriesId);
      var name = md?.Name is { Length: > 0 } n ? n : s.Name;
      int? year = md?.FirstAirDate is { Length: >= 4 } d && int.TryParse(d[..4], out var y) ? y : s.Year;
      return (s.SeriesId, Key: Titles.Key(name), Year: year, Country: md?.OriginCountry?.FirstOrDefault());
    }).ToList();
    var result = new Dictionary<int, string>();
    foreach (var byName in rows.GroupBy(r => r.Key).Where(g => g.Count() > 1))
      foreach (var byYear in byName.GroupBy(r => r.Year))
        foreach (var r in byYear)
        {
          if (r.Year is null) continue;
          result[r.SeriesId] = byYear.Count() > 1 && r.Country is { Length: > 0 } c ? $" ({r.Year}, {c})" : $" ({r.Year})";
        }
    return result.ToFrozenDictionary();
  }
}

/// <summary>Holds the current library; reloads in the background once it is older than CACHE_TTL.</summary>
public sealed class VodLibrary(VodLibConfiguration cfg, IHttpClientFactory http, UnmatchedStore store, TmdbMetadata metadata, ProviderThrottle throttle,
  ILogger<VodLibrary> logger)
{
  public const string HttpClientName = "m3u";
  readonly SemaphoreSlim gate = new(1, 1);
  LibrarySnapshot? current;
  // The snapshot as built from the lists, before series were merged on TMDb ids.
  LibrarySnapshot? built;
  Task? refreshing;

  /// <summary>Every series as built, merged or not: the warmer keeps all their cache entries fresh.</summary>
  public IReadOnlyList<SeriesItem> UnmergedSeries => Volatile.Read(ref built)?.Series ?? [];

  /// <summary>
  /// Re-merges series from cached TMDb metadata. The warmer calls this once a pass has
  /// resolved new ids, so merges show up without waiting for the next list reload.
  /// </summary>
  public async Task<LibrarySnapshot> RemergeAsync(CancellationToken ct)
  {
    if (Volatile.Read(ref built) is not { } raw) return await GetAsync(ct);
    var merged = await MergeAsync(raw, ct);
    // A reload that finished meanwhile has newer lists and its own merge: keep it.
    if (ReferenceEquals(Volatile.Read(ref built), raw))
      Volatile.Write(ref current, merged);
    return Volatile.Read(ref current)!;
  }

  async Task<LibrarySnapshot> MergeAsync(LibrarySnapshot raw, CancellationToken ct)
  {
    var resolved = new ConcurrentDictionary<int, SeriesMeta>();
    if (metadata.Enabled)
      await Parallel.ForEachAsync(raw.Series, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (s, c) =>
      {
        if (await metadata.GetSeriesAsync(s, fetch: false, c) is { } md)
          resolved[s.SeriesId] = md;
      });
    var merged = LibraryBuilder.MergeSeries(raw, resolved, cfg);
    if (merged.Stats.SeriesMergedByTmdb > 0)
      logger.LogInformation("Merged {Merged} series that share a TMDb id; {Series} remain", merged.Stats.SeriesMergedByTmdb, merged.Series.Count);
    return merged;
  }

  /// <summary>Reads the lists now (each sync pass), whatever the age of the current snapshot.</summary>
  public async Task<LibrarySnapshot> ReloadAsync(CancellationToken ct)
  {
    await gate.WaitAsync(ct);
    try
    {
      var snap = await LoadAsync(ct);
      Volatile.Write(ref current, snap);
      return snap;
    }
    finally { gate.Release(); }
  }

  public async Task<LibrarySnapshot> GetAsync(CancellationToken ct = default)
  {
    var snap = Volatile.Read(ref current);
    if (snap is not null)
    {
      if (DateTimeOffset.UtcNow - snap.LoadedAt > TimeSpan.FromSeconds(cfg.CacheTtlSeconds))
        StartBackgroundRefresh();
      return snap;
    }
    await gate.WaitAsync(ct);
    try
    {
      if (current is null)
        Volatile.Write(ref current, await LoadAsync(ct));
      return current!;
    }
    finally { gate.Release(); }
  }

  void StartBackgroundRefresh()
  {
    lock (gate)
    {
      if (refreshing is { IsCompleted: false }) return;
      refreshing = Task.Run(async () =>
      {
        try { Volatile.Write(ref current, await LoadAsync(CancellationToken.None)); }
        catch (Exception ex)
        {
          logger.LogError(ex, "Library refresh failed; keeping the previous library for another 10 minutes");
          if (current is { } old)
            Volatile.Write(ref current, old with { LoadedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(cfg.CacheTtlSeconds) + TimeSpan.FromMinutes(10) });
        }
      });
    }
  }

  async Task<LibrarySnapshot> LoadAsync(CancellationToken ct)
  {
    var urls = cfg.M3uUrl.Length > 0 ? [cfg.M3uUrl] : new[] { cfg.MovieM3uUrl, cfg.SeriesM3uUrl }.Where(u => u.Length > 0).Distinct().ToArray();
    if (urls.Length == 0)
      throw new InvalidOperationException("Set M3U_URL, or MOVIE_M3U_URL and SERIES_M3U_URL");

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var client = http.CreateClient(HttpClientName);
    var entries = new List<M3uEntry>();
    var seenUrls = new HashSet<string>();
    for (var i = 0; i < urls.Length; i++)
    {
      // The lists come from the same provider as the streams: a pause it asked for covers them too.
      await throttle.WaitAsync(ct);
      using var res = await client.GetAsync(urls[i], HttpCompletionOption.ResponseHeadersRead, ct);
      await throttle.NoteAsync(res, ct);
      res.EnsureSuccessStatusCode();
      await using var stream = await res.Content.ReadAsStreamAsync(ct);
      var before = entries.Count;
      await foreach (var e in M3u.ReadAsync(stream, ct))
        if (seenUrls.Add(e.Url)) entries.Add(e);
      // Never log the URL itself: it carries the provider credentials.
      logger.LogInformation("Read {Count} entries from list {Index} of {Total}", entries.Count - before, i + 1, urls.Length);
    }
    var overrides = await store.LoadOverridesAsync(ct);
    var snap = LibraryBuilder.Build(entries, cfg, DateTimeOffset.UtcNow, overrides);
    Volatile.Write(ref built, snap);
    snap = await MergeAsync(snap, ct);
    logger.LogInformation("Library built in {Elapsed}: {@Stats}", sw.Elapsed, snap.Stats);
    return snap;
  }
}

// ============================================
// TMDB METADATA (slim, cached)
// ============================================

public sealed record GenreRef(int Id, string Name);

public sealed record MovieMeta(
  int TmdbId, string? ImdbId, string Title, string? OriginalTitle, string? ReleaseDate, string? Overview,
  string? PosterPath, string? BackdropPath, IReadOnlyList<GenreRef> Genres, double Rating, int? Runtime,
  string Cast, string Director, string Country, string Certification, string Trailer);

public sealed record SeasonRef(int Number, int Id, string Name, string? AirDate, int EpisodeCount, string? Overview, string? PosterPath);

public sealed record SeriesMeta(
  int TmdbId, string Name, string? OriginalName, string? FirstAirDate, string? Overview,
  string? PosterPath, string? BackdropPath, IReadOnlyList<GenreRef> Genres, double Rating, int? EpisodeRuntime,
  string Cast, string Creators, string Certification, string Trailer, IReadOnlyList<SeasonRef> Seasons,
  IReadOnlyList<string>? OriginCountry = null);

public sealed record EpisodeMeta(int Season, int Episode, string Name, string? Overview, string? AirDate, string? StillPath, int? Runtime, double Rating);

public sealed record SeasonMeta(int Number, IReadOnlyList<EpisodeMeta> Episodes);

/// <summary>Wraps cache values so a "TMDb has nothing" answer can be cached too.</summary>
/// <param name="Logic">The matching logic that produced a miss (see TmdbMetadata.MatchLogic); 0 = before versioning.</param>
public sealed record Cached<T>(T? Value, int Logic = 0) where T : class;

public sealed class TmdbMetadata(TMDbClient client, IFusionCache cache, VodLibConfiguration cfg, ILogger<TmdbMetadata> logger)
{
  const string V = "v2"; // bump when the cached record shapes change
  static readonly TimeSpan MissTtl = TimeSpan.FromDays(1);
  readonly SemaphoreSlim throttle = new(cfg.TmdbConcurrency);
  long hits, misses, fetched, failures;
  // Keys TMDb has answered "no match" for (from the cache or a fetch). Unknown keys are absent,
  // so nothing is hidden before a lookup has actually happened.
  readonly ConcurrentDictionary<string, byte> missing = new();

  public bool Enabled => cfg.TmdbApiKey.Length > 0;

  public object Stats() => new { enabled = Enabled, hits, misses, fetched, failures, knownMissing = missing.Count };

  static string MovieKey(MovieItem m) => $"{V}:movie:{m.MetaKey}";
  static string SeriesKey(SeriesItem s) => $"{V}:tv:{s.MetaKey}";

  /// <summary>True once TMDb has said it has no match; such titles are not served.</summary>
  public bool IsMissing(MovieItem m) => missing.ContainsKey(MovieKey(m));
  public bool IsMissing(SeriesItem s) => missing.ContainsKey(SeriesKey(s));

  public Task<MovieMeta?> GetMovieAsync(MovieItem m, bool fetch, CancellationToken ct) =>
    GetAsync(MovieKey(m), fetch, TimeSpan.FromDays(7), c => FetchMovieAsync(m, c), ct);

  public Task<SeriesMeta?> GetSeriesAsync(SeriesItem s, bool fetch, CancellationToken ct) =>
    GetAsync(SeriesKey(s), fetch, TimeSpan.FromDays(1), c => FetchSeriesAsync(s, c), ct);

  void Track(string key, object? value)
  {
    if (value is null) missing.TryAdd(key, 0);
    else missing.TryRemove(key, out _);
  }

  public Task<SeasonMeta?> GetSeasonAsync(int tvId, int season, bool fetch, CancellationToken ct) =>
    GetAsync($"{V}:tv:tmdb:{tvId}:s{season}", fetch, TimeSpan.FromDays(1), c => FetchSeasonAsync(tvId, season, c), ct);

  /// <summary>
  /// Bump when a change to the lookup or search could now find something TMDb was asked
  /// for before: misses cached by older logic are retried on the next warm-up pass instead
  /// of waiting out their TTL. (2: country markers, year in the name, dead-id fallback, TV-filed movies;
  /// 3: "&" and apostrophes put back.)
  /// </summary>
  const int MatchLogic = 3;

  /// <summary>
  /// One lookup, searches and retries included. Without it a single TMDb call that never
  /// returns stalls the whole warm-up pass (seen 2026-12-21: 2 of 3,971 series hung for 45+ min).
  /// </summary>
  static readonly TimeSpan LookupTimeout = TimeSpan.FromMinutes(3);

  /// <summary>
  /// A cached entry the warmer should refetch: a miss from older matching logic, or a TV
  /// record from before OriginCountry was stored (needed to tell same-name, same-year shows apart).
  /// Readers that do not fetch still use it.
  /// </summary>
  static bool IsStale<T>(Cached<T> c) where T : class =>
    c.Value is null ? c.Logic < MatchLogic : c.Value is SeriesMeta { OriginCountry: null };

  async Task<T?> GetAsync<T>(string key, bool fetch, TimeSpan ttl, Func<CancellationToken, Task<T?>> factory, CancellationToken ct) where T : class
  {
    if (!Enabled) return null;
    try
    {
      if (await cache.TryGetAsync<Cached<T>>(key, token: ct) is { HasValue: true } hit && !( fetch && IsStale(hit.Value) ))
      {
        Interlocked.Increment(ref hits);
        Track(key, hit.Value.Value);
        return hit.Value.Value;
      }
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogDebug(ex, "Unreadable cache entry {Key}; refetching", key);
    }
    Interlocked.Increment(ref misses);
    if (!fetch) return null;

    using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
    lookup.CancelAfter(LookupTimeout);
    try
    {
      // WaitAsync as well as the token: a call that ignores cancellation still cannot hold up the pass.
      var value = await factory(lookup.Token).WaitAsync(LookupTimeout, ct);
      Interlocked.Increment(ref fetched);
      Track(key, value);
      await cache.SetAsync(key, new Cached<T>(value, MatchLogic), value is null ? MissTtl : ttl, token: ct);
      return value;
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
      // Rate limits, network errors and timeouts are not cached, so the next pass retries.
      Interlocked.Increment(ref failures);
      logger.LogWarning("TMDb lookup {Key} failed: {Error}", key, ex.Message);
      return null;
    }
  }

  async Task<TResult> Call<TResult>(Func<Task<TResult>> call, CancellationToken ct)
  {
    await throttle.WaitAsync(ct);
    try { return await call(); }
    finally { throttle.Release(); }
  }

  // ---- movies ----

  async Task<MovieMeta?> FetchMovieAsync(MovieItem m, CancellationToken ct)
  {
    const MovieMethods methods = MovieMethods.Credits | MovieMethods.Videos | MovieMethods.ReleaseDates;
    Movie? movie = null;
    if (m.IdSource == IdSource.Override && m.TmdbId is { } overridden)
      movie = await Call(() => client.GetMovieAsync(overridden, methods, ct), ct);
    else if (m.ImdbId is { } imdb)
      movie = await Call(() => client.GetMovieAsync(imdb, methods, ct), ct);
    else if (m.TmdbId is { } tmdb)
      movie = await Call(() => client.GetMovieAsync(tmdb, methods, ct), ct);
    if (movie is null && await SearchMovieIdAsync(m.Title, m.Year, ct) is { } found)
      movie = await Call(() => client.GetMovieAsync(found, methods, ct), ct);
    if (movie is not null) return ToMeta(movie);
    // Award shows and specials: TMDb files many IMDb "movies" as a TV show or a single episode.
    return m.ImdbId is { } id && m.IdSource != IdSource.Override ? await FindTvAsMovieAsync(id, m, ct) : null;
  }

  async Task<MovieMeta?> FindTvAsMovieAsync(string imdb, MovieItem m, CancellationToken ct)
  {
    var found = await Call(() => client.FindAsync(FindExternalSource.Imdb, imdb, ct), ct);
    if (found?.TvEpisode?.FirstOrDefault() is { } ep)
    {
      var show = await Call(() => client.GetTvShowAsync(ep.ShowId, cancellationToken: ct), ct);
      // TmdbId 0: the id is a TV show's, and a client would look it up as a movie.
      return new MovieMeta(0, imdb, string.IsNullOrEmpty(ep.Name) ? m.Title : ep.Name, show?.Name, Date(ep.AirDate),
        string.IsNullOrEmpty(ep.Overview) ? show?.Overview : ep.Overview, show?.PosterPath, ep.StillPath ?? show?.BackdropPath,
        [], ep.VoteAverage, ep.Runtime,
        "", "", show?.OriginCountry?.FirstOrDefault() ?? "", "", "");
    }
    if (found?.TvResults?.FirstOrDefault() is { } tv)
      return new MovieMeta(0, imdb, tv.Name ?? m.Title, tv.OriginalName, Date(tv.FirstAirDate), tv.Overview, tv.PosterPath, tv.BackdropPath,
        [], tv.VoteAverage, null, "", "", tv.OriginCountry?.FirstOrDefault() ?? "", "", "");
    return null;
  }

  async Task<int?> SearchMovieIdAsync(string title, int? year, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(title)) return null;
    var key = Titles.Key(title);
    var results = ( await Call(() => client.SearchMovieAsync(title, year: year ?? 0, cancellationToken: ct), ct) )?.Results ?? [];
    if (results.Count == 0 && year is not null)
      results = ( await Call(() => client.SearchMovieAsync(title, cancellationToken: ct), ct) )?.Results ?? [];
    bool YearOk(DateTime? d) => year is null || d is null || Math.Abs(d.Value.Year - year.Value) <= 1;
    bool Exact(TMDbLib.Objects.Search.SearchMovie r) => YearOk(r.ReleaseDate) && ( Titles.Key(r.Title ?? "") == key || Titles.Key(r.OriginalTitle ?? "") == key );
    if (results.FirstOrDefault(Exact) is { } exact) return exact.Id;
    // Punctuation put back ("&", apostrophes): only an exact match counts from these.
    foreach (var v in Titles.PunctuationVariants(title))
      if (( await Call(() => client.SearchMovieAsync(v, cancellationToken: ct), ct) )?.Results?.FirstOrDefault(Exact) is { } found)
        return found.Id;
    return results.FirstOrDefault(r => year is not null && YearOk(r.ReleaseDate))?.Id;
  }

  static MovieMeta ToMeta(Movie m) => new(
    m.Id, m.ImdbId, m.Title ?? "", m.OriginalTitle, Date(m.ReleaseDate), m.Overview, m.PosterPath, m.BackdropPath,
    m.Genres?.Select(g => new GenreRef(g.Id, g.Name ?? "")).ToList() ?? [], m.VoteAverage, m.Runtime,
    string.Join(", ", m.Credits?.Cast?.OrderBy(c => c.Order).Take(12).Select(c => c.Name) ?? []),
    string.Join(", ", m.Credits?.Crew?.Where(c => c.Job == "Director").Select(c => c.Name) ?? []),
    m.ProductionCountries?.FirstOrDefault()?.Name ?? "",
    m.ReleaseDates?.Results?.FirstOrDefault(r => r.Iso_3166_1 == "US")?.ReleaseDates?
      .Select(r => r.Certification).FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? "",
    Trailer(m.Videos?.Results));

  /// <summary>The franchise TMDb puts a movie in; Ok false when it could not be asked. Not cached here: the caller stores it.</summary>
  public async Task<(bool Ok, FilmCollection? Collection)> GetCollectionAsync(int tmdbId, CancellationToken ct)
  {
    try
    {
      var movie = await Call(() => client.GetMovieAsync(tmdbId, cancellationToken: ct), ct).WaitAsync(LookupTimeout, ct);
      return (true, movie?.BelongsToCollection is { } c && !string.IsNullOrWhiteSpace(c.Name) ? new FilmCollection(c.Id, c.Name) : null);
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
      Interlocked.Increment(ref failures);
      logger.LogWarning("TMDb collection lookup of movie {Id} failed: {Error}", tmdbId, ex.Message);
      return (false, null);
    }
  }

  // ---- series ----

  async Task<SeriesMeta?> FetchSeriesAsync(SeriesItem s, CancellationToken ct)
  {
    const TvShowMethods methods = TvShowMethods.Credits | TvShowMethods.Videos | TvShowMethods.ContentRatings;
    var id = s.TmdbId;
    if (id is null && s.ImdbId is { } imdb)
      id = ( await Call(() => client.FindAsync(FindExternalSource.Imdb, imdb, ct), ct) )?.TvResults?.FirstOrDefault()?.Id;
    TvShow? tv = null;
    if (id is { } known)
      tv = await Call(() => client.GetTvShowAsync(known, methods, cancellationToken: ct), ct);
    // No id, or the provider's id is not on TMDb: search by name. After a dead id only an
    // exact name match is taken, since the provider's name is often a one-off ("… 2007 Highlights").
    if (tv is null && s.IdSource != IdSource.Override && await SearchSeriesIdAsync(s.Name, s.Year, strict: id is not null, ct) is { } found)
      tv = await Call(() => client.GetTvShowAsync(found, methods, cancellationToken: ct), ct);
    return tv is null ? null : ToMeta(tv);
  }

  /// <summary>
  /// Finds a TV show by name. Tries, in order: the name as given; without a country marker
  /// ("Riverdale US"); with the parsed year put back ("Sealab 2021"); and without the year
  /// filter (a year off by one). An exact name match wins, the marked country breaking ties;
  /// otherwise, unless strict, the first result of the first query that returned any.
  /// </summary>
  async Task<int?> SearchSeriesIdAsync(string name, int? year, bool strict, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(name)) return null;
    var (baseName, country) = Titles.SplitCountry(name);
    var keys = new HashSet<string> { Titles.Key(name), Titles.Key(baseName) };
    var queries = new List<(string Query, int? Year, bool NearYear)> { (name, year, false) };
    if (country is not null) queries.Add((baseName, year, false));
    if (year is { } y)
    {
      queries.Add(($"{name} {y}", null, false));
      queries.Add((name, null, true));
      if (country is not null) queries.Add((baseName, null, true));
    }
    foreach (var v in Titles.PunctuationVariants(baseName))
      queries.Add((v, null, year is not null));

    TMDbLib.Objects.Search.SearchTv? fallback = null;
    foreach (var (query, qYear, nearYear) in queries)
    {
      var results = ( await Call(() => client.SearchTvShowAsync(query, firstAirDateYear: qYear ?? 0, cancellationToken: ct), ct) )?.Results ?? [];
      if (nearYear)
        results = results.Where(r => r.FirstAirDate is null || Math.Abs(r.FirstAirDate.Value.Year - year!.Value) <= 1).ToList();
      if (results.Count == 0) continue;
      bool InCountry(TMDbLib.Objects.Search.SearchTv r) => country is not null && r.OriginCountry?.Contains(country) == true;
      var exact = results.Where(r => keys.Contains(Titles.Key(r.Name ?? "")) || keys.Contains(Titles.Key(r.OriginalName ?? ""))).ToList();
      if (exact.Count > 0)
        return ( exact.FirstOrDefault(InCountry) ?? exact[0] ).Id;
      fallback ??= results.FirstOrDefault(InCountry) ?? results[0];
    }
    return strict ? null : fallback?.Id;
  }

  static SeriesMeta ToMeta(TvShow t) => new(
    t.Id, t.Name ?? "", t.OriginalName, Date(t.FirstAirDate), t.Overview, t.PosterPath, t.BackdropPath,
    t.Genres?.Select(g => new GenreRef(g.Id, g.Name ?? "")).ToList() ?? [], t.VoteAverage, t.EpisodeRunTime?.FirstOrDefault(),
    string.Join(", ", t.Credits?.Cast?.OrderBy(c => c.Order).Take(12).Select(c => c.Name) ?? []),
    string.Join(", ", t.CreatedBy?.Select(c => c.Name) ?? []),
    t.ContentRatings?.Results?.FirstOrDefault(r => r.Iso_3166_1 == "US")?.Rating ?? "",
    Trailer(t.Videos?.Results),
    t.Seasons?.Select(s => new SeasonRef(s.SeasonNumber, s.Id, s.Name ?? $"Season {s.SeasonNumber}", Date(s.AirDate), s.EpisodeCount, s.Overview, s.PosterPath)).ToList() ?? [],
    t.OriginCountry?.ToList() ?? []);

  async Task<SeasonMeta?> FetchSeasonAsync(int tvId, int season, CancellationToken ct)
  {
    var s = await Call(() => client.GetTvSeasonAsync(tvId, season, cancellationToken: ct), ct);
    if (s is null) return null;
    return new SeasonMeta(season, s.Episodes?.Select(e => new EpisodeMeta(
      e.SeasonNumber, e.EpisodeNumber, e.Name ?? "", e.Overview, Date(e.AirDate), e.StillPath, e.Runtime, e.VoteAverage)).ToList() ?? []);
  }

  static string? Date(DateTime? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

  static string Trailer(IEnumerable<TMDbLib.Objects.General.Video>? videos) =>
    videos?.Where(v => v.Site == "YouTube").OrderByDescending(v => v.Type == "Trailer").Select(v => v.Key).FirstOrDefault() ?? "";
}

/// <summary>
/// The review queue in Postgres. One row per thing vodlib leaves out of the library:
///   kind       movie | series | episode
///   match_key  movie: IMDb id or "titlekey:year"; series: "tmdb:N" / "imdb:tt…" / "name:key:year";
///              episode: the provider's file id
///   reason     no_episode_number | season_pack | tmdb_search_no_match | tmdb_id_not_found | override_not_found
/// A row whose item is matched (or gone) on a later pass gets resolved_at, and is purged 30 days after.
/// Reviewers write only override_tmdb_id, ignored and note; vodlib owns every other column.
/// </summary>
public sealed class UnmatchedStore(VodLibConfiguration cfg, ILogger<UnmatchedStore> logger)
{
  bool Enabled => cfg.PostgresConnectionString.Length > 0;

  /// <summary>The last list written, for /unmatched.</summary>
  public IReadOnlyList<UnmatchedRecord> Last { get; private set; } = [];

  const string Schema = """
    create table if not exists vod_unmatched (
      kind             text        not null check (kind in ('movie', 'series', 'episode')),
      match_key        text        not null,
      reason           text        not null,
      title            text        not null,
      year             int,
      raw_title        text        not null,
      tvg_id           text        not null default '',
      group_title      text        not null default '',
      series_name      text,
      files            int         not null default 1,
      first_seen       timestamptz not null default now(),
      last_seen        timestamptz not null default now(),
      resolved_at      timestamptz,
      -- reviewer columns: vodlib reads these and never writes them
      override_tmdb_id int,
      ignored          boolean     not null default false,
      note             text,
      primary key (kind, match_key)
    );
    create index if not exists vod_unmatched_open on vod_unmatched (kind, reason) where resolved_at is null and not ignored;
    comment on table vod_unmatched is 'VOD titles vodlib leaves out of the library. Set override_tmdb_id (TMDb movie or TV id) to match a row on the next load, or ignored=true to stop reporting it.';
    """;

  public async Task EnsureSchemaAsync(CancellationToken ct)
  {
    if (!Enabled)
    {
      logger.LogWarning("POSTGRES_HOST is not set; unmatched titles are only visible at /unmatched");
      return;
    }
    try
    {
      await using var conn = await OpenAsync(ct);
      await using var cmd = new Npgsql.NpgsqlCommand(Schema, conn);
      await cmd.ExecuteNonQueryAsync(ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogError(ex, "Could not create vod_unmatched");
    }
  }

  public async Task<IReadOnlyDictionary<(string Kind, string MatchKey), UnmatchedOverride>> LoadOverridesAsync(CancellationToken ct)
  {
    var result = new Dictionary<(string, string), UnmatchedOverride>();
    if (!Enabled) return result;
    try
    {
      await using var conn = await OpenAsync(ct);
      await using var cmd = new Npgsql.NpgsqlCommand(
        "select kind, match_key, override_tmdb_id, ignored from vod_unmatched where override_tmdb_id is not null or ignored", conn);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        result[(reader.GetString(0), reader.GetString(1))] = new UnmatchedOverride(reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetBoolean(3));
      logger.LogInformation("Loaded {Count} review decisions from vod_unmatched", result.Count);
    }
    catch (Npgsql.PostgresException ex) when (ex.SqlState == "42P01")
    {
      // Table not created yet (first start): no decisions.
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogError(ex, "Could not read review decisions; loading without them");
    }
    return result;
  }

  public async Task SyncAsync(IReadOnlyList<UnmatchedRecord> records, CancellationToken ct)
  {
    Last = records;
    logger.LogInformation("Unmatched: {Count} ({Breakdown})", records.Count,
      string.Join(", ", records.GroupBy(r => $"{r.Kind}/{r.Reason}").Select(g => $"{g.Key}={g.Count()}")));
    if (!Enabled) return;

    await using var conn = await OpenAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    await using (var create = new Npgsql.NpgsqlCommand(
      "create temp table incoming (like vod_unmatched including defaults) on commit drop", conn, tx))
      await create.ExecuteNonQueryAsync(ct);

    await using (var copy = await conn.BeginBinaryImportAsync(
      "copy incoming (kind, match_key, reason, title, year, raw_title, tvg_id, group_title, series_name, files) from stdin (format binary)", ct))
    {
      foreach (var r in records.DistinctBy(r => (r.Kind, r.MatchKey)))
      {
        await copy.StartRowAsync(ct);
        await copy.WriteAsync(r.Kind, ct);
        await copy.WriteAsync(r.MatchKey, ct);
        await copy.WriteAsync(r.Reason, ct);
        await copy.WriteAsync(r.Title, ct);
        if (r.Year is { } y) await copy.WriteAsync(y, NpgsqlTypes.NpgsqlDbType.Integer, ct); else await copy.WriteNullAsync(ct);
        await copy.WriteAsync(r.RawTitle, ct);
        await copy.WriteAsync(r.TvgId, ct);
        await copy.WriteAsync(r.GroupTitle, ct);
        if (r.SeriesName is { } sn) await copy.WriteAsync(sn, ct); else await copy.WriteNullAsync(ct);
        await copy.WriteAsync(r.Files, NpgsqlTypes.NpgsqlDbType.Integer, ct);
      }
      await copy.CompleteAsync(ct);
    }

    await using (var merge = new Npgsql.NpgsqlCommand("""
      insert into vod_unmatched as u (kind, match_key, reason, title, year, raw_title, tvg_id, group_title, series_name, files)
      select kind, match_key, reason, title, year, raw_title, tvg_id, group_title, series_name, files from incoming
      on conflict (kind, match_key) do update set
        reason = excluded.reason, title = excluded.title, year = excluded.year, raw_title = excluded.raw_title,
        tvg_id = excluded.tvg_id, group_title = excluded.group_title, series_name = excluded.series_name,
        files = excluded.files, last_seen = now(), resolved_at = null;

      update vod_unmatched u set resolved_at = now()
       where resolved_at is null
         and not exists (select 1 from incoming i where i.kind = u.kind and i.match_key = u.match_key);

      delete from vod_unmatched
       where resolved_at < now() - interval '30 days' and override_tmdb_id is null and not ignored;
      """, conn, tx))
      await merge.ExecuteNonQueryAsync(ct);

    await tx.CommitAsync(ct);
  }

  async Task<Npgsql.NpgsqlConnection> OpenAsync(CancellationToken ct)
  {
    var conn = new Npgsql.NpgsqlConnection(cfg.PostgresConnectionString);
    await conn.OpenAsync(ct);
    return conn;
  }
}

// ============================================
// EPISODE NUMBERING (xcproxy's get_series_info, without the Xtream shapes)
// ============================================

public sealed record ResolvedEpisode(EpisodeItem Item, int Season, int Episode, EpisodeMeta? Meta);

public static class EpisodeResolver
{
  /// <summary>
  /// Final numbering for a series: numbered episodes keep theirs; dated ones take TMDb's
  /// season/episode by air date (±1 day, a neighbour named after the file's guest first), and a
  /// dated copy of an episode that also has a numbered file is dropped.
  /// </summary>
  public static async Task<IReadOnlyList<ResolvedEpisode>> ResolveAsync(
    SeriesItem s, SeriesMeta? md, TmdbMetadata metadata, int concurrency, CancellationToken ct)
  {
    // TMDb seasons we will need: every numbered season, plus the seasons that could hold a dated episode.
    var seasonMeta = new ConcurrentDictionary<int, SeasonMeta>();
    if (md is not null)
    {
      var wanted = s.Episodes.Where(e => e.Numbering == Numbering.SeasonEpisode).Select(e => e.Season).ToHashSet();
      foreach (var d in s.Episodes.Where(e => e.Numbering == Numbering.Daily && e.AirDate is not null).Select(e => e.AirDate!.Value).Distinct())
        foreach (var sn in CandidateSeasons(md, d.AddDays(1)))
          wanted.Add(sn);
      wanted.IntersectWith(md.Seasons.Select(x => x.Number));
      await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (sn, c) =>
      {
        if (await metadata.GetSeasonAsync(md.TmdbId, sn, fetch: true, c) is { } sm)
          seasonMeta[sn] = sm;
      });
    }
    var byAirDate = seasonMeta.Values.SelectMany(x => x.Episodes)
      .Where(e => e.AirDate is not null)
      .GroupBy(e => e.AirDate!)
      .ToDictionary(g => g.Key, g => g.First());

    var resolved = new List<ResolvedEpisode>();
    var taken = new HashSet<(int, int)>();
    foreach (var e in s.Episodes.Where(e => e.Numbering != Numbering.Daily))
    {
      var em = seasonMeta.GetValueOrDefault(e.Season)?.Episodes.FirstOrDefault(x => x.Episode == e.Episode);
      resolved.Add(new(e, e.Season, e.Episode, em));
      taken.Add((e.Season, e.Episode));
    }
    // Exact dates are placed first, so a neighbour never takes an episode that has its own file.
    var unplaced = new List<EpisodeItem>();
    foreach (var e in s.Episodes.Where(e => e.Numbering == Numbering.Daily && e.AirDate is not null))
    {
      if (byAirDate.TryGetValue(AirDate(e.AirDate!.Value), out var em))
      {
        if (taken.Add((em.Season, em.Episode))) resolved.Add(new(e, em.Season, em.Episode, em));
      }
      else unplaced.Add(e);
    }
    foreach (var e in unplaced)
    {
      var neighbours = new[] { -1, 1 }.Select(off => byAirDate.GetValueOrDefault(AirDate(e.AirDate!.Value.AddDays(off))))
        .OfType<EpisodeMeta>().ToList();
      // The file's title is usually the first guest ("Beanie Feldstein"); TMDb's name lists them all.
      var named = neighbours.Where(m => NamesGuest(m, e.Title)).ToList();
      if (named.FirstOrDefault(m => !taken.Contains((m.Season, m.Episode))) is { } free && taken.Add((free.Season, free.Episode)))
        resolved.Add(new(e, free.Season, free.Episode, free));
      else if (named.Count > 0)
        continue; // that episode already has a numbered file: this is a duplicate copy
      else if (neighbours.FirstOrDefault(m => !taken.Contains((m.Season, m.Episode))) is { } near && taken.Add((near.Season, near.Episode)))
        resolved.Add(new(e, near.Season, near.Episode, near));
      else if (taken.Add((e.Season, e.Episode)))
        resolved.Add(new(e, e.Season, e.Episode, null));
    }
    foreach (var e in s.Episodes.Where(e => e.Numbering == Numbering.Daily && e.AirDate is null))
      if (taken.Add((e.Season, e.Episode)))
        resolved.Add(new(e, e.Season, e.Episode, null));

    return resolved.OrderBy(r => r.Season).ThenBy(r => r.Episode).ToList();
  }

  static bool NamesGuest(EpisodeMeta m, string title)
  {
    var guest = Titles.Key(title);
    return guest.Length >= 4 && Titles.Key(m.Name).Contains(guest, StringComparison.Ordinal);
  }

  static string AirDate(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

  static IEnumerable<int> CandidateSeasons(SeriesMeta md, DateOnly date)
  {
    var d = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    // The season that started most recently before the date, and the one before it (late-season overlap).
    return md.Seasons.Where(x => x.Number > 0 && x.AirDate is not null && string.CompareOrdinal(x.AirDate, d) <= 0)
      .OrderByDescending(x => x.AirDate).Take(2).Select(x => x.Number);
  }
}

// ============================================
// PLANNING: library + metadata -> desired files (no I/O)
// ============================================

/// <summary>The catalog after TMDb: what the planner needs, gathered by one sync pass.</summary>
/// <param name="Episodes">Resolved episodes per series id; null when resolving failed this pass.</param>
public sealed record CatalogView(
  LibrarySnapshot Library,
  IReadOnlyDictionary<int, MovieMeta> MovieMeta,
  IReadOnlyDictionary<int, SeriesMeta> SeriesMeta,
  IReadOnlyDictionary<int, IReadOnlyList<ResolvedEpisode>?> Episodes,
  Func<MovieItem, bool> MovieMissing,
  Func<SeriesItem, bool> SeriesMissing);

/// <summary>active: on disk as planned. pending: TMDb not asked yet (or failed). failed: episodes unresolved.</summary>
public sealed record PlannedItem(string ItemKey, string Kind, string Folder, string Title, int? Year, int? TmdbId, string Status, int Files);

/// <param name="Identity">
/// For an .nfo: what Jellyfin identifies the item by (title, year, ids, season/episode, air date).
/// The file is rewritten only when this changes, not when TMDb's rating, plot or cast drift.
/// Null for a .strm, which is rewritten whenever its content (the provider URL) changes.
/// </param>
public sealed record PlannedFile(string ItemKey, string Content, string? Identity = null);

public sealed record PlanStats(
  int Movies, int MovieVersions, int MoviesPending, int MoviesUnmatched,
  int Series, int SeriesPending, int SeriesFailed, int SeriesUnmatched, int Episodes, int EpisodeVersions)
{
  /// <summary>Titles of the lists that vod_exclude keeps out.</summary>
  public int MoviesExcluded { get; init; }
  public int SeriesExcluded { get; init; }
}

/// <summary>The titles vod_exclude names: whole movies and whole shows, by TMDb id.</summary>
public sealed partial record Exclusions(IReadOnlySet<int> Movies, IReadOnlySet<int> Series)
{
  public static readonly Exclusions None = new(FrozenSet<int>.Empty, FrozenSet<int>.Empty);

  public bool Movie(int? tmdbId) => tmdbId is { } t && Movies.Contains(t);
  public bool Show(int? tmdbId) => tmdbId is { } t && Series.Contains(t);

  /// <summary>Whether an item folder ("movies/Title (Year) [tmdbid-603]") is an excluded title's, going by its tag.</summary>
  public bool Folder(string folder, string moviesFolder, string seriesFolder)
  {
    var parts = folder.Split('/');
    if (parts.Length != 2 || Tag().Match(parts[1]) is not { Success: true } m || !int.TryParse(m.Groups[1].Value, out var id)) return false;
    return parts[0] == moviesFolder ? Movies.Contains(id) : parts[0] == seriesFolder && Series.Contains(id);
  }

  [GeneratedRegex(@"\[tmdbid-(\d+)\]$")]
  private static partial Regex Tag();
}

/// <param name="Files">Relative path ('/' separators) -> file.</param>
/// <param name="KeepFolders">Relative folders whose files stay as they are this pass.</param>
public sealed record LibraryPlan(
  IReadOnlyDictionary<string, PlannedFile> Files,
  IReadOnlySet<string> KeepFolders,
  IReadOnlyList<PlannedItem> Items,
  PlanStats Stats)
{
  public Exclusions Excluded { get; init; } = Exclusions.None;
  /// <summary>Item folders of excluded titles: their deletes are not held back.</summary>
  public IReadOnlySet<string> ExcludedFolders { get; init; } = FrozenSet<string>.Empty;
  /// <summary>The stream ids and series ids left out of the catalog.</summary>
  public IReadOnlySet<int> ExcludedMovieIds { get; init; } = FrozenSet<int>.Empty;
  public IReadOnlySet<int> ExcludedSeriesIds { get; init; } = FrozenSet<int>.Empty;
}

public static class LibraryPlanner
{
  /// <param name="isDead">A stream the checks have found dead (DeadConfirmations in a row): a movie
  /// gets its next variant instead. Null: none known.</param>
  public static LibraryPlan Plan(VodLibConfiguration cfg, CatalogView catalog, IReadOnlyDictionary<string, string> previousFolders,
    Func<string, bool>? isDead = null, Exclusions? excluded = null)
  {
    isDead ??= _ => false;
    excluded ??= Exclusions.None;
    var excludedFolders = new HashSet<string>(StringComparer.Ordinal);
    var excludedMovieIds = new HashSet<int>();
    var excludedSeriesIds = new HashSet<int>();
    var excludedMovies = new HashSet<int>();
    var excludedShows = new HashSet<int>();
    var files = new Dictionary<string, PlannedFile>(StringComparer.Ordinal);
    var keep = new HashSet<string>(StringComparer.Ordinal);
    var items = new List<PlannedItem>();
    var takenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    int Score(MovieItem m) => Titles.Rank(m.Quality, cfg.PreferredQualities) * 100 + Titles.Rank(m.Source, cfg.PreferredSources);

    // ---- movies: catalog entries that TMDb resolves to one movie share its folder, as versions ----
    int moviePending = 0, movieUnmatched = 0, movieCount = 0, movieVersions = 0;
    var movieFolders = new List<(string Folder, string Name, string Title, int? Year, int? Tmdb, MovieMeta Meta, List<MovieItem> Items)>();
    var byFolder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (var m in catalog.Library.Movies.OrderBy(Score).ThenBy(m => m.StreamId))
    {
      var key = "movie:" + m.MatchKey;
      var found = catalog.MovieMeta.GetValueOrDefault(m.StreamId);
      // The id the catalog carries, so the one a user looks up.
      var id = found is { TmdbId: > 0 } ? found.TmdbId : m.TmdbId;
      var before = previousFolders.GetValueOrDefault(key);
      if (excluded.Movie(id) || (found is null && before is not null && excluded.Folder(before, cfg.MoviesFolder, cfg.SeriesFolder)))
      {
        excludedMovieIds.Add(m.StreamId);
        excludedMovies.Add(id ?? m.StreamId);
        if (before is { Length: > 0 }) excludedFolders.Add(before);
        if (found is not null)
        {
          var t = Clean(found.Title.Length > 0 ? found.Title : m.Title);
          excludedFolders.Add($"{cfg.MoviesFolder}/{FolderName(t, YearOf(found.ReleaseDate) ?? m.Year, found.TmdbId > 0 ? found.TmdbId : null)}");
        }
        continue;
      }
      if (catalog.MovieMissing(m)) { movieUnmatched++; continue; }
      if (found is not { } md)
      {
        moviePending++;
        Pending(key, "movie", m.Title, m.Year);
        continue;
      }
      var title = Clean(md.Title.Length > 0 ? md.Title : m.Title);
      var year = YearOf(md.ReleaseDate) ?? m.Year;
      int? tmdb = md.TmdbId > 0 ? md.TmdbId : null; // 0: an IMDb "movie" TMDb files as TV
      var name = FolderName(title, year, tmdb);
      var folder = $"{cfg.MoviesFolder}/{name}";
      if (byFolder.TryGetValue(folder, out var at)) { movieFolders[at].Items.Add(m); continue; }
      if (!takenFolders.Add(folder)) continue; // kept for a pending title
      byFolder[folder] = movieFolders.Count;
      movieFolders.Add((folder, name, title, year, tmdb, md, [m]));
    }
    foreach (var (folder, name, title, year, tmdb, md, group) in movieFolders)
    {
      var key = "movie:" + group[0].MatchKey;
      var nfo = Nfo.Movie(md, group[0], title, year);
      var nfoIdentity = Nfo.MovieIdentity(md, group[0], title, year);
      var (label, file) = BestLive(cfg, group.SelectMany(m => m.Files), isDead);
      // Still " - <label>": the name it had as a version, so the item keeps its Jellyfin id.
      files[$"{folder}/{name} - {label}.strm"] = new(key, StrmContent(file));
      files[$"{folder}/{name} - {label}.nfo"] = new(key, nfo, nfoIdentity);
      const int count = 1;
      movieCount++;
      movieVersions += count;
      foreach (var m in group)
        items.Add(new PlannedItem("movie:" + m.MatchKey, "movie", folder, title, year, tmdb, "active", m == group[0] ? count * 2 : 0));
    }

    // ---- series ----
    int seriesPending = 0, seriesFailed = 0, seriesUnmatched = 0, seriesCount = 0, episodeCount = 0, episodeVersions = 0;
    foreach (var s in catalog.Library.Series.OrderBy(s => s.SeriesId))
    {
      var key = "series:" + s.Key;
      var found = catalog.SeriesMeta.GetValueOrDefault(s.SeriesId);
      var id = found?.TmdbId ?? s.TmdbId;
      var before = previousFolders.GetValueOrDefault(key);
      if (excluded.Show(id) || (found is null && before is not null && excluded.Folder(before, cfg.MoviesFolder, cfg.SeriesFolder)))
      {
        excludedSeriesIds.Add(s.SeriesId);
        excludedShows.Add(id ?? s.SeriesId);
        if (before is { Length: > 0 }) excludedFolders.Add(before);
        if (found is not null)
          excludedFolders.Add($"{cfg.SeriesFolder}/{FolderName(Clean(found.Name.Length > 0 ? found.Name : s.Name), YearOf(found.FirstAirDate) ?? s.Year, found.TmdbId)}");
        continue;
      }
      if (catalog.SeriesMissing(s)) { seriesUnmatched++; continue; }
      if (found is not { } md)
      {
        seriesPending++;
        Pending(key, "series", s.Name, s.Year);
        continue;
      }
      var title = Clean(md.Name.Length > 0 ? md.Name : s.Name);
      var year = YearOf(md.FirstAirDate) ?? s.Year;
      var name = FolderName(title, year, md.TmdbId);
      var folder = $"{cfg.SeriesFolder}/{name}";
      if (!takenFolders.Add(folder)) { seriesPending++; continue; }

      if (catalog.Episodes.GetValueOrDefault(s.SeriesId) is not { } episodes)
      {
        // Resolving failed (TMDb down, say): leave whatever is on disk for this show alone.
        seriesFailed++;
        var old = previousFolders.GetValueOrDefault(key);
        foreach (var f in new[] { folder, old }.OfType<string>().Where(f => f.Length > 0)) keep.Add(f);
        items.Add(new PlannedItem(key, "series", old is { Length: > 0 } ? old : folder, title, year, md.TmdbId, "failed", 0));
        continue;
      }

      // One file per (season, episode): a second file that resolved to the same number is another
      // variant, and the best live one wins (BestLive).
      var fileBase = Paths.Name(title + ( year is { } y2 ? $" ({y2})" : "" ));
      var count = 0;
      foreach (var g in episodes.GroupBy(r => (r.Season, r.Episode)))
      {
        var r = g.First();
        var nfo = Nfo.Episode(r);
        var nfoIdentity = Nfo.EpisodeIdentity(r);
        var stem = $"{folder}/Season {r.Season:00}/{fileBase} S{r.Season:00}E{r.Episode:00}";
        var (label, file) = BestLive(cfg, g.SelectMany(x => x.Item.Files), isDead);
        files[$"{stem} - {label}.strm"] = new(key, StrmContent(file));
        files[$"{stem} - {label}.nfo"] = new(key, nfo, nfoIdentity);
        episodeVersions++;
        count++;
        episodeCount++;
      }
      if (count == 0) { seriesPending++; continue; }
      seriesCount++;
      files[$"{folder}/tvshow.nfo"] = new(key, Nfo.Show(md, s, title, year), Nfo.ShowIdentity(md, s, title, year));
      items.Add(new PlannedItem(key, "series", folder, title, year, md.TmdbId, "active", count * 2 + 1));
    }

    return new LibraryPlan(files, keep, items,
      new PlanStats(movieCount, movieVersions, moviePending, movieUnmatched, seriesCount, seriesPending, seriesFailed, seriesUnmatched, episodeCount, episodeVersions)
      {
        MoviesExcluded = excludedMovies.Count, SeriesExcluded = excludedShows.Count,
      })
    {
      Excluded = excluded, ExcludedFolders = excludedFolders, ExcludedMovieIds = excludedMovieIds, ExcludedSeriesIds = excludedSeriesIds,
    };

    static string FolderName(string title, int? year, int? tmdb) =>
      Paths.Name(title + ( year is { } y ? $" ({y})" : "" ) + ( tmdb is { } t ? $" [tmdbid-{t}]" : "" ));

    // Not looked up yet: whatever it had last pass stays.
    void Pending(string key, string kind, string title, int? year)
    {
      var old = previousFolders.GetValueOrDefault(key);
      if (old is { Length: > 0 })
      {
        keep.Add(old);
        takenFolders.Add(old);
      }
      items.Add(new PlannedItem(key, kind, old ?? "", title, year, null, "pending", 0));
    }
  }

  /// <summary>
  /// The one file a movie or episode gets: the best variant (Versions order) whose stream is not
  /// known dead, or the best if all are (the stream check then drops it). One file, not one per
  /// quality: Jellyfin stores every .strm version after the first as a local file (IsShortcut
  /// false) and hands ffmpeg the .strm text, so a second version never played.
  /// </summary>
  static (string Label, MediaFile File) BestLive(VodLibConfiguration cfg, IEnumerable<MediaFile> files, Func<string, bool> isDead)
  {
    var versions = Versions(cfg, files).ToList();
    return versions.FirstOrDefault(v => !isDead(v.File.Url)) is { File: not null } live ? live : versions[0];
  }

  /// <summary>
  /// One file per quality, the best source winning within it (PREF_SOURCE), labelled with the
  /// quality alone: "2160p", "1080p", "720p", "480p", "SD" for a release that names none.
  /// Always labelled, so a file keeps its name when another version comes or goes.
  /// </summary>
  public static IEnumerable<(string Label, MediaFile File)> Versions(VodLibConfiguration cfg, IEnumerable<MediaFile> files) =>
    files.DistinctBy(f => f.Id)
      .OrderBy(f => Titles.Rank(f.Quality, cfg.PreferredQualities) * 100 + Titles.Rank(f.Source, cfg.PreferredSources))
      .ThenBy(f => f.Id)
      .GroupBy(f => f.Quality)
      .Select(g => (g.Key == "other" ? "SD" : g.Key, g.First()));

  /// <summary>The provider's own URL: Jellyfin plays it directly, with no service in between.</summary>
  static string StrmContent(MediaFile f) => f.Url.Trim() + "\n";

  public static int? YearOf(string? date) =>
    date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y > 1800 ? y : null;

  static string Clean(string s) => Regex.Replace(s, @"\s+", " ").Trim();
}

public static partial class Paths
{
  const int MaxNameBytes = 200; // NAME_MAX is 255 bytes; room for " (2008) S01E01.strm"

  [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1f]")]
  private static partial Regex IllegalRegex();

  /// <summary>A safe single path segment: illegal characters removed, no trailing dots or spaces.</summary>
  public static string Name(string s)
  {
    s = IllegalRegex().Replace(s.Normalize(NormalizationForm.FormC), "");
    s = Regex.Replace(s, @"\s+", " ").Trim().TrimEnd('.', ' ');
    while (Encoding.UTF8.GetByteCount(s) > MaxNameBytes)
      s = s[..^1];
    s = s.TrimEnd('.', ' ');
    return s.Length == 0 || s is "." or ".." ? "Unknown" : s;
  }
}

/// <summary>Kodi-style NFOs, the subset Jellyfin's NFO reader uses. Images are TMDb URLs, not downloads.</summary>
public static class Nfo
{
  const string ImageBase = "https://image.tmdb.org/t/p/";

  public static string Movie(MovieMeta md, MovieItem m, string title, int? year)
  {
    var root = new XElement("movie",
      El("title", title),
      El("originaltitle", md.OriginalTitle != title ? md.OriginalTitle : null),
      El("year", year?.ToString(CultureInfo.InvariantCulture)),
      El("plot", md.Overview),
      El("rating", Rating(md.Rating)),
      El("mpaa", md.Certification),
      El("premiered", md.ReleaseDate),
      El("runtime", md.Runtime is > 0 ? md.Runtime.Value.ToString(CultureInfo.InvariantCulture) : null),
      El("country", md.Country),
      Many("genre", md.Genres.Select(g => g.Name)),
      Many("director", Split(md.Director)),
      Actors(md.Cast),
      El("trailer", md.Trailer.Length > 0 ? "plugin://plugin.video.youtube/play/?video_id=" + md.Trailer : null),
      Thumb(Image("w780", md.PosterPath) ?? Http(m.Logo), "poster"),
      Fanart(Image("original", md.BackdropPath)));
    if (md.TmdbId > 0)
    {
      root.Add(El("tmdbid", md.TmdbId.ToString(CultureInfo.InvariantCulture)));
      root.Add(Id("tmdb", md.TmdbId.ToString(CultureInfo.InvariantCulture), isDefault: true));
    }
    if (( md.ImdbId ?? m.ImdbId ) is { Length: > 0 } imdb)
    {
      root.Add(El("imdbid", imdb));
      root.Add(Id("imdb", imdb, isDefault: md.TmdbId <= 0));
    }
    return Render(root);
  }

  public static string Show(SeriesMeta md, SeriesItem s, string title, int? year) => Render(new XElement("tvshow",
    El("title", title),
    El("originaltitle", md.OriginalName != title ? md.OriginalName : null),
    El("year", year?.ToString(CultureInfo.InvariantCulture)),
    El("plot", md.Overview),
    El("rating", Rating(md.Rating)),
    El("mpaa", md.Certification),
    El("premiered", md.FirstAirDate),
    El("runtime", md.EpisodeRuntime is > 0 ? md.EpisodeRuntime.Value.ToString(CultureInfo.InvariantCulture) : null),
    Many("genre", md.Genres.Select(g => g.Name)),
    Many("credits", Split(md.Creators)),
    Actors(md.Cast),
    Thumb(Image("w780", md.PosterPath) ?? Http(s.Logo), "poster"),
    Fanart(Image("original", md.BackdropPath)),
    El("tmdbid", md.TmdbId.ToString(CultureInfo.InvariantCulture)),
    Id("tmdb", md.TmdbId.ToString(CultureInfo.InvariantCulture), isDefault: true),
    s.ImdbId is { Length: > 0 } imdb ? Id("imdb", imdb, isDefault: false) : null));

  // What Jellyfin identifies an item by. An .nfo is rewritten when this changes; TMDb's rating,
  // plot, cast and artwork drift on their own and are left as they were first written.
  // Bump a *NfoLayout when that .nfo's layout changes, so every existing file is rewritten once.
  const int MovieNfoLayout = 2; // 2: Jellyfin's play/?video_id= trailer form
  public static string MovieIdentity(MovieMeta md, MovieItem m, string title, int? year) =>
    Identity("movie", MovieNfoLayout, title, year, md.TmdbId > 0 ? md.TmdbId : null, md.ImdbId ?? m.ImdbId);
  public static string ShowIdentity(SeriesMeta md, SeriesItem s, string title, int? year) =>
    Identity("tvshow", title, year, md.TmdbId, s.ImdbId);
  public static string EpisodeIdentity(ResolvedEpisode r) =>
    Identity("episode", EpisodeTitle(r), r.Season, r.Episode, AiredOf(r));

  static string Identity(params object?[] parts) =>
    string.Join('\u001f', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture) ?? ""));

  // TMDb's placeholder names ("Episode 4") lose to the release's own episode title.
  static string EpisodeTitle(ResolvedEpisode r) =>
    r.Meta?.Name is { Length: > 0 } n && !n.StartsWith("Episode ", StringComparison.Ordinal) ? n
      : r.Item.Title.Length > 0 ? r.Item.Title
      : r.Meta?.Name ?? "";

  static string? AiredOf(ResolvedEpisode r) => r.Meta?.AirDate ?? r.Item.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

  public static string Episode(ResolvedEpisode r)
  {
    var em = r.Meta;
    return Render(new XElement("episodedetails",
      El("title", EpisodeTitle(r)),
      El("season", r.Season.ToString(CultureInfo.InvariantCulture)),
      El("episode", r.Episode.ToString(CultureInfo.InvariantCulture)),
      El("aired", AiredOf(r)),
      El("plot", em?.Overview),
      El("rating", Rating(em?.Rating)),
      El("runtime", em?.Runtime is > 0 ? em.Runtime.Value.ToString(CultureInfo.InvariantCulture) : null),
      Thumb(Image("w300", em?.StillPath) ?? Http(r.Item.Logo), null)));
  }

  static string? Rating(double? r) => r is > 0 ? r.Value.ToString("0.0", CultureInfo.InvariantCulture) : null;
  static string? Image(string size, string? path) => string.IsNullOrEmpty(path) ? null : ImageBase + size + path;
  static string? Http(string? url) =>
    url is not null && ( url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ) ? url : null;
  static IEnumerable<string> Split(string? csv) => ( csv ?? "" ).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

  static XElement? El(string name, string? value) =>
    string.IsNullOrWhiteSpace(value) ? null : new XElement(name, XmlSafe(value.Trim()));
  static IEnumerable<XElement> Many(string name, IEnumerable<string> values) =>
    values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => new XElement(name, XmlSafe(v.Trim())));
  static IEnumerable<XElement> Actors(string? csv) =>
    Split(csv).Select((n, i) => new XElement("actor", new XElement("name", XmlSafe(n)), new XElement("order", i)));
  static XElement? Thumb(string? url, string? aspect) =>
    url is null ? null : aspect is null ? new XElement("thumb", url) : new XElement("thumb", new XAttribute("aspect", aspect), url);
  static XElement? Fanart(string? url) => url is null ? null : new XElement("fanart", new XElement("thumb", url));
  static XElement Id(string type, string value, bool isDefault) =>
    isDefault ? new XElement("uniqueid", new XAttribute("type", type), new XAttribute("default", "true"), value)
              : new XElement("uniqueid", new XAttribute("type", type), value);
  static string XmlSafe(string s) => new(s.Where(XmlConvert.IsXmlChar).ToArray());

  static string Render(XElement root) =>
    "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n" + root.ToString(SaveOptions.None).Replace("\r\n", "\n") + "\n";
}

// ============================================
// WRITING: desired files -> disk
// ============================================

/// <summary>What the database says was written last time; absent rows are compared against the disk instead.</summary>
public sealed record StoredFile(string ItemKey, string Sha256, string? StrmUrl, string? IdentitySha = null);

/// <param name="Change">created | updated | deleted</param>
public sealed record FileChange(string Path, string? ItemKey, string Change, string? OldUrl, string? NewUrl);

public sealed record WriteResult(
  int Written, int Unchanged, int Deleted, int FoldersRemoved,
  IReadOnlyList<string> DeletesHeldBack, IReadOnlyList<FileChange> Changes, IReadOnlyCollection<string> ChangedFolders,
  IReadOnlyCollection<string> DeletedPaths, IReadOnlyCollection<string> FailedPaths,
  /// <summary>.nfo files left as they are because only TMDb drift changed: path -> the sha256 still on disk.</summary>
  IReadOnlyDictionary<string, string> KeptAsIs);

public static class LibraryWriter
{
  static readonly string[] OwnedExtensions = [".strm", ".nfo"];

  /// <summary>A pass gives up once this many files could not be written or deleted: the mount is broken, not a file.</summary>
  const int MaxFileFailures = 50;
  static readonly TimeSpan[] IoRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];

  public static string Sha256(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

  /// <summary>
  /// Writes every planned file that is new or changed, then removes owned files and item folders
  /// the plan no longer has. A file whose hash matches the database row costs one stat; a file the
  /// database does not know is read back and compared, so a lost database never rewrites the library.
  /// </summary>
  /// <param name="catalogCounts">How many items of each kind the lists had, for the empty-list guard.</param>
  public static WriteResult Apply(VodLibConfiguration cfg, LibraryPlan plan, IReadOnlyDictionary<string, StoredFile> stored,
    IReadOnlyDictionary<string, int> catalogCounts, ILogger logger)
  {
    var root = cfg.LibraryDirectory;
    int written = 0, unchanged = 0, foldersRemoved = 0;
    var changes = new List<FileChange>();
    var changedFolders = new HashSet<string>(StringComparer.Ordinal);
    var deletedPaths = new List<string>();
    var heldBack = new List<string>();
    var failed = new List<string>();
    var keptAsIs = new Dictionary<string, string>(StringComparer.Ordinal);

    // The library is on Longhorn's NFS share: an operation can stall and then fail on its own
    // (a rename came back ENOENT after ~74 s on the first live pass). Retry it, then skip that
    // file and carry on; it is not recorded in vod_file, so the next pass tries it again.
    bool TryIo(string rel, Action op)
    {
      for (var attempt = 0; ; attempt++)
      {
        try { op(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
          if (attempt < IoRetryDelays.Length) { Thread.Sleep(IoRetryDelays[attempt]); continue; }
          failed.Add(rel);
          if (failed.Count <= 10)
            logger.LogWarning("Skipping {Path} this pass: {Error}", rel, ex.Message);
          if (failed.Count > MaxFileFailures)
            throw new IOException($"{failed.Count} files under {root} failed; giving up on this pass", ex);
          return false;
        }
      }
    }

    foreach (var (rel, file) in plan.Files)
    {
      var path = Path.Combine(root, rel);
      var bytes = Encoding.UTF8.GetBytes(file.Content);
      var exists = File.Exists(path);
      var known = stored.GetValueOrDefault(rel);
      var sha = Sha256(file.Content);
      if (exists && ( known is not null ? known.Sha256 == sha : File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes) ))
      {
        unchanged++;
        continue;
      }
      // An .nfo whose identity is what it was when written: only TMDb details moved. Leave it.
      if (exists && known?.IdentitySha is { } knownIdentity && file.Identity is { } identity && knownIdentity == Sha256(identity))
      {
        unchanged++;
        keptAsIs[rel] = known.Sha256;
        continue;
      }
      // Written in place: a .strm/.nfo is a few hundred bytes, and Jellyfin is only asked to scan
      // once the pass is done. (A temp file plus rename doubled the NFS round trips.)
      if (!cfg.DryRun && !TryIo(rel, () =>
          {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
          }))
        continue;
      written++;
      var isStrm = rel.EndsWith(".strm", StringComparison.Ordinal);
      changes.Add(new FileChange(rel, file.ItemKey, exists ? "updated" : "created",
        isStrm ? known?.StrmUrl : null, isStrm ? file.Content.Trim() : null));
      changedFolders.Add(ItemFolder(rel));
    }

    foreach (var (kind, kindFolder) in new[] { ("movies", cfg.MoviesFolder), ("series", cfg.SeriesFolder) })
    {
      var kindRoot = Path.Combine(root, kindFolder);
      if (!Directory.Exists(kindRoot)) continue;

      bool Kept(string rel) => plan.KeepFolders.Any(k => rel == k || rel.StartsWith(k + "/", StringComparison.Ordinal));
      var existing = Directory.EnumerateFiles(kindRoot, "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
        .ToList();
      var orphans = existing
        .Where(rel => OwnedExtensions.Contains(Path.GetExtension(rel), StringComparer.OrdinalIgnoreCase) || rel.EndsWith(".vodlib-tmp", StringComparison.Ordinal))
        .Where(rel => !plan.Files.ContainsKey(rel) && !Kept(rel))
        .ToList();
      // Item folders (movies/<x>, series/<x>) the plan has nothing in and does not keep: removed
      // whole, with anything Jellyfin saved next to the media (posters, trickplay).
      var plannedItems = plan.Files.Keys.Select(ItemFolder).Concat(plan.KeepFolders).ToHashSet(StringComparer.Ordinal);
      var orphanItems = Directory.EnumerateDirectories(kindRoot)
        .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
        .Where(rel => !plannedItems.Contains(rel))
        .ToList();
      if (orphans.Count == 0 && orphanItems.Count == 0) continue;

      // vod_exclude's deletes were asked for: they happen whatever the guard says, and do not count
      // towards it. A folder something is still planned in is never taken for one.
      bool Excluded(string folder) => !plannedItems.Contains(folder)
        && ( plan.ExcludedFolders.Contains(folder) || plan.Excluded.Folder(folder, cfg.MoviesFolder, cfg.SeriesFolder) );
      var excludedFiles = orphans.Where(rel => Excluded(ItemFolder(rel))).ToList();
      var excludedItems = orphanItems.Where(Excluded).ToList();
      orphans = orphans.Where(rel => !Excluded(ItemFolder(rel))).ToList();
      orphanItems = orphanItems.Where(rel => !Excluded(rel)).ToList();

      var existingStrm = existing.Count(r => r.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) && !Excluded(ItemFolder(r)));
      var orphanStrm = orphans.Count(r => r.EndsWith(".strm", StringComparison.OrdinalIgnoreCase));
      var reason =
        orphans.Count == 0 && orphanItems.Count == 0 ? null :
        catalogCounts.GetValueOrDefault(kind) == 0 ? $"the lists had no {kind}" :
        existingStrm > 0 && orphanStrm > existingStrm * cfg.MaxDeleteFraction
          ? $"{orphanStrm} of {existingStrm} {kind} .strm files would go (over MAX_DELETE_FRACTION {cfg.MaxDeleteFraction:0.##})" : null;
      if (reason is not null)
      {
        heldBack.Add(reason);
        logger.LogWarning("Not deleting anything under {Folder}: {Reason}", kindFolder, reason);
        orphans = [];
        orphanItems = [];
        if (excludedFiles.Count == 0 && excludedItems.Count == 0) continue;
      }

      foreach (var rel in excludedFiles.Concat(orphans))
      {
        if (!cfg.DryRun && !TryIo(rel, () => File.Delete(Path.Combine(root, rel)))) continue;
        var known = stored.GetValueOrDefault(rel);
        changes.Add(new FileChange(rel, known?.ItemKey, "deleted", rel.EndsWith(".strm", StringComparison.Ordinal) ? known?.StrmUrl : null, null));
        changedFolders.Add(ItemFolder(rel));
        deletedPaths.Add(rel);
      }
      foreach (var rel in excludedItems.Concat(orphanItems))
      {
        var dir = Path.Combine(root, rel);
        if (!cfg.DryRun && !TryIo(rel, () => { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); })) continue;
        foldersRemoved++;
        changedFolders.Add(rel);
      }
      if (!cfg.DryRun) TryIo(kindFolder, () => RemoveEmptyDirectories(kindRoot));
    }

    return new WriteResult(written, unchanged, deletedPaths.Count, foldersRemoved, heldBack, changes, changedFolders, deletedPaths, failed, keptAsIs);
  }

  /// <summary>"movies/X/X.strm" -> "movies/X"; "series/Y/Season 01/…" -> "series/Y".</summary>
  public static string ItemFolder(string rel)
  {
    var parts = rel.Split('/');
    return parts.Length >= 2 ? $"{parts[0]}/{parts[1]}" : rel;
  }

  static void RemoveEmptyDirectories(string dir)
  {
    foreach (var sub in Directory.EnumerateDirectories(dir))
    {
      RemoveEmptyDirectories(sub);
      if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
    }
  }
}

// ============================================
// STREAM CHECKS: is the provider still serving a .strm's URL?
// ============================================

public enum StreamState { Alive, Dead, Unknown }

/// <summary>The last check of one .strm URL (keyed by its sha256: the URL carries the credentials).</summary>
public sealed record StreamCheckRecord(StreamState State, int? Status, int DeadStreak, DateTimeOffset CheckedAt);

/// <summary>One check this pass, to store.</summary>
public sealed record StreamCheckResult(string UrlSha, StreamState State, int? Status);

public sealed record StreamCheckStats(int Checked, int Alive, int Dead, int Unknown, int NewHeldBack, int Dropped, bool Suspect);

/// <summary>
/// Asks the provider whether a .strm's URL still plays, with HEAD requests only: no video is
/// downloaded. The provider answers 302 to a stream server (http on a bare IP), which answers
/// 200 with the file's size, or 404 once the title is gone while the list still carries it.
/// Redirects are followed by hand: .NET will not follow an https -> http one.
/// </summary>
public sealed class StreamChecker(IHttpClientFactory http, VodLibConfiguration cfg, ProviderThrottle throttle, ILogger<StreamChecker> logger)
{
  public const string Name = "stream-check";
  const int MaxRedirects = 5;
  /// <summary>A .strm on disk is removed only after this many dead answers in a row, DeadRetry apart.</summary>
  public const int DeadConfirmations = 2;
  /// <summary>How long after a dead (or unknown) answer the sweeper asks again.</summary>
  public static readonly TimeSpan DeadRetry = TimeSpan.FromHours(1);
  /// <summary>A new URL that answered 200 within this long is written without asking again.</summary>
  static readonly TimeSpan FreshAlive = TimeSpan.FromDays(1);
  /// <summary>
  /// With at least this many checks of URLs not already known dead, more than half of them dead
  /// means the provider is broken, not the titles: those answers are stored as unknown.
  /// </summary>
  public const int SuspectMinimum = 100;

  // Every HEAD request goes through here, from a pass and from the sweeper alike, so the provider
  // never sees more than STREAM_CHECK_CONCURRENCY of them at once.
  readonly SemaphoreSlim inFlight = new(Math.Max(1, cfg.StreamCheckConcurrency));

  public bool Enabled => cfg.StreamCheckConcurrency > 0;

  /// <summary>True while the provider asked us to wait (<see cref="ProviderThrottle"/>): no request is sent.</summary>
  public bool RateLimited => throttle.Paused;

  /// <returns>(Unknown, null) without a request while <see cref="RateLimited"/>.</returns>
  public async Task<(StreamState State, int? Status)> CheckAsync(string url, CancellationToken ct)
  {
    if (RateLimited) return (StreamState.Unknown, null);
    await inFlight.WaitAsync(ct);
    try { return RateLimited ? (StreamState.Unknown, null) : await HeadAsync(url, ct); }
    finally { inFlight.Release(); }
  }

  public static bool IsThrottle(int? status) => ProviderThrottle.IsThrottle(status);

  async Task<(StreamState State, int? Status)> HeadAsync(string url, CancellationToken ct)
  {
    var client = http.CreateClient(Name);
    try
    {
      var target = new Uri(url);
      for (var hop = 0; hop <= MaxRedirects; hop++)
      {
        using var req = new HttpRequestMessage(HttpMethod.Head, target);
        using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var code = (int)res.StatusCode;
        await throttle.NoteAsync(res, ct);
        if (code is >= 300 and < 400 && res.Headers.Location is { } next)
        {
          target = next.IsAbsoluteUri ? next : new Uri(target, next);
          continue;
        }
        return (code switch
        {
          >= 200 and < 300 => StreamState.Alive,
          404 or 410 => StreamState.Dead,
          // 401/403/429/5xx: a connection limit, a ban or an outage says nothing about the title.
          _ => StreamState.Unknown,
        }, code);
      }
      return (StreamState.Unknown, null);
    }
    catch (Exception ex) when (ex is HttpRequestException or UriFormatException || ex is TaskCanceledException && !ct.IsCancellationRequested)
    {
      return (StreamState.Unknown, null);
    }
  }

  /// <summary>
  /// Too many fresh deaths at once is the provider, not the titles: turns them into unknown.
  /// URLs already dead before (a confirmation) do not count towards it.
  /// </summary>
  public IReadOnlyDictionary<string, (StreamState State, int? Status)> Distrust(
    IReadOnlyDictionary<string, (StreamState State, int? Status)> results, IReadOnlyDictionary<string, StreamCheckRecord> previous,
    out bool suspect)
  {
    var fresh = results.Where(r => previous.GetValueOrDefault(r.Key)?.State != StreamState.Dead).ToList();
    var dead = fresh.Count(r => r.Value.State == StreamState.Dead);
    suspect = fresh.Count >= SuspectMinimum && dead > fresh.Count / 2;
    if (!suspect) return results;
    logger.LogWarning("{Dead} of {Checked} stream checks came back dead: treating the provider as broken, storing them as unknown", dead, fresh.Count);
    return results.ToDictionary(r => r.Key, r => r.Value.State == StreamState.Dead ? (StreamState.Unknown, r.Value.Status) : r.Value, StringComparer.Ordinal);
  }

  /// <summary>
  /// Drops dead streams (with their .nfo) from the plan:
  ///   - every URL not on disk yet (a new title or version, or a changed URL) is checked here, before
  ///     it is written, unless it answered 200 in the last day; a dead one is not written this pass.
  ///     At most STREAM_CHECK_PASS_MAX of them: the rest are written unchecked, for StreamSweeper;
  ///   - a URL already on disk is judged by what StreamSweeper and PlaybackWatcher found: it is removed
  ///     after DeadConfirmations dead answers in a row.
  /// An item folder left with no .strm loses its other files too, so the writer removes it.
  /// Unknown answers (timeouts, 403, 429, 5xx) never drop anything.
  /// </summary>
  /// <returns>The plan without dead streams, this pass's checks to store, and the sha256 of every URL
  /// judged dead, which the catalog leaves out too.</returns>
  public async Task<(LibraryPlan Plan, IReadOnlyList<StreamCheckResult> Results, StreamCheckStats? Stats, IReadOnlySet<string> DeadUrls)> FilterAsync(
    LibraryPlan plan, IReadOnlyDictionary<string, StoredFile> stored, IReadOnlyDictionary<string, StreamCheckRecord> previous,
    CancellationToken ct)
  {
    if (!Enabled) return (plan, [], null, new HashSet<string>());
    var now = DateTimeOffset.UtcNow;

    // .strm path -> (url, sha, on disk with this URL already)
    var strms = plan.Files
      .Where(kv => kv.Key.EndsWith(".strm", StringComparison.Ordinal))
      .Select(kv =>
      {
        var url = kv.Value.Content.Trim();
        return (Path: kv.Key, Url: url, Sha: LibraryWriter.Sha256(url), OnDisk: stored.GetValueOrDefault(kv.Key)?.StrmUrl == url);
      })
      .ToList();

    var toCheck = strms.Where(s => !s.OnDisk)
      .Where(s => previous.GetValueOrDefault(s.Sha) is not { State: StreamState.Alive } p || now - p.CheckedAt > FreshAlive)
      .DistinctBy(s => s.Sha)
      .ToList();
    if (toCheck.Count > cfg.StreamCheckPassMax)
    {
      logger.LogInformation("{New} new streams; checking {Max}, the rest are written unchecked", toCheck.Count, cfg.StreamCheckPassMax);
      toCheck = toCheck.Take(cfg.StreamCheckPassMax).ToList();
    }

    var raw = new ConcurrentDictionary<string, (StreamState State, int? Status)>(StringComparer.Ordinal);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    await Parallel.ForEachAsync(toCheck, new ParallelOptions { MaxDegreeOfParallelism = cfg.StreamCheckConcurrency, CancellationToken = ct },
      async (s, c) =>
      {
        // A 403/429 and everything after it while backing off: written unchecked, not recorded.
        var r = await CheckAsync(s.Url, c);
        if (!IsThrottle(r.Status) && (r.Status is not null || !RateLimited)) raw[s.Sha] = r;
        // Paced like the sweeper: the provider 429s bursts too (12 HEADs in 2.2 s, 2026-12-22),
        // not only above ~40 a minute. No wait once backing off: no request goes out then.
        if (!RateLimited) await Task.Delay(cfg.StreamCheckPauseMs, c);
      });
    var results = Distrust(raw, previous, out var suspect);

    var drop = new HashSet<string>(StringComparer.Ordinal);
    var deadUrls = new HashSet<string>(StringComparer.Ordinal);
    int newHeldBack = 0;
    foreach (var s in strms)
    {
      if (!s.OnDisk)
      {
        var state = results.TryGetValue(s.Sha, out var r) ? r.State : previous.GetValueOrDefault(s.Sha)?.State;
        if (state == StreamState.Dead) { drop.Add(s.Path); deadUrls.Add(s.Sha); newHeldBack++; }
      }
      else if (previous.GetValueOrDefault(s.Sha) is { State: StreamState.Dead, DeadStreak: >= DeadConfirmations })
      {
        drop.Add(s.Path);
        deadUrls.Add(s.Sha);
      }
    }

    var files = plan.Files;
    if (drop.Count > 0)
    {
      // The .strm and its .nfo share a stem.
      var dropStems = drop.Select(p => p[..^".strm".Length]).ToHashSet(StringComparer.Ordinal);
      var kept = plan.Files.Where(kv => !dropStems.Contains(Path.ChangeExtension(kv.Key, null).Replace('\\', '/'))).ToList();
      // An item folder with no .strm left (every version dead) goes whole: tvshow.nfo included.
      var foldersWithStrm = kept.Where(kv => kv.Key.EndsWith(".strm", StringComparison.Ordinal))
        .Select(kv => LibraryWriter.ItemFolder(kv.Key)).ToHashSet(StringComparer.Ordinal);
      files = kept.Where(kv => foldersWithStrm.Contains(LibraryWriter.ItemFolder(kv.Key)))
        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
      foreach (var p in drop.Take(10))
        logger.LogInformation("Stream dead, not in the library this pass: {Path}", p);
    }

    var stats = new StreamCheckStats(results.Count,
      results.Count(r => r.Value.State == StreamState.Alive), results.Count(r => r.Value.State == StreamState.Dead),
      results.Count(r => r.Value.State == StreamState.Unknown), newHeldBack, drop.Count - newHeldBack, suspect);
    logger.LogInformation("Checked {Checked} new streams in {Elapsed}: {@Stats}", results.Count, sw.Elapsed, stats);
    return (plan with { Files = files }, results.Select(r => new StreamCheckResult(r.Key, r.Value.State, r.Value.Status)).ToList(), stats, deadUrls);
  }
}

/// <summary>
/// The one pause every request to the provider honours: stream checks (pass and sweeper) and the
/// list reads. A 403 or 429 pauses for RateLimitBackoff, or the Retry-After if longer; any other
/// answer that carries a Retry-After (a 503, say) pauses for exactly that. Both forms of the header
/// count (seconds, or an HTTP date). A pause is only ever extended, never cut short, and is kept in
/// vod_provider_pause so a restart or rollout still waits it out.
/// </summary>
/// <remarks>
/// The provider allows about 40 requests a minute (2026-12-22: each sweep batch got 40 answers,
/// then 429s), and playback and Jellyfin's own probes draw on the same allowance. It answers 403 to
/// everything once it blocks us (2026-12-22, twice), and sent a Retry-After of ~1 h 48 min with one.
/// </remarks>
public sealed class ProviderThrottle(VodStore store, ILogger<ProviderThrottle> logger)
{
  /// <summary>The least a 403/429 pauses for, whatever its Retry-After says.</summary>
  public static readonly TimeSpan RateLimitBackoff = TimeSpan.FromMinutes(15);
  /// <summary>A Retry-After beyond this is taken as a broken header, not a request: capped.</summary>
  public static readonly TimeSpan MaxPause = TimeSpan.FromHours(24);

  long pausedUntilTicks;

  /// <summary>403 and 429 both mean "slow down": the provider blocks us with 403 once 429s are ignored.</summary>
  public static bool IsThrottle(int? status) => status is 403 or 429;

  public DateTimeOffset PausedUntil => new(Interlocked.Read(ref pausedUntilTicks), TimeSpan.Zero);
  public bool Paused => DateTimeOffset.UtcNow < PausedUntil;

  /// <summary>How long the response asks us to wait, from either form of Retry-After; null without one.</summary>
  public static TimeSpan? RetryAfter(HttpResponseMessage res, DateTimeOffset now)
  {
    var h = res.Headers.RetryAfter;
    var wait = h?.Delta ?? ( h?.Date is { } date ? date - ( res.Headers.Date ?? now ) : null );
    if (wait is not { } w) return null;
    return w < TimeSpan.Zero ? TimeSpan.Zero : w > MaxPause ? MaxPause : w;
  }

  /// <summary>The pause this response asks for, or null if it asks for none.</summary>
  public static TimeSpan? PauseFor(HttpResponseMessage res, DateTimeOffset now)
  {
    var retry = RetryAfter(res, now);
    if (IsThrottle((int)res.StatusCode)) return retry is { } r && r > RateLimitBackoff ? r : RateLimitBackoff;
    return res.IsSuccessStatusCode || retry is not { } w || w <= TimeSpan.Zero ? null : w;
  }

  /// <summary>Looks at every provider response; pauses (and stores the pause) when it asks for one.</summary>
  public async Task NoteAsync(HttpResponseMessage res, CancellationToken ct)
  {
    var now = DateTimeOffset.UtcNow;
    if (PauseFor(res, now) is not { } wait) return;
    var until = now + wait;
    if (!Extend(until)) return;
    logger.LogWarning("The provider answered {Status}{RetryAfter}; no requests to it until {Until:u} ({Wait})",
      (int)res.StatusCode, res.Headers.RetryAfter is null ? "" : " with Retry-After", until, wait);
    try { await store.SaveProviderPauseAsync(until, (int)res.StatusCode, ct); }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogWarning(ex, "Could not store the provider pause; it holds until a restart");
    }
  }

  /// <summary>Picks up a pause stored before a restart.</summary>
  public async Task RestoreAsync(CancellationToken ct)
  {
    if (await store.LoadProviderPauseAsync(ct) is { } until && Extend(until))
      logger.LogWarning("The provider asked us to wait until {Until:u}; holding every request to it until then", until);
  }

  /// <summary>Waits out the current pause, however often it is extended meanwhile.</summary>
  public async Task WaitAsync(CancellationToken ct)
  {
    if (Paused) logger.LogInformation("Waiting until {Until:u} before asking the provider again", PausedUntil);
    while (PausedUntil - DateTimeOffset.UtcNow is var left && left > TimeSpan.Zero)
      await Task.Delay(left < TimeSpan.FromMinutes(1) ? left : TimeSpan.FromMinutes(1), ct);
  }

  bool Extend(DateTimeOffset until)
  {
    var ticks = until.UtcTicks;
    while (true)
    {
      var current = Interlocked.Read(ref pausedUntilTicks);
      if (ticks <= current) return false;
      if (Interlocked.CompareExchange(ref pausedUntilTicks, ticks, current) == current) return true;
    }
  }
}

/// <summary>
/// Keeps an eye on the .strm URLs already on disk: STREAM_SWEEP_BATCH HEAD requests every
/// STREAM_SWEEP_INTERVAL. Deliberately a trickle: sweeping as fast as the per-minute limit allowed got
/// the account blocked for 24 h every night after a few hundred requests (2026-12-23 to 12-25), and a
/// blocked account plays nothing. What it misses, PlaybackWatcher catches when someone presses play.
/// Order: dead or unknown answers due again (DeadRetry after the last), then URLs never checked,
/// then the least recently checked once STREAM_RECHECK_AFTER has passed. It waits while a pass runs,
/// and only records answers: the next pass removes what has been dead DeadConfirmations times.
/// </summary>
sealed class StreamSweeper(StreamChecker checker, VodStore store, LibrarySync sync, VodLibConfiguration cfg, ILogger<StreamSweeper> logger)
  : BackgroundService
{
  static readonly TimeSpan IdleWait = TimeSpan.FromMinutes(10);
  static readonly TimeSpan SuspectBackoff = TimeSpan.FromMinutes(30);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (!checker.Enabled || !store.Enabled || cfg.StreamSweepBatch == 0) return;
    try
    {
      // The first pass creates the table and fills vod_file; let it start first.
      await Task.Delay(TimeSpan.FromSeconds(cfg.StartupDelaySeconds + 60), stoppingToken);
      while (!stoppingToken.IsCancellationRequested)
      {
        if (sync.Running) { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); continue; }
        try
        {
          var due = await store.LoadDueStreamsAsync(cfg.StreamSweepBatch, StreamChecker.DeadRetry, TimeSpan.FromHours(cfg.StreamRecheckAfterHours), stoppingToken);
          if (due.Count == 0) { await Task.Delay(IdleWait, stoppingToken); continue; }
          var raw = new Dictionary<string, (StreamState State, int? Status)>(StringComparer.Ordinal);
          var previous = new Dictionary<string, StreamCheckRecord>(StringComparer.Ordinal);
          foreach (var (url, prev) in due)
          {
            if (sync.Running) break; // a pass started: it gets the provider to itself
            var sha = LibraryWriter.Sha256(url);
            var r = await checker.CheckAsync(url, stoppingToken);
            // A 403/429 says nothing about the title: not recorded, so it stays due, and the batch stops.
            if (StreamChecker.IsThrottle(r.Status) || checker.RateLimited) break;
            raw[sha] = r;
            if (prev is not null) previous[sha] = prev;
            await Task.Delay(cfg.StreamCheckPauseMs, stoppingToken);
          }
          var results = checker.Distrust(raw, previous, out var suspect);
          await store.SaveStreamChecksAsync(results.Select(r => new StreamCheckResult(r.Key, r.Value.State, r.Value.Status)).ToList(), stoppingToken);
          var dead = results.Count(r => r.Value.State == StreamState.Dead);
          if (dead > 0 || suspect)
            logger.LogInformation("Stream sweep: {Checked} checked, {Dead} dead, {Unknown} unknown",
              results.Count, dead, results.Count(r => r.Value.State == StreamState.Unknown));
          if (suspect) await Task.Delay(SuspectBackoff, stoppingToken);
          await Task.Delay(TimeSpan.FromSeconds(cfg.StreamSweepIntervalSeconds), stoppingToken);
          while (checker.RateLimited) await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          logger.LogWarning(ex, "Stream sweep failed; trying again in {Wait}", IdleWait);
          await Task.Delay(IdleWait, stoppingToken);
        }
      }
    }
    catch (OperationCanceledException) { }
  }
}

/// <summary>One 404 a player got from the provider for a stream URL, and when.</summary>
public sealed record PlaybackMiss(string Url, DateTimeOffset At);

/// <summary>A .strm just marked dead by a failed play. Url carries the provider credentials: never log it.</summary>
public sealed record MissingStream(string Url, string Path, int DeadStreak);

/// <summary>
/// Notices a missing title when someone tries to play it. Jellyfin probes a .strm's URL with ffprobe
/// on every play, and logs ffprobe's own error with the URL in it ("URL: Server returned 404 Not
/// Found"); this reads those lines from Loki and marks the URL dead in vod_stream_check. One such 404 is
/// one dead answer, however many retries it took. It then asks the provider itself, once: a second 404
/// confirms it, and a pass is started right away to remove the title (or switch it to its next
/// variant) here, in the catalog and in Jellyfin. A 200 clears the mark. Any other answer keeps the mark,
/// and the next play that gets a 404, DeadRetry or more later, confirms it (or StreamSweeper, when it is on).
/// </summary>
/// <remarks>
/// Polls rather than tails (/loki/api/v1/tail is a websocket that drops lines across a reconnect).
/// Windows overlap, and the first one reaches back a day: SavePlaybackMissesAsync ignores a line it
/// has seen, so re-reading is harmless. The URL carries the provider credentials: never log it.
/// </remarks>
sealed partial class PlaybackWatcher(IHttpClientFactory http, VodStore store, StreamChecker checker, LibrarySync sync, VodLibConfiguration cfg, ILogger<PlaybackWatcher> logger)
  : BackgroundService
{
  public const string Name = "loki";
  const int LineLimit = 1000;
  static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);
  static readonly TimeSpan Lookback = TimeSpan.FromDays(1);
  /// <summary>Lines reach Loki late and out of order; each window starts this much before the last one ended.</summary>
  static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);
  /// <summary>Least time between two passes started here: a pass reads the provider's lists and checks new URLs.</summary>
  static readonly TimeSpan PassGap = TimeSpan.FromMinutes(15);

  [GeneratedRegex(@"(https?://\S+): Server returned 404\b")]
  private static partial Regex MissRegex();

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (cfg.LokiUrl.Length == 0 || !store.Enabled) return;
    try
    {
      // The first pass creates the tables; let it start first.
      await Task.Delay(TimeSpan.FromSeconds(cfg.StartupDelaySeconds + 60), stoppingToken);
      var from = DateTimeOffset.UtcNow - Lookback;
      var failing = false;
      var removalDue = false;
      var nextPass = DateTimeOffset.MinValue;
      while (!stoppingToken.IsCancellationRequested)
      {
        try
        {
          var now = DateTimeOffset.UtcNow;
          using var res = await http.CreateClient(Name).GetAsync(QueryUrl(cfg, from, now), stoppingToken);
          res.EnsureSuccessStatusCode();
          var (misses, lines, last) = Parse(await res.Content.ReadAsStringAsync(stoppingToken));
          foreach (var missing in await store.SavePlaybackMissesAsync(misses, StreamChecker.DeadRetry, stoppingToken))
          {
            logger.LogInformation("Playback got a 404, marked missing: {Path}", missing.Path);
            removalDue |= await ConfirmAsync(missing, stoppingToken);
          }
          // A full page: carry on from its last line. Otherwise everything up to now was read.
          from = lines >= LineLimit && last is { } l && l > from ? l : now - Overlap;
          failing = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
          // The window stays where it was, so nothing is missed. Once per outage, not once a minute.
          if (!failing) logger.LogWarning("Could not read playback errors from Loki: {Error}", ex.Message);
          failing = true;
        }
        // While a pass runs this waits for the next poll: that pass read the checks before this one was stored.
        if (removalDue && DateTimeOffset.UtcNow >= nextPass && sync.TryStartInBackground())
        {
          logger.LogInformation("Started a pass to remove what playback found missing");
          removalDue = false;
          nextPass = DateTimeOffset.UtcNow + PassGap;
        }
        await Task.Delay(Poll, stoppingToken);
      }
    }
    catch (OperationCanceledException) { }
  }

  /// <summary>Asks the provider about a URL a player got a 404 for, and stores the answer.</summary>
  /// <returns>True when it is confirmed dead, so the next pass removes it.</returns>
  async Task<bool> ConfirmAsync(MissingStream missing, CancellationToken ct)
  {
    if (!checker.Enabled) return false; // a pass removes nothing with the checks off
    if (missing.DeadStreak >= StreamChecker.DeadConfirmations) return true;
    var (state, status) = await checker.CheckAsync(missing.Url, ct);
    if (state == StreamState.Unknown)
    {
      // Paused, blocked or timed out: not recorded, so the mark stays and the next failed play confirms it.
      logger.LogInformation("Could not confirm it with the provider ({Status}); the next 404 on it will: {Path}", status, missing.Path);
      return false;
    }
    await store.SaveStreamChecksAsync([new StreamCheckResult(LibraryWriter.Sha256(missing.Url), state, status)], ct);
    logger.LogInformation("The provider answered {Status}, {Outcome}: {Path}", status,
      state == StreamState.Dead ? "confirmed missing" : "so it stays", missing.Path);
    return state == StreamState.Dead;
  }

  public static string QueryUrl(VodLibConfiguration cfg, DateTimeOffset from, DateTimeOffset to) =>
    cfg.LokiUrl + "/loki/api/v1/query_range?direction=forward&limit=" + LineLimit +
    "&start=" + from.ToUnixTimeMilliseconds() + "000000&end=" + to.ToUnixTimeMilliseconds() + "000000" +
    "&query=" + Uri.EscapeDataString(cfg.LokiSelector + " |= `: Server returned 404`");

  /// <returns>The 404s in a query_range answer, how many lines it held, and the time of the newest.</returns>
  public static (IReadOnlyList<PlaybackMiss> Misses, int Lines, DateTimeOffset? Last) Parse(string json)
  {
    var misses = new List<PlaybackMiss>();
    var lines = 0;
    DateTimeOffset? last = null;
    using var doc = JsonDocument.Parse(json);
    foreach (var stream in doc.RootElement.GetProperty("data").GetProperty("result").EnumerateArray())
      foreach (var entry in stream.GetProperty("values").EnumerateArray())
      {
        lines++;
        var at = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(entry[0].GetString()!, CultureInfo.InvariantCulture) / 1_000_000);
        if (last is null || at > last) last = at;
        if (MissRegex().Match(entry[1].GetString() ?? "") is { Success: true } m) misses.Add(new PlaybackMiss(m.Groups[1].Value, at));
      }
    return (misses, lines, last);
  }
}

/// <summary>The catalog xcproxy serves, minus streams the stream check found dead.</summary>
public static class CatalogStreams
{
  public sealed record Result(
    IReadOnlyList<MovieItem> Movies, IReadOnlyList<SeriesItem> Series,
    IReadOnlyDictionary<int, IReadOnlyList<ResolvedEpisode>> Episodes, FilterStats Stats);

  public sealed record FilterStats(int MoviesSwitched, int MoviesDropped, int EpisodesSwitched, int EpisodesDropped, int SeriesDropped)
  {
    public bool Changed => MoviesSwitched + MoviesDropped + EpisodesSwitched + EpisodesDropped + SeriesDropped > 0;
  }

  /// <param name="resolved">A series' episodes in final numbering; null: unresolved, the provider's own numbering.</param>
  public static Result Filter(IReadOnlyList<MovieItem> movies, IReadOnlyList<SeriesItem> series,
    Func<SeriesItem, IReadOnlyList<ResolvedEpisode>?> resolved, Func<string, bool> isDead)
  {
    int moviesSwitched = 0, moviesDropped = 0, episodesSwitched = 0, episodesDropped = 0, seriesDropped = 0;

    var liveMovies = new List<MovieItem>(movies.Count);
    foreach (var m in movies)
    {
      if (!isDead(m.Url)) { liveMovies.Add(m); continue; }
      if (Next(m.Files, isDead) is { } f)
      {
        liveMovies.Add(m with { Url = f.Url, Ext = f.Ext, Quality = f.Quality, Source = f.Source, ProviderId = f.ProviderId });
        moviesSwitched++;
      }
      else moviesDropped++;
    }

    var liveSeries = new List<SeriesItem>(series.Count);
    var episodes = new Dictionary<int, IReadOnlyList<ResolvedEpisode>>();
    foreach (var s in series)
    {
      var all = resolved(s) ?? s.Episodes.Select(e => new ResolvedEpisode(e, e.Season, e.Episode, null)).ToList();
      var kept = new List<ResolvedEpisode>(all.Count);
      foreach (var r in all)
      {
        if (!isDead(r.Item.Url)) { kept.Add(r); continue; }
        if (Next(r.Item.Files, isDead) is { } f)
        {
          kept.Add(r with { Item = r.Item with { Url = f.Url, Ext = f.Ext, Quality = f.Quality, Source = f.Source } });
          episodesSwitched++;
        }
        else episodesDropped++;
      }
      // A show that had episodes and lost every one to dead streams; one that never had any stays as it was.
      if (kept.Count == 0 && all.Count > 0) { seriesDropped++; continue; }
      liveSeries.Add(s);
      episodes[s.SeriesId] = kept;
    }
    return new Result(liveMovies, liveSeries, episodes,
      new FilterStats(moviesSwitched, moviesDropped, episodesSwitched, episodesDropped, seriesDropped));
  }

  /// <summary>The best variant (Files is best first) whose stream is not dead.</summary>
  static MediaFile? Next(IReadOnlyList<MediaFile> files, Func<string, bool> isDead) => files.FirstOrDefault(f => !isDead(f.Url));
}

// ============================================
// CHANGE TRACKING (Postgres)
// ============================================

/// <summary>
/// What is on disk and how it got there, in the vodlib database:
///   vod_item      one row per movie / series: its folder, TMDb id and status
///                 (active | pending | failed | removed); pending items keep last pass's folder
///   vod_file      one row per file vodlib wrote: sha256 of its content and, for a .strm, the URL
///   vod_sync_run  one row per pass: counts, deletes held back, errors
///   vod_change    one row per file a pass created, updated or deleted, with old and new .strm URL
///   vod_stream_check  the last answer for each .strm URL: alive | dead | unknown, and the dead streak;
///                     from a HEAD check, or a 404 someone hit pressing play (playback_404_at)
///   vod_provider_pause  until when the provider asked us to wait (ProviderThrottle), across restarts
/// vodlib owns every column. Runs (and their changes) older than 90 days are purged.
/// </summary>
public sealed class VodStore(VodLibConfiguration cfg, ILogger<VodStore> logger)
{
  public bool Enabled => cfg.PostgresConnectionString.Length > 0;

  const string Schema = """
    create table if not exists vod_item (
      item_key    text        primary key,
      kind        text        not null check (kind in ('movie', 'series')),
      folder      text        not null,
      title       text        not null,
      year        int,
      tmdb_id     int,
      status      text        not null check (status in ('active', 'pending', 'failed', 'removed')),
      files       int         not null default 0,
      first_seen  timestamptz not null default now(),
      last_seen   timestamptz not null default now(),
      changed_at  timestamptz not null default now(),
      removed_at  timestamptz
    );
    create index if not exists vod_item_status on vod_item (kind, status);
    comment on table vod_item is 'One row per VOD movie or series vodlib knows. Written by vodlib only.';

    create table if not exists vod_file (
      path          text        primary key,
      item_key      text        not null,
      sha256        text        not null,
      strm_url      text,
      first_written timestamptz not null default now(),
      last_written  timestamptz not null default now(),
      last_seen     timestamptz not null default now()
    );
    create index if not exists vod_file_item on vod_file (item_key);
    -- sha256 of an .nfo's identity (title, year, ids, season/episode, air date): rewritten only when it changes.
    alter table vod_file add column if not exists identity_sha text;
    comment on table vod_file is 'Every .strm/.nfo vodlib wrote under LIBRARY_DIR (path relative to it). Written by vodlib only.';

    create table if not exists vod_sync_run (
      id          bigint generated always as identity primary key,
      started_at  timestamptz not null default now(),
      finished_at timestamptz,
      dry_run     boolean     not null,
      status      text        not null default 'running' check (status in ('running', 'ok', 'failed')),
      error       text,
      written     int,
      unchanged   int,
      deleted     int,
      held_back   text[],
      stats       jsonb
    );

    create table if not exists vod_change (
      id       bigint generated always as identity primary key,
      run_id   bigint      not null references vod_sync_run (id) on delete cascade,
      at       timestamptz not null default now(),
      path     text        not null,
      item_key text,
      change   text        not null check (change in ('created', 'updated', 'deleted')),
      old_url  text,
      new_url  text
    );
    create index if not exists vod_change_run on vod_change (run_id);
    create index if not exists vod_change_path on vod_change (path);
    create index if not exists vod_change_item on vod_change (item_key);

    create table if not exists vod_exclude (
      kind     text        not null check (kind in ('movie', 'series')),
      tmdb_id  int         not null,
      note     text,
      added_at timestamptz not null default now(),
      primary key (kind, tmdb_id)
    );
    comment on table vod_exclude is 'VOD titles to leave out: whole movies and shows by TMDb id. Insert kind, tmdb_id and a note; delete the row to take one back. Read by vodlib, which removes them from the library, the catalog and Tunarr on the next pass.';

    create table if not exists vod_stream_check (
      url_sha    text        primary key,
      state      text        not null check (state in ('alive', 'dead', 'unknown')),
      status     int,
      dead_streak int        not null default 0,
      checked_at timestamptz not null default now(),
      first_dead_at timestamptz,
      last_alive_at timestamptz
    );
    alter table vod_stream_check add column if not exists playback_404_at timestamptz;
    comment on column vod_stream_check.playback_404_at is 'When a player last got a 404 for this URL (read from Loki). Null: never.';
    comment on table vod_stream_check is 'Last answer for each .strm URL, from a HEAD check or a failed play (keyed by sha256 of the URL, as in vod_file.strm_url). Written by vodlib only.';

    create table if not exists vod_provider_pause (
      id           int         primary key default 1 check (id = 1),
      paused_until timestamptz not null,
      status       int,
      set_at       timestamptz not null default now()
    );
    comment on table vod_provider_pause is 'Until when the provider asked vodlib to send nothing (403/429/Retry-After). Kept across restarts.';

    -- The catalog xcproxy serves its Xtream API from, replaced whole each pass in one transaction.
    -- item/meta hold vodlib's MovieItem/SeriesItem/EpisodeItem and TMDb records as JSON (CatalogJson).
    create table if not exists vod_catalog_movie (
      stream_id int   primary key,
      title     text  not null,
      year      int,
      tmdb_id   int,
      item      jsonb not null,
      meta      jsonb
    );
    create table if not exists vod_catalog_series (
      series_id   int   primary key,
      name        text  not null,
      name_suffix text  not null default '',
      tmdb_id     int,
      item        jsonb not null,
      meta        jsonb
    );
    create table if not exists vod_catalog_series_alias (
      alias_id  int primary key,
      series_id int not null
    );
    create table if not exists vod_catalog_episode (
      id        int   primary key,
      series_id int   not null,
      season    int   not null,
      episode   int   not null,
      item      jsonb not null,
      meta      jsonb
    );
    create index if not exists vod_catalog_episode_series on vod_catalog_episode (series_id);
    create table if not exists vod_catalog_state (
      id           int         primary key default 1 check (id = 1),
      published_at timestamptz not null,
      run_id       bigint,
      movies       int         not null,
      series       int         not null,
      episodes     int         not null
    );
    comment on table vod_catalog_movie is 'The VOD catalog xcproxy serves (best variant per title). Replaced by vodlib every pass.';
    """;

  public async Task EnsureSchemaAsync(CancellationToken ct)
  {
    if (!Enabled)
    {
      logger.LogWarning("POSTGRES_HOST is not set; no pass will run");
      return;
    }
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand(Schema, conn);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task<(IReadOnlyDictionary<string, string> Folders, IReadOnlyDictionary<string, StoredFile> Files)> LoadAsync(CancellationToken ct)
  {
    var folders = new Dictionary<string, string>(StringComparer.Ordinal);
    var files = new Dictionary<string, StoredFile>(StringComparer.Ordinal);
    if (!Enabled) return (folders, files);
    await using var conn = await OpenAsync(ct);
    await using (var cmd = new Npgsql.NpgsqlCommand("select item_key, folder from vod_item where status <> 'removed' and folder <> ''", conn))
    await using (var reader = await cmd.ExecuteReaderAsync(ct))
      while (await reader.ReadAsync(ct))
        folders[reader.GetString(0)] = reader.GetString(1);
    await using (var cmd = new Npgsql.NpgsqlCommand("select path, item_key, sha256, strm_url, identity_sha from vod_file", conn))
    await using (var reader = await cmd.ExecuteReaderAsync(ct))
      while (await reader.ReadAsync(ct))
        files[reader.GetString(0)] = new StoredFile(reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetString(4));
    return (folders, files);
  }

  public async Task<Exclusions> LoadExclusionsAsync(CancellationToken ct)
  {
    var movies = new HashSet<int>();
    var series = new HashSet<int>();
    if (!Enabled) return Exclusions.None;
    await using var conn = await OpenAsync(ct);
    // Not there yet only in a dry run against a database no vodlib with exclusions has run on.
    await using (var exists = new Npgsql.NpgsqlCommand("select to_regclass('vod_exclude') is not null", conn))
      if (!(bool)( await exists.ExecuteScalarAsync(ct) )!) return Exclusions.None;
    await using var cmd = new Npgsql.NpgsqlCommand("select kind, tmdb_id from vod_exclude", conn);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      ( reader.GetString(0) == "movie" ? movies : series ).Add(reader.GetInt32(1));
    return new Exclusions(movies, series);
  }

  /// <summary>Folders vod_item remembers for excluded titles, for those whose name lost its id tag or changed.</summary>
  public async Task<IReadOnlyList<string>> LoadExcludedFoldersAsync(CancellationToken ct)
  {
    var folders = new List<string>();
    if (!Enabled) return folders;
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand(
      "select i.folder from vod_item i join vod_exclude x on x.kind = i.kind and x.tmdb_id = i.tmdb_id where i.folder <> ''", conn);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) folders.Add(reader.GetString(0));
    return folders;
  }

  public async Task<IReadOnlyDictionary<string, StreamCheckRecord>> LoadStreamChecksAsync(CancellationToken ct)
  {
    var checks = new Dictionary<string, StreamCheckRecord>(StringComparer.Ordinal);
    if (!Enabled) return checks;
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand("select url_sha, state, status, dead_streak, checked_at from vod_stream_check", conn);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      checks[reader.GetString(0)] = new StreamCheckRecord(
        reader.GetString(1) switch { "alive" => StreamState.Alive, "dead" => StreamState.Dead, _ => StreamState.Unknown },
        reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetInt32(3), reader.GetFieldValue<DateTimeOffset>(4));
    return checks;
  }

  public async Task<DateTimeOffset?> LoadProviderPauseAsync(CancellationToken ct)
  {
    if (!Enabled) return null;
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand("select paused_until from vod_provider_pause where paused_until > now()", conn);
    return await cmd.ExecuteScalarAsync(ct) is DateTime until ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)) : null;
  }

  /// <summary>Stores a pause; one already stored that ends later wins.</summary>
  public async Task SaveProviderPauseAsync(DateTimeOffset until, int status, CancellationToken ct)
  {
    if (!Enabled) return;
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand(
      "insert into vod_provider_pause (id, paused_until, status, set_at) values (1, @until, @status, now()) " +
      "on conflict (id) do update set paused_until = greatest(vod_provider_pause.paused_until, excluded.paused_until), " +
      "status = excluded.status, set_at = excluded.set_at", conn);
    cmd.Parameters.AddWithValue("until", until.UtcDateTime);
    cmd.Parameters.AddWithValue("status", status);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// Marks the .strm URLs a player got a 404 for as dead. Dead answers less than <paramref name="retry"/>
  /// apart count once (a player retries within seconds), and one no newer than what is stored is
  /// ignored, so the same log line can be passed in again. A URL that is in no .strm is ignored too.
  /// </summary>
  /// <returns>The files whose row changed.</returns>
  public async Task<IReadOnlyList<MissingStream>> SavePlaybackMissesAsync(IReadOnlyList<PlaybackMiss> misses, TimeSpan retry, CancellationToken ct)
  {
    var missing = new List<MissingStream>();
    if (!Enabled || misses.Count == 0) return missing;
    // The first 404 of a burst: a later one in it would only push the re-check back.
    var first = misses.GroupBy(m => m.Url, StringComparer.Ordinal).Select(g => g.MinBy(m => m.At)!).ToList();
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand("""
      with hit as (
        select encode(sha256(convert_to(m.url, 'UTF8')), 'hex') as sha, m.url, m.at, min(f.path) as path
          from unnest(@urls, @ats) as m (url, at) join vod_file f on f.strm_url = m.url
         group by m.url, m.at),
      saved as (
        insert into vod_stream_check as c (url_sha, state, status, dead_streak, checked_at, first_dead_at, playback_404_at)
        select sha, 'dead', 404, 1, at, at, at from hit
        on conflict (url_sha) do update set
          state = 'dead', status = 404, checked_at = excluded.checked_at, playback_404_at = excluded.playback_404_at,
          dead_streak = case when c.state = 'dead' then c.dead_streak + 1 else 1 end,
          first_dead_at = case when c.state = 'dead' then coalesce(c.first_dead_at, excluded.checked_at) else excluded.checked_at end
        where excluded.checked_at > c.checked_at + case when c.state = 'dead' then @retry else interval '0' end
        returning c.url_sha, c.dead_streak)
      select h.url, h.path, s.dead_streak from saved s join hit h on h.sha = s.url_sha
      """, conn);
    cmd.Parameters.AddWithValue("urls", first.Select(m => m.Url).ToArray());
    cmd.Parameters.AddWithValue("ats", first.Select(m => m.At.UtcDateTime).ToArray());
    cmd.Parameters.AddWithValue("retry", retry);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) missing.Add(new MissingStream(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
    return missing;
  }

  /// <summary>
  /// Stores checks, and purges old rows even when there are none to store: every pass calls this, and
  /// with the sweeper off it may be the only caller for weeks. Dead and unknown rows not asked about for
  /// 30 days go, so a removed title gets another chance; alive ones are kept for a year, as StreamSweeper needs far longer than 30 days to
  /// get round the library and would otherwise start over on them.
  /// </summary>
  public async Task SaveStreamChecksAsync(IReadOnlyList<StreamCheckResult> results, CancellationToken ct)
  {
    if (!Enabled) return;
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand("""
      insert into vod_stream_check as c (url_sha, state, status, dead_streak, checked_at, first_dead_at, last_alive_at)
      select r.sha, r.state, r.status, case when r.state = 'dead' then 1 else 0 end, now(),
             case when r.state = 'dead' then now() end, case when r.state = 'alive' then now() end
        from unnest(@shas, @states, @statuses) as r (sha, state, status)
      on conflict (url_sha) do update set
        state = excluded.state, status = excluded.status, checked_at = now(),
        dead_streak = case when excluded.state = 'dead' then c.dead_streak + 1 else 0 end,
        first_dead_at = case when excluded.state = 'dead' then coalesce(c.first_dead_at, now()) when excluded.state = 'alive' then null else c.first_dead_at end,
        last_alive_at = case when excluded.state = 'alive' then now() else c.last_alive_at end;
      delete from vod_stream_check where checked_at < now() - case when state = 'alive' then interval '1 year' else interval '30 days' end;
      """, conn);
    cmd.Parameters.AddWithValue("shas", results.Select(r => r.UrlSha).ToArray());
    cmd.Parameters.AddWithValue("states", results.Select(r => r.State.ToString().ToLowerInvariant()).ToArray());
    cmd.Parameters.AddWithValue("statuses", results.Select(r => r.Status).ToArray());
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// The .strm URLs on disk StreamSweeper should ask about next: dead or unknown answers older than
  /// <paramref name="retry"/>, then never checked, then alive answers older than <paramref name="recheck"/>.
  /// </summary>
  public async Task<IReadOnlyList<(string Url, StreamCheckRecord? Previous)>> LoadDueStreamsAsync(
    int limit, TimeSpan retry, TimeSpan recheck, CancellationToken ct)
  {
    var due = new List<(string, StreamCheckRecord?)>();
    if (!Enabled) return due;
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand("""
      with f as (
        select distinct strm_url as url, encode(sha256(convert_to(strm_url, 'UTF8')), 'hex') as sha
          from vod_file where strm_url is not null)
      select f.url, c.state, c.status, c.dead_streak, c.checked_at
        from f left join vod_stream_check c on c.url_sha = f.sha
       where c.url_sha is null
          or (c.state <> 'alive' and c.checked_at < now() - @retry)
          or (c.state = 'alive' and c.checked_at < now() - @recheck)
       order by case when c.state is null then 1 when c.state = 'alive' then 2 else 0 end, c.checked_at, random()
       limit @limit
      """, conn);
    cmd.Parameters.AddWithValue("retry", retry);
    cmd.Parameters.AddWithValue("recheck", recheck);
    cmd.Parameters.AddWithValue("limit", limit);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      due.Add((reader.GetString(0), reader.IsDBNull(1) ? null : new StreamCheckRecord(
        reader.GetString(1) switch { "alive" => StreamState.Alive, "dead" => StreamState.Dead, _ => StreamState.Unknown },
        reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetInt32(3), reader.GetFieldValue<DateTimeOffset>(4))));
    return due;
  }

  public async Task<long?> StartRunAsync(bool dryRun, CancellationToken ct)
  {
    if (!Enabled) return null;
    await using var conn = await OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand("insert into vod_sync_run (dry_run) values (@dry) returning id", conn);
    cmd.Parameters.AddWithValue("dry", dryRun);
    return (long)( await cmd.ExecuteScalarAsync(ct) )!;
  }

  public async Task FailRunAsync(long? runId, string error, CancellationToken ct)
  {
    if (runId is null) return;
    try
    {
      await using var conn = await OpenAsync(ct);
      await using var cmd = new Npgsql.NpgsqlCommand("update vod_sync_run set finished_at = now(), status = 'failed', error = @error where id = @id", conn);
      cmd.Parameters.AddWithValue("id", runId.Value);
      cmd.Parameters.AddWithValue("error", error);
      await cmd.ExecuteNonQueryAsync(ct);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogWarning("Could not mark run {Run} failed: {Error}", runId, ex.Message);
    }
  }

  /// <summary>Records a finished pass. A dry run records only the run and the changes it would make.</summary>
  public async Task FinishRunAsync(long? runId, LibraryPlan plan, WriteResult write, CancellationToken ct)
  {
    if (runId is not { } id) return;
    await using var conn = await OpenAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var copy = await conn.BeginBinaryImportAsync(
      "copy vod_change (run_id, path, item_key, change, old_url, new_url) from stdin (format binary)", ct))
    {
      foreach (var c in write.Changes)
      {
        await copy.StartRowAsync(ct);
        await copy.WriteAsync(id, NpgsqlTypes.NpgsqlDbType.Bigint, ct);
        await copy.WriteAsync(c.Path, ct);
        await WriteNullable(copy, c.ItemKey, ct);
        await copy.WriteAsync(c.Change, ct);
        await WriteNullable(copy, c.OldUrl, ct);
        await WriteNullable(copy, c.NewUrl, ct);
      }
      await copy.CompleteAsync(ct);
    }

    if (!cfg.DryRun)
    {
      await Exec("create temp table in_item (like vod_item including defaults) on commit drop; create temp table in_file (like vod_file including defaults, written boolean not null) on commit drop;");
      await using (var copy = await conn.BeginBinaryImportAsync(
        "copy in_item (item_key, kind, folder, title, year, tmdb_id, status, files) from stdin (format binary)", ct))
      {
        foreach (var i in plan.Items.DistinctBy(i => i.ItemKey))
        {
          await copy.StartRowAsync(ct);
          await copy.WriteAsync(i.ItemKey, ct);
          await copy.WriteAsync(i.Kind, ct);
          await copy.WriteAsync(i.Folder, ct);
          await copy.WriteAsync(i.Title, ct);
          if (i.Year is { } y) await copy.WriteAsync(y, NpgsqlTypes.NpgsqlDbType.Integer, ct); else await copy.WriteNullAsync(ct);
          if (i.TmdbId is { } t) await copy.WriteAsync(t, NpgsqlTypes.NpgsqlDbType.Integer, ct); else await copy.WriteNullAsync(ct);
          await copy.WriteAsync(i.Status, ct);
          await copy.WriteAsync(i.Files, NpgsqlTypes.NpgsqlDbType.Integer, ct);
        }
        await copy.CompleteAsync(ct);
      }
      var writtenPaths = write.Changes.Where(c => c.Change != "deleted").Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
      // A file that could not be written keeps no row, so the next pass checks it again.
      var failedPaths = write.FailedPaths.ToHashSet(StringComparer.Ordinal);
      await using (var copy = await conn.BeginBinaryImportAsync(
        "copy in_file (path, item_key, sha256, strm_url, identity_sha, written) from stdin (format binary)", ct))
      {
        foreach (var (path, file) in plan.Files)
        {
          if (failedPaths.Contains(path)) continue;
          await copy.StartRowAsync(ct);
          await copy.WriteAsync(path, ct);
          await copy.WriteAsync(file.ItemKey, ct);
          // A kept .nfo still holds what was written before; record that, not the new content.
          await copy.WriteAsync(write.KeptAsIs.GetValueOrDefault(path) ?? LibraryWriter.Sha256(file.Content), ct);
          await WriteNullable(copy, path.EndsWith(".strm", StringComparison.Ordinal) ? file.Content.Trim() : null, ct);
          await WriteNullable(copy, file.Identity is { } identity ? LibraryWriter.Sha256(identity) : null, ct);
          await copy.WriteAsync(writtenPaths.Contains(path), ct);
        }
        await copy.CompleteAsync(ct);
      }
      await Exec("""
        insert into vod_item as v (item_key, kind, folder, title, year, tmdb_id, status, files)
        select item_key, kind, folder, title, year, tmdb_id, status, files from in_item
        on conflict (item_key) do update set
          folder = case when excluded.folder = '' then v.folder else excluded.folder end,
          title = excluded.title, year = excluded.year, tmdb_id = coalesce(excluded.tmdb_id, v.tmdb_id),
          status = excluded.status, files = excluded.files, last_seen = now(), removed_at = null,
          changed_at = case when (v.folder, v.status, v.files) is distinct from (excluded.folder, excluded.status, excluded.files)
                            then now() else v.changed_at end;

        update vod_item v set status = 'removed', removed_at = now(), changed_at = now()
         where status <> 'removed' and not exists (select 1 from in_item i where i.item_key = v.item_key);

        insert into vod_file as f (path, item_key, sha256, strm_url, identity_sha)
        select path, item_key, sha256, strm_url, identity_sha from in_file
        on conflict (path) do update set
          item_key = excluded.item_key, sha256 = excluded.sha256, strm_url = excluded.strm_url,
          identity_sha = excluded.identity_sha, last_seen = now();

        update vod_file f set last_written = now() from in_file i where i.path = f.path and i.written;
        """);
      await using (var cmd = new Npgsql.NpgsqlCommand("delete from vod_file where path = any(@paths)", conn, tx))
      {
        cmd.Parameters.AddWithValue("paths", write.DeletedPaths.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
      }
    }

    await using (var cmd = new Npgsql.NpgsqlCommand("""
      update vod_sync_run set finished_at = now(), status = 'ok', written = @written, unchanged = @unchanged,
        deleted = @deleted, held_back = @held, stats = @stats::jsonb
       where id = @id;
      delete from vod_sync_run where started_at < now() - interval '90 days';
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue("id", id);
      cmd.Parameters.AddWithValue("written", write.Written);
      cmd.Parameters.AddWithValue("unchanged", write.Unchanged);
      cmd.Parameters.AddWithValue("deleted", write.Deleted);
      cmd.Parameters.AddWithValue("held", write.DeletesHeldBack.ToArray());
      cmd.Parameters.AddWithValue("stats", JsonSerializer.Serialize(plan.Stats));
      await cmd.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);

    async Task Exec(string sql)
    {
      await using var cmd = new Npgsql.NpgsqlCommand(sql, conn, tx);
      await cmd.ExecuteNonQueryAsync(ct);
    }
  }

  /// <summary>
  /// Replaces the catalog xcproxy serves with this pass's: every movie and series TMDb did not
  /// rule out, with the episodes in their final numbering. A kind the lists had none of keeps
  /// the rows it had (a failed or empty list must not empty TiviMate).
  /// A title whose stream is dead (<paramref name="isDead"/>, from the stream check) is served from
  /// its next live variant, and left out when it has none; a series left with no episodes goes too.
  /// </summary>
  public async Task<(int Movies, int Series, int Episodes)> PublishCatalogAsync(long? runId, CatalogView catalog, Func<string, bool> isDead,
    LibraryPlan plan, CancellationToken ct)
  {
    var lib = catalog.Library;
    // One row per id. StableId is 31 bits of an MD5, so ~60k movies give about one collision
    // (two titles, one stream id); like MoviesById, the first in list order wins.
    var served = lib.Movies.Where(m => !catalog.MovieMissing(m) && !plan.ExcludedMovieIds.Contains(m.StreamId)).ToList();
    var movies = served.DistinctBy(m => m.StreamId).ToList();
    if (served.Count > movies.Count)
      logger.LogInformation("{Count} movies share a stream id (StableId collision) with another title; the catalog keeps the first", served.Count - movies.Count);
    var live = CatalogStreams.Filter(movies,
      lib.Series.Where(s => !catalog.SeriesMissing(s) && !plan.ExcludedSeriesIds.Contains(s.SeriesId)).DistinctBy(s => s.SeriesId).ToList(),
      s => catalog.Episodes.GetValueOrDefault(s.SeriesId), isDead);
    if (live.Stats.Changed)
      logger.LogInformation("Catalog without dead streams: {@Stats}", live.Stats);
    movies = live.Movies.ToList();
    var series = live.Series.ToList();
    await using var conn = await OpenAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    var episodeCount = 0;

    if (movies.Count > 0)
    {
      await Exec("truncate vod_catalog_movie");
      await using var copy = await conn.BeginBinaryImportAsync(
        "copy vod_catalog_movie (stream_id, title, year, tmdb_id, item, meta) from stdin (format binary)", ct);
      foreach (var m in movies)
      {
        var md = catalog.MovieMeta.GetValueOrDefault(m.StreamId);
        await copy.StartRowAsync(ct);
        await copy.WriteAsync(m.StreamId, NpgsqlTypes.NpgsqlDbType.Integer, ct);
        await copy.WriteAsync(m.Title, ct);
        await WriteNullable(copy, m.Year, ct);
        await WriteNullable(copy, md is { TmdbId: > 0 } ? md.TmdbId : m.TmdbId, ct);
        await copy.WriteAsync(CatalogJson.Serialize(m with { Files = [] }), NpgsqlTypes.NpgsqlDbType.Jsonb, ct);
        await WriteJson(copy, md, ct);
      }
      await copy.CompleteAsync(ct);
    }
    else logger.LogWarning("The lists had no movies; the catalog keeps last pass's");

    if (series.Count > 0)
    {
      await Exec("truncate vod_catalog_series, vod_catalog_series_alias, vod_catalog_episode");
      await using (var copy = await conn.BeginBinaryImportAsync(
        "copy vod_catalog_series (series_id, name, name_suffix, tmdb_id, item, meta) from stdin (format binary)", ct))
      {
        foreach (var s in series)
        {
          var md = catalog.SeriesMeta.GetValueOrDefault(s.SeriesId);
          await copy.StartRowAsync(ct);
          await copy.WriteAsync(s.SeriesId, NpgsqlTypes.NpgsqlDbType.Integer, ct);
          await copy.WriteAsync(s.Name, ct);
          await copy.WriteAsync(lib.SeriesNameSuffix.GetValueOrDefault(s.SeriesId, ""), ct);
          await WriteNullable(copy, md?.TmdbId ?? s.TmdbId, ct);
          await copy.WriteAsync(CatalogJson.Serialize(s with { Episodes = [] }), NpgsqlTypes.NpgsqlDbType.Jsonb, ct);
          await WriteJson(copy, md, ct);
        }
        await copy.CompleteAsync(ct);
      }
      var servedSeries = series.Select(s => s.SeriesId).ToHashSet();
      await using (var copy = await conn.BeginBinaryImportAsync(
        "copy vod_catalog_series_alias (alias_id, series_id) from stdin (format binary)", ct))
      {
        foreach (var (alias, s) in lib.SeriesById)
        {
          if (alias == s.SeriesId || !servedSeries.Contains(s.SeriesId)) continue;
          await copy.StartRowAsync(ct);
          await copy.WriteAsync(alias, NpgsqlTypes.NpgsqlDbType.Integer, ct);
          await copy.WriteAsync(s.SeriesId, NpgsqlTypes.NpgsqlDbType.Integer, ct);
        }
        await copy.CompleteAsync(ct);
      }
      await using (var copy = await conn.BeginBinaryImportAsync(
        "copy vod_catalog_episode (id, series_id, season, episode, item, meta) from stdin (format binary)", ct))
      {
        var ids = new HashSet<int>();
        foreach (var s in series)
        {
          foreach (var r in live.Episodes[s.SeriesId])
          {
            if (!ids.Add(r.Item.Id)) continue;
            episodeCount++;
            await copy.StartRowAsync(ct);
            await copy.WriteAsync(r.Item.Id, NpgsqlTypes.NpgsqlDbType.Integer, ct);
            await copy.WriteAsync(s.SeriesId, NpgsqlTypes.NpgsqlDbType.Integer, ct);
            await copy.WriteAsync(r.Season, NpgsqlTypes.NpgsqlDbType.Integer, ct);
            await copy.WriteAsync(r.Episode, NpgsqlTypes.NpgsqlDbType.Integer, ct);
            await copy.WriteAsync(CatalogJson.Serialize(r.Item with { Files = [] }), NpgsqlTypes.NpgsqlDbType.Jsonb, ct);
            await WriteJson(copy, r.Meta, ct);
          }
        }
        await copy.CompleteAsync(ct);
      }
    }
    else logger.LogWarning("The lists had no series; the catalog keeps last pass's");

    // Rows kept from an earlier pass (above) can still name an excluded title.
    await using (var cmd = new Npgsql.NpgsqlCommand("""
      delete from vod_catalog_movie where tmdb_id = any(@movies);
      delete from vod_catalog_episode where series_id in (select series_id from vod_catalog_series where tmdb_id = any(@series));
      delete from vod_catalog_series_alias where series_id in (select series_id from vod_catalog_series where tmdb_id = any(@series));
      delete from vod_catalog_series where tmdb_id = any(@series);
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue("movies", plan.Excluded.Movies.ToArray());
      cmd.Parameters.AddWithValue("series", plan.Excluded.Series.ToArray());
      await cmd.ExecuteNonQueryAsync(ct);
    }

    await using (var cmd = new Npgsql.NpgsqlCommand("""
      insert into vod_catalog_state (id, published_at, run_id, movies, series, episodes)
      select 1, now(), @run, (select count(*) from vod_catalog_movie), (select count(*) from vod_catalog_series),
             (select count(*) from vod_catalog_episode)
      on conflict (id) do update set published_at = excluded.published_at, run_id = excluded.run_id,
        movies = excluded.movies, series = excluded.series, episodes = excluded.episodes
      """, conn, tx))
    {
      cmd.Parameters.Add(new Npgsql.NpgsqlParameter("run", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)runId ?? DBNull.Value });
      await cmd.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return (movies.Count, series.Count, episodeCount);

    async Task Exec(string sql)
    {
      await using var cmd = new Npgsql.NpgsqlCommand(sql, conn, tx);
      await cmd.ExecuteNonQueryAsync(ct);
    }
  }

  static async Task WriteNullable(Npgsql.NpgsqlBinaryImporter copy, int? value, CancellationToken ct)
  {
    if (value is { } v) await copy.WriteAsync(v, NpgsqlTypes.NpgsqlDbType.Integer, ct);
    else await copy.WriteNullAsync(ct);
  }

  static async Task WriteJson<T>(Npgsql.NpgsqlBinaryImporter copy, T? value, CancellationToken ct) where T : class
  {
    if (value is null) await copy.WriteNullAsync(ct);
    else await copy.WriteAsync(CatalogJson.Serialize(value), NpgsqlTypes.NpgsqlDbType.Jsonb, ct);
  }

  static async Task WriteNullable(Npgsql.NpgsqlBinaryImporter copy, string? value, CancellationToken ct)
  {
    if (value is null) await copy.WriteNullAsync(ct);
    else await copy.WriteAsync(value, ct);
  }

  async Task<Npgsql.NpgsqlConnection> OpenAsync(CancellationToken ct)
  {
    var conn = new Npgsql.NpgsqlConnection(cfg.PostgresConnectionString);
    await conn.OpenAsync(ct);
    return conn;
  }
}

// ============================================
// JELLYFIN: ask for a scan of what changed
// ============================================

public sealed class JellyfinNotifier(IHttpClientFactory http, VodLibConfiguration cfg, ILogger<JellyfinNotifier> logger)
{
  public const string Name = "jellyfin";
  const int BatchSize = 200; // paths per /Library/Media/Updated request
  const int MaxPaths = 5000; // above this (a first fill), the two library roots are scanned instead

  public bool Enabled => cfg.JellyfinUrl.Length > 0 && cfg.JellyfinApiKey.Length > 0;

  public async Task NotifyAsync(IReadOnlyCollection<string> changedFolders, CancellationToken ct)
  {
    if (!Enabled || changedFolders.Count == 0 || cfg.DryRun) return;
    // Jellyfin mounts the volume at the same path, so these are its paths too.
    List<string> paths = changedFolders.Count > MaxPaths
      ? [cfg.MoviesRoot, cfg.SeriesRoot]
      : changedFolders.Select(f => Path.Combine(cfg.LibraryDirectory, f)).ToList();
    // Only the folders that changed: Jellyfin re-reads those items and nothing else.
    var sent = 0;
    foreach (var batch in paths.Chunk(BatchSize))
    {
      var body = new { Updates = batch.Select(p => new { Path = p, UpdateType = Directory.Exists(p) ? "Modified" : "Deleted" }) };
      using var request = new HttpRequestMessage(HttpMethod.Post, cfg.JellyfinUrl + "/Library/Media/Updated") { Content = JsonContent.Create(body) };
      // X-Emby-Token is answered with 401 here; the MediaBrowser scheme works.
      request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{cfg.JellyfinApiKey}\"");
      try
      {
        using var response = await http.CreateClient(Name).SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
          logger.LogWarning("Jellyfin scan request answered {Status}", (int)response.StatusCode);
          return;
        }
        sent += batch.Length;
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        logger.LogWarning("Jellyfin scan request failed: {Error}", ex.Message);
        return;
      }
    }
    logger.LogInformation("Asked Jellyfin to scan {Count} path(s)", sent);
  }
}

// ============================================
// TUNARR: the VOD catalog as Remote Streams and playlists
// ============================================

/// <summary>One movie of the catalog, as far as Tunarr needs it. Runtime is in minutes.</summary>
/// <param name="Known">False: the catalog has no TMDb record of it, so this pass's lookup failed.</param>
/// <param name="LastTmdbId">The TMDb id an earlier pass matched it to (vod_item); used while not Known.</param>
/// <param name="MatchKey">vodlib's own identity of the movie, for one that has no TMDb id.</param>
public sealed record TunarrFilm(
  int StreamId, int? TmdbId, string Title, int? Year, string? ReleaseDate, string? Overview, string? PosterPath,
  int? Runtime, string Ext, string Quality, string Source, bool Known = true, int? LastTmdbId = null, string? MatchKey = null);

/// <summary>One episode of the catalog with what its show contributes. Runtime is TMDb's for this episode, in minutes.</summary>
/// <param name="TmdbId">The show's; 0: it has none.</param>
/// <param name="Known">False: no TMDb record of this episode; its season's lookup failed, or TMDb does not list it.</param>
/// <param name="ShowKnown">False: no TMDb record of the show, so this pass's lookup failed.</param>
/// <param name="LastTmdbId">The TMDb id an earlier pass matched the show to (vod_item); used while not ShowKnown.</param>
/// <param name="AirDate">A dated episode's (yyyy-MM-dd), from the provider's listing: there with or without TMDb.</param>
public sealed record TunarrEpisode(
  int EpisodeId, int TmdbId, string Show, int? Year, int Season, int Episode, string? Name, string? Overview,
  string? ImagePath, int? Runtime, string Ext, bool Known = true, bool ShowKnown = true, int? LastTmdbId = null, string? AirDate = null);

/// <summary>TMDb's franchise of a movie.</summary>
public sealed record FilmCollection(int Id, string Name);

/// <summary>TMDb ids of what Jellyfin's own movie and TV libraries hold: those are not sent to Tunarr.</summary>
public sealed record LocalTitles(IReadOnlySet<int> Movies, IReadOnlySet<int> Series);

/// <summary>What Tunarr should hold for one movie or episode. StreamUrl is xcproxy's, which redirects to the provider.</summary>
/// <param name="FilmTitle">A movie's title without the year, and with ReleaseDate its place in the movie playlists.</param>
/// <param name="Known">It was made from TMDb's record of this very movie or episode.</param>
/// <param name="AirDate">A dated episode's: finds it again when its stream id and its numbering have both changed.</param>
public sealed record TunarrProgram(string Key, string Title, string? Description, string? ThumbnailUrl, string StreamUrl, long DurationMs,
  string? FilmTitle = null, string? ReleaseDate = null, bool Known = true, string? AirDate = null)
{
  [JsonIgnore]
  public string Hash => LibraryWriter.Sha256($"{Title}\n{Description}\n{ThumbnailUrl}\n{StreamUrl}\n{DurationMs}\n{FilmTitle}\n{ReleaseDate}\n{Known}\n{AirDate}");
}

/// <summary>A Tunarr playlist (a "custom show" in its API).</summary>
/// <param name="Members">Program keys, in playing order.</param>
/// <param name="MinToCreate">A playlist is only made with at least this many members; one that exists stays until it is empty.</param>
public sealed record TunarrList(string Key, string Name, IReadOnlyList<string> Members, int MinToCreate = 1);

public sealed record TunarrContentCounts(
  int Shows, int Seasons, int Episodes, int Movies, int LocalShows, int LocalMovies, int ExcludedShows, int ExcludedMovies,
  int EstimatedRuntimes, int LeftOutNoRuntime,
  /// <summary>Titles TMDb could not be asked about this time, kept in Tunarr as they were.</summary>
  int KeptWithoutMetadata);

public sealed record TunarrContent(
  IReadOnlyDictionary<string, TunarrProgram> Programs,
  /// <summary>Season and decade playlists; franchises follow once their movies' collections are known.</summary>
  IReadOnlyList<TunarrList> Lists,
  /// <summary>The movies that are sent and have a TMDb id, for the franchise playlists.</summary>
  IReadOnlyList<(string Key, int TmdbId, string Title, string? ReleaseDate)> Films,
  TunarrContentCounts Counts,
  /// <summary>The stored programs under the keys their titles have now: what Programs is compared with.</summary>
  Dictionary<string, StoredProgram> Stored,
  /// <summary>How the rows of vod_tunarr_program have to be renamed to match Stored.</summary>
  IReadOnlyList<ProgramMove> Moves);

/// <summary>A program vodlib made. ProgramId is empty while its POST has not been confirmed.</summary>
/// <param name="Sent">What was last sent: its address finds an unconfirmed one again, and the rest stands in for metadata TMDb fails to give.</param>
public sealed record StoredProgram(string ProgramId, string? Hash, TunarrProgram? Sent = null);

/// <summary>A playlist vodlib made. ShowId is empty while its POST has not been confirmed.</summary>
public sealed record StoredList(string ShowId, string Name, string? Hash, int Members);

/// <summary>A stored program's row changing its key. It keeps its Tunarr id.</summary>
public sealed record ProgramMove(string From, string To);

public sealed record ProgramChanges(IReadOnlyList<TunarrProgram> Create, IReadOnlyList<TunarrProgram> Update, IReadOnlyList<string> Delete, int Unchanged);

public sealed record ListWrite(string Key, string Name, IReadOnlyList<(string ProgramId, long DurationMs)> Members, string Hash, string ShowId);

public sealed record ListChanges(IReadOnlyList<ListWrite> Create, IReadOnlyList<ListWrite> Update, IReadOnlyList<string> Delete, int Unchanged);

/// <summary>What to create, update and delete in Tunarr. No IO: catalog rows and stored state in, changes out.</summary>
public static class TunarrPlanner
{
  const string ImageBase = "https://image.tmdb.org/t/p/w500";
  /// <summary>Stands in for the Xtream login in the stream address; xcproxy ignores both.</summary>
  const string Login = "vodlib/vodlib";
  /// <summary>Key prefix of a stored program whose key another one took over: nothing wants it, so it is deleted.</summary>
  const string Gone = "gone:";

  /// <summary>
  /// A stored program belongs to its stream: when TMDb renumbers or rematches a title, or gives a
  /// movie its id, the program moves to the new key (see <see cref="Rekey"/>) and is updated there.
  /// A failed TMDb lookup leaves a title in the catalog without its metadata, and sometimes without
  /// its id or its final numbering. Such a title has not left: if it is in Tunarr already it keeps
  /// its key and what was last sent (<paramref name="stored"/>), found by its stream, its last id,
  /// or for a dated episode its show and air date.
  /// </summary>
  public static TunarrContent Build(VodLibConfiguration cfg, IReadOnlyList<TunarrFilm> films, IReadOnlyList<TunarrEpisode> episodes,
    LocalTitles local, Exclusions excluded, IReadOnlyDictionary<string, StoredProgram>? stored = null, IReadOnlyDictionary<string, StoredList>? storedLists = null)
  {
    var programs = new Dictionary<string, TunarrProgram>(StringComparer.Ordinal);
    var lists = new List<TunarrList>();
    var sent = new List<(string Key, int? TmdbId, string Title, string? ReleaseDate)>();
    int estimated = 0, leftOut = 0, localMovies = 0, excludedMovies = 0, localShows = 0, excludedShows = 0, shows = 0, seasons = 0, episodeCount = 0, kept = 0;

    stored ??= new Dictionary<string, StoredProgram>();
    var catalog = films.Select(f => $"movie/{f.StreamId}").Concat(episodes.Select(e => $"series/{e.EpisodeId}")).ToHashSet(StringComparer.Ordinal);
    var byStream = new Dictionary<string, string>(StringComparer.Ordinal);
    // Dated episodes whose stream is gone: their replacement is recognised by show and air date.
    var byAirDate = new Dictionary<(int Show, string AirDate), string>();
    foreach (var (key, s) in stored.OrderBy(s => s.Key, StringComparer.Ordinal))
    {
      if (s.Sent is not { } p || key.StartsWith(Gone, StringComparison.Ordinal)) continue;
      byStream.TryAdd(StreamOf(p.StreamUrl), key);
      if (p.AirDate is { } aired && !catalog.Contains(StreamOf(p.StreamUrl)) && ShowOf(key) is { } show) byAirDate.TryAdd((show, aired), key);
    }

    string FilmKey(TunarrFilm f)
    {
      if (!f.Known && byStream.TryGetValue($"movie/{f.StreamId}", out var key)) return key;
      return (f.Known ? f.TmdbId : f.LastTmdbId ?? f.TmdbId) is { } t ? $"movie:{t}" : "movie:" + (f.MatchKey ?? $"s{f.StreamId}");
    }

    // Catalog entries of one movie (two provider listings) are one program: the best of them.
    int Rank(TunarrFilm f) => Titles.Rank(f.Quality, cfg.PreferredQualities) * 100 + Titles.Rank(f.Source, cfg.PreferredSources);
    // Numbers TMDb lists an episode of this catalog under: no other file is put back on one.
    var listed = episodes.Where(e => e.Known).Select(e => $"series:{e.TmdbId}:{e.Season}:{e.Episode}").ToHashSet(StringComparer.Ordinal);
    // Which key each catalog entry has now.
    var movieGroups = films.GroupBy(FilmKey).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
    var placed = episodes.Select(Place).Where(e => e.TmdbId > 0).ToList();
    var keyOfStream = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var group in movieGroups)
      foreach (var f in group) keyOfStream[$"movie/{f.StreamId}"] = group.Key;
    var keyOfAirDate = new Dictionary<(int Show, string AirDate), string>();
    foreach (var e in placed.OrderBy(e => e.EpisodeId))
    {
      var key = $"series:{e.TmdbId}:{e.Season}:{e.Episode}";
      keyOfStream[$"series/{e.EpisodeId}"] = key;
      if (e.AirDate is { } aired) keyOfAirDate.TryAdd((e.TmdbId, aired), key);
    }
    var (rows, moves) = Rekey(stored, keyOfStream, keyOfAirDate, listed);
    TunarrProgram? Before(string key) => rows.GetValueOrDefault(key)?.Sent;

    foreach (var group in movieGroups)
    {
      int? tmdb = int.TryParse(group.Key["movie:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : null;
      if (excluded.Movie(tmdb)) { excludedMovies++; continue; }
      if (tmdb is { } id && local.Movies.Contains(id)) { localMovies++; continue; }
      var before = Before(group.Key);
      var ranked = group.OrderBy(Rank).ThenBy(f => f.StreamId).ToList();
      var film = ranked[0];
      if (!film.Known && before is not null)
      {
        programs[group.Key] = before with { StreamUrl = Url(cfg, "movie", film.StreamId, film.Ext) };
        sent.Add((group.Key, tmdb, before.FilmTitle ?? before.Title, before.ReleaseDate));
        kept++;
        continue;
      }
      if (!film.Known) film = ranked.FirstOrDefault(f => f.Known) ?? film;
      // Tunarr needs a length up front, and a movie has nothing to estimate it from but the one it had.
      if ((film.Runtime is > 0 and var minutes ? minutes * 60_000L : before?.DurationMs) is not { } duration) { leftOut++; continue; }
      var title = Clean(film.Title);
      var year = LibraryPlanner.YearOf(film.ReleaseDate) ?? film.Year;
      programs[group.Key] = new TunarrProgram(group.Key, title + (year is { } y ? $" ({y})" : ""), Text(film.Overview), Image(film.PosterPath),
        Url(cfg, "movie", film.StreamId, film.Ext), duration, title, film.ReleaseDate);
      sent.Add((group.Key, tmdb, title, film.ReleaseDate));
    }

    // Without its show's or season's metadata an episode can lack the show's id, and a dated one its
    // season and number: it takes those of the program its stream already is. Not if the lookup
    // worked and TMDb now lists another file under that number: the two are different episodes.
    TunarrEpisode Place(TunarrEpisode e)
    {
      if (e.Known) return e;
      if (byStream.TryGetValue($"series/{e.EpisodeId}", out var key) && key.Split(':') is [_, var show, var season, var episode])
      {
        var id = int.Parse(show, CultureInfo.InvariantCulture);
        if (!e.ShowKnown || (id == e.TmdbId && stored[key].Sent!.Known && !listed.Contains(key))) return At(key);
      }
      var own = e.ShowKnown ? e.TmdbId : e.LastTmdbId ?? e.TmdbId;
      // A new stream id as well: the stored program of the same show and air date.
      if (e.AirDate is { } aired && byAirDate.TryGetValue((own, aired), out var same) && !(e.ShowKnown && listed.Contains(same))) return At(same);
      return e with { TmdbId = own };

      TunarrEpisode At(string at)
      {
        var part = at.Split(':').Skip(1).Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        return e with { TmdbId = part[0], Season = part[1], Episode = part[2] };
      }
    }

    foreach (var show in placed.GroupBy(e => e.TmdbId).OrderBy(g => g.Key))
    {
      if (excluded.Show(show.Key)) { excludedShows++; continue; }
      if (local.Series.Contains(show.Key)) { localShows++; continue; }
      // No runtime for an episode: the longest in its season, else in its show. Too long only
      // leaves the channel's filler at the end; too short would cut the ending off.
      var longestInShow = show.Max(e => e.Runtime is > 0 ? e.Runtime : null);
      var named = show.FirstOrDefault(e => e.ShowKnown);
      var first = named ?? show.First();
      var name = Clean(first.Show);
      var listName = name + (first.Year is { } y ? $" ({y})" : "");
      var any = false;
      foreach (var season in show.GroupBy(e => e.Season).OrderBy(g => g.Key))
      {
        var longestInSeason = season.Max(e => e.Runtime is > 0 ? e.Runtime : null);
        var members = new List<string>();
        foreach (var number in season.GroupBy(e => e.Episode).OrderBy(g => g.Key))
        {
          var key = $"series:{show.Key}:{season.Key}:{number.Key}";
          var before = Before(key);
          var e = number.OrderByDescending(x => x.Known)
            .ThenByDescending(x => !x.Known && before is not null && StreamOf(before.StreamUrl) == $"series/{x.EpisodeId}").ThenBy(x => x.EpisodeId).First();
          var url = Url(cfg, "series", e.EpisodeId, e.Ext);
          if (before is not null && (!e.ShowKnown || (!e.Known && before.Known)))
          {
            programs[key] = before with { StreamUrl = url };
            members.Add(key);
            kept++;
            continue;
          }
          long duration;
          if (e.Runtime is > 0) duration = e.Runtime.Value * 60_000L;
          else
          {
            // Never less than it had: the longer episodes may be the ones whose lookup failed.
            duration = Math.Max((longestInSeason ?? longestInShow ?? 0) * 60_000L, before?.DurationMs ?? 0);
            if (duration == 0) { leftOut++; continue; }
            estimated++;
          }
          // The guide shows only the title, so the show and the number are in it.
          var title = $"{name} S{e.Season:00}E{e.Episode:00}" + (string.IsNullOrWhiteSpace(e.Name) ? "" : " - " + Clean(e.Name));
          programs[key] = new TunarrProgram(key, title, Text(e.Overview), Image(e.ImagePath), url, duration, Known: e.Known, AirDate: e.AirDate);
          members.Add(key);
        }
        if (members.Count == 0) continue;
        var listKey = $"season:{show.Key}:{season.Key}";
        // The provider's name for the show is not TMDb's: keep the playlist's. The [tmdbid-] is put back below.
        var oldName = named is null ? storedLists?.GetValueOrDefault(listKey)?.Name.Replace($" [tmdbid-{show.Key}]", "") : null;
        lists.Add(new TunarrList(listKey, oldName ?? $"{listName} S{season.Key:00}", members));
        seasons++;
        episodeCount += members.Count;
        any = true;
      }
      if (any) shows++;
    }

    // Two shows of one name and year: the TMDb id tells their playlists apart.
    var clashes = lists.GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g).Select(l => l.Key).ToHashSet();
    for (var i = 0; i < lists.Count; i++)
      if (clashes.Contains(lists[i].Key))
        lists[i] = lists[i] with { Name = $"{lists[i].Name} [tmdbid-{lists[i].Key.Split(':')[1]}]" };

    // A movie with no release date is in no decade.
    foreach (var decade in sent.Where(f => LibraryPlanner.YearOf(f.ReleaseDate) is not null)
      .GroupBy(f => LibraryPlanner.YearOf(f.ReleaseDate)!.Value / 10 * 10).OrderBy(g => g.Key))
      lists.Add(new TunarrList($"decade:{decade.Key}", $"Movies {decade.Key}s",
        decade.OrderBy(f => f.Title, StringComparer.InvariantCultureIgnoreCase).ThenBy(f => f.ReleaseDate, StringComparer.Ordinal)
          .ThenBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key).ToList()));

    return new TunarrContent(programs, lists,
      sent.Where(f => f.TmdbId is not null).Select(f => (f.Key, f.TmdbId!.Value, f.Title, f.ReleaseDate)).ToList(),
      new TunarrContentCounts(shows, seasons, episodeCount, sent.Count, localShows, localMovies, excludedShows, excludedMovies, estimated, leftOut, kept),
      rows, moves);
  }

  /// <summary>
  /// Moves each stored program to the key its stream has now; a dated episode whose stream is gone,
  /// to the key its show and air date have now. A key holds one program: the one already there if it
  /// is still that stream, else the one arriving. A program whose key was taken and that goes nowhere
  /// is put aside as <c>gone:</c> and deleted. All moves are made at once, so two can swap keys.
  /// A program that leaves a <paramref name="listed"/> number for one that is not is no longer
  /// TMDb's record of it, so what was sent is not kept: it is made again from the catalog.
  /// </summary>
  static (Dictionary<string, StoredProgram> Rows, IReadOnlyList<ProgramMove> Moves) Rekey(IReadOnlyDictionary<string, StoredProgram> stored,
    IReadOnlyDictionary<string, string> keyOfStream, IReadOnlyDictionary<(int Show, string AirDate), string> keyOfAirDate,
    IReadOnlySet<string> listed)
  {
    var claims = new List<(string From, string To, int Rank)>();
    foreach (var (key, s) in stored)
    {
      if (s.Sent is not { } p || key.StartsWith(Gone, StringComparison.Ordinal)) continue;
      var byStream = keyOfStream.TryGetValue(StreamOf(p.StreamUrl), out var to);
      if (!byStream && !(p.AirDate is { } aired && ShowOf(key) is { } show && keyOfAirDate.TryGetValue((show, aired), out to))) continue;
      claims.Add((key, to!, (byStream ? 0 : 2) + (to == key ? 0 : 1)));
    }
    var winners = claims.GroupBy(c => c.To, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Rank).ThenBy(c => c.From, StringComparer.Ordinal).First().From, StringComparer.Ordinal);
    var arriving = winners.Where(w => w.Key != w.Value).ToDictionary(w => w.Value, w => w.Key, StringComparer.Ordinal);

    var rows = new Dictionary<string, StoredProgram>(StringComparer.Ordinal);
    var moves = new List<ProgramMove>();
    foreach (var (key, s) in stored.OrderBy(s => s.Key, StringComparer.Ordinal))
    {
      var to = arriving.GetValueOrDefault(key)
        ?? (winners.TryGetValue(key, out var winner) && winner != key ? Gone + (s.ProgramId.Length > 0 ? s.ProgramId : key) : key);
      if (to == key) { rows[key] = s; continue; }
      rows[to] = s with { Sent = s.Sent is { } p ? p with { Key = to, Known = p.Known && (!listed.Contains(key) || listed.Contains(to)) } : null };
      moves.Add(new ProgramMove(key, to));
    }
    return (rows, moves);
  }

  /// <summary>One playlist per TMDb collection, in release order; undated films last.</summary>
  public static IReadOnlyList<TunarrList> Franchises(
    IReadOnlyList<(string Key, int TmdbId, string Title, string? ReleaseDate)> films, IReadOnlyDictionary<int, FilmCollection> collections) =>
    films.Where(f => collections.ContainsKey(f.TmdbId))
      .GroupBy(f => collections[f.TmdbId].Id)
      .OrderBy(g => g.Key)
      .Select(g => new TunarrList($"collection:{g.Key}", Clean(collections[g.First().TmdbId].Name),
        g.OrderBy(f => string.IsNullOrEmpty(f.ReleaseDate)).ThenBy(f => f.ReleaseDate, StringComparer.Ordinal)
          .ThenBy(f => f.Title, StringComparer.InvariantCultureIgnoreCase).Select(f => f.Key).ToList(), MinToCreate: 2))
      .ToList();

  public static ProgramChanges DiffPrograms(IReadOnlyDictionary<string, TunarrProgram> wanted, IReadOnlyDictionary<string, StoredProgram> stored)
  {
    var create = new List<TunarrProgram>();
    var update = new List<TunarrProgram>();
    var unchanged = 0;
    foreach (var p in wanted.Values.OrderBy(p => p.Key, StringComparer.Ordinal))
    {
      if (stored.GetValueOrDefault(p.Key) is not { ProgramId.Length: > 0 } s) create.Add(p);
      else if (s.Hash != p.Hash) update.Add(p);
      else unchanged++;
    }
    return new ProgramChanges(create, update, stored.Keys.Where(k => !wanted.ContainsKey(k)).Order(StringComparer.Ordinal).ToList(), unchanged);
  }

  /// <param name="stored">The programs as they are now, after this run's program changes.</param>
  public static ListChanges DiffLists(IReadOnlyList<TunarrList> wanted, IReadOnlyDictionary<string, TunarrProgram> programs,
    IReadOnlyDictionary<string, StoredProgram> stored, IReadOnlyDictionary<string, StoredList> storedLists)
  {
    var create = new List<ListWrite>();
    var update = new List<ListWrite>();
    var keep = new HashSet<string>(StringComparer.Ordinal);
    var unchanged = 0;
    foreach (var list in wanted)
    {
      var existing = storedLists.GetValueOrDefault(list.Key) is { ShowId.Length: > 0 } s ? s : null;
      if (existing is null && list.Members.Count < list.MinToCreate) continue;
      keep.Add(list.Key);
      var members = list.Members
        .Where(k => stored.GetValueOrDefault(k) is { ProgramId.Length: > 0 })
        .Select(k => (stored[k].ProgramId, programs[k].DurationMs))
        .ToList();
      // Nothing of it is in Tunarr yet (or could not be made): leave the playlist as it is.
      if (members.Count == 0 || (existing is null && members.Count < list.MinToCreate)) continue;
      var hash = LibraryWriter.Sha256(list.Name + "\n" + string.Join("\n", members.Select(m => $"{m.ProgramId}:{m.DurationMs}")));
      if (existing is null) create.Add(new ListWrite(list.Key, list.Name, members, hash, ""));
      else if (existing.Hash != hash) update.Add(new ListWrite(list.Key, list.Name, members, hash, existing.ShowId));
      else unchanged++;
    }
    // Not wanted any more: none of its titles is left.
    return new ListChanges(create, update, storedLists.Keys.Where(k => !keep.Contains(k)).Order(StringComparer.Ordinal).ToList(), unchanged);
  }

  static string Url(VodLibConfiguration cfg, string kind, int id, string ext) =>
    $"{cfg.XcProxyUrl}/{kind}/{Login}/{id}" + (ext.Length > 0 ? "." + ext : "");

  /// <summary>"movie/123" of an address <see cref="Url"/> made, whatever its host and extension.</summary>
  static string StreamOf(string url) => url.Split('/') is [.., var kind, _, _, var file] ? $"{kind}/{file.Split('.')[0]}" : url;

  /// <summary>The show's TMDb id in a <c>series:show:season:episode</c> key.</summary>
  static int? ShowOf(string key) => key.Split(':') is ["series", var show, _, _] ? int.Parse(show, CultureInfo.InvariantCulture) : null;

  static string? Text(string? s) => string.IsNullOrEmpty(s) ? null : s;
  static string? Image(string? path) => string.IsNullOrEmpty(path) ? null : ImageBase + path;
  static string Clean(string s) => Regex.Replace(s, @"\s+", " ").Trim();
}

/// <summary>A row of Tunarr's GET /api/remote-programs.</summary>
public sealed record TunarrRemote(string Id, string StreamUrl);

public sealed record TunarrPage(int Total, IReadOnlyList<TunarrRemote> Result);

public sealed record TunarrShow(string Id, string Name, int ContentCount);

public sealed record TunarrWrites(
  int ProgramsCreated, int ProgramsUpdated, int ProgramsDeleted, int PlaylistsCreated, int PlaylistsUpdated, int PlaylistsDeleted, int Failed);

/// <summary>Finds the programs whose POST was sent and not confirmed (a crash, or a lost answer). IO is passed in.</summary>
public static class TunarrRecovery
{
  /// <summary>
  /// Looks for each by the address that was sent, whether or not its title is still wanted. One
  /// that Tunarr stored gets its id, so the run that follows updates or deletes it like any other;
  /// only one that Tunarr does not have is forgotten, and made again if still wanted.
  /// </summary>
  public static async Task AdoptProgramsAsync(Dictionary<string, StoredProgram> programs, Func<int, Task<TunarrPage>> readPage, int pageSize,
    Func<string, StoredProgram, Task> save, Func<string, Task> forget)
  {
    var pending = programs.Where(p => p.Value.ProgramId.Length == 0).ToList();
    if (pending.Count == 0) return;
    var mine = programs.Values.Select(p => p.ProgramId).ToHashSet(StringComparer.Ordinal);
    var unclaimed = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var page = 1; ; page++)
    {
      var body = await readPage(page);
      foreach (var r in body.Result)
        if (!mine.Contains(r.Id)) unclaimed[r.StreamUrl] = r.Id;
      if (body.Result.Count < pageSize) break;
    }
    foreach (var (key, program) in pending)
    {
      if (program.Sent is { } sent && unclaimed.Remove(sent.StreamUrl, out var id))
        await save(key, programs[key] = program with { ProgramId = id, Hash = null });
      else
      {
        await forget(key);
        programs.Remove(key);
      }
    }
  }
}

/// <param name="Status">ok | partial (stopped at the time limit; the next run carries on) | skipped | failed | disabled | dry-run</param>
public sealed record TunarrReport(
  DateTimeOffset At, string Status, string? Detail, TunarrContentCounts? Catalog, int? SeasonPlaylists, int? DecadePlaylists,
  int? FranchisePlaylists, TunarrWrites? Writes, TimeSpan Elapsed);

/// <summary>
/// Keeps Tunarr holding every VOD movie and episode that is not already in Jellyfin's own libraries
/// (and not in vod_exclude) as a Remote Stream, with one playlist per season, per franchise and per
/// decade. Runs after each pass and on POST /tunarr. Sends the provider nothing: the catalog tables
/// hold everything, the stream address is xcproxy's, and Tunarr stores it without opening it.
/// Everything vodlib made is remembered by id in vod_tunarr_program and vod_tunarr_playlist, so a run
/// that changes nothing costs two reads of Tunarr, and one that stops half way carries on.
/// </summary>
public sealed class TunarrSync(IHttpClientFactory http, VodLibConfiguration cfg, VodStore store, TmdbMetadata metadata, ILogger<TunarrSync> logger)
{
  public const string Name = "tunarr";
  const int PageSize = 200; // Tunarr's maximum
  const int ChunkSize = 100; // programs recorded as "about to be made" at a time
  const int MaxFailuresInARow = 25; // Tunarr is down or refusing: stop, the next run tries again
  /// <summary>A run stops here and the next one carries on; the first fill takes a fraction of it.</summary>
  static readonly TimeSpan MaxRunTime = TimeSpan.FromMinutes(30);
  /// <summary>A movie's franchise is asked of TMDb again after about this long.</summary>
  static readonly TimeSpan CollectionTtl = TimeSpan.FromDays(30);
  /// <summary>Jellyfin holding less than this share of what it held last time is taken for a fault, not a clear-out.</summary>
  const double MinLocalShare = 0.5;
  static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
  // PUT leaves a missing field as it was, so a description that went away has to be sent as null.
  static readonly JsonSerializerOptions JsonWithNulls = new(JsonSerializerDefaults.Web);
  readonly SemaphoreSlim gate = new(1, 1);
  // The constructor's services, for Run.
  readonly IHttpClientFactory http = http;
  readonly VodLibConfiguration cfg = cfg;
  readonly VodStore store = store;
  readonly TmdbMetadata metadata = metadata;
  readonly ILogger<TunarrSync> logger = logger;

  public bool Enabled => cfg.TunarrSyncEnabled && cfg.TunarrUrl.Length > 0 && cfg.PostgresConnectionString.Length > 0;
  public bool Running => gate.CurrentCount == 0;
  public TunarrReport? Last { get; private set; }

  const string Schema = """
    create table if not exists vod_tunarr_program (
      item_key   text        primary key,
      program_id text        not null,
      created_at timestamptz not null default now()
    );
    alter table vod_tunarr_program add column if not exists hash text;
    alter table vod_tunarr_program add column if not exists sent jsonb;
    comment on column vod_tunarr_program.sent is 'What was last sent to Tunarr. Its streamUrl finds a stream whose creation was not confirmed; the rest is kept when a TMDb lookup fails.';
    comment on table vod_tunarr_program is 'The Tunarr Remote Stream made for each movie or episode (empty program_id: being made). Written by vodlib only.';
    create table if not exists vod_tunarr_playlist (
      playlist_key text        primary key,
      show_id      text        not null,
      name         text        not null,
      hash         text,
      members      int         not null default 0,
      updated_at   timestamptz not null default now()
    );
    comment on table vod_tunarr_playlist is 'The Tunarr playlist (custom show) made for each season, franchise and decade. Written by vodlib only.';
    create table if not exists vod_tunarr_collection (
      tmdb_id       int         primary key,
      collection_id int,
      name          text,
      checked_at    timestamptz not null default now()
    );
    comment on table vod_tunarr_collection is 'TMDb''s franchise of each movie sent to Tunarr (null: none). Written by vodlib only.';
    create table if not exists vod_tunarr_local (
      kind  text primary key check (kind in ('movie', 'series')),
      count int  not null
    );
    comment on table vod_tunarr_local is 'How many titles Jellyfin held at the last Tunarr sync, to notice an implausible drop. Delete the rows to accept one. Written by vodlib only.';
    """;

  /// <summary>A reason to leave Tunarr as it is this run.</summary>
  sealed class SkipException(string message) : Exception(message);

  /// <summary>Never throws except on cancellation: Tunarr being down must not fail a pass.</summary>
  public async Task<TunarrReport?> RunAsync(CancellationToken ct)
  {
    if (cfg.TunarrUrl.Length == 0 || cfg.PostgresConnectionString.Length == 0) return null;
    if (!cfg.TunarrSyncEnabled) return Last = Report("disabled", "TUNARR_SYNC is off");
    await gate.WaitAsync(ct);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    try { return Last = await new Run(this, sw, ct).SyncAsync(); }
    catch (SkipException ex)
    {
      logger.LogWarning("Tunarr sync skipped: {Reason}", ex.Message);
      return Last = Report("skipped", ex.Message, sw.Elapsed);
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogWarning("Tunarr sync failed: {Error}", ex.Message);
      return Last = Report("failed", ex.Message, sw.Elapsed);
    }
    finally { gate.Release(); }
  }

  static TunarrReport Report(string status, string? detail, TimeSpan elapsed = default) =>
    new(DateTimeOffset.UtcNow, status, detail, null, null, null, null, null, elapsed);

  // ---- Jellyfin ----

  sealed record VirtualFolder(string Name, string? ItemId, IReadOnlyList<string>? Locations);
  sealed record JellyfinItem(string Type, Dictionary<string, string?>? ProviderIds);
  sealed record JellyfinItems(IReadOnlyList<JellyfinItem> Items, int TotalRecordCount);

  /// <summary>The TMDb ids in the libraries TUNARR_LOCAL_LIBRARIES names. Throws rather than answer in part.</summary>
  async Task<(LocalTitles Titles, int Movies, int Series)> LoadLocalAsync(CancellationToken ct)
  {
    if (cfg.JellyfinUrl.Length == 0 || cfg.JellyfinApiKey.Length == 0)
      throw new SkipException("Jellyfin is not configured, so what is local is unknown");
    var client = http.CreateClient(JellyfinNotifier.Name);
    async Task<T> Get<T>(string path)
    {
      using var request = new HttpRequestMessage(HttpMethod.Get, cfg.JellyfinUrl + path);
      request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{cfg.JellyfinApiKey}\"");
      try
      {
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new SkipException($"Jellyfin answered {(int)response.StatusCode}");
        return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new SkipException("Jellyfin sent an empty answer");
      }
      catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
      {
        throw new SkipException("Jellyfin could not be read: " + ex.Message);
      }
    }

    var folders = await Get<List<VirtualFolder>>("/Library/VirtualFolders");
    var movies = new HashSet<int>();
    var series = new HashSet<int>();
    int movieItems = 0, seriesItems = 0;
    foreach (var name in cfg.TunarrLocalLibraries)
    {
      var folder = folders.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
      if (folder?.ItemId is null) throw new SkipException($"Jellyfin has no library named '{name}'");
      // vodlib's own files would make every VOD title look local.
      if (folder.Locations?.Any(l => (l + "/").StartsWith(cfg.LibraryDirectory.TrimEnd('/') + "/", StringComparison.Ordinal)) == true)
        throw new SkipException($"the library '{name}' holds vodlib's own files");
      var seen = 0;
      while (true)
      {
        var page = await Get<JellyfinItems>($"/Items?parentId={folder.ItemId}&recursive=true&includeItemTypes=Movie,Series&fields=ProviderIds&collapseBoxSetItems=false" +
          $"&enableImages=false&enableUserData=false&sortBy=SortName&startIndex={seen}&limit=1000");
        foreach (var item in page.Items)
        {
          var isSeries = item.Type == "Series";
          if (isSeries) seriesItems++; else movieItems++;
          var id = item.ProviderIds?.FirstOrDefault(p => p.Key.Equals("Tmdb", StringComparison.OrdinalIgnoreCase)).Value;
          if (int.TryParse(id, out var tmdb)) (isSeries ? series : movies).Add(tmdb);
        }
        seen += page.Items.Count;
        if (seen >= page.TotalRecordCount) break;
        if (page.Items.Count == 0) throw new SkipException($"Jellyfin stopped short listing '{name}'");
      }
      if (seen == 0) throw new SkipException($"the Jellyfin library '{name}' answered empty");
    }
    if (movies.Count == 0 || series.Count == 0) throw new SkipException("Jellyfin has no movies or no series with a TMDb id");
    return (new LocalTitles(movies, series), movies.Count, series.Count);
  }

  // ---- one run ----

  sealed class Run(TunarrSync sync, System.Diagnostics.Stopwatch sw, CancellationToken ct)
  {
    readonly VodLibConfiguration cfg = sync.cfg;
    readonly HttpClient client = sync.http.CreateClient(Name);
    readonly TimeSpan interval = TimeSpan.FromSeconds(1d / sync.cfg.TunarrRequestsPerSecond);
    TimeSpan next;
    int failuresInARow, failed;
    int created, updated, deleted, listsCreated, listsUpdated, listsDeleted;
    bool outOfTime;
    Npgsql.NpgsqlConnection db = null!;

    bool OutOfTime() => outOfTime || (outOfTime = sw.Elapsed > MaxRunTime);

    public async Task<TunarrReport> SyncAsync()
    {
      if (cfg.XcProxyUrl.Length == 0) throw new SkipException("XCPROXY_URL is not set");
      await using var conn = new Npgsql.NpgsqlConnection(cfg.PostgresConnectionString);
      await conn.OpenAsync(ct);
      db = conn;
      if (!cfg.DryRun) await ExecAsync(Schema);

      var (local, localMovies, localSeries) = await sync.LoadLocalAsync(ct);
      await CheckLocalDropAsync(localMovies, localSeries);
      var (films, episodes) = await LoadCatalogAsync();
      // A catalog with a whole kind missing is one that was never published, not one to mirror.
      if (films.Count == 0 || episodes.Count == 0) throw new SkipException("the catalog has no movies or no episodes");
      var excluded = await sync.store.LoadExclusionsAsync(ct);

      if (cfg.DryRun)
      {
        // As for an empty Tunarr: a dry run makes no tables, so there may be nothing stored to read.
        var fresh = TunarrPlanner.Build(cfg, films, episodes, local, excluded);
        var known = await CollectionsAsync(fresh.Films, persist: false);
        var franchise = TunarrPlanner.Franchises(fresh.Films, known).Count(l => l.Members.Count >= l.MinToCreate);
        return Finish("dry-run", "nothing was written", fresh, franchise, false);
      }

      var programs = await LoadProgramsAsync();
      var lists = await LoadListsAsync();
      var shows = (await GetAsync<List<TunarrShow>>("/api/custom-shows")).ToDictionary(s => s.Id, StringComparer.Ordinal);
      await RecoverAsync(programs, lists, shows);

      var content = TunarrPlanner.Build(cfg, films, episodes, local, excluded, programs, lists);
      // Renamed rows first: a run that stops after this finds each program under its new key.
      await MoveProgramsAsync(content.Moves, content.Stored);
      programs = content.Stored;
      // Removals first, so a run that stops at the time limit has still taken out what left.
      var changes = TunarrPlanner.DiffPrograms(content.Programs, programs);
      await DeleteProgramsAsync(changes.Delete, programs);
      await CreateProgramsAsync(changes.Create, programs);
      await UpdateProgramsAsync(changes.Update, programs);
      // An update that found its program gone leaves it to be made again.
      await CreateProgramsAsync(changes.Update.Where(p => !programs.ContainsKey(p.Key)).ToList(), programs);

      var collections = await CollectionsAsync(content.Films, persist: true);
      var franchises = TunarrPlanner.Franchises(content.Films, collections);
      var wanted = content.Lists.Concat(franchises).ToList();
      var listChanges = TunarrPlanner.DiffLists(wanted, content.Programs, programs, lists);
      await WriteListsAsync(listChanges.Create.Concat(listChanges.Update).ToList(), programs);
      // Only once every program change is in: before that a playlist may still hold something.
      if (!OutOfTime() && changes.Delete.All(k => !programs.ContainsKey(k)))
        await DeleteListsAsync(listChanges.Delete, lists);

      var franchiseCount = franchises.Count(l => l.Members.Count >= l.MinToCreate);
      return Finish(outOfTime ? "partial" : "ok", failed > 0 ? $"{failed} request(s) failed; the next run tries them again" : null,
        content, franchiseCount, true);
    }

    TunarrReport Finish(string status, string? detail, TunarrContent content, int franchises, bool wrote)
    {
      var writes = wrote ? new TunarrWrites(created, updated, deleted, listsCreated, listsUpdated, listsDeleted, failed) : null;
      var report = new TunarrReport(DateTimeOffset.UtcNow, status, detail, content.Counts,
        content.Lists.Count(l => l.Key.StartsWith("season:", StringComparison.Ordinal)),
        content.Lists.Count(l => l.Key.StartsWith("decade:", StringComparison.Ordinal)), franchises, writes, sw.Elapsed);
      sync.logger.LogInformation("Tunarr sync {Status} in {Elapsed}: {@Catalog} {@Writes}", status, sw.Elapsed, content.Counts, writes);
      return report;
    }

    // ---- reading ----

    async Task CheckLocalDropAsync(int movies, int series)
    {
      await using (var exists = Command("select to_regclass('vod_tunarr_local') is not null"))
        if (!(bool)(await exists.ExecuteScalarAsync(ct))!) return;
      var last = new Dictionary<string, int>();
      await using (var cmd = Command("select kind, count from vod_tunarr_local"))
      await using (var reader = await cmd.ExecuteReaderAsync(ct))
        while (await reader.ReadAsync(ct)) last[reader.GetString(0)] = reader.GetInt32(1);
      foreach (var (kind, count) in new[] { ("movie", movies), ("series", series) })
        if (last.TryGetValue(kind, out var before) && count < before * MinLocalShare)
          throw new SkipException($"Jellyfin holds {count} {kind} titles, {before} last time; delete the rows of vod_tunarr_local to accept that");
      if (cfg.DryRun) return;
      await using var save = Command(
        "insert into vod_tunarr_local (kind, count) values ('movie', @m), ('series', @s) on conflict (kind) do update set count = excluded.count");
      save.Parameters.AddWithValue("m", movies);
      save.Parameters.AddWithValue("s", series);
      await save.ExecuteNonQueryAsync(ct);
    }

    async Task<(List<TunarrFilm> Films, List<TunarrEpisode> Episodes)> LoadCatalogAsync()
    {
      var films = new List<TunarrFilm>();
      var episodes = new List<TunarrEpisode>();
      // One snapshot: a pass may be publishing the next catalog meanwhile.
      await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
      await using (var cmd = Command("""
        select c.stream_id, c.tmdb_id, coalesce(nullif(c.meta->>'title', ''), c.title), c.year, c.meta->>'releaseDate', c.meta->>'overview',
               c.meta->>'posterPath', (c.meta->>'runtime')::int, coalesce(c.item->>'ext', ''), coalesce(c.item->>'quality', ''),
               coalesce(c.item->>'source', ''), c.meta is not null, v.tmdb_id, c.item->>'matchKey'
          from vod_catalog_movie c left join vod_item v on v.item_key = 'movie:' || (c.item->>'matchKey')
        """))
      await using (var r = await cmd.ExecuteReaderAsync(ct))
        while (await r.ReadAsync(ct))
          films.Add(new TunarrFilm(r.GetInt32(0), Int(r, 1) is > 0 and var t ? t : null, r.GetString(2), Int(r, 3), Str(r, 4), Str(r, 5),
            Str(r, 6), Int(r, 7), r.GetString(8), r.GetString(9), r.GetString(10), r.GetBoolean(11), Int(r, 12), Str(r, 13)));
      await using (var cmd = Command("""
        select e.id, s.tmdb_id, coalesce(nullif(s.meta->>'name', ''), s.name), s.meta->>'firstAirDate', (s.item->>'year')::int,
               e.season, e.episode, e.meta->>'name', e.meta->>'overview', coalesce(e.meta->>'stillPath', s.meta->>'posterPath'),
               (e.meta->>'runtime')::int, coalesce(e.item->>'ext', ''), e.meta is not null, s.meta is not null, v.tmdb_id,
               case when e.item->>'numbering' = 'Daily' then e.item->>'airDate' end
          from vod_catalog_episode e join vod_catalog_series s on s.series_id = e.series_id
          left join vod_item v on v.item_key = 'series:' || (s.item->>'key')
        """))
      await using (var r = await cmd.ExecuteReaderAsync(ct))
        while (await r.ReadAsync(ct))
          episodes.Add(new TunarrEpisode(r.GetInt32(0), Int(r, 1) ?? 0, r.GetString(2), LibraryPlanner.YearOf(Str(r, 3)) ?? Int(r, 4),
            r.GetInt32(5), r.GetInt32(6), Str(r, 7), Str(r, 8), Str(r, 9), Int(r, 10), r.GetString(11), r.GetBoolean(12), r.GetBoolean(13), Int(r, 14), Str(r, 15)));
      return (films, episodes);
    }

    static int? Int(Npgsql.NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
    static string? Str(Npgsql.NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    async Task<Dictionary<string, StoredProgram>> LoadProgramsAsync()
    {
      var all = new Dictionary<string, StoredProgram>(StringComparer.Ordinal);
      await using var cmd = Command("select item_key, program_id, hash, sent from vod_tunarr_program");
      await using var r = await cmd.ExecuteReaderAsync(ct);
      while (await r.ReadAsync(ct))
        all[r.GetString(0)] = new StoredProgram(r.GetString(1), Str(r, 2), Str(r, 3) is { } sent ? JsonSerializer.Deserialize<TunarrProgram>(sent, Json) : null);
      return all;
    }

    async Task<Dictionary<string, StoredList>> LoadListsAsync()
    {
      var all = new Dictionary<string, StoredList>(StringComparer.Ordinal);
      await using var cmd = Command("select playlist_key, show_id, name, hash, members from vod_tunarr_playlist");
      await using var r = await cmd.ExecuteReaderAsync(ct);
      while (await r.ReadAsync(ct)) all[r.GetString(0)] = new StoredList(r.GetString(1), r.GetString(2), Str(r, 3), r.GetInt32(4));
      return all;
    }

    /// <summary>Each movie's franchise: the stored answer, asking TMDb for the new and the old ones. A failed lookup keeps the old answer.</summary>
    async Task<Dictionary<int, FilmCollection>> CollectionsAsync(
      IReadOnlyList<(string Key, int TmdbId, string Title, string? ReleaseDate)> films, bool persist)
    {
      var known = new Dictionary<int, FilmCollection>();
      var fresh = new HashSet<int>();
      bool table;
      await using (var exists = Command("select to_regclass('vod_tunarr_collection') is not null"))
        table = (bool)(await exists.ExecuteScalarAsync(ct))!;
      if (table)
      {
        await using var cmd = Command("select tmdb_id, collection_id, name, checked_at from vod_tunarr_collection");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
          var id = r.GetInt32(0);
          if (Int(r, 1) is { } collection) known[id] = new FilmCollection(collection, Str(r, 2) ?? "");
          // Spread over a week, so they do not all come due in one run.
          if (DateTimeOffset.UtcNow - r.GetFieldValue<DateTimeOffset>(3) < CollectionTtl + TimeSpan.FromDays(id % 7)) fresh.Add(id);
        }
      }

      var due = films.Select(f => f.TmdbId).Distinct().Where(id => !fresh.Contains(id)).ToList();
      if (!sync.metadata.Enabled) return known;
      foreach (var chunk in due.Chunk(ChunkSize))
      {
        if (OutOfTime()) break;
        var answers = await Task.WhenAll(chunk.Select(async id => (Id: id, Answer: await sync.metadata.GetCollectionAsync(id, ct))));
        foreach (var (id, answer) in answers)
        {
          if (!answer.Ok) continue;
          if (answer.Collection is { } c) known[id] = c; else known.Remove(id);
          if (!persist) continue;
          await using var cmd = Command("insert into vod_tunarr_collection (tmdb_id, collection_id, name) values (@id, @collection, @name) " +
            "on conflict (tmdb_id) do update set collection_id = excluded.collection_id, name = excluded.name, checked_at = now()");
          cmd.Parameters.AddWithValue("id", id);
          cmd.Parameters.Add(new Npgsql.NpgsqlParameter("collection", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)answer.Collection?.Id ?? DBNull.Value });
          cmd.Parameters.Add(new Npgsql.NpgsqlParameter("name", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)answer.Collection?.Name ?? DBNull.Value });
          await cmd.ExecuteNonQueryAsync(ct);
        }
      }
      return known;
    }

    // ---- what a crash, or a change made in Tunarr, left behind ----

    async Task RecoverAsync(Dictionary<string, StoredProgram> programs, Dictionary<string, StoredList> lists,
      Dictionary<string, TunarrShow> shows)
    {
      await TunarrRecovery.AdoptProgramsAsync(programs,
        page => GetAsync<TunarrPage>($"/api/remote-programs?page={page}&limit={PageSize}"), PageSize,
        (key, program) => SaveProgramAsync(key, program), ForgetProgramAsync);

      // The same for a playlist, by its name among the ones no row claims.
      var claimed = lists.Values.Select(l => l.ShowId).ToHashSet(StringComparer.Ordinal);
      foreach (var (key, list) in lists.Where(l => l.Value.ShowId.Length == 0).ToList())
      {
        if (shows.Values.FirstOrDefault(s => s.Name == list.Name && claimed.Add(s.Id)) is { } found)
        {
          await SaveListAsync(key, found.Id, list.Name, null, found.ContentCount);
          lists[key] = new StoredList(found.Id, list.Name, null, found.ContentCount);
        }
        else
        {
          await ForgetListAsync(key);
          lists.Remove(key);
        }
      }

      // Playlists that are gone, or no longer hold what was sent (deleted in Tunarr, or its database lost).
      var broken = lists.Where(l => !shows.TryGetValue(l.Value.ShowId, out var s) || s.ContentCount != l.Value.Members).ToList();
      var total = (await GetAsync<TunarrPage>("/api/remote-programs?page=1&limit=1")).Total;
      var mapped = programs.Count(p => p.Value.ProgramId.Length > 0);
      foreach (var (key, list) in broken)
      {
        if (shows.ContainsKey(list.ShowId))
        {
          await SaveListAsync(key, list.ShowId, list.Name, null, list.Members);
          lists[key] = list with { Hash = null };
        }
        else
        {
          await ForgetListAsync(key);
          lists.Remove(key);
        }
      }
      // Fewer remote programs than vodlib made: ask for each and forget the missing ones.
      if (total >= mapped) return;
      sync.logger.LogWarning("Tunarr holds {Total} remote programs, vodlib made {Mapped}: checking each", total, mapped);
      foreach (var (key, program) in programs.ToList())
      {
        if (OutOfTime()) return;
        if (await SendAsync(HttpMethod.Get, "/api/remote-programs/" + program.ProgramId) is not { } response) continue;
        using (response)
          if (response.StatusCode != System.Net.HttpStatusCode.NotFound) continue;
        await ForgetProgramAsync(key);
        programs.Remove(key);
      }
    }

    // ---- writing ----

    /// <summary>In one transaction, through a passing name so that two rows can swap keys.</summary>
    async Task MoveProgramsAsync(IReadOnlyList<ProgramMove> moves, IReadOnlyDictionary<string, StoredProgram> programs)
    {
      if (moves.Count == 0) return;
      var from = moves.Select(m => m.From).ToArray();
      await using var tx = await db.BeginTransactionAsync(ct);
      await using (var cmd = Command("update vod_tunarr_program set item_key = 'moving:' || item_key where item_key = any(@from)"))
      {
        cmd.Parameters.AddWithValue("from", from);
        await cmd.ExecuteNonQueryAsync(ct);
      }
      await using (var cmd = Command("update vod_tunarr_program p set item_key = t.new_key, sent = t.sent::jsonb " +
        "from unnest(@from, @to, @sent) as t (old_key, new_key, sent) where p.item_key = 'moving:' || t.old_key"))
      {
        cmd.Parameters.AddWithValue("from", from);
        cmd.Parameters.AddWithValue("to", moves.Select(m => m.To).ToArray());
        cmd.Parameters.AddWithValue("sent", moves.Select(m => programs[m.To].Sent is { } p ? JsonSerializer.Serialize(p, Json) : null).ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
      }
      await tx.CommitAsync(ct);
      sync.logger.LogInformation("Tunarr: {Count} program(s) changed key and keep their Tunarr id", moves.Count);
    }

    async Task DeleteProgramsAsync(IReadOnlyList<string> keys, Dictionary<string, StoredProgram> programs)
    {
      foreach (var key in keys)
      {
        if (OutOfTime()) return;
        var id = programs[key].ProgramId;
        if (id.Length > 0)
        {
          using var response = await SendAsync(HttpMethod.Delete, "/api/remote-programs/" + id);
          if (response is null || !Done(response, System.Net.HttpStatusCode.NotFound)) continue;
        }
        await ForgetProgramAsync(key);
        programs.Remove(key);
        deleted++;
      }
    }

    async Task CreateProgramsAsync(IReadOnlyList<TunarrProgram> wanted, Dictionary<string, StoredProgram> programs)
    {
      foreach (var chunk in wanted.Chunk(ChunkSize))
      {
        if (OutOfTime()) return;
        // Recorded before the POST, so one whose answer is lost is looked for, not made twice.
        // With the address, so it is found even if by then the title has left or moved.
        await using (var cmd = Command("insert into vod_tunarr_program (item_key, program_id, sent) select k, '', s::jsonb from unnest(@keys, @sent) as t (k, s) " +
          "on conflict (item_key) do update set program_id = '', hash = null, sent = excluded.sent"))
        {
          cmd.Parameters.AddWithValue("keys", chunk.Select(p => p.Key).ToArray());
          cmd.Parameters.AddWithValue("sent", chunk.Select(p => JsonSerializer.Serialize(p, Json)).ToArray());
          await cmd.ExecuteNonQueryAsync(ct);
        }
        foreach (var p in chunk) programs[p.Key] = new StoredProgram("", null, p);
        foreach (var p in chunk)
        {
          using var response = await SendAsync(HttpMethod.Post, "/api/remote-programs", Body(p), Json);
          if (response is null) continue; // no answer: it may have been made
          if (!Done(response))
          {
            // A 4xx made nothing; after anything else it is looked for next run.
            if ((int)response.StatusCode is >= 400 and < 500) { await ForgetProgramAsync(p.Key); programs.Remove(p.Key); }
            continue;
          }
          var made = await response.Content.ReadFromJsonAsync<TunarrRemote>(Json, ct);
          if (made is null) continue;
          await SaveProgramAsync(p.Key, programs[p.Key] = new StoredProgram(made.Id, p.Hash, p));
          created++;
        }
      }
    }

    /// <summary>In place, so the program keeps its id and its spot in playlists and channels.</summary>
    async Task UpdateProgramsAsync(IReadOnlyList<TunarrProgram> wanted, Dictionary<string, StoredProgram> programs)
    {
      foreach (var p in wanted)
      {
        if (OutOfTime()) return;
        var id = programs[p.Key].ProgramId;
        using var response = await SendAsync(HttpMethod.Put, "/api/remote-programs/" + id, Body(p), JsonWithNulls);
        if (response is null) continue;
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
          await ForgetProgramAsync(p.Key);
          programs.Remove(p.Key);
          continue;
        }
        if (!Done(response)) continue;
        await SaveProgramAsync(p.Key, programs[p.Key] = new StoredProgram(id, p.Hash, p));
        updated++;
      }
    }

    static object Body(TunarrProgram p) => new
    {
      p.Title, p.Description, p.ThumbnailUrl, p.StreamUrl, p.DurationMs,
      Provider = "raw", DurationBehavior = "finite",
    };

    async Task WriteListsAsync(IReadOnlyList<ListWrite> writes, Dictionary<string, StoredProgram> programs)
    {
      foreach (var list in writes)
      {
        if (OutOfTime()) return;
        var content = list.Members.Select(m => new { Type = "content", Id = m.ProgramId, Duration = m.DurationMs }).ToList();
        HttpResponseMessage? response;
        var create = list.ShowId.Length == 0;
        if (create)
        {
          await SaveListAsync(list.Key, "", list.Name, null, 0);
          response = await SendAsync(HttpMethod.Post, "/api/custom-shows", new
          {
            list.Name, Programs = content,
            SyncMediaSourceId = (string?)null, SyncMediaSourceType = (string?)null, SyncExternalPlaylistId = (string?)null,
          }, JsonWithNulls);
        }
        else
          response = await SendAsync(HttpMethod.Put, "/api/custom-shows/" + list.ShowId, new { list.Name, EnableSync = false, Programs = content }, JsonWithNulls);
        if (response is null) continue;
        using (response)
        {
          if (!create && response.StatusCode == System.Net.HttpStatusCode.NotFound) { await ForgetListAsync(list.Key); continue; }
          // PUT refuses a list naming a program Tunarr does not have.
          if (!create && response.StatusCode == System.Net.HttpStatusCode.BadRequest) await ForgetMissingAsync(list, programs);
          if (!Done(response))
          {
            if (create && (int)response.StatusCode is >= 400 and < 500) await ForgetListAsync(list.Key);
            continue;
          }
          var show = await response.Content.ReadFromJsonAsync<TunarrShow>(Json, ct);
          if (show is null) continue;
          // POST drops ids it does not know without saying so: count what it took.
          var complete = show.ContentCount == list.Members.Count;
          await SaveListAsync(list.Key, show.Id, list.Name, complete ? list.Hash : null, show.ContentCount);
          if (!complete) { Failed(); await ForgetMissingAsync(list, programs); }
          if (create) listsCreated++; else listsUpdated++;
        }
      }
    }

    async Task ForgetMissingAsync(ListWrite list, Dictionary<string, StoredProgram> programs)
    {
      var keys = programs.Where(p => p.Value.ProgramId.Length > 0).ToDictionary(p => p.Value.ProgramId, p => p.Key, StringComparer.Ordinal);
      foreach (var (id, _) in list.Members)
      {
        using var response = await SendAsync(HttpMethod.Get, "/api/remote-programs/" + id);
        if (response?.StatusCode != System.Net.HttpStatusCode.NotFound || !keys.TryGetValue(id, out var key)) continue;
        await ForgetProgramAsync(key);
        programs.Remove(key);
      }
    }

    async Task DeleteListsAsync(IReadOnlyList<string> keys, Dictionary<string, StoredList> lists)
    {
      foreach (var key in keys)
      {
        if (OutOfTime()) return;
        if (lists.GetValueOrDefault(key) is not { } list) continue;
        using var response = await SendAsync(HttpMethod.Delete, "/api/custom-shows/" + list.ShowId);
        if (response is null || !Done(response, System.Net.HttpStatusCode.NotFound)) continue;
        await ForgetListAsync(key);
        listsDeleted++;
      }
    }

    // ---- Tunarr and Postgres ----

    /// <summary>Paced to TUNARR_REQUESTS_PER_SECOND. Null: no answer.</summary>
    async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, object? body = null, JsonSerializerOptions? options = null)
    {
      var wait = next - sw.Elapsed;
      if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
      next = sw.Elapsed + interval;
      using var request = new HttpRequestMessage(method, cfg.TunarrUrl + path);
      if (body is not null) request.Content = JsonContent.Create(body, options: options);
      try { return await client.SendAsync(request, ct); }
      catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
      {
        sync.logger.LogWarning("Tunarr did not answer {Method}: {Error}", method, ex.Message);
        Failed();
        return null;
      }
    }

    bool Done(HttpResponseMessage response, params System.Net.HttpStatusCode[] also)
    {
      if (response.IsSuccessStatusCode || also.Contains(response.StatusCode)) { failuresInARow = 0; return true; }
      // Not the answer's body or the request's: they carry addresses.
      if (failed < 10) sync.logger.LogWarning("Tunarr answered {Status} to {Method}", (int)response.StatusCode, response.RequestMessage?.Method);
      Failed();
      return false;
    }

    void Failed()
    {
      failed++;
      if (++failuresInARow >= MaxFailuresInARow) throw new InvalidOperationException($"Tunarr failed {failuresInARow} requests in a row");
    }

    async Task<T> GetAsync<T>(string path)
    {
      using var response = await SendAsync(HttpMethod.Get, path);
      if (response is not { IsSuccessStatusCode: true }) throw new InvalidOperationException($"Tunarr could not be read ({(int?)response?.StatusCode})");
      return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new InvalidOperationException("Tunarr sent an empty answer");
    }

    Npgsql.NpgsqlCommand Command(string sql) => new(sql, db);

    async Task ExecAsync(string sql)
    {
      await using var cmd = Command(sql);
      await cmd.ExecuteNonQueryAsync(ct);
    }

    async Task SaveProgramAsync(string key, StoredProgram program)
    {
      await using var cmd = Command("insert into vod_tunarr_program (item_key, program_id, hash, sent) values (@key, @id, @hash, @sent) " +
        "on conflict (item_key) do update set program_id = excluded.program_id, hash = excluded.hash, sent = excluded.sent");
      cmd.Parameters.AddWithValue("key", key);
      cmd.Parameters.AddWithValue("id", program.ProgramId);
      cmd.Parameters.Add(new Npgsql.NpgsqlParameter("hash", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)program.Hash ?? DBNull.Value });
      cmd.Parameters.Add(new Npgsql.NpgsqlParameter("sent", NpgsqlTypes.NpgsqlDbType.Jsonb)
        { Value = program.Sent is { } sent ? JsonSerializer.Serialize(sent, Json) : DBNull.Value });
      await cmd.ExecuteNonQueryAsync(ct);
    }

    async Task ForgetProgramAsync(string key)
    {
      await using var cmd = Command("delete from vod_tunarr_program where item_key = @key");
      cmd.Parameters.AddWithValue("key", key);
      await cmd.ExecuteNonQueryAsync(ct);
    }

    async Task SaveListAsync(string key, string showId, string name, string? hash, int members)
    {
      await using var cmd = Command("insert into vod_tunarr_playlist (playlist_key, show_id, name, hash, members) values (@key, @id, @name, @hash, @members) " +
        "on conflict (playlist_key) do update set show_id = excluded.show_id, name = excluded.name, hash = excluded.hash, " +
        "members = excluded.members, updated_at = now()");
      cmd.Parameters.AddWithValue("key", key);
      cmd.Parameters.AddWithValue("id", showId);
      cmd.Parameters.AddWithValue("name", name);
      cmd.Parameters.Add(new Npgsql.NpgsqlParameter("hash", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)hash ?? DBNull.Value });
      cmd.Parameters.AddWithValue("members", members);
      await cmd.ExecuteNonQueryAsync(ct);
    }

    async Task ForgetListAsync(string key)
    {
      await using var cmd = Command("delete from vod_tunarr_playlist where playlist_key = @key");
      cmd.Parameters.AddWithValue("key", key);
      await cmd.ExecuteNonQueryAsync(ct);
    }
  }
}

/// <summary>
/// Tunarr sends the season and episode only as episode-num tags, which players such as UHF do not
/// show, and has no setting for the text. This copies the number into the fields they do show. The
/// title stays as it is: players and Jellyfin group a series by it.
/// </summary>
public static class TunarrGuide
{
  public static async Task<string> WithEpisodeNumbersAsync(Stream xmltv, CancellationToken ct)
  {
    var guide = await XDocument.LoadAsync(xmltv, LoadOptions.PreserveWhitespace, ct);
    foreach (var programme in guide.Descendants("programme"))
    {
      var number = programme.Elements("episode-num").FirstOrDefault(e => (string?)e.Attribute("system") == "onscreen")?.Value.Trim();
      if (string.IsNullOrEmpty(number)) continue; // a film

      if (programme.Element("sub-title") is { } subtitle) Prefix(subtitle, number);
      else programme.Element("title")?.AddAfterSelf(new XElement("sub-title", number)); // XMLTV wants it right after title
      if (programme.Element("desc") is { } description) Prefix(description, number);
    }
    return guide.ToString(SaveOptions.DisableFormatting);
  }

  static void Prefix(XElement element, string number) =>
    element.Value = element.Value.Length == 0 ? number : $"{number} · {element.Value}";
}

// ============================================
// SYNC: one pass, and the schedule
// ============================================

public sealed record SyncReport(
  DateTimeOffset StartedAt, TimeSpan Elapsed, bool DryRun, long? RunId, PlanStats? Plan, object? Write, string? Error);

public sealed class LibrarySync(
  VodLibrary library, TmdbMetadata metadata, UnmatchedStore unmatchedStore, VodStore store, JellyfinNotifier jellyfin,
  TunarrSync tunarr, StreamChecker streams, VodLibConfiguration cfg, ILogger<LibrarySync> logger)
{
  readonly SemaphoreSlim gate = new(1, 1);

  public bool Running => gate.CurrentCount == 0;
  public SyncReport? Last { get; private set; }

  public bool TryStartInBackground()
  {
    if (Running) return false;
    _ = Task.Run(() => RunAsync(CancellationToken.None));
    return true;
  }

  public async Task RunAsync(CancellationToken ct)
  {
    if (!await gate.WaitAsync(0, ct)) return;
    var started = DateTimeOffset.UtcNow;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    long? runId = null;
    try
    {
      runId = await store.StartRunAsync(cfg.DryRun, ct);
      if (!store.Enabled)
        throw new InvalidOperationException("POSTGRES_HOST is not set; vodlib needs its database");
      if (!metadata.Enabled)
        throw new InvalidOperationException("TMDB_API_KEY is not set; nothing can be matched");
      var catalog = await GatherAsync(ct);

      var (folders, stored) = await store.LoadAsync(ct);
      var streamChecks = await store.LoadStreamChecksAsync(ct);
      var excluded = await store.LoadExclusionsAsync(ct);
      // A movie whose best stream is confirmed dead is planned with its next variant.
      var plan = LibraryPlanner.Plan(cfg, catalog, folders, url =>
        streamChecks.GetValueOrDefault(LibraryWriter.Sha256(url.Trim())) is { State: StreamState.Dead, DeadStreak: >= StreamChecker.DeadConfirmations },
        excluded);
      plan = plan with { ExcludedFolders = plan.ExcludedFolders.Concat(await store.LoadExcludedFoldersAsync(ct)).ToHashSet(StringComparer.Ordinal) };
      logger.LogInformation("Planned {Files} files: {@Stats}", plan.Files.Count, plan.Stats);

      // Titles the lists still carry but the provider no longer serves: not written, or removed,
      // and left out of the catalog (a dead best variant gives way to the next live one).
      var (checkedPlan, checks, streamStats, deadUrls) = await streams.FilterAsync(plan, stored, streamChecks, ct);
      await store.SaveStreamChecksAsync(checks, ct);
      plan = checkedPlan;

      var published = await store.PublishCatalogAsync(runId, catalog, url => deadUrls.Contains(LibraryWriter.Sha256(url.Trim())), plan, ct);
      logger.LogInformation("Published the catalog: {Movies} movies, {Series} series, {Episodes} episodes",
        published.Movies, published.Series, published.Episodes);

      var write = LibraryWriter.Apply(cfg, plan, stored,
        new Dictionary<string, int> { ["movies"] = catalog.Library.Movies.Count, ["series"] = catalog.Library.Series.Count }, logger);
      logger.LogInformation(
        "{Mode}: {Written} written, {Unchanged} unchanged, {Deleted} deleted, {Folders} folders removed, {Failed} skipped after errors in {Elapsed}",
        cfg.DryRun ? "Dry run" : "Synced", write.Written, write.Unchanged, write.Deleted, write.FoldersRemoved, write.FailedPaths.Count, sw.Elapsed);

      await store.FinishRunAsync(runId, plan, write, ct);
      await jellyfin.NotifyAsync(write.ChangedFolders, ct);
      Last = new SyncReport(started, sw.Elapsed, cfg.DryRun, runId, plan.Stats, new
      {
        write.Written, write.Unchanged, write.Deleted, write.FoldersRemoved, write.DeletesHeldBack,
        failed = write.FailedPaths.Take(20).ToList(), failedCount = write.FailedPaths.Count,
        changes = write.Changes.GroupBy(c => c.Change).ToDictionary(g => g.Key, g => g.Count()),
        changedFolders = write.ChangedFolders.Count,
        streams = streamStats,
      }, null);
      // Its outcome has its own place in GET /status; a first fill takes minutes.
      if (!cfg.DryRun) await tunarr.RunAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
    catch (Exception ex)
    {
      logger.LogError(ex, "Library sync failed; nothing more was written or deleted");
      await store.FailRunAsync(runId, ex.Message, CancellationToken.None);
      Last = new SyncReport(started, sw.Elapsed, cfg.DryRun, runId, null, null, ex.Message);
    }
    finally { gate.Release(); }
  }

  /// <summary>
  /// Reloads the lists, fills the TMDb cache (xcproxy's warm-up pass), records what cannot be
  /// matched in vod_unmatched, and resolves every series' episode numbers.
  /// </summary>
  async Task<CatalogView> GatherAsync(CancellationToken ct)
  {
    var lib = await library.ReloadAsync(ct);
    var unmatched = new List<UnmatchedRecord>(lib.Unmatched);
    var movieMeta = new ConcurrentDictionary<int, MovieMeta>();
    var seriesMeta = new ConcurrentDictionary<int, SeriesMeta>();
    var episodes = new ConcurrentDictionary<int, IReadOnlyList<ResolvedEpisode>?>();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var options = new ParallelOptions { MaxDegreeOfParallelism = cfg.TmdbConcurrency, CancellationToken = ct };
    var allSeries = library.UnmergedSeries;
    await Parallel.ForEachAsync(allSeries, options, async (s, c) => await metadata.GetSeriesAsync(s, fetch: true, c));
    lib = await library.RemergeAsync(ct);
    unmatched = new List<UnmatchedRecord>(lib.Unmatched);
    await Parallel.ForEachAsync(lib.Series, options, async (s, c) =>
    {
      if (await metadata.GetSeriesAsync(s, fetch: false, c) is { } md) seriesMeta[s.SeriesId] = md;
    });
    logger.LogInformation("Matched {Found}/{Total} series in {Elapsed}", seriesMeta.Count, lib.Series.Count, sw.Elapsed);
    await Parallel.ForEachAsync(lib.Movies, options, async (m, c) =>
    {
      if (await metadata.GetMovieAsync(m, fetch: true, c) is { } md) movieMeta[m.StreamId] = md;
    });
    logger.LogInformation("Matched {Found}/{Total} movies in {Elapsed}", movieMeta.Count, lib.Movies.Count, sw.Elapsed);

    unmatched.AddRange(lib.Movies.Where(metadata.IsMissing).Select(m => new UnmatchedRecord(
      "movie", m.MatchKey, m.IdSource == IdSource.Override ? "override_not_found" : m.ImdbId is null ? "tmdb_search_no_match" : "tmdb_id_not_found",
      m.Title, m.Year, m.RawTitle, m.TvgId, "", null, m.Variants)));
    unmatched.AddRange(lib.Series.Where(metadata.IsMissing).Select(s => new UnmatchedRecord(
      "series", s.Key, s.IdSource == IdSource.Override ? "override_not_found" : s.TmdbId is null ? "tmdb_search_no_match" : "tmdb_id_not_found",
      s.Name, s.Year, s.Episodes.Count > 0 ? $"{s.Name} {s.Episodes[0].Label} {s.Episodes[0].Title}".Trim() : s.Name,
      s.TvgId, s.GroupTitle, s.Name, s.Episodes.Count)));
    try { await unmatchedStore.SyncAsync(unmatched, ct); }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogError(ex, "Could not write vod_unmatched; carrying on with the library");
    }

    var failures = 0;
    // Every series that is served, matched or not: the catalog needs its numbering too.
    await Parallel.ForEachAsync(lib.Series.Where(s => !metadata.IsMissing(s)), options, async (s, c) =>
    {
      try { episodes[s.SeriesId] = await EpisodeResolver.ResolveAsync(s, seriesMeta.GetValueOrDefault(s.SeriesId), metadata, 2, c); }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        if (Interlocked.Increment(ref failures) <= 5)
          logger.LogWarning("Resolving episodes of {Series} failed: {Error}", s.Name, ex.Message);
        episodes[s.SeriesId] = null;
      }
    });
    logger.LogInformation("Resolved episodes of {Count} series in {Elapsed} ({Failures} failed)", episodes.Count, sw.Elapsed, failures);

    return new CatalogView(lib, movieMeta, seriesMeta, episodes, metadata.IsMissing, metadata.IsMissing);
  }
}

sealed class SyncScheduler(LibrarySync sync, VodStore store, UnmatchedStore unmatchedStore, ProviderThrottle throttle, VodLibConfiguration cfg,
  ILogger<SyncScheduler> logger) : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    logger.LogInformation("Library at {Dir} ({Movies}, {Series}); first sync in {Delay}s, then every {Interval}s{DryRun}",
      cfg.LibraryDirectory, cfg.MoviesFolder, cfg.SeriesFolder, cfg.StartupDelaySeconds, cfg.SyncIntervalSeconds, cfg.DryRun ? " (DRY RUN)" : "");
    try
    {
      if (!store.Enabled)
      {
        logger.LogError("POSTGRES_HOST is not set: vodlib needs its database (catalog, change tracking), so no pass will run");
        return;
      }
      await Task.Delay(TimeSpan.FromSeconds(cfg.StartupDelaySeconds), stoppingToken);
      await unmatchedStore.EnsureSchemaAsync(stoppingToken);
      var restored = false;
      while (!stoppingToken.IsCancellationRequested)
      {
        try
        {
          await store.EnsureSchemaAsync(stoppingToken);
          // A pause the provider asked for before a restart still holds.
          if (!restored) { await throttle.RestoreAsync(stoppingToken); restored = true; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          logger.LogError(ex, "Could not create the vodlib tables; retrying next pass");
          await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
          continue;
        }
        await sync.RunAsync(stoppingToken);
        await Task.Delay(TimeSpan.FromSeconds(cfg.SyncIntervalSeconds), stoppingToken);
      }
    }
    catch (OperationCanceledException) { }
  }
}

/// <summary>
/// The JSON shape of the catalog's item/meta columns. xcproxy reads them with the same options
/// and its own copies of these records, so renaming a property here is a breaking change there.
/// </summary>
public static class CatalogJson
{
  public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
  {
    Converters = { new JsonStringEnumConverter() },
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
