namespace Calarm.Core;

public sealed record ServerSettings(string Address, bool Enabled)
{
    public const string Loopback = "http://127.0.0.1:39361/";

    public static ServerSettings Read(IReadOnlyDictionary<string,string> preferences)
    {
        // Older versions saved the URL but had no offline switch.
        var saved = preferences.TryGetValue("server", out var url) && !string.IsNullOrWhiteSpace(url);
        if (!saved) return new(Loopback, false);
        var enabled = !preferences.TryGetValue("serverEnabled", out var value) || value == "true";
        // A malformed legacy value must not stop the local calendar from starting.
        try { ApiClient.ServerAddress(url!); }
        catch (ArgumentException) { return new(Loopback, false); }
        return new(url!, enabled);
    }
}
