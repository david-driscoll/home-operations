#!/usr/bin/env -S dotnet run
// task-sync: keeps Donetick, the phone's Reminders list and the calendar in
// step. Design: docs/plans/task-reminders.md and
// docs/adr/0008-tasks-in-donetick-phone-via-nextcloud-list.md. Terms (task,
// active, backlog, timed, capture list, task event, window, roll) are in
// GLOSSARY.md.
//
// Donetick is the source of truth. Two things hang off it:
//
//   - TASK EVENTS, one way: every active task gets a calendar event that
//     rolls through the day's windows (build step 3).
//   - THE CAPTURE LIST, both ways (build step 4): the owner's Reminders list.
//     A reminder made on the phone becomes a Donetick task; every active task
//     that is not a house task has a reminder there; ticking, renaming,
//     re-dating or adding notes on either side reaches the other.
//     Off unless CAPTURE_LIST_URI is set.
//   - THE HOUSE LIST, both ways (build step 5): the shared House Tasks list.
//     Same rules, a different set of tasks: every task in the Donetick
//     project named by HOUSE_PROJECT, dated or not. A reminder added there
//     becomes a house task. Other people's phones read that list, so its
//     reminders alert only if HOUSE_LIST_ALERTS is on; otherwise a timed
//     house task alerts the owner from its task event instead. Off unless
//     HOUSE_LIST_URI is set.
//
// Every tick (TICK_SECONDS, a minute by default):
//
//   1. read the open tasks from Donetick
//   2. ask Home Assistant whether today is a workday
//   3. make each list and Donetick agree (Sync.Plan), reading the tasks
//      again whenever Donetick was changed
//   4. work out where each active task's event belongs right now (Rules.Place)
//   5. make the task events calendar match: PUT what changed, DELETE what is
//      no longer wanted
//
// NOTHING IS STORED HERE. The file name carries the task id (task-<id>.ics,
// in the calendar and in the capture list alike; a phone cannot rename a
// file) and an X-TASK-SYNC-HASH property carries what was written, so a
// restart just reads both back and carries on.
//
// WHO WINS when both sides changed (Sync.Plan):
//   - a reminder whose title, notes and date still match what was written
//     was not edited on the phone: Donetick's version goes out
//   - otherwise the later change wins, and Donetick wins a tie
//   - a tick completes the task only if the reminder shows the same due date
//     as the task and was changed after it, so a repeating task advances once
//   - deleting a reminder does nothing to the task: the reminder comes back
//
// WHAT IT MAY TOUCH:
//   - its own calendar (CALENDAR_URI): only files named task-<digits>.ics
//   - the capture list and the house list: its own task-<digits>.ics files,
//     and a reminder a phone made, once, to replace it with the task's
//     reminder after the task exists in Donetick. A reminder that is already
//     ticked, has no title, or was changed in the last two minutes is left
//     alone, and so is every calendar event on the shared calendar.
//   - Donetick: create a one-off task, complete a task, change a name, notes
//     or due date. It never deletes or archives a task and never touches a
//     repeat schedule.
//   Every other calendar and list is left alone.
//
// THE TASK LINK. With TASK_LINK_URL set, every link to a task points at this
// service's own GET /open/{id} instead of Donetick's web page. An iPhone gets
// a small page that opens the Donetick app; every other device is redirected
// to the web page. It returns no task data. Only /open/ is routed from
// outside the pod's namespace; /status and /healthz are not.
//
// IF A READ FAILS the tick stops before anything is written. An outage must
// never look like "no tasks" and wipe the calendar or a list. A failure in
// step 3 is logged; the other list and the task events still go out. If Home Assistant cannot
// be reached the day is taken as a plain Monday-to-Friday workday.
//
// THE RULES ARE TESTED IN THIS FILE: `dotnet run App.cs -- --self-test`. The
// same checks run at every start, and the process refuses to start if one
// fails rather than write to the wrong place.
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
builder.Services.AddSingleton<CalDav>();
builder.Services.AddSingleton<TaskCalendar>();
builder.Services.AddHostedService<Reconciler>();

var app = builder.Build();

// Liveness only: a failing backend is not fixed by restarting this pod.
app.MapGet("/healthz", () => Results.Text("ok"));

// What the last tick did. Task names appear here: the route in
// ../helmrelease.yaml matches /open/ only, so the gateway does not serve this.
app.MapGet("/status", (Status status) => Results.Json(status.Snapshot()));

// Where a task link lands (see THE TASK LINK above). No login: the answer
// holds nothing but the id that was asked for.
app.MapMethods($"{TaskLinks.OpenPath}{{id}}", [HttpMethods.Get, HttpMethods.Head], (string id, HttpContext http, AppConfig settings) =>
{
  if (!TaskLinks.TryParseId(id, out var taskId)) return Results.NotFound();

  var headers = http.Response.Headers;
  headers.CacheControl = "no-store";
  headers.Vary = "User-Agent";
  headers["Referrer-Policy"] = "no-referrer";
  headers.XContentTypeOptions = "nosniff";

  var web = TaskLinks.Web(settings.DonetickPublicUrl, taskId);
  if (!TaskLinks.GetsAppPage(http.Request.Headers.UserAgent.ToString())) return Results.Redirect(web);

  headers.ContentSecurityPolicy = OpenPage.ContentSecurityPolicy;
  return Results.Content(OpenPage.Render(taskId, web), "text/html; charset=utf-8");
});

app.Run();
return 0;

// ---------------------------------------------------------------------------
// The task link. Pure: which address a task's link holds, and what each device
// gets when it follows one.
// ---------------------------------------------------------------------------

static class TaskLinks
{
  public const string OpenPath = "/open/";

  /// <summary>Nine digits always fit an int.</summary>
  public const int MaxIdDigits = 9;

  public static bool TryParseId(string text, out int id)
  {
    id = 0;
    return text.Length is > 0 and <= MaxIdDigits && text.All(char.IsAsciiDigit)
      && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id);
  }

  /// <summary>The task's page in Donetick's web app.</summary>
  public static string Web(string donetickPublicUrl, int id) => $"{donetickPublicUrl}/chores/{id}";

  /// <summary>
  /// The task in the Donetick iPhone app. Nothing may be added to it:
  /// `?auto_complete=true` completes the task.
  /// </summary>
  public static string App(int id) => $"donetick://chores/{id}";

  /// <summary>What goes into a task event or a reminder. Without a task link address, the web page itself.</summary>
  public static string For(string? taskLinkUrl, string donetickPublicUrl, int id) =>
    taskLinkUrl is null ? Web(donetickPublicUrl, id) : $"{taskLinkUrl}{OpenPath}{id}";

  /// <summary>iPads report themselves as Macs, and get the web page like any other device.</summary>
  public static bool GetsAppPage(string? userAgent) => userAgent is not null
    && (userAgent.Contains("iPhone", StringComparison.Ordinal) || userAgent.Contains("iPod", StringComparison.Ordinal));

  /// <summary>
  /// True when a reminder holds a link to this task that is not the one it
  /// should hold now. A reminder with no link, or with some other address, is
  /// left alone: a server or phone that drops the property must not cause a
  /// rewrite every minute.
  /// </summary>
  public static bool IsStale(string? written, int id, string wanted) => written is not null && written != wanted
    && (written.EndsWith($"/chores/{id}", StringComparison.Ordinal) || written.EndsWith($"{OpenPath}{id}", StringComparison.Ordinal));
}

/// <summary>
/// The page an iPhone gets: it asks for the Donetick app at once and offers two
/// buttons. It never goes to the web page by itself, which would fight iOS's
/// "Open in Donetick?" prompt.
/// </summary>
static class OpenPage
{
  const string Script = "location.href = document.getElementById('app').href;";

  const string Style = "body{font-family:-apple-system,sans-serif;margin:0;padding:3rem 1.5rem;text-align:center}"
    + "a{display:block;max-width:20rem;margin:1rem auto;padding:1rem;border:1px solid #0a66c2;border-radius:.75rem;text-decoration:none;color:#0a66c2}"
    + "#app{background:#0a66c2;color:#fff}";

  /// <summary>Nothing may load, and only the script and style above may run.</summary>
  public static readonly string ContentSecurityPolicy =
    $"default-src 'none'; script-src {Source(Script)}; style-src {Source(Style)}; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

  static string Source(string inline) => $"'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(inline)))}'";

