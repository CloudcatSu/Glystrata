import Foundation

public enum GlystrataError: LocalizedError, Equatable, Sendable {
    case unsupportedTextEncoding(String)
    case fileNotFound(path: String)
    case readOnlyFile
    case untitledNeedsSaveAs
    case corruptSnapshotSidecar
    case missingDirectory(String)
    /// The `.gss` beside the document is something else under the same name (an exported settings file).
    case notSnapshotSidecar
    /// The snapshot file was written by a newer Glystrata in a format this one does not know.
    case snapshotSidecarTooNew
    /// Save As onto a file that another open tab is editing.
    case saveTargetOpenElsewhere

    public var errorDescription: String? {
        switch self {
        case .unsupportedTextEncoding(let message):
            return message
        case .fileNotFound:
            return "找不到指定檔案。"
        case .readOnlyFile:
            return "檔案是唯讀檔案。"
        case .untitledNeedsSaveAs:
            return "未命名文件必須先使用另存新檔指定路徑。"
        case .corruptSnapshotSidecar:
            return "快照檔案格式損壞。"
        case .missingDirectory(let message):
            return message
        case .notSnapshotSidecar:
            return "同名的 .gss 檔案不是快照檔，沒有變更它。"
        case .snapshotSidecarTooNew:
            return "快照檔是較新版本的 Glystrata 建立的，這個版本無法安全修改它。"
        case .saveTargetOpenElsewhere:
            return "這個檔案正在另一個分頁中編輯，請先關閉那個分頁。"
        }
    }

    /// The interface-language string for this error, where the table has one. The text in
    /// `errorDescription` stays as the fallback for logs and for callers without a table.
    public var localizationKey: String? {
        switch self {
        case .corruptSnapshotSidecar: return "error.snapshotSidecarCorrupt"
        case .notSnapshotSidecar: return "error.notSnapshotSidecar"
        case .snapshotSidecarTooNew: return "error.snapshotSidecarTooNew"
        case .saveTargetOpenElsewhere: return "error.saveTargetOpenElsewhere"
        default: return nil
        }
    }
}
