import Foundation
import Testing
@testable import GlystrataCore

@Suite struct FileCodecTests {
    @Test(arguments: [
        (FileEncodingKind.utf8, LineEndingKind.lf),
        (FileEncodingKind.utf8WithBom, LineEndingKind.crLf),
        (FileEncodingKind.utf16LittleEndian, LineEndingKind.cr)
    ])
    func roundTripKeepsEncodingAndLineEnding(encoding: FileEncodingKind, lineEnding: LineEndingKind) throws {
        let root = try TemporaryDirectory()
        let codec = FileCodec()
        let source = "標題\n第二行\n"
        let path = root.file("codec.txt")
        try codec.encode(source, encoding: encoding, lineEnding: lineEnding).write(to: URL(fileURLWithPath: path))

        let decoded = try codec.read(path: path)
        #expect(decoded.text == source)
        #expect(decoded.encoding == encoding)
        #expect(decoded.lineEnding == lineEnding)
    }

    @Test func rejectsUTF16BigEndianAndInvalidUTF8() {
        let codec = FileCodec()
        let fingerprint = FileFingerprint(length: 0, lastWriteTimeUtc: Date())
        #expect(throws: GlystrataError.self) {
            try codec.decode(Data([0xFE, 0xFF, 0x00, 0x41]), fingerprint: fingerprint)
        }
        #expect(throws: GlystrataError.self) {
            try codec.decode(Data([0x41, 0xFF, 0xFE, 0x42]), fingerprint: fingerprint)
        }
    }

    @Test func mixedLineEndingsPickTheMostCommon() {
        #expect(FileCodec.detectLineEnding("a\r\nb\r\nc\n") == .crLf)
        #expect(FileCodec.detectLineEnding("a\nb\nc\r\n") == .lf)
        #expect(FileCodec.detectLineEnding("a\rb\rc\n") == .cr)
        #expect(FileCodec.detectLineEnding("no line breaks") == .lf)
    }
}

@MainActor
@Suite struct DocumentManagerTests {
    @Test func viewsOfTheSameFileShareContentButNotScrollPosition() throws {
        let root = try TemporaryDirectory()
        let path = try root.write("# views", to: "views.md")
        let manager = DocumentManager()
        let first = try manager.openView(path, paneID: UUID())
        let second = try manager.openView(path, paneID: UUID(), newView: true)

        #expect(first.viewID != second.viewID)
        #expect(first.document === second.document)
        first.verticalOffset = 120
        second.verticalOffset = 480
        #expect(first.verticalOffset == 120)
        #expect(second.verticalOffset == 480)

        // Without newView, asking for the file again hands back a tab that is already open.
        let again = try manager.openView(path, paneID: UUID())
        #expect(again.document === first.document)
        #expect(manager.views.count == 2)
    }

    @Test func samePathSpelledDifferentlyIsTheSameDocument() throws {
        let root = try TemporaryDirectory()
        let path = try root.write("x", to: "Notes.md")
        let manager = DocumentManager()
        let document = try manager.open(path)
        let respelled = try manager.open(root.file("sub/../notes.MD"))
        #expect(respelled === document)
    }

    @Test func overlappingSavesAllComplete() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("before", to: "save.md")
        let manager = DocumentManager()
        let document = try manager.open(path)
        document.updateText("after")

        async let first = manager.save(document)
        async let second = manager.save(document)
        async let third = manager.save(document)
        async let fourth = manager.save(document)
        let results = await [first, second, third, fourth]

