using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Hhub.PluginContracts;
using Hhub.PluginSdk;
using Hhub.SystemMonitor;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

internal sealed class Backend : IPluginBackend
{
    private const double GiB = 1073741824;
    private readonly CancellationTokenSource _closing = new();
    private readonly ElevatedCpu _elevated = new();
    private readonly string _cpuName = ReadCpuName();
    private readonly Task<int?> _cpuCores = Task.Run(ReadCoreCount);
    private readonly uint _cpuThreads = GetActiveProcessorCount(0xffff);
    private Task? _sensorWorker;
    private Task<MemoryModules.Identity>? _memoryModules;
    private bool _authorizationRequested;
    private Task? _diskWorker;
    private Task? _networkWorker;
    private NetworkSample? _network;
    private SensorSnapshot _latest = new();
    private DiskSample[] _disks = [];
    private readonly Dictionary<string, (long Received, long Sent)> _previousAdapters = new();
    private long _previousNetworkTick;
    private Volume[] _volumes = [];
    private (ulong Kernel, ulong User, ulong Idle)? _previousCpu;
    private ProcessorPowerInfo[]? _processorPower;

    public bool BackgroundActivity => false;

    public Task<PluginTarget[]> DiscoverAsync()
    {
        if (_previousCpu is null && GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
            _previousCpu = (kernel, user, idle);
        _networkWorker ??= Task.Run(SampleNetworkAsync);
        return Task.FromResult<PluginTarget[]>([new("local.host", "此电脑", "function", "local", true)]);
    }

    public Task<Dictionary<string, JsonElement>> ReadAsync(string targetId)
    {
        _sensorWorker ??= Task.Run(SampleSensorsAsync);
        _diskWorker ??= Task.Run(SampleDisksAsync);
        _memoryModules ??= Task.Run(MemoryModules.Read);
        var modules = _memoryModules.IsCompletedSuccessfully ? _memoryModules.Result : default;
        var hardware = Volatile.Read(ref _latest);
        var privileged = _elevated.Latest;
        double? sensorClock = privileged?.Clock ?? hardware.Cpu?.Clock;
        double? clock = sensorClock ?? ReadWindowsClock();
        string clockSource = sensorClock is not null ? "libre-hardware-monitor"
            : clock is not null ? "windows-power-management" : "unavailable";
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        bool hasMemory = GlobalMemoryStatusEx(ref memory);
        var network = Volatile.Read(ref _network);

        return Task.FromResult(new Dictionary<string, JsonElement>
        {
            ["cpu.name"] = JsonSerializer.SerializeToElement(_cpuName),
            ["cpu.load"] = Numeric(ReadCpu()),
            ["cpu.cores"] = Numeric(_cpuCores.IsCompletedSuccessfully ? _cpuCores.Result : null),
            ["cpu.threads"] = Numeric(_cpuThreads > 0 ? _cpuThreads : null),
            ["cpu.temperature"] = Numeric(privileged?.Temperature ?? hardware.Cpu?.Temperature),
            ["cpu.clock"] = Numeric(clock),
            ["cpu.power"] = Numeric(privileged?.Power ?? hardware.Cpu?.Power),
            ["cpu.clock.source"] = JsonSerializer.SerializeToElement(clockSource),
            ["monitor.sensor.authorization"] = JsonSerializer.SerializeToElement(_elevated.Status),
            ["monitor.sensor.driver.download-url"] = JsonSerializer.SerializeToElement("https://pawnio.eu/"),
            ["monitor.sensor.authorization.request"] = JsonSerializer.SerializeToElement(_authorizationRequested),
            ["gpu.name"] = JsonSerializer.SerializeToElement(hardware.Gpu?.Name ?? ""),
            ["gpu.load"] = Numeric(hardware.Gpu?.Load),
            ["gpu.clock"] = Numeric(hardware.Gpu?.Clock),
            ["gpu.power"] = Numeric(hardware.Gpu?.Power),
            ["gpu.temperature"] = Numeric(hardware.Gpu?.Temperature),
            ["gpu.memory.temperature"] = Numeric(hardware.Gpu?.MemoryTemperature),
            ["gpu.memory.used"] = Numeric(hardware.Gpu?.MemoryUsed),
            ["gpu.memory.total"] = Numeric(hardware.Gpu?.MemoryTotal),
            ["memory.manufacturer"] = JsonSerializer.SerializeToElement(modules.Manufacturer ?? ""),
            ["memory.model"] = JsonSerializer.SerializeToElement(modules.Model ?? ""),
            ["memory.load"] = Numeric(hasMemory && memory.TotalPhysical > 0
                ? 100.0 * (memory.TotalPhysical - memory.AvailablePhysical) / memory.TotalPhysical : null),
            ["memory.used"] = Numeric(hasMemory ? (memory.TotalPhysical - memory.AvailablePhysical) / GiB : null),
            ["memory.total"] = Numeric(hasMemory ? memory.TotalPhysical / GiB : null),
            ["memory.clock"] = Numeric(hardware.MemoryClock),
            ["memory.temperature"] = Numeric(privileged?.MemoryTemperature ?? hardware.MemoryTemperature),
            ["network.download"] = Numeric(network?.Download),
            ["network.upload"] = Numeric(network?.Upload),
            ["storage.volumes"] = JsonSerializer.SerializeToElement(Volatile.Read(ref _volumes), PluginApi.Json),
            ["storage.disks"] = JsonSerializer.SerializeToElement(Volatile.Read(ref _disks), PluginApi.Json)
        });
    }

    private async Task SampleSensorsAsync()
    {
        int pawnIoError = ElevatedCpu.PawnIoAccessError();
        bool needsAuthorization = pawnIoError == 5 && !ElevatedCpu.IsAdministrator();
        if (pawnIoError is 2 or 3) _elevated.ReportDriverMissing();
        if (needsAuthorization && !_closing.IsCancellationRequested) _elevated.Start(_closing.Token);
        var computer = new Computer { IsCpuEnabled = !needsAuthorization, IsGpuEnabled = true };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            computer.Open();
            // LHM enumerates Intel graphics using its Intel CPU group.
            if (needsAuthorization && !computer.Hardware.Any(item => IsGpu(item.HardwareType)))
            {
                computer.IsGpuEnabled = false;
                computer.IsCpuEnabled = true;
                computer.IsGpuEnabled = true;
            }

            double? memoryClock = computer.SMBios?.MemoryDevices.Where(device => device.Size > 0
                && device.ConfiguredSpeed is > 0 and < ushort.MaxValue)
                .Select(device => (double?)device.ConfiguredSpeed).Min();
            Volatile.Write(ref _latest, ReadSensors(computer, memoryClock, !needsAuthorization));
            if (pawnIoError == 0 && !_closing.IsCancellationRequested)
                EnableMemorySensors(computer);

            while (await timer.WaitForNextTickAsync(_closing.Token).ConfigureAwait(false))
                Volatile.Write(ref _latest, ReadSensors(computer, memoryClock, !needsAuthorization));
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (Exception error) when (SensorUnavailable(error))
        { Console.Error.WriteLine($"Sensor initialization: {error.Message}"); }
        finally
        {
            try { computer.Close(); }
            catch (Exception error) when (SensorUnavailable(error))
            { Console.Error.WriteLine($"Sensor cleanup: {error.Message}"); }
        }
    }

    internal sealed record CpuSample(double? Temperature = null, double? Clock = null, double? Power = null);
    private sealed record GpuSample(string Name, double? Load, double? Clock, double? Power,
        double? Temperature, double? MemoryTemperature, double? MemoryUsed, double? MemoryTotal);
    private sealed record SensorSnapshot(CpuSample? Cpu = null, GpuSample? Gpu = null,
        double? MemoryClock = null, double? MemoryTemperature = null);

    private static SensorSnapshot ReadSensors(Computer computer, double? memoryClock, bool readCpu)
    {
        var hardware = computer.Hardware;
        var cpu = readCpu ? ReadCpuHardware(hardware) : new CpuSample();
        // LHM exposes AMD integrated graphics as GpuAmd. An adapter with dedicated VRAM
        // takes precedence, and the displayed readings always come from one adapter.
        var gpu = hardware.Where(item => IsGpu(item.HardwareType)).Select(ReadGpu)
            .OrderByDescending(sample => sample.MemoryTotal ?? 0)
            .ThenByDescending(sample => sample.Load.HasValue || sample.Temperature.HasValue)
            .FirstOrDefault();
        return new(cpu, gpu, memoryClock, ReadMemoryTemperature(hardware));
    }

    private static bool IsGpu(HardwareType type) => type is HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel;

    private static GpuSample ReadGpu(IHardware hardware)
    {
        ISensor[] sensors = UpdateSensors(hardware);
        return new(LimitName(hardware.Name),
            Sensor(sensors, SensorType.Load, "GPU Core", "GPU Total", "D3D 3D"),
            Sensor(sensors, SensorType.Clock, "GPU Core", "GPU"),
            Sensor(sensors, SensorType.Power, "GPU Package", "GPU Board Power", "GPU PPT", "GPU Total", "GPU Power"),
            Sensor(sensors, SensorType.Temperature, "GPU Core", "GPU Temperature"),
            Sensor(sensors, SensorType.Temperature, "GPU Memory Junction", "GPU Memory"),
            Vram(sensors, "GPU Memory Used", "D3D Dedicated Memory Used"),
            Vram(sensors, "GPU Memory Total", "D3D Dedicated Memory Total"));
    }

    private static double? Vram(ISensor[] sensors, params ReadOnlySpan<string> names) =>
        Sensor(sensors, SensorType.SmallData, names) / 1024 ?? Sensor(sensors, SensorType.Data, names);

    internal static CpuSample ReadCpuHardware(IList<IHardware> hardware)
    {
        var models = hardware.Where(item => item.HardwareType == HardwareType.Cpu)
            .Select(item => ReadCpuSensors(UpdateSensors(item))).ToArray();
        return new(models.Max(sample => sample.Temperature), models.Average(sample => sample.Clock),
            models.All(sample => sample.Power is not null) && models.Length > 0 ? models.Sum(sample => sample.Power) : null);
    }

    private static CpuSample ReadCpuSensors(ISensor[] sensors)
    {
        double? temperature = Sensor(sensors, SensorType.Temperature,
            "CPU Package", "Core (Tctl/Tdie)", "Core (Tdie)", "Core Average", "Core Max", "Core (Tctl)")
            ?? sensors.Where(sensor => sensor.SensorType == SensorType.Temperature
                && sensor.Name.Contains("Core #", StringComparison.OrdinalIgnoreCase)
                && !sensor.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase)
                && sensor.Value is { } degrees && float.IsFinite(degrees) && degrees > 0)
                .Select(sensor => (double?)sensor.Value).Max();
        double? power = Sensor(sensors, SensorType.Power, "CPU Package", "Package");
        // Some platforms report reference clocks when hardware reads fail.
        double? clock = temperature is null && power is null ? null
            : Sensor(sensors, SensorType.Clock, "Cores (Average)") ?? sensors.Where(sensor => sensor.SensorType == SensorType.Clock
                && sensor.Name.Contains("Core #", StringComparison.OrdinalIgnoreCase)
                && !sensor.Name.Contains("Effective", StringComparison.OrdinalIgnoreCase)
                && sensor.Value is { } mhz && float.IsFinite(mhz) && mhz > 0).Average(sensor => (double?)sensor.Value);
        return new(temperature, clock, power);
    }

