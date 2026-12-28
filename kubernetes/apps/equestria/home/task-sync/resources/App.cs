#!/usr/bin/env -S dotnet run
// task-sync: puts every active Donetick task on the calendar as a task event
// and rolls it through the day. Design: docs/plans/task-reminders.md and
// docs/adr/0008-tasks-in-donetick-phone-via-nextcloud-list.md. Terms (task,
// active, current, timed, task event, window, roll) are in GLOSSARY.md.
//
// ONE WAY, for now (build step 3): Donetick -> task events. It reads Donetick,
// never writes to it, and it does not touch the Reminders lists yet.
//
// Every tick (TICK_SECONDS, a minute by default):
//
//   1. read the active tasks from Donetick (open, with a due date)
//   2. ask Home Assistant whether today is a workday
//   3. work out where each task's event belongs right now (Rules.Place)
//   4. make the task events calendar match: PUT what changed, DELETE what is
//      no longer wanted
//
// NOTHING IS STORED HERE. An event's file name carries the task id
// (task-<id>.ics) and an X-TASK-SYNC-HASH property carries what was written,
// so a restart just reads the calendar back and carries on.
//
// WHAT IT MAY TOUCH: only files named task-<digits>.ics inside its own
// calendar (CALENDAR_URI). Anything else in that calendar, and every other
// calendar, is left alone.
//
// IF A READ FAILS the tick stops before step 4. A Donetick outage must never
// look like "no tasks" and wipe the calendar. If Home Assistant cannot be
// reached the day is taken as a plain Monday-to-Friday workday.
//
// THE RULES ARE TESTED IN THIS FILE: `dotnet run App.cs -- --self-test`. The
// same checks run at every start, and the process refuses to start if one
// fails rather than write events to the wrong times.
#:sdk Microsoft.NET.Sdk.Web
// File-based apps default to AOT, which turns reflection JSON off; the
// anonymous /status object needs it. Same pair as media/leaving-soon.
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:property PublishAot=false

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var selfTest = SelfTest.Run();
foreach (var line in selfTest.Failures) Console.Error.WriteLine($"self-test FAILED: {line}");
Console.WriteLine($"self-test: {selfTest.Passed} passed, {selfTest.Failures.Count} failed");
if (args.Contains("--self-test")) return selfTest.Failures.Count == 0 ? 0 : 1;
if (selfTest.Failures.Count > 0) return 1;

var builder = WebApplication.CreateBuilder(args);
// The kubelet probes /healthz every 10 s and ASP.NET Core logs ten lines
// per request at Information: about sixty lines a minute of nothing.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
var config = AppConfig.FromEnvironment();
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<Status>();
builder.Services.AddSingleton<Donetick>();
builder.Services.AddSingleton<HomeAssistant>();
builder.Services.AddSingleton<TaskCalendar>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

// Liveness only: a failing backend is not fixed by restarting this pod.
app.MapGet("/healthz", () => Results.Text("ok"));

// What the last tick did. Task names appear here, which is why
// ../ciliumnetworkpolicy.yaml admits nothing but the kubelet.
app.MapGet("/status", (Status status) => Results.Json(status.Snapshot()));

app.Run();
return 0;

// ---------------------------------------------------------------------------
// The rules. Pure functions of wall-clock time, so they can be tested without
// a clock, a time zone or a network.
// ---------------------------------------------------------------------------

/// <summary>Where a task event sits, in local wall-clock time, and whether it alerts.</summary>
record Placement(DateTime Start, bool Alarm);

static class Rules
{
  public static readonly TimeSpan Slot = TimeSpan.FromMinutes(30);
  public static readonly TimeSpan MorningStart = new(7, 0, 0);
  public static readonly TimeSpan WorkStart = new(8, 30, 0);
  public static readonly TimeSpan WorkEnd = new(17, 30, 0);
  public static readonly TimeSpan NightStart = new(22, 0, 0);

  /// <summary>
  /// Donetick has no date-only due dates: its own UI stores "due that day" as
  /// 23:59:59 local. Anything else was given an exact time.
  /// </summary>
  public static bool IsTimed(DateTime due) => due.TimeOfDay < new TimeSpan(23, 59, 0);

