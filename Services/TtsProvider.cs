// Services/TtsProvider.cs - runtime switch between TTS providers

public static class TtsProvider
{
    // The currently active voice - can be swapped at runtime
    public static ITtsService Current { get; private set; } = null!;

    // Called once at startup: TTS_PROVIDER=qwen | pocket | elevenlabs
    public static void Init()
    {
        Current = Create(
            Environment.GetEnvironmentVariable("TTS_PROVIDER") ?? "qwen");
    }

    // For the slash command /tts qwen, /tts pocket, /tts elevenlabs
    public static void Switch(string name) => Current = Create(name);

    private static ITtsService Create(string name) => name.ToLowerInvariant() switch
    {
        // "local" stays as an alias for qwen so nothing breaks
        "qwen" or "local" => new LocalTtsService(
            Env("LOCAL_TTS_URL")),
        "pocket" => new LocalTtsService(
            Env("POCKET_TTS_URL")),
        "elevenlabs" => new ElevenLabsTtsService(
            Env("ELEVENLABS_API_KEY"), Env("ELEVENLABS_VOICE_ID")),
        _ => throw new Exception(
            "TTS_PROVIDER must be 'qwen', 'pocket' or 'elevenlabs'.")
    };

    private static string Env(string n)
        => Environment.GetEnvironmentVariable(n)
           ?? throw new Exception($"{n} not set");
}