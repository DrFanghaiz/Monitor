using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;
using Monitor.App.Models;

namespace Monitor.App.Infrastructure.System;

/// <summary>
/// 实时硬件指标：CPU 当前频率、温度、封装功耗。
/// 数据来自 LibreHardwareMonitorLib（MPL-2.0），它需要加载内核驱动读传感器，
/// 因此只有以管理员身份运行时才有值；非提权时所有读数返回 null，界面据此降级显示。
/// </summary>
public sealed class HardwareSensors : IDisposable
{
    private readonly object _lock = new();
    private Computer? _computer;
    private bool _opened;
    private bool _failed;
    private IReadOnlyList<WindowsGpuAdapters.Adapter> _gpuAdapters = [];

    public bool IsElevated { get; } = IsRunningAsAdmin();

    /// <summary>当前有效频率（MHz）：取各逻辑核当前时钟的平均值。</summary>
    public float? FrequencyMhz { get; private set; }

    /// <summary>温度（摄氏度）：优先“平均/封装”传感器，否则取各核最大值。</summary>
    public float? TemperatureC { get; private set; }

    /// <summary>封装功耗（W）。</summary>
    public float? PowerW { get; private set; }

    /// <summary>CPU 型号串，直接来自 LHM（例如 “Intel Core i5-12500H”）。</summary>
    public string? CpuName { get; private set; }
    /// <summary>逻辑核数量（LHM 里 CPU 下 Clock/Load 传感器的个数）。</summary>
    public int CoreCount { get; private set; }
    /// <summary>可用物理内存（MB）。</summary>
    public float? MemoryAvailableMb { get; private set; }
    /// <summary>已用物理内存（MB）。</summary>
    public float? MemoryUsedMb { get; private set; }

    /// <summary>显卡名称（例如 “NVIDIA GeForce RTX 4070”）；无独显/读不到时为空。</summary>
    public string? GpuName { get; private set; }
    /// <summary>显卡核心占用率（%）。</summary>
    public float? GpuLoadPercent { get; private set; }
    public float? GpuTemperatureC { get; private set; }
    public float? GpuPowerW { get; private set; }
    public float? GpuMemoryUsedMb { get; private set; }
    public float? GpuMemoryTotalMb { get; private set; }
    public IReadOnlyList<GpuReading> Gpus { get; private set; } = [];