        #expect(results.allSatisfy { $0.success })
        let written = try readText(path)
        #expect(written == "after")
        #expect(!document.isModified)
    }

    @Test func failedSaveKeepsTheDocumentModified() async throws {
        let root = try TemporaryDirectory()
        let manager = DocumentManager()
        let document = DocumentSession(
            filePath: root.file("missing-directory/failed.md"),
            text: "initial",
            encoding: .utf8,
            lineEnding: .lf)
        document.updateText("changed")

        let result = await manager.save(document)
        #expect(!result.success)
        #expect(document.isModified)
        #expect(document.lastError?.isEmpty == false)
    }

    @Test func untitledDocumentNeedsSaveAsAndFailedSaveAsLeavesItUntitled() async throws {
        let root = try TemporaryDirectory()
        let manager = DocumentManager()
        let view = manager.createUntitled(paneID: UUID())
        let document = view.document
        document.updateText("draft")

        let unsaved = await manager.save(document)
        #expect(!unsaved.success)

        let failed = await manager.saveAs(document, to: root.file("missing-directory/draft.md"))
        #expect(!failed.success)
        #expect(document.isUntitled)

        let target = root.file("draft.md")
        let saved = await manager.saveAs(document, to: target)
        #expect(saved.success)
        #expect(!document.isUntitled)
        #expect(manager.findDocument(target) === document)
        let written = try readText(target)
        #expect(written == "draft")
    }

    /// Rewrites a file as another program would, making sure the size changes so the fingerprint
    /// differs even within one tick of the clock.
    private func changeOnDisk(_ path: String, to text: String) throws {
        try Data(text.utf8).write(to: URL(fileURLWithPath: path))
    }

    @Test func saveDoesNotReplaceAVersionWrittenByAnotherProgram() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("original", to: "conflict.md")
        let manager = DocumentManager()
        let document = try manager.open(path)
        document.updateText("mine")
        try changeOnDisk(path, to: "theirs, longer")

        let refused = await manager.save(document)
        #expect(!refused.success)
        #expect(refused.isExternalConflict)
        #expect(try readText(path) == "theirs, longer")
        #expect(document.isModified)
        #expect(document.lastError == nil)

        // "Keep local" for exactly that version lets the save through.
        document.acceptDiskVersion(try FileFingerprint.read(path: path))
        let saved = await manager.save(document)
        #expect(saved.success)
        #expect(try readText(path) == "mine")
        #expect(document.acceptedDiskFingerprint == nil)
    }

    @Test func agreeingToReplaceOneVersionDoesNotCoverTheNextOne() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("original", to: "twice.md")
        let manager = DocumentManager()
        let document = try manager.open(path)
        document.updateText("mine")
        try changeOnDisk(path, to: "theirs")
        document.acceptDiskVersion(try FileFingerprint.read(path: path))
        try changeOnDisk(path, to: "theirs again, longer")

        let refused = await manager.save(document)
        #expect(refused.isExternalConflict)
        #expect(try readText(path) == "theirs again, longer")
    }

    @Test func reloadingClearsAnEarlierAgreementToReplace() throws {
        let document = DocumentSession(filePath: "/tmp/reload.md", text: "a", encoding: .utf8, lineEnding: .lf)
        let theirs = FileFingerprint(length: 9, lastWriteTimeUtc: Date())
        document.acceptDiskVersion(theirs)
        #expect(document.mayOverwrite(theirs))
        document.applyLoadedContent("b", encoding: .utf8, lineEnding: .lf, fingerprint: FileFingerprint(length: 1, lastWriteTimeUtc: Date()))
        #expect(!document.mayOverwrite(theirs))
    }

    @Test func aQueuedSaveThatIsNoLongerWantedWritesNothing() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("original", to: "queued.md")
        let manager = DocumentManager()
        let document = try manager.open(path)
        document.updateText("first")
        let wanted = Flag()

        let first = Task { await manager.save(document) }
        let second = Task { await manager.save(document) { wanted.value } }
        // Decided while the second save waits its turn behind the first.
        wanted.value = false
        #expect(await first.value.success)
        let skipped = await second.value
        #expect(skipped.isCancelled)
        #expect(!skipped.success)
        #expect(try readText(path) == "first")
    }

    @Test func aReadTakesItsFingerprintFromTheFileItRead() throws {
        let root = try TemporaryDirectory()
        let path = try root.write("content", to: "read.md")
        let decoded = try FileCodec().read(path: path)
        // The same way of reading the fingerprint as every later check, so nothing differs by rounding.
        #expect(decoded.fingerprint == (try FileFingerprint.read(path: path)))
        #expect(decoded.fingerprint.length == 7)

        #expect(throws: CocoaError.self) { try FileFingerprint.read(path: root.file("missing.md")) }
        do {
            _ = try FileFingerprint.read(path: root.file("missing.md"))
        } catch let error as CocoaError {
            #expect(error.code == .fileReadNoSuchFile)
        }
    }

    @Test func savingAFileThatWasDeletedPutsItBack() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("original", to: "deleted.md")
        let manager = DocumentManager()
        let document = try manager.open(path)
        try FileManager.default.removeItem(atPath: path)
        document.updateText("restored")

        let saved = await manager.save(document)
        #expect(saved.success)
        #expect(try readText(path) == "restored")
    }

    @Test func aFileThatIsThereButCannotBeLookedAtIsNotWrittenOver() async throws {
        let root = try TemporaryDirectory()
        let folder = root.file("locked")
        try FileManager.default.createDirectory(atPath: folder, withIntermediateDirectories: false)
        let path = folder + "/doc.md"
        try Data("original".utf8).write(to: URL(fileURLWithPath: path))
        let manager = DocumentManager()
        let document = try manager.open(path)
        document.updateText("local")
        // A folder that cannot be searched: the file is there, but its size and date cannot be read.
        try FileManager.default.setAttributes([.posixPermissions: 0o000], ofItemAtPath: folder)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: folder) }

        let saved = await manager.save(document)
        #expect(!saved.success)
        #expect(!saved.isExternalConflict)
        #expect(document.isModified)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: folder)
        #expect(try readText(path) == "original")
    }

    @Test func saveAsOntoAFileOpenInAnotherTabIsRefused() async throws {
        let root = try TemporaryDirectory()
        let target = try root.write("open elsewhere", to: "target.md")
        let source = try root.write("source", to: "source.md")
        let manager = DocumentManager()
        let targetDocument = try manager.openView(target, paneID: UUID()).document
        let sourceView = try manager.openView(source, paneID: UUID())
        sourceView.document.updateText("would overwrite")

        let refused = await manager.saveAs(sourceView.document, to: root.file("TARGET.md"))
        #expect(!refused.success)
        #expect(refused.error == .saveTargetOpenElsewhere)
        #expect(try readText(target) == "open elsewhere")
        #expect(sourceView.document.filePath == PathUtilities.fullPath(source))
        #expect(manager.findDocument(target) === targetDocument)

        // Saving a document as its own path is still a plain overwrite of itself.
        let own = await manager.saveAs(sourceView.document, to: source)
        #expect(own.success)
    }

    @Test func twoSaveAsOntoTheSameNewFileCannotBothWin() async throws {
        let root = try TemporaryDirectory()
        let manager = DocumentManager()
        let first = manager.createUntitled(paneID: UUID()).document
        let second = manager.createUntitled(paneID: UUID()).document
        first.updateText("first")
        second.updateText("second")
        let target = root.file("same.md")

        async let a = manager.saveAs(first, to: target)
        async let b = manager.saveAs(second, to: target)
        let results = await [a, b]

        #expect(results.filter(\.success).count == 1)
        let winner = results[0].success ? first : second
        #expect(manager.findDocument(target) === winner)
        #expect(try readText(target) == winner.text)
    }

    @Test func closingATabOnlyForgetsThePathItStillOwns() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("x", to: "owned.md")
        let manager = DocumentManager()
        let view = try manager.openView(path, paneID: UUID())
        // The document moves away; another one opens at the old path.
        #expect(await manager.saveAs(view.document, to: root.file("moved.md")).success)
        let newcomer = try manager.openView(path, paneID: UUID()).document

        manager.closeView(view.viewID)
        #expect(manager.findDocument(path) === newcomer)
        #expect(manager.findDocument(root.file("moved.md")) == nil)
    }

    @Test func aSaveAsFinishingAfterItsLastTabClosedDoesNotReopenIt() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("x", to: "closing.md")
        let manager = DocumentManager()
        let view = try manager.openView(path, paneID: UUID())
        let target = root.file("saved-while-closing.md")

        async let saved = manager.saveAs(view.document, to: target)
        manager.closeView(view.viewID)
        #expect(await saved.success)
        #expect(try readText(target) == "x")
        #expect(manager.findDocument(target) == nil)
        #expect(manager.documents.isEmpty)
    }

    @Test func pathKeysFoldCaseOnlyWhereTheVolumeDoes() throws {
        let root = try TemporaryDirectory()
        let lower = root.file("case.md")
        let upper = root.file("CASE.md")
        let sameFile = PathUtilities.canonicalKey(lower) == PathUtilities.canonicalKey(upper)
        #expect(sameFile == !PathUtilities.isCaseSensitiveVolume(root.path))
    }

    /// Needs a folder on a case-sensitive volume, which a normal Mac does not have; set
    /// GLYSTRATA_CASE_SENSITIVE_DIR to one (e.g. a mounted case-sensitive APFS disk image) to run it.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["GLYSTRATA_CASE_SENSITIVE_DIR"] != nil))
    func filesDifferingOnlyInCaseStayApartOnACaseSensitiveVolume() throws {
        let folder = try #require(ProcessInfo.processInfo.environment["GLYSTRATA_CASE_SENSITIVE_DIR"])
        #expect(PathUtilities.isCaseSensitiveVolume(folder))
        let name = "case-\(UUID().uuidString)"
        let lower = (folder as NSString).appendingPathComponent("\(name).md")
        let upper = (folder as NSString).appendingPathComponent("\(name.uppercased()).md")
        try Data("lower".utf8).write(to: URL(fileURLWithPath: lower))
        try Data("UPPER".utf8).write(to: URL(fileURLWithPath: upper))
        defer {
            try? FileManager.default.removeItem(atPath: lower)
            try? FileManager.default.removeItem(atPath: upper)
        }

        let manager = DocumentManager()
        let first = try manager.open(lower)
        let second = try manager.open(upper)
        #expect(first !== second)
        #expect(first.text == "lower")
        #expect(second.text == "UPPER")
    }

    @Test func editsMadeWhileSavingStayModified() throws {
        let document = DocumentSession(filePath: "/tmp/typing.md", text: "one", encoding: .utf8, lineEnding: .lf)
        document.updateText("two")
        let written = document.text
        document.updateText("three")
        document.markSaved(FileFingerprint(length: 3, lastWriteTimeUtc: Date()), savedText: written)
        #expect(document.isModified)
    }

    @Test func compositionOnlyEditCountsAsModified() {
        let document = DocumentSession(filePath: nil, text: "\u{00E9}", encoding: .utf8, lineEnding: .lf)
        document.updateText("e\u{0301}")
        #expect(document.isModified)
    }

    @Test func saveReplacesContentAndKeepsLineEndings() async throws {
        let root = try TemporaryDirectory()
        let path = root.file("crlf.txt")
        try Data("a\r\nb\r\n".utf8).write(to: URL(fileURLWithPath: path))
        let manager = DocumentManager()
        let document = try manager.open(path)
        #expect(document.text == "a\nb\n")
        document.updateText("a\nb\nc\n")
        let saved = await manager.save(document)
        #expect(saved.success)
        let bytes = try Data(contentsOf: URL(fileURLWithPath: path))
        #expect(bytes == Data("a\r\nb\r\nc\r\n".utf8))
        let leftovers = try FileManager.default.contentsOfDirectory(atPath: root.path).filter { $0.hasSuffix(".tmp") }
        #expect(leftovers.isEmpty)
    }
}

