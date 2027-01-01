#!/usr/bin/env -S dotnet run
// leaving-soon: one card at a time from Maintainerr's "Leaving Soon"
// collections, so everyone in the house can keep what they want before it is
// deleted. Runbook: docs/kubernetes/leaving-soon.md.
//
//   Skip    next card. Remembered only in the browser, for this visit.
//   Ignore  adds the title to the caller's private Jellyfin playlist "Ignored".
//           Hides it for that person only; Maintainerr still deletes it.
//   Save    adds it to the caller's private Jellyfin playlist "Saved". The
//           Leaving Soon rules exclude anything in a playlist of that name
//           (Maintainerr reads every user's), so Maintainerr drops it at its
//           next rule run; the app hides it from EVERYONE at once.
//
// Nothing is stored here. The queue is Maintainerr's collections minus every
// user's Saved playlist minus the caller's Ignored playlist, all read from the two
// APIs and cached for a minute or so.
//
// WHO: the caller is X-authentik-email, injected by the authentik outpost on
// the `authenticated-user` route. It is mapped to a Jellyfin account through
// the SSO-Auth plugin's CanonicalLinks (keyed by the authentik `sub`, which is
// the email: subMode user_email), falling back to a case-insensitive match of
// X-authentik-username on the Jellyfin username -- the same rule the plugin
// uses to adopt an account. TRUST: the headers are only as good as the path to
// this pod; ../ciliumnetworkpolicy.yaml admits Traefik alone.
//
// The Jellyfin admin key never leaves this process: posters and backdrops are
// proxied through /img.
#:sdk Microsoft.NET.Sdk.Web
// File-based apps default to AOT, which turns reflection JSON off; the
// anonymous response objects below need it. Same pair as pvr/xcproxy.
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property PublishAot=false

using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
var config = AppConfig.FromEnvironment();
builder.Services.AddSingleton(config);
builder.Services.AddHttpClient<Jellyfin>(c =>
{
  c.BaseAddress = new Uri(config.JellyfinUrl.TrimEnd('/') + "/");
  c.Timeout = TimeSpan.FromSeconds(30);
  c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
    "MediaBrowser", $"Client=\"leaving-soon\", Device=\"leaving-soon\", DeviceId=\"leaving-soon\", Version=\"1.0\", Token=\"{config.JellyfinApiKey}\"");
});
builder.Services.AddHttpClient<Maintainerr>(c =>
{
  c.BaseAddress = new Uri(config.MaintainerrUrl.TrimEnd('/') + "/");
  c.Timeout = TimeSpan.FromSeconds(60);
});
builder.Services.AddSingleton<Cache>();
builder.Services.AddScoped<LeavingSoon>();

var app = builder.Build();

app.Use(async (ctx, next) =>
{
  ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
  ctx.Response.Headers.XContentTypeOptions = "nosniff";
  ctx.Response.Headers.XFrameOptions = "DENY";
  await next();
});

app.MapGet("/healthz", () => Results.Text("ok"));

app.MapGet("/", (HttpContext ctx) =>
{
  ctx.Response.Headers.CacheControl = "no-store";
  ctx.Response.Headers.ContentSecurityPolicy =
    "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; manifest-src 'self'; frame-ancestors 'none'";
  return Results.Content(Page.Html, "text/html; charset=utf-8");
});

app.MapGet("/manifest.webmanifest", () => Results.Content(Page.Manifest, "application/manifest+json"));

// The app's icon, shipped beside this file in the same ConfigMap
// (../kustomization.yaml). Routed around authentik in ../helmrelease.yaml, so
// authentik's app list and Holm can show it to anyone.
foreach (var (path, file, type) in new[]
{
  ("/icon.svg", "icon.svg", "image/svg+xml"),
  // Square corners on purpose: iOS rounds home-screen icons itself, and
  // transparent corners would show black. Stored base64: Flux leaves *.png
  // out of its source artifact.
  ("/apple-touch-icon.png", "apple-touch-icon.png.b64", "image/png"),
})
{
  var full = Path.Combine(config.AssetsDir, file);
  var bytes = new Lazy<byte[]?>(() =>
    !File.Exists(full) ? null
    : full.EndsWith(".b64") ? Convert.FromBase64String(File.ReadAllText(full))
    : File.ReadAllBytes(full));
  app.MapGet(path, (HttpContext ctx) =>
  {
    if (bytes.Value is not { } body) return Results.NotFound();
    ctx.Response.Headers.CacheControl = "public, max-age=86400";
    return Results.Bytes(body, type);
  });
}

var api = app.MapGroup("/api");
api.AddEndpointFilter(async (ctx, next) =>
{
  ctx.HttpContext.Response.Headers.CacheControl = "no-store";
  try { return await next(ctx); }
  // TaskCanceledException is HttpClient's timeout: nothing here cancels on its own.
  catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
  {
    ctx.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>().LogError(e, "upstream call failed");
    return Results.Problem("Jellyfin or Maintainerr did not answer. Try again in a minute.", statusCode: 502);
  }
});

api.MapGet("/me", async (HttpContext ctx, LeavingSoon ls) =>
{
  var me = await ls.Caller(ctx);
  return me is null ? NotLinked(ctx) : Results.Ok(new { name = me.Name, ignoredPlaylist = config.IgnoredPlaylistName });
});

api.MapGet("/queue", async (HttpContext ctx, LeavingSoon ls) =>
{
  var me = await ls.Caller(ctx);
  if (me is null) return NotLinked(ctx);
  return Results.Ok(await ls.Queue(me));
});

api.MapGet("/item/{id}", async (string id, HttpContext ctx, LeavingSoon ls) =>
{
  if (!Ids.IsItemId(id)) return Results.NotFound();
  var me = await ls.Caller(ctx);
  if (me is null) return NotLinked(ctx);
  var item = await ls.Details(me, id);
  return item is null ? Results.NotFound() : Results.Ok(item);
});

// Saving and ignoring take only what is actually leaving: these are not general
// playlist buttons. Undoing takes anything.
api.MapPost("/item/{id}/save", (string id, HttpContext ctx, LeavingSoon ls) => Write(id, ctx, ls, ls.Save, mustBeLeaving: true));
api.MapDelete("/item/{id}/save", (string id, HttpContext ctx, LeavingSoon ls) => Write(id, ctx, ls, ls.Unsave, mustBeLeaving: false));
api.MapPost("/item/{id}/ignore", (string id, HttpContext ctx, LeavingSoon ls) => Write(id, ctx, ls, ls.Ignore, mustBeLeaving: true));
api.MapDelete("/item/{id}/ignore", (string id, HttpContext ctx, LeavingSoon ls) => Write(id, ctx, ls, ls.Unignore, mustBeLeaving: false));

api.MapGet("/picks", async (HttpContext ctx, LeavingSoon ls) =>
{
  var me = await ls.Caller(ctx);
  if (me is null) return NotLinked(ctx);
  return Results.Ok(await ls.Picks(me));
});

// Posters, backdrops and logos, straight from Jellyfin. Image endpoints there
// need no user; the id and type are checked so this cannot fetch anything else.
app.MapGet("/img/{id}/{type}", async (string id, string type, int? w, HttpContext ctx, Jellyfin jf) =>
{
  if (!Ids.IsItemId(id) || !Ids.ImageTypes.Contains(type)) return Results.NotFound();
  var width = Math.Clamp(w ?? 600, 80, 1920);
  (Stream Body, string ContentType)? upstream;
  try { upstream = await jf.Image(id, type, width, ctx.RequestAborted); }
  catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException { InnerException: TimeoutException })
  {
    return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
  }
  if (upstream is null) return Results.NotFound();
  ctx.Response.Headers.CacheControl = "private, max-age=86400";
  return Results.Stream(upstream.Value.Body, upstream.Value.ContentType);
});

