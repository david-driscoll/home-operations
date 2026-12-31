// Tests of vodlib's pure planning: what Tunarr should hold, what to change there, and what an
// exclusion does to the library; and the recovery of unconfirmed programs, against a fake Tunarr.
// No network and no database. Run with ./run.sh.
using Microsoft.Extensions.Logging.Abstractions;

var failures = 0;
void Check(string name, bool ok)
{
  Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
  if (!ok) failures++;
}

var work = Directory.CreateTempSubdirectory("vodlib-test-").FullName;
var cfg = VodLibConfiguration.LoadFromEnvironment(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
  ["XCPROXY_URL"] = "http://xcproxy.test:8080",
  ["LIBRARY_DIR"] = work,
  ["MAX_DELETE_FRACTION"] = "0.25",
}).Build());

TunarrFilm Film(int stream, int? tmdb, string title, string? released, int? runtime = 100, string quality = "1080p") =>
  new(stream, tmdb, title, null, released, null, null, runtime, "mkv", quality, "web");
TunarrEpisode Ep(int id, int tmdb, int season, int episode, int? runtime, string show = "Show", int? year = 2001) =>
  new(id, tmdb, show, year, season, episode, "Name", null, null, runtime, "mkv");

var nothingLocal = new LocalTitles(new HashSet<int>(), new HashSet<int>());
var films = new List<TunarrFilm>
{
  Film(1, 10, "Beta", "1999-05-01"), Film(2, 11, "alpha", "1991-01-01"), Film(3, 12, "Local", "1995-01-01"),
  Film(4, 13, "No runtime", "1995-01-01", runtime: null), Film(5, 14, "Undated", null), Film(6, 10, "Beta", "1999-05-01", quality: "2160p"),
};
var episodes = new List<TunarrEpisode>
{
  // show 100: season 0 and 1; season 1 has a gap in runtimes, season 2 has none at all
  Ep(201, 100, 0, 1, 30), Ep(203, 100, 1, 2, null), Ep(202, 100, 1, 1, 42), Ep(204, 100, 1, 3, 45), Ep(205, 100, 2, 1, null),
  // show 101: no runtime anywhere; show 102: local; show 103: excluded
  Ep(301, 101, 1, 1, null), Ep(401, 102, 1, 1, 30), Ep(501, 103, 1, 1, 30),
  // two shows of one name and year
  Ep(601, 104, 1, 1, 30, "Twin"), Ep(701, 105, 1, 1, 30, "Twin"),
};
var local = new LocalTitles(new HashSet<int> { 12 }, new HashSet<int> { 102 });
var excluded = new Exclusions(new HashSet<int>(), new HashSet<int> { 103 });
var content = TunarrPlanner.Build(cfg, films, episodes, local, excluded);
var c = content.Counts;

Check("local movie and show are left out whole", !content.Programs.ContainsKey("movie:12") && !content.Programs.Keys.Any(k => k.StartsWith("series:102:")) && c is { LocalMovies: 1, LocalShows: 1 });
Check("excluded show is left out", !content.Programs.Keys.Any(k => k.StartsWith("series:103:")) && c.ExcludedShows == 1);
Check("two listings of one movie are one program, the best one", content.Programs["movie:10"].StreamUrl.EndsWith("/movie/vodlib/vodlib/6.mkv"));
Check("stream address is xcproxy's", content.Programs["series:100:1:1"].StreamUrl == "http://xcproxy.test:8080/series/vodlib/vodlib/202.mkv");
Check("missing runtime takes the season's longest", content.Programs["series:100:1:2"].DurationMs == 45 * 60_000);
Check("season without any takes the show's longest", content.Programs["series:100:2:1"].DurationMs == 45 * 60_000);
Check("estimated and left out are counted (a show and a movie with none)", c is { EstimatedRuntimes: 2, LeftOutNoRuntime: 2 } && !content.Programs.ContainsKey("movie:13"));
Check("episode title", content.Programs["series:100:1:1"].Title == "Show S01E01 - Name");
var season1 = content.Lists.Single(l => l.Key == "season:100:1");
Check("season playlist name and episode order", season1.Name == "Show (2001) S01" && season1.Members.SequenceEqual(["series:100:1:1", "series:100:1:2", "series:100:1:3"]));
Check("specials are S00", content.Lists.Single(l => l.Key == "season:100:0").Name == "Show (2001) S00");
Check("clashing names are told apart", content.Lists.Single(l => l.Key == "season:104:1").Name == "Twin (2001) S01 [tmdbid-104]");
var nineties = content.Lists.Single(l => l.Key == "decade:1990");
Check("decade playlist is alphabetical and skips undated", nineties.Name == "Movies 1990s" && nineties.Members.SequenceEqual(["movie:11", "movie:10"]) && content.Lists.Count(l => l.Key.StartsWith("decade:")) == 1);

var collections = new Dictionary<int, FilmCollection> { [10] = new(5, "Saga"), [11] = new(5, "Saga"), [14] = new(6, "Lonely") };
var franchises = TunarrPlanner.Franchises(content.Films, collections);
Check("franchise in release order", franchises.Single(l => l.Key == "collection:5").Members.SequenceEqual(["movie:11", "movie:10"]));
Check("franchise needs two to be made", franchises.Single(l => l.Key == "collection:6") is { MinToCreate: 2, Members.Count: 1 });

