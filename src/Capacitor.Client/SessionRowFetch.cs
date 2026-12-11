using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// <summary>One session read by id. An Ok outcome with no row is a session the viewer cannot see.</summary>
public sealed record SessionRowFetch(ServerReadOutcome Outcome, RepoSessionDto? Row);