    internal static double? ReadMemoryTemperature(IList<IHardware> hardware) =>
        hardware.Where(item => item.HardwareType == HardwareType.Memory)
            .SelectMany(UpdateSensors)
            .Where(sensor => sensor.SensorType == SensorType.Temperature && sensor.Index == 0
                && sensor.Value is { } degrees && float.IsFinite(degrees) && degrees > 0)
            .Select(sensor => (double?)sensor.Value).Max();

    internal static void EnableMemorySensors(Computer computer)
    {
        try { computer.IsMemoryEnabled = true; }
        catch (Exception error) when (SensorUnavailable(error))
        { Console.Error.WriteLine($"Memory sensor initialization: {error.Message}"); }
    }

    private static ISensor[] UpdateSensors(IHardware hardware)
    {
        try
        {
            hardware.Update();
            return hardware.Sensors;
        }
        catch (Exception error) when (SensorUnavailable(error))
        {
            Console.Error.WriteLine($"Sensor sample {hardware.Name}: {error.Message}");
            return [];
        }
    }

    internal static bool SensorUnavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or System.ComponentModel.Win32Exception or InvalidOperationException or TypeInitializationException or DllNotFoundException;

    private static double? Sensor(ISensor[] sensors, SensorType type, params ReadOnlySpan<string> names)
    {
        foreach (string name in names)
        {
            float? value = sensors.FirstOrDefault(sensor => sensor.SensorType == type && sensor.Name == name)?.Value;
            if (value is { } number && float.IsFinite(number) &&
                (number > 0 || number == 0 && type is SensorType.Load or SensorType.SmallData or SensorType.Data)) return number;
        }
        return null;
    }