// ---- changes ----
var stored = content.Programs.Values.ToDictionary(p => p.Key, p => new StoredProgram("id-" + p.Key, p.Hash, p));
var same = TunarrPlanner.DiffPrograms(content.Programs, stored);
Check("nothing to do in a steady state", same.Create.Count + same.Update.Count + same.Delete.Count == 0);

var moved = TunarrPlanner.Build(cfg, films, episodes.Select(e => e.EpisodeId == 202 ? e with { EpisodeId = 999 } : e).ToList(), local, excluded);
var idChange = TunarrPlanner.DiffPrograms(moved.Programs, stored);
Check("a changed stream id is an update, so the Tunarr id is kept", idChange is { Create.Count: 0, Delete.Count: 0 } && idChange.Update.Single().Key == "series:100:1:1");

var gone = TunarrPlanner.Build(cfg, films, episodes.Where(e => e.TmdbId != 100).ToList(), local, excluded);
Check("a title that left is deleted", TunarrPlanner.DiffPrograms(gone.Programs, stored).Delete.Count == 5);
var back = TunarrPlanner.DiffPrograms(content.Programs, stored.Where(s => !s.Key.StartsWith("series:100:")).ToDictionary());
Check("a title that returns is created again", back.Create.Count == 5 && back.Update.Count == 0);

var allLists = content.Lists.Concat(franchises).ToList();
var first = TunarrPlanner.DiffLists(allLists, content.Programs, stored, new Dictionary<string, StoredList>());
Check("first run makes every list but the one-film franchise", first.Create.Count == allLists.Count - 1 && first.Create.All(l => l.Key != "collection:6"));
var storedLists = first.Create.ToDictionary(l => l.Key, l => new StoredList("show-" + l.Key, l.Name, l.Hash, l.Members.Count));
var steady = TunarrPlanner.DiffLists(allLists, content.Programs, stored, storedLists);
Check("playlists are left alone in a steady state", steady.Create.Count + steady.Update.Count + steady.Delete.Count == 0);
var emptied = TunarrPlanner.DiffLists(gone.Lists.Concat(franchises).ToList(), gone.Programs, stored, storedLists);
Check("an emptied playlist is deleted", emptied.Delete.SequenceEqual(["season:100:0", "season:100:1", "season:100:2"]));
var oneLeft = TunarrPlanner.DiffLists([franchises.Single(l => l.Key == "collection:5") with { Members = ["movie:10"] }], content.Programs, stored,
  new Dictionary<string, StoredList> { ["collection:5"] = storedLists["collection:5"] });
Check("a franchise down to one film is updated in place, not deleted", oneLeft.Delete.Count == 0 && oneLeft.Update.Single().ShowId == "show-collection:5");

// ---- a failed TMDb lookup: the title is in the catalog without its metadata ----
// What the catalog says of a movie, a show or an episode whose lookup failed: the provider's name, no runtime.
TunarrFilm NoMeta(TunarrFilm f, int? providerId, int? last = null) =>
  f with { TmdbId = providerId, Title = "provider name", ReleaseDate = null, Runtime = null, Known = false, LastTmdbId = last };
TunarrEpisode NoSeason(TunarrEpisode e) => e with { Name = null, Runtime = null, Known = false };
TunarrEpisode NoShow(TunarrEpisode e, int providerId, int? last = null) =>
  NoSeason(e) with { TmdbId = providerId, Show = "provider name", Year = null, ShowKnown = false, LastTmdbId = last };

// Runs a pass against what is stored: "" when Tunarr is left exactly as it is, else what would change.
string Changes(IReadOnlyList<TunarrFilm> f, IReadOnlyList<TunarrEpisode> e, LocalTitles? l = null, Exclusions? x = null)
{
  var next = TunarrPlanner.Build(cfg, f, e, l ?? local, x ?? excluded, stored, storedLists);
  var p = TunarrPlanner.DiffPrograms(next.Programs, next.Stored);
  var after = next.Stored.Where(s => !p.Delete.Contains(s.Key)).ToDictionary();
  var ls = TunarrPlanner.DiffLists(next.Lists.Concat(TunarrPlanner.Franchises(next.Films, collections)).ToList(), next.Programs, after, storedLists);
  return string.Join(" ", p.Create.Select(i => "+" + i.Key).Concat(p.Update.Select(i => "~" + i.Key)).Concat(p.Delete.Select(k => "-" + k))
    .Concat(ls.Create.Select(i => "+" + i.Key)).Concat(ls.Update.Select(i => "~" + i.Key)).Concat(ls.Delete.Select(k => "-" + k)));
}
Check("the comparison itself is quiet in a steady state", Changes(films, episodes) == "");
Check("failed movie lookup, provider has the id: nothing changes", Changes(films.Select(f => NoMeta(f, f.TmdbId)).ToList(), episodes) == "");
Check("failed movie lookup, no id: found by its stream", Changes(films.Select(f => NoMeta(f, null)).Where(f => f.StreamId != 3).ToList(), episodes) == "");
Check("failed movie lookup, provider's id is another: found by its stream", Changes(films.Select(f => f.StreamId == 2 ? NoMeta(f, 999) : f).ToList(), episodes) == "");
Check("failed movie lookup and a new stream id: found by its last TMDb id, address updated",
  Changes(films.Select(f => f.StreamId == 2 ? NoMeta(f, null, last: 11) with { StreamId = 92 } : f).ToList(), episodes) == "~movie:11");
