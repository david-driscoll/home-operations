#!/usr/bin/env -S dotnet run
#:sdk Microsoft.NET.Sdk.Web
#:package System.Text.Json@11.0.1
#:package ZiggyCreatures.FusionCache@2.10.0
#:package NeoSmart.Caching.Sqlite.AspNetCore@9.0.3
#:package ZiggyCreatures.FusionCache.Serialization.SystemTextJson@2.10.0
#:package TMDbLib@4.0.0
#:package Npgsql@10.0.4
#:property JsonSerializerIsReflectionEnabledByDefault=true

// xcproxy: turns the IPTV provider's VOD M3U lists into an Xtream Codes API for
// TiviMate and friends, and serves static playlists for Dispatcharr.
//
// Flow:
//   M3U list(s) --M3uReader--> M3uEntry --LibraryBuilder--> LibrarySnapshot (movies, series, episodes)
//   LibrarySnapshot + cached TMDb ids --MergeSeries--> one series per TMDb show (aliases kept)
//   LibrarySnapshot + TmdbMetadata (cached TMDb lookups) --XtreamMapper--> player_api.php JSON
//
// What the provider gives us (checked 2026-12-21) and how it is used:
//   tvg-type     "movie" | "series"       -> classification (the URL path /movie/ | /series/ agrees)
//   tvg-id       movie: IMDb "tt…"         -> TMDb lookup by id, no title search
//                series: TMDb TV id        -> series grouping key + TMDb lookup by id
//                "" or "0"                 -> no id: borrow one from a tagged group of the same name,
//                                             else TMDb search by cleaned title (+ year), retried
//                                             without a country marker ("Riverdale US") and with
//                                             the year put back ("Sealab 2021"). A provider id TMDb
//                                             does not know falls back to an exact-name search; an
//                                             IMDb movie id TMDb files as TV is served from the TV record.
//   group-title  series: the show name;    "TV VOD" is a catch-all with no ids, where the show
//                                             name has to come from the title
//   title        release name: "Show S01E02 Episode Name 1080p HEVC x265-GRP [1080p] [x265]"
//                or "Movie (2023) 1080p BluRay-GRP [1080p] [BluRay]"; the brackets carry quality/source.
//   tvg-logo     provider poster            -> fallback when TMDb has none
// There is no Xtream player_api upstream and no .nfo next to the files.
//
// What is NOT served:
//   - low-quality releases (CAM/TS/TC/screener named in the release tail). The provider's
//     own [CAM]/[TS]/[TC] bracket tags are ignored: they come from a substring match on the
//     title ("Court Cam", "Suits", "Deadliest Catch").
//   - episodes with no episode number (season packs, one-off specials)
//   - movies and series TMDb has no match for, once a lookup has said so
// Everything in the last two groups is written to the `vod_unmatched` table in the xcproxy
// Postgres database for review. Setting `override_tmdb_id` on a row makes the next load use
// that id (movie id or TV id); `ignored` marks it as reviewed and leaves it hidden.
//
// NOTE: this file ships as a ConfigMap that Flux runs postBuild substitution over, so a
// dollar sign directly followed by an opening brace is a substitution: use one only for
// real cluster variables (CLUSTER_DOMAIN below), never in code or comments.

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NeoSmart.Caching.Sqlite;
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

var config = XcProxyConfiguration.LoadFromEnvironment(builder.Configuration);
builder.Services.AddSingleton(config);
// TMDbClient rejects an empty key; with no key TmdbMetadata.Enabled is false and it is never called.
builder.Services.AddSingleton(_ => new TMDbClient(config.TmdbApiKey.Length > 0 ? config.TmdbApiKey : "disabled") { DefaultLanguage = config.TmdbLanguage, MaxRetryCount = 5 });
builder.Services.AddSingleton<TmdbMetadata>();
builder.Services.AddSingleton<VodLibrary>();
builder.Services.AddSingleton<XtreamMapper>();
builder.Services.AddSingleton<UnmatchedStore>();
builder.Services.AddHostedService<MetadataWarmer>();
builder.Services.AddMemoryCache();
builder.Services.AddOutputCache();
builder.Services.AddSqliteCache(o =>
{
  o.CachePath = config.MetaCacheFile;
  o.CleanupInterval = TimeSpan.FromHours(1);
});
builder.Services.AddFusionCache()
  .WithoutBackplane()
  .WithRegisteredMemoryCache()
  .WithRegisteredDistributedCache()
  .WithSystemTextJsonSerializer();
