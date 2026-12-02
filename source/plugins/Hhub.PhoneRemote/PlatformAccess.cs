using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using Hhub.PluginContracts;

namespace Hhub.PhoneRemote;

internal static class PlatformAccess
{
    private const int MaximumBytes = PluginApi.MaxMessageCharacters * 4 + 4096;
    private sealed record Request(string Key, string Action, bool Monitor = false, string? PluginId = null,
        string? Target = null, string? Capability = null, JsonElement? Expected = null, JsonElement? Value = null);
    private sealed record Reply(JsonElement? Result, string? Error);

    public static async Task<JsonElement> CallAsync(string action, object input, CancellationToken cancellation)
    {
        string[]? endpoint = Environment.GetEnvironmentVariable("HHUB_PLUGIN_HOST_ACCESS_V1")?.Split(':', 2);
        if (endpoint is not [var pipeName, var key])
            throw new InvalidOperationException("此版本的 HHub 未启用手机端数据与设备控制接口。");

        Request request = action switch
        {
            "state.read" => new(key, action, Monitor: JsonSerializer.SerializeToElement(input, Program.Json).GetProperty("monitor").GetBoolean()),
            "device.read" or "device.artwork" when input is RemoteServer.DeviceInput device && PluginApi.ValidId(device.PluginId)
                => new(key, action, PluginId: device.PluginId, Target: device.Target),
            "device.set" when input is RemoteServer.SettingInput setting && PluginApi.ValidId(setting.PluginId)
                && PluginApi.ValidId(setting.Capability) && setting.Target is { Length: > 0 and <= 256 }
                && setting.Expected.ValueKind != JsonValueKind.Undefined && setting.Value.ValueKind != JsonValueKind.Undefined
                => new(key, action, PluginId: setting.PluginId, Target: setting.Target, Capability: setting.Capability,
                    Expected: setting.Expected, Value: setting.Value),
            "scene.select" when JsonSerializer.SerializeToElement(input, Program.Json).GetProperty("id").GetString()
                is { Length: > 0 and <= 120 } name => new(key, action, Target: name),
            _ => throw new InvalidOperationException("此手机页面不支持这项设备操作。")
        };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(32));
        var token = deadline.Token;
        try
        {
            await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000, token);
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(request, PluginApi.Json);
            byte[] header = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
            await pipe.WriteAsync(header, token);
            await pipe.WriteAsync(body, token);
            await pipe.ReadExactlyAsync(header, token);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > MaximumBytes) throw new InvalidDataException("host.frame-invalid");
            body = new byte[length];
            await pipe.ReadExactlyAsync(body, token);
            var reply = JsonSerializer.Deserialize<Reply>(body, PluginApi.Json);
            if (reply?.Result is not { } result) throw new InvalidOperationException(Explain(reply?.Error));
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new TimeoutException(); }
        catch (IOException) { throw new InvalidOperationException(action == "device.set" ? "电脑未确认写入结果，请重新读取设备设置。" : "暂时无法连接 HHub 主体。"); }
    }

    private static string Explain(string? error) => error switch
    {
        "plugin.disabled" => "设备插件已停用或未安装。",
        "target.offline" or "target.selection-required" => "设备已断开，请重新选择。",
        "scene.not-found" => "场景已被移除，请重新选择。",
        "transaction.revision-conflict" => "电脑端设置已变化，请重新读取后再调节。",
        "transaction.state-unknown" => "设备未确认写入结果，请重新读取鼠标设置。",
        "capability.write-invalid" => "设备不支持此设置值，或当前条件不允许调节。",
        _ => "电脑未确认此操作，请检查设备连接与插件状态。"
    };
}