@Suite struct PaneLayoutTests {
    @Test func removingAPaneCollapsesItsSplit() {
        let first = UUID()
        let second = UUID()
        let third = UUID()
        let root = PaneLayoutNode.split(
            id: UUID(),
            orientation: .horizontal,
            ratio: 0.5,
            first: .editorPane(paneID: first),
            second: .split(
                id: UUID(),
                orientation: .vertical,
                ratio: 0.5,
                first: .editorPane(paneID: second),
                second: .editorPane(paneID: third)))

        #expect(PaneLayoutOperations.paneIDs(root) == [first, second, third])
        let result = PaneLayoutOperations.removePane(root, paneID: second)
        #expect(result.removed)
        let remaining = try! #require(result.node)
        #expect(PaneLayoutOperations.paneIDs(remaining) == [first, third])
        #expect(!PaneLayoutOperations.containsPane(remaining, paneID: second))

        let collapsed = PaneLayoutOperations.collapseToSinglePane(root)
        #expect(collapsed == .editorPane(paneID: first))
    }
}

@Suite struct PaneSplitTests {
    @Test func splittingPutsTheNewPaneBesideTheOldOne() {
        let first = UUID()
        let second = UUID()
        let third = UUID()
        let once = PaneLayoutOperations.replacePaneWithSplit(.editorPane(paneID: first), paneID: first, orientation: .horizontal, newPaneID: second)
        #expect(PaneLayoutOperations.paneIDs(once) == [first, second])

        let twice = PaneLayoutOperations.replacePaneWithSplit(once, paneID: second, orientation: .vertical, newPaneID: third)
        #expect(PaneLayoutOperations.paneIDs(twice) == [first, second, third])
        guard case .split(let outerID, .horizontal, 0.5, .editorPane(first), .split(_, .vertical, 0.5, _, _)) = twice else {
            Issue.record("unexpected layout: \(twice)")
            return
        }

        let resized = PaneLayoutOperations.settingRatio(twice, splitID: outerID, ratio: 0.99)
        guard case .split(_, _, let ratio, _, .split(_, _, let innerRatio, _, _)) = resized else {
            Issue.record("unexpected layout: \(resized)")
            return
        }
        #expect(ratio == 0.9)
        #expect(innerRatio == 0.5)
    }
}