  public static string Render(int id, string webUrl) => $"""
    <!doctype html>
    <html lang="en">
    <head>
    <meta charset="utf-8">
    <meta name="viewport" content="width=device-width, initial-scale=1">
    <title>Task {id}</title>
    <style>{Style}</style>
    </head>
    <body>
    <a id="app" href="{TaskLinks.App(id)}">Open in the Donetick app</a>
    <a href="{WebUtility.HtmlEncode(webUrl)}">Open on the web</a>
    <script>{Script}</script>
    </body>
    </html>
    """;
}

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
  /// <param name="alertAtOwnTime">
  /// True for a timed task whose reminder carries no alert of its own: a
  /// house task while the shared list is kept silent.
  /// </param>
  public static Placement Place(DateTime now, DateTime due, DateTime changed, bool workday, bool alertAtOwnTime = false)
  {
    if (IsTimed(due))
    {
      // A timed task sits at its own time. Silent as a rule: Reminders
      // alerts for it. It keeps that place until its half hour is over,
      // then rolls.
      if (now < due + Slot) return new(due, alertAtOwnTime);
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

  public static string Stamp(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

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
// Reminders: the capture list as iCalendar text
// ---------------------------------------------------------------------------

/// <summary>
/// A due date as people mean it: a day, and a time only when one was given.
/// Local wall-clock, to the minute.
/// </summary>
readonly record struct Due(DateOnly Day, TimeOnly? Time)
{
  /// <summary>Donetick's 23:59:59 means "that day"; anything else is an exact time.</summary>
  public static Due FromDonetick(DateTime local) => Rules.IsTimed(local)
    ? new(DateOnly.FromDateTime(local), new TimeOnly(local.Hour, local.Minute))
    : new(DateOnly.FromDateTime(local), null);

  public DateTime ToDonetick() => Day.ToDateTime(Time ?? new TimeOnly(23, 59, 59));

  public override string ToString() => Time is { } time
    ? $"{Day:yyyy-MM-dd} {time:HH:mm}"
    : $"{Day:yyyy-MM-dd}";
}

/// <summary>What a task and its reminder have in common, and so what is kept in step.</summary>
record Fields(string Title, string Notes, Due? Due)
{
  public static Fields Of(string? title, string? notes, Due? due) => new(Clean(title), Clean(notes), due);

  /// <summary>Line endings and trailing blanks differ between Donetick, Nextcloud and the phone; the words do not.</summary>
  public static string Clean(string? text) => text is null
    ? ""
    : string.Join('\n', text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(line => line.TrimEnd())).Trim();

  public string Hash
  {
    get
    {
      var parts = string.Join('\u001f', Title, Notes, Due?.ToString() ?? "");
      return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(parts)))[..16];
    }
  }
}

/// <summary>One entry of the capture list as the server holds it.</summary>
/// <param name="Modified">When it last changed, by the server's clock where the server says, else by the writer's.</param>
/// <param name="WrittenHash">The <see cref="Fields.Hash"/> this service stamped on its last write, if the phone kept it.</param>
/// <param name="Repeat">The repeat rule set on the phone, verbatim, or null.</param>
record Reminder(
  string FileName, string ETag, DateTimeOffset Modified, string Uid,
  Fields Fields, bool Completed, string? Repeat, string? WrittenHash, bool Alerts = false, string? Url = null)
{
  /// <summary>The Donetick task this reminder mirrors. A capture has none: the phone chose its file name.</summary>
  public int? TaskId => Vtodo.TaskIdOf(FileName);

  /// <summary>True when the phone changed a synced field since this service last wrote the reminder.</summary>
  public bool EditedOnPhone => WrittenHash != Fields.Hash;
}

static partial class Vtodo
{
  [GeneratedRegex(@"^task-(\d+)\.ics$")]
  private static partial Regex MirrorFile();

  public static string FileNameOf(int taskId) => $"task-{taskId}.ics";

  public static int? TaskIdOf(string fileName) =>
    MirrorFile().Match(fileName) is { Success: true } match
      ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
      : null;

  /// <summary>One content line: NAME;PARAMS:VALUE, split at the first colon outside quotes.</summary>
  readonly record struct Line(string Name, string Parameters, string Value)
  {
    public static Line Parse(string text)
    {
      var quoted = false;
      var colon = -1;
      for (var i = 0; i < text.Length; i++)
      {
        if (text[i] == '"') quoted = !quoted;
        else if (text[i] == ':' && !quoted) { colon = i; break; }
      }
      if (colon < 0) return new(text.ToUpperInvariant(), "", "");
      var head = text[..colon];
      var semicolon = head.IndexOf(';');
      return semicolon < 0
        ? new(head.ToUpperInvariant(), "", text[(colon + 1)..])
        : new(head[..semicolon].ToUpperInvariant(), head[(semicolon + 1)..], text[(colon + 1)..]);
    }

    public string? Parameter(string name)
    {
      foreach (var part in Parameters.Split(';', StringSplitOptions.RemoveEmptyEntries))
      {
        var equals = part.IndexOf('=');
        if (equals > 0 && part[..equals].Equals(name, StringComparison.OrdinalIgnoreCase))
          return part[(equals + 1)..].Trim('"');
      }
      return null;
    }
  }

  /// <summary>
  /// Reads the first VTODO of a calendar object. Returns null when there is
  /// none (an event that strayed into the list). Only the VTODO's own
  /// properties count: an alarm inside it has a DESCRIPTION of its own.
  /// </summary>
  public static Reminder? Parse(string fileName, string etag, DateTimeOffset? serverModified, string calendarData, TimeZoneInfo zone)
  {
    var unfolded = calendarData.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n ", "").Replace("\n\t", "");
    var depth = 0; // 1 inside the VTODO itself, deeper inside its alarms
    var found = false;
    string uid = "", title = "", notes = "", status = "";
    string? repeat = null, hash = null, url = null;
    Due? due = null;
    DateTimeOffset? lastModified = null;
    var completed = false;
    var alerts = false;

    foreach (var raw in unfolded.Split('\n'))
    {
      if (raw.Length == 0) continue;
      var line = Line.Parse(raw);
      if (line.Name == "BEGIN")
      {
        if (depth > 0)
        {
          depth++;
          if (line.Value.Trim().Equals("VALARM", StringComparison.OrdinalIgnoreCase)) alerts = true;
        }
        else if (!found && line.Value.Equals("VTODO", StringComparison.OrdinalIgnoreCase)) { depth = 1; found = true; }
        continue;
      }
      if (line.Name == "END")
      {
        if (depth > 0) depth--;
        continue;
      }
      if (depth != 1) continue;

      switch (line.Name)
      {
        case "UID": uid = line.Value.Trim(); break;
        case "SUMMARY": title = Unescape(line.Value); break;
        case "DESCRIPTION": notes = Unescape(line.Value); break;
        case "STATUS": status = line.Value.Trim().ToUpperInvariant(); break;
        case "COMPLETED": completed = true; break;
        case "RRULE": repeat = line.Value.Trim(); break;
        case "DUE": due = ParseDue(line, zone); break;
        case "URL": url = line.Value.Trim(); break;
        case "LAST-MODIFIED": lastModified = ParseInstant(line.Value); break;
        case Ics.HashProperty: hash = line.Value.Trim(); break;
      }
    }
    if (!found) return null;

    return new Reminder(
      fileName, etag, serverModified ?? lastModified ?? DateTimeOffset.MinValue, uid,
      Fields.Of(title, notes, due), completed || status == "COMPLETED", repeat, hash, alerts, url);
  }

  static Due? ParseDue(Line line, TimeZoneInfo zone)
  {
    var value = line.Value.Trim();
    const DateTimeStyles none = DateTimeStyles.None;
    if (value.Length == 8 && DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, none, out var day))
      return new Due(day, null);

    var utc = value.EndsWith('Z');
    if (!DateTime.TryParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, none, out var stamp))
      return null; // unreadable: treated as no date rather than a wrong one

    DateTime local;
    if (utc)
    {
      local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(stamp, DateTimeKind.Utc), zone);
    }
    else if (line.Parameter("TZID") is { } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var source) && !source.IsInvalidTime(stamp))
    {
      local = TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(stamp, DateTimeKind.Unspecified), source, zone);
    }
    else
    {
      local = stamp; // floating, or a zone this machine does not know: the owner's wall clock
    }
    return new Due(DateOnly.FromDateTime(local), new TimeOnly(local.Hour, local.Minute));
  }

  static DateTimeOffset? ParseInstant(string value) =>
    DateTime.TryParseExact(value.Trim().TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp)
      ? new DateTimeOffset(DateTime.SpecifyKind(stamp, DateTimeKind.Utc))
      : null;

  public static string Unescape(string text)
  {
    var result = new StringBuilder(text.Length);
    for (var i = 0; i < text.Length; i++)
    {
      if (text[i] != '\\' || i + 1 == text.Length) { result.Append(text[i]); continue; }
      var next = text[++i];
      result.Append(next is 'n' or 'N' ? '\n' : next);
    }
    return result.ToString();
  }

  /// <summary>
  /// The reminder that mirrors one task. Written whole every time: whatever
  /// else the phone attached to it (extra alerts, a flag, a priority) is not
  /// carried over when Donetick's side changes. A backlog task (only the
  /// house list shows those) has no due date. <paramref name="alert"/> is
  /// false on a list that is kept silent.
  /// </summary>
  public static string Render(int taskId, Fields fields, string url, DateTime stampUtc, Func<DateTime, DateTime> toUtc, bool alert = true)
  {
    var lines = new List<string>
    {
      "BEGIN:VCALENDAR",
      "VERSION:2.0",
      "PRODID:-//home-operations//task-sync//EN",
      "CALSCALE:GREGORIAN",
      "BEGIN:VTODO",
      // The same UID every time a task comes back to the list: Nextcloud keeps
      // deleted entries in a trash bin for 30 days and only clears a trashed
      // one out of the way of a new one when their UIDs match.
      $"UID:task-{taskId}@task-sync",
      $"DTSTAMP:{Ics.Stamp(stampUtc)}",
      $"LAST-MODIFIED:{Ics.Stamp(stampUtc)}",
      $"SUMMARY:{Ics.Escape(fields.Title)}",
    };
    if (fields.Notes.Length > 0) lines.Add($"DESCRIPTION:{Ics.Escape(fields.Notes)}");

    string? alertAt = null;
    if (fields.Due is { Time: { } time } timedDue)
    {
      alertAt = Ics.Stamp(toUtc(timedDue.Day.ToDateTime(time)));
      lines.Add($"DUE:{alertAt}");
    }
    else if (fields.Due is { } day)
    {
      lines.Add($"DUE;VALUE=DATE:{day.Day:yyyyMMdd}");
    }
    lines.AddRange(["STATUS:NEEDS-ACTION", $"URL:{url}", $"{Ics.HashProperty}:{fields.Hash}"]);
    if (alert && alertAt is not null)
    {
      // A timed task alerts from Reminders, at its own time; its task event is silent then.
      lines.AddRange([
        "BEGIN:VALARM",
        "ACTION:DISPLAY",
        $"DESCRIPTION:{Ics.Escape(fields.Title)}",
        $"TRIGGER;VALUE=DATE-TIME:{alertAt}",
        "END:VALARM",
      ]);
    }
    lines.AddRange(["END:VTODO", "END:VCALENDAR"]);
    return string.Concat(lines.Select(l => Ics.Fold(l) + "\r\n"));
  }
}

// ---------------------------------------------------------------------------
// Keeping a Reminders list and Donetick in step. Pure: this decides what to
// do and does none of it, so every rule can be tested without a server.
//
// There are two lists and one set of rules. They differ in three ways:
//
//                     capture list (the owner's)      house list (shared)
//   shows             active tasks, house tasks not   every house task, backlog too
//   a new reminder    becomes the owner's task,       becomes a house task and
//   with no date      due the day it is picked up     stays undated (backlog)
//   alerts            a timed task alerts             only if HOUSE_LIST_ALERTS is on:
//                                                     other people's phones read it
// ---------------------------------------------------------------------------

/// <summary>One open Donetick task, as far as a Reminders list is concerned.</summary>
/// <param name="Changed">When Donetick last changed it, by Donetick's clock.</param>
/// <param name="House">A house task belongs on the shared House Tasks list, never on the owner's own.</param>
record SyncTask(int Id, Fields Fields, DateTimeOffset Changed, bool House)
{
  /// <summary>Why the task has no place on the list, or null if it belongs there.</summary>
  public string? Elsewhere(bool houseList) => (houseList, House) switch
  {
    (true, true) => null,
    (true, false) => "its task is not a house task",
    (false, true) => "its task is a house task",
    (false, false) => Fields.Due is null ? "its task has no date now" : null,
  };
}

