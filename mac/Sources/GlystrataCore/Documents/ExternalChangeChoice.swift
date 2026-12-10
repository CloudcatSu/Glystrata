import Foundation

/// The answer to "this file was changed by another program".
public enum ExternalChangeChoice: Equatable, Sendable {
    case reload
    case compare
    case keepLocal
    /// Asked before and not settled; nothing may write over the other version yet.
    case undecided

    /// The answer from the question's buttons, in the order shown: reload, compare, keep local.
    /// Nil is the question put away without a button (Esc, or the window closed): like anything
    /// unexpected, that leaves it open. Only a deliberate click on "keep local" overwrites.
    public init(button: Int?) {
        switch button {
        case 0: self = .reload
        case 1: self = .compare
        case 2: self = .keepLocal
        default: self = .undecided
        }
    }
}
