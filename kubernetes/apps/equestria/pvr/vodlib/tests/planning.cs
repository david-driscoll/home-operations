// Tests of vodlib's pure planning: what Tunarr should hold, what to change there, and what an
// exclusion does to the library. No network and no database. Run with ./run.sh.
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
var stored = content.Programs.Values.ToDictionary(p => p.Key, p => new StoredProgram("id-" + p.Key, p.Hash));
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
