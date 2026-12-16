using System.Diagnostics;
using Monitor.App.Infrastructure.System;

if (args.Contains("--fixture"))
{
    Thread.Sleep(TimeSpan.FromSeconds(30));
    return;
}

var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)) + Path.DirectorySeparatorChar;
var fixtureRoot = Path.GetFullPath(Path.Combine(baseDir, "fixtures", Guid.NewGuid().ToString("N")));
if (!fixtureRoot.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Fixture path is outside the test output directory.");

var passed = 0;
var failed = 0;
var processNames = new Dictionary<int, string> { [1] = "AweSun", [2] = "AweSun" };
foreach (var (description, readPath, expected) in new (string, Func<int, string?>, string)[]
{
    ("readable paths without agent", _ => @"C:\Oray\AweSun\AweSun.exe", "not_found"),
    ("path unavailable", _ => null, "path_unavailable"),
    ("access denied is distinct from no agent", _ => throw new System.ComponentModel.Win32Exception(5), "path_unavailable"),
    ("readable agent takes precedence over unavailable paths", pid => pid == 1 ? null : @"C:\Oray\AweSun\agent\AweSun.exe", "matched")
})
{
    var actual = ProcessDetector.ReadSunloginAgentStatus(processNames, readPath);
    var ok = actual == expected;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {description}: {actual}");
    if (ok) passed++; else failed++;
}

try
{
    foreach (var (description, relativeDirectory, executableName, expected) in new[]
    {
        ("legacy installation", @"SunloginClient\agent", "AweSun.exe", true),
        ("observed alternate installation", @"AweSun\agent", "AweSun.exe", true),
        ("case-insensitive alternate installation", @"AwEsUn\AgEnT", "AweSun.exe", true),
        ("unrelated agent directory", @"Other\agent", "AweSun.exe", false),
        ("agent backup directory", @"AweSun\agent-backup", "AweSun.exe", false),
        ("alternate path with guard executable", @"AweSun\agent", "awesun_guard.exe", false)
    })
    {
        var directory = Path.Combine(fixtureRoot, description.Replace(' ', '_'), relativeDirectory);
        Directory.CreateDirectory(directory);
        foreach (var file in new[] { "SunloginDetection.dll", "SunloginDetection.deps.json", "SunloginDetection.runtimeconfig.json" })
            File.Copy(Path.Combine(baseDir, file), Path.Combine(directory, file));
        var fixture = Path.Combine(directory, executableName);
        File.Copy(Environment.ProcessPath!, fixture);

        using var child = Process.Start(new ProcessStartInfo(fixture, "--fixture") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            if (child.WaitForExit(150)) throw new InvalidOperationException($"Fixture exited early: {child.ExitCode}");
            var result = new ProcessDetector().Detect();
            if (result.ErrorMessage != null) throw new InvalidOperationException(result.ErrorMessage);
            var actual = result.MatchedSignals.Contains("sunlogin:process");
            var ok = actual == expected && (result.SunloginAgentStatus == "matched") == expected;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {description}: process signal={actual}, agent={result.SunloginAgentStatus}");
            if (ok) passed++; else failed++;
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            child.WaitForExit();
        }
    }
}
finally
{
    if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, recursive: true);
}

Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
if (failed > 0) Environment.ExitCode = 1;