abstract record SyncAction;

/// <summary>A reminder the phone made: it becomes a task and is replaced by that task's own reminder.</summary>
sealed record Capture(Reminder Reminder, Fields Fields) : SyncAction;

/// <summary>A capture whose task was made on an earlier run but whose original is still in the list.</summary>
sealed record FinishCapture(Reminder Reminder, int TaskId) : SyncAction;

/// <summary>Write a task's reminder. <paramref name="Replacing"/> is the ETag of the one it overwrites, null for a new one.</summary>
sealed record WriteReminder(int TaskId, Fields Fields, string? Replacing, string Why) : SyncAction;

sealed record RemoveReminder(Reminder Reminder, string Why) : SyncAction;

/// <summary>The reminder was ticked on the phone.</summary>
sealed record CompleteTask(int TaskId, Reminder Reminder) : SyncAction;

/// <summary>The reminder was edited on the phone. Null and false mean "leave that field as it is".</summary>
sealed record UpdateTask(int TaskId, Reminder Reminder, string? Title, string? Notes, bool DueChanged) : SyncAction;

static class Sync
{
  /// <summary>
  /// A new reminder is left alone this long after its last change. Adding one
  /// by hand takes several saves (title, then date, then time), and a capture
  /// replaced between two of them would come back as a second task.
  /// </summary>
  public static readonly TimeSpan Settle = TimeSpan.FromMinutes(2);

  /// <summary>A fault that makes every reminder look new must not flood Donetick with tasks.</summary>
  public const int MaxCapturesPerRun = 5;

  public static string CompletionKey(Reminder reminder) => $"{reminder.FileName} {reminder.ETag}";

  public static string RepeatNote(string rule) =>
    $"Repeat set on the phone: {rule}. It was not carried over; set the schedule in Donetick.";

  /// <summary>
  /// Everything one run should do. Donetick is the source of truth: where
  /// the two sides differ the phone wins only if it changed the reminder and
  /// did so after Donetick last changed the task. A tie goes to Donetick.
  /// </summary>
  /// <param name="alerts">Whether a timed task's reminder on this list carries an alert.</param>
  /// <param name="unfinishedCaptures">Reminder UID to the task already made for it, from runs of this process.</param>
  /// <param name="handledCompletions"><see cref="CompletionKey"/> of ticks already passed to Donetick by this process.</param>
  /// <param name="link">The link a task's reminder should hold now; null leaves written links as they are.</param>
  public static List<SyncAction> Plan(
    IReadOnlyCollection<SyncTask> tasks, IReadOnlyCollection<Reminder> reminders,
    DateTimeOffset now, DateOnly today,
    IReadOnlyDictionary<string, int> unfinishedCaptures, IReadOnlySet<string> handledCompletions,
    bool houseList = false, bool alerts = true, Func<int, string>? link = null)
  {
    var actions = new List<SyncAction>();
    var byId = tasks.ToDictionary(task => task.Id);
    var present = new HashSet<int>();
    var captures = 0;

    foreach (var reminder in reminders)
    {
      if (reminder.TaskId is { } id)
      {
        // Donetick is the only place a task can be removed, parked or handed
        // to the house: in all three cases its reminder leaves the phone.
        if (!byId.TryGetValue(id, out var task))
        {
          actions.Add(new RemoveReminder(reminder, "its task is done, archived or deleted"));
          continue;
        }
        if (task.Elsewhere(houseList) is { } why)
        {
          actions.Add(new RemoveReminder(reminder, why));
          continue;
        }
        present.Add(id);

        if (reminder.Completed)
        {
          // A tick counts once, for the occurrence it was made on. After a
          // repeating task is completed Donetick moves its due date on, and
          // the same tick must not complete the next occurrence as well.
          var sameOccurrence = reminder.Fields.Due == task.Fields.Due;
          if (sameOccurrence && reminder.Modified > task.Changed)
          {
            if (!handledCompletions.Contains(CompletionKey(reminder))) actions.Add(new CompleteTask(id, reminder));
          }
          else
          {
            actions.Add(new WriteReminder(id, task.Fields, reminder.ETag, "open again: Donetick moved on after it was ticked"));
          }
          continue;
        }

        if (reminder.Fields == task.Fields)
        {
          // In step, but a timed reminder alerts when this list should not (or
          // the other way round), or it holds an old link: a setting changed
          // after it was written. The fields' hash covers neither. The alert
          // alone is no reason to rewrite one the phone has edited. An old link
          // is, edited or not: a phone edit that won leaves the old hash behind,
          // so the link would stay old, and with every field equal there is no
          // edit left to lose.
          if (!reminder.EditedOnPhone && task.Fields.Due is { Time: not null } && reminder.Alerts != alerts)
            actions.Add(new WriteReminder(id, task.Fields, reminder.ETag, alerts ? "this list alerts now" : "this list does not alert"));
          else if (link is not null && TaskLinks.IsStale(reminder.Url, id, link(id)))
            actions.Add(new WriteReminder(id, task.Fields, reminder.ETag, "its link changed"));
          continue;
        }

        var title = reminder.Fields.Title != task.Fields.Title && reminder.Fields.Title.Length > 0 ? reminder.Fields.Title : null;
        var notes = reminder.Fields.Notes != task.Fields.Notes ? reminder.Fields.Notes : null;
        var dueChanged = reminder.Fields.Due != task.Fields.Due;
        var phoneWins = reminder.EditedOnPhone && reminder.Modified > task.Changed
          && (title is not null || notes is not null || dueChanged);
        actions.Add(phoneWins
          ? new UpdateTask(id, reminder, title, notes, dueChanged)
          : new WriteReminder(id, task.Fields, reminder.ETag, "Donetick changed"));
        continue;
      }

      if (unfinishedCaptures.TryGetValue(reminder.Uid, out var made))
      {
        actions.Add(new FinishCapture(reminder, made));
        continue;
      }
      // Ticked before it was ever a task, or still being typed: not a capture.
      if (reminder.Completed || reminder.Fields.Title.Length == 0) continue;
      if (now - reminder.Modified < Settle) continue;
      if (captures++ >= MaxCapturesPerRun) continue;

      // The owner's capture given no date is due the day it was captured
      // (GLOSSARY.md). On the house list it is a backlog task and stays undated.
      var captured = houseList ? reminder.Fields : reminder.Fields with { Due = reminder.Fields.Due ?? new Due(today, null) };
      if (reminder.Repeat is { } rule)
      {
        var note = RepeatNote(rule);
        captured = captured with { Notes = captured.Notes.Length == 0 ? note : $"{captured.Notes}\n\n{note}" };
      }
      actions.Add(new Capture(reminder, captured));
    }

    // A task that belongs here and has no reminder: new in Donetick, newly
    // dated, newly a house task, or its reminder was deleted on a phone,
    // which is undone here.
    foreach (var task in tasks.Where(task => task.Elsewhere(houseList) is null && !present.Contains(task.Id)).OrderBy(task => task.Id))
      actions.Add(new WriteReminder(task.Id, task.Fields, null, houseList ? "house task not on the list" : "active task not on the phone"));

    return actions;
  }
}

// ---------------------------------------------------------------------------
// Configuration and status
// ---------------------------------------------------------------------------

