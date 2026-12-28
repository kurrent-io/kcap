namespace Capacitor.Client;

public sealed record SearchRequest(string Query, SearchMode Mode, int Limit = 20);
