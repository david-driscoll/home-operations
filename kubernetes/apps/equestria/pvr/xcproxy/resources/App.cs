#!/usr/bin/env -S dotnet run
#:sdk Microsoft.NET.Sdk.Web
#:package System.Text.Json@11.0.1
#:package Npgsql@11.0.0
#:package Microsoft.Data.Sqlite@10.0.16
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property PublishAot=false

// ============================================
// xcproxy: an Xtream Codes API over vodlib's VOD catalog, for TiviMate and friends, plus
// static playlists for Dispatcharr.
//
// Flow:
//   vodlib (pvr/vodlib) reads the provider's VOD M3U lists, matches them on TMDb and publishes
//   the result to its Postgres database: vod_catalog_movie / _series / _series_alias / _episode.
//   VodCatalog reads those tables (every CACHE_TTL) --XtreamMapper--> player_api.php JSON.
//
// Everything about parsing, de-duplication, TMDb matching, series merging, episode numbering
// and the vod_unmatched review queue lives in vodlib; see the header of its App.cs. xcproxy
// serves the best variant of each title (the catalog's), and a stream request is redirected to
// the provider URL the catalog holds.
//
// TmdbCacheSeeder is a one-off for the move to vodlib: it copies xcproxy's old SQLite TMDb
// cache (META_CACHE_FILE) into vodlib's Postgres tmdb_cache once, so vodlib's first pass
// does not look up every title again. Remove it, and the cache volume, once it has run.
//
// NOTE: this file ships as a ConfigMap that Flux runs postBuild substitution over, so a
// dollar sign directly followed by an opening brace is a substitution: use one only for
// real cluster variables (CLUSTER_DOMAIN below), never in code or comments.
// ============================================

using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);

var config = XcProxyConfiguration.LoadFromEnvironment(builder.Configuration);
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<VodCatalog>();
builder.Services.AddSingleton<XtreamMapper>();
builder.Services.AddHostedService<TmdbCacheSeeder>();
builder.Services.AddOutputCache();

var app = builder.Build();
app.UseOutputCache();

// ============================================
// ENDPOINTS
// ============================================

app.MapGet("/", () => Results.Ok("OK"));

app.MapGet("/health", async (VodCatalog catalog, CancellationToken ct) =>
{
  var lib = await catalog.GetAsync(ct);
  return Results.Ok(new
  {
    ok = true,
    movies = lib.Movies.Count,
    series = lib.Series.Count,
    episodes = lib.EpisodesById.Count,
    loaded = lib.LoadedAt.ToUnixTimeSeconds(),
    published = lib.PublishedAt?.ToUnixTimeSeconds(),
    time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
  });
});

// When the catalog was read and when vodlib last published it.
app.MapGet("/stats", async (VodCatalog catalog, CancellationToken ct) =>
{
  var lib = await catalog.GetAsync(ct);
  return Results.Ok(new
  {
    loadedAt = lib.LoadedAt,
    publishedAt = lib.PublishedAt,
    vodlibRun = lib.RunId,
    movies = lib.Movies.Count,
    moviesWithMeta = lib.MovieMeta.Count,
    series = lib.Series.Count,
    seriesWithMeta = lib.SeriesMeta.Count,
    seriesAliases = lib.SeriesById.Count - lib.Series.Count,
    episodes = lib.EpisodesById.Count,
    lastError = catalog.LastError,
  });
});

app.MapGet("/panel_api.php", async (XtreamMapper mapper, CancellationToken ct) => Results.Ok(await mapper.DefaultResponseAsync(ct)));

app.MapGet("/player_api.php", async (string? action, string? category_id, int? vod_id, int? series_id, int? limit, XtreamMapper mapper, CancellationToken ct) =>
{
  return action switch
  {
    "get_live_categories" => Results.Ok(new[] { new XtreamCategory("1", "Live", "0", "live") }),
    "get_live_streams" => Results.Ok(new[] { new XtreamChannel(1, "live", "1", "None", "", "") }),
    "get_vod_categories" => Results.Ok(mapper.MovieCategories()),
    "get_series_categories" => Results.Ok(mapper.SeriesCategories()),
    "get_vod_streams" => Results.Ok(await mapper.VodStreamsAsync(category_id, limit, ct)),
    "get_vod_info" => await mapper.VodInfoAsync(vod_id ?? 0, ct) is { } vod ? Results.Ok(vod) : Results.NotFound(new { error = "not found" }),
    "get_series" => Results.Ok(await mapper.SeriesListAsync(category_id, limit, ct)),
    "get_series_info" => await mapper.SeriesInfoAsync(series_id ?? 0, ct) is { } series ? Results.Ok(series) : Results.NotFound(new { error = "not found" }),
    _ => Results.Ok(await mapper.DefaultResponseAsync(ct)),
  };
}).CacheOutput(p => p.Expire(TimeSpan.FromMinutes(5)).SetVaryByQuery("action", "category_id", "vod_id", "series_id", "limit"));

app.MapGet("/xmltv.php", async (VodCatalog catalog, CancellationToken ct) =>
{
  var lib = await catalog.GetAsync(ct);
  var sb = new StringBuilder();
  sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
  sb.AppendLine("<tv>");
  foreach (var it in lib.Movies)
    sb.AppendLine($"  <channel id=\"movie-{it.StreamId:D}\"><display-name>{WebUtility.HtmlEncode(it.Title)}</display-name></channel>");
  foreach (var s in lib.Series)
    sb.AppendLine($"  <channel id=\"series-{s.SeriesId:D}\"><display-name>{WebUtility.HtmlEncode(s.Name)}</display-name></channel>");
  sb.AppendLine("</tv>");
  return Results.Content(sb.ToString(), "application/xml");
});
app.MapMethods("/xmltv.php", ["HEAD"], () => Results.Ok());

// Streams: redirect to the provider URL (which itself redirects to a seekable MP4).
async Task<IResult> RedirectMovie(int streamId, VodCatalog catalog, CancellationToken ct) =>
  ( await catalog.GetAsync(ct) ).MoviesById.GetValueOrDefault(streamId) is { } m ? Results.Redirect(m.Url) : Results.NotFound();
async Task<IResult> RedirectEpisode(int episodeId, VodCatalog catalog, CancellationToken ct) =>
  ( await catalog.GetAsync(ct) ).EpisodesById.GetValueOrDefault(episodeId) is { } e ? Results.Redirect(e.Item.Url) : Results.NotFound();