Check("one of a movie's two listings failing changes nothing", Changes(films.Select(f => f.StreamId == 6 ? NoMeta(f, null) : f).ToList(), episodes) == "");
Check("a movie TMDb now has no runtime for keeps its length", Changes(films.Select(f => f.StreamId == 2 ? f with { Runtime = null } : f).ToList(), episodes) == "");

Check("failed show lookup, provider has the id: nothing changes", Changes(films, episodes.Select(e => NoShow(e, e.TmdbId)).ToList()) == "");
Check("failed show lookup, no id: found by its streams", Changes(films, episodes.Where(e => e.TmdbId is not (102 or 103)).Select(e => NoShow(e, 0)).ToList()) == "");
Check("failed show lookup and a new stream id: found by the show's last TMDb id",
  Changes(films, episodes.Select(e => e.EpisodeId == 601 ? NoShow(e, 0, last: 104) with { EpisodeId = 991 } : e).ToList()) == "~series:104:1:1");
Check("failed season lookup: nothing changes, estimates included",
  Changes(films, episodes.Select(e => e is { TmdbId: 100, Season: 1 } ? NoSeason(e) : e).ToList()) == "");
Check("everything failing at once: nothing changes",
  Changes(films.Select(f => NoMeta(f, null, f.TmdbId)).ToList(), episodes.Select(e => NoShow(e, 0, e.TmdbId)).ToList()) == "");

// A dated episode is numbered from its season's air dates, so without them its number changes too.
Check("failed season lookup of a dated episode: found by its stream",
  Changes(films, episodes.Select(e => e.EpisodeId == 202 ? NoSeason(e) with { Season = 2001, Episode = 105 } : e).ToList()) == "");
Check("failed show lookup of a dated episode: found by its stream",
  Changes(films, episodes.Select(e => e.TmdbId == 100 ? NoShow(e, 0) with { Season = 2001, Episode = e.EpisodeId } : e).ToList()) == "");

Check("without metadata, what left is still deleted",
  Changes(films.Where(f => f.StreamId != 2).Select(f => NoMeta(f, null)).ToList(), episodes.Where(e => e.TmdbId != 104).Select(e => NoShow(e, 0)).ToList())
    is var left && left.Contains("-movie:11") && left.Contains("-series:104:1:1") && left.Contains("-season:104:1") && !left.Contains("-movie:10") && !left.Contains("-series:100"));
var noMetaFilms = films.Select(f => NoMeta(f, null)).ToList();
var noMetaEpisodes = episodes.Select(e => NoShow(e, 0)).ToList();
Check("without metadata, what became local is still deleted",
  Changes(noMetaFilms, noMetaEpisodes, l: new LocalTitles(new HashSet<int> { 11 }, new HashSet<int> { 105 }))
    is var nowLocal && nowLocal.Contains("-movie:11") && nowLocal.Contains("-series:105:1:1") && nowLocal.Contains("-season:105:1") && !nowLocal.Contains("-movie:10"));
Check("without metadata, what was excluded is still deleted",
  Changes(noMetaFilms, noMetaEpisodes, x: new Exclusions(new HashSet<int> { 11 }, new HashSet<int> { 105 }))
    is var nowExcluded && nowExcluded.Contains("-movie:11") && nowExcluded.Contains("-series:105:1:1") && !nowExcluded.Contains("-movie:10"));
Check("a title that was never sent is not made from no metadata",
  !Changes([.. films, NoMeta(Film(50, 50, "New", null), 50)], [.. episodes, NoShow(Ep(951, 150, 1, 1, 30), 150)]).Contains('+'));
var twoPasses = TunarrPlanner.Build(cfg, noMetaFilms, noMetaEpisodes, local, excluded, stored, storedLists);
Check("the kept titles are counted", twoPasses.Counts is { KeptWithoutMetadata: 10, LeftOutNoRuntime: > 0 } && twoPasses.Programs.Count == stored.Count);

