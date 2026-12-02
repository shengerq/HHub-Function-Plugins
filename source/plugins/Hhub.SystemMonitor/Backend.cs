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
    private static readonly Guid DisplayInterface = new("5b45201d-f2f2-4f3b-85bb-30ff1f953599");
    private static readonly Guid DiskInterface = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
    private readonly CancellationTokenSource _closing = new();
    private readonly ElevatedCpu _elevated = new();
    private readonly string _cpuName = ReadCpuName();
    private readonly int? _cpuCores = ReadCoreCount();
    private readonly uint _cpuThreads = GetActiveProcessorCount(0xffff);
    private Task? _sensorWorker;
    private readonly HardwareInventoryCache _inventory;
    private readonly Task _initializeInventory;
    private string? _firmwareFingerprint;
    private string? _displayFingerprint;
    private HardwareInventoryCache.Graphics? _graphics;
    private sealed record MemoryInventory(MemoryModules.Identity? Identity, double? Clock);
    private MemoryInventory? _memoryInventory;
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

    internal Backend(string? dataDirectory = null)
    {
        _inventory = new(dataDirectory);
        _initializeInventory = Task.Run(InitializeInventory, _closing.Token);
    }

    private void InitializeInventory()
    {
        _firmwareFingerprint = HardwareInventoryCache.ReadFirmwareFingerprint();
        _displayFingerprint = HardwareInventoryCache.ReadDeviceFingerprint(DisplayInterface);
        var cached = _inventory.Read();
        if (_firmwareFingerprint is not null && cached.Memory is { Manufacturer: not null, Model: not null } memory
            && memory.Fingerprint == _firmwareFingerprint)
        {
            Volatile.Write(ref _memoryInventory, new(new(memory.Manufacturer, memory.Model), memory.Clock));
        }
        if (_memoryInventory is not { Identity: { Manufacturer.Length: > 0, Model.Length: > 0 }, Clock: > 0 })
        {
            var (identity, clock) = MemoryModules.ReadFirmware();
            StoreMemory(identity, clock);
        }
        if (_displayFingerprint is not null && cached.Graphics is { Name.Length: > 0, MemoryTotal: >= 0 } graphics
            && graphics.Fingerprint == _displayFingerprint)
            Volatile.Write(ref _graphics, graphics with { Name = LimitName(graphics.Name) });
        else
            RefreshGraphics();
    }

    public bool BackgroundActivity => false;

    public Task<PluginTarget[]> DiscoverAsync()
    {
        if (_previousCpu is null && GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
            _previousCpu = (kernel, user, idle);
        return Task.FromResult<PluginTarget[]>([new("local.host", "此电脑", "function", "local", true)]);
    }

    public async Task<Dictionary<string, JsonElement>> ReadAsync(string targetId)
    {
        if (_sensorWorker is null)
        {
            _sensorWorker = Task.Run(SampleSensorsAsync, _closing.Token);
            _diskWorker = Task.Run(SampleDisksAsync, _closing.Token);
            _networkWorker = Task.Run(SampleNetworkAsync, _closing.Token);
            _memoryWorker = StartAfterInventoryAsync(() =>
            {
                if (Volatile.Read(ref _memoryInventory)?.Identity is not { Manufacturer.Length: > 0, Model.Length: > 0 })
                    StoreMemory(MemoryModules.Read(), null);
                return Task.CompletedTask;
            });
            // Most machines can return all fixed fields in their first snapshot.
            // Slow drivers still get a usable CPU and RAM snapshot within this budget.
            await Task.WhenAny(_initializeInventory, Task.Delay(90, _closing.Token)).ConfigureAwait(false);
        }
        var inventory = Volatile.Read(ref _memoryInventory);
        var modules = inventory?.Identity ?? default;
        var graphics = Volatile.Read(ref _graphics);
        var hardware = Volatile.Read(ref _latest);
        var gpu = hardware.Gpu;
        if (graphics is not null && gpu is not null && !SameAdapter(graphics.Name, gpu.Name)) gpu = null;
        var privileged = _elevated.Latest;
        double? sensorClock = privileged?.Clock ?? hardware.Cpu?.Clock;
        double? clock = sensorClock ?? ReadWindowsClock();
        string clockSource = sensorClock is not null ? "libre-hardware-monitor"
            : clock is not null ? "windows-power-management" : "unavailable";
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        bool hasMemory = GlobalMemoryStatusEx(ref memory);
        var network = Volatile.Read(ref _network);

        return new Dictionary<string, JsonElement>
        {
            ["cpu.name"] = JsonSerializer.SerializeToElement(_cpuName),
            ["cpu.load"] = Numeric(ReadCpu()),
            ["cpu.cores"] = Numeric(_cpuCores),
            ["cpu.threads"] = Numeric(_cpuThreads > 0 ? _cpuThreads : null),
            ["cpu.temperature"] = Numeric(privileged?.Temperature ?? hardware.Cpu?.Temperature),
            ["cpu.clock"] = Numeric(clock),
            ["cpu.power"] = Numeric(privileged?.Power ?? hardware.Cpu?.Power),
            ["cpu.clock.source"] = JsonSerializer.SerializeToElement(clockSource),
            ["monitor.sensor.authorization"] = JsonSerializer.SerializeToElement(_elevated.Status),
            ["monitor.sensor.driver.download-url"] = JsonSerializer.SerializeToElement("https://pawnio.eu/"),
            ["monitor.sensor.authorization.request"] = JsonSerializer.SerializeToElement(_authorizationRequested),
            ["gpu.name"] = JsonSerializer.SerializeToElement(graphics?.Name ?? gpu?.Name ?? ""),
            ["gpu.load"] = Numeric(gpu?.Load),
            ["gpu.clock"] = Numeric(gpu?.Clock),
            ["gpu.power"] = Numeric(gpu?.Power),
            ["gpu.temperature"] = Numeric(gpu?.Temperature),
            ["gpu.memory.temperature"] = Numeric(gpu?.MemoryTemperature),
            ["gpu.memory.used"] = Numeric(gpu?.MemoryUsed),
            ["gpu.memory.total"] = Numeric(graphics?.MemoryTotal ?? gpu?.MemoryTotal),
            ["memory.manufacturer"] = JsonSerializer.SerializeToElement(modules.Manufacturer ?? ""),
            ["memory.model"] = JsonSerializer.SerializeToElement(modules.Model ?? ""),
            ["memory.load"] = Numeric(hasMemory && memory.TotalPhysical > 0
                ? 100.0 * (memory.TotalPhysical - memory.AvailablePhysical) / memory.TotalPhysical : null),
            ["memory.used"] = Numeric(hasMemory ? (memory.TotalPhysical - memory.AvailablePhysical) / GiB : null),
            ["memory.total"] = Numeric(hasMemory ? memory.TotalPhysical / GiB : null),
            ["memory.clock"] = Numeric(inventory?.Clock),
            ["memory.temperature"] = Numeric(privileged?.MemoryTemperature ?? hardware.MemoryTemperature),
            ["network.download"] = Numeric(network?.Download),
            ["network.upload"] = Numeric(network?.Upload),
            ["storage.volumes"] = JsonSerializer.SerializeToElement(Volatile.Read(ref _volumes), PluginApi.Json),
            ["storage.disks"] = JsonSerializer.SerializeToElement(Volatile.Read(ref _disks), PluginApi.Json)
        };
    }

    private Task? _memoryWorker;

    private async Task StartAfterInventoryAsync(Func<Task> sample)
    {
        try
        {
            await _initializeInventory.ConfigureAwait(false);
            _closing.Token.ThrowIfCancellationRequested();
            await Task.Run(sample, _closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
    }

    private void StoreMemory(MemoryModules.Identity? identity, double? clock)
    {
        var current = Volatile.Read(ref _memoryInventory);
        if (current?.Identity is { } previous)
            identity = new(previous.Manufacturer.Length == 0 ? identity?.Manufacturer ?? "" : previous.Manufacturer,
                previous.Model.Length == 0 ? identity?.Model ?? "" : previous.Model);
        clock ??= current?.Clock;
        if (identity is null && clock is null) return;
        Volatile.Write(ref _memoryInventory, new(identity, clock));
        if (_firmwareFingerprint is { } fingerprint && identity is { } modules)
            _inventory.Update(cached => cached with
            {
                Memory = new(fingerprint, modules.Manufacturer, modules.Model, clock)
            });
    }

    private void RefreshGraphics()
    {
        try
        {
            var adapter = GraphicsInventory.Read();
            Volatile.Write(ref _graphics, adapter is { } known
                ? new(_displayFingerprint ?? "", known.Name, known.MemoryTotal) : null);
            if (_displayFingerprint is { } fingerprint)
                _inventory.Update(current => current with
                {
                    Graphics = adapter is { } value ? new(fingerprint, value.Name, value.MemoryTotal) : null
                });
        }
        catch (Exception error) when (SensorUnavailable(error) || error is COMException or DllNotFoundException)
        { Console.Error.WriteLine($"Graphics inventory: {error.Message}"); }
    }

    private async Task SampleSensorsAsync()
    {
        int pawnIoError = ElevatedCpu.PawnIoAccessError();
        bool needsAuthorization = pawnIoError == 5 && !ElevatedCpu.IsAdministrator();
        if (pawnIoError is 2 or 3) _elevated.ReportDriverMissing();
        if (needsAuthorization) _elevated.ReportAuthorizationRequired();
        var computer = new Computer { IsCpuEnabled = !needsAuthorization, IsGpuEnabled = true };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            computer.Open();
            await _initializeInventory.ConfigureAwait(false);
            // LHM enumerates Intel graphics using its Intel CPU group.
            if (needsAuthorization && !computer.Hardware.Any(item => IsGpu(item.HardwareType)))
            {
                computer.IsGpuEnabled = false;
                computer.IsCpuEnabled = true;
                computer.IsGpuEnabled = true;
            }

            PublishSensors();
            if (pawnIoError == 0 && !_closing.IsCancellationRequested)
                EnableMemorySensors(computer);

            long topologyCheck = Stopwatch.GetTimestamp();
            while (await timer.WaitForNextTickAsync(_closing.Token).ConfigureAwait(false))
            {
                if (Stopwatch.GetElapsedTime(topologyCheck) >= TimeSpan.FromSeconds(10))
                {
                    topologyCheck = Stopwatch.GetTimestamp();
                    var fingerprintNow = HardwareInventoryCache.ReadDeviceFingerprint(DisplayInterface);
                    if (fingerprintNow is not null && fingerprintNow != _displayFingerprint)
                    {
                        _displayFingerprint = fingerprintNow;
                        Volatile.Write(ref _latest, new SensorSnapshot());
                        Volatile.Write(ref _graphics, null);
                        RefreshGraphics();
                        computer.IsGpuEnabled = false;
                        computer.IsGpuEnabled = true;
                    }
                }
                PublishSensors();
            }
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

        void PublishSensors()
        {
            var graphics = Volatile.Read(ref _graphics);
            Volatile.Write(ref _latest, ReadSensors(computer, graphics?.Name, !needsAuthorization));
        }
    }

    internal sealed record CpuSample(double? Temperature = null, double? Clock = null, double? Power = null);
    private sealed record GpuSample(string Name, double? Load, double? Clock, double? Power,
        double? Temperature, double? MemoryTemperature, double? MemoryUsed, double? MemoryTotal);
    private sealed record SensorSnapshot(CpuSample? Cpu = null, GpuSample? Gpu = null, double? MemoryTemperature = null);

    private static SensorSnapshot ReadSensors(Computer computer, string? primaryGraphics, bool readCpu)
    {
        var hardware = computer.Hardware;
        var cpu = readCpu ? ReadCpuHardware(hardware) : new CpuSample();
        // LHM exposes AMD integrated graphics as GpuAmd. An adapter with dedicated VRAM
        // takes precedence, and the displayed readings always come from one adapter.
        var gpu = hardware.Where(item => IsGpu(item.HardwareType) && (primaryGraphics is null || SameAdapter(primaryGraphics, item.Name)))
            .Select(ReadGpu)
            .OrderByDescending(sample => sample.MemoryTotal ?? 0)
            .ThenByDescending(sample => sample.Load.HasValue || sample.Temperature.HasValue)
            .FirstOrDefault();
        return new(cpu, gpu, ReadMemoryTemperature(hardware));
    }

    private static bool SameAdapter(string preferred, string observed)
    {
        if (string.Equals(preferred, observed.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        static string Normalize(string name) => new(name.Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase).Where(char.IsLetterOrDigit).ToArray());
        return string.Equals(Normalize(preferred), Normalize(observed), StringComparison.OrdinalIgnoreCase);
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
            var sensors = hardware.Sensors;
            // Consumers only read the latest sample.
            foreach (var sensor in sensors)
                if (sensor.ValuesTimeWindow != TimeSpan.Zero) sensor.ValuesTimeWindow = TimeSpan.Zero;
            return sensors;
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
        string? lastFingerprint = HardwareInventoryCache.ReadDeviceFingerprint(DiskInterface);
        if (lastFingerprint is not null && _inventory.Read().Storage is { Disks: { } stored } cache
            && cache.Fingerprint == lastFingerprint)
        {
            disks = stored.Where(disk => disk is { Name: not null, Capacity: > 0 }).Take(32).ToArray();
            Volatile.Write(ref _disks, disks.Select(disk => new DiskSample(LimitName(disk.Name), disk.Capacity / GiB, [])).ToArray());
        }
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
                var fingerprint = HardwareInventoryCache.ReadDeviceFingerprint(DiskInterface);
                bool changed = fingerprint is not null && fingerprint != lastFingerprint;
                if (changed || inventoryTick == 0 || Stopwatch.GetElapsedTime(inventoryTick) >= TimeSpan.FromSeconds(30))
                {
                    if (inventoryTick == 0) await Task.Delay(180, _closing.Token).ConfigureAwait(false);
                    if (changed)
                    {
                        disks = [];
                        Volatile.Write(ref _disks, []);
                        lastFingerprint = fingerprint;
                    }
                    if (PhysicalDisk.Discover(_closing.Token) is { } detected)
                    {
                        disks = detected;
                        if (fingerprint is not null && fingerprint == HardwareInventoryCache.ReadDeviceFingerprint(DiskInterface))
                            _inventory.Update(current => current.Storage is { Disks: { } stored } storage
                                && storage.Fingerprint == fingerprint && stored.SequenceEqual(detected)
                                ? current : current with { Storage = new(fingerprint, detected) });
                    }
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
        try { await Task.WhenAll(_initializeInventory, _sensorWorker ?? Task.CompletedTask,
            _diskWorker ?? Task.CompletedTask, _networkWorker ?? Task.CompletedTask,
            _memoryWorker ?? Task.CompletedTask).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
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
