using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace Pim.Client.App.Services;

/// <summary>
/// Forwards a narrow activation command to the already-running per-user
/// instance. The pipe is current-user scoped and accepts only the exact
/// <c>notes</c> command.
/// </summary>
internal static class SingleInstanceCommandChannel
{
    internal const string OpenNotesCommand = "notes";
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    private static int _started;

    internal static string PipeNameForCurrentUser()
    {
        var identity = Environment.UserName;
        try
        {
            using var current = System.Security.Principal.WindowsIdentity.GetCurrent();
            identity = current.User?.Value ?? identity;
        }
        catch
        {
        }

        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
        return $"PIM_Daemon_Command_{hash}";
    }

    internal static bool TrySendOpenNotes()
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                PipeNameForCurrentUser(),
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect((int)ConnectTimeout.TotalMilliseconds);
            using var writer = new StreamWriter(
                client,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 1024,
                leaveOpen: true)
            {
                AutoFlush = true,
            };
            writer.WriteLine(OpenNotesCommand);
            using var reader = new StreamReader(
                client,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 1024,
                leaveOpen: true);
            return string.Equals(reader.ReadLine(), "ok", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException
            or TimeoutException
            or UnauthorizedAccessException
            or OperationCanceledException)
        {
            BootstrapLog.Write($"Command channel send failed: {ex.Message}");
            return false;
        }
    }

    internal static void StartServer(Action onOpenNotes)
    {
        ArgumentNullException.ThrowIfNull(onOpenNotes);
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        var pipeName = PipeNameForCurrentUser();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync().ConfigureAwait(false);
                    using var reader = new StreamReader(
                        server,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        detectEncodingFromByteOrderMarks: false,
                        bufferSize: 1024,
                        leaveOpen: true);
                    var command = await reader.ReadLineAsync().ConfigureAwait(false);
                    var accepted = string.Equals(
                        command,
                        OpenNotesCommand,
                        StringComparison.Ordinal);
                    if (accepted)
                    {
                        try
                        {
                            onOpenNotes();
                        }
                        catch (Exception ex)
                        {
                            BootstrapLog.Write(
                                $"Command channel dispatch failed: {ex.Message}");
                            accepted = false;
                        }
                    }

                    using var writer = new StreamWriter(
                        server,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        bufferSize: 1024,
                        leaveOpen: true)
                    {
                        AutoFlush = true,
                    };
                    await writer.WriteLineAsync(accepted ? "ok" : "rejected")
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException
                    or ObjectDisposedException)
                {
                    BootstrapLog.Write(
                        $"Command channel server error: {ex.Message}");
                    await Task.Delay(
                        TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
            }
        });
    }
}
