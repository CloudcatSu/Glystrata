using System.Collections.Concurrent;
using System.Text.Json;
using Glystrata.Core.Documents;
using Glystrata.Core.Persistence;

namespace Glystrata.Core.Snapshots;

public sealed class SnapshotSidecarStore
{
    private readonly AtomicFileWriter _writer;
    private static readonly JsonSerializerOptions _options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Guards concurrent writes to the same sidecar (e.g. the auto-snapshot timer racing a manual
    // delete or note edit). Keyed by the resolved sidecar path so different documents never block
    // each other.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    private SemaphoreSlim GetLock(string sourcePath) =>
        _locks.GetOrAdd(GetSidecarPath(sourcePath), _ => new SemaphoreSlim(1, 1));

    public SnapshotSidecarStore(AtomicFileWriter? writer = null)
    {
        _writer = writer ?? new AtomicFileWriter();
    }

    public bool HideSidecarFiles { get; set; }

    // Content is still plain JSON — only the extension changed, so Explorer can give it a distinct icon
    // (icons are picked purely by extension) without touching every other .json file on the system.
    public static string GetSidecarPath(string sourcePath)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException("來源檔案缺少目錄。");
        return Path.Combine(directory, $"{Path.GetFileName(fullPath)}.gss");
    }

    /// <summary>The document a sidecar belongs to, or null when <paramref name="path"/> is not named like
    /// one (<c>&lt;document&gt;.gss</c>). Opening a sidecar from Explorer means "show this document's
    /// history", so the app has to find its way back to the document.</summary>
    public static string? GetSourcePathForSidecar(string path)
    {
        const string suffix = ".gss";
        if (string.IsNullOrEmpty(path) ||
            !path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).Length <= suffix.Length)
        {
            return null;
        }

