using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using Glystrata.Services;

namespace Glystrata.Verification;

internal static class InstancePipeVerification
{
    public static async Task RunAsync()
    {
        // A large selection is split into payloads the server accepts, without losing or reordering paths.
        var many = Enumerable.Range(0, 250).Select(i => $@"C:\docs\{i}.md").ToList();
        var batches = InstancePipe.Batch(many).ToList();
        VerificationAssert.True(batches.All(batch => batch.Count <= InstancePipe.MaxPaths), "每批路徑數不可超過上限。");
        VerificationAssert.True(many.SequenceEqual(batches.SelectMany(batch => batch)), "分批後的路徑應完整且順序不變。");
        var longPaths = Enumerable.Range(0, 10).Select(i => @"C:\" + new string('長', 4000) + i).ToList();
        var longBatches = InstancePipe.Batch(longPaths).ToList();
        VerificationAssert.True(longBatches.All(batch => batch.Sum(path => System.Text.Encoding.UTF8.GetByteCount(path) + 2) <= InstancePipe.MaxBytes), "每批位元組數不可超過上限。");
        VerificationAssert.True(longPaths.SequenceEqual(longBatches.SelectMany(batch => batch)), "長路徑分批後應完整。");

        var name = $"Glystrata-Verification-Pipe-{Guid.NewGuid():N}";
        var received = Channel.CreateUnbounded<IReadOnlyList<string>>();
        using var stop = new CancellationTokenSource();
        var server = InstancePipe.RunServerAsync(name, paths => received.Writer.WriteAsync(paths).AsTask(), stop.Token);

        // 1. A normal send arrives intact.
        await SendAsync(name, "C:\\a\\one.md\r\nC:\\b\\two 中文.md\r\n");
        var first = await ReceiveAsync(received);
        VerificationAssert.True(first is not null && first.Count == 2 && first[1] == "C:\\b\\two 中文.md", "正常轉發的路徑應完整送達。");

        // A launch with no files still reaches the server (it raises the window).
        await SendAsync(name, string.Empty);
        var empty = await ReceiveAsync(received);
        VerificationAssert.True(empty is not null && empty.Count == 0, "沒有路徑的轉發也應送達。");

        // 2. A client that connects and says nothing must not block the next one.
        using (var silent = InstancePipe.CreateClient(name))
        {
            silent.Connect(5000);
            await SendAsync(name, "C:\\after-silent.md\r\n");
            var afterSilent = await ReceiveAsync(received, InstancePipe.ReadTimeout + TimeSpan.FromSeconds(5));
            VerificationAssert.True(afterSilent is { Count: 1 }, "沉默的連線不應擋住之後的轉發。");
        }

        // 3. Anything over a limit is dropped whole; the server keeps serving afterwards.
        await SendAsync(name, new string('x', InstancePipe.MaxBytes + 10) + "\r\n");
        await SendAsync(name, string.Join("\r\n", Enumerable.Range(0, InstancePipe.MaxPaths + 1).Select(i => $"C:\\f{i}.md")) + "\r\n");
        await SendAsync(name, "C:\\ok.md\r\n");
        var afterLimits = await ReceiveAsync(received);
        VerificationAssert.True(
            afterLimits is { Count: 1 } && afterLimits[0] == "C:\\ok.md",
            "超過大小或數量上限的內容應整批丟棄，之後的正常轉發仍要送達。");

        // Malformed input (invalid UTF-8) is dropped without taking the server down.
        await SendBytesAsync(name, [0xFF, 0xFE, 0xC3, 0x28, 0x0A]);
        await SendAsync(name, "C:\\ok2.md\r\n");
        var afterMalformed = await ReceiveAsync(received);
        VerificationAssert.True(afterMalformed is { Count: 1 } && afterMalformed[0] == "C:\\ok2.md", "格式錯誤的內容應被丟棄，伺服器仍要運作。");

        stop.Cancel();
        await Task.WhenAny(server, Task.Delay(5000));

        // 4. The pipe's ACL names only the current user.
        using (var acl = InstancePipe.CreateServer($"{name}-acl"))
        {
            var me = WindowsIdentity.GetCurrent().User!;
            var rules = acl.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToArray();
            VerificationAssert.True(
                rules.Length > 0 && rules.All(rule => rule.AccessControlType != AccessControlType.Allow || rule.IdentityReference.Equals(me)),
                "管道的存取控制只應允許目前使用者。");
        }
    }

    private static Task SendAsync(string name, string text) => SendBytesAsync(name, new System.Text.UTF8Encoding(false).GetBytes(text));

    private static async Task SendBytesAsync(string name, byte[] bytes)
    {
        using var client = InstancePipe.CreateClient(name);
        await client.ConnectAsync(10000);
        try
        {
            await client.WriteAsync(bytes);
            await client.FlushAsync();
        }
        catch (IOException)
        {
            // The server may drop an oversized sender early; that is the expected outcome.
        }
    }

    private static async Task<IReadOnlyList<string>?> ReceiveAsync(Channel<IReadOnlyList<string>> channel, TimeSpan? timeout = null)
    {
        using var cancel = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
        try
        {
            return await channel.Reader.ReadAsync(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}