app.MapMethods("/movie/{username}/{password}/{stream_id:int}.{ext}", ["HEAD"], () => Results.Ok());
app.MapGet("/movie/{username}/{password}/{stream_id:int}.{ext}", (int stream_id, VodCatalog catalog, CancellationToken ct) => RedirectMovie(stream_id, catalog, ct));
app.MapGet("/movie/{username}/{password}/{stream_id:int}", (int stream_id, VodCatalog catalog, CancellationToken ct) => RedirectMovie(stream_id, catalog, ct));
app.MapMethods("/series/{username}/{password}/{episode_id:int}.{ext}", ["HEAD"], () => Results.Ok());
app.MapGet("/series/{username}/{password}/{episode_id:int}.{ext}", (int episode_id, VodCatalog catalog, CancellationToken ct) => RedirectEpisode(episode_id, catalog, ct));
app.MapGet("/series/{username}/{password}/{episode_id:int}", (int episode_id, VodCatalog catalog, CancellationToken ct) => RedirectEpisode(episode_id, catalog, ct));

app.MapGet("/get.php", async (VodCatalog catalog, CancellationToken ct) =>
{
  var lib = await catalog.GetAsync(ct);
  var host = "https://xcproxy.${CLUSTER_DOMAIN}";
  var sb = new StringBuilder("#EXTM3U\n");
  foreach (var m in lib.Movies)
  {
    var name = m.Year is { } y ? $"{m.Title} ({y})" : m.Title;
    sb.Append($"#EXTINF:-1 tvg-type=\"movie\" tvg-id=\"{m.ImdbId}\" tvg-name=\"{Attr(name)}\" tvg-logo=\"{m.Logo}\" group-title=\"Movie VOD\",{name}\n");
    sb.Append($"{host}/movie/user/pass/{m.StreamId:D}.{m.Ext}\n");
  }
  foreach (var s in lib.Series)
  {
    foreach (var e in lib.Episodes.GetValueOrDefault(s.SeriesId, []))
    {
      var name = $"{s.Name} {e.Item.Label}";
      sb.Append($"#EXTINF:-1 tvg-type=\"series\" tvg-id=\"{s.TmdbId}\" tvg-name=\"{Attr(name)}\" tvg-logo=\"{e.Item.Logo ?? s.Logo}\" group-title=\"{Attr(s.Name)}\",{name}\n");
      sb.Append($"{host}/series/user/pass/{e.Item.Id:D}.{e.Item.Ext}\n");
    }
  }
  return Results.Content(sb.ToString(), "audio/x-mpegurl");

  static string Attr(string s) => s.Replace("\"", "'");
});

// Static playlists mounted from the xcproxy-playlists Secret, e.g. /playlists/usnewson.m3u
// for Dispatcharr. Read on every request so an edited Secret is served without a restart.
app.MapGet("/playlists/{name}", async (string name, XcProxyConfiguration cfg) =>
{
  // Only a bare file name: no path separators, and none of the Secret volume's ..data entries.
  if (!Regex.IsMatch(name, @"^[A-Za-z0-9_-]+\.m3u8?$"))
    return Results.NotFound();
  var path = Path.Combine(cfg.PlaylistsDirectory, name);
  return File.Exists(path) ? Results.Content(await File.ReadAllTextAsync(path), "audio/x-mpegurl") : Results.NotFound();
});

await app.RunAsync();

// ============================================
// CONFIGURATION
// ============================================

public record XcProxyConfiguration
{
  public required string Username { get; init; }
  public required string Password { get; init; }
  /// <summary>How often the catalog is read again from vodlib's database.</summary>
  public required int CacheTtlSeconds { get; init; }
  public required string MovieCategoryId { get; init; }
  public required string SeriesCategoryId { get; init; }
  public required string PosterPreference { get; init; } // tmdb | m3u
  public required string CategoryMode { get; init; } // default | genre
  public required bool CategoryPickFirst { get; init; }
  public required string PlaylistsDirectory { get; init; }
  /// <summary>xcproxy's old SQLite TMDb cache, copied into vodlib's tmdb_cache once (TmdbCacheSeeder).</summary>
  public required string MetaCacheFile { get; init; }
  /// <summary>vodlib's database (VODLIB_POSTGRES_*). Empty: nothing is served.</summary>
  public required string PostgresConnectionString { get; init; }

  public static XcProxyConfiguration LoadFromEnvironment(IConfiguration env) => new()
  {
    PostgresConnectionString = string.IsNullOrWhiteSpace(env["VODLIB_POSTGRES_HOST"]) ? "" : new Npgsql.NpgsqlConnectionStringBuilder
    {
      Host = env["VODLIB_POSTGRES_HOST"],
      Port = int.TryParse(env["VODLIB_POSTGRES_PORT"], out var port) ? port : 5432,
      Database = env["VODLIB_POSTGRES_DB"],
      Username = env["VODLIB_POSTGRES_USER"],
      Password = env["VODLIB_POSTGRES_PASSWORD"],
      ApplicationName = "xcproxy",
      CommandTimeout = 120,
    }.ConnectionString,
    Username = env["XC_USER"] ?? "U",
    Password = env["XC_PASS"] ?? "P",
    CacheTtlSeconds = int.TryParse(env["CACHE_TTL"], out var ttl) && ttl > 0 ? ttl : 14400,
    MovieCategoryId = env["MOVIE_CAT_ID"] ?? "42926828",
    SeriesCategoryId = env["SERIES_CAT_ID"] ?? "42984329",
    PosterPreference = ( env["POSTER_PREFERENCE"] ?? "tmdb" ).Trim().ToLowerInvariant(),
    CategoryMode = ( env["CATEGORY_MODE"] ?? "genre" ).Trim().ToLowerInvariant(),
    CategoryPickFirst = IsTruthy(env["CATEGORY_PICK_FIRST"] ?? "true"),
    PlaylistsDirectory = env["PLAYLISTS_DIR"] ?? "/playlists",
    MetaCacheFile = env["META_CACHE_FILE"] ?? "/cache/tmdb_cache.json",
  };

  static bool IsTruthy(string? v) => v?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
}

// ============================================
// CATALOG MODEL: vodlib's records, as its CatalogJson writes them
// ============================================
// Only the properties xcproxy uses; anything else in the JSON is ignored.

public enum Numbering { SeasonEpisode, Daily, SeasonPack, None }

public sealed record MovieItem(
  int StreamId, string Title, int? Year, string? ImdbId, int? TmdbId,
  string? Logo, string Quality, string Source, string Url, string Ext, int Variants);

