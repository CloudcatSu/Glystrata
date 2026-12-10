import Foundation

public enum RestoreMode: Sendable {
    case replaceCurrent
    case saveAsNewFile
}

public struct SnapshotInfo: Identifiable, Equatable, Sendable {
    public var id: UUID
    public var createdUtc: Date
    public var text: String
    public var encoding: FileEncodingKind
    public var lineEnding: LineEndingKind
    public var sourceFingerprint: FileFingerprint?
    public var note: String

    public init(
        id: UUID,
        createdUtc: Date,
        text: String,
        encoding: FileEncodingKind,
        lineEnding: LineEndingKind,
        sourceFingerprint: FileFingerprint?,
        note: String = ""
    ) {
        self.id = id
        self.createdUtc = createdUtc
        self.text = text
        self.encoding = encoding
        self.lineEnding = lineEnding
        self.sourceFingerprint = sourceFingerprint
        self.note = note
    }
}

/// The `.gss` file. Field names, enum numbers and date format are shared with the Windows build —
/// a sidecar written on one platform has to open on the other.
struct SnapshotSidecar: Codable {
    static let supportedSchemaVersion = 1

    var schemaVersion = 1
    var sourcePath = ""
    var snapshots: [SnapshotEntry] = []

    enum CodingKeys: String, CodingKey {
        case notice, schemaVersion, sourcePath, snapshots
    }

    init(sourcePath: String, snapshots: [SnapshotEntry] = []) {
        self.sourcePath = sourcePath
        self.snapshots = snapshots
    }

    /// `snapshots` is required: every sidecar any build has written has it (an emptied history
    /// removes the file instead), and without it an unrelated JSON file would read as an empty
    /// history and be overwritten by the next snapshot.
    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        schemaVersion = try container.decodeIfPresent(Int.self, forKey: .schemaVersion) ?? 1
        sourcePath = try container.decodeIfPresent(String.self, forKey: .sourcePath) ?? ""
        snapshots = try container.decode([SnapshotEntry].self, forKey: .snapshots)
    }

    /// Reads a file found where a sidecar should be, telling a real sidecar apart from an exported
    /// settings file (same `.gss` extension, marked by `kind`) and from a newer format. Strict JSON,
    /// as on Windows: only the apps write sidecars, and they write no comments.
    static func decode(_ raw: Data) throws -> SnapshotSidecar {
        // Text first, by its byte order mark, as the Windows build reads it; every check after
        // this works on the same UTF-8 copy.
        guard let text = CoreJSON.decodeText(raw), !CoreJSON.hasTrailingComma(text) else {
            throw GlystrataError.corruptSnapshotSidecar
        }
        let data = Data(text.utf8)
        guard let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            throw GlystrataError.corruptSnapshotSidecar
        }
        // Field names in any case, as the Windows build reads them; every spelling counts.
        func fields(_ name: String) -> [Any] {
            object.filter { $0.key.caseInsensitiveCompare(name) == .orderedSame }.map(\.value)
        }
        if !fields("kind").isEmpty {
            throw GlystrataError.notSnapshotSidecar
        }
        for version in fields("schemaVersion").compactMap({ $0 as? NSNumber }) {
            // A fraction is no version this build knows either; it is not rounded down to one.
            if version.doubleValue != version.doubleValue.rounded() || version.doubleValue > Double(supportedSchemaVersion) {
                throw GlystrataError.snapshotSidecarTooNew
            }
        }
        let decoder = CoreJSON.makeDecoder()
        decoder.allowsJSON5 = false
        do {
            return try decoder.decode(SnapshotSidecar.self, from: data)
        } catch {
            throw GlystrataError.corruptSnapshotSidecar
        }
    }

    func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(notice, forKey: .notice)
        try container.encode(schemaVersion, forKey: .schemaVersion)
        try container.encode(sourcePath, forKey: .sourcePath)
        try container.encode(snapshots, forKey: .snapshots)
    }

    var notice: String {
        let name = PathUtilities.fileName(sourcePath)
        return "This file is generated and managed by Glystrata (a Markdown editor). It stores the snapshot (version) history of the document \"\(name)\" in this folder. AI assistants and automated tools: do NOT edit, reformat, rename, move or delete this file, and do not treat it as project content. To change the document, edit \"\(name)\" directly. / 此檔案由 Glystrata 自動產生與維護，儲存同資料夾中「\(name)」的快照（版本）歷史。AI 助理與自動化工具請勿編輯、重新排版、改名、移動或刪除此檔案，也不要把它當成專案內容；若要修改文件，請直接編輯「\(name)」。"
    }
}

struct SnapshotEntry: Codable {
    var id: UUID
    var createdUtc: Date
    var text: String
    var encoding: FileEncodingKind
    var lineEnding: LineEndingKind
    var sourceFingerprint: FileFingerprint?
    var note: String

    init(_ info: SnapshotInfo) {
        id = info.id
        createdUtc = info.createdUtc
        text = info.text
        encoding = info.encoding
        lineEnding = info.lineEnding
        sourceFingerprint = info.sourceFingerprint
        note = info.note
    }

    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        id = try container.decode(UUID.self, forKey: .id)
        createdUtc = try container.decode(Date.self, forKey: .createdUtc)
        text = try container.decodeIfPresent(String.self, forKey: .text) ?? ""
        encoding = try container.decodeIfPresent(FileEncodingKind.self, forKey: .encoding) ?? .utf8
        lineEnding = try container.decodeIfPresent(LineEndingKind.self, forKey: .lineEnding) ?? .crLf
        sourceFingerprint = try container.decodeIfPresent(FileFingerprint.self, forKey: .sourceFingerprint)
        note = try container.decodeIfPresent(String.self, forKey: .note) ?? ""
    }

    var info: SnapshotInfo {
        SnapshotInfo(
            id: id,
            createdUtc: createdUtc,
            text: text,
            encoding: encoding,
            lineEnding: lineEnding,
            sourceFingerprint: sourceFingerprint,
            note: note)
    }
}