    private static string ReadCpuName()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return LimitName(key?.GetValue("ProcessorNameString") as string ?? "");
    }

    internal static string LimitName(string name)
    {
        string label = name.Trim();
        return label.Length <= 256 ? label : label[..256];
    }

    private static int? ReadCoreCount()
    {
        const int relationProcessorCore = 0;
        uint bytes = 0;
        GetLogicalProcessorInformationEx(relationProcessorCore, 0, ref bytes);
        if (bytes == 0) return null;
        nint buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (!GetLogicalProcessorInformationEx(relationProcessorCore, buffer, ref bytes)) return null;
            int cores = 0;
            for (int offset = 0; offset < bytes;)
            {
                // Every SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX record starts with Relationship and Size.
                if (bytes - offset < 8) return null;
                int size = Marshal.ReadInt32(buffer, offset + 4);
                if (size < 8 || size > bytes - offset) return null;
                offset += size;
                cores++;
            }
            return cores > 0 ? cores : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private async Task SampleDisksAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        PhysicalDisk[] disks = [];
        long inventoryTick = 0;
        try
        {
            do
            {
                try
                {
                    var volumes = DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed)
                        .Select(ReadVolume).OfType<Volume>().Take(32).ToArray();
                    Volatile.Write(ref _volumes, volumes);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { System.Diagnostics.Trace.WriteLine(error); }
                if (inventoryTick == 0 || Stopwatch.GetElapsedTime(inventoryTick) >= TimeSpan.FromSeconds(30))
                {
                    disks = PhysicalDisk.Discover(_closing.Token) ?? disks;
                    inventoryTick = Stopwatch.GetTimestamp();
                }
                Volatile.Write(ref _disks, disks.Select(disk => disk.Sample()).ToArray());
            }
            while (await timer.WaitForNextTickAsync(_closing.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
    }

    private double? ReadCpu()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) return null;
        var previous = _previousCpu;
        _previousCpu = (kernel, user, idle);
        if (previous is not { } last || kernel < last.Kernel || user < last.User || idle < last.Idle) return null;
        double elapsed = (double)(kernel - last.Kernel) + (user - last.User);
        return elapsed > 0 ? Math.Clamp(100 * (1 - (idle - last.Idle) / elapsed), 0, 100) : null;
    }

    private double? ReadWindowsClock()
    {
        _processorPower ??= new ProcessorPowerInfo[checked((int)GetActiveProcessorCount(0xffff))];
        if (_processorPower.Length == 0
            || CallNtPowerInformation(11, 0, 0, _processorPower,
                checked((uint)(_processorPower.Length * Marshal.SizeOf<ProcessorPowerInfo>()))) != 0)
            return null;

        double total = 0;
        int available = 0;
        foreach (var processor in _processorPower)
        {
            if (processor.CurrentMHz == 0) continue;
            total += processor.CurrentMHz;
            available++;
        }
        return available > 0 ? total / available : null;
    }

    private sealed record NetworkSample(double? Download, double? Upload);

    private async Task SampleNetworkAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                var (download, upload) = ReadNetwork();
                Volatile.Write(ref _network, new NetworkSample(download, upload));
            }
            while (await timer.WaitForNextTickAsync(_closing.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        catch (NetworkInformationException) { }
    }

    private (double? Download, double? Upload) ReadNetwork()
    {
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(_previousNetworkTick, now).TotalSeconds;
        long received = 0, sent = 0;
        bool sampled = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || adapter.OperationalStatus != OperationalStatus.Up) continue;
            IPInterfaceStatistics counters;
            try { counters = adapter.GetIPStatistics(); }
            catch (NetworkInformationException) { continue; }
            seen.Add(adapter.Id);
            if (_previousAdapters.TryGetValue(adapter.Id, out var previous)
                && counters.BytesReceived >= previous.Received && counters.BytesSent >= previous.Sent)
            {
                received += counters.BytesReceived - previous.Received;
                sent += counters.BytesSent - previous.Sent;
                sampled = true;
            }
            _previousAdapters[adapter.Id] = (counters.BytesReceived, counters.BytesSent);
        }
        foreach (string id in _previousAdapters.Keys.Where(id => !seen.Contains(id)).ToArray()) _previousAdapters.Remove(id);
        _previousNetworkTick = now;
        return sampled && seconds > 0 ? (received * 0.000008 / seconds, sent * 0.000008 / seconds) : (null, null);
    }

    private sealed record Volume(string Name, double Used, double Total);
    private static Volume? ReadVolume(DriveInfo drive)
    {
        try
        {
            if (!drive.IsReady) return null;
            long total = drive.TotalSize;
            long free = drive.TotalFreeSpace;
            return new Volume(drive.Name, Math.Clamp(total - free, 0, total) / GiB, total / GiB);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // The current SDK has no nullable number. An empty sample means unavailable.
    private static JsonElement Numeric(double? value) =>
        JsonSerializer.SerializeToElement(value is { } number && double.IsFinite(number) ? new[] { number } : []);

    public Task WriteAsync(string targetId, string capabilityId, JsonElement value)
    {
        if (capabilityId != "monitor.sensor.authorization.request")
            throw new InvalidOperationException("monitor.read-only");
        _authorizationRequested = value.GetBoolean();
        if (_authorizationRequested && ElevatedCpu.PawnIoAccessError() == 5 && !ElevatedCpu.IsAdministrator())
            _elevated.Start(_closing.Token);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _closing.Cancel();
        try { await Task.WhenAll(_sensorWorker ?? Task.CompletedTask, _diskWorker ?? Task.CompletedTask,
            _networkWorker ?? Task.CompletedTask).ConfigureAwait(false); }
        finally { _closing.Dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInfo
    {
        public uint Number, MaxMHz, CurrentMHz, MHzLimit, MaxIdleState, CurrentIdleState;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, nint buffer, ref uint size);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, nint input, uint inputLength,
        [Out] ProcessorPowerInfo[] output, uint outputLength);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