public sealed record EpisodeItem(
  int Id, int SeriesId, Numbering Numbering, int Season, int Episode, DateOnly? AirDate,
  string Title, string Quality, string Source, string? Logo, string Url, string Ext)
{
  /// <summary>The provider's own numbering: the air date for a dated episode.</summary>
  public string Label => Numbering == Numbering.Daily && AirDate is { } d
    ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    : $"S{Season:00}E{Episode:00}";
}

public sealed record SeriesItem(int SeriesId, string Name, int? TmdbId, int? Year, string? Logo);

public sealed record GenreRef(int Id, string Name);

public sealed record MovieMeta(
  int TmdbId, string? ImdbId, string Title, string? OriginalTitle, string? ReleaseDate, string? Overview,
  string? PosterPath, string? BackdropPath, IReadOnlyList<GenreRef> Genres, double Rating, int? Runtime,
  string Cast, string Director, string Country, string Certification, string Trailer);

public sealed record SeasonRef(int Number, int Id, string Name, string? AirDate, int EpisodeCount, string? Overview, string? PosterPath);

public sealed record SeriesMeta(
  int TmdbId, string Name, string? OriginalName, string? FirstAirDate, string? Overview,
  string? PosterPath, string? BackdropPath, IReadOnlyList<GenreRef> Genres, double Rating, int? EpisodeRuntime,
  string Cast, string Creators, string Certification, string Trailer, IReadOnlyList<SeasonRef> Seasons);

public sealed record EpisodeMeta(int Season, int Episode, string Name, string? Overview, string? AirDate, string? StillPath, int? Runtime, double Rating);

/// <summary>An episode in its final numbering (vodlib resolved dated episodes against TMDb).</summary>
public sealed record CatalogEpisode(EpisodeItem Item, int Season, int Episode, EpisodeMeta? Meta);

public sealed record CatalogSnapshot(
  DateTimeOffset LoadedAt,
  DateTimeOffset? PublishedAt,
  long? RunId,
  IReadOnlyList<MovieItem> Movies,
  FrozenDictionary<int, MovieItem> MoviesById,
  FrozenDictionary<int, MovieMeta> MovieMeta,
  IReadOnlyList<SeriesItem> Series,
  /// <summary>By series id, and by the ids of the series merged into it (old TiviMate favourites).</summary>
  FrozenDictionary<int, SeriesItem> SeriesById,
  FrozenDictionary<int, SeriesMeta> SeriesMeta,
  /// <summary>" (1993)" or " (2000, GB)" for series whose display name another series also uses.</summary>
  FrozenDictionary<int, string> SeriesNameSuffix,
  /// <summary>Per series id, in season/episode order.</summary>
  FrozenDictionary<int, IReadOnlyList<CatalogEpisode>> Episodes,
  FrozenDictionary<int, CatalogEpisode> EpisodesById)
{
  public static readonly CatalogSnapshot Empty = new(
    DateTimeOffset.MinValue, null, null, [], FrozenDictionary<int, MovieItem>.Empty, FrozenDictionary<int, MovieMeta>.Empty,
    [], FrozenDictionary<int, SeriesItem>.Empty, FrozenDictionary<int, SeriesMeta>.Empty, FrozenDictionary<int, string>.Empty,
    FrozenDictionary<int, IReadOnlyList<CatalogEpisode>>.Empty, FrozenDictionary<int, CatalogEpisode>.Empty);
}

// ============================================
// CATALOG: read vodlib's tables, every CACHE_TTL
// ============================================

public sealed class VodCatalog(XcProxyConfiguration cfg, ILogger<VodCatalog> logger)
{
  /// <summary>Same options as vodlib's CatalogJson.</summary>
  static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

  readonly SemaphoreSlim gate = new(1, 1);
  CatalogSnapshot current = CatalogSnapshot.Empty;
  DateTimeOffset nextLoad = DateTimeOffset.MinValue;

  public string? LastError { get; private set; }

  /// <summary>
  /// The catalog, read again once CACHE_TTL has passed. A failed read keeps serving the last
  /// one and is retried after a minute; only the very first read makes a request wait.
  /// </summary>
  public async Task<CatalogSnapshot> GetAsync(CancellationToken ct)
  {
    if (DateTimeOffset.UtcNow < nextLoad) return current;
    if (current.LoadedAt != DateTimeOffset.MinValue)
    {
      if (gate.CurrentCount > 0) _ = Task.Run(() => ReloadAsync(CancellationToken.None));
      return current;
    }
    await ReloadAsync(ct);
    return current;
  }

  async Task ReloadAsync(CancellationToken ct)
  {
    if (!await gate.WaitAsync(0, ct))
    {
      // Someone else is loading: the first caller waits for it, the rest keep the old snapshot.
      if (current.LoadedAt == DateTimeOffset.MinValue) { await gate.WaitAsync(ct); gate.Release(); }
      return;
    }
    try
    {
      if (DateTimeOffset.UtcNow < nextLoad) return;
      if (cfg.PostgresConnectionString.Length == 0)
      {
        LastError = "VODLIB_POSTGRES_HOST is not set";
        logger.LogError("VODLIB_POSTGRES_HOST is not set; there is no catalog to serve");
        nextLoad = DateTimeOffset.UtcNow.AddSeconds(cfg.CacheTtlSeconds);
        return;
      }
      var sw = System.Diagnostics.Stopwatch.StartNew();
      current = await LoadAsync(ct);
      LastError = null;
      nextLoad = DateTimeOffset.UtcNow.AddSeconds(cfg.CacheTtlSeconds);
      logger.LogInformation("Read the catalog published {Published:u} (vodlib run {Run}): {Movies} movies, {Series} series, {Episodes} episodes in {Elapsed}",
        current.PublishedAt, current.RunId, current.Movies.Count, current.Series.Count, current.EpisodesById.Count, sw.Elapsed);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      // Before vodlib's first pass the tables do not exist yet (42P01): that is not news.
      LastError = ex.Message;
      if (ex is Npgsql.PostgresException { SqlState: "42P01" })
        logger.LogWarning("vodlib has not published a catalog yet; retrying in a minute");
      else
        logger.LogError(ex, "Reading the catalog failed; serving the last one and retrying in a minute");
      nextLoad = DateTimeOffset.UtcNow.AddMinutes(1);
    }
    finally { gate.Release(); }
  }

