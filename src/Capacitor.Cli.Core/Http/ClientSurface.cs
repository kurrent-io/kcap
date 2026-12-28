namespace Capacitor.Cli.Core.Http;

/// <summary>Which kcap front end is making a request: the terminal CLI, the desktop app or a `kcap mcp` server.</summary>
public enum ClientSurface { Cli, Desktop, Mcp }