  /// <summary>
  /// Where the task event for one active task belongs at <paramref name="now"/>.
  /// All three times are local wall-clock. <paramref name="changed"/> is when
  /// the task was last edited: a task that only appeared after a window opened
  /// joins it without an alert.
  /// </summary>
  public static Placement Place(DateTime now, DateTime due, DateTime changed, bool workday)
  {
    if (IsTimed(due))
    {
      // A timed task sits at its own time, silent: Reminders alerts for it.
      // It keeps that place until its half hour is over, then rolls.
      if (now < due + Slot) return new(due, false);
    }
    else if (due.Date > now.Date)
    {
      // Not current yet: shown ahead of time when its day's first window opens.
      return new(due.Date + MorningStart, true);
    }

    var current = Current(now, workday);
    return current with { Alarm = current.Alarm && changed <= current.Start };
  }

  /// <summary>Where a current task (due today or earlier) is put in front of the owner.</summary>
  static Placement Current(DateTime now, bool workday)
  {
    var day = now.Date;
    var time = now.TimeOfDay;

    if (time < MorningStart) return new(day + MorningStart, true);
    if (time >= NightStart) return new(day.AddDays(1) + MorningStart, true);

    // Work hours: held back to the evening window, placed there hours ahead so
    // the phone has time to fetch the event and schedule the alert itself.
    if (workday && time >= WorkStart && time < WorkEnd) return new(day + WorkEnd, true);

    // Inside a window: follow the clock, one half hour at a time. Only the
    // window's first slot alerts.
    var slot = TimeSpan.FromTicks(time.Ticks / Slot.Ticks * Slot.Ticks);
    var windowStart = workday && time >= WorkEnd ? WorkEnd : MorningStart;
    return new(day + slot, slot == windowStart);
  }
}

// ---------------------------------------------------------------------------
// Task events as iCalendar text
// ---------------------------------------------------------------------------

/// <summary>One active task as Donetick reports it.</summary>
record TaskItem(int Id, string Name, string? Description, DateTimeOffset Due, DateTimeOffset Changed);

/// <summary>A task event ready to be written. Times are UTC.</summary>
record TaskEvent(int TaskId, string Summary, string Description, string Url, DateTime StartUtc, bool Alarm)
{
  public string FileName => $"task-{TaskId}.ics";

  /// <summary>Everything that matters about the event. DTSTAMP is left out so an unchanged event is never rewritten.</summary>
  public string Hash
  {
    get
    {
      var parts = string.Join('\u001f', StartUtc.ToString("O", CultureInfo.InvariantCulture), Alarm ? "1" : "0", Summary, Description, Url);
      return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(parts)))[..16];
    }
  }
}

static class Ics
{
  public const string HashProperty = "X-TASK-SYNC-HASH";

  public static string Render(TaskEvent e, DateTime stampUtc)
  {
    var lines = new List<string>
    {
      "BEGIN:VCALENDAR",
      "VERSION:2.0",
      "PRODID:-//home-operations//task-sync//EN",
      "CALSCALE:GREGORIAN",
      "BEGIN:VEVENT",
      $"UID:task-{e.TaskId}@task-sync",
      $"DTSTAMP:{Stamp(stampUtc)}",
      $"DTSTART:{Stamp(e.StartUtc)}",
      $"DTEND:{Stamp(e.StartUtc + Rules.Slot)}",
      $"SUMMARY:{Escape(e.Summary)}",
      $"DESCRIPTION:{Escape(e.Description)}",
      $"URL:{e.Url}",
      // A task is not an appointment: it must not make the owner look busy.
      "TRANSP:TRANSPARENT",
      $"{HashProperty}:{e.Hash}",
    };
    if (e.Alarm)
    {
      lines.AddRange([
        "BEGIN:VALARM",
        "ACTION:DISPLAY",
        $"DESCRIPTION:{Escape(e.Summary)}",
        "TRIGGER:PT0S",
        "END:VALARM",
      ]);
    }
    lines.AddRange(["END:VEVENT", "END:VCALENDAR"]);
    return string.Concat(lines.Select(l => Fold(l) + "\r\n"));
  }