  async Task<CatalogSnapshot> LoadAsync(CancellationToken ct)
  {
    await using var conn = new Npgsql.NpgsqlConnection(cfg.PostgresConnectionString);
    await conn.OpenAsync(ct);
    // One snapshot of all five tables, even if vodlib publishes halfway through.
    await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

    DateTimeOffset? publishedAt = null;
    long? runId = null;
    await using (var cmd = new Npgsql.NpgsqlCommand("select published_at, run_id from vod_catalog_state where id = 1", conn, tx))
    await using (var r = await cmd.ExecuteReaderAsync(ct))
      if (await r.ReadAsync(ct))
      {
        publishedAt = r.GetFieldValue<DateTimeOffset>(0);
        runId = r.IsDBNull(1) ? null : r.GetInt64(1);
      }

    var movies = new List<MovieItem>();
    var movieMeta = new Dictionary<int, MovieMeta>();
    await using (var cmd = new Npgsql.NpgsqlCommand("select item::text, meta::text from vod_catalog_movie order by title, stream_id", conn, tx))
    await using (var r = await cmd.ExecuteReaderAsync(ct))
      while (await r.ReadAsync(ct))
      {
        var m = JsonSerializer.Deserialize<MovieItem>(r.GetString(0), Json)!;
        movies.Add(m);
        if (!r.IsDBNull(1)) movieMeta[m.StreamId] = JsonSerializer.Deserialize<MovieMeta>(r.GetString(1), Json)!;
      }

    var series = new List<SeriesItem>();
    var seriesMeta = new Dictionary<int, SeriesMeta>();
    var suffix = new Dictionary<int, string>();
    await using (var cmd = new Npgsql.NpgsqlCommand("select item::text, meta::text, name_suffix from vod_catalog_series order by name, series_id", conn, tx))
    await using (var r = await cmd.ExecuteReaderAsync(ct))
      while (await r.ReadAsync(ct))
      {
        var s = JsonSerializer.Deserialize<SeriesItem>(r.GetString(0), Json)!;
        series.Add(s);
        if (!r.IsDBNull(1)) seriesMeta[s.SeriesId] = JsonSerializer.Deserialize<SeriesMeta>(r.GetString(1), Json)!;
        if (r.GetString(2) is { Length: > 0 } sfx) suffix[s.SeriesId] = sfx;
      }
    var seriesById = series.ToDictionary(s => s.SeriesId);
    await using (var cmd = new Npgsql.NpgsqlCommand("select alias_id, series_id from vod_catalog_series_alias", conn, tx))
    await using (var r = await cmd.ExecuteReaderAsync(ct))
      while (await r.ReadAsync(ct))
        if (seriesById.GetValueOrDefault(r.GetInt32(1)) is { } target)
          seriesById.TryAdd(r.GetInt32(0), target);

    var episodes = new Dictionary<int, List<CatalogEpisode>>();
    await using (var cmd = new Npgsql.NpgsqlCommand(
      "select series_id, season, episode, item::text, meta::text from vod_catalog_episode order by series_id, season, episode", conn, tx))
    await using (var r = await cmd.ExecuteReaderAsync(ct))
      while (await r.ReadAsync(ct))
      {
        var e = new CatalogEpisode(
          JsonSerializer.Deserialize<EpisodeItem>(r.GetString(3), Json)!, r.GetInt32(1), r.GetInt32(2),
          r.IsDBNull(4) ? null : JsonSerializer.Deserialize<EpisodeMeta>(r.GetString(4), Json));
        var sid = r.GetInt32(0);
        if (!episodes.TryGetValue(sid, out var list)) episodes[sid] = list = [];
        list.Add(e);
      }
    await tx.CommitAsync(ct);

    return new CatalogSnapshot(
      DateTimeOffset.UtcNow, publishedAt, runId,
      movies, movies.ToFrozenDictionary(m => m.StreamId), movieMeta.ToFrozenDictionary(),
      series, seriesById.ToFrozenDictionary(), seriesMeta.ToFrozenDictionary(), suffix.ToFrozenDictionary(),
      episodes.ToFrozenDictionary(kv => kv.Key, kv => (IReadOnlyList<CatalogEpisode>)kv.Value),
      episodes.Values.SelectMany(l => l).ToFrozenDictionary(e => e.Item.Id));
  }
}

// ============================================
// ONE-OFF: seed vodlib's TMDb cache from xcproxy's old SQLite one
// ============================================

