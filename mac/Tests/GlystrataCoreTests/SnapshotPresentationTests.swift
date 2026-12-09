import Foundation
import Testing
@testable import GlystrataCore

@Suite struct SnapshotPresentationTests {
    @Test func deleteAllIsOfferedForAHistoryOrADamagedOne() {
        #expect(SnapshotPresentation.canDeleteAll(snapshotCount: 2, loadError: nil))
        #expect(!SnapshotPresentation.canDeleteAll(snapshotCount: 0, loadError: nil))
        #expect(SnapshotPresentation.canDeleteAll(snapshotCount: 0, loadError: GlystrataError.corruptSnapshotSidecar))
        #expect(!SnapshotPresentation.canDeleteAll(snapshotCount: 0, loadError: GlystrataError.notSnapshotSidecar))
        #expect(!SnapshotPresentation.canDeleteAll(snapshotCount: 0, loadError: GlystrataError.snapshotSidecarTooNew))
        #expect(!SnapshotPresentation.canDeleteAll(snapshotCount: 0, loadError: CocoaError(.fileReadNoPermission)))
    }

    @Test func timestampUsesTheGivenTimeZone() throws {
        let utc = Date(timeIntervalSince1970: 1_791_000_000) // 2026-10-03 04:00:00 UTC
        let taipei = try #require(TimeZone(identifier: "Asia/Taipei"))
        let utcZone = try #require(TimeZone(identifier: "UTC"))
        #expect(SnapshotPresentation.timestamp(utc, timeZone: utcZone) == "2026-10-03 04:00:00")
        #expect(SnapshotPresentation.timestamp(utc, timeZone: taipei) == "2026-10-03 12:00:00")
    }

    @MainActor @Test func headerCountsUtf16UnitsWithGrouping() throws {
        let zone = try #require(TimeZone(identifier: "UTC"))
        let snapshot = SnapshotInfo(
            id: UUID(), createdUtc: Date(timeIntervalSince1970: 0), text: String(repeating: "a", count: 1234),
            encoding: .utf8, lineEnding: .lf, sourceFingerprint: nil)
        // The label is the status bar's, in either interface language.
        for (language, expected) in [(AppLanguage.traditionalChinese, "字元 1,234"), (.english, "Characters 1,234")] {
            let label = LocalizationService(language: language).get("status.characters")
            #expect(SnapshotPresentation.header(for: snapshot, characterLabel: label, timeZone: zone)
                == "1970-01-01 00:00:00  ·  \(expected)")
        }
    }

    @Test func multiLineNoteIsOnlyRewrittenWhenTheFieldWasEdited() {
        let stored = "第一行\r\n第二行\n第三行"
        #expect(SnapshotPresentation.notePreview(stored) == "第一行 第二行 第三行")
        // Untouched field: the stored note keeps its line breaks.
        #expect(SnapshotPresentation.editedNote(stored: stored, fieldText: "第一行 第二行 第三行") == nil)
        #expect(SnapshotPresentation.editedNote(stored: stored, fieldText: "改過了") == "改過了")
        #expect(SnapshotPresentation.editedNote(stored: "", fieldText: "新註解") == "新註解")
        #expect(SnapshotPresentation.editedNote(stored: "舊", fieldText: "") == "")
    }

    @Test func diffPrefixes() {
        #expect(SnapshotPresentation.diffPrefix(.added) == "+ ")
        #expect(SnapshotPresentation.diffPrefix(.removed) == "- ")
        #expect(SnapshotPresentation.diffPrefix(.unchanged) == "  ")
    }
}
