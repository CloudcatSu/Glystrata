import Foundation

/// How a question about one document names it. Shared with the Windows app: the file name, a
/// blank line, then the message.
public enum DialogText {
    /// The name a document is shown under: its file name, or `untitled` before it has one.
    public static func displayName(filePath: String?, untitled: String) -> String {
        filePath.map { ($0 as NSString).lastPathComponent } ?? untitled
    }

    /// `message` headed by the name of the document it is about.
    public static func about(_ name: String, _ message: String) -> String {
        "\(name)\n\n\(message)"
    }
}
