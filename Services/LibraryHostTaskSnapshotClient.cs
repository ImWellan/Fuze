using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace FusePlayer.Services;

/// <summary>Reads the library host's scheduler state over its existing pipe.
/// A missing host produces no tasks and never starts a new host process.</summary>
internal static class LibraryHostTaskSnapshotClient
{
    private const string PipeName = "Fuze.Library.Commands.v1";
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);
    private sealed record LibraryResponse(string Type, string? Text, int? ExitCode);

    internal static async Task<IReadOnlyList<BackgroundTaskView>?> TryGetAsync(
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(200, timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096,
                leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false),
                4096, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                protocolVersion = 1,
                arguments = new[] { "--tasks-snapshot" }
            }, JsonOptions)).ConfigureAwait(false);

            while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false)
                   is { } line)
            {
                var response = JsonSerializer.Deserialize<LibraryResponse>(line,
                    JsonOptions);
                if (response?.Type == "stdout" && response.Text is not null)
                    return (JsonSerializer.Deserialize<BackgroundTaskView[]>(
                                response.Text, JsonOptions) ?? [])
                        .Select(FromHost).ToArray();
                if (response?.Type == "exit")
                    break;
            }
        }
        catch (Exception error) when (error is IOException or TimeoutException or
                                      UnauthorizedAccessException or JsonException or
                                      OperationCanceledException)
        {
            _ = error; // The dialog reports host availability transitions once.
        }
        return null;
    }

    private static BackgroundTaskView FromHost(BackgroundTaskView task) => task with
    {
        Id = "library-host:" + task.Id,
        ParentTaskId = task.ParentTaskId is { } parent && !parent.StartsWith("tmdb-sync:", StringComparison.Ordinal)
            ? "library-host:" + parent : task.ParentTaskId,
        CanPause = false,
        CanForceStart = false,
        CanCancel = false,
        CanResume = false,
        CanRetry = false,
        Children = (task.Children ?? []).Select(FromHost).ToArray()
    };
}
