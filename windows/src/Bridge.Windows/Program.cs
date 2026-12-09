using System.Text.Json;

namespace Bridge.Windows;

internal static class Program
{
    private const string MutexName = "Local\\Bridge.Windows.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool firstInstance);
        if (!firstInstance)
        {
            // Bridge is already running (tray). Hand the arguments over, e.g. files from "Send to".
            return InstancePipe.TrySend(args) ? 0 : 1;
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => AppLog.Error("UI thread exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Error("Unhandled exception", e.ExceptionObject as Exception);

        using var app = new TrayApp(args);
        Application.Run(app);
        GC.KeepAlive(mutex);
        return 0;
    }
}

/// <summary>Named pipe the running instance listens on, so a second launch can pass its arguments and exit.</summary>
internal static class InstancePipe
{
    private static string PipeName => $"Bridge.Windows.{Environment.UserName}";

    public static bool TrySend(string[] args)
    {
        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.Out);
            client.Connect(3000);
            using var writer = new StreamWriter(client);
            writer.WriteLine(JsonSerializer.Serialize(args));
            writer.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Accepts argument batches until cancelled. Each batch is passed to <paramref name="onArgs"/>.</summary>
    public static async Task ListenAsync(Action<string[]> onArgs, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new System.IO.Pipes.NamedPipeServerStream(PipeName, System.IO.Pipes.PipeDirection.In, 1,
                    System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(server);
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is not null && JsonSerializer.Deserialize<string[]>(line) is { } args)
                    onArgs(args);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                AppLog.Error("Instance pipe error", ex);
            }
        }
    }
}