// ---- creations that were never confirmed, against a fake Tunarr ----
// The rows as the database would hold them, and one run: recover, then compare, then write.
async Task<(Dictionary<string, StoredProgram> Rows, FakeTunarr Tunarr)> Interrupted(
  Dictionary<string, StoredProgram> rows, FakeTunarr tunarr, IReadOnlyList<TunarrFilm> f)
{
  var programs = rows.ToDictionary();
  await TunarrRecovery.AdoptProgramsAsync(programs, tunarr.PageAsync, FakeTunarr.PageSize,
    (key, program) => { rows[key] = program; return Task.CompletedTask; }, key => { rows.Remove(key); return Task.CompletedTask; });
  Check("  the rows and the run agree after recovery", rows.Count == programs.Count && rows.All(r => programs[r.Key] == r.Value));
  var next = TunarrPlanner.Build(cfg, f, [], nothingLocal, Exclusions.None, programs);
  var changes = TunarrPlanner.DiffPrograms(next.Programs, next.Stored);
  foreach (var m in next.Moves) rows.Remove(m.From);
  foreach (var m in next.Moves) rows[m.To] = next.Stored[m.To];
  programs = next.Stored;
  foreach (var key in changes.Delete) { tunarr.Streams.Remove(programs[key].ProgramId); rows.Remove(key); }
  foreach (var p in changes.Update) { tunarr.Streams[programs[p.Key].ProgramId] = p.StreamUrl; rows[p.Key] = new StoredProgram(programs[p.Key].ProgramId, p.Hash, p); }
  foreach (var p in changes.Create) { var id = $"new-{p.Key}"; tunarr.Streams[id] = p.StreamUrl; rows[p.Key] = new StoredProgram(id, p.Hash, p); }
  return (rows, tunarr);
}
var beta = content.Programs["movie:10"];
var alpha = content.Programs["movie:11"];
Dictionary<string, StoredProgram> Pending() => new() { ["movie:10"] = stored["movie:10"], ["movie:11"] = new StoredProgram("", null, alpha) };
// More than a page of streams somebody else made, so the one looked for is not on the first.
FakeTunarr Tunarr(bool madeAlpha)
{
  var t = new FakeTunarr();
  for (var i = 0; i < 5; i++) t.Streams[$"theirs-{i}"] = $"http://elsewhere.test/{i}";
  t.Streams["id-movie:10"] = beta.StreamUrl;
  if (madeAlpha) t.Streams["made"] = alpha.StreamUrl;
  return t;
}

var (rows1, tunarr1) = await Interrupted(Pending(), Tunarr(true), films.Where(f => f.StreamId is 1 or 2 or 6).ToList());
Check("unconfirmed and still wanted: adopted, not made twice", rows1["movie:11"].ProgramId == "made" && tunarr1.Streams.Count == 7);
var (rows2, tunarr2) = await Interrupted(Pending(), Tunarr(true), films.Where(f => f.StreamId is 1 or 6).ToList());
Check("unconfirmed and no longer wanted: deleted in Tunarr, then forgotten", !rows2.ContainsKey("movie:11") && !tunarr2.Streams.ContainsKey("made") && tunarr2.Streams.Count == 6);
var (rows3, tunarr3) = await Interrupted(Pending(), Tunarr(true), films.Where(f => f.StreamId is 1 or 2 or 6).Select(f => f.StreamId == 2 ? f with { StreamId = 92 } : f).ToList());
Check("unconfirmed and its address changed: the same stream, updated, no duplicate",
  rows3["movie:11"].ProgramId == "made" && tunarr3.Streams["made"].EndsWith("/92.mkv") && tunarr3.Streams.Count == 7);
var (rows4, tunarr4) = await Interrupted(Pending(), Tunarr(false), films.Where(f => f.StreamId is 1 or 2 or 6).ToList());
Check("never made: made now", rows4["movie:11"].ProgramId == "new-movie:11" && tunarr4.Streams.Count == 7);
var (rows5, tunarr5) = await Interrupted(Pending(), Tunarr(false), films.Where(f => f.StreamId is 1 or 6).ToList());
Check("never made and no longer wanted: only the row goes", !rows5.ContainsKey("movie:11") && tunarr5.Streams.Count == 6);

// ---- a title whose identity changes keeps the Tunarr id of its stream ----
// The rows as the database holds them after a first run: each program's Tunarr id is "id-<first key>".
Dictionary<string, StoredProgram> Sent(IReadOnlyList<TunarrFilm> f, IReadOnlyList<TunarrEpisode> e) =>
  TunarrPlanner.Build(cfg, f, e, nothingLocal, Exclusions.None).Programs.Values.ToDictionary(p => p.Key, p => new StoredProgram("id-" + p.Key, p.Hash, p));
