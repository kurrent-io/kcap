using Capacitor.Remote.Models;

namespace Capacitor.Client;

public sealed record SearchFetch(ServerReadOutcome Outcome, SearchResponseDto? Response);
