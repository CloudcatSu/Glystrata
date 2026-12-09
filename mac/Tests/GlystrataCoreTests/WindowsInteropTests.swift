import Foundation
import Testing
@testable import GlystrataCore

// Section 4 of docs/plans/2026-12-09-audit-fixes.md, Mac half. The samples are shaped exactly like
// the Windows build (win/audit-fixes c2b30f0) writes them: System.Text.Json, indented, CRLF.
@MainActor
@Suite struct WindowsInteropTests {
    // SettingsWindow.ExportSettings: SerializeToNode(AppSettings, camelCase, numeric enums,
    // default encoder escapes non-ASCII), then node["kind"] appended last; File.WriteAllText (UTF-8, no BOM).
    static let windowsSettingsExport = [
        "{",
        "  \"schemaVersion\": 1,",
        "  \"language\": 0,",
        "  \"theme\": 0,",
        "  \"lightEditorPalette\": {",
        "    \"colors\": {",
        "      \"plain\": \"#1F2328\",",
        "      \"heading\": \"#0969DA\",",
        "      \"yaml-key\": \"#0550AE\"",
        "    }",
        "  },",
        "  \"darkEditorPalette\": {",
        "    \"colors\": {",
        "      \"plain\": \"#E6EDF3\"",
        "    }",
        "  },",
        "  \"lightReaderPalette\": {",
        "    \"colors\": {",
        "      \"text\": \"#24292F\"",
        "    }",
        "  },",
        "  \"darkReaderPalette\": {",
        "    \"colors\": {",
        "      \"text\": \"#E6EAF0\"",
        "    }",
        "  },",
        "  \"previewTypography\": {",
        "    \"h1Size\": 32,",
        "    \"lineSpacing\": 1.35,",
        "    \"paragraphSpacing\": 10,",
        "    \"headingSpacing\": 14",
        "  },",
        "  \"snapshotIntervalMinutes\": 5,",
        "  \"maxSnapshotsPerFile\": 20,",
        "  \"characterCountMode\": 0,",
        "  \"showFormattingToolbar\": false,",
        "  \"hideSnapshotFiles\": true,",
        "  \"groupColors\": [",
        "    \"#E5534B\",",
        "    \"#\\u7D05\"",
        "  ],",
        "  \"groupSelectionTint\": 0.14,",
        "  \"kind\": \"glystrata-settings\"",
        "}",
    ].joined(separator: "\r\n")

    // SnapshotSidecarStore.WriteCoreAsync: notice first (JsonPropertyOrder -1), UnsafeRelaxedJsonEscaping,
    // lowercase GUIDs, seven fractional digits, numeric enums (CrLf = 0), Windows source path.
    static let windowsSidecar = [
        "{",
        "  \"notice\": \"This file is generated and managed by Glystrata (a Markdown editor). / 此檔案由 Glystrata 自動產生與維護。\",",
        "  \"schemaVersion\": 1,",
        "  \"sourcePath\": \"C:\\\\Users\\\\cloud\\\\Documents\\\\筆記.md\",",
        "  \"snapshots\": [",
        "    {",
        "      \"id\": \"0b7e5b8e-3f4a-4c1d-9a2b-7c6d5e4f3a21\",",
        "      \"createdUtc\": \"2026-12-09T08:15:42.1234567Z\",",
        "      \"text\": \"# 筆記\\r\\n\\r\\n第三版：Windows 加的一行。\\r\\n\",",
        "      \"encoding\": 1,",
        "      \"lineEnding\": 0,",
        "      \"sourceFingerprint\": {",
        "        \"length\": 64,",
        "        \"lastWriteTimeUtc\": \"2026-12-09T08:15:40.9876543Z\"",
        "      },",
        "      \"note\": \"\"",
        "    },",
        "    {",
        "      \"id\": \"4c2d1e0f-5a6b-4c7d-8e9f-0a1b2c3d4e5f\",",
        "      \"createdUtc\": \"2026-12-09T08:10:00Z\",",
        "      \"text\": \"# 筆記\\r\\n\\r\\n第二版。\\r\\n\",",
        "      \"encoding\": 1,",
        "      \"lineEnding\": 0,",
        "      \"sourceFingerprint\": null,",
        "      \"note\": \"Windows 寫的備註：第二版 \\\"引號\\\" & <角括號>\"",
        "    },",
        "    {",
        "      \"id\": \"9f8e7d6c-5b4a-4321-8fed-cba987654321\",",
        "      \"createdUtc\": \"2026-12-09T08:00:00.5Z\",",
        "      \"text\": \"# 筆記\\r\\n\\r\\n第一版。\\r\\n\",",
        "      \"encoding\": 1,",
        "      \"lineEnding\": 0,",
        "      \"sourceFingerprint\": {",
        "        \"length\": 30,",
        "        \"lastWriteTimeUtc\": \"2026-12-09T07:59:58.0000001Z\"",
        "      },",
        "      \"note\": \"第一筆\"",
        "    }",
        "  ]",
        "}",
    ].joined(separator: "\r\n")