// One run on those rows: the renames are committed first, then up to <writes> requests reach Tunarr.
(string Programs, string Lists) Pass(Dictionary<string, StoredProgram> rows, IReadOnlyList<TunarrFilm> f, IReadOnlyList<TunarrEpisode> e,
  Dictionary<string, StoredList>? had = null, LocalTitles? l = null, Exclusions? x = null, int writes = int.MaxValue)
{
  var next = TunarrPlanner.Build(cfg, f, e, l ?? nothingLocal, x ?? Exclusions.None, rows, had);
  rows.Clear();
  foreach (var (key, row) in next.Stored) rows.Add(key, row);
  var p = TunarrPlanner.DiffPrograms(next.Programs, rows);
  foreach (var key in p.Delete.TakeWhile(_ => writes > 0)) { rows.Remove(key); writes--; }
  foreach (var i in p.Create.TakeWhile(_ => writes > 0)) { rows[i.Key] = new StoredProgram("new-" + i.Key, i.Hash, i); writes--; }
  foreach (var i in p.Update.TakeWhile(_ => writes > 0)) { rows[i.Key] = new StoredProgram(rows[i.Key].ProgramId, i.Hash, i); writes--; }
  var ls = TunarrPlanner.DiffLists(next.Lists, next.Programs, rows, had ?? []);
  return (string.Join(" ", p.Create.Select(i => "+" + i.Key).Concat(p.Update.Select(i => "~" + i.Key)).Concat(p.Delete.Select(k => "-" + k))),
    string.Join(" ", ls.Create.Select(i => "+" + i.Key).Concat(ls.Update.Select(i => "~" + i.Key)).Concat(ls.Delete.Select(k => "-" + k))));
}
Dictionary<string, StoredList> ListsOf(Dictionary<string, StoredProgram> rows, IReadOnlyList<TunarrFilm> f, IReadOnlyList<TunarrEpisode> e)
{
  var made = TunarrPlanner.Build(cfg, f, e, nothingLocal, Exclusions.None);
  return TunarrPlanner.DiffLists(made.Lists, made.Programs, rows, new Dictionary<string, StoredList>()).Create
    .ToDictionary(l => l.Key, l => new StoredList("show-" + l.Key, l.Name, l.Hash, l.Members.Count));
}
string Ids(Dictionary<string, StoredProgram> rows) => string.Join(" ", rows.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}={r.Value.ProgramId}"));

TunarrEpisode E(int id, int show, int season, int episode, string? aired = null, bool known = true) =>
  new(id, show, "Show " + show, 2001, season, episode, $"Name {id}", null, null, known ? 30 : null, "mkv", known, AirDate: aired);
List<TunarrFilm> noFilms = [];

List<TunarrEpisode> two = [E(1, 5, 1, 1), E(2, 5, 1, 2), E(3, 5, 2, 1)];
var rows = Sent(noFilms, two);
var had = ListsOf(rows, noFilms, two);
var (did, lists) = Pass(rows, noFilms, [E(1, 5, 1, 1), E(2, 5, 1, 7), E(3, 5, 2, 1)], had);
Check("a renumbered episode is updated in place", did == "~series:5:1:7" && rows["series:5:1:7"].ProgramId == "id-series:5:1:2" && rows.Count == 3);
rows = Sent(noFilms, two);
(did, lists) = Pass(rows, noFilms, [E(1, 5, 1, 1), E(2, 5, 2, 2), E(3, 5, 2, 1)], had);
Check("an episode moving season leaves one playlist and joins the other", did == "~series:5:2:2" && lists == "~season:5:1 ~season:5:2");

// TMDb starts listing a dated episode: its numbering goes from the date to TMDb's.
List<TunarrEpisode> unlisted = [E(1, 5, 2026, 1228, "2026-12-28", known: false) with { Runtime = 30 }];
rows = Sent(noFilms, unlisted);
(did, _) = Pass(rows, noFilms, [E(1, 5, 51, 60, "2026-12-28")]);
Check("a dated episode TMDb now lists keeps its Tunarr id", did == "~series:5:51:60" && rows["series:5:51:60"].ProgramId == "id-series:5:2026:1228");

rows = Sent(noFilms, two);
had = ListsOf(rows, noFilms, two);
var rematched = two.Select(e => e with { TmdbId = 6, Show = "Show 6" }).ToList();
(did, lists) = Pass(rows, noFilms, rematched, had);
Check("a rematched show keeps its Tunarr ids", did == "~series:6:1:1 ~series:6:1:2 ~series:6:2:1"
  && Ids(rows) == "series:6:1:1=id-series:5:1:1 series:6:1:2=id-series:5:1:2 series:6:2:1=id-series:5:2:1");
Check("and its episodes move to the new show's playlists", lists == "+season:6:1 +season:6:2 -season:5:1 -season:5:2");
rows = Sent(noFilms, two);
(did, _) = Pass(rows, noFilms, rematched.Select(e => e with { Known = false, Runtime = null }).ToList());
Check("a rematched show whose season lookup fails keeps them too, and what was sent", did == ""
  && rows["series:6:1:2"] is { ProgramId: "id-series:5:1:2", Sent: { Title: "Show 5 S01E02 - Name 2", DurationMs: 30 * 60_000, Key: "series:6:1:2" } });

List<TunarrFilm> noId = [Film(1, null, "New", "1999-01-01") with { MatchKey = "tt9" }, Film(2, 20, "Other", "1999-01-01")];
List<TunarrFilm> gained = [noId[0] with { TmdbId = 77 }, noId[1]];
rows = Sent(noId, []);
had = ListsOf(rows, noId, []);
(did, lists) = Pass(rows, gained, [], had);
Check("a movie gaining an id keeps its Tunarr id and its playlist", did == "" && lists == "" && Ids(rows) == "movie:20=id-movie:20 movie:77=id-movie:tt9");
foreach (var (what, rule) in new[] { ("excluded", (L: nothingLocal, X: new Exclusions(new HashSet<int> { 77 }, new HashSet<int>()))),
  ("local", (L: new LocalTitles(new HashSet<int> { 77 }, new HashSet<int>()), X: Exclusions.None)) })
{
  rows = Sent(noId, []);
  (did, _) = Pass(rows, gained, [], l: rule.L, x: rule.X);
  Check($"a movie whose new id is {what} is removed", did == "-movie:77" && Ids(rows) == "movie:20=id-movie:20");
}
rows = Sent(noFilms, two);
(did, _) = Pass(rows, noFilms, rematched, x: new Exclusions(new HashSet<int>(), new HashSet<int> { 6 }));
Check("a show rematched to an excluded one is removed", rows.Count == 0 && !did.Contains('+') && !did.Contains('~'));

