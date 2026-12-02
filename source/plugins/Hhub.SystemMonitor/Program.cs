using System.Text;
using Hhub.PluginContracts;
using Hhub.PluginSdk;

if (args is ["--sensor-worker", var pipe, var owner]
    && ElevatedCpu.ValidPipeName(pipe) && uint.TryParse(owner, out uint ownerId))
{
    await ElevatedCpu.RunWorkerAsync(pipe, ownerId);
    return;
}
if (args is not ["--hhub-plugin-v1"]) return;
Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
string directory = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
var definition = PluginApi.Read<PluginDefinition>(File.ReadAllText(Path.Combine(directory, "plugin.json")));
await PluginApplication.RunAsync(definition, new Backend(Environment.GetEnvironmentVariable("HHUB_PLUGIN_DATA")),
    Console.In, Console.Out);