  static string Stamp(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

  public static string Escape(string text) => text
    .Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,")
    .Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\\n");

  /// <summary>RFC 5545 line folding: at most 75 octets a line, never inside a UTF-8 sequence.</summary>
  public static string Fold(string line)
  {
    var result = new StringBuilder();
    var octets = 0;
    foreach (var rune in line.EnumerateRunes())
    {
      var size = rune.Utf8SequenceLength;
      if (octets + size > 75)
      {
        result.Append("\r\n ");
        octets = 1;
      }
      result.Append(rune);
      octets += size;
    }
    return result.ToString();
  }

  /// <summary>The hash a previously written event carries, or null if it has none.</summary>
  public static string? ReadHash(string calendarData)
  {
    var unfolded = calendarData.Replace("\r\n ", "").Replace("\r\n\t", "").Replace("\n ", "").Replace("\n\t", "");
    foreach (var line in unfolded.Split('\n'))
    {
      if (line.StartsWith(HashProperty + ":", StringComparison.OrdinalIgnoreCase))
        return line[(HashProperty.Length + 1)..].Trim();
    }
    return null;
  }
}

static partial class PlainText
{
  [GeneratedRegex("<br\\s*/?>|</p>|</div>|</li>", RegexOptions.IgnoreCase)]
  private static partial Regex LineBreaks();

  [GeneratedRegex("<[^>]+>")]
  private static partial Regex Tags();

  [GeneratedRegex("\n{3,}")]
  private static partial Regex BlankRuns();