List<TunarrEpisode> swapped = [E(1, 5, 1, 2), E(2, 5, 1, 1), E(3, 5, 2, 1)];
rows = Sent(noFilms, two);
had = ListsOf(rows, noFilms, two);
(did, lists) = Pass(rows, noFilms, swapped, had);
Check("two episodes swapping numbers swap ids, with no delete", did == "~series:5:1:1 ~series:5:1:2" && lists == "~season:5:1"
  && Ids(rows) == "series:5:1:1=id-series:5:1:2 series:5:1:2=id-series:5:1:1 series:5:2:1=id-series:5:2:1");

rows = Sent(noFilms, two);
(did, _) = Pass(rows, noFilms, [E(1, 5, 1, 7), E(91, 5, 1, 1), E(2, 5, 1, 2), E(3, 5, 2, 1)]);
Check("renumbered while a new stream takes the old number: the id follows the stream", did == "+series:5:1:1 ~series:5:1:7"
  && rows["series:5:1:7"].ProgramId == "id-series:5:1:1");
rows = Sent(noFilms, two);
(did, _) = Pass(rows, noFilms, [E(1, 5, 1, 2), E(92, 5, 1, 1), E(3, 5, 2, 1)]);
Check("a swap with one side re-uploaded: the stream that stayed keeps its id", did.StartsWith("+series:5:1:1 ~series:5:1:2 -gone:id-series:5:1:2")
  && Ids(rows) == "series:5:1:1=new-series:5:1:1 series:5:1:2=id-series:5:1:1 series:5:2:1=id-series:5:2:1");
rows = Sent(noFilms, two);
(did, _) = Pass(rows, noFilms, [E(2, 5, 1, 1), E(3, 5, 2, 1)]);
Check("renumbered onto a title that left: one delete, and it is the one that left", did == "~series:5:1:1 -gone:id-series:5:1:1"
  && Ids(rows) == "series:5:1:1=id-series:5:1:2 series:5:2:1=id-series:5:2:1");

List<TunarrFilm> listings = [Film(1, null, "New", "1999-01-01") with { MatchKey = "tt9" }, Film(2, 77, "New", "1999-01-01")];
rows = Sent(listings, []);
(did, _) = Pass(rows, [listings[0] with { TmdbId = 77 }, listings[1]], []);
Check("two listings becoming one movie: the program already under it stays", Ids(rows) == "movie:77=id-movie:77" && did.EndsWith("-movie:tt9"));

// Interrupted: the renames are in, Tunarr has had only part of the updates.
rows = Sent(noFilms, two);
had = ListsOf(rows, noFilms, two);
Pass(rows, noFilms, swapped, had, writes: 1);
(did, lists) = Pass(rows, noFilms, swapped, had);
Check("a swap interrupted halfway: only the other update is left", did == "~series:5:1:2" && lists == "~season:5:1"
  && Ids(rows) == "series:5:1:1=id-series:5:1:2 series:5:1:2=id-series:5:1:1 series:5:2:1=id-series:5:2:1");
Check("and the run after that changes no program", Pass(rows, noFilms, swapped).Programs == "");
rows = Sent(noFilms, two);
Pass(rows, noFilms, rematched, writes: 0);
(did, _) = Pass(rows, noFilms, rematched.Select(e => e with { Known = false, ShowKnown = false, Runtime = null, TmdbId = 0 }).ToList());
Check("interrupted before any update, then TMDb down: nothing is deleted or made", did == ""
  && Ids(rows) == "series:6:1:1=id-series:5:1:1 series:6:1:2=id-series:5:1:2 series:6:2:1=id-series:5:2:1");
(did, _) = Pass(rows, noFilms, rematched);
Check("and the updates follow once it is back", did == "~series:6:1:1 ~series:6:1:2 ~series:6:2:1");
rows = Sent(noFilms, two);
Pass(rows, noFilms, [E(2, 5, 1, 1), E(3, 5, 2, 1)], writes: 0);
(did, _) = Pass(rows, noFilms, [E(2, 5, 1, 1), E(3, 5, 2, 1)]);
Check("interrupted before a set-aside program was deleted: it still is", did == "~series:5:1:1 -gone:id-series:5:1:1" && rows.Count == 2);

// A POST that was never confirmed, then the movie gains its id: found by its address, then moved.
var unconfirmed = Sent(noId, []);
var tunarr6 = new FakeTunarr();
tunarr6.Streams["made"] = unconfirmed["movie:tt9"].Sent!.StreamUrl;
tunarr6.Streams["id-movie:20"] = unconfirmed["movie:20"].Sent!.StreamUrl;
unconfirmed["movie:tt9"] = unconfirmed["movie:tt9"] with { ProgramId = "", Hash = null };
var (rows6, _) = await Interrupted(unconfirmed, tunarr6, gained);
Check("unconfirmed and then given an id: adopted and moved, not made twice", Ids(rows6) == "movie:20=id-movie:20 movie:77=made" && tunarr6.Streams.Count == 2);