app.Run();

// Every write comes through here, and counts as received before its first await:
// the lists it checks can take many seconds to load, and a read must see it then too.
static async Task<IResult> Write(string id, HttpContext ctx, LeavingSoon ls, Func<JellyfinUser, string, Task> change, bool mustBeLeaving)
{
  if (!Ids.IsItemId(id)) return Results.NotFound();
  Task written;
  using (LeavingSoon.Arrive())
  {
    var me = await ls.Caller(ctx);
    if (me is null) return NotLinked(ctx);
    if (mustBeLeaving && !await ls.IsLeaving(id)) return Results.NotFound();
    written = change(me, id); // in its Lane from here on
  }
  await written;
  return Results.NoContent();
}

static IResult NotLinked(HttpContext ctx) => Results.Json(new
{
  error = "not-linked",
  email = ctx.Request.Headers["X-authentik-email"].ToString(),
  username = ctx.Request.Headers["X-authentik-username"].ToString(),
}, statusCode: 403);

sealed record AppConfig(
  string JellyfinUrl,
  string JellyfinApiKey,
  string MaintainerrUrl,
  string CollectionPrefix,
  string IgnoredPlaylistName,
  string SavedPlaylistName,
  string SsoPluginId,
  string SsoProvider,
  string AssetsDir)
{
  public static AppConfig FromEnvironment()
  {
    static string Env(string name, string? fallback = null) =>
      Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v
      : fallback ?? throw new InvalidOperationException($"{name} is not set");

    return new AppConfig(
      Env("JELLYFIN_URL", "http://jellyfin.equestria.svc.cluster.local:8096"),
      Env("JELLYFIN_API_KEY"),
      Env("MAINTAINERR_URL", "http://maintainerr.equestria.svc.cluster.local:6246/api"),
      // Every active Maintainerr collection whose title starts with this AND
      // that deletes something. "Leaving Soon - TV seasons (preview)" is
      // DO_NOTHING, so it is left out without naming it.
      Env("COLLECTION_PREFIX", "Leaving Soon"),
      Env("IGNORED_PLAYLIST_NAME", "Ignored"),
      // The Maintainerr rules name this playlist too; change both together.
      Env("SAVED_PLAYLIST_NAME", "Saved"),
      // SSO-Auth (MaxRink/jellyfin-plugin-sso) and its provider name, as in
      // stacks/system/jellyfin-sso.ts.
      Env("SSO_PLUGIN_ID", "505ce9d1d91642fa86ca673ef241d7df"),
      Env("SSO_PROVIDER", "authentik"),
      // icon.svg and apple-touch-icon.png.b64: next to App.cs in the ConfigMap.
      Env("ASSETS_DIR", "/scripts"));
  }
}

static class Ids
{
  static readonly Regex ItemId = new("^[0-9a-f]{32}$", RegexOptions.Compiled);
  public static bool IsItemId(string id) => ItemId.IsMatch(id);
  public static readonly HashSet<string> ImageTypes = ["Primary", "Backdrop", "Logo"];
  /// Jellyfin answers ids dashed or not, upper or lower case; compare in one form.
  public static string Norm(string? id) => (id ?? "").Replace("-", "").ToLowerInvariant();
}

sealed record JellyfinUser(string Id, string Name);

/// One entry of a playlist. A series added to a playlist may be stored as the
/// series or (what Jellyfin 12 does) expanded to its episodes, so each entry
/// carries both ids.
sealed record PlaylistEntry(string EntryId, string ItemId, string? SeriesId);

/// One user's Saved or Ignored playlist (null until its first title) and its entries.
sealed record TitleList(string? PlaylistId, List<PlaylistEntry> Entries)
{
  public HashSet<string> Ids => Entries.SelectMany(e => e.SeriesId is null ? new[] { e.ItemId } : new[] { e.ItemId, e.SeriesId }).ToHashSet();
}

/// One title in a Leaving Soon collection.
sealed record LeavingItem(string Id, string Type, string Title, int? Year, DateTimeOffset LeavesAt, long? SizeBytes);

/// Small TTL cache; one loader runs per key at a time.
sealed class Cache
{
  readonly ConcurrentDictionary<string, (DateTimeOffset At, object Value)> _values = new();
  readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

  readonly Dictionary<string, int> _drops = [];
  int Drops(string key) { lock (_drops) return _drops.GetValueOrDefault(key); }

  public async Task<T> Get<T>(string key, TimeSpan ttl, Func<Task<T>> load)
  {
    if (_values.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < ttl) return (T)hit.Value;
    var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
    await gate.WaitAsync();
    try
    {
      if (_values.TryGetValue(key, out hit) && DateTimeOffset.UtcNow - hit.At < ttl) return (T)hit.Value;
      var drops = Drops(key);
      var value = await load();
      // A load that a Drop overtook may predate the write: hand it back, do not keep it.
      lock (_drops) if (_drops.GetValueOrDefault(key) == drops) _values[key] = (DateTimeOffset.UtcNow, value!);
      return value;
    }
    finally { gate.Release(); }
  }

  public void Drop(string key)
  {
    lock (_drops) { _drops[key] = _drops.GetValueOrDefault(key) + 1; _values.TryRemove(key, out _); }
  }
}

/// One playlist's writes, applied in the order they arrived. Whatever queued up
/// while Jellyfin was busy goes in one call: a write costs seconds (it reads the
/// whole playlist), a swipe does not, and one at a time they fell minutes behind.
sealed class Lane
{
  const int MaxBatch = 40; // ids go in the query string
  sealed record Op(string Id, bool Add, Func<bool, string[], Task<Dictionary<string, Exception>>> Apply, TaskCompletionSource Done);

  readonly List<Op> _waiting = [];
  Task _last = Task.CompletedTask;
  bool _running;

  /// Finishes when everything queued so far has.
  public Task Queued { get { lock (_waiting) return _last; } }

  /// Completes once this title's change is in Jellyfin, and fails if it is not.
  /// `apply` answers with the titles that failed; it throws if it cannot tell.
  public Task Run(string id, bool add, Func<bool, string[], Task<Dictionary<string, Exception>>> apply)
  {
    var op = new Op(id, add, apply, new(TaskCreationOptions.RunContinuationsAsynchronously));
    lock (_waiting)
    {
      _waiting.Add(op);
      _last = op.Done.Task;
      if (!_running) { _running = true; _ = Task.Run(Drain); }
    }
    return op.Done.Task;
  }

  async Task Drain()
  {
    while (true)
    {
      List<Op> batch;
      lock (_waiting)
      {
        if (_waiting.Count == 0) { _running = false; return; }
        var n = 1;
        while (n < _waiting.Count && n < MaxBatch && _waiting[n].Add == _waiting[0].Add) n++;
        batch = _waiting.GetRange(0, n);
        _waiting.RemoveRange(0, n);
      }
      try
      {
        var failed = await batch[0].Apply(batch[0].Add, batch.Select(o => o.Id).Distinct().ToArray());
        foreach (var op in batch)
          if (failed.TryGetValue(op.Id, out var why)) op.Done.SetException(why); else op.Done.SetResult();
      }
      catch (Exception e)
      {
        foreach (var op in batch) op.Done.SetException(e);
      }
    }
  }
}

sealed class Maintainerr(HttpClient http)
{
  const int PageSize = 1000;