  /// <summary>Donetick's description is rich text. A calendar note is not.</summary>
  public static string Of(string? html)
  {
    if (string.IsNullOrWhiteSpace(html)) return "";
    var text = LineBreaks().Replace(html, "\n");
    text = WebUtility.HtmlDecode(Tags().Replace(text, ""));
    return BlankRuns().Replace(text.Replace("\r", ""), "\n\n").Trim();
  }
}

// ---------------------------------------------------------------------------
// Configuration and status
// ---------------------------------------------------------------------------

record AppConfig(
  string DonetickUrl, string DonetickToken, string DonetickPublicUrl,
  string NextcloudUrl, string? NextcloudHost, string NextcloudUsername, string NextcloudPassword,
  string CalendarUri, string CalendarName,
  string HomeAssistantUrl, string HomeAssistantToken, string WorkdayEntity, string[] DayOffEntities,
  TimeZoneInfo TimeZone, TimeSpan Tick, bool DryRun)
{
  public static AppConfig FromEnvironment()
  {
    static string? Optional(string name)
    {
      var value = Environment.GetEnvironmentVariable(name);
      return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
    static string Required(string name) =>
      Optional(name) ?? throw new InvalidOperationException($"{name} is not set");

    return new AppConfig(
      DonetickUrl: Required("DONETICK_URL").TrimEnd('/'),
      DonetickToken: Required("DONETICK_TOKEN"),
      DonetickPublicUrl: Required("DONETICK_PUBLIC_URL").TrimEnd('/'),
      NextcloudUrl: Required("NEXTCLOUD_URL").TrimEnd('/'),
      NextcloudHost: Optional("NEXTCLOUD_HOST"),
      NextcloudUsername: Required("NEXTCLOUD_USERNAME"),
      NextcloudPassword: Required("NEXTCLOUD_PASSWORD"),
      CalendarUri: Optional("CALENDAR_URI") ?? "task-events",
      CalendarName: Optional("CALENDAR_NAME") ?? "Task Events",
      HomeAssistantUrl: Required("HOMEASSISTANT_URL").TrimEnd('/'),
      HomeAssistantToken: Required("HOMEASSISTANT_TOKEN"),
      WorkdayEntity: Optional("WORKDAY_ENTITY") ?? "binary_sensor.workday_sensor",
      DayOffEntities: (Optional("DAY_OFF_ENTITIES") ?? "input_boolean.day_off")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
      TimeZone: TimeZoneInfo.FindSystemTimeZoneById(Required("TZ")),
      Tick: TimeSpan.FromSeconds(int.Parse(Optional("TICK_SECONDS") ?? "60", CultureInfo.InvariantCulture)),
      DryRun: string.Equals(Optional("DRY_RUN"), "true", StringComparison.OrdinalIgnoreCase));
  }
}

sealed class Status
{
  readonly Lock gate = new();
  DateTimeOffset? lastOk;
  DateTimeOffset? lastFailure;
  string? lastError;
  object? lastTick;

  public void Ok(object tick)
  {
    lock (gate) { lastOk = DateTimeOffset.UtcNow; lastTick = tick; }
  }

  public void Failed(string error)
  {
    lock (gate) { lastFailure = DateTimeOffset.UtcNow; lastError = error; }
  }

  public object Snapshot()
  {
    lock (gate) { return new { lastOk, lastFailure, lastError, lastTick }; }
  }
}

// ---------------------------------------------------------------------------
// Donetick: read only
// ---------------------------------------------------------------------------

sealed class Donetick(AppConfig config)
{
  readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

  /// <summary>Open tasks that have a due date. Throws on anything but a clean answer.</summary>
  public async Task<List<TaskItem>> ActiveTasks(CancellationToken ct)
  {
    using var request = new HttpRequestMessage(HttpMethod.Get, $"{config.DonetickUrl}/api/v1/chores/");
    // Donetick's header for API tokens. The token needs chores:read and no more for this.
    request.Headers.Add("secretkey", config.DonetickToken);
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode != HttpStatusCode.OK)
      throw new InvalidOperationException($"Donetick answered {(int)response.StatusCode} to the task list");

    var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
    var list = body?["res"] as JsonArray
      ?? throw new InvalidOperationException("Donetick's task list has no `res` array");

    var tasks = new List<TaskItem>();
    foreach (var chore in list)
    {
      if (chore is null) continue;
      if (chore["isActive"]?.GetValue<bool>() != true) continue;
      var due = chore["nextDueDate"]?.GetValue<string>();
      if (string.IsNullOrEmpty(due)) continue; // a backlog task: never on the calendar

      var dueAt = DateTimeOffset.Parse(due, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
      var changed = chore["updatedAt"]?.GetValue<string>() is { Length: > 0 } updated
        ? DateTimeOffset.Parse(updated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
        : DateTimeOffset.MinValue;
      tasks.Add(new TaskItem(
        chore["id"]!.GetValue<int>(),
        chore["name"]?.GetValue<string>() ?? "(unnamed task)",
        chore["description"]?.GetValue<string>(),
        dueAt, changed));
    }
    return tasks;
  }
}

// ---------------------------------------------------------------------------
// Home Assistant: is today a workday?
// ---------------------------------------------------------------------------

sealed class HomeAssistant(AppConfig config, ILogger<HomeAssistant> logger)
{
  readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };

  /// <summary>
  /// True on a workday: the workday sensor says so and no day-off switch is on.
  /// If Home Assistant cannot answer, a plain Monday to Friday is assumed.
  /// </summary>
  public async Task<(bool Workday, string Source)> IsWorkday(DateTime nowLocal, CancellationToken ct)
  {
    try
    {
      var sensor = await State(config.WorkdayEntity, ct);
      if (sensor is not ("on" or "off"))
        throw new InvalidOperationException($"{config.WorkdayEntity} is `{sensor}`");
      if (sensor == "off") return (false, "home-assistant");

      foreach (var entity in config.DayOffEntities)
      {
        if (await State(entity, ct) == "on") return (false, $"home-assistant ({entity})");
      }
      return (true, "home-assistant");
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogWarning("Home Assistant did not answer ({Reason}); assuming plain Monday to Friday", e.Message);
      var weekday = nowLocal.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
      return (weekday, "fallback (Monday to Friday)");
    }
  }

  async Task<string?> State(string entity, CancellationToken ct)
  {
    using var request = new HttpRequestMessage(HttpMethod.Get, $"{config.HomeAssistantUrl}/api/states/{entity}");
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.HomeAssistantToken);
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode != HttpStatusCode.OK)
      throw new InvalidOperationException($"{entity} answered {(int)response.StatusCode}");
    return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["state"]?.GetValue<string>();
  }
}

// ---------------------------------------------------------------------------
// The task events calendar, over CalDAV
// ---------------------------------------------------------------------------

sealed partial class TaskCalendar(AppConfig config, ILogger<TaskCalendar> logger)
{
  static readonly XNamespace Dav = "DAV:";
  static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";

  readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
  bool exists;

  [GeneratedRegex(@"^task-(\d+)\.ics$")]
  private static partial Regex ManagedFile();

  string CollectionPath => $"/remote.php/dav/calendars/{Uri.EscapeDataString(config.NextcloudUsername)}/{config.CalendarUri}/";

