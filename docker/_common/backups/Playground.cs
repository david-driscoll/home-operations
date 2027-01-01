#:sdk Microsoft.NET.Sdk
#:package SSH.NET@2026.0.1
#:package CliWrap@3.12.1
#:package Dumpify@0.8.0
#:package 1Password.Connect.Sdk@1.0.4
#:package Microsoft.Extensions.Hosting@11.0.1
#:package NCronJob@5.0.1
#:package Humanizer.Core@*
#:package System.Reactive@7.0.0

using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
using System.Text.Json.Serialization;
using CliWrap;
using CliWrap.Buffered;
using Dumpify;
using Humanizer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NCronJob;
using OnePassword.Connect.Sdk;
using OnePassword.Connect.Sdk.Models;
using Renci.SshNet.Common;

var httpClient = new HttpClient();

// 1Password Connect is only needed by a job that names a secret (a b2 or s3
// backend), and none does: every job BackupPlanDirector writes is sftp or
// local. Resolving the vault eagerly at startup made the whole copy tier depend
// on Connect being up -- and on it existing at all, which stops being true once
// the OpenBao migration retires it. So the client and the vault lookup happen on
// first use. A failed lookup stays failed until the service restarts, which it
// does whenever the jobs directory changes.
var onePassword = new Lazy<Task<(OnePasswordConnectClient Client, string VaultId)>>(async () =>
{
    var client = new OnePasswordConnectClient(
        Environment.GetEnvironmentVariable("CONNECT_TOKEN") ?? throw new InvalidOperationException("A backup job names a 1Password secret, but CONNECT_TOKEN is not set"),
        Environment.GetEnvironmentVariable("CONNECT_HOST") ?? throw new InvalidOperationException("A backup job names a 1Password secret, but CONNECT_HOST is not set")
    );
    var vault = ( await client.GetVaultsAsync($"name eq \"Eris\"") ).Single();
    return (client, vault.Id);
});
// var lunaDockge = await GetItemByTitle(client, vault.Id, "DockgeLxc: Luna");
// var alphaSiteDockge = await GetItemByTitle(client, vault.Id, "DockgeLxc: Alpha Site");

async IAsyncEnumerable<RCloneJob> GetRCloneJobs()
{
    var jobs = Directory.EnumerateFiles("/jobs", "*.json")
    .ToAsyncEnumerable()
    .SelectMany(path =>
    {
        try
        {
            var content = System.IO.File.ReadAllText(path);
            var key = Path.GetFileNameWithoutExtension(path);
            var value = System.Text.Json.JsonSerializer.Deserialize(content, LocalContext.Default.ImmutableArrayBackupTask)!;
            return value;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error processing job file {path}: {ex.Message}");
            return [];
        }
    });
    await foreach (var value in jobs)
    {
        RCloneJob result;
        try
        {
            var sourceBackend = await CreateBackend("source", value.SourceType, value.Source, value.SourceSecret);
            var destinationBackend = await CreateBackend("destination", value.DestinationType, value.Destination, value.DestinationSecret);

            result = new RCloneJob(
                value.Name,
                value.Schedule,
                value.Token,
                sourceBackend,
                destinationBackend
            );
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error processing job file {value.Name}: {ex.Message}");
            continue;
        }
        yield return result;
    }
}

async Task<RCloneBackend> CreateBackend(string name, string type, string path, string? secret)
{
    FullItem? secretItem = null;
    if (secret is { Length: > 0 })
    {
        Console.WriteLine($"Fetching secret item '{secret}' for {name} backend");
        var (client, vaultId) = await onePassword.Value;
        secretItem = await GetItemByTitle(client, vaultId, secret);
    }
    return type switch
    {
        "local" => new LocalBackend(name, path),
        "sftp" => new SftpBackend(name, path[0..path.IndexOf('/')], path[path.IndexOf('/')..]),
        "b2" => new B2Backend(name, secretItem!.GetField("bucket").Value!, path, secretItem!.GetField("username").Value!, secretItem!.GetField("credential").Value!),
        "s3" => path.Split('/') is { } parts ? new S3Backend(name, secretItem!.GetField("endpoint").Value!, parts[0], "/" + string.Join('/', parts.Skip(1)), secretItem!.GetField("username").Value!, secretItem!.GetField("password").Value!) : throw new InvalidOperationException("Invalid S3 path format"),
        _ => throw new InvalidOperationException($"Unknown backend type: {type}"),
    };
}