  /// Every item in every active, deleting "Leaving Soon*" collection, with the day it goes.
  public async Task<List<LeavingItem>> LeavingSoon(string prefix)
  {
    var collections = await http.GetFromJsonAsync<JsonArray>("collections") ?? [];
    var items = new List<LeavingItem>();
    foreach (var c in collections)
    {
      if (c is null) continue;
      var title = (string?)c["title"] ?? "";
      var action = c["arrAction"]?.ToString();
      var days = (int?)c["deleteAfterDays"];
      // arrAction is numeric in Maintainerr's own API (0 = delete); the
      // DO_NOTHING preview group has no deleteAfterDays, which is what matters.
      if (!title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
      if ((bool?)c["isActive"] == false || days is null) continue;
      if (action is "DO_NOTHING" or "4") continue;

      var id = (int)c["id"]!;
      for (var page = 1; ; page++)
      {
        var body = await http.GetFromJsonAsync<JsonObject>($"collections/media/{id}/content/{page}?size={PageSize}");
        var batch = body?["items"]?.AsArray() ?? [];
        foreach (var m in batch)
        {
          if (m is null) continue;
          var mediaId = Ids.Norm((string?)m["mediaServerId"]);
          if (mediaId.Length != 32) continue;
          var added = DateTimeOffset.Parse((string)m["addDate"]!);
          var data = m["mediaData"];
          items.Add(new LeavingItem(
            mediaId,
            (string?)data?["type"] == "show" ? "show" : "movie",
            (string?)data?["title"] ?? "(untitled)",
            (int?)data?["year"],
            added.AddDays(days.Value),
            (long?)m["sizeBytes"]));
        }
        var total = (int?)body?["totalSize"] ?? 0;
        if (batch.Count < PageSize || page * PageSize >= total) break;
      }
    }
    // A title in two collections (it should not be) is shown once, at its earliest date.
    return items
      .GroupBy(i => i.Id)
      .Select(g => g.MinBy(i => i.LeavesAt)!)
      .OrderBy(i => i.LeavesAt)
      .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
      .ToList();
  }
}

sealed class Jellyfin(HttpClient http)
{
  public async Task<List<JellyfinUser>> Users()
  {
    var users = await http.GetFromJsonAsync<JsonArray>("Users") ?? [];
    return users
      .Where(u => u?["Policy"]?["IsDisabled"]?.GetValue<bool>() != true)
      .Select(u => new JellyfinUser(Ids.Norm((string?)u!["Id"]), (string?)u["Name"] ?? ""))
      .ToList();
  }

  /// The SSO-Auth plugin's saved links: authentik `sub` (here, the email) -> Jellyfin user id.
  public async Task<Dictionary<string, string>> SsoLinks(string pluginId, string provider)
  {
    var cfg = await http.GetFromJsonAsync<JsonObject>($"Plugins/{pluginId}/Configuration");
    var links = cfg?["OidConfigs"]?[provider]?["CanonicalLinks"]?.AsObject();
    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (links is null) return result;
    foreach (var (sub, userId) in links) result[sub] = Ids.Norm(userId?.ToString());
    return result;
  }

  public async Task<JsonObject?> Item(string userId, string itemId)
  {
    var body = await http.GetFromJsonAsync<JsonObject>(
      $"Items?ids={itemId}&userId={userId}&fields=Overview,Genres,People,ChildCount,RecursiveItemCount&enableUserData=true&enableImageTypes=Primary,Backdrop,Logo");
    return body?["Items"]?.AsArray().FirstOrDefault()?.AsObject();
  }

  /// The user's playlist with this name (the first one they can see), or null.
  public async Task<string?> FindPlaylist(string userId, string name)
  {
    var body = await http.GetFromJsonAsync<JsonObject>(
      $"Items?userId={userId}&includeItemTypes=Playlist&recursive=true&enableImages=false&enableUserData=false");
    var match = (body?["Items"]?.AsArray() ?? [])
      .FirstOrDefault(p => string.Equals((string?)p?["Name"], name, StringComparison.OrdinalIgnoreCase));
    return match is null ? null : Ids.Norm((string?)match["Id"]);
  }

  /// A private playlist owned by the user, seeded with its first items.
  public async Task<string> CreatePlaylist(string userId, string name, string[] itemIds)
  {
    var res = await http.PostAsJsonAsync("Playlists", new { Name = name, Ids = itemIds, UserId = userId, IsPublic = false });
    res.EnsureSuccessStatusCode();
    var body = await res.Content.ReadFromJsonAsync<JsonObject>();
    return Ids.Norm((string?)body?["Id"]);
  }

  public async Task<List<PlaylistEntry>> PlaylistEntries(string userId, string playlistId)
  {
    var body = await http.GetFromJsonAsync<JsonObject>(
      $"Playlists/{playlistId}/Items?userId={userId}&enableImages=false&enableUserData=false");
    return (body?["Items"]?.AsArray() ?? [])
      .Where(i => i is not null)
      .Select(i => new PlaylistEntry(
        (string?)i!["PlaylistItemId"] ?? "",
        Ids.Norm((string?)i["Id"]),
        (string?)i["SeriesId"] is { } s ? Ids.Norm(s) : null))
      .ToList();
  }

  /// Retried, because Jellyfin answers 500 (duplicate key) when an add lands
  /// while it is still refreshing the playlist, as it does right after creating
  /// one. Adding twice is harmless: Jellyfin skips titles already in it.
  public async Task AddToPlaylist(string userId, string playlistId, string[] itemIds)
  {
    for (var attempt = 1; ; attempt++)
    {
      using var res = await http.PostAsync($"Playlists/{playlistId}/Items?ids={string.Join(',', itemIds)}&userId={userId}", null);
      if ((int)res.StatusCode < 500 || attempt == 4) { res.EnsureSuccessStatusCode(); return; }
      await Task.Delay(TimeSpan.FromSeconds(attempt));
    }
  }

  /// In batches: an ignored series is stored as every one of its episodes
  /// (Jellyfin expands a folder added to a playlist), and a few hundred entry
  /// ids in one query string is a 414.
  public async Task RemoveFromPlaylist(string playlistId, IEnumerable<string> entryIds)
  {
    foreach (var batch in entryIds.Chunk(40))
    {
      var ids = string.Join(',', batch.Select(Uri.EscapeDataString));
      (await http.DeleteAsync($"Playlists/{playlistId}/Items?entryIds={ids}")).EnsureSuccessStatusCode();
    }
  }

  public async Task<(Stream Body, string ContentType)?> Image(string itemId, string type, int width, CancellationToken ct)
  {
    var res = await http.GetAsync($"Items/{itemId}/Images/{type}?maxWidth={width}&quality=85", HttpCompletionOption.ResponseHeadersRead, ct);
    if (!res.IsSuccessStatusCode) { res.Dispose(); return null; }
    return (await res.Content.ReadAsStreamAsync(ct), res.Content.Headers.ContentType?.ToString() ?? "image/jpeg");
  }
}

sealed class LeavingSoon(AppConfig config, Jellyfin jf, Maintainerr mt, Cache cache)
{
  static readonly TimeSpan Short = TimeSpan.FromSeconds(60);
  static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

  public async Task<JellyfinUser?> Caller(HttpContext ctx)
  {
    var email = ctx.Request.Headers["X-authentik-email"].ToString().Trim();
    var username = ctx.Request.Headers["X-authentik-username"].ToString().Trim();
    if (email.Length == 0 && username.Length == 0) return null;

    var users = await cache.Get("users", Long, jf.Users);
    var links = await cache.Get("sso-links", Long, () => jf.SsoLinks(config.SsoPluginId, config.SsoProvider));
    if (email.Length > 0 && links.TryGetValue(email, out var linked) && users.FirstOrDefault(u => u.Id == linked) is { } byLink)
      return byLink;
    return users.FirstOrDefault(u => string.Equals(u.Name, username, StringComparison.OrdinalIgnoreCase));
  }

  Task<List<LeavingItem>> Leaving() => cache.Get("leaving", Long, () => mt.LeavingSoon(config.CollectionPrefix));