/// <summary>
/// Copies the unexpired rows of the SQLite cache xcproxy kept (NeoSmart's schema: key, value,
/// expiry in UTC .NET ticks) into vodlib's Postgres tmdb_cache (Microsoft.Extensions.Caching.Postgres's
/// schema), once: a .seeded file next to the SQLite one marks it done. Both sides hold FusionCache's
/// serialized entries under the same keys, so the bytes move as they are. Existing rows win.
/// </summary>
sealed class TmdbCacheSeeder(XcProxyConfiguration cfg, ILogger<TmdbCacheSeeder> logger) : BackgroundService
{
  // The table as Microsoft.Extensions.Caching.Postgres creates it, but logged (vodlib sets UseWAL).
  const string CreateTable = """
    create table if not exists public.tmdb_cache (
      id                          varchar(449) collate "C" not null primary key,
      value                       bytea not null,
      expiresattime               timestamptz not null,
      slidingexpirationinseconds  bigint,
      absoluteexpiration          timestamptz
    );
    create index if not exists ix_expiresattime on public.tmdb_cache (expiresattime);
    """;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    var marker = cfg.MetaCacheFile + ".seeded";
    if (cfg.PostgresConnectionString.Length == 0 || !File.Exists(cfg.MetaCacheFile) || File.Exists(marker)) return;
    for (var attempt = 1; !stoppingToken.IsCancellationRequested; attempt++)
    {
      try
      {
        var (read, copied) = await SeedAsync(stoppingToken);
        await File.WriteAllTextAsync(marker, $"{DateTimeOffset.UtcNow:O} read={read} copied={copied}\n", stoppingToken);
        logger.LogInformation("Seeded vodlib's tmdb_cache: {Copied} of {Read} unexpired entries copied", copied, read);
        return;
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        // The vodlib database appears with vodlib; until then the credentials (or the database) are missing.
        logger.LogWarning("Seeding tmdb_cache failed (attempt {Attempt}): {Error}; retrying in 5 minutes", attempt, ex.Message);
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
      }
    }
  }

  async Task<(int Read, int Copied)> SeedAsync(CancellationToken ct)
  {
    var rows = new List<(string Key, byte[] Value, DateTime Expiry)>();
    var nowTicks = DateTime.UtcNow.Ticks;
    await using (var sqlite = new Microsoft.Data.Sqlite.SqliteConnection(
      new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = cfg.MetaCacheFile, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ToString()))
    {
      await sqlite.OpenAsync(ct);
      await using var cmd = sqlite.CreateCommand();
      cmd.CommandText = "select key, value, expiry from cache where value is not null and expiry > $now";
      cmd.Parameters.AddWithValue("$now", nowTicks);
      await using var r = await cmd.ExecuteReaderAsync(ct);
      while (await r.ReadAsync(ct))
        rows.Add((r.GetString(0), (byte[])r.GetValue(1), new DateTime(r.GetInt64(2), DateTimeKind.Utc)));
    }

    await using var conn = new Npgsql.NpgsqlConnection(cfg.PostgresConnectionString);
    await conn.OpenAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    await using (var cmd = new Npgsql.NpgsqlCommand(CreateTable + "create temp table seed (like public.tmdb_cache) on commit drop;", conn, tx))
      await cmd.ExecuteNonQueryAsync(ct);
    await using (var copy = await conn.BeginBinaryImportAsync("copy seed (id, value, expiresattime, absoluteexpiration) from stdin (format binary)", ct))
    {
      foreach (var (key, value, expiry) in rows)
      {
        await copy.StartRowAsync(ct);
        await copy.WriteAsync(key, NpgsqlTypes.NpgsqlDbType.Varchar, ct);
        await copy.WriteAsync(value, NpgsqlTypes.NpgsqlDbType.Bytea, ct);
        await copy.WriteAsync(expiry, NpgsqlTypes.NpgsqlDbType.TimestampTz, ct);
        await copy.WriteAsync(expiry, NpgsqlTypes.NpgsqlDbType.TimestampTz, ct);
      }
      await copy.CompleteAsync(ct);
    }
    int copied;
    await using (var cmd = new Npgsql.NpgsqlCommand(
      "insert into public.tmdb_cache select * from seed where length(id) <= 449 on conflict (id) do nothing", conn, tx))
      copied = await cmd.ExecuteNonQueryAsync(ct);
    await tx.CommitAsync(ct);
    return (rows.Count, copied);
  }
}

// ============================================
// XTREAM MAPPING: catalog -> Xtream JSON
// ============================================

public sealed class XtreamMapper(VodCatalog catalog, XcProxyConfiguration cfg)
{
  static readonly DateTimeOffset StartTime = DateTimeOffset.UtcNow;
  const string ImageBase = "https://image.tmdb.org/t/p/";

  static readonly IReadOnlyList<GenreRef> MovieGenres =
  [
    new(28, "Action"), new(12, "Adventure"), new(16, "Animation"), new(35, "Comedy"), new(80, "Crime"),
    new(99, "Documentary"), new(18, "Drama"), new(10751, "Family"), new(14, "Fantasy"), new(36, "History"),
    new(27, "Horror"), new(10402, "Music"), new(9648, "Mystery"), new(10749, "Romance"), new(878, "Science Fiction"),
    new(10770, "TV Movie"), new(53, "Thriller"), new(10752, "War"), new(37, "Western"),
  ];

  static readonly IReadOnlyList<GenreRef> TvGenres =
  [
    new(10759, "Action & Adventure"), new(16, "Animation"), new(35, "Comedy"), new(80, "Crime"), new(99, "Documentary"),
    new(18, "Drama"), new(10751, "Family"), new(10762, "Kids"), new(9648, "Mystery"), new(10763, "News"),
    new(10764, "Reality"), new(10765, "Sci-Fi & Fantasy"), new(10766, "Soap"), new(10767, "Talk"),
    new(10768, "War & Politics"), new(37, "Western"),
  ];

  bool GenreMode => cfg.CategoryMode == "genre";

  public IEnumerable<XtreamCategory> MovieCategories() => Categories(MovieGenres, cfg.MovieCategoryId, "Movies", "movie");
  public IEnumerable<XtreamCategory> SeriesCategories() => Categories(TvGenres, cfg.SeriesCategoryId, "Series", "series");

  IEnumerable<XtreamCategory> Categories(IReadOnlyList<GenreRef> genres, string fallbackId, string fallbackName, string type)
  {
    if (!GenreMode)
      return [new XtreamCategory(fallbackId, fallbackName, "0", type)];
    return genres.OrderBy(g => g.Name)
      .Select(g => new XtreamCategory(g.Id.ToString(CultureInfo.InvariantCulture), g.Name, "0", type))
      .Prepend(new XtreamCategory(fallbackId, "Uncategorized", "0", type));
  }

  (string Primary, IReadOnlyList<string> All) CategoryIds(IReadOnlyList<GenreRef>? genres, string fallbackId)
  {
    if (!GenreMode || genres is not { Count: > 0 })
      return (fallbackId, [fallbackId]);
    var all = genres.Select(g => g.Id.ToString(CultureInfo.InvariantCulture)).ToList();
    var primary = cfg.CategoryPickFirst ? genres.OrderBy(g => g.Name).First().Id.ToString(CultureInfo.InvariantCulture) : all[0];
    return (primary, all);
  }

  string Poster(string? tmdbPath, string? providerLogo) =>
    cfg.PosterPreference == "m3u"
      ? providerLogo ?? Image("w500", tmdbPath) ?? ""
      : Image("w500", tmdbPath) ?? providerLogo ?? "";

