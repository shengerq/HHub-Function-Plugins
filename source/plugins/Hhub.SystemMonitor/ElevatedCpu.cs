using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32.SafeHandles;

internal sealed class ElevatedCpu
{
    private const string PipePrefix = "Hhub.Monitor.Cpu.";
    private const int FrameSize = 32;
    private const int UacDeclined = 1223;
    private (Sample Data, long Timestamp)? _latest;
    private readonly object _gate = new();
    private string _status = "not-required";
    private Task? _collector;

    internal sealed record Sample(double? Temperature, double? Clock, double? Power, double? MemoryTemperature);

    internal Sample? Latest
    {
        get
        {
            lock (_gate)
                return _latest is { } frame && Stopwatch.GetElapsedTime(frame.Timestamp) < TimeSpan.FromSeconds(6)
                    ? frame.Data : null;
        }
    }

    internal string Status => Volatile.Read(ref _status);

    internal void ReportDriverMissing() => Volatile.Write(ref _status, "driver-missing");
    internal void ReportAuthorizationRequired() => Interlocked.CompareExchange(ref _status, "required", "not-required");

    internal void Start(CancellationToken stop)
    {
        lock (_gate)
        {
            if (stop.IsCancellationRequested || _collector is { IsCompleted: false }) return;
            Volatile.Write(ref _status, "pending");
            // ShellExecute can block while the user responds. Keep the RPC responsive.
            _collector = Task.Run(() => CollectAsync(stop));
        }
    }

    private async Task CollectAsync(CancellationToken stop)
    {
        string name = PipePrefix + Guid.NewGuid().ToString("N");
        try
        {
            stop.ThrowIfCancellationRequested();
            using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            string assembly = typeof(ElevatedCpu).Assembly.Location;
            string directory = Path.GetDirectoryName(assembly)!;
            string? owner = Environment.ProcessPath;
            bool bundledRuntime = owner is not null
                && string.Equals(Path.GetFileName(owner), "Hhub.exe", StringComparison.OrdinalIgnoreCase);
            string executable = bundledRuntime ? owner! : Path.Combine(directory, "Hhub.SystemMonitor.exe");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = directory
            };
            if (bundledRuntime) start.ArgumentList.Add(assembly);
            start.ArgumentList.Add("--sensor-worker");
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            stop.ThrowIfCancellationRequested();
            using var worker = Process.Start(start) ?? throw new IOException("Sensor worker did not launch.");
            using (var connection = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                connection.CancelAfter(TimeSpan.FromSeconds(12));
                await pipe.WaitForConnectionAsync(connection.Token).ConfigureAwait(false);
            }
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint client) || client != (uint)worker.Id)
                throw new IOException("Unexpected sensor worker.");

            byte[] frame = new byte[FrameSize];
            while (!stop.IsCancellationRequested)
            {
                using var sample = CancellationTokenSource.CreateLinkedTokenSource(stop);
                sample.CancelAfter(TimeSpan.FromSeconds(8));
                await pipe.ReadExactlyAsync(frame, sample.Token).ConfigureAwait(false);
                var data = new Sample(Reading(BinaryPrimitives.ReadDoubleLittleEndian(frame)),
                    Reading(BinaryPrimitives.ReadDoubleLittleEndian(frame.AsSpan(8))),
                    Reading(BinaryPrimitives.ReadDoubleLittleEndian(frame.AsSpan(16))),
                    Reading(BinaryPrimitives.ReadDoubleLittleEndian(frame.AsSpan(24))));
                lock (_gate) _latest = (data, Stopwatch.GetTimestamp());
                Volatile.Write(ref _status, data is { Temperature: not null } or { Clock: not null }
                    or { Power: not null } or { MemoryTemperature: not null } ? "granted" : "no-readings");
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Win32Exception error) when (error.NativeErrorCode == UacDeclined)
        {
            Volatile.Write(ref _status, "declined");
        }
        catch (Exception error) when (Backend.SensorUnavailable(error) || error is OperationCanceledException)
        {
            Volatile.Write(ref _status, "unavailable");
            Console.Error.WriteLine($"Elevated sensor worker: {error.Message}");
        }
        finally
        {
            lock (_gate) _latest = null;
        }
    }

    internal static async Task RunWorkerAsync(string name, uint ownerId)
    {
        if (!IsAdministrator()) return;
        try
        {
            // The client must never let the unelevated pipe server impersonate it.
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Anonymous);
            await pipe.ConnectAsync(8000).ConfigureAwait(false);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server != ownerId) return;
            if (PawnIoAccessError() != 0) return;
            var computer = new Computer { IsCpuEnabled = true };
            try
            {
                computer.Open();
                byte[] frame = new byte[FrameSize];
                bool memoryStarted = false;
                using var tick = new PeriodicTimer(TimeSpan.FromSeconds(2));
                do
                {
                    var hardware = computer.Hardware;
                    var sample = Backend.ReadCpuHardware(hardware);
                    double? memoryTemperature = Backend.ReadMemoryTemperature(hardware);
                    BinaryPrimitives.WriteDoubleLittleEndian(frame, sample.Temperature ?? double.NaN);
                    BinaryPrimitives.WriteDoubleLittleEndian(frame.AsSpan(8), sample.Clock ?? double.NaN);
                    BinaryPrimitives.WriteDoubleLittleEndian(frame.AsSpan(16), sample.Power ?? double.NaN);
                    BinaryPrimitives.WriteDoubleLittleEndian(frame.AsSpan(24), memoryTemperature ?? double.NaN);
                    using var write = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await pipe.WriteAsync(frame, write.Token).ConfigureAwait(false);
                    if (!memoryStarted)
                    {
                        memoryStarted = true;
                        Backend.EnableMemorySensors(computer);
                    }
                }
                while (await tick.WaitForNextTickAsync().ConfigureAwait(false));
            }
            finally { computer.Close(); }
        }
        catch (Exception error) when (Backend.SensorUnavailable(error) || error is TimeoutException or OperationCanceledException)
        {
            // Closing the normal plugin ends the pipe, including during an outstanding write.
            Console.Error.WriteLine($"Elevated sensor worker stopped: {error.Message}");
        }
    }

    internal static bool ValidPipeName(string name) => name.StartsWith(PipePrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(name.AsSpan(PipePrefix.Length), "N", out _);

    internal static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static int PawnIoAccessError()
    {
        using var handle = OpenDriver(@"\\?\GLOBALROOT\Device\PawnIO", 3, 3, 0, 3, 0x80, 0);
        return handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
    }

    private static double? Reading(double value) => double.IsFinite(value) && value > 0 ? value : null;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenDriver(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);
}
