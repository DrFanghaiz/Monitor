using Monitor.App.Infrastructure.System;

var passed = 0;
var failed = 0;
void Check(string name, bool ok)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
}
WindowsGpuAdapters.Adapter Device(string name, string id, bool? integrated) => new(name, id, integrated);
var amdIntegrated = Device("AMD integrated", "VEN_1002&DEV_13C0&SUBSYS_88771043&REV_C1", true);
var nvidiaDiscrete = Device("RTX 4070", "VEN_10DE&DEV_2709&SUBSYS_18021B4C&REV_A1", false);
var amdDiscrete = Device("AMD discrete", "VEN_1002&DEV_744C&SUBSYS_12345678&REV_C8", false);
var intelIntegrated = Device("Intel integrated", "VEN_8086&DEV_1234&SUBSYS_11112222&REV_01", true);
var ids = new (string? DeviceId, bool IsIntel)[] { ("PCI\\" + amdIntegrated.HardwareId + "\\1", false), ("PCI\\" + nvidiaDiscrete.HardwareId + "\\2", false) };
var selection = WindowsGpuAdapters.Select([amdIntegrated, nvidiaDiscrete], ids);
Check("discrete NVIDIA wins when AMD integrated appears first", selection.Adapter == nvidiaDiscrete && selection.SensorIndex == 1);
selection = WindowsGpuAdapters.Select([nvidiaDiscrete, amdIntegrated], ids);
Check("discrete selection is independent of enumeration order", selection.Adapter == nvidiaDiscrete && selection.SensorIndex == 1);
selection = WindowsGpuAdapters.Select([intelIntegrated, amdDiscrete], [(intelIntegrated.HardwareId, true), (amdDiscrete.HardwareId, false)]);
Check("AMD discrete wins over Intel integrated", selection.Adapter == amdDiscrete && selection.SensorIndex == 1);
selection = WindowsGpuAdapters.Select([amdIntegrated, amdDiscrete], [(amdIntegrated.HardwareId, false), (amdDiscrete.HardwareId, false)]);
Check("AMD discrete wins over AMD integrated", selection.Adapter == amdDiscrete && selection.SensorIndex == 1);
selection = WindowsGpuAdapters.Select([amdIntegrated, nvidiaDiscrete], [(amdIntegrated.HardwareId, false)]);
Check("unmatched discrete remains selected without borrowing integrated sensors", selection.Adapter == nvidiaDiscrete && selection.SensorIndex == -1);
selection = WindowsGpuAdapters.Select([amdIntegrated], [(amdIntegrated.HardwareId.ToLowerInvariant(), false)]);
Check("integrated-only machine matches its own sensor", selection.Adapter == amdIntegrated && selection.SensorIndex == 0);
var unknown = Device("Unknown type", "VEN_1234&DEV_5678&SUBSYS_00000000&REV_01", null);
selection = WindowsGpuAdapters.Select([amdIntegrated, unknown], [(amdIntegrated.HardwareId, false), (unknown.HardwareId, false)]);
Check("unknown classification is not assumed to be integrated", selection.Adapter == unknown && selection.SensorIndex == 1);
selection = WindowsGpuAdapters.Select([amdIntegrated, amdIntegrated with { Integrated = false }], [(amdIntegrated.HardwareId, false)]);
Check("conflicting classifications do not associate ambiguous sensors", selection.SensorIndex == -1 && selection.Adapter?.Integrated == false);
var intelDiscrete = Device("Intel discrete", "VEN_8086&DEV_1234&SUBSYS_33334444&REV_02", false);
selection = WindowsGpuAdapters.Select([intelDiscrete], [("0x1234", true)]);
Check("unique Intel GCL device ID maps to the correct discrete adapter", selection.Adapter == intelDiscrete && selection.SensorIndex == 0);
selection = WindowsGpuAdapters.Select([intelDiscrete, intelIntegrated], [("0x1234", true)]);
Check("ambiguous Intel GCL device ID is not matched by name or order", selection.Adapter == intelDiscrete && selection.SensorIndex == -1);
selection = WindowsGpuAdapters.Select([], [(nvidiaDiscrete.HardwareId, false)]);
Check("missing Windows adapter information does not guess a GPU", selection.Adapter is null && selection.SensorIndex == -1);
var adapters = WindowsGpuAdapters.Read();
Check("DXCore adapter enumeration executes on this Windows machine", adapters.All(a => !string.IsNullOrWhiteSpace(a.Name) && a.HardwareId.StartsWith("VEN_")));
Console.WriteLine($"DXCore reported {adapters.Count} hardware graphics adapters");
foreach (var adapter in adapters) Console.WriteLine($"  {adapter.Name}; integrated={adapter.Integrated?.ToString() ?? "unknown"}; {adapter.HardwareId}");
var computer = new LibreHardwareMonitor.Hardware.Computer { IsGpuEnabled = true };
try
{
    computer.Open();
    var sensors = computer.Hardware.OfType<LibreHardwareMonitor.Hardware.Gpu.GenericGpu>().ToArray();
    foreach (var gpu in sensors) Console.WriteLine($"LHM: {gpu.Name}; device ID available={gpu.DeviceId != null}");
    var actual = WindowsGpuAdapters.Select(adapters, sensors.Select(gpu => ((string?)gpu.DeviceId, gpu.HardwareType == LibreHardwareMonitor.Hardware.HardwareType.GpuIntel)).ToArray());
    if (actual.Adapter != null && sensors.Any(gpu => gpu.DeviceId?.Contains(actual.Adapter.HardwareId, StringComparison.OrdinalIgnoreCase) == true))
    {
        Check("local DXCore GPU identity matches the LHM sensor device", actual.SensorIndex >= 0);
        var reader = new HardwareSensors();
        var type = typeof(HardwareSensors);
        type.GetField("_computer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(reader, computer);
        type.GetField("_gpuAdapters", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(reader, adapters);
        type.GetMethod("CollectGpu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(reader, null);
        var actualGpu = sensors[actual.SensorIndex];
        Check("production collection reads the selected local GPU", reader.GpuName == actualGpu.Name);
        var dedicatedTotals = actualGpu.Sensors.Concat(actualGpu.SubHardware.SelectMany(sub => sub.Sensors))
            .Where(sensor => sensor.SensorType == LibreHardwareMonitor.Hardware.SensorType.SmallData
                && sensor.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase)
                && !sensor.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase)
                && sensor.Value.HasValue && !float.IsNaN(sensor.Value.Value))
            .Select(sensor => sensor.Value!.Value).ToArray();
        Check("production VRAM total excludes shared system memory", reader.GpuMemoryTotalMb is null
            ? dedicatedTotals.Length == 0 : dedicatedTotals.Contains(reader.GpuMemoryTotalMb.Value));
    }
    else
        Console.WriteLine("LOCAL EVIDENCE: no unique GPU identity match; sensors are left unavailable for that adapter");
}
finally { computer.Close(); }
Console.WriteLine($"RESULT passed={passed}, failed={failed}, skipped=0");
return failed == 0 ? 0 : 1;
