using System.IO.Pipes;
using System.Text;

namespace Hhub.WindowsSettings;

internal static class PluginPipe
{
    internal static (StreamReader Reader, StreamWriter Writer) Open(PipeStream pipe)
    {
        if (!pipe.IsConnected) throw new IOException("通信通道尚未连接");
        return (new StreamReader(pipe, Encoding.UTF8, leaveOpen: true),
            new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
    }
}