  HttpRequestMessage Request(string method, string path, string? body = null, string contentType = "application/xml")
  {
    var request = new HttpRequestMessage(new HttpMethod(method), config.NextcloudUrl + path);
    var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{config.NextcloudUsername}:{config.NextcloudPassword}"));
    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    // In the cluster the Service name is not a trusted domain; Nextcloud only
    // answers to its own hostname.
    if (config.NextcloudHost is not null) request.Headers.Host = config.NextcloudHost;
    if (body is not null)
    {
      request.Content = new StringContent(body, Encoding.UTF8);
      request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse($"{contentType}; charset=utf-8");
    }
    return request;
  }

  /// <summary>Makes the calendar on first use. In a dry run a missing calendar is only reported.</summary>
  public async Task<bool> Ensure(CancellationToken ct)
  {
    if (exists) return true;

    using var probe = Request("PROPFIND", CollectionPath,
      """<d:propfind xmlns:d="DAV:"><d:prop><d:displayname/></d:prop></d:propfind>""");
    probe.Headers.Add("Depth", "0");
    using var probed = await http.SendAsync(probe, ct);
    if (probed.StatusCode == HttpStatusCode.MultiStatus) return exists = true;
    if (probed.StatusCode != HttpStatusCode.NotFound)
      throw new InvalidOperationException($"Nextcloud answered {(int)probed.StatusCode} when asked for the task events calendar");

    if (config.DryRun)
    {
      logger.LogInformation("dry run: would create calendar {Uri} ({Name})", config.CalendarUri, config.CalendarName);
      return false;
    }

    var body = new XDocument(new XElement(CalDav + "mkcalendar",
      new XAttribute(XNamespace.Xmlns + "d", Dav), new XAttribute(XNamespace.Xmlns + "c", CalDav),
      new XElement(Dav + "set", new XElement(Dav + "prop",
        new XElement(Dav + "displayname", config.CalendarName),
        new XElement(CalDav + "supported-calendar-component-set",
          new XElement(CalDav + "comp", new XAttribute("name", "VEVENT"))))))).ToString();
    using var create = Request("MKCALENDAR", CollectionPath, body);
    using var created = await http.SendAsync(create, ct);
    if (created.StatusCode != HttpStatusCode.Created)
      throw new InvalidOperationException($"Nextcloud answered {(int)created.StatusCode} to creating the task events calendar");
    logger.LogInformation("created calendar {Uri} ({Name})", config.CalendarUri, config.CalendarName);
    return exists = true;
  }

  /// <summary>Every task event already in the calendar: task id to the hash it was written with.</summary>
  public async Task<Dictionary<int, string?>> List(CancellationToken ct)
  {
    using var request = Request("REPORT", CollectionPath,
      """
      <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
        <d:prop><d:getetag/><c:calendar-data/></d:prop>
        <c:filter><c:comp-filter name="VCALENDAR"><c:comp-filter name="VEVENT"/></c:comp-filter></c:filter>
      </c:calendar-query>
      """);
    request.Headers.Add("Depth", "1");
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode == HttpStatusCode.NotFound) exists = false;
    if (response.StatusCode != HttpStatusCode.MultiStatus)
      throw new InvalidOperationException($"Nextcloud answered {(int)response.StatusCode} to listing task events");

    var found = new Dictionary<int, string?>();
    var document = XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    foreach (var item in document.Descendants(Dav + "response"))
    {
      var href = Uri.UnescapeDataString(item.Element(Dav + "href")?.Value ?? "");
      var match = ManagedFile().Match(href[(href.LastIndexOf('/') + 1)..]);
      if (!match.Success) continue; // not ours: someone put it here by hand
      var data = item.Descendants(CalDav + "calendar-data").FirstOrDefault()?.Value ?? "";
      found[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)] = Ics.ReadHash(data);
    }
    return found;
  }

  public async Task Put(TaskEvent e, CancellationToken ct)
  {
    using var request = Request("PUT", CollectionPath + e.FileName, Ics.Render(e, DateTime.UtcNow), "text/calendar");
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.NoContent))
      throw new InvalidOperationException($"Nextcloud answered {(int)response.StatusCode} to writing {e.FileName}");
  }

  public async Task Delete(int taskId, CancellationToken ct)
  {
    using var request = Request("DELETE", $"{CollectionPath}task-{taskId}.ics");
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotFound))
      throw new InvalidOperationException($"Nextcloud answered {(int)response.StatusCode} to deleting task-{taskId}.ics");
  }
}

// ---------------------------------------------------------------------------
// The loop
// ---------------------------------------------------------------------------