while (true)
{
    using var cts = new CancellationTokenSource();

    using var watcher = new FileSystemWatcher("/jobs", "*.json")
    {
        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        IncludeSubdirectories = false,
        EnableRaisingEvents = true,
    };

    void TriggerRestart(object sender, FileSystemEventArgs e)
    {
        Console.WriteLine($"Jobs directory changed ({e.ChangeType}: {e.Name}), restarting in 1h...");
        cts.CancelAfter(TimeSpan.FromHours(1));
    }

    watcher.Changed += TriggerRestart;
    watcher.Created += TriggerRestart;
    watcher.Deleted += TriggerRestart;
    watcher.Renamed += TriggerRestart;

    var builder = Host.CreateApplicationBuilder(args);
    var jobs = GetRCloneJobs().GroupBy(z => z.Schedule);
    var hasJob = await jobs.AnyAsync();
    await foreach (var grouping in jobs)
    {
        var dele = CreateJobDelegate(grouping, cts.Token);
        // instant run for now.
        await dele();
        builder.Services.AddNCronJob(dele, grouping.Key);
    }

    var app = builder.Build();
    if (hasJob)
    {
        await app.UseNCronJobAsync();
    }
    else
    {
        Console.WriteLine("No backup jobs found.");
    }

    try
    {
        await app.RunAsync(cts.Token);
    }
    catch (OperationCanceledException) { }
    finally
    {
        await app.StopAsync();
    }

    Console.WriteLine("Restarting due to jobs directory change...");
}

// Two copies run at a time. The limit is a semaphore rather than Merge(2)
// because a job waiting to retry must give its slot back: with Merge(2) one
// failing job would sit on half the runner for the whole backoff.
//
// `restart` is the token that ends this pass of the jobs loop above. A retry
// still waiting when the jobs directory changes is dropped -- the restarted
// runner's instant run copies every job again -- rather than racing it.
Func<Task> CreateJobDelegate(IEnumerable<RCloneJob> jobs, CancellationToken restart)
{
    var slots = new SemaphoreSlim(CopyRetry.Concurrency);
    return () =>
    {
        return jobs.ToObservable()
            .Select(job => Observable.FromAsync(() => RcloneWithRetries(job, slots, restart)))
            .Delay(TimeSpan.FromSeconds(2))
            .Merge()
            .ToTask();
    };
}

/// <summary>
/// Runs a copy job, and runs it again after a backoff when rclone fails.
///
/// WHY THIS EXISTS. Each job ran once per day (plus once at startup). A
/// source host that was rebooting, stalled, or briefly unresolvable at that
/// moment turned into a missed day: the job reported failure and nothing
/// tried again until the next night. The retries cover a reboot or a DNS
/// blip; a failure that outlasts them is real and is reported as before.
///
/// Only the LAST failed attempt reports to Gatus, so a retry that succeeds is
/// not paged as an outage. A copy that succeeded into a snapshot-less repo
/// (DescribeSnapshotlessRepo) is not retried: the source is empty, and copying
/// it again ten minutes later changes nothing.
/// </summary>
static async Task RcloneWithRetries(RCloneJob job, SemaphoreSlim slots, CancellationToken restart)
{
    for (var attempt = 1; ; attempt++)
    {
        var lastAttempt = attempt >= CopyRetry.Attempts;
        bool failed;
        try
        {
            await slots.WaitAsync(restart);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"{job.Name}: jobs changed before it started; the restarted runner copies it");
            return;
        }
        try
        {
            failed = await Rclone(job, reportFailure: lastAttempt);
        }
        finally
        {
            slots.Release();
        }
        if (!failed || lastAttempt)
        {
            return;
        }

        var backoff = CopyRetry.Backoff * attempt;
        Console.WriteLine($"{job.Name} failed on attempt {attempt}/{CopyRetry.Attempts}, trying again in {backoff.Humanize()}");
        try
        {
            await Task.Delay(backoff, restart);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"{job.Name}: jobs changed during the backoff; the restarted runner copies it");
            return;
        }
    }
}