@Suite struct TextMetricsTests {
    @Test func countsUserPerceivedCharacters() {
        let text = "A\u{0301} B\n"
        #expect(TextMetrics.countCharacters(text, mode: .includeWhitespace) == 4)
        #expect(TextMetrics.countCharacters(text, mode: .excludeWhitespace) == 2)
        #expect(TextMetrics.countCharacters(text, mode: .excludeLineBreaks) == 3)
        #expect(TextMetrics.countCharacters(nil, mode: .includeWhitespace) == 0)
    }
}

@Suite struct TextDiffTests {
    @Test func marksRemovedAndAddedLines() {
        let diff = TextDiffService().compare("a\nb\n", "a\nc\n")
        #expect(diff.contains { $0.kind == .removed && $0.text == "b" && $0.leftLine == 2 })
        #expect(diff.contains { $0.kind == .added && $0.text == "c" && $0.rightLine == 2 })
        #expect(diff.first == DiffLine(kind: .unchanged, text: "a", leftLine: 1, rightLine: 1))
    }
}

@Suite struct MarkdownFormattingTests {
    let service = MarkdownFormattingService()

    @Test func wrapsSelectionInBold() {
        let bold = service.apply("Hello", selectionStart: 0, selectionLength: 5, command: .bold)
        #expect(bold == MarkdownEditResult(text: "**Hello**", selectionStart: 2, selectionLength: 5))
    }