sealed class Reconciler(
  AppConfig config, Donetick donetick, HomeAssistant homeAssistant, TaskCalendar calendar,
  Status status, ILogger<Reconciler> logger) : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    logger.LogInformation("task-sync started: tick {Tick}s, zone {Zone}, calendar {Calendar}{DryRun}",
      config.Tick.TotalSeconds, config.TimeZone.Id, config.CalendarUri, config.DryRun ? ", DRY RUN" : "");

    using var timer = new PeriodicTimer(config.Tick);
    do
    {
      try
      {
        await Tick(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception e)
      {
        // Nothing was written this tick. The next one starts from scratch.
        status.Failed(e.Message);
        logger.LogError("tick failed: {Reason}", e.Message);
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }

  async Task Tick(CancellationToken ct)
  {
    var nowUtc = DateTimeOffset.UtcNow;
    var now = TimeZoneInfo.ConvertTime(nowUtc, config.TimeZone).DateTime;

    // Both reads come before any write. If either throws, the calendar is left as it is.
    var tasks = await donetick.ActiveTasks(ct);
    var (workday, source) = await homeAssistant.IsWorkday(now, ct);

    var wanted = new Dictionary<int, TaskEvent>();
    foreach (var task in tasks)
    {
      var due = TimeZoneInfo.ConvertTime(task.Due, config.TimeZone).DateTime;
      var changed = task.Changed == DateTimeOffset.MinValue
        ? DateTime.MinValue
        : TimeZoneInfo.ConvertTime(task.Changed, config.TimeZone).DateTime;
      var placement = Rules.Place(now, due, changed, workday);

      var url = $"{config.DonetickPublicUrl}/chores/{task.Id}";
      var notes = PlainText.Of(task.Description);
      var description = notes.Length == 0 ? $"Open in Donetick: {url}" : $"{notes}\n\nOpen in Donetick: {url}";
      wanted[task.Id] = new TaskEvent(task.Id, task.Name, description, url, ToUtc(placement.Start), placement.Alarm);
    }

    var written = 0;
    var removed = 0;
    if (await calendar.Ensure(ct))
    {
      var present = await calendar.List(ct);
      foreach (var (id, e) in wanted)
      {
        if (present.TryGetValue(id, out var hash) && hash == e.Hash) continue;
        written++;
        logger.LogInformation("{Verb} task {Id} \"{Name}\" at {Start:yyyy-MM-dd HH:mm} local{Alarm}",
          config.DryRun ? "would place" : "placing", id, e.Summary,
          TimeZoneInfo.ConvertTimeFromUtc(e.StartUtc, config.TimeZone), e.Alarm ? ", with alert" : "");
        if (!config.DryRun) await calendar.Put(e, ct);
      }
      foreach (var id in present.Keys.Where(id => !wanted.ContainsKey(id)))
      {
        removed++;
        logger.LogInformation("{Verb} the event of task {Id}: done, undated or gone",
          config.DryRun ? "would remove" : "removing", id);
        if (!config.DryRun) await calendar.Delete(id, ct);
      }
    }
    else
    {
      foreach (var e in wanted.Values)
        logger.LogInformation("would place task {Id} \"{Name}\" at {Start:yyyy-MM-dd HH:mm} local{Alarm}",
          e.TaskId, e.Summary, TimeZoneInfo.ConvertTimeFromUtc(e.StartUtc, config.TimeZone), e.Alarm ? ", with alert" : "");
    }

    status.Ok(new { at = nowUtc, local = now, workday, workdaySource = source, activeTasks = tasks.Count, written, removed, dryRun = config.DryRun });
  }

  DateTime ToUtc(DateTime local)
  {
    // 02:00-03:00 on the spring-forward night does not exist. No window is
    // there, but a rolled timed task could in theory be asked for it.
    if (config.TimeZone.IsInvalidTime(local)) local = local.AddHours(1);
    return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), config.TimeZone);
  }
}

// ---------------------------------------------------------------------------
// Self-test: the rules and the iCalendar text, checked at every start
// ---------------------------------------------------------------------------

static class SelfTest
{
  public record Result(int Passed, List<string> Failures);

