namespace Capacitor.Cli.Ide;

/// <summary>What the server says of the viewer's access to an agent, which decides what it lists to them.</summary>
internal sealed record AgentAccess(bool? OwnerIsViewer, AgentViewerRights? Rights);