/// <summary>
/// Runs one rclone sync and reports it. Returns true when rclone failed (a
/// non-zero exit, or no exit at all), which is the case worth retrying. A
/// failure is reported only when <paramref name="reportFailure"/> is set;
/// a success, or a failed verification, is always reported.
/// </summary>
static async Task<bool> Rclone(RCloneJob job, bool reportFailure)
{
    var output = new StringBuilder();
    var error = new StringBuilder();
    CommandResult? item = null;
    Console.WriteLine($"Starting Rclone job {job.Name}");
    try
    {
        item = await Cli.Wrap(Path.Combine("/workspace", "rclone"))
        // Load-bearing: CliWrap's DEFAULT validation THROWS on a non-zero exit,
        // which lands in the catch below with `item` still null — and the
        // ReportUptime call is gated on an exit code existing. Net effect: a
        // FAILING job never reported failure at all; it just went silent until
        // the 25h Gatus heartbeat expired, with no error text anywhere. That is
        // exactly how sgc-volsync-authentik sat undiagnosed from 2026-08-23.
        // With validation off, a non-zero exit flows to ReportUptime as
        // success=false WITH rclone's own output attached.
        .WithValidation(CommandResultValidation.None)
        .WithStandardOutputPipe(PipeTarget.ToStringBuilder(output))
        .WithStandardErrorPipe(PipeTarget.ToStringBuilder(error))
        .WithEnvironmentVariables(
            job.Source.GetEnvironmentVariables()
            .Concat(job.Destination.GetEnvironmentVariables())
            .DistinctBy(kv => kv.Key)
            .ToDictionary(kv => kv.Key, kv => (string?)kv.Value)
        )
            .WithArguments(args =>
            args
            .Add("sync")
            .Add("--no-update-dir-modtime")
            .Add("--no-update-modtime")
            .Add("--delete-excluded")
            .Add("--log-level").Add("INFO")
            .Add(job.Source.GetRemotePath())
            .Add(job.Destination.GetRemotePath())
        ).ExecuteAsync();
        Console.WriteLine(output.ToString());
        Console.WriteLine(error.ToString());
    }
    catch (Exception ex)
    {
        ex.Dump($"Error running Rclone job {job.Name}");
        // ex.Dump();
        Console.WriteLine(output.ToString());
        Console.WriteLine(error.ToString());
    }

    Console.WriteLine($"{job.Name} exited with code {item?.ExitCode} in {item?.RunTime.Humanize()}");
    if (( item?.ExitCode ).HasValue)
    {
        // A ZERO EXIT MEANS RCLONE COPIED FAITHFULLY, NOT THAT THERE WAS
        // ANYTHING WORTH COPYING. See DescribeSnapshotlessRepo.
        var verificationError = item?.ExitCode == 0 ? DescribeSnapshotlessRepo(job) : null;
        if (verificationError is not null)
        {
            Console.WriteLine($"{job.Name} VERIFICATION FAILED: {verificationError}");
        }
        // sometimes this is exit code 139 (seg fault)
        if (item?.ExitCode == 0 || reportFailure)
        {
            await ReportUptime(job, output, error, item, verificationError);
        }
        else
        {
            Console.WriteLine($"{job.Name}: not reporting this failure, an attempt is left");
        }
    }

    return item?.ExitCode != 0;
}