        return path[..^suffix.Length];
    }

    // The immediately-previous naming, still JSON-suffixed and dot-less. Superseded by the short ".gss"
    // extension above so the sidecar can get its own Explorer icon.
    private static string GetPreviousSidecarPath(string sourcePath)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException("來源檔案缺少目錄。");
        return Path.Combine(directory, $"{Path.GetFileName(fullPath)}.glystrata-snapshots.json");
    }

    // Windows hides files via the Hidden attribute, not a leading dot (that's a Unix convention with
    // no effect in Explorer), so early builds' leading "." only cluttered the filename without hiding
    // anything. A sidecar written by one of those builds still sits next to its document under this
    // dotted name; migrate it in place the first time we look for snapshots on that document.
    private static string GetDottedSidecarPath(string sourcePath)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException("來源檔案缺少目錄。");
        return Path.Combine(directory, $".{Path.GetFileName(fullPath)}.glystrata-snapshots.json");
    }

    // Before the project was renamed from MDeditor to Glystrata, sidecars used this suffix. A file
    // created by one of those builds still sits next to its document with the old name, so it never
    // matches GetSidecarPath and its history silently disappears. Migrate it in place the first time
    // we look for snapshots on that document.
    private static string GetLegacySidecarPath(string sourcePath)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException("來源檔案缺少目錄。");
        return Path.Combine(directory, $".{Path.GetFileName(fullPath)}.mdeditor-snapshots.json");
    }

    private static IEnumerable<string> LegacyPaths(string sourcePath)
    {
        yield return GetPreviousSidecarPath(sourcePath);
        yield return GetDottedSidecarPath(sourcePath);
        yield return GetLegacySidecarPath(sourcePath);
    }

    private static void MigrateLegacySidecar(string sourcePath, string sidecarPath)
    {
        foreach (var legacyPath in LegacyPaths(sourcePath))
        {
            if (File.Exists(legacyPath))
            {
                MoveIfExists(legacyPath, sidecarPath);
                return;
            }
        }
    }

    /// <summary>Proactively migrates a document's sidecar to the current naming, without requiring its
    /// history to be read first. Cheap (a file existence check plus, at most, a rename); safe to sweep
    /// across a whole workspace at startup so older sidecars don't sit under a stale name until their
    /// snapshot history happens to be opened.</summary>
    public static void MigrateIfNeeded(string sourcePath)
    {
        var sidecarPath = GetSidecarPath(sourcePath);
        if (!File.Exists(sidecarPath))
        {
            MigrateLegacySidecar(sourcePath, sidecarPath);
        }
    }

    public async Task<IReadOnlyList<SnapshotInfo>> ReadAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        var sidecar = await ReadSidecarAsync(sourcePath, cancellationToken);
        return sidecar.Snapshots
            .OrderByDescending(snapshot => snapshot.CreatedUtc)
            .Select(snapshot => snapshot.ToInfo())
            .ToArray();
    }

    public async Task WriteAsync(
        string sourcePath,
        IEnumerable<SnapshotInfo> snapshots,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var gate = GetLock(fullPath);
        await gate.WaitAsync(cancellationToken);
        try
        {
            await WriteCoreAsync(fullPath, snapshots, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Reads the sidecar, lets <paramref name="mutate"/> change the list, and writes it back — all
    /// inside the one per-file lock. Everything that edits an existing sidecar has to come through
    /// here. Locking only the write leaves the read outside it, so two overlapping edits both start
    /// from the same list and whichever writes last silently drops the other's change: the auto-snapshot
    /// timer losing a snapshot, or a note the user just typed disappearing, with nothing to show for it.
    /// </summary>
    /// <param name="mutate">
    /// Changes the list in place (newest first) and returns whether it changed anything. Emptying the
    /// list removes the sidecar file rather than leaving an empty one behind.
    /// </param>
    /// <returns>Whether <paramref name="mutate"/> reported a change, and so whether anything was written.</returns>
    public async Task<bool> MutateAsync(
        string sourcePath,
        Func<List<SnapshotInfo>, bool> mutate,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var gate = GetLock(fullPath);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var sidecar = await ReadSidecarAsync(fullPath, cancellationToken);
            var snapshots = sidecar.Snapshots
                .OrderByDescending(snapshot => snapshot.CreatedUtc)
                .Select(snapshot => snapshot.ToInfo())
                .ToList();
            if (!mutate(snapshots))
            {
                return false;
            }

            if (snapshots.Count == 0)
            {
                DeleteAllCore(fullPath);
            }
            else
            {
                await WriteCoreAsync(fullPath, snapshots, cancellationToken);
            }

            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task WriteCoreAsync(
        string fullPath,
        IEnumerable<SnapshotInfo> snapshots,
        CancellationToken cancellationToken)
    {
        // Never replace a file under the sidecar's name that is not a history this build understands,
        // nor one whose contents cannot be read to tell.
        if (Inspect(GetSidecarPath(fullPath), requireReadable: true) is { } problem)
        {
            throw new SnapshotSidecarException(problem);
        }

        var sidecar = new SnapshotSidecar
        {
            SourcePath = fullPath,
            Snapshots = snapshots
                .OrderByDescending(snapshot => snapshot.CreatedUtc)
                .Select(SnapshotEntry.FromInfo)
                .ToList()
        };
        var json = JsonSerializer.Serialize(sidecar, _options);
        await _writer.WriteTextAsync(GetSidecarPath(fullPath), json, cancellationToken);
        ApplyVisibility(fullPath, HideSidecarFiles);
    }

    public static void ApplyVisibility(string sourcePath, bool hidden)
    {
        try
        {
            var sidecarPath = GetSidecarPath(sourcePath);
            if (!File.Exists(sidecarPath))
            {
                return;
            }

            var attributes = File.GetAttributes(sidecarPath);
            var isHidden = attributes.HasFlag(FileAttributes.Hidden);
            if (isHidden == hidden || !MayHandleAsSidecar(sidecarPath))
            {
                return;
            }

            File.SetAttributes(sidecarPath, hidden ? attributes | FileAttributes.Hidden : attributes & ~FileAttributes.Hidden);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    /// <summary>Moves a document's sidecar (current name and, if still unmigrated, any older naming) to follow a rename on disk.</summary>
    public static void RenameSidecar(string oldSourcePath, string newSourcePath)
    {
        var oldSidecar = GetSidecarPath(oldSourcePath);
        if (MayHandleAsSidecar(oldSidecar))
        {
            MoveIfExists(oldSidecar, GetSidecarPath(newSourcePath));
        }
        MoveIfExists(GetPreviousSidecarPath(oldSourcePath), GetPreviousSidecarPath(newSourcePath));
        MoveIfExists(GetDottedSidecarPath(oldSourcePath), GetDottedSidecarPath(newSourcePath));
        MoveIfExists(GetLegacySidecarPath(oldSourcePath), GetLegacySidecarPath(newSourcePath));
    }

    private static void MoveIfExists(string oldPath, string newPath)
    {
        if (!File.Exists(oldPath) || File.Exists(newPath))
        {
            return;
        }

        try
        {
            File.Move(oldPath, newPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Leave the sidecar under its old name; it simply won't be found until the user retries.
        }
    }

    public async Task DeleteAllAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gate = GetLock(sourcePath);
        await gate.WaitAsync(cancellationToken);
        try
        {
            DeleteAllCore(sourcePath);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A file that turns out to be a settings export or a newer format is left alone, and so is
    /// everything else (nothing is deleted). So is a file whose contents cannot be read: it may be either.
    /// A damaged sidecar may still go: deleting it is the way out of a history that will not open.</summary>
    private static void DeleteAllCore(string sourcePath)
    {
        var paths = new[] { GetSidecarPath(sourcePath) }.Concat(LegacyPaths(sourcePath)).Where(File.Exists).ToArray();
        foreach (var path in paths)
        {
            if (Inspect(path, requireReadable: true) is { } problem && problem != SnapshotSidecarProblem.Corrupt)
            {
                throw new SnapshotSidecarException(problem);
            }
        }

        foreach (var path in paths)
        {
            File.Delete(path);
        }
    }

    private async Task<SnapshotSidecar> ReadSidecarAsync(string sourcePath, CancellationToken cancellationToken)
    {
        var sidecarPath = GetSidecarPath(sourcePath);
        if (!File.Exists(sidecarPath))
        {
            MigrateLegacySidecar(sourcePath, sidecarPath);
        }

        // Migration may have failed (e.g. the old file is locked); read it in place rather than
        // reporting an empty history.
        var readPath = File.Exists(sidecarPath)
            ? sidecarPath
            : LegacyPaths(sourcePath).FirstOrDefault(File.Exists) ?? sidecarPath;
        if (!File.Exists(readPath))
        {
            return new SnapshotSidecar { SourcePath = Path.GetFullPath(sourcePath) };
        }

        var sidecar = Parse(await File.ReadAllTextAsync(readPath, cancellationToken));
        ApplyVisibility(sourcePath, HideSidecarFiles);
        return sidecar;
    }

    /// <summary>
    /// Reads a file found where a sidecar should be, telling a real sidecar apart from an exported
    /// settings file (same <c>.gss</c> extension, marked by <c>kind</c>) and from a newer format.
    /// <c>snapshots</c> is required: every sidecar any build has written has it (an emptied history
    /// removes the file instead), and without it an unrelated JSON file would read as an empty history
    /// and be overwritten by the next snapshot.
    /// </summary>
    /// <exception cref="SnapshotSidecarException">The file is not a sidecar this build may use.</exception>
    internal static SnapshotSidecar Parse(string json)
    {
        try
        {
            using (var document = JsonDocument.Parse(json))
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new SnapshotSidecarException(SnapshotSidecarProblem.Corrupt);
                }

                // "kind" decides first, wherever it sits and however it is cased: a settings file is
                // never "too new" or "damaged". Field names are matched without case, as elsewhere.
                if (root.EnumerateObject().Any(property => property.Name.Equals("kind", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new SnapshotSidecarException(SnapshotSidecarProblem.NotSnapshotSidecar);
                }

                JsonElement? snapshots = null;
                foreach (var property in root.EnumerateObject())
                {
                    if (property.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.Number &&
                        (!property.Value.TryGetInt32(out var version) || version > SnapshotSidecar.SupportedSchemaVersion))
                    {
                        throw new SnapshotSidecarException(SnapshotSidecarProblem.TooNew);
                    }
                    if (property.Name.Equals("snapshots", StringComparison.OrdinalIgnoreCase))
                    {
                        snapshots = property.Value;
                    }
                }

                if (snapshots is not { ValueKind: JsonValueKind.Array } array ||
                    array.EnumerateArray().Any(entry => entry.ValueKind != JsonValueKind.Object))
                {
                    throw new SnapshotSidecarException(SnapshotSidecarProblem.Corrupt);
                }
            }

            var sidecar = JsonSerializer.Deserialize<SnapshotSidecar>(json, _options)
                ?? throw new SnapshotSidecarException(SnapshotSidecarProblem.Corrupt);
            // Every entry any build has written has an id and a time; text and note may come back null
            // from an explicit "null" and are read as empty.
            if (sidecar.Snapshots.Any(entry => entry is null || entry.Id == Guid.Empty || entry.CreatedUtc == default))
            {
                throw new SnapshotSidecarException(SnapshotSidecarProblem.Corrupt);
            }

            foreach (var entry in sidecar.Snapshots)
            {
                entry.Text ??= string.Empty;
                entry.Note ??= string.Empty;
            }

            return sidecar;
        }
        catch (JsonException exception)
        {
            throw new SnapshotSidecarException(SnapshotSidecarProblem.Corrupt, exception);
        }
    }

    /// <summary>What is wrong with the file at <paramref name="path"/> as a sidecar, or null when it is a
    /// usable sidecar or cannot be read at all (a missing or locked file is not "something else").
    /// With <paramref name="requireReadable"/>, a file that exists but cannot be read throws an IOException instead.</summary>
    private static SnapshotSidecarProblem? Inspect(string path, bool requireReadable = false)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!requireReadable || !File.Exists(path))
            {
                return null;
            }

            if (exception is IOException)
            {
                throw;
            }

            throw new IOException(exception.Message, exception);
        }

        try
        {
            Parse(json);
            return null;
        }
        catch (SnapshotSidecarException exception)
        {
            return exception.Problem;
        }
    }

    /// <summary>False when the file at a sidecar's name is in fact another kind of file, such as an
    /// exported settings file, or cannot be read to tell: either way it must not be hidden or moved as if
    /// it were the history.</summary>
    private static bool MayHandleAsSidecar(string path)
    {
        try
        {
            return Inspect(path, requireReadable: true) != SnapshotSidecarProblem.NotSnapshotSidecar;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