  public async Task<bool> IsLeaving(string id) => (await Leaving()).Any(i => i.Id == id);

  /// Every user's Saved playlist, so one person's Save takes a title off everyone's queue.
  Task<HashSet<string>> AnyonesSaved() => cache.Get("saved:all", Short, async () =>
  {
    var users = await cache.Get("users", Long, jf.Users);
    var lists = await Task.WhenAll(users.Select(MySaved));
    return lists.SelectMany(l => l.Ids).ToHashSet();
  });

  Task<TitleList> MySaved(JellyfinUser me) => MyList("saved", config.SavedPlaylistName, me);
  Task<TitleList> MyIgnored(JellyfinUser me) => MyList("ignored", config.IgnoredPlaylistName, me);

  Task<TitleList> MyList(string kind, string playlistName, JellyfinUser me) =>
    cache.Get($"{kind}:{me.Id}", Short, async () =>
    {
      var playlistId = await jf.FindPlaylist(me.Id, playlistName);
      return playlistId is null
        ? new TitleList(null, [])
        : new TitleList(playlistId, await jf.PlaylistEntries(me.Id, playlistId));
    });

  void DropList(string kind, JellyfinUser me)
  {
    cache.Drop($"{kind}:{me.Id}");
    cache.Drop($"{kind}:all");
  }

  /// One queue per playlist: two quick first adds would each find no playlist
  /// and create one.
  static readonly ConcurrentDictionary<string, Lane> Lanes = new();

  Task Change(string kind, string playlistName, JellyfinUser me, string id, bool add) =>
    Lanes.GetOrAdd($"{kind}:{me.Id}", _ => new Lane())
      .Run(id, add, (adding, ids) => Apply(kind, playlistName, me, adding, ids));

  /// Returns the titles that did not change. Throws when that is unknown.
  async Task<Dictionary<string, Exception>> Apply(string kind, string playlistName, JellyfinUser me, bool add, string[] ids)
  {
    try
    {
      DropList(kind, me);
      var list = await MyList(kind, playlistName, me);
      var playlistId = list.PlaylistId;
      var todo = ids.Where(id => list.Ids.Contains(id) != add).ToArray();
      if (todo.Length == 0) return [];
      HttpRequestException? refused = null;
      try
      {
        if (!add)
          await jf.RemoveFromPlaylist(playlistId!, list.Entries
            .Where(e => todo.Contains(e.ItemId) || (e.SeriesId is not null && todo.Contains(e.SeriesId)))
            .Select(e => e.EntryId));
        else if (playlistId is not null) await jf.AddToPlaylist(me.Id, playlistId, todo);
        else playlistId = await CreateWith(playlistName, me, todo);
      }
      // Jellyfin answered, so what it did can be read back. A timeout is not caught.
      catch (HttpRequestException e) when (e.StatusCode is not null) { refused = e; }

      // Success means the playlist says so, not only that Jellyfin answered.
      playlistId ??= await jf.FindPlaylist(me.Id, playlistName); // a refused create may still have made it
      var now = playlistId is null ? [] : new TitleList(playlistId, await jf.PlaylistEntries(me.Id, playlistId)).Ids;
      return todo.Where(id => now.Contains(id) != add).ToDictionary(id => id,
        Exception (id) => new HttpRequestException($"Jellyfin did not apply the change to {playlistName} for {id}", refused));
    }
    finally { DropList(kind, me); }
  }

  /// Jellyfin skips a title it does not know when adding to a playlist, but
  /// refuses to create one with it. Then the first title it takes seeds it.
  async Task<string> CreateWith(string playlistName, JellyfinUser me, string[] ids)
  {
    try { return await jf.CreatePlaylist(me.Id, playlistName, ids); }
    catch (HttpRequestException e) when (Rejected(e) && ids.Length > 1) { }
    for (var i = 0; ; i++)
    {
      string playlistId;
      try { playlistId = await jf.CreatePlaylist(me.Id, playlistName, [ids[i]]); }
      catch (HttpRequestException e) when (Rejected(e) && i < ids.Length - 1) { continue; }
      if (i < ids.Length - 1) await jf.AddToPlaylist(me.Id, playlistId, ids[(i + 1)..]);
      return playlistId;
    }
    static bool Rejected(HttpRequestException e) => (int?)e.StatusCode is >= 400 and < 500;
  }

  /// Writes received but not yet in a Lane: still finding the caller, or
  /// checking the title is leaving.
  static readonly ConcurrentDictionary<Arrival, Task> Arriving = new();

  public static Arrival Arrive()
  {
    var arrival = new Arrival();
    Arriving[arrival] = arrival.Over;
    return arrival;
  }

  public sealed class Arrival : IDisposable
  {
    readonly TaskCompletionSource _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Over => _over.Task;
    public void Dispose() { Arriving.TryRemove(this, out _); _over.SetResult(); }
  }

  static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(90);

  /// A page reloaded mid-swipe must not be offered what it has just dealt with,
  /// so reads wait for every write already received: first until each is in its
  /// Lane, then for the Lanes. A failed one is not an error here: its title
  /// simply still shows. Call it holding nothing, as the writes need the Cache.
  static async Task Settle(JellyfinUser me)
  {
    async Task Written()
    {
      await Task.WhenAll(Arriving.Values);
      await Task.WhenAll(Lanes.Where(l => l.Key.StartsWith("saved:") || l.Key == $"ignored:{me.Id}").Select(l => l.Value.Queued))
        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
    try { await Written().WaitAsync(SettleLimit); }
    catch (TimeoutException e) { throw new HttpRequestException("writes still pending; not answering with a stale list", e); }
  }

  public async Task<object> Queue(JellyfinUser me)
  {
    await Settle(me);
    var leaving = await Leaving();
    var saved = await AnyonesSaved();
    var ignored = (await MyIgnored(me)).Ids;
    var items = leaving
      .Where(i => !saved.Contains(i.Id) && !ignored.Contains(i.Id))
      .Select(i => new { id = i.Id, type = i.Type, title = i.Title, year = i.Year, leavesAt = i.LeavesAt })
      .ToList();
    return new { total = leaving.Count, items };
  }

  public async Task<object?> Details(JellyfinUser me, string id)
  {
    var leaving = (await Leaving()).FirstOrDefault(i => i.Id == id);
    var item = await jf.Item(me.Id, id);
    if (item is null) return null;
    var userData = item["UserData"];
    var images = item["ImageTags"]?.AsObject();
    var isSeries = (string?)item["Type"] == "Series";
    var ticks = (long?)item["RunTimeTicks"];
    return new
    {
      id,
      type = isSeries ? "show" : "movie",
      title = (string?)item["Name"] ?? leaving?.Title,
      year = (int?)item["ProductionYear"] ?? leaving?.Year,
      endYear = item["EndDate"] is { } end ? DateTimeOffset.Parse((string)end!).Year : (int?)null,
      status = (string?)item["Status"],
      runtimeMinutes = !isSeries && ticks is { } t ? (int)Math.Round(t / 600_000_000.0) : (int?)null,
      seasons = isSeries ? (int?)item["ChildCount"] : null,
      episodes = isSeries ? (int?)item["RecursiveItemCount"] : null,
      rating = (double?)item["CommunityRating"],
      officialRating = (string?)item["OfficialRating"],
      genres = item["Genres"]?.AsArray().Select(g => (string?)g).Where(g => g is not null).Take(4).ToArray() ?? [],
      overview = (string?)item["Overview"],
      // The first two billed actors, in Jellyfin's order.
      cast = item["People"]?.AsArray()
        .Where(p => (string?)p?["Type"] == "Actor")
        .Select(p => (string?)p!["Name"])
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Take(2).ToArray() ?? [],
      played = (bool?)userData?["Played"] ?? false,
      playedPercentage = (double?)userData?["PlayedPercentage"],
      lastPlayed = (string?)userData?["LastPlayedDate"],
      hasPoster = images?.ContainsKey("Primary") == true,
      hasLogo = images?.ContainsKey("Logo") == true,
      hasBackdrop = (item["BackdropImageTags"]?.AsArray().Count ?? 0) > 0,
      leavesAt = leaving?.LeavesAt,
      sizeBytes = leaving?.SizeBytes,
    };
  }

  public Task Save(JellyfinUser me, string id) => Change("saved", config.SavedPlaylistName, me, id, add: true);
  public Task Unsave(JellyfinUser me, string id) => Change("saved", config.SavedPlaylistName, me, id, add: false);
  public Task Ignore(JellyfinUser me, string id) => Change("ignored", config.IgnoredPlaylistName, me, id, add: true);
  public Task Unignore(JellyfinUser me, string id) => Change("ignored", config.IgnoredPlaylistName, me, id, add: false);

  /// The caller's saves and ignores that are still in Leaving Soon. A save
  /// drops out of this list once Maintainerr's next rule run removes it.
  public async Task<object> Picks(JellyfinUser me)
  {
    await Settle(me);
    var leaving = await Leaving();
    var saved = (await MySaved(me)).Ids;
    var ignored = (await MyIgnored(me)).Ids;
    object Row(LeavingItem i) => new { id = i.Id, type = i.Type, title = i.Title, year = i.Year, leavesAt = i.LeavesAt };
    return new
    {
      saved = leaving.Where(i => saved.Contains(i.Id)).Select(Row).ToList(),
      ignored = leaving.Where(i => ignored.Contains(i.Id)).Select(Row).ToList(),
    };
  }
}

static class Page
{
  public const string Manifest = """
  {"name":"Leaving Soon","short_name":"Leaving Soon","start_url":"/","display":"standalone","background_color":"#0b0b10","theme_color":"#0b0b10","icons":[{"src":"/icon.svg","sizes":"any","type":"image/svg+xml"},{"src":"/apple-touch-icon.png","sizes":"180x180","type":"image/png"}]}
  """;