record AppConfig(
  string DonetickUrl, string DonetickToken, string DonetickPublicUrl, string? TaskLinkUrl,
  string NextcloudUrl, string? NextcloudHost, string NextcloudUsername, string NextcloudPassword,
  string CalDavHome, string CalendarUri, string CalendarName, string? CaptureListUri, string? HouseListUri, bool HouseListAlerts, string HouseProject,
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
      // The address this service answers /open/ on, from outside. Unset, task links are Donetick's web page.
      TaskLinkUrl: Optional("TASK_LINK_URL")?.TrimEnd('/'),
      NextcloudUrl: Required("NEXTCLOUD_URL").TrimEnd('/'),
      NextcloudHost: Optional("NEXTCLOUD_HOST"),
      NextcloudUsername: Required("NEXTCLOUD_USERNAME"),
      NextcloudPassword: Required("NEXTCLOUD_PASSWORD"),
      // Where the owner's calendars and lists live. Nextcloud's layout unless told otherwise.
      CalDavHome: Optional("CALDAV_HOME") ?? $"/remote.php/dav/calendars/{Uri.EscapeDataString(Required("NEXTCLOUD_USERNAME"))}/",
      CalendarUri: Optional("CALENDAR_URI") ?? "task-events",
      CalendarName: Optional("CALENDAR_NAME") ?? "Task Events",
      // The owner's Reminders list. Unset, the service leaves reminders and Donetick's tasks alone.
      CaptureListUri: Optional("CAPTURE_LIST_URI"),
      // The shared House Tasks list, as the owner's account sees it. Unset, house tasks are on no list.
      HouseListUri: Optional("HOUSE_LIST_URI"),
      // Off, a timed house task alerts the owner from its task event instead of everyone from the list.
      HouseListAlerts: string.Equals(Optional("HOUSE_LIST_ALERTS"), "true", StringComparison.OrdinalIgnoreCase),
      HouseProject: Optional("HOUSE_PROJECT") ?? "House Tasks",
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
// Donetick. Reads the task list; with a capture list configured it also
// creates, completes and edits tasks. It never deletes or archives one.
// ---------------------------------------------------------------------------

/// <summary>One open task as Donetick reports it. A null due date makes it a backlog task.</summary>
/// <param name="ChangedRaw">updatedAt exactly as sent: the due-date route wants it back character for character.</param>
record DonetickTask(
  int Id, string Name, string? Description, DateTimeOffset? Due,
  DateTimeOffset Changed, string ChangedRaw, long SyncVersion, int? ProjectId);

/// <summary>Donetick said no. The body is kept: some refusals still say what was done.</summary>
sealed class DonetickRefused(string message, HttpStatusCode status, JsonNode? body) : InvalidOperationException(message)
{
  public HttpStatusCode Status { get; } = status;
  public JsonNode? Body { get; } = body;
}

sealed class Donetick(AppConfig config)
{
  readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
  int? userId;
  (int? Id, DateTimeOffset Read)? houseProject;

  /// <summary>Every open task. Throws on anything but a clean answer.</summary>
  public async Task<List<DonetickTask>> OpenTasks(CancellationToken ct)
  {
    var body = await Send(HttpMethod.Get, "/api/v1/chores/", null, "the task list", ct);
    var list = body?["res"] as JsonArray
      ?? throw new InvalidOperationException("Donetick's task list has no `res` array");

    var tasks = new List<DonetickTask>();
    foreach (var chore in list)
    {
      if (chore is null) continue;
      if (chore["isActive"]?.GetValue<bool>() != true) continue;

      var due = chore["nextDueDate"]?.GetValue<string>();
      var updated = chore["updatedAt"]?.GetValue<string>() ?? "";
      tasks.Add(new DonetickTask(
        chore["id"]!.GetValue<int>(),
        chore["name"]?.GetValue<string>() ?? "(unnamed task)",
        chore["description"]?.GetValue<string>(),
        string.IsNullOrEmpty(due) ? null : DateTimeOffset.Parse(due, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
        updated.Length > 0 ? DateTimeOffset.Parse(updated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : DateTimeOffset.MinValue,
        updated,
        chore["syncVersion"]?.GetValue<long>() ?? 0,
        chore["projectId"]?.GetValue<int>()));
    }
    return tasks;
  }

  /// <summary>
  /// A new one-off task assigned to the token's owner. Returns its id.
  /// Donetick has no date-only due dates, so a day is sent as 23:59:59 local.
  /// No due date makes a backlog task; a project makes it a house task.
  /// </summary>
  public async Task<int> Create(string name, string notes, DateTimeOffset? due, int? project, CancellationToken ct)
  {
    var owner = await UserId(ct);
    var request = new JsonObject
    {
      ["name"] = name,
      ["frequencyType"] = "once",
      ["assignStrategy"] = "keep_last_assigned",
      ["assignees"] = new JsonArray(new JsonObject { ["userId"] = owner }),
      ["assignedTo"] = owner,
    };
    if (due is { } at) request["nextDueDate"] = Instant(at);
    if (project is { } inProject) request["projectId"] = inProject;
    if (notes.Length > 0) request["description"] = Html(notes);

    JsonNode? body;
    try
    {
      body = await Send(HttpMethod.Post, "/api/v1/chores/", request, $"creating \"{name}\"", ct);
    }
    catch (DonetickRefused refused) when (refused.Body?["res"] is JsonValue made && made.TryGetValue<int>(out var id))
    {
      // Donetick saves the task first and attaches the rest after; an error
      // from that second half still names the task, and it exists.
      return id;
    }
    return body?["res"]?.GetValue<int>()
      ?? throw new InvalidOperationException("Donetick created a task but did not say which");
  }

  /// <summary>
  /// Completes the task as the token's owner. The sync version makes this
  /// safe to repeat: Donetick refuses (409) if the task changed since it was
  /// read, where a second plain call would complete a repeating task twice.
  /// </summary>
  public async Task Complete(DonetickTask task, CancellationToken ct)
  {
    var request = task.SyncVersion > 0
      ? new JsonObject { ["actionOptions"] = new JsonObject { ["syncVersion"] = task.SyncVersion } }
      : new JsonObject();
    await Send(HttpMethod.Post, $"/api/v1/chores/{task.Id}/do", request, $"completing task {task.Id}", ct);
  }

  /// <summary>Sets or clears the due date. Refused (403) if the task changed since it was read.</summary>
  public async Task SetDue(DonetickTask task, DateTimeOffset? due, CancellationToken ct)
  {
    var request = new JsonObject
    {
      // Sent even when null: leaving the key out also clears the date, and that must never happen by accident.
      ["dueDate"] = due is { } at ? Instant(at) : null,
      ["updatedAt"] = task.ChangedRaw,
    };
    await Send(HttpMethod.Put, $"/api/v1/chores/{task.Id}/dueDate", request, $"changing the due date of task {task.Id}", ct);
  }

  /// <summary>
  /// Changes the name, the notes or both; null leaves a field as it is.
  /// This is the one call made to the older /eapi/v1 API, on purpose: the main
  /// edit route (PUT /api/v1/chores/) replaces the whole task, and a field
  /// left out of the request is cleared: assignees, the repeat details,
  /// notifications, points, the project and more.
  /// </summary>
  public async Task Rename(int id, string? name, string? notes, CancellationToken ct)
  {
    var request = new JsonObject();
    if (name is not null) request["name"] = name;
    if (notes is not null) request["description"] = Html(notes);
    if (request.Count == 0) return;
    await Send(HttpMethod.Put, $"/eapi/v1/chore/{id}", request, $"renaming task {id}", ct);
  }

  /// <summary>
  /// The id of the project whose tasks are house tasks, or null if Donetick
  /// has no project of that name. Looked up by name so the project can be
  /// recreated without a redeploy; remembered for a few minutes. A failed
  /// lookup throws: guessing "no house tasks" would put every house task on
  /// the owner's own list.
  /// </summary>
  public async Task<int?> HouseProjectId(CancellationToken ct)
  {
    if (houseProject is { } known && DateTimeOffset.UtcNow - known.Read < HouseProjectMemory) return known.Id;
    var body = await Send(HttpMethod.Get, "/api/v1/projects", null, "the project list", ct);
    var list = body as JsonArray ?? body?["res"] as JsonArray
      ?? throw new InvalidOperationException("Donetick's project list is not a list");
    int? id = null;
    foreach (var project in list)
      if (string.Equals(project?["name"]?.GetValue<string>(), config.HouseProject, StringComparison.OrdinalIgnoreCase))
        id = project!["id"]!.GetValue<int>();
    houseProject = (id, DateTimeOffset.UtcNow);
    return id;
  }

  static readonly TimeSpan HouseProjectMemory = TimeSpan.FromMinutes(5);

  /// <summary>What the last successful lookup found, however old. Null before the first one.</summary>
  public int? LastKnownHouseProject => houseProject?.Id;

  async Task<int> UserId(CancellationToken ct)
  {
    if (userId is { } known) return known;
    var body = await Send(HttpMethod.Get, "/api/v1/users/profile", null, "the token's owner", ct);
    var id = body?["res"]?["id"]?.GetValue<int>()
      ?? throw new InvalidOperationException("Donetick's profile answer has no user id");
    userId = id;
    return id;
  }

  async Task<JsonNode?> Send(HttpMethod method, string path, JsonNode? body, string what, CancellationToken ct)
  {
    using var request = new HttpRequestMessage(method, config.DonetickUrl + path);
    // Donetick's header for API tokens.
    request.Headers.Add("secretkey", config.DonetickToken);
    if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

    using var response = await http.SendAsync(request, ct);
    var text = await response.Content.ReadAsStringAsync(ct);
    // Donetick answers an unknown path with its web page and a 200, so the
    // content type is checked as well as the status.
    var json = response.Content.Headers.ContentType?.MediaType == "application/json";
    if (response.StatusCode != HttpStatusCode.OK || !json)
    {
      var detail = json ? text.ReplaceLineEndings(" ") : "not JSON";
      throw new DonetickRefused(
        $"Donetick answered {(int)response.StatusCode} to {what}: {(detail.Length > 200 ? detail[..200] : detail)}",
        response.StatusCode, json ? JsonNode.Parse(text) : null);
    }
    return JsonNode.Parse(text);
  }

  static string Instant(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

  /// <summary>Donetick's description is rich text: one paragraph a line, so <see cref="PlainText.Of"/> gives the same lines back.</summary>
  public static string Html(string notes) => notes.Length == 0
    ? ""
    : string.Concat(notes.Split('\n').Select(line =>
        $"<p>{line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")}</p>"));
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
// Nextcloud over CalDAV: the task events calendar and the capture list
// ---------------------------------------------------------------------------

/// <summary>One calendar object as the server lists it.</summary>
/// <param name="Modified">The server's own record of the last write, when it gives one.</param>
record DavEntry(string FileName, string ETag, DateTimeOffset? Modified, string Data);

sealed class CalDav(AppConfig config)
{
  static readonly XNamespace Dav = "DAV:";
  static readonly XNamespace CalDavNs = "urn:ietf:params:xml:ns:caldav";

  readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

  string Path(string collection, string? fileName = null) =>
    $"{config.CalDavHome}{collection}/{(fileName is null ? "" : Uri.EscapeDataString(fileName))}";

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

  public async Task<bool> Exists(string collection, CancellationToken ct)
  {
    using var probe = Request("PROPFIND", Path(collection),
      """<d:propfind xmlns:d="DAV:"><d:prop><d:displayname/></d:prop></d:propfind>""");
    probe.Headers.Add("Depth", "0");
    using var probed = await http.SendAsync(probe, ct);
    if (probed.StatusCode == HttpStatusCode.MultiStatus) return true;
    if (probed.StatusCode == HttpStatusCode.NotFound) return false;
    throw new InvalidOperationException($"Nextcloud answered {(int)probed.StatusCode} when asked for {collection}");
  }

  public async Task MakeCalendar(string collection, string name, CancellationToken ct)
  {
    var body = new XDocument(new XElement(CalDavNs + "mkcalendar",
      new XAttribute(XNamespace.Xmlns + "d", Dav), new XAttribute(XNamespace.Xmlns + "c", CalDavNs),
      new XElement(Dav + "set", new XElement(Dav + "prop",
        new XElement(Dav + "displayname", name),
        new XElement(CalDavNs + "supported-calendar-component-set",
          new XElement(CalDavNs + "comp", new XAttribute("name", "VEVENT"))))))).ToString();
    using var create = Request("MKCALENDAR", Path(collection), body);
    using var created = await http.SendAsync(create, ct);
    if (created.StatusCode != HttpStatusCode.Created)
      throw new InvalidOperationException($"Nextcloud answered {(int)created.StatusCode} to creating {collection}");
  }

  /// <summary>Every object of one kind (VEVENT or VTODO) in a collection, with its text.</summary>
  public async Task<List<DavEntry>> List(string collection, string component, CancellationToken ct)
  {
    using var request = Request("REPORT", Path(collection),
      $"""
      <c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
        <d:prop><d:getetag/><d:getlastmodified/><c:calendar-data/></d:prop>
        <c:filter><c:comp-filter name="VCALENDAR"><c:comp-filter name="{component}"/></c:comp-filter></c:filter>
      </c:calendar-query>
      """);
    request.Headers.Add("Depth", "1");
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode != HttpStatusCode.MultiStatus)
      throw new InvalidOperationException($"Nextcloud answered {(int)response.StatusCode} to listing {collection}");

    var entries = new List<DavEntry>();
    var document = XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    foreach (var item in document.Descendants(Dav + "response"))
    {
      var href = Uri.UnescapeDataString(item.Element(Dav + "href")?.Value ?? "");
      // A server answers per property: only the ones it reports as found count.
      var found = item.Elements(Dav + "propstat")
        .Where(stat => (stat.Element(Dav + "status")?.Value ?? "").Contains(" 200"))
        .Elements(Dav + "prop").Elements().ToList();
      var data = found.FirstOrDefault(prop => prop.Name == CalDavNs + "calendar-data")?.Value;
      if (string.IsNullOrEmpty(data)) continue;

      var modified = found.FirstOrDefault(prop => prop.Name == Dav + "getlastmodified")?.Value;
      entries.Add(new DavEntry(
        href[(href.LastIndexOf('/') + 1)..],
        found.FirstOrDefault(prop => prop.Name == Dav + "getetag")?.Value ?? "",
        DateTimeOffset.TryParse(modified, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null,
        data));
    }
    return entries;
  }

  /// <summary>
  /// Writes one object. With <paramref name="replacing"/> the write only
  /// happens if the object still has that ETag; false means it changed in the
  /// meantime (the phone got there first) and nothing was written.
  /// </summary>
  public async Task<bool> Put(string collection, string fileName, string body, string? replacing, CancellationToken ct)
  {
    using var request = Request("PUT", Path(collection, fileName), body, "text/calendar");
    if (!string.IsNullOrEmpty(replacing)) request.Headers.TryAddWithoutValidation("If-Match", replacing);
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode == HttpStatusCode.PreconditionFailed) return false;
    if (response.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.NoContent))
      throw new InvalidOperationException($"Nextcloud answered {(int)response.StatusCode} to writing {fileName}");
    return true;
  }

  /// <summary>Deletes one object; already gone counts as done. False as for <see cref="Put"/>.</summary>
  public async Task<bool> Delete(string collection, string fileName, string? replacing, CancellationToken ct)
  {
    using var request = Request("DELETE", Path(collection, fileName));
    if (!string.IsNullOrEmpty(replacing)) request.Headers.TryAddWithoutValidation("If-Match", replacing);
    using var response = await http.SendAsync(request, ct);
    if (response.StatusCode == HttpStatusCode.PreconditionFailed) return false;
    if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NoContent or HttpStatusCode.NotFound))
      throw new InvalidOperationException($"Nextcloud answered {(int)response.StatusCode} to deleting {fileName}");
    return true;
  }
}

sealed partial class TaskCalendar(AppConfig config, CalDav dav, ILogger<TaskCalendar> logger)
{
  bool exists;

  [GeneratedRegex(@"^task-(\d+)\.ics$")]
  private static partial Regex ManagedFile();

  /// <summary>Makes the calendar on first use. In a dry run a missing calendar is only reported.</summary>
  public async Task<bool> Ensure(CancellationToken ct)
  {
    if (exists) return true;
    if (await dav.Exists(config.CalendarUri, ct)) return exists = true;

    if (config.DryRun)
    {
      logger.LogInformation("dry run: would create calendar {Uri} ({Name})", config.CalendarUri, config.CalendarName);
      return false;
    }
    await dav.MakeCalendar(config.CalendarUri, config.CalendarName, ct);
    logger.LogInformation("created calendar {Uri} ({Name})", config.CalendarUri, config.CalendarName);
    return exists = true;
  }

  /// <summary>Every task event already in the calendar: task id to the hash it was written with.</summary>
  public async Task<Dictionary<int, string?>> List(CancellationToken ct)
  {
    var found = new Dictionary<int, string?>();
    foreach (var entry in await dav.List(config.CalendarUri, "VEVENT", ct))
    {
      var match = ManagedFile().Match(entry.FileName);
      if (!match.Success) continue; // not ours: someone put it here by hand
      found[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)] = Ics.ReadHash(entry.Data);
    }
    return found;
  }

  public Task Put(TaskEvent e, CancellationToken ct) =>
    dav.Put(config.CalendarUri, e.FileName, Ics.Render(e, DateTime.UtcNow), null, ct);

  public Task Delete(int taskId, CancellationToken ct) =>
    dav.Delete(config.CalendarUri, $"task-{taskId}.ics", null, ct);
}

