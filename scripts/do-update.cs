#!/usr/bin/dotnet run

#:package ProcessX@2.0.0

using static ProcessX.Zx;

// Runs every `Update.cs` under kubernetes/. Each one is a file-based dotnet app
// that regenerates part of the tree -- passwords in components/postgres, the
// shared ConfigMaps in components/common, the Tailscale service list in
// apps/tailscale-system/services. Invoked by `mise run update`.
//
// Children are invoked PLAINLY, with no secret-resolution wrapper. The
// `update` task runs this whole script under `fnox exec`, so the
// environment already carries resolved values and every child inherits them --
// one resolution per run rather than one per script.
//
// This deliberately does NOT use `op run`, which is what it did in
// equestria-cluster. That repo's secrets were all `op://` literals; here every
// secret in .config/fnox.toml names its own provider (openbao, sops, ...) and
// `fnox exec` is the wrapper. Hardcoding a backend here would undo that.
//
// Order is sorted rather than filesystem order: these scripts mint credentials,
// and a run that regenerates them in a different sequence each time is much
// harder to reason about when one of them fails halfway.

var scripts = Directory
  .EnumerateFiles("kubernetes", "Update.cs", SearchOption.AllDirectories)
  .Order(StringComparer.Ordinal)
  .ToList();

if (scripts.Count == 0)
{
  Console.Error.WriteLine("do-update: no Update.cs found under kubernetes/ -- run this from the repo root.");
  return 1;
}

var failures = new List<string>();

foreach (var item in scripts)
{
  Console.WriteLine($"Processing: {item}");

  // Inherit(): the child writes straight to this console, stdout and stderr
  // alike, so nothing has to be drained and a failing child's error output is
  // never lost. NoThrow(): a non-zero exit is recorded below, not thrown.
  var result = await run($"dotnet run {item}").Inherit().NoThrow();
  if (result.ExitCode != 0)
  {
    failures.Add($"{item} (exit {result.ExitCode})");
  }
}

if (failures.Count > 0)
{
  Console.Error.WriteLine($"\ndo-update: {failures.Count} of {scripts.Count} update script(s) failed:");
  foreach (var failure in failures)
  {
    Console.Error.WriteLine($"  {failure}");
  }
  return 1;
}

Console.WriteLine($"\ndo-update: {scripts.Count} update script(s) completed.");
return 0;