    @Test func insertsPlaceholderWhenNothingIsSelected() {
        let bold = service.apply("", selectionStart: 0, selectionLength: 0, command: .bold)
        #expect(bold == MarkdownEditResult(text: "**bold**", selectionStart: 2, selectionLength: 4))
    }

    @Test func changesHeadingLevel() {
        let heading = service.apply("# Hello\nWorld", selectionStart: 0, selectionLength: 7, command: .heading2)
        #expect(heading.text == "## Hello\nWorld")
        let caretOnly = service.apply("# Hello", selectionStart: 4, selectionLength: 0, command: .heading3)
        #expect(caretOnly == MarkdownEditResult(text: "### Hello", selectionStart: 6, selectionLength: 0))
    }

    @Test func togglesListPrefixes() {
        #expect(service.apply("a\nb", selectionStart: 0, selectionLength: 3, command: .unorderedList).text == "- a\n- b")
        #expect(service.apply("- a\n- b", selectionStart: 0, selectionLength: 7, command: .unorderedList).text == "a\nb")
        #expect(service.apply("a\nb", selectionStart: 0, selectionLength: 3, command: .orderedList).text == "1. a\n1. b")
        #expect(service.apply("  2) a", selectionStart: 0, selectionLength: 6, command: .orderedList).text == "  a")
        #expect(service.apply("> a", selectionStart: 0, selectionLength: 3, command: .quote).text == "a")
    }

    @Test func buildsLinkAroundSelection() {
        let link = service.apply("文件", selectionStart: 0, selectionLength: 2, command: .link, linkURL: "https://example.com")
        #expect(link == MarkdownEditResult(text: "[文件](https://example.com)", selectionStart: 1, selectionLength: 2))
    }

    @Test func togglesCodeFence() {
        let code = service.apply("value", selectionStart: 0, selectionLength: 5, command: .codeBlock)
        #expect(code == MarkdownEditResult(text: "```\nvalue\n```", selectionStart: 4, selectionLength: 5))
        let unwrapped = service.apply(code.text, selectionStart: 0, selectionLength: code.text.utf16.count, command: .codeBlock)
        #expect(unwrapped.text == "value")
    }

    @Test func offsetsAreUTF16SoEmojiDoNotShiftTheSelection() {
        // "😀" is one character but two UTF-16 units; the selection covers "b" only.
        let result = service.apply("😀b", selectionStart: 2, selectionLength: 1, command: .bold)
        #expect(result == MarkdownEditResult(text: "😀**b**", selectionStart: 4, selectionLength: 1))
    }
}

@MainActor private final class Flag {
    var value = true
}