    @Test func windowsSettingsExportBesideANoteIsLeftByteForByte() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("# 筆記\n", to: "notes.md")
        let sidecar = root.file("notes.md.gss")
        let original = Data(Self.windowsSettingsExport.utf8)
        try original.write(to: URL(fileURLWithPath: sidecar))
        let old = Date(timeIntervalSince1970: 1_700_000_000)
        try FileManager.default.setAttributes([.modificationDate: old], ofItemAtPath: sidecar)
        let snapshots = SnapshotService()

        await #expect(throws: GlystrataError.notSnapshotSidecar) { try await snapshots.list(path) }
        let document = try DocumentManager().open(path)
        document.updateText("# 筆記\n改過\n")
        await #expect(throws: GlystrataError.notSnapshotSidecar) {
            try await snapshots.create(for: document, maxSnapshots: 5)
        }
        await #expect(throws: GlystrataError.notSnapshotSidecar) { try await snapshots.deleteAll(path) }
        SnapshotSidecarStore.applyVisibility(path, hidden: true)
        SnapshotSidecarStore.renameSidecar(from: path, to: root.file("renamed.md"))

        #expect(try Data(contentsOf: URL(fileURLWithPath: sidecar)) == original)
        let attributes = try FileManager.default.attributesOfItem(atPath: sidecar)
        #expect(attributes[.modificationDate] as? Date == old)
        #expect(!FileManager.default.fileExists(atPath: root.file("renamed.md.gss")))
        let hidden = try URL(fileURLWithPath: sidecar).resourceValues(forKeys: [.isHiddenKey]).isHidden
        #expect(hidden == false)
    }

    @Test func windowsSidecarReadsAndStaysValidAfterAMacSnapshot() async throws {
        let root = try TemporaryDirectory()
        let path = try root.write("# 筆記\r\n\r\n第三版：Windows 加的一行。\r\n", to: "筆記.md")
        try Data(Self.windowsSidecar.utf8).write(to: URL(fileURLWithPath: root.file("筆記.md.gss")))
        let snapshots = SnapshotService()

        let listed = try await snapshots.list(path)
        #expect(listed.count == 3)
        #expect(listed.map(\.note) == ["", "Windows 寫的備註：第二版 \"引號\" & <角括號>", "第一筆"])
        #expect(listed.map(\.id.uuidString) == [
            "0B7E5B8E-3F4A-4C1D-9A2B-7C6D5E4F3A21",
            "4C2D1E0F-5A6B-4C7D-8E9F-0A1B2C3D4E5F",
            "9F8E7D6C-5B4A-4321-8FED-CBA987654321",
        ])
        #expect(listed[0].text == "# 筆記\r\n\r\n第三版：Windows 加的一行。\r\n")
        #expect(listed[0].encoding == .utf8WithBom)
        #expect(listed[0].lineEnding == .crLf)
        #expect(listed[1].sourceFingerprint == nil)
        #expect(listed[0].sourceFingerprint?.length == 64)

        let document = try DocumentManager().open(path)
        document.updateText(document.text + "Mac 加的一行。\r\n")
        #expect(try await snapshots.create(for: document, maxSnapshots: 20) != nil)

        // Valid by the shared rules: plain JSON, schemaVersion 1, no kind, a snapshots array whose
        // entries carry the fields and number codes the Windows reader binds.
        let data = try Data(contentsOf: URL(fileURLWithPath: root.file("筆記.md.gss")))
        let object = try #require(try JSONSerialization.jsonObject(with: data) as? [String: Any])
        #expect(object["kind"] == nil)
        #expect((object["schemaVersion"] as? Int) == 1)
        let entries = try #require(object["snapshots"] as? [[String: Any]])
        #expect(entries.count == 4)
        for entry in entries {
            #expect(entry["id"] is String)
            #expect(CoreJSON.parseDate(entry["createdUtc"] as? String ?? "") != nil)
            #expect(entry["encoding"] is Int)
            #expect(entry["lineEnding"] is Int)
            #expect(entry["text"] is String)
            #expect(entry["note"] is String)
        }

        let reread = try await snapshots.list(path)
        #expect(reread.count == 4)
        #expect(Array(reread.dropFirst()).map(\.id) == listed.map(\.id))
        #expect(Array(reread.dropFirst()).map(\.note) == listed.map(\.note))
        #expect(Array(reread.dropFirst()).map(\.text) == listed.map(\.text))
        // The Mac writes milliseconds, so .NET's seven digits come back rounded down to three.
        for (after, before) in zip(reread.dropFirst(), listed) {
            #expect(abs(after.createdUtc.timeIntervalSince(before.createdUtc)) < 0.001)
        }
    }
}