// ---- a dated episode with a new stream id while TMDb fails ----
List<TunarrEpisode> daily = [E(1, 5, 51, 60, "2026-12-28"), E(2, 5, 51, 61, "2026-12-29")];
// As the catalog has it then: numbered by its date, no runtime.
TunarrEpisode Undated(int id, string aired) => E(id, 5, 2026, int.Parse(aired[5..].Replace("-", "")), aired, known: false);
rows = Sent(noFilms, daily);
(did, _) = Pass(rows, noFilms, [Undated(91, "2026-12-28"), daily[1]]);
Check("dated, new stream, season lookup failing: updated in place", did == "~series:5:51:60"
  && rows["series:5:51:60"] is { ProgramId: "id-series:5:51:60", Sent.Title: "Show 5 S51E60 - Name 1" } && rows["series:5:51:60"].Sent!.StreamUrl.EndsWith("/91.mkv"));
rows = Sent(noFilms, daily);
(did, _) = Pass(rows, noFilms, [NoShow(Undated(91, "2026-12-28"), 0, last: 5), NoShow(Undated(92, "2026-12-29"), 0, last: 5)]);
Check("dated, new streams, show lookup failing: updated in place", did == "~series:5:51:60 ~series:5:51:61"
  && Ids(rows) == "series:5:51:60=id-series:5:51:60 series:5:51:61=id-series:5:51:61");
rows = Sent(noFilms, daily);
(did, _) = Pass(rows, noFilms, [E(91, 5, 51, 62, "2026-12-28"), daily[1]]);
Check("dated, new stream and new number in one pass: found by its air date", did == "~series:5:51:62" && rows["series:5:51:62"].ProgramId == "id-series:5:51:60");
rows = Sent(noFilms, daily);
(did, _) = Pass(rows, noFilms, [Undated(91, "2026-12-30"), daily[1]]);
Check("another air date is another episode", did.Contains("-series:5:51:60") && !did.Contains("~series:5:51:60"));

// ---- TMDb moves an air date: the number goes to another file, and both files stay ----
// 12-27 is listed as episode 60; 12-28 is not listed, so it is numbered by its date.
TunarrEpisode Unlisted(int id, string aired) => Undated(id, aired) with { Runtime = null };
List<TunarrEpisode> before1227 = [E(1, 5, 51, 60, "2026-12-27"), Unlisted(2, "2026-12-28")];
List<TunarrEpisode> corrected = [Unlisted(1, "2026-12-27"), E(2, 5, 51, 60, "2026-12-28")];
const string Exchanged = "series:5:2026:1227=id-series:5:51:60 series:5:51:60=id-series:5:2026:1228";
Dictionary<string, StoredProgram> First() => Sent(noFilms, [before1227[0], before1227[1] with { Runtime = 30 }]);
bool OwnTitle(Dictionary<string, StoredProgram> r) => r.GetValueOrDefault("series:5:2026:1227")?.Sent is { Title: "Show 5 S2026E1227 - Name 1", DurationMs: 30 * 60_000 };
rows = First();
(did, _) = Pass(rows, noFilms, corrected);
Check("an episode TMDb stops listing is not put on a number another file now holds", did == "~series:5:2026:1227 ~series:5:51:60"
  && Ids(rows) == Exchanged && rows["series:5:2026:1227"].Sent!.StreamUrl.EndsWith("/1.mkv") && rows["series:5:51:60"].Sent!.StreamUrl.EndsWith("/2.mkv"));
Check("and it no longer carries that number's title", OwnTitle(rows));
Check("and the next run changes nothing", Pass(rows, noFilms, corrected).Programs == "");
(did, _) = Pass(rows, noFilms, before1227);
Check("the correction reversed: the two exchange back", Ids(rows) == "series:5:2026:1228=id-series:5:2026:1228 series:5:51:60=id-series:5:51:60");
rows = First();
Pass(rows, noFilms, corrected, writes: 0);
Pass(rows, noFilms, corrected);
Check("interrupted before the updates: the title still follows", Ids(rows) == Exchanged && OwnTitle(rows));
rows = First();
(did, _) = Pass(rows, noFilms, [corrected[1]]);
Check("the same correction with the other file gone: the old program goes", did == "~series:5:51:60 -gone:id-series:5:51:60"
  && Ids(rows) == "series:5:51:60=id-series:5:2026:1228");
rows = First();
(did, _) = Pass(rows, noFilms, [Unlisted(1, "2026-12-27"), Unlisted(2, "2026-12-28")]);
Check("the same correction during a failed season lookup: nothing changes", did == ""
  && Ids(rows) == "series:5:2026:1228=id-series:5:2026:1228 series:5:51:60=id-series:5:51:60");