builder.Services.AddHttpClient(VodLibrary.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(5));

var app = builder.Build();
app.UseOutputCache();

// ============================================
// ENDPOINTS
// ============================================

app.MapGet("/", () => Results.Ok("OK"));

app.MapGet("/health", async (VodLibrary library, CancellationToken ct) =>
{
  var lib = await library.GetAsync(ct);
  return Results.Ok(new
  {
    ok = true,
    movies = lib.Movies.Count,
    series = lib.Series.Count,
    episodes = lib.EpisodesById.Count,
    loaded = lib.LoadedAt.ToUnixTimeSeconds(),
    time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
  });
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

// What the last warm-up pass could not match, as written to vod_unmatched.
app.MapGet("/unmatched", (UnmatchedStore store) => Results.Ok(store.Last));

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

app.MapGet("/xmltv.php", async (VodLibrary library, TmdbMetadata metadata, CancellationToken ct) =>
{
  var lib = await library.GetAsync(ct);
  var sb = new StringBuilder();
  sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
  sb.AppendLine("<tv>");
  foreach (var it in lib.Movies.Where(m => !metadata.IsMissing(m)))
    sb.AppendLine($"  <channel id=\"movie-{it.StreamId:D}\"><display-name>{WebUtility.HtmlEncode(it.Title)}</display-name></channel>");
  foreach (var s in lib.Series.Where(s => !metadata.IsMissing(s)))
    sb.AppendLine($"  <channel id=\"series-{s.SeriesId:D}\"><display-name>{WebUtility.HtmlEncode(s.Name)}</display-name></channel>");
  sb.AppendLine("</tv>");
  return Results.Content(sb.ToString(), "application/xml");
});
app.MapMethods("/xmltv.php", ["HEAD"], () => Results.Ok());

// Streams: redirect to the provider URL (which itself redirects to a seekable MP4).
async Task<IResult> RedirectMovie(int streamId, VodLibrary library, CancellationToken ct) =>
  ( await library.GetAsync(ct) ).MoviesById.GetValueOrDefault(streamId) is { } m ? Results.Redirect(m.Url) : Results.NotFound();
async Task<IResult> RedirectEpisode(int episodeId, VodLibrary library, CancellationToken ct) =>
  ( await library.GetAsync(ct) ).EpisodesById.GetValueOrDefault(episodeId) is { } e ? Results.Redirect(e.Url) : Results.NotFound();

app.MapMethods("/movie/{username}/{password}/{stream_id:int}.{ext}", ["HEAD"], () => Results.Ok());
app.MapGet("/movie/{username}/{password}/{stream_id:int}.{ext}", (int stream_id, VodLibrary library, CancellationToken ct) => RedirectMovie(stream_id, library, ct));
app.MapGet("/movie/{username}/{password}/{stream_id:int}", (int stream_id, VodLibrary library, CancellationToken ct) => RedirectMovie(stream_id, library, ct));
app.MapMethods("/series/{username}/{password}/{episode_id:int}.{ext}", ["HEAD"], () => Results.Ok());
app.MapGet("/series/{username}/{password}/{episode_id:int}.{ext}", (int episode_id, VodLibrary library, CancellationToken ct) => RedirectEpisode(episode_id, library, ct));
app.MapGet("/series/{username}/{password}/{episode_id:int}", (int episode_id, VodLibrary library, CancellationToken ct) => RedirectEpisode(episode_id, library, ct));

app.MapGet("/get.php", async (VodLibrary library, TmdbMetadata metadata, CancellationToken ct) =>
{
  var lib = await library.GetAsync(ct);
  var host = "https://xcproxy.${CLUSTER_DOMAIN}";
  var sb = new StringBuilder("#EXTM3U\n");
  foreach (var m in lib.Movies.Where(m => !metadata.IsMissing(m)))
  {
    var name = m.Year is { } y ? $"{m.Title} ({y})" : m.Title;
    sb.Append($"#EXTINF:-1 tvg-type=\"movie\" tvg-id=\"{m.ImdbId}\" tvg-name=\"{M3u.Attr(name)}\" tvg-logo=\"{m.Logo}\" group-title=\"Movie VOD\",{name}\n");
    sb.Append($"{host}/movie/user/pass/{m.StreamId:D}.{m.Ext}\n");
  }
  foreach (var s in lib.Series.Where(s => !metadata.IsMissing(s)))
  {
    foreach (var e in s.Episodes)
    {
      var name = $"{s.Name} {e.Label}";
      sb.Append($"#EXTINF:-1 tvg-type=\"series\" tvg-id=\"{s.TmdbId}\" tvg-name=\"{M3u.Attr(name)}\" tvg-logo=\"{e.Logo ?? s.Logo}\" group-title=\"{M3u.Attr(s.Name)}\",{name}\n");
      sb.Append($"{host}/series/user/pass/{e.Id:D}.{e.Ext}\n");
    }
  }
  return Results.Content(sb.ToString(), "audio/x-mpegurl");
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
  /// <summary>One combined list (tvg-type decides movie vs series). Takes precedence over the two below.</summary>
  public required string M3uUrl { get; init; }
  public required string MovieM3uUrl { get; init; }
  public required string SeriesM3uUrl { get; init; }
  public required string Username { get; init; }
  public required string Password { get; init; }
  public required int CacheTtlSeconds { get; init; }
  public required string MovieCategoryId { get; init; }
  public required string SeriesCategoryId { get; init; }
  public required string TmdbApiKey { get; init; }
  public required string TmdbLanguage { get; init; }
  public required int TmdbConcurrency { get; init; }
  public required bool EnrichDetails { get; init; }
  public required bool TmdbOnList { get; init; }
  public required string PosterPreference { get; init; } // tmdb | m3u
  public required string CategoryMode { get; init; } // default | genre
  public required bool CategoryPickFirst { get; init; }
  public required bool Dedupe { get; init; }
  public required IReadOnlyList<string> PreferredQualities { get; init; }
  public required IReadOnlyList<string> PreferredSources { get; init; }
  /// <summary>Series groups that hold unrelated shows; the show name comes from the title there.</summary>
  public required IReadOnlySet<string> CatchAllGroups { get; init; }
  public required string MetaCacheFile { get; init; }
  public required string PlaylistsDirectory { get; init; }
  /// <summary>Empty when POSTGRES_HOST is unset: the unmatched table is then skipped.</summary>
  public required string PostgresConnectionString { get; init; }

  public static XcProxyConfiguration LoadFromEnvironment(IConfiguration env) => new()
  {
    PostgresConnectionString = string.IsNullOrWhiteSpace(env["POSTGRES_HOST"]) ? "" : new Npgsql.NpgsqlConnectionStringBuilder
    {
      Host = env["POSTGRES_HOST"],
      Port = int.TryParse(env["POSTGRES_PORT"], out var port) ? port : 5432,
      Database = env["POSTGRES_DB"],
      Username = env["POSTGRES_USER"],
      Password = env["POSTGRES_PASSWORD"],
      ApplicationName = "xcproxy",
    }.ConnectionString,
    M3uUrl = ( env["M3U_URL"] ?? "" ).Trim(),
    MovieM3uUrl = ( env["MOVIE_M3U_URL"] ?? "" ).Trim(),
    SeriesM3uUrl = ( env["SERIES_M3U_URL"] ?? "" ).Trim(),
    Username = env["XC_USER"] ?? "U",
    Password = env["XC_PASS"] ?? "P",
    CacheTtlSeconds = int.TryParse(env["CACHE_TTL"], out var ttl) ? ttl : 14400,
    MovieCategoryId = env["MOVIE_CAT_ID"] ?? "42926828",
    SeriesCategoryId = env["SERIES_CAT_ID"] ?? "42984329",
    TmdbApiKey = ( env["TMDB_API_KEY"] ?? "" ).Trim(),
    TmdbLanguage = env["TMDB_LANG"] ?? "en-US",
    TmdbConcurrency = int.TryParse(env["TMDB_CONCURRENCY"], out var c) && c > 0 ? c : 4,
    EnrichDetails = IsTruthy(env["XC_ENRICH_DETAILS"] ?? "1"),
    TmdbOnList = IsTruthy(env["TMDB_ON_LIST"]),
    PosterPreference = ( env["POSTER_PREFERENCE"] ?? "tmdb" ).Trim().ToLowerInvariant(),
    CategoryMode = ( env["CATEGORY_MODE"] ?? "genre" ).Trim().ToLowerInvariant(),
    CategoryPickFirst = IsTruthy(env["CATEGORY_PICK_FIRST"] ?? "true"),
    Dedupe = IsTruthy(env["DEDUPE"] ?? "true"),
    PreferredQualities = ParseList(env["PREF_QUALITY"] ?? "2160p,1080p,720p,480p"),
    PreferredSources = ParseList(env["PREF_SOURCE"] ?? "remux,bluray,web,webrip,other"),
    CatchAllGroups = ParseList(env["SERIES_CATCHALL_GROUPS"] ?? "TV VOD").ToHashSet(StringComparer.OrdinalIgnoreCase),
    MetaCacheFile = env["META_CACHE_FILE"] ?? "/cache/tmdb_cache.json",
    PlaylistsDirectory = env["PLAYLISTS_DIR"] ?? "/playlists",
  };

  static bool IsTruthy(string? v) => v?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

  static IReadOnlyList<string> ParseList(string v) =>
    v.Split(',').Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).ToList();
}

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

public sealed record MovieItem(
  int StreamId, string ProviderId, string Title, int? Year, string? ImdbId, int? TmdbId, IdSource IdSource,
  string? Logo, string Quality, string Source, string RawTitle, string Url, string Ext, int Variants, string TvgId)
{
  /// <summary>Identity for de-duplication, the TMDb cache and vod_unmatched. Ignores overrides.</summary>
  public string MatchKey => ImdbId ?? ( IdSource == IdSource.Provider && TmdbId is { } t ? $"tmdb{t}" : $"{Titles.Key(Title)}:{Year}" );
  /// <summary>Cache key: changes when an override supplies an id, so the next lookup goes by id.</summary>
  public string MetaKey => IdSource == IdSource.Override && TmdbId is { } o ? $"tmdb{o}" : MatchKey;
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

  public static LibrarySnapshot Build(IReadOnlyList<M3uEntry> entries, XcProxyConfiguration cfg, DateTimeOffset now,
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
      var best = g.OrderBy(m => Score(m.RawTitle)).ThenBy(m => m.StreamId).First();
      var count = g.Count();
      movieVariantsDropped += count - 1;
      best = best with { Variants = count, Logo = best.Logo ?? g.Select(m => m.Logo).FirstOrDefault(l => l is not null) };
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
        foreach (var d in keep)
        {
          var p = d.Parsed;
          var (season, episode) = p.Numbering == Numbering.Daily
            ? (p.AirDate!.Value.Year, p.AirDate.Value.Month * 100 + p.AirDate.Value.Day) // replaced from TMDb air dates when known
            : (p.Season!.Value, p.Episode!.Value);
          episodes.Add(NewEpisode(d, seriesId, season, episode));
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
  public static LibrarySnapshot MergeSeries(LibrarySnapshot raw, IReadOnlyDictionary<int, SeriesMeta> resolved, XcProxyConfiguration cfg)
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
          .Select(eg => eg.OrderBy(x => Score(x.e)).ThenBy(x => x.rank).First().e with { SeriesId = primary.SeriesId })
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
public sealed class VodLibrary(XcProxyConfiguration cfg, IHttpClientFactory http, UnmatchedStore store, TmdbMetadata metadata, ILogger<VodLibrary> logger)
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
      await using var stream = await client.GetStreamAsync(urls[i], ct);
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

public sealed class TmdbMetadata(TMDbClient client, IFusionCache cache, XcProxyConfiguration cfg, ILogger<TmdbMetadata> logger)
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
/// Walks the library and fills the TMDb cache so list endpoints never wait on TMDb, then
/// writes everything that could not be matched to vod_unmatched.
/// </summary>
sealed class MetadataWarmer(VodLibrary library, TmdbMetadata metadata, UnmatchedStore store, XcProxyConfiguration cfg, ILogger<MetadataWarmer> logger) : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
    await store.EnsureSchemaAsync(stoppingToken);
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        var lib = await library.GetAsync(stoppingToken);
        var unmatched = new List<UnmatchedRecord>(lib.Unmatched);
        if (!metadata.Enabled)
        {
          logger.LogWarning("TMDB_API_KEY is not set; serving provider metadata only");
        }
        else
        {
          var sw = System.Diagnostics.Stopwatch.StartNew();
          var options = new ParallelOptions { MaxDegreeOfParallelism = cfg.TmdbConcurrency, CancellationToken = stoppingToken };
          int seriesFound = 0, moviesFound = 0;
          var allSeries = library.UnmergedSeries;
          await Parallel.ForEachAsync(allSeries, options, async (s, ct) =>
          {
            if (await metadata.GetSeriesAsync(s, fetch: true, ct) is not null) Interlocked.Increment(ref seriesFound);
          });
          logger.LogInformation("Warmed {Found}/{Total} series in {Elapsed}", seriesFound, allSeries.Count, sw.Elapsed);
          lib = await library.RemergeAsync(stoppingToken);
          unmatched = new List<UnmatchedRecord>(lib.Unmatched);
          await Parallel.ForEachAsync(lib.Movies, options, async (m, ct) =>
          {
            if (await metadata.GetMovieAsync(m, fetch: true, ct) is not null) Interlocked.Increment(ref moviesFound);
          });
          logger.LogInformation("Warmed {Found}/{Total} movies in {Elapsed}", moviesFound, lib.Movies.Count, sw.Elapsed);

          unmatched.AddRange(lib.Movies.Where(metadata.IsMissing).Select(m => new UnmatchedRecord(
            "movie", m.MatchKey, m.IdSource == IdSource.Override ? "override_not_found" : m.ImdbId is null ? "tmdb_search_no_match" : "tmdb_id_not_found",
            m.Title, m.Year, m.RawTitle, m.TvgId, "", null, m.Variants)));
          unmatched.AddRange(lib.Series.Where(metadata.IsMissing).Select(s => new UnmatchedRecord(
            "series", s.Key, s.IdSource == IdSource.Override ? "override_not_found" : s.TmdbId is null ? "tmdb_search_no_match" : "tmdb_id_not_found",
            s.Name, s.Year, s.Episodes.Count > 0 ? $"{s.Name} {s.Episodes[0].Label} {s.Episodes[0].Title}".Trim() : s.Name,
            s.TvgId, s.GroupTitle, s.Name, s.Episodes.Count)));
        }
        await store.SyncAsync(unmatched, stoppingToken);
      }
      catch (OperationCanceledException) { return; }
      catch (Exception ex)
      {
        logger.LogError(ex, "Metadata warm-up pass failed");
      }
      await Task.Delay(TimeSpan.FromSeconds(Math.Max(600, cfg.CacheTtlSeconds)), stoppingToken);
    }
  }
}

/// <summary>
/// The review queue in Postgres. One row per thing xcproxy will not serve:
///   kind       movie | series | episode
///   match_key  movie: IMDb id or "titlekey:year"; series: "tmdb:N" / "imdb:tt…" / "name:key:year";
///              episode: the provider's file id
///   reason     no_episode_number | season_pack | tmdb_search_no_match | tmdb_id_not_found | override_not_found
/// A row whose item is matched (or gone) on a later pass gets resolved_at, and is purged 30 days after.
/// Reviewers write only override_tmdb_id, ignored and note; xcproxy owns every other column.
/// </summary>
public sealed class UnmatchedStore(XcProxyConfiguration cfg, ILogger<UnmatchedStore> logger)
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
      -- reviewer columns: xcproxy reads these and never writes them
      override_tmdb_id int,
      ignored          boolean     not null default false,
      note             text,
      primary key (kind, match_key)
    );
    create index if not exists vod_unmatched_open on vod_unmatched (kind, reason) where resolved_at is null and not ignored;
    comment on table vod_unmatched is 'VOD titles xcproxy does not serve. Set override_tmdb_id (TMDb movie or TV id) to match a row on the next load, or ignored=true to stop reporting it.';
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
// XTREAM MAPPING: provider data + TMDb -> Xtream JSON
// ============================================

