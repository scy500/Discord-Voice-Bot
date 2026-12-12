// Services/TtsProvider.cs - dynamic, registry-based TTS provider switch
//
// Local providers are configured via .env ONLY - no C# changes needed:
//     TTS_PROVIDER=qwen3
//     QWEN3_TTS_URL=http://127.0.0.1:8765/tts
//     POCKET_TTS_URL=http://127.0.0.1:8766/tts
//     FUTUREXYZ_TTS_URL=http://127.0.0.1:8767/tts   <- works instantly
//
// Any variable named <NAME>_TTS_URL registers a local provider "<name>"
// that must speak the POST {"text": "..."} -> WAV contract (LocalTtsService).
// "elevenlabs" is the only hardcoded provider (different protocol).

using System.Collections;

public static class TtsProvider
{
    // The currently active provider - swappable at runtime via /tts <name>
    public static ITtsService Current { get; private set; } = null!;

    // All registered provider names (local *_TTS_URL vars + "elevenlabs")
    public static IReadOnlyCollection<string> Names => _registry.Keys;

    private static readonly Dictionary<string, ITtsService> _registry =
        new(StringComparer.OrdinalIgnoreCase);

    // Called once at startup.
    public static void Init()
    {
        RegisterLocalProviders();
        RegisterElevenlabsIfConfigured();

        if (_registry.Count == 0)
            throw new Exception(
                "No TTS provider configured. Set at least one "
                + "<NAME>_TTS_URL variable or ELEVENLABS_API_KEY "
                + "+ ELEVENLABS_VOICE_ID in .env.");

        // TTS_PROVIDER picks the boot provider; fallback is qwen3
        var wanted = Aliases(
            Environment.GetEnvironmentVariable("TTS_PROVIDER")
            ?? (_registry.ContainsKey("qwen3") ? "qwen3" : _registry.Keys.First()));

        if (!_registry.TryGetValue(wanted, out var svc))
            throw new Exception(
                $"TTS_PROVIDER='{wanted}' is not registered. "
                + $"Available: {string.Join(", ", _registry.Keys)}");

        Current = svc;
        Console.WriteLine($"[TTS] active provider: {wanted} "
            + $"| registered: {string.Join(", ", _registry.Keys)}");
    }

    // For the slash command /tts <name>
    public static void Switch(string name)
    {
        name = Aliases(name);

        if (!_registry.TryGetValue(name, out var svc))
            throw new Exception(
                $"Unknown TTS provider '{name}'. "
                + $"Available: {string.Join(", ", _registry.Keys)}");

        Current = svc;
        Console.WriteLine($"[TTS] switched to: {name}");
    }

    // Old names keep working: "local" and "qwen" -> qwen3
    private static string Aliases(string name) => name.ToLowerInvariant() switch
    {
        "local" => "qwen3",
        "qwen" => "qwen3",
        _ => name.ToLowerInvariant(),
    };

    // Scan ALL environment variables of the form <NAME>_TTS_URL and
    // register a LocalTtsService for each. A new local TTS model =
    // one .env line, zero C# changes.
    private static void RegisterLocalProviders()
    {
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            if (e.Key is not string key || e.Value is not string url)
                continue;

            if (!key.EndsWith("_TTS_URL", StringComparison.OrdinalIgnoreCase))
                continue;

            var name = key[..^"_TTS_URL".Length].ToLowerInvariant();
            if (name.Length == 0) continue;

            _registry[name] = new LocalTtsService(url);
            Console.WriteLine($"[TTS] registered local provider '{name}' -> {url}");
        }
    }

    // Cloud provider with its own protocol - only if fully configured.
    private static void RegisterElevenlabsIfConfigured()
    {
        var key = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
        var voice = Environment.GetEnvironmentVariable("ELEVENLABS_VOICE_ID");
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(voice))
            return;

        _registry["elevenlabs"] = new ElevenLabsTtsService(key, voice);
    }
}