rows = First();
(did, _) = Pass(rows, noFilms, [corrected[0] with { EpisodeId = 91 }, corrected[1]]);
Check("the same correction with a new stream id for the unlisted file: found by its air date", Ids(rows) == Exchanged
  && rows.GetValueOrDefault("series:5:2026:1227")?.Sent!.StreamUrl.EndsWith("/91.mkv") == true);

// ---- exclusions and the hold-back guard ----
string Strm(string folder, string name) => $"{folder}/{name} - 1080p.strm";
var folders = Enumerable.Range(1, 10).Select(i => $"movies/Film {i} (2000) [tmdbid-{i}]").ToList();
LibraryPlan Plan(IEnumerable<string> kept, Exclusions x) => new(
  kept.ToDictionary(f => Strm(f, "Film"), f => new PlannedFile("movie:" + f, "http://provider.test/1\n")), new HashSet<string>(), [],
  new PlanStats(0, 0, 0, 0, 0, 0, 0, 0, 0, 0)) { Excluded = x };
void Reset()
{
  if (Directory.Exists(Path.Combine(work, "movies"))) Directory.Delete(Path.Combine(work, "movies"), true);
  foreach (var f in folders)
  {
    Directory.CreateDirectory(Path.Combine(work, f));
    File.WriteAllText(Path.Combine(work, Strm(f, "Film")), "http://provider.test/1\n");
  }
}
WriteResult Apply(LibraryPlan plan) => LibraryWriter.Apply(cfg, plan, new Dictionary<string, StoredFile>(),
  new Dictionary<string, int> { ["movies"] = plan.Files.Count, ["series"] = 0 }, NullLogger.Instance);
int Left() => Directory.GetDirectories(Path.Combine(work, "movies")).Length;

Reset();
var held = Apply(Plan(folders.Take(5), Exclusions.None));
Check("a mass delete is still held back", held.Deleted == 0 && held.DeletesHeldBack.Count == 1 && Left() == 10);
Reset();
var asked = Apply(Plan(folders.Take(5), new Exclusions(new HashSet<int> { 6, 7, 8, 9, 10 }, new HashSet<int>())));
Check("excluding half the movies deletes them", asked.Deleted == 5 && asked.DeletesHeldBack.Count == 0 && Left() == 5);
Reset();
var mixed = Apply(Plan(folders.Take(5), new Exclusions(new HashSet<int> { 10 }, new HashSet<int>())));
Check("with both, only the excluded one goes", mixed.Deleted == 1 && mixed.DeletesHeldBack.Count == 1 && Left() == 9);
Reset();
var empty = Apply(Plan([], new Exclusions(new HashSet<int> { 1 }, new HashSet<int>())));
Check("with no movies in the lists, only the excluded one goes", empty.Deleted == 1 && Left() == 9);
Reset();
var truncated = Apply(Plan(folders.Take(9), Exclusions.None) with { ExcludedFolders = new HashSet<string> { folders[9] } });
Check("a folder known only from the plan is deleted too", truncated.Deleted == 1 && Left() == 9);

// ---- the planner ----
var movie = new MovieItem(1, "p1", "Film", 2000, null, 77, IdSource.Provider, null, "1080p", "web", "Film", "http://provider.test/1.mkv", "mkv", 1, "")
{ Files = [new MediaFile(1, "p1", "http://provider.test/1.mkv", "mkv", "1080p", "web")] };
var meta = new MovieMeta(77, null, "Film", null, "2000-01-01", null, null, null, [], 0, 100, "", "", "", "", "");
var lib = new LibrarySnapshot(DateTimeOffset.UtcNow, [movie], FrozenDictionary<int, MovieItem>.Empty, [], FrozenDictionary<int, SeriesItem>.Empty,
  FrozenDictionary<int, EpisodeItem>.Empty, FrozenDictionary<int, string>.Empty, [], null!);
var view = new CatalogView(lib, new Dictionary<int, MovieMeta> { [1] = meta }, new Dictionary<int, SeriesMeta>(),
  new Dictionary<int, IReadOnlyList<ResolvedEpisode>?>(), _ => false, _ => false);
var planned = LibraryPlanner.Plan(cfg, view, new Dictionary<string, string>(), excluded: new Exclusions(new HashSet<int> { 77 }, new HashSet<int>()));
Check("the planner drops an excluded movie and says which folder", planned.Files.Count == 0 && planned.Stats.MoviesExcluded == 1
  && planned.ExcludedMovieIds.Contains(1) && planned.ExcludedFolders.Contains("movies/Film (2000) [tmdbid-77]"));
Check("and plans it again once the row is gone", LibraryPlanner.Plan(cfg, view, new Dictionary<string, string>()).Files.Count == 2);

Directory.Delete(work, true);
Console.WriteLine(failures == 0 ? "all passed" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;

/// <summary>Tunarr's remote programs, as far as recovery reads them: id to address, listed in pages.</summary>
sealed class FakeTunarr
{
  public const int PageSize = 3;
  public Dictionary<string, string> Streams { get; } = [];
  public Task<TunarrPage> PageAsync(int page) => Task.FromResult(new TunarrPage(Streams.Count,
    Streams.Skip((page - 1) * PageSize).Take(PageSize).Select(s => new TunarrRemote(s.Key, s.Value)).ToList()));
}