    private static bool IsRunningAsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private bool EnsureOpen()
    {
        if (_failed) return false;
        if (_opened) return true;

        lock (_lock)
        {
            if (_opened) return true;
            if (_failed) return false;
            try
            {
                _computer = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = true,
                    IsMotherboardEnabled = false,
                    IsControllerEnabled = false,
                    IsStorageEnabled = false,
                    IsNetworkEnabled = false
                };
                _computer.Open();
                try { _gpuAdapters = WindowsGpuAdapters.Read(); }
                catch (Exception ex) when (ex is global::System.Runtime.InteropServices.COMException or DllNotFoundException or EntryPointNotFoundException)
                {
                    Serilog.Log.Warning(ex, "无法读取 Windows 显卡类型，显卡选择不可用");
                }
                _opened = true;
                return true;
            }
            catch (Exception ex)
            {
                // 驱动被拒/无权限时不要反复尝试，记一次就降级。
                _failed = true;
                Serilog.Log.Warning(ex, "硬件传感器不可用，频率/温度/功耗将显示为空");
                return false;
            }
        }
    }

    /// <summary>采样一次。失败不影响其它字段，调用方无条件继续。</summary>
    public void Update()
    {
        if (!IsElevated) return;          // 非管理员连驱动都加载不了，直接跳过
        if (!EnsureOpen()) return;

        try
        {
            float clockSum = 0;
            int clockCount = 0;
            float tempMax = float.MinValue;
            float? tempAverage = null;
            float? power = null;

            foreach (var hw in _computer!.Hardware)
            {
                if (hw.HardwareType != HardwareType.Cpu) continue;
                hw.Update();
                foreach (var sub in hw.SubHardware) sub.Update();

                foreach (var s in EnumerateSensors(hw))
                {
                    if (s.Value is not { } v || float.IsNaN(v)) continue;
                    switch (s.SensorType)
                    {
                        case SensorType.Clock:
                            clockSum += v;
                            clockCount++;
                            break;
                        case SensorType.Temperature:
                            if (s.Name.Contains("Average", StringComparison.OrdinalIgnoreCase) ||
                                s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                            {
                                tempAverage ??= v;
                            }
                            if (v > tempMax) tempMax = v;
                            break;
                        case SensorType.Power:
                            if (power == null ||
                                s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                            {
                                power = v;
                            }
                            break;
                    }
                }
            }

            FrequencyMhz = clockCount > 0 ? clockSum / clockCount : null;

            if (tempAverage.HasValue) TemperatureC = tempAverage;
            else if (tempMax > float.MinValue) TemperatureC = tempMax;
            else TemperatureC = null;

            PowerW = power;

            CollectCpuIdentity();
            CollectMemory();
            CollectGpu();
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "硬件传感一次采样失败");
        }
    }

    private void CollectCpuIdentity()
    {
        foreach (var hw in _computer!.Hardware)
        {
            if (hw.HardwareType != HardwareType.Cpu) continue;
            CpuName = hw.Name;
            // LHM 的 Clock 传感器个数并不等于逻辑核数（实测 12 线程的 i5-12400F 只给出 7 个），
            // 直接用系统口径，避免把 12 核显示成 7 核。
            CoreCount = Environment.ProcessorCount;
            return;
        }
        CoreCount = Environment.ProcessorCount;
    }

    private void CollectMemory()
    {
        MemoryAvailableMb = null;
        MemoryUsedMb = null;
        foreach (var hw in _computer!.Hardware)
        {
            if (hw.HardwareType != HardwareType.Memory) continue;
            hw.Update();
            foreach (var s in EnumerateSensors(hw))
            {
                // LHM 的内存以 GB 上报：Memory Used / Memory Available
                if (s.SensorType != SensorType.Data || s.Value is not { } gb) continue;
                if (s.Name.Contains("Available", StringComparison.OrdinalIgnoreCase)) MemoryAvailableMb = gb * 1024f;
                else if (s.Name.Contains("Used", StringComparison.OrdinalIgnoreCase)) MemoryUsedMb = gb * 1024f;
            }
            return;
        }
    }

    /// <summary>优先选择系统识别的独显，只读取设备身份匹配的传感器。</summary>
    private void CollectGpu()
    {
        GpuName = null;
        GpuLoadPercent = null;
        GpuTemperatureC = null;
        GpuPowerW = null;
        GpuMemoryUsedMb = null;
        GpuMemoryTotalMb = null;

        var gpus = _computer!.Hardware.OfType<GenericGpu>().ToArray();
        var (adapter, sensorIndex) = WindowsGpuAdapters.Select(_gpuAdapters, gpus.Select(gpu => ((string?)gpu.DeviceId, gpu.HardwareType == HardwareType.GpuIntel)).ToArray());
        var readings = new GpuReading[gpus.Length];
        for (var i = 0; i < gpus.Length; i++)
        {
            try { readings[i] = ReadGpu(gpus[i]); }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "显卡传感器采样失败");
                readings[i] = new(gpus[i].Name, null, null, null, null, null);
            }
        }
        Gpus = readings.Length != 0 ? readings
            : _gpuAdapters.Select(gpu => new GpuReading(gpu.Name, null, null, null, null, null)).ToArray();
        GpuName = adapter?.Name;
        if (sensorIndex < 0 && adapter is null && readings.Length == 1) sensorIndex = 0;
        if (sensorIndex < 0) return;

        var primary = readings[sensorIndex];
        GpuName = primary.Name;
        GpuLoadPercent = primary.Load;
        GpuTemperatureC = primary.Temperature;
        GpuPowerW = primary.Power;
        GpuMemoryUsedMb = primary.MemoryUsedMb;
        GpuMemoryTotalMb = primary.MemoryTotalMb;
    }

    private static GpuReading ReadGpu(GenericGpu gpu)
    {
        float? core = null, load = null, temperature = null, power = null, memoryUsed = null, memoryTotal = null;
        gpu.Update();
        foreach (var sub in gpu.SubHardware) sub.Update();

        foreach (var sensor in EnumerateSensors(gpu))
        {
            if (sensor.Value is not { } value || !float.IsFinite(value)) continue;
            switch (sensor.SensorType)
            {
                case SensorType.Load when sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase):
                    core ??= value;
                    break;
                case SensorType.Load:
                    load ??= value;
                    break;
                case SensorType.Temperature when sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase):
                    temperature ??= value;
                    break;
                case SensorType.Power:
                    power ??= value;
                    break;
                case SensorType.SmallData when sensor.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase)
                                               && !sensor.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase):
                    memoryUsed = value;
                    break;
                case SensorType.SmallData when sensor.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase)
                                               && !sensor.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase):
                    memoryTotal = value;
                    break;
            }
        }
        return new GpuReading(gpu.Name, core ?? load, temperature, power, memoryUsed, memoryTotal);
    }

    private static IEnumerable<ISensor> EnumerateSensors(IHardware hw)
    {
        foreach (var s in hw.Sensors) yield return s;
        foreach (var sub in hw.SubHardware)
            foreach (var s in sub.Sensors) yield return s;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _computer?.Close(); } catch { }
            _computer = null;
            _opened = false;
        }
    }
}
