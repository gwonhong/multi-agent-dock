using System.IO.Pipes;
using System.Text;

namespace AgentDock.Core.Ipc;

/// <summary>
/// Line protocol between app/launcher and the gateway host (single request line → single response line).
/// Commands: ping · invalidate &lt;wsId&gt; · invalidate-all · launched &lt;wsId&gt; · status · stop
/// </summary>
public static class GatewayPipe
{
    public static string PipeName => "AgentDock.Gateway." + Environment.UserName;
    public static string MutexName => @"Local\AgentDock.Gateway." + Environment.UserName;

    /// <summary>Sends one command. Returns the reply, or null when no gateway is listening.</summary>
    public static async Task<string?> SendAsync(string command, int timeoutMs = 1500, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(cts.Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(command.AsMemory(), cts.Token);
            return await reader.ReadLineAsync(cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string? Send(string command, int timeoutMs = 1500) => Task.Run(() => SendAsync(command, timeoutMs)).GetAwaiter().GetResult();
}
