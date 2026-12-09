import Foundation

/// Reads and writes the snapshot sidecar that sits beside each document.
///
/// An actor so that every read-change-write of a sidecar runs to completion before the next one
/// starts. Without that, the auto-snapshot timer racing a manual delete or a note edit would both
/// start from the same list, and whichever wrote last would silently drop the other's change.
public actor SnapshotSidecarStore {
    public private(set) var hideSidecarFiles: Bool

    public init(hideSidecarFiles: Bool = false) {
        self.hideSidecarFiles = hideSidecarFiles
    }

    public func setHideSidecarFiles(_ hidden: Bool) {
        hideSidecarFiles = hidden
    }

    // Content is plain JSON; the dedicated extension lets the system give it its own icon and
    // association without touching every other .json file.
    public static func sidecarPath(for sourcePath: String) -> String {
        siblingPath(of: sourcePath) { "\($0).gss" }
    }

    /// The document a sidecar belongs to, or nil when `path` is not named like a sidecar.
    public static func sourcePath(forSidecar path: String) -> String? {
        let suffix = ".gss"
        guard path.lowercased().hasSuffix(suffix), (path as NSString).lastPathComponent.count > suffix.count else {
            return nil
        }
        return String(path.dropLast(suffix.count))
    }

    // Names used by earlier Windows builds. A sidecar created by one of them may arrive here through
    // a synced folder, so they are still recognised and renamed to the current scheme on first use.
    private static func legacyPaths(for sourcePath: String) -> [String] {
        [
            siblingPath(of: sourcePath) { "\($0).glystrata-snapshots.json" },
            siblingPath(of: sourcePath) { ".\($0).glystrata-snapshots.json" },
            siblingPath(of: sourcePath) { ".\($0).mdeditor-snapshots.json" }
        ]
    }

    private static func siblingPath(of sourcePath: String, name: (String) -> String) -> String {
        let fullPath = PathUtilities.fullPath(sourcePath)
        let directory = PathUtilities.directory(fullPath)
        return (directory as NSString).appendingPathComponent(name(PathUtilities.fileName(fullPath)))
    }

    private static func migrateLegacySidecar(_ sourcePath: String, to sidecarPath: String) {
        if let legacyPath = legacyPaths(for: sourcePath).first(where: PathUtilities.fileExists) {
            moveIfExists(from: legacyPath, to: sidecarPath)
        }
    }

    /// Proactively migrates a document's sidecar to the current naming, without requiring its
    /// history to be read first. Cheap (a file existence check plus, at most, a rename); safe to sweep
    /// across a whole workspace at startup so older sidecars don't sit under a stale name until their
    /// snapshot history happens to be opened.
    public static func migrateIfNeeded(_ sourcePath: String) {
        let sidecarPath = sidecarPath(for: sourcePath)
        if !PathUtilities.fileExists(sidecarPath) {
            migrateLegacySidecar(sourcePath, to: sidecarPath)
        }
    }

    /// Newest first.
    public func read(_ sourcePath: String) throws -> [SnapshotInfo] {
        try readSidecar(sourcePath).snapshots
            .map(\.info)
            .sorted { $0.createdUtc > $1.createdUtc }
    }

    public func write(_ sourcePath: String, snapshots: [SnapshotInfo]) throws {
        try writeCore(PathUtilities.fullPath(sourcePath), snapshots: snapshots)
    }

    /// Reads the sidecar, lets `body` change the list (newest first), and writes it back as one
    /// uninterrupted step. Everything that edits an existing sidecar has to come through here.
    /// Emptying the list removes the sidecar file rather than leaving an empty one behind.
    /// - Parameter body: Returns whether it changed anything, plus a value to hand back to the caller.
    public func mutate<Value: Sendable>(
        _ sourcePath: String,
        _ body: @Sendable (inout [SnapshotInfo]) -> (changed: Bool, value: Value)
    ) throws -> Value {
        let fullPath = PathUtilities.fullPath(sourcePath)
        var snapshots = try read(fullPath)
        let result = body(&snapshots)
        guard result.changed else {
            return result.value
        }

        if snapshots.isEmpty {
            try deleteAllCore(fullPath)
        } else {
            try writeCore(fullPath, snapshots: snapshots)
        }

        return result.value
    }

    public func deleteAll(_ sourcePath: String) throws {
        try deleteAllCore(sourcePath)
    }

    /// Sets or clears the hidden flag Finder honours. The flag is local to this Mac: cloud-sync
    /// services do not carry it to other devices.
    public static func applyVisibility(_ sourcePath: String, hidden: Bool) {
        var url = URL(fileURLWithPath: sidecarPath(for: sourcePath))
        guard let isHidden = try? url.resourceValues(forKeys: [.isHiddenKey]).isHidden, isHidden != hidden,
              !mustBeLeftAlone(url.path) else {
            return
        }

        var values = URLResourceValues()
        values.isHidden = hidden
        try? url.setResourceValues(values)
    }

    /// Moves a document's sidecar (current name and, if still unmigrated, any older naming) to follow a rename on disk.
    public static func renameSidecar(from oldSourcePath: String, to newSourcePath: String) {
        let oldSidecar = sidecarPath(for: oldSourcePath)
        if !mustBeLeftAlone(oldSidecar) {
            moveIfExists(from: oldSidecar, to: sidecarPath(for: newSourcePath))
        }
        for (oldPath, newPath) in zip(legacyPaths(for: oldSourcePath), legacyPaths(for: newSourcePath)) {
            moveIfExists(from: oldPath, to: newPath)
        }
    }

    /// True when the file at a sidecar's name must not be hidden or moved as if it were the
    /// history: another kind of file, such as an exported settings file, or one that cannot be
    /// read to tell what it is.
    private static func mustBeLeftAlone(_ path: String) -> Bool {
        guard let data = try? Data(contentsOf: URL(fileURLWithPath: path)) else {
            return true
        }
        do {
            _ = try SnapshotSidecar.decode(data)
            return false
        } catch {
            return error as? GlystrataError == .notSnapshotSidecar
        }
    }

    private static func moveIfExists(from oldPath: String, to newPath: String) {
        guard PathUtilities.fileExists(oldPath), !PathUtilities.fileExists(newPath) else {
            return
        }

        // On failure the sidecar stays under its old name; it simply won't be found until the user retries.
        try? FileManager.default.moveItem(atPath: oldPath, toPath: newPath)
    }

    /// Never replaces anything under the sidecar's name that is not a history this build can read:
    /// a settings export, a newer format, a damaged sidecar, or a file it cannot read to tell.
    /// Deleting all snapshots is the one way to clear a damaged sidecar.
    private func writeCore(_ fullPath: String, snapshots: [SnapshotInfo]) throws {
        let sidecarPath = Self.sidecarPath(for: fullPath)
        if PathUtilities.fileExists(sidecarPath) {
            _ = try SnapshotSidecar.decode(Data(contentsOf: URL(fileURLWithPath: sidecarPath)))
        }
        let sidecar = SnapshotSidecar(
            sourcePath: fullPath,
            snapshots: snapshots.sorted { $0.createdUtc > $1.createdUtc }.map(SnapshotEntry.init))
        let data = try CoreJSON.makeEncoder().encode(sidecar)
        try AtomicFileWriter.writeText(String(decoding: data, as: UTF8.self), to: sidecarPath)
        Self.applyVisibility(fullPath, hidden: hideSidecarFiles)
    }

    /// A file that turns out to be a settings export or a newer format is left alone. A damaged
    /// sidecar may still go: deleting it is the way out of a history that will not open.
    private func deleteAllCore(_ sourcePath: String) throws {
        let paths = ([Self.sidecarPath(for: sourcePath)] + Self.legacyPaths(for: sourcePath)).filter(PathUtilities.fileExists)
        for path in paths {
            do {
                _ = try SnapshotSidecar.decode(Data(contentsOf: URL(fileURLWithPath: path)))
            } catch GlystrataError.corruptSnapshotSidecar {
                continue
            }
        }
        for path in paths {
            try FileManager.default.removeItem(atPath: path)
        }
    }

    private func readSidecar(_ sourcePath: String) throws -> SnapshotSidecar {
        let sidecarPath = Self.sidecarPath(for: sourcePath)
        if !PathUtilities.fileExists(sidecarPath) {
            Self.migrateLegacySidecar(sourcePath, to: sidecarPath)
        }

        // Migration may have failed (e.g. the old file is locked); read it in place rather than
        // reporting an empty history.
        let readPath = PathUtilities.fileExists(sidecarPath)
            ? sidecarPath
            : Self.legacyPaths(for: sourcePath).first(where: PathUtilities.fileExists) ?? sidecarPath
        guard PathUtilities.fileExists(readPath) else {
            return SnapshotSidecar(sourcePath: PathUtilities.fullPath(sourcePath))
        }

        let sidecar = try SnapshotSidecar.decode(Data(contentsOf: URL(fileURLWithPath: readPath)))
        Self.applyVisibility(sourcePath, hidden: hideSidecarFiles)
        return sidecar
    }
}
