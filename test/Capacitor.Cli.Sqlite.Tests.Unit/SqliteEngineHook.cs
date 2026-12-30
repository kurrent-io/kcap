namespace Capacitor.Cli.Sqlite.Tests.Unit;

/// <summary>Fixtures open connections of their own, some before the code under test has chosen the engine.</summary>
public static class SqliteEngineHook {
    [Before(Assembly)]
    public static void ChooseTheEngine() => SqliteEngine.Use();
}