  public static Result Run()
  {
    var passed = 0;
    var failures = new List<string>();

    void Check(string name, bool ok, string detail = "")
    {
      if (ok) passed++;
      else failures.Add(detail.Length == 0 ? name : $"{name}: {detail}");
    }

    // Monday 2027-01-04 stands in for a workday, Saturday 2027-01-09 for any other day.
    static DateTime At(int day, int hour, int minute) => new(2027, 1, day, hour, minute, 0);
    var endOfDay = new TimeSpan(23, 59, 59);
    var longAgo = new DateTime(2026, 12, 1);

    void Places(string name, DateTime now, DateTime due, bool workday, DateTime start, bool alarm, DateTime? changed = null)
    {
      var got = Rules.Place(now, due, changed ?? longAgo, workday);
      Check(name, got == new Placement(start, alarm), $"expected {start:MM-dd HH:mm} alarm={alarm}, got {got.Start:MM-dd HH:mm} alarm={got.Alarm}");
    }

    var dueMonday = At(4, 0, 0) + endOfDay;

    // An untimed task due today, across a workday.
    Places("workday 06:00 waits for the morning window", At(4, 6, 0), dueMonday, true, At(4, 7, 0), true);
    Places("workday 07:00 opens the morning window with an alert", At(4, 7, 0), dueMonday, true, At(4, 7, 0), true);
    Places("workday 07:29 is still the first slot", At(4, 7, 29), dueMonday, true, At(4, 7, 0), true);
    Places("workday 07:40 follows the clock, silent", At(4, 7, 40), dueMonday, true, At(4, 7, 30), false);
    Places("workday 08:10 follows the clock, silent", At(4, 8, 10), dueMonday, true, At(4, 8, 0), false);
    Places("workday 08:30 is held to the evening", At(4, 8, 30), dueMonday, true, At(4, 17, 30), true);
    Places("workday noon is held to the evening", At(4, 12, 0), dueMonday, true, At(4, 17, 30), true);
    Places("workday 17:29 is still held", At(4, 17, 29), dueMonday, true, At(4, 17, 30), true);
    Places("workday 17:30 opens the evening window with an alert", At(4, 17, 30), dueMonday, true, At(4, 17, 30), true);
    Places("workday 17:59 is still the first evening slot", At(4, 17, 59), dueMonday, true, At(4, 17, 30), true);
    Places("workday 18:00 follows the clock, silent", At(4, 18, 0), dueMonday, true, At(4, 18, 0), false);
    Places("workday 21:45 is the last slot", At(4, 21, 45), dueMonday, true, At(4, 21, 30), false);
    Places("workday 22:00 rolls to tomorrow morning", At(4, 22, 0), dueMonday, true, At(5, 7, 0), true);
    Places("workday 23:59 has rolled to tomorrow morning", At(4, 23, 59), dueMonday, true, At(5, 7, 0), true);
    Places("after midnight it waits for that morning", At(5, 0, 30), dueMonday, true, At(5, 7, 0), true);

    // The same task on a day that is not a workday: one long window.
    var dueSaturday = At(9, 0, 0) + endOfDay;
    Places("other day 07:00 opens with an alert", At(9, 7, 0), dueSaturday, false, At(9, 7, 0), true);
    Places("other day 08:30 is not held back", At(9, 8, 30), dueSaturday, false, At(9, 8, 30), false);
    Places("other day 12:10 follows the clock", At(9, 12, 10), dueSaturday, false, At(9, 12, 0), false);
    Places("other day 17:30 is no window start", At(9, 17, 30), dueSaturday, false, At(9, 17, 30), false);
    Places("other day 22:00 rolls to tomorrow morning", At(9, 22, 0), dueSaturday, false, At(10, 7, 0), true);

    // Overdue behaves exactly like due today; the due date is never what moves.
    Places("overdue rolls like a task due today", At(4, 12, 0), At(1, 0, 0) + endOfDay, true, At(4, 17, 30), true);
    Places("overdue follows the clock in a window", At(9, 15, 20), At(1, 0, 0) + endOfDay, false, At(9, 15, 0), false);

    // A future untimed task is shown ahead of time on its own day.
    Places("future untimed sits at 07:00 on its day", At(4, 12, 0), At(6, 0, 0) + endOfDay, true, At(6, 7, 0), true);
    Places("future untimed ignores today's kind of day", At(9, 23, 0), At(11, 0, 0) + endOfDay, false, At(11, 7, 0), true);

    // Timed tasks keep their own time, silent, then roll.
    Places("timed task waits at its own time", At(4, 10, 0), At(4, 15, 0), true, At(4, 15, 0), false);
    Places("timed task in work hours is not held back", At(4, 15, 10), At(4, 15, 0), true, At(4, 15, 0), false);
    Places("timed task rolls once its half hour ends (workday)", At(4, 15, 30), At(4, 15, 0), true, At(4, 17, 30), true);
    Places("timed task rolls once its half hour ends (other day)", At(9, 15, 30), At(9, 15, 0), false, At(9, 15, 30), false);
    Places("timed task on a later day stays there", At(4, 10, 0), At(8, 9, 0), true, At(8, 9, 0), false);
    Places("late timed task keeps its slot past 22:00", At(4, 22, 10), At(4, 21, 45), true, At(4, 21, 45), false);
    Places("late timed task then rolls to the morning", At(4, 22, 20), At(4, 21, 45), true, At(5, 7, 0), true);
    Places("timed task from yesterday is simply current", At(4, 7, 40), At(3, 15, 0), true, At(4, 7, 30), false);

    // A task that appeared after its slot began does not alert in it.
    Places("new task inside the first slot is silent", At(4, 7, 12), dueMonday, true, At(4, 7, 0), false, changed: At(4, 7, 10));
    Places("new task in work hours alerts in the evening", At(4, 11, 1), dueMonday, true, At(4, 17, 30), true, changed: At(4, 11, 0));
    Places("task edited before the window still alerts", At(4, 7, 5), dueMonday, true, At(4, 7, 0), true, changed: At(4, 6, 0));

    Check("23:59:59 is a date, not a time", !Rules.IsTimed(dueMonday));
    Check("15:00 is a time", Rules.IsTimed(At(4, 15, 0)));

    // iCalendar text.
    var startUtc = new DateTime(2027, 1, 4, 22, 30, 0, DateTimeKind.Utc);
    var alerting = new TaskEvent(12, "Renew passport; bring photos, form", "Line one\nLine two", "https://example.invalid/chores/12", startUtc, true);
    var silent = alerting with { Alarm = false };
    var text = Ics.Render(alerting, startUtc);
    Check("event has the task's UID", text.Contains("UID:task-12@task-sync\r\n"));
    Check("event starts where it was placed", text.Contains("DTSTART:20270104T223000Z\r\n"));
    Check("event lasts one slot", text.Contains("DTEND:20270104T230000Z\r\n"));
    Check("summary is escaped", text.Contains("SUMMARY:Renew passport\\; bring photos\\, form\r\n"));
    Check("description keeps its line break", text.Contains("DESCRIPTION:Line one\\nLine two\r\n"));
    Check("alerting event has an alarm", text.Contains("BEGIN:VALARM\r\n") && text.Contains("TRIGGER:PT0S\r\n"));
    Check("silent event has no alarm", !Ics.Render(silent, startUtc).Contains("VALARM"));
    Check("hash survives a round trip", Ics.ReadHash(text) == alerting.Hash);
    Check("hash ignores the write time", Ics.ReadHash(Ics.Render(alerting, startUtc.AddHours(3))) == alerting.Hash);
    Check("hash sees a move", (alerting with { StartUtc = startUtc.AddMinutes(30) }).Hash != alerting.Hash);
    Check("hash sees the alarm", silent.Hash != alerting.Hash);
    Check("hash sees a rename", (alerting with { Summary = "Renew the passport" }).Hash != alerting.Hash);

    var folded = Ics.Fold("DESCRIPTION:" + string.Concat(Enumerable.Repeat("é", 100)));
    Check("long lines fold to 75 octets", folded.Split("\r\n").All(l => Encoding.UTF8.GetByteCount(l) <= 75));
    Check("folded lines continue with a space", folded.Split("\r\n").Skip(1).All(l => l.StartsWith(' ')));
    Check("folding loses nothing", folded.Replace("\r\n ", "") == "DESCRIPTION:" + string.Concat(Enumerable.Repeat("é", 100)));

    Check("rich text becomes plain", PlainText.Of("<p>Call &amp; confirm</p><p>Bring <b>ID</b></p>") == "Call & confirm\nBring ID");
    Check("no description stays empty", PlainText.Of(null) == "" && PlainText.Of("  ") == "");

    return new Result(passed, failures);
  }
}
