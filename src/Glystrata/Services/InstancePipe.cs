using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Glystrata.Services;

/// <summary>
/// The pipe a second launch uses to hand file paths to the running instance. Only the current user
/// may connect, one connection is served at a time, and every connection is bounded in time, size
/// and path count, so a stray or hostile client cannot stall later opens or flood the app.
/// </summary>
public static class InstancePipe
{
    public const int MaxBytes = 64 * 1024;
    public const int MaxPaths = 100;
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// CurrentUserOnly makes Windows create the pipe with an ACL that grants only the current user's
    /// SID (and, on the client, refuses a server owned by someone else, which stops pipe squatting).
    /// It is the framework's own mechanism for this, so no hand-built PipeSecurity is needed.
    /// </summary>
    public static NamedPipeServerStream CreateServer(string name) =>
        new(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    public static NamedPipeClientStream CreateClient(string name) =>
        new(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);

    /// <summary>
    /// Accepts connections one after another until cancelled. A connection that is invalid, too
    /// large or too slow is dropped as a whole and never reaches <paramref name="onPaths"/>.
    /// </summary>
    public static async Task RunServerAsync(string name, Func<IReadOnlyList<string>, Task> onPaths, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var server = CreateServer(name);
                await server.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                var paths = await ReadPathsAsync(server, ReadTimeout, cancellation).ConfigureAwait(false);
                if (paths is not null)
                {
                    await onPaths(paths).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or UnauthorizedAccessException)
            {
                // 連線意外中斷（或管道名稱暫時被占用）時稍待片刻再接受下一次請求，避免空轉。
                await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Splits what a second launch forwards into payloads the server accepts (at most
    /// <see cref="MaxPaths"/> lines and <see cref="MaxBytes"/> bytes each), so a large selection is sent
    /// over several connections instead of being refused as a whole. A single path too long for one
    /// payload is left out; the server would refuse it anyway.
    /// </summary>
    public static IEnumerable<IReadOnlyList<string>> Batch(IEnumerable<string> paths)
    {
        var batch = new List<string>();
        var bytes = 0;
        foreach (var path in paths)
        {
            var size = StrictUtf8.GetByteCount(path) + Environment.NewLine.Length;
            if (size > MaxBytes)
            {
                continue;
            }

            if (batch.Count == MaxPaths || bytes + size > MaxBytes)
            {
                yield return batch;
                batch = new List<string>();
                bytes = 0;
            }

            batch.Add(path);
            bytes += size;
        }

        if (batch.Count > 0)
        {
            yield return batch;
        }
    }

    /// <returns>The paths, or null when the payload timed out, exceeded a limit or was malformed.</returns>
    public static async Task<IReadOnlyList<string>?> ReadPathsAsync(Stream stream, TimeSpan timeout, CancellationToken cancellation)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeoutSource.CancelAfter(timeout);
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeoutSource.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return ParsePaths(StrictUtf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return null; // our own timeout
        }
        catch (Exception exception) when (exception is DecoderFallbackException or IOException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string>? ParsePaths(string text)
    {
        var paths = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var path = line.TrimEnd('\r');
            if (path.Length == 0)
            {
                continue;
            }

            if (path.Contains('\0') || paths.Count >= MaxPaths)
            {
                return null;
            }

            paths.Add(path);
        }

        return paths;
    }
}