public sealed class XtreamMapper(VodLibrary library, TmdbMetadata metadata, XcProxyConfiguration cfg)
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

  async Task<TOut[]> MapAll<TIn, TOut>(IReadOnlyList<TIn> items, Func<TIn, CancellationToken, Task<TOut>> map, CancellationToken ct)
  {
    var results = new TOut[items.Count];
    await Parallel.ForEachAsync(Enumerable.Range(0, items.Count), new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct },
      async (i, c) => results[i] = await map(items[i], c));
    return results;
  }

  // ---- movies ----

  public async Task<IReadOnlyList<XtreamVodStream>> VodStreamsAsync(string? categoryId, int? limit, CancellationToken ct)
  {
    var lib = await library.GetAsync(ct);
    var streams = await MapAll(lib.Movies, async (m, c) =>
    {
      var md = await metadata.GetMovieAsync(m, cfg.TmdbOnList, c);
      return metadata.IsMissing(m) ? null : VodStream(m, md);
    }, ct);
    IEnumerable<XtreamVodStream> result = streams.OfType<XtreamVodStream>();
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
    var lib = await library.GetAsync(ct);
    if (lib.MoviesById.GetValueOrDefault(vodId) is not { } m) return null;
    var md = await metadata.GetMovieAsync(m, cfg.EnrichDetails, ct);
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

  string SeriesName(LibrarySnapshot lib, SeriesItem s, SeriesMeta? md)
  {
    var name = md?.Name is { Length: > 0 } n ? n : s.Name;
    // Two shows sharing a name (Frasier 1993 and 2023) get their first-air year, and the country if that ties too.
    return name + lib.SeriesNameSuffix.GetValueOrDefault(s.SeriesId, "");
  }

  public async Task<IReadOnlyList<XtreamSeriesStream>> SeriesListAsync(string? categoryId, int? limit, CancellationToken ct)
  {
    var lib = await library.GetAsync(ct);
    var list = await MapAll(lib.Series, async (s, c) =>
    {
      var md = await metadata.GetSeriesAsync(s, cfg.TmdbOnList, c);
      return metadata.IsMissing(s) ? null : SeriesStream(lib, s, md);
    }, ct);
    IEnumerable<XtreamSeriesStream> result = list.OfType<XtreamSeriesStream>();
    if (!string.IsNullOrEmpty(categoryId) && categoryId != "0")
      result = result.Where(s => s.CategoryIds.Contains(categoryId));
    if (limit is > 0)
      result = result.Take(limit.Value);
    return result.ToList();
  }

  XtreamSeriesStream SeriesStream(LibrarySnapshot lib, SeriesItem s, SeriesMeta? md)
  {
    var (cat, cats) = CategoryIds(md?.Genres, cfg.SeriesCategoryId);
    var lastAdded = s.Episodes.Select(e => e.AirDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Max();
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
    var lib = await library.GetAsync(ct);
    if (lib.SeriesById.GetValueOrDefault(seriesId) is not { } s) return null;
    var md = await metadata.GetSeriesAsync(s, cfg.EnrichDetails, ct);
    var info = SeriesStream(lib, s, md);

    // TMDb seasons we will need: every numbered season, plus the seasons that could hold a dated episode.
    var seasonMeta = new ConcurrentDictionary<int, SeasonMeta>();
    if (md is not null)
    {
      var wanted = s.Episodes.Where(e => e.Numbering == Numbering.SeasonEpisode).Select(e => e.Season).ToHashSet();
      foreach (var d in s.Episodes.Where(e => e.Numbering == Numbering.Daily && e.AirDate is not null).Select(e => e.AirDate!.Value).Distinct())
        foreach (var sn in CandidateSeasons(md, d.AddDays(1)))
          wanted.Add(sn);
      wanted.IntersectWith(md.Seasons.Select(x => x.Number));
      await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = cfg.TmdbConcurrency, CancellationToken = ct }, async (sn, c) =>
      {
        if (await metadata.GetSeasonAsync(md.TmdbId, sn, cfg.EnrichDetails, c) is { } sm)
          seasonMeta[sn] = sm;
      });
    }
    var byAirDate = seasonMeta.Values.SelectMany(x => x.Episodes)
      .Where(e => e.AirDate is not null)
      .GroupBy(e => e.AirDate!)
      .ToDictionary(g => g.Key, g => g.First());

    // Final numbering: dated episodes take TMDb's season/episode when an episode aired that day.
    var resolved = new List<(EpisodeItem Item, int Season, int Episode, EpisodeMeta? Meta)>();
    var taken = new HashSet<(int, int)>();
    foreach (var e in s.Episodes.Where(e => e.Numbering != Numbering.Daily))
    {
      var em = seasonMeta.GetValueOrDefault(e.Season)?.Episodes.FirstOrDefault(x => x.Episode == e.Episode);
      resolved.Add((e, e.Season, e.Episode, em));
      taken.Add((e.Season, e.Episode));
    }
    // Dated episodes: the TMDb episode that aired that day, else the day before or after (a
    // late-night show is often listed under the next day's date). Exact dates are placed first,
    // so a neighbour never takes an episode that has its own file.
    var daily = s.Episodes.Where(e => e.Numbering == Numbering.Daily && e.AirDate is not null).ToList();
    var unplaced = new List<EpisodeItem>();
    foreach (var e in daily)
    {
      if (byAirDate.TryGetValue(AirDate(e.AirDate!.Value), out var em))
      {
        // A numbered file for the same TMDb episode already covers it: this one is a duplicate.
        if (taken.Add((em.Season, em.Episode))) resolved.Add((e, em.Season, em.Episode, em));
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
        resolved.Add((e, free.Season, free.Episode, free));
      else if (named.Count > 0)
        continue; // that episode already has a numbered file: this is a duplicate copy, not served
      else if (neighbours.FirstOrDefault(m => !taken.Contains((m.Season, m.Episode))) is { } near && taken.Add((near.Season, near.Episode)))
        resolved.Add((e, near.Season, near.Episode, near));
      else
        resolved.Add((e, e.Season, e.Episode, null));
    }
    foreach (var e in s.Episodes.Where(e => e.Numbering == Numbering.Daily && e.AirDate is null))
      resolved.Add((e, e.Season, e.Episode, null));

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
    await library.GetAsync(ct);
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