  public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="theme-color" content="#0b0b10">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="apple-mobile-web-app-status-bar-style" content="black-translucent">
<link rel="manifest" href="/manifest.webmanifest">
<link rel="icon" href="/icon.svg" type="image/svg+xml">
<link rel="apple-touch-icon" href="/apple-touch-icon.png">
<title>Leaving Soon</title>
<style>
  :root { --bg:#0b0b10; --fg:#f4f4f6; --muted:#a8a8b3; --card:#17171f; --save:#22c55e; --ignore:#ef4444; --skip:#64748b; --warn:#f59e0b; }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; }
  html, body { margin:0; height:100%; background:var(--bg); color:var(--fg); font:16px/1.4 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif; overscroll-behavior:none; }
  body { display:flex; flex-direction:column; height:100dvh; overflow:hidden; }
  #backdrop { position:fixed; inset:-40px; background:center/cover no-repeat; filter:blur(28px) brightness(.35) saturate(1.2); transition:background-image .3s; z-index:0; }
  header, main, footer { position:relative; z-index:1; }
  header { display:flex; align-items:center; gap:.75rem; padding:calc(env(safe-area-inset-top) + .6rem) 1rem .4rem; }
  header h1 { font-size:1.05rem; margin:0; font-weight:650; flex:1; }
  header .count { color:var(--muted); font-size:.85rem; }
  header button { background:rgba(255,255,255,.1); color:var(--fg); border:0; border-radius:999px; padding:.4rem .8rem; font:inherit; font-size:.85rem; }
  #filter { position:relative; z-index:1; align-self:center; display:flex; gap:.2rem; margin:.1rem 1rem .4rem; padding:.2rem; border-radius:999px; background:rgba(255,255,255,.1); }
  #filter button { background:none; color:var(--muted); border:0; border-radius:999px; padding:.4rem .9rem; font:inherit; font-size:.85rem; }
  #filter button[aria-pressed="true"] { background:var(--fg); color:var(--bg); font-weight:650; }
  main { flex:1; display:flex; align-items:center; justify-content:center; padding:.25rem 1rem; min-height:0; }
  .card { width:min(100%, 420px); max-height:100%; display:flex; flex-direction:column; background:rgba(23,23,31,.82); border-radius:20px; overflow:hidden; box-shadow:0 20px 50px rgba(0,0,0,.5); touch-action:none; user-select:none; will-change:transform; position:relative; }
  .card.anim { transition:transform .28s ease, opacity .28s ease; }
  .poster { position:relative; flex:1 1 auto; min-height:0; aspect-ratio:2/3; max-height:58dvh; background:#222 center/cover no-repeat; }
  .poster .logo { position:absolute; left:8%; right:8%; bottom:.75rem; height:22%; background:center bottom/contain no-repeat; filter:drop-shadow(0 2px 6px rgba(0,0,0,.8)); }
  .poster .shade { position:absolute; inset:auto 0 0 0; height:40%; background:linear-gradient(transparent, rgba(0,0,0,.75)); }
  .stamp { position:absolute; top:1.2rem; padding:.3rem .7rem; border:3px solid; border-radius:8px; font-weight:800; font-size:1.4rem; letter-spacing:.05em; opacity:0; transform:rotate(-12deg); }
  .stamp.save { left:1rem; color:var(--save); border-color:var(--save); }
  .stamp.ignore { right:1rem; color:var(--ignore); border-color:var(--ignore); transform:rotate(12deg); }
  .stamp.skip { left:50%; top:auto; bottom:1.2rem; transform:translateX(-50%); color:#cbd5e1; border-color:#cbd5e1; }
  .info { padding:.8rem 1rem 1rem; overflow:auto; }
  .info h2 { margin:0 0 .2rem; font-size:1.25rem; line-height:1.2; }
  .meta { color:var(--muted); font-size:.85rem; display:flex; flex-wrap:wrap; gap:.25rem .6rem; }
  .badges { display:flex; flex-wrap:wrap; gap:.4rem; margin:.55rem 0 .4rem; }
  .badge { font-size:.75rem; font-weight:600; padding:.18rem .55rem; border-radius:999px; background:rgba(255,255,255,.1); }
  .badge.soon { background:rgba(245,158,11,.18); color:#fbbf24; }
  .badge.urgent { background:rgba(239,68,68,.2); color:#fca5a5; }
  .badge.watched { background:rgba(34,197,94,.16); color:#86efac; }
  .cast { color:#d4d4dc; font-size:.85rem; margin:0 0 .3rem; }
  .cast b { color:var(--fg); font-weight:600; }
  .overview { color:#d4d4dc; font-size:.9rem; display:-webkit-box; -webkit-line-clamp:3; -webkit-box-orient:vertical; overflow:hidden; cursor:pointer; margin:0; }
  .overview.open { -webkit-line-clamp:unset; }
  footer { display:grid; grid-template-columns:1fr 1fr 1fr; gap:.6rem; padding:.6rem 1rem calc(env(safe-area-inset-bottom) + .8rem); }
  footer button { border:0; border-radius:16px; padding:.95rem .5rem; font:inherit; font-weight:700; font-size:1rem; color:#fff; display:flex; flex-direction:column; align-items:center; gap:.15rem; }
  footer button small { font-weight:500; font-size:.7rem; opacity:.8; }
  footer button:disabled { opacity:.4; }
  #skip { background:var(--skip); } #ignore { background:var(--ignore); } #save { background:var(--save); }
  .state { text-align:center; max-width:340px; color:var(--muted); }
  .state h2 { color:var(--fg); }
  .state button { margin-top:1rem; background:var(--fg); color:var(--bg); border:0; border-radius:12px; padding:.7rem 1.1rem; font:inherit; font-weight:650; }
  #toast { position:fixed; left:50%; top:calc(env(safe-area-inset-top) + .6rem); transform:translate(-50%, -1rem); opacity:0; pointer-events:none; z-index:5; background:#f4f4f6; color:#111; border-radius:12px; padding:.6rem .6rem .6rem 1rem; display:flex; gap:1rem; align-items:center; transition:all .2s; max-width:92vw; box-shadow:0 8px 30px rgba(0,0,0,.4); }
  #toast.show { opacity:1; transform:translate(-50%,0); pointer-events:auto; }
  #toast span { white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
  #toast button { background:#111; color:#fff; border:0; border-radius:8px; padding:.4rem .75rem; font:inherit; font-weight:650; }
  #failed { position:fixed; left:50%; bottom:calc(env(safe-area-inset-bottom) + 6.5rem); transform:translateX(-50%); z-index:11; display:none; width:max-content; max-width:92vw; background:#fee2e2; color:#7f1d1d; border-radius:12px; padding:.6rem .6rem .6rem 1rem; gap:1rem; align-items:center; box-shadow:0 8px 30px rgba(0,0,0,.4); }
  #failed.show { display:flex; }
  #failed span { white-space:pre-line; overflow-wrap:anywhere; max-height:25dvh; overflow:auto; }
  #failed button { background:#7f1d1d; color:#fff; border:0; border-radius:8px; padding:.4rem .75rem; font:inherit; font-weight:650; }
  #sheet { position:fixed; inset:0; z-index:10; background:rgba(0,0,0,.55); display:none; }
  #sheet.open { display:block; }
  #sheet .panel { position:absolute; left:0; right:0; bottom:0; max-height:85dvh; background:#14141b; border-radius:20px 20px 0 0; padding:1rem 1rem calc(env(safe-area-inset-bottom) + 1rem); overflow:auto; }
  #sheet h3 { margin:1rem 0 .4rem; font-size:.8rem; text-transform:uppercase; letter-spacing:.08em; color:var(--muted); }
  #sheet .top { display:flex; justify-content:space-between; align-items:center; }
  #sheet .top button { background:rgba(255,255,255,.1); color:var(--fg); border:0; border-radius:999px; padding:.4rem .8rem; font:inherit; }
  .row { display:flex; align-items:center; gap:.75rem; padding:.45rem 0; border-bottom:1px solid rgba(255,255,255,.06); }
  .row img { width:42px; height:63px; object-fit:cover; border-radius:6px; background:#222; flex:none; }
  .row .t { flex:1; min-width:0; } .row .t div { white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
  .row .t small { color:var(--muted); }
  .row button { background:rgba(255,255,255,.1); color:var(--fg); border:0; border-radius:8px; padding:.4rem .7rem; font:inherit; font-size:.85rem; flex:none; }
  .empty { color:var(--muted); font-size:.9rem; }
  @media (min-width:700px) { .poster { max-height:62dvh; } }
</style>
</head>
<body>
<div id="backdrop"></div>
<header>
  <h1>Leaving Soon</h1>
  <span class="count" id="count"></span>
  <button id="picks" type="button">My picks</button>
</header>
<div id="filter" role="group" aria-label="Show">
  <button type="button" data-type="all" aria-pressed="true">Movies &amp; TV</button>
  <button type="button" data-type="movie" aria-pressed="false">Movies</button>
  <button type="button" data-type="show" aria-pressed="false">TV</button>
</div>
<main id="main"><div class="state">Loading…</div></main>
<footer>
  <button id="skip" type="button" disabled>Skip<small>next</small></button>
  <button id="ignore" type="button" disabled>Ignore<small>not for me</small></button>
  <button id="save" type="button" disabled>Save<small>keep it</small></button>
</footer>
<div id="toast" role="status"><span id="toastText"></span><button id="undo" type="button">Undo</button></div>
<div id="failed" role="alert"><span id="failedText"></span><button id="dismiss" type="button">OK</button></div>
<div id="sheet"><div class="panel">
  <div class="top"><strong>My picks</strong><button id="closeSheet" type="button">Done</button></div>
  <p class="empty" style="margin:.4rem 0 0">Your saves and ignores that are still in Leaving Soon. A save drops off here once Maintainerr lets the title go off the list.</p>
  <h3>Saved</h3><div id="savedList"></div>
  <h3>Ignored</h3><div id="ignoredList"></div>
</div></div>
<script>
"use strict";
const $ = id => document.getElementById(id);
const state = { queue: [], skipped: [], total: 0, current: null, details: new Map(), warmed: new Set(), busy: false, dragging: false, pending: new Set(), undoing: 0, failures: new Map(), undo: null, toastTimer: 0, filter: "all", loaded: false };
// The queue and the skipped list always hold every type; the filter only
// decides what is shown and counted, so switching never loses a title.
const FILTER_KEY = "leaving-soon.filter";
const NOUNS = { all: "titles", movie: "movies", show: "TV shows" };
const shown = q => state.filter === "all" || q.type === state.filter;
const DAY = 86400000;
const LOOKAHEAD = 4; // upcoming cards kept ready behind the one on screen
// Writes that failed just before a sign-out reload, to report after it.
const FAILED_KEY = "leaving-soon.failed";

async function api(path, opts = {}) {
  const res = await fetch(path, { credentials: "same-origin", ...opts });
  if (res.status === 403) { const b = await res.json().catch(() => ({})); if (b.error === "not-linked") throw Object.assign(new Error("not-linked"), { body: b }); }
  if (res.status === 401 || res.redirected) { location.reload(); throw new Error("signed out"); }
  if (!res.ok) throw new Error((await res.text().catch(() => "")) || res.statusText);
  return res.status === 204 ? null : res.json();
}

const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", '"':"&quot;", "'":"&#39;" }[c]));
const img = (id, type, w) => `/img/${id}/${type}?w=${w}`;
function daysLeft(iso) { return Math.ceil((new Date(iso) - Date.now()) / DAY); }
function leavesText(iso) {
  const d = daysLeft(iso);
  if (d <= 0) return "Leaving today";
  if (d === 1) return "Leaves tomorrow";
  return `Leaves in ${d} days`;
}
function years(d) { return d.type === "show" && d.endYear && d.endYear !== d.year ? `${d.year}–${d.endYear}` : (d.year ?? ""); }

function setButtons(on) { for (const b of ["skip","ignore","save"]) $(b).disabled = !on; }
function updateCount() {
  const left = [...state.queue, ...state.skipped, ...(state.current ? [state.current] : [])].filter(shown).length;
  $("count").textContent = left ? `${left} to review` : "";
}

async function details(id) {
  if (!state.details.has(id)) state.details.set(id, api(`/api/item/${id}`).catch(e => { state.details.delete(id); throw e; }));
  return state.details.get(id);
}
// The images a card paints. render() and prefetch() both use this, so what is
// warmed is exactly the URL that gets painted.
function art(d) {
  return {
    backdrop: d.hasBackdrop ? img(d.id, "Backdrop", 900) : d.hasPoster ? img(d.id, "Primary", 300) : "",
    poster: d.hasPoster ? img(d.id, "Primary", 700) : "",
    logo: d.hasLogo ? img(d.id, "Logo", 500) : "",
  };
}
function warm(url) {
  if (!url || state.warmed.has(url)) return;
  state.warmed.add(url);
  const image = new Image();
  image.onerror = () => state.warmed.delete(url); // the next prefetch retries
  image.fetchPriority = "low"; // the card on screen goes first
  image.src = url;
}
function prefetch() {
  for (const q of state.queue.filter(shown).slice(0, LOOKAHEAD)) {
    details(q.id).then(d => Object.values(art(d)).forEach(warm)).catch(() => {});
  }
}

function showState(html) {
  state.current = null; setButtons(false); updateCount();
  $("backdrop").style.backgroundImage = "";
  $("main").innerHTML = `<div class="state">${html}<p id="saving">Still saving your last choice. Keep this page open for a moment.</p></div>`;
  syncSaving();
}
// Runs on every change to state.pending, so the line is right however a write ends.
function syncSaving() { const line = $("saving"); if (line) line.hidden = !state.pending.size; }

async function next() {
  const at = state.queue.findIndex(shown);
  if (at < 0) {
    const skipped = state.skipped.filter(shown);
    if (skipped.length) {
      showState(`<h2>That's everything for now</h2><p>You skipped ${skipped.length} title${skipped.length === 1 ? "" : "s"}.</p><button id="again" type="button">Go through skipped again</button>`);
      $("again").onclick = () => {
        state.queue.push(...state.skipped.filter(shown));
        state.skipped = state.skipped.filter(q => !shown(q));
        next();
      };
    } else if (state.queue.length || state.skipped.length) {
      const other = state.filter === "movie" ? "show" : "movie";
      showState(`<h2>All caught up on ${NOUNS[state.filter]}</h2><p>There are still ${NOUNS[other]} to review.</p><button id="other" type="button">Show ${NOUNS[other]}</button>`);
      $("other").onclick = () => setFilter(other);
    } else {
      showState(`<h2>All caught up</h2><p>Nothing in Leaving Soon is waiting on you. Of ${state.total} titles, everything is saved, ignored or already kept by someone.</p>`);
    }
    return;
  }
  const [q] = state.queue.splice(at, 1);
  state.current = q; updateCount(); setButtons(false);
  let d;
  try { d = await details(q.id); }
  catch { d = { ...q, hasPoster: true, genres: [] }; }
  if (state.current !== q) return;
  render(q, d); setButtons(true); prefetch();
}

function setFilter(type) {
  state.filter = type;
  try { localStorage.setItem(FILTER_KEY, type); } catch {}
  for (const b of $("filter").children) b.setAttribute("aria-pressed", String(b.dataset.type === type));
  // Mid-swipe, act() calls next() itself; before the queue loads, startup does.
  if (!state.loaded || state.busy) return;
  if (state.current && shown(state.current)) { updateCount(); prefetch(); return; }
  if (state.current) { state.queue.unshift(state.current); state.current = null; }
  next();
}

function render(q, d) {
  state.dragging = false; // a replaced card never gets its pointerup
  const { backdrop, poster, logo } = art(d);
  $("backdrop").style.backgroundImage = backdrop ? `url("${backdrop}")` : "";
  const meta = [years(d), d.officialRating,
    d.type === "show" ? [d.seasons && `${d.seasons} season${d.seasons === 1 ? "" : "s"}`, d.episodes && `${d.episodes} ep`].filter(Boolean).join(" · ") : (d.runtimeMinutes ? `${Math.floor(d.runtimeMinutes / 60) ? Math.floor(d.runtimeMinutes / 60) + "h " : ""}${d.runtimeMinutes % 60}m` : ""),
    d.rating ? `★ ${d.rating.toFixed(1)}` : "", (d.genres || []).join(", ")].filter(Boolean);
  const leaves = q.leavesAt || d.leavesAt;
  const dl = leaves ? daysLeft(leaves) : null;
  const watched = d.played ? `<span class="badge watched">✓ You've watched it</span>`
    : d.type === "show" && d.playedPercentage > 0 ? `<span class="badge watched">You're ${Math.round(d.playedPercentage)}% through</span>`
    : d.lastPlayed ? `<span class="badge">Last played ${new Date(d.lastPlayed).toLocaleDateString()}</span>`
    : `<span class="badge">Not watched by you</span>`;
  $("main").innerHTML = `
    <article class="card" id="card">
      <div class="poster" style="${poster ? `background-image:url('${poster}')` : ""}">
        <div class="shade"></div>
        ${logo ? `<div class="logo" style="background-image:url('${logo}')"></div>` : ""}
        <div class="stamp save">SAVE</div><div class="stamp ignore">IGNORE</div><div class="stamp skip">SKIP</div>
      </div>
      <div class="info">
        <h2>${esc(d.title || q.title)}</h2>
        <div class="meta">${meta.map(m => `<span>${esc(m)}</span>`).join("")}<span>${d.type === "show" ? "TV" : "Movie"}</span></div>
        <div class="badges">${leaves ? `<span class="badge ${dl <= 7 ? "urgent" : dl <= 30 ? "soon" : ""}">${leavesText(leaves)}</span>` : ""}${watched}</div>
        ${d.cast?.length ? `<p class="cast">Starring ${d.cast.map(n => `<b>${esc(n)}</b>`).join(" and ")}</p>` : ""}
        ${d.overview ? `<p class="overview" id="overview">${esc(d.overview)}</p>` : ""}
      </div>
    </article>`;
  const ov = $("overview"); if (ov) ov.onclick = () => ov.classList.toggle("open");
  attachSwipe($("card"));
}

function fly(card, dx, dy) {
  return new Promise(r => {
    card.classList.add("anim");
    card.style.transform = `translate(${dx}px, ${dy}px) rotate(${dx / 20}deg)`;
    card.style.opacity = "0";
    setTimeout(r, 220);
  });
}

// A write the page is still waiting on.
function track(req) {
  state.pending.add(req); syncSaving();
  const done = () => { state.pending.delete(req); syncSaving(); };
  req.then(done, done);
  return req;
}
const signedOut = e => e.message === "signed out";
const why = e => signedOut(e) ? " (you were signed out)" : "";
const undoComplaint = (kind, title) => e => `Couldn't undo ${kind} of ${title}${why(e)}. Check My picks.`;
// keepalive lets the request finish if the page is closed or reloaded.
// On a sign-out api() is already reloading the page, so the complaint is left
// for the other side at once. A title's first one stands: after a refused Save,
// its Undo has nothing left to undo.
function write(method, id, kind, complaint) {
  const req = track(api(`/api/item/${id}/${kind}`, { method, keepalive: true }));
  req.catch(e => {
    if (!signedOut(e)) return;
    try {
      const left = JSON.parse(sessionStorage.getItem(FAILED_KEY)) ?? [];
      if (!left.some(([other]) => other === id)) sessionStorage.setItem(FAILED_KEY, JSON.stringify([...left, [id, complaint(e)]]));
    } catch {}
  });
  return req;
}

// Puts a title back at the head of the queue. It only takes the screen when
// asked to (Undo), and never from under a swipe or an action.
function bringBack(q, takeScreen) {
  if (state.current?.id !== q.id && !state.queue.some(x => x.id === q.id)) {
    state.queue.unshift(q);
    if (takeScreen && shown(q) && state.current && !state.busy && !state.dragging) {
      state.queue.splice(1, 0, state.current);
      state.current = null;
    }
  }
  if (!state.current && !state.busy) next(); else { updateCount(); prefetch(); }
}

// Failures have their own banner, which stays until dismissed: the next
// swipe's toast must not wipe it, and it must not wipe that toast's Undo.
function fail(id, text) {
  if (text) state.failures.set(id, text); else state.failures.delete(id);
  $("failedText").textContent = [...state.failures.values()].join("\n");
  $("failed").classList.toggle("show", state.failures.size > 0);
}
$("dismiss").onclick = () => { state.failures.clear(); fail(); };

async function act(kind) {
  const q = state.current;
  if (!q || state.busy) return;
  state.busy = true; setButtons(false);
  const card = $("card");
  const w = innerWidth;
  if (kind === "skip") {
    if (card) await fly(card, 0, -innerHeight);
    state.skipped.push(q);
    state.busy = false;
    next();
    return;
  }
  fail(q.id); // a new attempt replaces the old complaint
  const complaint = e => `Couldn't ${kind} ${q.title}${why(e)}. It's back to review.`;
  const sent = write("POST", q.id, kind, complaint);
  if (card) await fly(card, kind === "save" ? w : -w, 0);
  state.busy = false;
  next(); // sets state.current before it first waits, so a failure sees the new card

  let undone = false;
  const undo = async () => {
    undone = true; state.undoing++;
    toast(`Undoing · ${q.title}…`);
    // A DELETE that overtook its POST would leave the title saved or ignored.
    // It is sent even if the POST failed: a lost answer can hide a write that landed.
    const landed = await sent.then(() => true, () => false);
    const undoFailed = undoComplaint(kind, q.title);
    try { await write("DELETE", q.id, kind, undoFailed); }
    catch (e) {
      fail(q.id, undoFailed(e));
      if (!landed) bringBack(q, false);
      return;
    }
    finally { state.undoing--; }
    bringBack(q, true);
  };
  toast(`${kind === "save" ? "Saved" : "Ignored"} · ${q.title}`, undo);
  sent.catch(e => {
    if (undone) return; // the Undo owns it now
    if (state.undo === undo) hideToast();
    fail(q.id, complaint(e));
    bringBack(q, false);
  });
}

// The one write keepalive cannot carry: an Undo still waiting for its POST.
addEventListener("beforeunload", e => { if (state.undoing) e.preventDefault(); });

function hideToast() { state.undo = null; $("toast").classList.remove("show"); }
function toast(text, undo) {
  $("toastText").textContent = text;
  $("undo").style.display = undo ? "" : "none";
  state.undo = undo || null;
  $("toast").classList.add("show");
  clearTimeout(state.toastTimer);
  state.toastTimer = setTimeout(hideToast, 6000);
}
$("undo").onclick = async () => {
  const u = state.undo; hideToast();
  if (u) { try { await u(); } catch (e) { toast(`Undo failed — ${e.message}`.slice(0, 120)); } }
};

function attachSwipe(card) {
  let sx = 0, sy = 0, dx = 0, dy = 0, id = null;
  const stamps = { save: card.querySelector(".stamp.save"), ignore: card.querySelector(".stamp.ignore"), skip: card.querySelector(".stamp.skip") };
  card.addEventListener("pointerdown", e => {
    if (e.target.closest(".overview")) return;
    state.dragging = true;
    id = e.pointerId; sx = e.clientX; sy = e.clientY; dx = dy = 0;
    card.setPointerCapture(id); card.classList.remove("anim");
  });
  card.addEventListener("pointermove", e => {
    if (e.pointerId !== id) return;
    dx = e.clientX - sx; dy = Math.min(0, e.clientY - sy);
    card.style.transform = `translate(${dx}px, ${dy}px) rotate(${dx / 20}deg)`;
    stamps.save.style.opacity = Math.max(0, Math.min(1, dx / 100));
    stamps.ignore.style.opacity = Math.max(0, Math.min(1, -dx / 100));
    stamps.skip.style.opacity = Math.abs(dx) < 40 ? Math.max(0, Math.min(1, -dy / 100)) : 0;
  });
  const end = e => {
    if (e.pointerId !== id) return;
    id = null;
    state.dragging = false;
    const t = Math.min(110, innerWidth * 0.28);
    if (dx > t) return act("save");
    if (dx < -t) return act("ignore");
    if (dy < -120 && Math.abs(dx) < 60) return act("skip");
    card.classList.add("anim"); card.style.transform = "";
    for (const s of Object.values(stamps)) s.style.opacity = 0;
  };
  card.addEventListener("pointerup", end);
  card.addEventListener("pointercancel", end);
}

$("skip").onclick = () => act("skip");
$("ignore").onclick = () => act("ignore");
$("save").onclick = () => act("save");
$("filter").onclick = e => {
  const b = e.target.closest("button");
  if (!b) return;
  setFilter(b.dataset.type);
  if (e.detail) b.blur(); // a mouse click must not leave Space on the filter instead of Skip
};
document.addEventListener("keydown", e => {
  if (e.key === " " && e.target.closest?.("#filter")) return;
  if ($("sheet").classList.contains("open")) { if (e.key === "Escape") closeSheet(); return; }
  if (e.key === "ArrowRight") act("save");
  else if (e.key === "ArrowLeft") act("ignore");
  else if (e.key === "ArrowUp" || e.key === " ") { e.preventDefault(); act("skip"); }
});

function pickRow(item, kind) {
  const row = document.createElement("div");
  row.className = "row";
  row.innerHTML = `<img alt="" loading="lazy" src="${img(item.id, "Primary", 120)}"><div class="t"><div>${esc(item.title)}${item.year ? ` (${item.year})` : ""}</div><small>${leavesText(item.leavesAt)}</small></div><button type="button">${kind === "save" ? "Unsave" : "Un-ignore"}</button>`;
  row.querySelector("button").onclick = async ev => {
    ev.target.disabled = true;
    try {
      await write("DELETE", item.id, kind, undoComplaint(kind, item.title));
      row.remove();
      if (!state.queue.some(q => q.id === item.id) && state.current?.id !== item.id) {
        state.queue.push({ id: item.id, type: item.type, title: item.title, year: item.year, leavesAt: item.leavesAt });
        state.queue.sort((a, b) => new Date(a.leavesAt) - new Date(b.leavesAt));
        if (!state.current) next(); else { updateCount(); prefetch(); }
      }
    } catch (e) { ev.target.disabled = false; toast(`Couldn't undo — ${e.message}`.slice(0, 120)); }
  };
  return row;
}
async function openSheet() {
  $("sheet").classList.add("open");
  $("savedList").innerHTML = $("ignoredList").innerHTML = `<p class="empty">Loading…</p>`;
  try {
    await Promise.allSettled(state.pending); // or a just-swiped title is missing
    const p = await api("/api/picks");
    for (const [el, list, kind] of [[$("savedList"), p.saved, "save"], [$("ignoredList"), p.ignored, "ignore"]]) {
      el.innerHTML = list.length ? "" : `<p class="empty">Nothing yet.</p>`;
      for (const it of list) el.appendChild(pickRow(it, kind));
    }
  } catch (e) { $("savedList").innerHTML = `<p class="empty">${esc(e.message)}</p>`; $("ignoredList").innerHTML = ""; }
}
function closeSheet() { $("sheet").classList.remove("open"); }
$("picks").onclick = openSheet;
$("closeSheet").onclick = closeSheet;
$("sheet").onclick = e => { if (e.target === $("sheet")) closeSheet(); };

(async () => {
  let saved = null;
  try { saved = localStorage.getItem(FILTER_KEY); } catch {}
  if (Object.hasOwn(NOUNS, saved)) setFilter(saved);
  try {
    const me = await api("/api/me");
    document.querySelector("header h1").textContent = `Leaving Soon · ${me.name}`;
    const q = await api("/api/queue");
    state.total = q.total; state.queue = q.items; state.loaded = true;
    next();
    try {
      const failed = JSON.parse(sessionStorage.getItem(FAILED_KEY));
      sessionStorage.removeItem(FAILED_KEY);
      for (const [id, text] of failed ?? []) fail(id, text);
    } catch {}
  } catch (e) {
    if (e.message === "not-linked") {
      showState(`<h2>No Jellyfin account</h2><p>You're signed in as <b>${esc(e.body.username || e.body.email)}</b>, but that isn't linked to a Jellyfin account. Ask David to link it.</p>`);
    } else {
      showState(`<h2>Something went wrong</h2><p>${esc(e.message)}</p><button type="button" onclick="location.reload()">Try again</button>`);
    }
  }
})();
</script>
</body>
</html>
""";
}