/// <summary>
/// One Reminders list kept in step with Donetick: the owner's capture list
/// or the shared house list. Unlike the task events calendar it is never
/// created here: it is a list phones already use, and a wrong name must fail
/// loudly rather than start a second, empty list.
/// </summary>
sealed class ReminderList(AppConfig config, CalDav dav, string uri, string name, bool house)
{
  /// <summary>"capture list" or "house list", for the log and /status.</summary>
  public string Name => name;

  /// <summary>The shared list: shows house tasks, dated or not.</summary>
  public bool House => house;

  /// <summary>Whether a timed task's reminder on this list carries an alert.</summary>
  public bool Alerts => !house || config.HouseListAlerts;

  // Both are lost on a restart, and that is safe. They only shorten the odds
  // on a half-finished step: a capture whose task was made but whose original
  // could not be removed, and a tick Donetick accepted without (yet) showing it.
  public Dictionary<string, int> UnfinishedCaptures { get; } = [];
  public HashSet<string> HandledCompletions { get; } = [];

  public bool SaidWhoseClock { get; set; }

  /// <summary>True when the last listing carried the server's own change times.</summary>
  public bool ServerKeepsTime { get; private set; }

  public async Task<List<Reminder>> List(CancellationToken ct)
  {
    var reminders = new List<Reminder>();
    var entries = await dav.List(uri, "VTODO", ct);
    ServerKeepsTime = entries.Any(entry => entry.Modified is not null);
    foreach (var entry in entries)
    {
      if (Vtodo.Parse(entry.FileName, entry.ETag, entry.Modified, entry.Data, config.TimeZone) is { } reminder)
        reminders.Add(reminder);
    }
    return reminders;
  }

  public Task<bool> Put(int taskId, string body, string? replacing, CancellationToken ct) =>
    dav.Put(uri, Vtodo.FileNameOf(taskId), body, replacing, ct);

  public Task<bool> Delete(Reminder reminder, bool onlyIfUnchanged, CancellationToken ct) =>
    dav.Delete(uri, reminder.FileName, onlyIfUnchanged ? reminder.ETag : null, ct);
}

// ---------------------------------------------------------------------------
// The loop
// ---------------------------------------------------------------------------

/// <summary>What one run did to one Reminders list and, through it, to Donetick.</summary>
record SyncOutcome(int Reminders, int Captured, int Completed, int TasksEdited, int Written, int Removed, int LeftForNextRun, int Failed)
{
  public int DonetickChanges => Captured + Completed + TasksEdited;
}

