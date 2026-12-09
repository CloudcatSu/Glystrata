import Foundation

enum PathUtilities {
    /// Absolute path with "." and ".." collapsed. Purely lexical: symlinks are left alone so the
    /// path the user opened is the path we show and store.
    static func fullPath(_ path: String) -> String {
        URL(fileURLWithPath: path).standardizedFileURL.path
    }

    /// Key for "is this the same file?". Precomposed because macOS APIs hand back the same file
    /// name in either composed or decomposed form depending on where the path came from. Case-folded
    /// only on a case-insensitive volume (the macOS default): on a case-sensitive one "a.md" and
    /// "A.md" are two different files.
    static func canonicalKey(_ path: String) -> String {
        let full = fullPath(path)
        let composed = full.precomposedStringWithCanonicalMapping
        return isCaseSensitiveVolume(full) ? composed : composed.uppercased()
    }

    /// Whether the volume holding `path` tells "a" from "A". The path need not exist yet (a Save As
    /// target): the nearest folder above it that does exist decides.
    static func isCaseSensitiveVolume(_ path: String) -> Bool {
        var url = URL(fileURLWithPath: path)
        while !FileManager.default.fileExists(atPath: url.path), url.path != "/" {
            url.deleteLastPathComponent()
        }
        return (try? url.resourceValues(forKeys: [.volumeSupportsCaseSensitiveNamesKey]))?
            .volumeSupportsCaseSensitiveNames ?? false
    }

    /// The real location of an existing file or folder, with every symlink on the way followed.
    /// Nil when nothing is there.
    static func resolvedPath(_ path: String) -> String? {
        guard let resolved = realpath(fullPath(path), nil) else {
            return nil
        }
        defer { free(resolved) }
        return String(cString: resolved)
    }

    static func fileName(_ path: String) -> String {
        (path as NSString).lastPathComponent
    }

    static func directory(_ path: String) -> String {
        (path as NSString).deletingLastPathComponent
    }

    static func fileExists(_ path: String) -> Bool {
        var isDirectory: ObjCBool = false
        return FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory) && !isDirectory.boolValue
    }

    static func directoryExists(_ path: String) -> Bool {
        var isDirectory: ObjCBool = false
        return FileManager.default.fileExists(atPath: path, isDirectory: &isDirectory) && isDirectory.boolValue
    }
}

extension String {
    /// Length in UTF-16 code units — the unit NSTextView ranges, caret offsets and the Windows
    /// build's string indices are all measured in.
    var utf16Length: Int { utf16.count }

    /// Code-unit equality. Swift's `==` treats canonically equivalent strings as equal, which would
    /// make a composed-to-decomposed edit look like "nothing changed".
    func ordinalEquals(_ other: String) -> Bool {
        utf8.elementsEqual(other.utf8)
    }
}
