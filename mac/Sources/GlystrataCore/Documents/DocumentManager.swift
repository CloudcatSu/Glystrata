import Foundation
import Observation

@MainActor
@Observable
public final class DocumentManager {
    private var documentsByKey: [String: DocumentSession] = [:]
    private var viewsByID: [UUID: DocumentViewState] = [:]

    // The newest save queued for each document. A save waits for the one before it, so overlapping
    // saves of the same file land in the order they were asked for.
    @ObservationIgnored private var saveTails: [UUID: Task<SaveResult, Never>] = [:]
    // Save As targets being written right now, by document key, so two documents cannot both be
    // moved onto the same file while the first write is still under way.
    @ObservationIgnored private var saveAsTargets: [String: UUID] = [:]
    @ObservationIgnored private let codec: FileCodec
    @ObservationIgnored private let persistence: FilePersistenceService

    public init(codec: FileCodec = FileCodec(), persistence: FilePersistenceService? = nil) {
        self.codec = codec
        self.persistence = persistence ?? FilePersistenceService(codec: codec)
    }

    public var documents: [DocumentSession] { Array(documentsByKey.values) }

    public var views: [DocumentViewState] { Array(viewsByID.values) }

    public func open(_ path: String) throws -> DocumentSession {
        let fullPath = PathUtilities.fullPath(path)
        let key = PathUtilities.canonicalKey(fullPath)
        if let existing = documentsByKey[key] {
            return existing
        }

        guard PathUtilities.fileExists(fullPath) else {
            throw GlystrataError.fileNotFound(path: fullPath)
        }

        let decoded = try codec.read(path: fullPath)
        let document = DocumentSession(
            filePath: fullPath,
            text: decoded.text,
            encoding: decoded.encoding,
            lineEnding: decoded.lineEnding,
            fingerprint: decoded.fingerprint)
        documentsByKey[key] = document
        return document
    }

    public func openView(
        _ path: String,
        paneID: UUID,
        sourceGroupID: UUID? = nil,
        newView: Bool = false
    ) throws -> DocumentViewState {
        let document = try open(path)
        if !newView, let existing = viewsByID.values.first(where: { $0.document === document }) {
            existing.sourceGroupID = sourceGroupID ?? existing.sourceGroupID
            return existing
        }

        return createView(document, sourceGroupID: sourceGroupID, paneID: paneID)
    }

    public func createUntitled(paneID: UUID, sourceGroupID: UUID? = nil) -> DocumentViewState {
        let document = DocumentSession(filePath: nil, text: "", encoding: .utf8, lineEnding: .lf)
        documentsByKey[document.documentKey] = document
        return createView(document, sourceGroupID: sourceGroupID, paneID: paneID)
    }

    public func createView(_ document: DocumentSession, sourceGroupID: UUID?, paneID: UUID) -> DocumentViewState {
        let nextOrder = (viewsByID.values.filter { $0.paneID == paneID }.map(\.tabOrder).max() ?? -1) + 1
        let view = DocumentViewState(document: document, sourceGroupID: sourceGroupID, paneID: paneID)
        view.tabOrder = nextOrder
        viewsByID[view.viewID] = view
        return view
    }

    /// Applies a new tab order within a pane after a drag-drop reorder.
    public func reorderViews(paneID: UUID, orderedViewIDs: [UUID]) {
        for (index, viewID) in orderedViewIDs.enumerated() {
            if let view = viewsByID[viewID], view.paneID == paneID {
                view.tabOrder = index
            }
        }
    }

    public func closeView(_ viewID: UUID) {
        guard let view = viewsByID.removeValue(forKey: viewID) else {
            return
        }

        if !viewsByID.values.contains(where: { $0.document === view.document }) {
            // Only if the key still points at this document: another one may own the path by now.
            if documentsByKey[view.document.documentKey] === view.document {
                documentsByKey.removeValue(forKey: view.document.documentKey)
            }
            saveTails.removeValue(forKey: view.document.sessionID)
        }
    }

    /// `stillWanted` is asked when the save's turn comes, before the text is taken: a save queued
    /// behind another one may no longer be wanted by then. A no writes nothing and returns `.cancelled`.
    public func save(_ document: DocumentSession, stillWanted: (@MainActor () -> Bool)? = nil) async -> SaveResult {
        guard document.filePath != nil else {
            return .failed("未命名文件必須先另存新檔。")
        }

        return await enqueueSave(document, to: nil, stillWanted: stillWanted)
    }

