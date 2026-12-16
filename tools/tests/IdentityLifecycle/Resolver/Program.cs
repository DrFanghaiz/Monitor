using Monitor.App.Infrastructure.System;

int passed = 0, failed = 0;
void Check(bool condition, string name)
{
    if (condition) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name); }
}
foreach (int count in new[] { -1, 0, 1, 2 })
{
    var resolver = new PeerIdentityResolver();
    UuControllerUi.Current = new("Controller", count, null);
    var candidates = resolver.ResolveUuUiOnly();
    Check(candidates.All(c => !c.IsConfirmed && c.DeviceId == ""), $"count {count}: display names never identify a device");
    Check(count == 1 ? candidates.Single().DeviceName == "Controller" : candidates.Count == 0,
        $"count {count}: only the single visible name is displayed");
    Check(resolver.HasUuConflict == (count > 1), $"count {count}: multiple controllers veto attribution");
}
UuControllerUi.Current = null;
Check(new PeerIdentityResolver().ResolveUuUiOnly().Count == 0, "missing evidence leaves UU unrecognized");
Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;