/// <summary>
/// Returns a human-readable reason when a copy job "succeeded" into a restic
/// repository that holds no snapshots, or null when the destination looks real.
///
/// WHY THIS EXISTS. `rclone sync` of an empty or snapshot-less source exits 0 --
/// it copied everything there was, which was nothing. The copy tier reported
/// that as success=true, so the destination Gatus group went GREEN for
/// repositories that have never received a single snapshot. On 2026-09-20 the
/// `Backups: Luna` group showed 8/8 passes for all three *-dockge-docker-prune
/// plans and 4/4 for equestria-garage-outline while `Backups: Celestia` showed
/// 0/3 and 0/1 for the very same plans. Anyone triaging from the destination
/// group alone would have concluded those four were healthy.
///
/// This is the same reasoning the estate already applies to the postgres dump
/// heartbeats -- "restic cannot tell a fresh dump from a fortnight-old one" --
/// and to mirror.sh's empty-source guard. A copy of nothing is not a backup.
///
/// The check is filesystem-level and needs NO repository password: restic's
/// layout puts one file per snapshot under `snapshots/`, so an empty directory
/// there means zero snapshots. Every copy job's destination is a LocalBackend
/// (see BackupPlanDirector's destinationJobTasks, all
/// `destinationType: "local"`); anything else is left alone rather than guessed
/// at, so this can only ever add red, never hide it.
/// </summary>
static string? DescribeSnapshotlessRepo(RCloneJob job)
{
    if (job.Destination is not LocalBackend local)
    {
        return null;
    }

    var repo = local.Path;
    if (!Directory.Exists(repo))
    {
        return $"rclone reported success but the destination repository '{repo}' does not exist. Nothing was copied, so this plan protects nothing.";
    }

    var snapshots = System.IO.Path.Combine(repo, "snapshots");
    if (!Directory.Exists(snapshots))
    {
        return $"rclone reported success but '{snapshots}' does not exist, so the destination is not a restic repository. Check whether the SOURCE plan has ever produced a snapshot.";
    }

    if (!Directory.EnumerateFileSystemEntries(snapshots).Any())
    {
        return $"rclone reported success but the destination repository '{repo}' contains ZERO snapshots. The copy is faithful and the source is empty, so this plan protects nothing -- fix the source plan rather than this job.";
    }

    return null;
}

static async Task<FullItem> GetItemByTitle(OnePasswordConnectClient client, string vaultId, string title)
{
    var items = await client.GetVaultItemsAsync(vaultId, $"title eq \"{title}\"");
    var item = await client.GetVaultItemByIdAsync(vaultId, items.Single().Id);
    return item;
}

static async Task ReportUptime(RCloneJob job, StringBuilder output, StringBuilder error, CommandResult? item, string? verificationError = null)
{
    try
    {
        using var httpClient = new HttpClient();
        // A clean exit is necessary but NOT sufficient -- see
        // DescribeSnapshotlessRepo for why a successful copy of an empty
        // repository must not report green.
        var success = item?.ExitCode == 0 && verificationError is null;
        var uriBuilder = new UriBuilder($"$UPTIME_API_URL/api/v1/endpoints/{job.Token}/external");
        if (success)
        {
            uriBuilder.Query = $"success=true";
        }
        else if (verificationError is not null)
        {
            uriBuilder.Query = $"success=false&error={WebUtility.UrlEncode($"Copy job {job.Name}: {verificationError}\nrclone sync {job.Source.GetRemotePath()} {job.Destination.GetRemotePath()}")}";
        }
        else
        {
            uriBuilder.Query = $"success=false&error={WebUtility.UrlEncode($"Rclone job {job.Name} failed with exit code {item?.ExitCode}.\nrclone sync {job.Source.GetRemotePath()} {job.Destination.GetRemotePath()}\n{output}\n{error}")}";
        }
        // Gatus reads this with Go's time.ParseDuration, so the number and the
        // unit must agree. It used to send whole SECONDS labelled `ms`, which
        // made every copy look a thousand times faster than it was.
        if (item?.RunTime is { } runTime)
        {
            uriBuilder.Query += $"&duration={Convert.ToInt64(runTime.TotalMilliseconds):d}ms";
        }
        Console.WriteLine($"Reporting to Uptime API at {uriBuilder.Uri}");
        var request = new HttpRequestMessage(HttpMethod.Post, uriBuilder.Uri)
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", job.Token) }
        };
        var response = await httpClient.SendAsync(request);
        ( await response.Content.ReadAsStringAsync() ).Dump();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error reporting to Uptime API: {ex.Message}");
    }
}