    /// Waits until every save already queued for `document` has finished.
    public func finishSaves(of document: DocumentSession) async {
        _ = await saveTails[document.sessionID]?.value
    }

    /// Refused, without writing, when another open document already has `path`: the two buffers
    /// would then take turns overwriting the same file.
    public func saveAs(_ document: DocumentSession, to path: String) async -> SaveResult {
        if isOwnedByAnotherDocument(path, document) {
            return .failed(.saveTargetOpenElsewhere)
        }
        return await enqueueSave(document, to: path)
    }

    private func isOwnedByAnotherDocument(_ path: String, _ document: DocumentSession) -> Bool {
        let key = PathUtilities.canonicalKey(path)
        if let owner = documentsByKey[key], owner !== document {
            return true
        }
        if let writer = saveAsTargets[key], writer != document.sessionID {
            return true
        }
        return false
    }

    /// Repoints a document at a path whose file was already moved on disk (e.g. a rename), without re-saving its content.
    public func renamePath(_ document: DocumentSession, to newPath: String) {
        rekey(document, to: newPath)
    }

    public func findView(_ viewID: UUID) -> DocumentViewState? {
        viewsByID[viewID]
    }

    public func findDocument(_ path: String) -> DocumentSession? {
        documentsByKey[PathUtilities.canonicalKey(path)]
    }

    public nonisolated static func canonicalizePath(_ path: String) -> String {
        PathUtilities.canonicalKey(path)
    }

    /// `newPath` is nil for a plain save. For Save As the document only moves to the new path once
    /// the write has succeeded, so a failed Save As leaves it exactly where it was.
    ///
    /// A plain save looks at the file once more right before writing and writes nothing if another
    /// program has changed it since, unless the user agreed to replace that exact version. A file
    /// that is gone is put back; one that is there but cannot be looked at is not written over
    /// blind, and the save fails. Save As skips that check: the save panel has already asked
    /// whether to replace the file there.
    private func enqueueSave(
        _ document: DocumentSession,
        to newPath: String?,
        stillWanted: (@MainActor () -> Bool)? = nil
    ) async -> SaveResult {
        let previous = saveTails[document.sessionID]
        let task = Task { @MainActor () -> SaveResult in
            _ = await previous?.value
            if let stillWanted, !stillWanted() {
                return .cancelled
            }
            guard let path = newPath ?? document.filePath else {
                return .failed("未命名文件必須先另存新檔。")
            }

            if newPath == nil {
                do {
                    if !document.mayOverwrite(try FileFingerprint.read(path: path)) {
                        return .externalConflict
                    }
                } catch CocoaError.fileReadNoSuchFile {
                    // Deleted or moved away: writing puts it back.
                } catch {
                    let message = "儲存失敗：\(error.localizedDescription)"
                    document.setSaveError(message)
                    return .failed(message)
                }
            }
            var targetKey: String?
            if newPath != nil {
                if isOwnedByAnotherDocument(path, document) {
                    return .failed(.saveTargetOpenElsewhere)
                }
                let key = PathUtilities.canonicalKey(path)
                saveAsTargets[key] = document.sessionID
                targetKey = key
            }
            defer {
                if let targetKey, saveAsTargets[targetKey] == document.sessionID {
                    saveAsTargets.removeValue(forKey: targetKey)
                }
            }

            let text = document.text
            do {
                let fingerprint = try await persistence.save(
                    text: text,
                    to: path,
                    encoding: document.encoding,
                    lineEnding: document.lineEnding)
                if newPath != nil {
                    rekey(document, to: path)
                }
                document.markSaved(fingerprint, savedText: text)
                return .succeeded(fingerprint)
            } catch {
                let message = "儲存失敗：\(error.localizedDescription)"
                document.setSaveError(message)
                return .failed(message)
            }
        }
        saveTails[document.sessionID] = task
        return await task.value
    }

    private func rekey(_ document: DocumentSession, to path: String) {
        let oldKey = document.documentKey
        // Its last tab may have closed while the file was written; a closed document owns no path.
        let isStillOpen = documentsByKey[oldKey] === document
        document.setFilePath(path)
        if isStillOpen {
            documentsByKey.removeValue(forKey: oldKey)
            documentsByKey[document.documentKey] = document
        }
    }
}