  static string? Image(string size, string? path) => string.IsNullOrEmpty(path) ? null : ImageBase + size + path;
  static IReadOnlyList<string> Backdrops(string? path) => Image("w780", path) is { } b ? [b] : [];
  static string Rating(double? r) => ( r ?? 0 ).ToString("0.0", CultureInfo.InvariantCulture);
  static string Plot(string? s) => s is null ? "" : s.Length > 1000 ? s[..1000] : s;
  static string Unix(string? date) =>
    DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
      ? new DateTimeOffset(d).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
      : StartTime.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
  static string Duration(int? minutes) => minutes is { } m ? TimeSpan.FromMinutes(m).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) : "";
  static int? YearOf(string? date) => date is { Length: >= 4 } && int.TryParse(date[..4], out var y) ? y : null;

  // ---- movies ----

  public async Task<IReadOnlyList<XtreamVodStream>> VodStreamsAsync(string? categoryId, int? limit, CancellationToken ct)
  {
    var lib = await catalog.GetAsync(ct);
    var result = lib.Movies.Select(m => VodStream(m, lib.MovieMeta.GetValueOrDefault(m.StreamId)));
    if (!string.IsNullOrEmpty(categoryId) && categoryId != "0")
      result = result.Where(s => s.CategoryIds.Contains(categoryId));
    if (limit is > 0)
      result = result.Take(limit.Value);
    return result.ToList();
  }

  XtreamVodStream VodStream(MovieItem m, MovieMeta? md)
  {
    var (cat, cats) = CategoryIds(md?.Genres, cfg.MovieCategoryId);
    return new XtreamVodStream(
      m.StreamId, cat, cats,
      Name: md?.Title is { Length: > 0 } t ? t : m.Title,
      Title: md?.Title is { Length: > 0 } t2 ? t2 : m.Title,
      Year: YearOf(md?.ReleaseDate) ?? m.Year,
      StreamType: "movie",
      StreamIcon: Poster(md?.PosterPath, m.Logo),
      Rating: Rating(md?.Rating),
      Added: Unix(md?.ReleaseDate),
      Plot: Plot(md?.Overview),
      Cast: md?.Cast ?? "",
      Director: md?.Director ?? "",
      Genre: string.Join(", ", md?.Genres.Select(g => g.Name) ?? []),
      YoutubeTrailer: md?.Trailer ?? "",
      EpisodeRunTime: ( md?.Runtime ?? 0 ) * 60,
      ReleaseDate: md?.ReleaseDate ?? ( m.Year is { } y ? $"{y}-01-01" : "" ),
      ContainerExtension: m.Ext,
      DirectSource: "",
      CustomSid: "",
      TmdbId: ( md is { TmdbId: > 0 } ? md.TmdbId : m.TmdbId )?.ToString(CultureInfo.InvariantCulture) ?? "");
  }

  public async Task<XtreamVodDetail?> VodInfoAsync(int vodId, CancellationToken ct)
  {
    var lib = await catalog.GetAsync(ct);
    if (lib.MoviesById.GetValueOrDefault(vodId) is not { } m) return null;
    var md = lib.MovieMeta.GetValueOrDefault(m.StreamId);
    var stream = VodStream(m, md);
    var poster = Poster(md?.PosterPath, m.Logo);
    var info = new XtreamVodInfo(
      Actors: md?.Cast ?? "",
      StreamId: m.StreamId,
      Age: md?.Certification ?? "",
      BackdropPath: Backdrops(md?.BackdropPath),
      Bitrate: 0,
      Cast: md?.Cast ?? "",
      Country: md?.Country ?? "",
      CoverBig: poster,
      Description: Plot(md?.Overview),
      Director: md?.Director ?? "",
      Duration: Duration(md?.Runtime),
      DurationSecs: ( md?.Runtime ?? 0 ) * 60,
      EpisodeRunTime: ( md?.Runtime ?? 0 ) * 60,
      Genre: stream.Genre,
      MovieImage: poster,
      MpaaRating: md?.Certification ?? "",
      Name: stream.Name,
      OName: md?.OriginalTitle ?? stream.Name,
      Plot: Plot(md?.Overview),
      Rating: stream.Rating,
      ReleaseDate: stream.ReleaseDate,
      TmdbId: md?.TmdbId ?? 0,
      YoutubeTrailer: md?.Trailer ?? "",
      Video: new { quality = m.Quality, source = m.Source, variants = m.Variants });
    return new XtreamVodDetail(info, stream);
  }

  // ---- series ----

  string SeriesName(CatalogSnapshot lib, SeriesItem s, SeriesMeta? md)
  {
    var name = md?.Name is { Length: > 0 } n ? n : s.Name;
    // Two shows sharing a name (Frasier 1993 and 2023) get their first-air year, and the country if that ties too.
    return name + lib.SeriesNameSuffix.GetValueOrDefault(s.SeriesId, "");
  }

  public async Task<IReadOnlyList<XtreamSeriesStream>> SeriesListAsync(string? categoryId, int? limit, CancellationToken ct)
  {
    var lib = await catalog.GetAsync(ct);
    var result = lib.Series.Select(s => SeriesStream(lib, s, lib.SeriesMeta.GetValueOrDefault(s.SeriesId)));
    if (!string.IsNullOrEmpty(categoryId) && categoryId != "0")
      result = result.Where(s => s.CategoryIds.Contains(categoryId));
    if (limit is > 0)
      result = result.Take(limit.Value);
    return result.ToList();
  }

  XtreamSeriesStream SeriesStream(CatalogSnapshot lib, SeriesItem s, SeriesMeta? md)
  {
    var (cat, cats) = CategoryIds(md?.Genres, cfg.SeriesCategoryId);
    var lastAdded = lib.Episodes.GetValueOrDefault(s.SeriesId, [])
      .Select(e => e.Item.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Max();
    return new XtreamSeriesStream(
      s.SeriesId,
      SeriesName(lib, s, md),
      Backdrops(md?.BackdropPath),
      cat, cats,
      Cover: Poster(md?.PosterPath, s.Logo),
      Cast: md?.Cast ?? "",
      Director: md?.Creators ?? "",
      Genre: string.Join(", ", md?.Genres.Select(g => g.Name) ?? []),
      Plot: Plot(md?.Overview),
      EpisodeRunTime: md?.EpisodeRuntime?.ToString(CultureInfo.InvariantCulture) ?? "",
      ReleaseDate: md?.FirstAirDate ?? ( s.Year is { } y ? $"{y}-01-01" : "" ),
      LastModified: Unix(lastAdded ?? md?.FirstAirDate),
      Rating: Rating(md?.Rating),
      YoutubeTrailer: md?.Trailer ?? "",
      TmdbId: ( md?.TmdbId ?? s.TmdbId )?.ToString(CultureInfo.InvariantCulture) ?? "");
  }

  public async Task<XtreamSeriesDetail?> SeriesInfoAsync(int seriesId, CancellationToken ct)
  {
    var lib = await catalog.GetAsync(ct);
    if (lib.SeriesById.GetValueOrDefault(seriesId) is not { } s) return null;
    var md = lib.SeriesMeta.GetValueOrDefault(s.SeriesId);
    var info = SeriesStream(lib, s, md);
    // Already in final numbering: vodlib placed dated episodes by TMDb air date.
    var resolved = lib.Episodes.GetValueOrDefault(s.SeriesId, []);

    var episodes = new Dictionary<string, IReadOnlyList<XtreamSeriesEpisode>>();
    var seasons = new List<XtreamSeriesSeason>();
    foreach (var g in resolved.GroupBy(r => r.Season).OrderBy(g => g.Key))
    {
      var sref = md?.Seasons.FirstOrDefault(x => x.Number == g.Key);
      var cover = Image("w500", sref?.PosterPath) ?? info.Cover;
      seasons.Add(new XtreamSeriesSeason(
        sref?.AirDate ?? "", sref?.EpisodeCount ?? g.Count(), sref?.Id ?? g.Key,
        sref?.Name ?? ( g.Key == 0 ? "Specials" : $"Season {g.Key}" ), Plot(sref?.Overview), g.Key, cover, cover));
      episodes[g.Key.ToString(CultureInfo.InvariantCulture)] = g.OrderBy(r => r.Episode).Select(r => new XtreamSeriesEpisode(
        Id: r.Item.Id.ToString(CultureInfo.InvariantCulture),
        SeriesId: s.SeriesId,
        EpisodeNum: r.Episode,
        Season: r.Season,
        Title: EpisodeTitle(r.Item, r.Season, r.Episode, r.Meta),
        Added: Unix(r.Meta?.AirDate ?? r.Item.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        ContainerExtension: r.Item.Ext,
        DirectSource: "",
        CustomSid: "",
        Subtitles: [],
        Info: new XtreamEpisodeInfo(
          TmdbId: md?.TmdbId ?? 0,
          ReleaseDate: r.Meta?.AirDate ?? r.Item.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
          Plot: Plot(r.Meta?.Overview),
          DurationSecs: ( r.Meta?.Runtime ?? md?.EpisodeRuntime ?? 0 ) * 60,
          Duration: Duration(r.Meta?.Runtime ?? md?.EpisodeRuntime),
          MovieImage: Image("w300", r.Meta?.StillPath) ?? r.Item.Logo ?? info.Cover,
          Rating: Rating(r.Meta?.Rating),
          Season: r.Season.ToString(CultureInfo.InvariantCulture)))).ToList();
    }
    return new XtreamSeriesDetail(episodes, info, seasons);
  }

  static string EpisodeTitle(EpisodeItem e, int season, int episode, EpisodeMeta? em)
  {
    var name = em?.Name is { Length: > 0 } n && !n.StartsWith("Episode ", StringComparison.Ordinal) ? n
      : e.Title.Length > 0 ? e.Title
      : em?.Name ?? "";
    var label = e.Numbering == Numbering.Daily && em is null && e.AirDate is { } d
      ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
      : $"S{season:00}E{episode:00}";
    return name.Length > 0 ? $"{label} - {name}" : label;
  }

  // ---- account ----

  public async Task<object> DefaultResponseAsync(CancellationToken ct)
  {
    await catalog.GetAsync(ct);
    return new
    {
      user_info = new UserInfo(1, "Active", cfg.Username, cfg.Password, 0, 1, 0,
        StartTime.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        StartTime.AddYears(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        "hello from k8s", ["m3u8", "ts", "mp4", "mkv"]),
      server_info = new ServerInfo("xcproxy.${CLUSTER_DOMAIN}", "443", "443", "https", "0", "UTC",
        DateTimeOffset.UtcNow.ToUnixTimeSeconds(), DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), true, 2),
      categories = new { live = Array.Empty<XtreamCategory>(), movie = MovieCategories(), series = SeriesCategories() },
      available_channels = Array.Empty<string>(),
    };
  }
}

// ============================================
// XTREAM WIRE FORMAT
// ============================================

public record XtreamCategory(
  [property: JsonPropertyName("category_id")] string CategoryId,
  [property: JsonPropertyName("category_name")] string CategoryName,
  [property: JsonPropertyName("parent_id")] string ParentId,
  [property: JsonPropertyName("type")] string Type);

public record XtreamChannel(
  [property: JsonPropertyName("stream_id")] int StreamId,
  [property: JsonPropertyName("stream_type")] string StreamType,
  [property: JsonPropertyName("category_id")] string CategoryId,
  [property: JsonPropertyName("name")] string Name,
  [property: JsonPropertyName("stream_url")] string StreamUrl,
  [property: JsonPropertyName("stream_icon")] string StreamIcon);

public record XtreamVodStream(
  [property: JsonPropertyName("stream_id")] int StreamId,
  [property: JsonPropertyName("category_id")] string CategoryId,
  [property: JsonPropertyName("category_ids")] IReadOnlyList<string> CategoryIds,
  [property: JsonPropertyName("name")] string Name,
  [property: JsonPropertyName("title")] string Title,
  [property: JsonPropertyName("year")] int? Year,
  [property: JsonPropertyName("stream_type")] string StreamType,
  [property: JsonPropertyName("stream_icon")] string StreamIcon,
  [property: JsonPropertyName("rating")] string Rating,
  [property: JsonPropertyName("added")] string Added,
  [property: JsonPropertyName("plot")] string Plot,
  [property: JsonPropertyName("cast")] string Cast,
  [property: JsonPropertyName("director")] string Director,
  [property: JsonPropertyName("genre")] string Genre,
  [property: JsonPropertyName("youtube_trailer")] string YoutubeTrailer,
  [property: JsonPropertyName("episode_run_time")] int EpisodeRunTime,
  [property: JsonPropertyName("release_date")] string ReleaseDate,
  [property: JsonPropertyName("container_extension")] string ContainerExtension,
  [property: JsonPropertyName("direct_source")] string DirectSource,
  [property: JsonPropertyName("custom_sid")] string CustomSid,
  [property: JsonPropertyName("tmdb")] string TmdbId)
{
  [JsonPropertyName("releasedate")] public string OtherReleaseDate => ReleaseDate;
  [JsonPropertyName("num")] public int Num => StreamId;
  [JsonPropertyName("rating_5based")] public double Rating5Based => double.Parse(Rating, CultureInfo.InvariantCulture) / 2.0;
}

public record XtreamVodInfo(
  [property: JsonPropertyName("actors")] string Actors,
  [property: JsonPropertyName("stream_id")] int StreamId,
  [property: JsonPropertyName("age")] string Age,
  [property: JsonPropertyName("backdrop_path")] IReadOnlyList<string> BackdropPath,
  [property: JsonPropertyName("bitrate")] int Bitrate,
  [property: JsonPropertyName("cast")] string Cast,
  [property: JsonPropertyName("country")] string Country,
  [property: JsonPropertyName("cover_big")] string CoverBig,
  [property: JsonPropertyName("description")] string Description,
  [property: JsonPropertyName("director")] string Director,
  [property: JsonPropertyName("duration")] string Duration,
  [property: JsonPropertyName("duration_secs")] int DurationSecs,
  [property: JsonPropertyName("episode_run_time")] int EpisodeRunTime,
  [property: JsonPropertyName("genre")] string Genre,
  [property: JsonPropertyName("movie_image")] string MovieImage,
  [property: JsonPropertyName("mpaa_rating")] string MpaaRating,
  [property: JsonPropertyName("name")] string Name,
  [property: JsonPropertyName("o_name")] string OName,
  [property: JsonPropertyName("plot")] string Plot,
  [property: JsonPropertyName("rating")] string Rating,
  [property: JsonPropertyName("release_date")] string ReleaseDate,
  [property: JsonPropertyName("tmdb_id")] int TmdbId,
  [property: JsonPropertyName("youtube_trailer")] string YoutubeTrailer,
  [property: JsonPropertyName("video")] object Video)
{
  [JsonPropertyName("releasedate")] public string OtherReleaseDate => ReleaseDate;
}

public record XtreamVodDetail(
  [property: JsonPropertyName("info")] XtreamVodInfo Info,
  [property: JsonPropertyName("movie_data")] XtreamVodStream MovieData);

public record XtreamSeriesStream(
  [property: JsonPropertyName("series_id")] int SeriesId,
  [property: JsonPropertyName("name")] string Name,
  [property: JsonPropertyName("backdrop_path")] IReadOnlyList<string> BackdropPath,
  [property: JsonPropertyName("category_id")] string CategoryId,
  [property: JsonPropertyName("category_ids")] IReadOnlyList<string> CategoryIds,
  [property: JsonPropertyName("cover")] string Cover,
  [property: JsonPropertyName("cast")] string Cast,
  [property: JsonPropertyName("director")] string Director,
  [property: JsonPropertyName("genre")] string Genre,
  [property: JsonPropertyName("plot")] string Plot,
  [property: JsonPropertyName("episode_run_time")] string EpisodeRunTime,
  [property: JsonPropertyName("release_date")] string ReleaseDate,
  [property: JsonPropertyName("last_modified")] string LastModified,
  [property: JsonPropertyName("rating")] string Rating,
  [property: JsonPropertyName("youtube_trailer")] string YoutubeTrailer,
  [property: JsonPropertyName("tmdb")] string TmdbId)
{
  [JsonPropertyName("releaseDate")] public string OtherReleaseDate => ReleaseDate;
  [JsonPropertyName("num")] public int Num => SeriesId;
  [JsonPropertyName("rating_5based")] public double Rating5Based => double.Parse(Rating, CultureInfo.InvariantCulture) / 2.0;
}

public record XtreamSeriesDetail(
  [property: JsonPropertyName("episodes")] Dictionary<string, IReadOnlyList<XtreamSeriesEpisode>> Episodes,
  [property: JsonPropertyName("info")] XtreamSeriesStream Info,
  [property: JsonPropertyName("seasons")] IReadOnlyList<XtreamSeriesSeason> Seasons);

public record XtreamSeriesSeason(
  [property: JsonPropertyName("air_date")] string AirDate,
  [property: JsonPropertyName("episode_count")] int EpisodeCount,
  [property: JsonPropertyName("id")] int Id,
  [property: JsonPropertyName("name")] string Name,
  [property: JsonPropertyName("overview")] string Overview,
  [property: JsonPropertyName("season_number")] int SeasonNumber,
  [property: JsonPropertyName("cover")] string Cover,
  [property: JsonPropertyName("cover_big")] string CoverBig);

public record XtreamSeriesEpisode(
  [property: JsonPropertyName("id")] string Id,
  [property: JsonPropertyName("series_id")] int SeriesId,
  [property: JsonPropertyName("episode_num")] int EpisodeNum,
  [property: JsonPropertyName("season")] int Season,
  [property: JsonPropertyName("title")] string Title,
  [property: JsonPropertyName("added")] string Added,
  [property: JsonPropertyName("container_extension")] string ContainerExtension,
  [property: JsonPropertyName("direct_source")] string DirectSource,
  [property: JsonPropertyName("custom_sid")] string CustomSid,
  [property: JsonPropertyName("subtitles")] IReadOnlyList<string> Subtitles,
  [property: JsonPropertyName("info")] XtreamEpisodeInfo Info);

/// <summary>Per-episode info, the shape real Xtream panels send.</summary>
public record XtreamEpisodeInfo(
  [property: JsonPropertyName("tmdb_id")] int TmdbId,
  [property: JsonPropertyName("release_date")] string ReleaseDate,
  [property: JsonPropertyName("plot")] string Plot,
  [property: JsonPropertyName("duration_secs")] int DurationSecs,
  [property: JsonPropertyName("duration")] string Duration,
  [property: JsonPropertyName("movie_image")] string MovieImage,
  [property: JsonPropertyName("rating")] string Rating,
  [property: JsonPropertyName("season")] string Season);

public record UserInfo(
  [property: JsonPropertyName("auth")] int Auth,
  [property: JsonPropertyName("status")] string Status,
  [property: JsonPropertyName("username")] string Username,
  [property: JsonPropertyName("password")] string Password,
  [property: JsonPropertyName("active_cons")] int ActiveConnections,
  [property: JsonPropertyName("max_connections")] int MaxConnections,
  [property: JsonPropertyName("is_trial")] int IsTrial,
  [property: JsonPropertyName("created_at")] string CreatedAt,
  [property: JsonPropertyName("exp_date")] string ExpiryDate,
  [property: JsonPropertyName("message")] string Message,
  [property: JsonPropertyName("allowed_output_formats")] IReadOnlyList<string> AllowedOutputFormats);

public record ServerInfo(
  [property: JsonPropertyName("url")] string Url,
  [property: JsonPropertyName("port")] string Port,
  [property: JsonPropertyName("https_port")] string HttpsPort,
  [property: JsonPropertyName("server_protocol")] string ServerProtocol,
  [property: JsonPropertyName("rtmp_port")] string RtmpPort,
  [property: JsonPropertyName("timezone")] string Timezone,
  [property: JsonPropertyName("timestamp_now")] long TimestampNow,
  [property: JsonPropertyName("time_now")] string TimeNow,
  [property: JsonPropertyName("process")] bool Process,
  [property: JsonPropertyName("api_version")] int ApiVersion);