abstract record RCloneBackend(string Remote, string Path)
{
    public abstract IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables();
    public abstract string GetRemotePath();
}
record SftpBackend(string Remote, string Host, string Path) : RCloneBackend(Remote, Path)
{
    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_TYPE", "sftp");
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_HOST", Host);
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_PORT", Host.Split(':') is { Length: 2 } parts ? parts[1] : "2022");
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_USER", "sftp");
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_KEY_FILE", "/keys/id_ed25519");
    }
    public override string GetRemotePath() => $"{Remote}:{Path}";
}
record B2Backend(string Remote, string Bucket, string Path, string KeyID, string KeySecret) : RCloneBackend(Remote, Path)
{
    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_TYPE", "b2");
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_ACCOUNT", KeyID);
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_KEY", KeySecret);
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_HARD_DELETE", "true");
    }

    public override string GetRemotePath() => $"{Remote}:{Bucket}/{Path}";
}

record S3Backend(string Remote, string Endpoint, string Bucket, string Path, string AccessKeyID, string SecretAccessKey) : RCloneBackend(Remote, Path)
{
    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_TYPE", "s3");
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_PROVIDER", "Rclone");
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_ENDPOINT", Endpoint);
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_ACCESS_KEY_ID", AccessKeyID);
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_SECRET_ACCESS_KEY", SecretAccessKey);
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_USE_MULTIPART_UPLOADS", "false");
    }

    public override string GetRemotePath() => $"{Remote}:{Bucket}/{Path.Trim('/')}";
}

record LocalBackend(string Remote, string Path) : RCloneBackend(Remote, Path)
{
    public override IEnumerable<KeyValuePair<string, string>> GetEnvironmentVariables()
    {
        yield return new KeyValuePair<string, string>($"RCLONE_CONFIG_{Remote.ToUpper()}_TYPE", "local");
    }

    public override string GetRemotePath() => $"{Remote}:{Path}";
}

[JsonSerializable(typeof(BackupTask))]
[JsonSerializable(typeof(ImmutableArray<BackupTask>))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
partial class LocalContext : JsonSerializerContext { }
record BackupTask(string Name, string Schedule, string SourceType, string Source, string? SourceSecret, string DestinationType, string Destination, string? DestinationSecret, string Token);
record RCloneJob(string Name, string Schedule, string Token, RCloneBackend Source, RCloneBackend Destination);

static class CopyRetry
{
    /// <summary>How many times a failing copy job runs before its failure is reported.</summary>
    public const int Attempts = 3;

    /// <summary>The wait after the first failure; each later one waits this much longer (10, then 20 minutes).</summary>
    public static readonly TimeSpan Backoff = TimeSpan.FromMinutes(10);

    /// <summary>Copies that run at once within one schedule.</summary>
    public const int Concurrency = 2;
}

static class RCloneBackendExtensions
{
    public static Field GetField(this FullItem item, string key)
    {
        return item.Fields.FirstOrDefault(z => z.Label == key) ?? throw new InvalidOperationException($"Field '{key}' not found in item '{item.Title}'");
    }

}