sealed class Reconciler(
  AppConfig config, Donetick donetick, HomeAssistant homeAssistant, TaskCalendar calendar, CalDav dav,
  Status status, ILogger<Reconciler> logger) : BackgroundService
{
  // The owner's list first: a capture there is the more urgent of the two.
  readonly List<ReminderList> lists =
  [
    .. config.CaptureListUri is { } capture ? [new ReminderList(config, dav, capture, "capture list", house: false)] : Array.Empty<ReminderList>(),
    .. config.HouseListUri is { } shared ? [new ReminderList(config, dav, shared, "house list", house: true)] : Array.Empty<ReminderList>(),
  ];
  int? saidHouseProject = -1;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    logger.LogInformation("task-sync started: tick {Tick}s, zone {Zone}, calendar {Calendar}, capture list {List}, house list {House}{DryRun}",
      config.Tick.TotalSeconds, config.TimeZone.Id, config.CalendarUri, config.CaptureListUri ?? "off",
      config.HouseListUri is { } houseList ? $"{houseList} ({(config.HouseListAlerts ? "alerts" : "silent")})" : "off",
      config.DryRun ? ", DRY RUN" : "");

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
        // The next one starts from scratch.
        status.Failed(e.Message);
        logger.LogError("tick failed: {Reason}", e.Message);
      }
    } while (await timer.WaitForNextTickAsync(stoppingToken));
  }

  async Task Tick(CancellationToken ct)
  {
    var nowUtc = DateTimeOffset.UtcNow;
    var now = TimeZoneInfo.ConvertTime(nowUtc, config.TimeZone).DateTime;

    // Both reads come before any write. If either throws, everything is left as it is.
    var tasks = await donetick.OpenTasks(ct);
    var (workday, source) = await homeAssistant.IsWorkday(now, ct);

    object reminders = "off";
    int? house = null;
    if (lists.Count > 0)
    {
      try
      {
        house = await HouseProject(ct);
        var outcomes = new Dictionary<string, object>();
        foreach (var list in lists)
        {
          if (list.House && house is null)
          {
            // Without the project nothing says which tasks are house tasks:
            // every reminder on the shared list would look misplaced.
            outcomes[list.Name] = "skipped: Donetick has no house project";
            continue;
          }
          try
          {
            var outcome = await SyncReminders(list, tasks, house, nowUtc, now, ct);
            outcomes[list.Name] = outcome;
            // The next list and the calendar must see what Donetick holds now, not a moment ago.
            if (outcome.DonetickChanges > 0) tasks = await donetick.OpenTasks(ct);
          }
          catch (Exception e) when (!ct.IsCancellationRequested)
          {
            // The other list and the task events still get their run.
            outcomes[list.Name] = $"failed: {e.Message}";
            logger.LogError("{List} sync failed: {Reason}", list.Name, e.Message);
          }
        }
        reminders = outcomes;
      }
      catch (Exception e) when (!ct.IsCancellationRequested)
      {
        // Not knowing which tasks are house tasks, no list is touched. The
        // task events still get their run, on what was last known.
        house = donetick.LastKnownHouseProject;
        reminders = $"failed: {e.Message}";
        logger.LogError("reminder sync failed: {Reason}", e.Message);
      }
    }

    var wanted = new Dictionary<int, TaskEvent>();
    foreach (var task in tasks)
    {
      if (task.Due is not { } dueAt) continue; // a backlog task: never on the calendar
      var due = TimeZoneInfo.ConvertTime(dueAt, config.TimeZone).DateTime;
      var changed = task.Changed == DateTimeOffset.MinValue
        ? DateTime.MinValue
        : TimeZoneInfo.ConvertTime(task.Changed, config.TimeZone).DateTime;
      // A timed task alerts once, from its reminder. A house task whose
      // reminder is silent (or missing: no house list) alerts from its event.
      var silentReminder = house is { } project && task.ProjectId == project
        && !(config.HouseListUri is not null && config.HouseListAlerts);
      var placement = Rules.Place(now, due, changed, workday, alertAtOwnTime: silentReminder);

      var url = TaskUrl(task.Id);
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

    status.Ok(new
    {
      at = nowUtc, local = now, workday, workdaySource = source,
      openTasks = tasks.Count, activeTasks = wanted.Count, written, removed, reminders, dryRun = config.DryRun,
    });
  }

  /// <summary>Which Donetick project holds the house tasks, said once and again whenever it changes.</summary>
  async Task<int?> HouseProject(CancellationToken ct)
  {
    var house = await donetick.HouseProjectId(ct);
    if (house != saidHouseProject)
    {
      saidHouseProject = house;
      if (house is { } found) logger.LogInformation("house tasks are the tasks in Donetick project {Id} \"{Name}\"", found, config.HouseProject);
      else logger.LogWarning("Donetick has no project named \"{Name}\": every task is treated as the owner's own and the house list is left alone", config.HouseProject);
    }
    return house;
  }

  /// <summary>Makes one list and Donetick agree. One failed step does not stop the others.</summary>
  async Task<SyncOutcome> SyncReminders(
    ReminderList list, List<DonetickTask> tasks, int? house, DateTimeOffset nowUtc, DateTime now, CancellationToken ct)
  {
    var reminders = await list.List(ct);
    if (!list.SaidWhoseClock && reminders.Count > 0)
    {
      list.SaidWhoseClock = true;
      logger.LogInformation("{List} read: {Count} reminders; change times come from {Clock}", list.Name, reminders.Count,
        list.ServerKeepsTime ? "the server" : "the reminders themselves (the server gave none)");
    }

    var byId = tasks.ToDictionary(task => task.Id);
    var plan = Sync.Plan(
      [.. tasks.Select(task => ToSyncTask(task, house))], reminders, nowUtc, DateOnly.FromDateTime(now),
      list.UnfinishedCaptures, list.HandledCompletions, houseList: list.House, alerts: list.Alerts, link: TaskUrl);

    int captured = 0, completed = 0, edited = 0, written = 0, removed = 0, left = 0, failed = 0;
    foreach (var action in plan)
    {
      var what = Describe(action);
      if (config.DryRun)
      {
        logger.LogInformation("{List}: dry run: would {What}", list.Name, what);
        continue;
      }
      try
      {
        switch (action)
        {
          case Capture capture:
          {
            var due = capture.Fields.Due;
            var id = await donetick.Create(
              capture.Fields.Title, capture.Fields.Notes, due is { } on ? ToInstant(on) : null, list.House ? house : null, ct);
            list.UnfinishedCaptures[capture.Reminder.Uid] = id;
            captured++;
            // Written as Donetick will report the task back, so the next run finds nothing to correct.
            var mirror = Fields.Of(capture.Fields.Title, PlainText.Of(Donetick.Html(capture.Fields.Notes)),
              due is { } kept ? Due.FromDonetick(kept.ToDonetick()) : null);
            await list.Put(id, Render(list, id, mirror), null, ct);
            written++;
            await list.Delete(capture.Reminder, onlyIfUnchanged: false, ct);
            list.UnfinishedCaptures.Remove(capture.Reminder.Uid);
            logger.LogInformation("{List}: \"{Title}\" from the phone is now task {Id}, {Due}", list.Name, capture.Fields.Title, id,
              due is null ? "with no date" : $"due {due}");
            break;
          }
          case FinishCapture finish:
            await list.Delete(finish.Reminder, onlyIfUnchanged: false, ct);
            list.UnfinishedCaptures.Remove(finish.Reminder.Uid);
            removed++;
            logger.LogInformation("{List}: {What}", list.Name, what);
            break;
          case WriteReminder write:
            if (await list.Put(write.TaskId, Render(list, write.TaskId, write.Fields), write.Replacing, ct))
            {
              written++;
              logger.LogInformation("{List}: {What}", list.Name, what);
            }
            else
            {
              left++;
              logger.LogInformation("{List}: did not {What}: the phone changed it first, the next run decides", list.Name, what);
            }
            break;
          case RemoveReminder remove:
            if (await list.Delete(remove.Reminder, onlyIfUnchanged: true, ct))
            {
              removed++;
              logger.LogInformation("{List}: {What}", list.Name, what);
            }
            else
            {
              left++;
              logger.LogInformation("{List}: did not {What}: the phone changed it first, the next run decides", list.Name, what);
            }
            break;
          case CompleteTask complete:
            try
            {
              await donetick.Complete(byId[complete.TaskId], ct);
              list.HandledCompletions.Add(Sync.CompletionKey(complete.Reminder));
              completed++;
              logger.LogInformation("{List}: {What}", list.Name, what);
            }
            catch (DonetickRefused refused) when (refused.Status == HttpStatusCode.Conflict)
            {
              left++;
              logger.LogInformation("{List}: did not {What}: it changed in Donetick at the same moment, the next run decides", list.Name, what);
            }
            break;
          case UpdateTask update:
          {
            // The due date first: that route checks the task has not changed since it was read, and renaming changes it.
            if (update.DueChanged)
              await donetick.SetDue(byId[update.TaskId], update.Reminder.Fields.Due is { } due ? ToInstant(due) : null, ct);
            await donetick.Rename(update.TaskId, update.Title, update.Notes, ct);
            edited++;
            logger.LogInformation("{List}: {What}", list.Name, what);
            break;
          }
        }
      }
      catch (Exception e) when (!ct.IsCancellationRequested)
      {
        failed++;
        logger.LogError("{List}: could not {What}: {Reason}", list.Name, what, e.Message);
      }
    }

    list.HandledCompletions.IntersectWith(reminders.Select(Sync.CompletionKey));
    return new SyncOutcome(reminders.Count, captured, completed, edited, written, removed, left, failed);
  }

  SyncTask ToSyncTask(DonetickTask task, int? houseProject) => new(
    task.Id,
    Fields.Of(task.Name, PlainText.Of(task.Description),
      task.Due is { } due ? Due.FromDonetick(TimeZoneInfo.ConvertTime(due, config.TimeZone).DateTime) : null),
    task.Changed,
    houseProject is { } house && task.ProjectId == house);

  static string Describe(SyncAction action) => action switch
  {
    Capture capture => $"turn \"{capture.Fields.Title}\" from the phone into a task"
      + (capture.Fields.Due is { } due ? $" due {due}" : " with no date"),
    FinishCapture finish => $"remove the phone's own entry for task {finish.TaskId}, now that the task has its reminder",
    WriteReminder write => $"write the reminder of task {write.TaskId} \"{write.Fields.Title}\", "
      + (write.Fields.Due is { } due ? $"due {due}" : "no date") + $" ({write.Why})",
    RemoveReminder remove => $"remove the reminder {remove.Reminder.FileName} \"{remove.Reminder.Fields.Title}\" ({remove.Why})",
    CompleteTask complete => $"complete task {complete.TaskId} \"{complete.Reminder.Fields.Title}\", ticked on the phone",
    UpdateTask update => $"change task {update.TaskId} as edited on the phone:"
      + (update.Title is null ? "" : $" title \"{update.Title}\"")
      + (update.Notes is null ? "" : " notes")
      + (update.DueChanged ? $" due {update.Reminder.Fields.Due?.ToString() ?? "cleared"}" : ""),
    _ => action.ToString(),
  };

  string TaskUrl(int id) => TaskLinks.For(config.TaskLinkUrl, config.DonetickPublicUrl, id);

  string Render(ReminderList list, int id, Fields fields) =>
    Vtodo.Render(id, fields, TaskUrl(id), DateTime.UtcNow, ToUtc, alert: list.Alerts);

  DateTimeOffset ToInstant(Due due) => new(ToUtc(due.ToDonetick()), TimeSpan.Zero);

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

    // --- Reminders as the phone and others write them ------------------------
    var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    static string Todo(params string[] lines) =>
      "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\n" + string.Join("\r\n", lines) + "\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";

    // What iOS 27 wrote for "Hey Siri, remind me to test one" (plan, check 1).
    var siri = Vtodo.Parse("66FAF8AE.ics", "\"e1\"", null, Todo(
      "CREATED:20261228T002523Z", "DTSTAMP:20261228T002524Z", "LAST-MODIFIED:20261228T002524Z",
      "STATUS:NEEDS-ACTION", "SUMMARY:Test", "UID:66FAF8AE"), eastern);
    Check("a Siri capture is read", siri is { Uid: "66FAF8AE", Completed: false, Repeat: null } && siri.Fields == Fields.Of("Test", "", null));
    Check("a capture has no task yet", siri?.TaskId is null);
    Check("without the server's time the reminder's own is used", siri?.Modified == new DateTimeOffset(2026, 12, 28, 0, 25, 24, TimeSpan.Zero));

    var serverTime = new DateTimeOffset(2026, 12, 28, 1, 0, 0, TimeSpan.Zero);
    var ticked = Vtodo.Parse("66FAF8AE.ics", "\"e2\"", serverTime, Todo(
      "COMPLETED:20261228T163056Z", "LAST-MODIFIED:20261228T163057Z", "PERCENT-COMPLETE:100",
      "STATUS:COMPLETED", "SUMMARY:Test", "UID:66FAF8AE"), eastern);
    Check("a ticked reminder is read as completed", ticked is { Completed: true });
    Check("the server's time wins over the reminder's own", ticked?.Modified == serverTime);

    // What another app wrote into House Tasks: folded title, UTC time, repeat rule, a stamp with no zone.
    var weekly = Vtodo.Parse("dwhe9fu.ics", "\"e3\"", null, Todo(
      "UID:dwhe9fu", "SUMMARY:Clean off my desk and the shelf above it and the floor under it and t", " he chair",
      "DTSTAMP:20261116T221500", "STATUS:NEEDS-ACTION", "PRIORITY:3", "DUE:20261026T213000Z",
      "RRULE:FREQ=WEEKLY;BYDAY=SA"), eastern);
    Check("a folded title is joined", weekly?.Fields.Title == "Clean off my desk and the shelf above it and the floor under it and the chair");
    Check("a UTC due time becomes local", weekly?.Fields.Due == new Due(new DateOnly(2026, 10, 26), new TimeOnly(17, 30)));
    Check("a repeat rule is kept verbatim", weekly?.Repeat == "FREQ=WEEKLY;BYDAY=SA");

    var dated = Vtodo.Parse("a.ics", "", null, Todo("UID:a", "SUMMARY:Vacuum", "DUE;VALUE=DATE:20261004"), eastern);
    Check("a date-only due has no time", dated?.Fields.Due == new Due(new DateOnly(2026, 10, 4), null));
    var chicago = Vtodo.Parse("b.ics", "", null, Todo("UID:b", "SUMMARY:Call", "DUE;TZID=America/Chicago:20270104T090000"), eastern);
    Check("a due time in another zone is converted", chicago?.Fields.Due == new Due(new DateOnly(2027, 1, 4), new TimeOnly(10, 0)));
    var floating = Vtodo.Parse("c.ics", "", null, Todo("UID:c", "SUMMARY:Call", "DUE:20270104T090000"), eastern);
    Check("a due time with no zone is the owner's clock", floating?.Fields.Due == new Due(new DateOnly(2027, 1, 4), new TimeOnly(9, 0)));

    var alarmed = Vtodo.Parse("d.ics", "", null, Todo(
      "UID:d", "SUMMARY:Milk\\, eggs\\; bread", "DESCRIPTION:Aisle 4\\nBack wall",
      "BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:Reminder", "TRIGGER;VALUE=DATE-TIME:20270104T140000Z", "END:VALARM"), eastern);
    Check("escapes are undone", alarmed?.Fields.Title == "Milk, eggs; bread" && alarmed.Fields.Notes == "Aisle 4\nBack wall");
    Check("an alarm's text is not the reminder's notes", alarmed?.Fields.Notes.Contains("Reminder") == false);
    Check("an event is not a reminder", Vtodo.Parse("e.ics", "", null, "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:e\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n", eastern) is null);

    // --- The reminder this service writes ----------------------------------
    DateTime ToUtc(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), eastern);
    var monday = new DateOnly(2027, 1, 4);
    var timed = Fields.Of("Call the dentist; ask about X-rays", "Line one\nLine two", new Due(monday, new TimeOnly(15, 0)));
    var untimed = timed with { Due = new Due(monday, null) };
    var timedText = Vtodo.Render(12, timed, "https://example.invalid/chores/12", startUtc, ToUtc);
    var untimedText = Vtodo.Render(12, untimed, "https://example.invalid/chores/12", startUtc, ToUtc);
    Check("reminder has the task's UID", timedText.Contains("UID:task-12@task-sync\r\n"));
    Check("a timed reminder is due at its time", timedText.Contains("DUE:20270104T200000Z\r\n"));
    Check("a timed reminder alerts at its time", timedText.Contains("TRIGGER;VALUE=DATE-TIME:20270104T200000Z\r\n"));
    Check("an untimed reminder is due on its day", untimedText.Contains("DUE;VALUE=DATE:20270104\r\n"));
    Check("an untimed reminder has no alert", !untimedText.Contains("VALARM"));
    var timedBack = Vtodo.Parse(Vtodo.FileNameOf(12), "\"e\"", null, timedText, eastern);
    var untimedBack = Vtodo.Parse(Vtodo.FileNameOf(12), "\"e\"", null, untimedText, eastern);
    Check("a timed reminder reads back as written", timedBack?.Fields == timed && timedBack.TaskId == 12);
    Check("an untimed reminder reads back as written", untimedBack?.Fields == untimed);
    Check("an untouched reminder is not taken for a phone edit", timedBack is { EditedOnPhone: false, Completed: false });
    Check("a retitled reminder is taken for a phone edit",
      Vtodo.Parse(Vtodo.FileNameOf(12), "", null, timedText.Replace("SUMMARY:Call", "SUMMARY:Ring"), eastern) is { EditedOnPhone: true });

    Check("23:59:59 in Donetick is a day", Due.FromDonetick(At(4, 0, 0) + endOfDay) == new Due(monday, null));
    Check("15:00 in Donetick is a time", Due.FromDonetick(At(4, 15, 0)) == new Due(monday, new TimeOnly(15, 0)));
    Check("a day goes to Donetick as 23:59:59", new Due(monday, null).ToDonetick() == At(4, 0, 0) + endOfDay);
    Check("notes survive Donetick's rich text", PlainText.Of(Donetick.Html("a < b & c\n\nsecond")) == "a < b & c\n\nsecond");
    Check("line endings do not count as a change", Fields.Of("T ", "a  \r\nb\r\n", null) == Fields.Of("T", "a\nb", null));
    Check("only task-<id>.ics is a task's reminder", Vtodo.TaskIdOf("task-7.ics") == 7 && Vtodo.TaskIdOf("task-7-deleted.ics") is null && Vtodo.TaskIdOf("66FAF8AE.ics") is null);

    // --- Keeping the list and Donetick in step ------------------------------
    var nowUtc = new DateTimeOffset(2027, 1, 4, 20, 0, 0, TimeSpan.Zero);
    var earlier = nowUtc.AddHours(-5);
    var later = nowUtc.AddMinutes(-10);
    var dueToday = new Due(monday, null);
    var dueTomorrow = new Due(monday.AddDays(1), null);
    var noCaptures = new Dictionary<string, int>();
    var noTicks = new HashSet<string>();

    static Fields F(string title, Due? due, string notes = "") => Fields.Of(title, notes, due);
    static Reminder Mirror(int id, Fields fields, DateTimeOffset modified, bool completed = false, bool stamped = true) =>
      new(Vtodo.FileNameOf(id), "\"m\"", modified, $"task-{id}@task-sync", fields, completed, null, stamped ? fields.Hash : null);
    static Reminder Phone(string uid, Fields fields, DateTimeOffset modified, bool completed = false, string? repeat = null) =>
      new($"{uid}.ics", "\"p\"", modified, uid, fields, completed, repeat, null);
    List<SyncAction> Plan(SyncTask[] tasks, Reminder[] list, Dictionary<string, int>? unfinished = null, HashSet<string>? ticks = null, bool house = false, bool alerts = true) =>
      Sync.Plan(tasks, list, nowUtc, monday, unfinished ?? noCaptures, ticks ?? noTicks, house, alerts);

    var captured = Plan([], [Phone("A", F("Buy milk", null), earlier)]);
    Check("a capture becomes a task", captured is [Capture]);
    Check("a capture with no date is due the day it was captured", captured is [Capture { Fields.Due: var stamped }] && stamped == dueToday);
    Check("a capture keeps the date it was given",
      Plan([], [Phone("A", F("Buy milk", dueTomorrow), earlier)]) is [Capture { Fields.Due: var kept }] && kept == dueTomorrow);
    Check("a capture still being typed is left alone", Plan([], [Phone("A", F("Buy milk", null), nowUtc.AddSeconds(-30))]) is []);
    Check("a reminder ticked before it was a task is left alone", Plan([], [Phone("A", F("Buy milk", null), earlier, completed: true)]) is []);
    Check("a reminder with no title is left alone", Plan([], [Phone("A", F("", null), earlier)]) is []);
    Check("a repeat set on the phone is noted, not lost",
      Plan([], [Phone("A", F("Bins", null, "Blue one"), earlier, repeat: "FREQ=WEEKLY")]) is [Capture { Fields.Notes: var noted }]
        && noted.StartsWith("Blue one\n\n") && noted.Contains("FREQ=WEEKLY"));
    Check("one run makes at most five tasks",
      Plan([], [.. Enumerable.Range(0, 8).Select(i => Phone($"U{i}", F($"Thing {i}", null), earlier))]).Count == Sync.MaxCapturesPerRun);
    Check("a half-finished capture is finished, not captured again",
      Plan([], [Phone("A", F("Buy milk", null), earlier)], unfinished: new() { ["A"] = 31 }) is [FinishCapture { TaskId: 31 }]);

    Check("an active task gets a reminder",
      Plan([new(5, F("Pay rent", dueToday), earlier, false)], []) is [WriteReminder { TaskId: 5, Replacing: null }]);
    Check("a backlog task stays off the phone", Plan([new(5, F("Pay rent", null), earlier, false)], []) is []);
    Check("a house task stays off the owner's list", Plan([new(5, F("Mop", dueToday), earlier, true)], []) is []);
    Check("a reminder deleted on the phone comes back",
      Plan([new(5, F("Pay rent", dueToday), earlier, false), new(6, F("Call", dueToday), earlier, false)],
        [Mirror(6, F("Call", dueToday), later)]) is [WriteReminder { TaskId: 5 }]);
    Check("a task in step with its reminder is left alone",
      Plan([new(5, F("Pay rent", dueToday), earlier, false)], [Mirror(5, F("Pay rent", dueToday), later)]) is []);

    Check("a finished task's reminder is removed", Plan([], [Mirror(5, F("Pay rent", dueToday), later)]) is [RemoveReminder]);
    Check("a parked task's reminder is removed",
      Plan([new(5, F("Pay rent", null), later, false)], [Mirror(5, F("Pay rent", dueToday), earlier)]) is [RemoveReminder]);
    Check("a task handed to the house leaves the owner's list",
      Plan([new(5, F("Mop", dueToday), later, true)], [Mirror(5, F("Mop", dueToday), earlier)]) is [RemoveReminder]);

    var open = new SyncTask(5, F("Pay rent", dueToday), earlier, false);
    var tick = Mirror(5, F("Pay rent", dueToday), later, completed: true);
    Check("a tick on the phone completes the task", Plan([open], [tick]) is [CompleteTask { TaskId: 5 }]);
    Check("a tick already passed on is not passed on twice", Plan([open], [tick], ticks: [Sync.CompletionKey(tick)]) is []);
    Check("a tick older than Donetick's last change is undone",
      Plan([open with { Changed = nowUtc }], [tick]) is [WriteReminder { TaskId: 5, Replacing: "\"m\"" }]);
    Check("a tick never completes the next occurrence",
      Plan([open with { Fields = F("Pay rent", dueTomorrow) }], [tick]) is [WriteReminder { Fields.Due: var next }] && next == dueTomorrow);

    Check("a rename on the phone reaches Donetick",
      Plan([open], [Mirror(5, F("Pay the rent", dueToday), later, stamped: false)]) is [UpdateTask { Title: "Pay the rent", Notes: null, DueChanged: false }]);
    Check("a new date on the phone reaches Donetick",
      Plan([open], [Mirror(5, F("Pay rent", dueTomorrow), later, stamped: false)]) is [UpdateTask { Title: null, DueChanged: true }]);
    Check("a date cleared on the phone parks the task",
      Plan([open], [Mirror(5, F("Pay rent", null), later, stamped: false)]) is [UpdateTask { DueChanged: true, Reminder.Fields.Due: null }]);
    Check("notes edited on the phone reach Donetick",
      Plan([open], [Mirror(5, F("Pay rent", dueToday, "Ask for a receipt"), later, stamped: false)]) is [UpdateTask { Title: null, Notes: "Ask for a receipt" }]);
    Check("a change in Donetick reaches the phone, even when the reminder was written later",
      Plan([open with { Fields = F("Pay the rent", dueToday) }], [Mirror(5, F("Pay rent", dueToday), later)]) is [WriteReminder { Fields.Title: "Pay the rent" }]);
    Check("edited on both sides, the later one wins",
      Plan([open with { Fields = F("Rent!", dueToday), Changed = nowUtc }], [Mirror(5, F("Pay the rent", dueToday), later, stamped: false)]) is [WriteReminder { Fields.Title: "Rent!" }]);
    Check("edited at the same moment, Donetick wins",
      Plan([open with { Fields = F("Rent!", dueToday), Changed = later }], [Mirror(5, F("Pay the rent", dueToday), later, stamped: false)]) is [WriteReminder]);
    Check("a title blanked on the phone is put back",
      Plan([open], [Mirror(5, F("", dueToday), later, stamped: false)]) is [WriteReminder { Fields.Title: "Pay rent" }]);

    // --- The house list: same rules, a different set of tasks ---------------
    var mop = new SyncTask(7, F("Mop the kitchen", dueToday), earlier, true);
    var gutters = new SyncTask(8, F("Clear the gutters", null), earlier, true);
    Check("a dated house task is on the house list", Plan([mop], [], house: true) is [WriteReminder { TaskId: 7 }]);
    Check("a backlog house task is on the house list too",
      Plan([gutters], [], house: true) is [WriteReminder { TaskId: 8, Fields.Due: null }]);
    Check("the owner's own task stays off the house list", Plan([open], [], house: true) is []);
    Check("a task taken out of the house project leaves the house list",
      Plan([open], [Mirror(5, F("Pay rent", dueToday), earlier)], house: true) is [RemoveReminder]);
    Check("a house task in step with its reminder is left alone",
      Plan([mop, gutters], [Mirror(7, F("Mop the kitchen", dueToday), later), Mirror(8, F("Clear the gutters", null), later)], house: true) is []);
    Check("a reminder added to the house list with no date stays a backlog task",
      Plan([], [Phone("H", F("Fix the gate", null), earlier)], house: true) is [Capture { Fields.Due: null }]);
    Check("a reminder added to the house list keeps the date it was given",
      Plan([], [Phone("H", F("Fix the gate", dueTomorrow), earlier)], house: true) is [Capture { Fields.Due: var houseDue }] && houseDue == dueTomorrow);
    Check("a tick on an undated house task completes it",
      Plan([gutters], [Mirror(8, F("Clear the gutters", null), later, completed: true)], house: true) is [CompleteTask { TaskId: 8 }]);
    Check("a date given to a backlog house task on a phone reaches Donetick",
      Plan([gutters], [Mirror(8, F("Clear the gutters", dueTomorrow), later, stamped: false)], house: true) is [UpdateTask { DueChanged: true }]);
    Check("a house task made undated in Donetick keeps its reminder, without the date",
      Plan([gutters with { Changed = nowUtc }], [Mirror(8, F("Clear the gutters", dueToday), later)], house: true)
        is [WriteReminder { TaskId: 8, Fields.Due: null }]);

    var backlogText = Vtodo.Render(8, gutters.Fields, "https://example.invalid/chores/8", startUtc, ToUtc, alert: false);
    Check("an undated reminder has no due date", !backlogText.Contains("DUE") && backlogText.Contains("STATUS:NEEDS-ACTION\r\n"));
    Check("an undated reminder reads back as written",
      Vtodo.Parse(Vtodo.FileNameOf(8), "\"e\"", null, backlogText, eastern) is { EditedOnPhone: false } backlogBack && backlogBack.Fields == gutters.Fields);
    var quietText = Vtodo.Render(12, timed, "https://example.invalid/chores/12", startUtc, ToUtc, alert: false);
    Check("a timed reminder on the house list has its time and no alert",
      quietText.Contains("DUE:20270104T200000Z\r\n") && !quietText.Contains("VALARM"));
    Check("the alert is not part of what makes a reminder edited",
      Vtodo.Parse(Vtodo.FileNameOf(12), "\"e\"", null, quietText, eastern) is { EditedOnPhone: false });

    // Turning a list's alerts on or off reaches the reminders already written.
    var dishes = new SyncTask(9, F("Do the dishes", new Due(monday, new TimeOnly(21, 0))), earlier, true);
    var quietReminder = Mirror(9, dishes.Fields, later);
    var loudReminder = quietReminder with { Alerts = true };
    Check("a timed reminder written silent is rewritten once the list alerts",
      Plan([dishes], [quietReminder], house: true, alerts: true) is [WriteReminder { TaskId: 9, Replacing: "\"m\"" }]);
    Check("a timed reminder written with an alert is rewritten once the list is silent",
      Plan([dishes], [loudReminder], house: true, alerts: false) is [WriteReminder { TaskId: 9 }]);
    Check("a timed reminder that already matches the list is left alone",
      Plan([dishes], [loudReminder], house: true, alerts: true) is [] && Plan([dishes], [quietReminder], house: true, alerts: false) is []);
    Check("an untimed reminder has no alert to correct",
      Plan([mop], [Mirror(7, mop.Fields, later)], house: true, alerts: true) is []);
    Check("a reminder's alert is read back",
      Vtodo.Parse(Vtodo.FileNameOf(12), "\"e\"", null, timedText, eastern) is { Alerts: true }
        && Vtodo.Parse(Vtodo.FileNameOf(12), "\"e\"", null, quietText, eastern) is { Alerts: false });

    // A timed house task on a silent list: the event alerts, because its reminder does not.
    var nine = At(4, 21, 0);
    Check("a timed house task's event alerts at its own time",
      Rules.Place(At(4, 12, 0), nine, longAgo, true, alertAtOwnTime: true) == new Placement(nine, true));
    Check("a timed task's event is silent at its own time otherwise",
      Rules.Place(At(4, 12, 0), nine, longAgo, true) == new Placement(nine, false));
    Check("a timed house task rolls like any other once its time has passed",
      Rules.Place(At(4, 21, 40), nine, longAgo, true, alertAtOwnTime: true) == new Placement(At(4, 21, 30), false));

    // --- The task link ------------------------------------------------------
    const string iPhone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_7 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/27.0 Mobile/15E148 Safari/604.1";
    const string iPod = "Mozilla/5.0 (iPod touch; CPU iPhone OS 15_8 like Mac OS X) AppleWebKit/605.1.15";
    const string mac = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/27.0 Safari/605.1.15";
    const string iPad = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/27.0 Mobile/15E148 Safari/604.1";
    const string android = "Mozilla/5.0 (Linux; Android 14; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Mobile Safari/537.36";
    Check("an iPhone gets the app page", TaskLinks.GetsAppPage(iPhone));
    Check("an iPod gets the app page", TaskLinks.GetsAppPage(iPod));
    Check("a Mac is sent to the web", !TaskLinks.GetsAppPage(mac));
    Check("an iPad, which says it is a Mac, is sent to the web", !TaskLinks.GetsAppPage(iPad));
    Check("an Android phone is sent to the web", !TaskLinks.GetsAppPage(android));
    Check("no user agent is sent to the web", !TaskLinks.GetsAppPage("") && !TaskLinks.GetsAppPage(null));

    Check("a task id is read", TaskLinks.TryParseId("12", out var parsed) && parsed == 12);
    string[] notIds = ["", "abc", "12a", "-1", "+1", " 1", "1 ", "1.0", "\u0661\u0662"];
    Check("a non-numeric id is refused", notIds.All(bad => !TaskLinks.TryParseId(bad, out _)));
    Check("an over-long id is refused",
      TaskLinks.TryParseId(new string('9', TaskLinks.MaxIdDigits), out _) && !TaskLinks.TryParseId(new string('1', TaskLinks.MaxIdDigits + 1), out _));

    const string donetickWeb = "https://donetick.example.invalid";
    const string linkBase = "https://link.example.invalid";
    var oldLink = TaskLinks.For(null, donetickWeb, 12);
    var newLink = TaskLinks.For(linkBase, donetickWeb, 12);
    Check("without a task link address a link is the web page", oldLink == $"{donetickWeb}/chores/12");
    Check("with one, a link is its /open/ page", newLink == $"{linkBase}/open/12");

    var page = OpenPage.Render(12, oldLink);
    Check("the page offers the app and the web page",
      page.Contains("href=\"donetick://chores/12\"") && page.Contains($"href=\"{oldLink}\""));
    Check("the app link never completes a task", !page.Contains("auto_complete"));

    var payRent = new SyncTask(12, F("Pay rent", dueToday), earlier, false);
    var linked = Mirror(12, payRent.Fields, later) with { Url = oldLink };
    List<SyncAction> Relink(Reminder reminder, string wanted) =>
      Sync.Plan([payRent], [reminder], nowUtc, monday, noCaptures, noTicks, link: _ => wanted);
    Check("a reminder with the old link is rewritten", Relink(linked, newLink) is [WriteReminder { TaskId: 12, Replacing: "\"m\"" }]);
    Check("a reminder with the redirect link goes back when the setting is removed",
      Relink(linked with { Url = newLink }, oldLink) is [WriteReminder { TaskId: 12 }]);
    var editedLinked = linked with { WrittenHash = F("Pay the rent", dueToday).Hash };
    var unstampedLinked = linked with { WrittenHash = null };
    Check("a reminder with the old link is rewritten after a phone edit too",
      editedLinked.EditedOnPhone && Relink(editedLinked, newLink) is [WriteReminder { TaskId: 12, Replacing: "\"m\"" }]);
    Check("a reminder with the old link and no hash is rewritten",
      unstampedLinked.EditedOnPhone && Relink(unstampedLinked, newLink) is [WriteReminder { TaskId: 12, Replacing: "\"m\"" }]);
    Check("a reminder with the right link is left alone", Relink(linked with { Url = newLink }, newLink) is []);
    Check("a reminder with no link, or another one, is left alone",
      Relink(linked with { Url = null }, newLink) is [] && Relink(linked with { Url = "https://example.invalid/notes" }, newLink) is []);
    Check("a reminder's link is read back",
      Vtodo.Parse(Vtodo.FileNameOf(12), "\"e\"", null, Vtodo.Render(12, timed, newLink, startUtc, ToUtc), eastern)?.Url == newLink);

    return new Result(passed, failures);
  }
}
