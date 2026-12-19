namespace Capacitor.Models.ToolViews;

/// The parts of an opened row, in the order they are shown.
public enum ToolSectionKind {
    /// The command, script or patch, or else the arguments.
    Request,

    /// What the request asks for, which is not what it did.
    Operations,

    /// Who was asked, and what they decided.
    Decisions,

    Progress,
    Output,

    /// What the harness confirmed it changed.
    Changes,

    Facts,
}
