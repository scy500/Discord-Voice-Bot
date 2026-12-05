// Services/TtsProvider.cs - runtime switch between TTS providers

public static class TtsProvider
{
    // The currently active voice - can be swapped at runtime
    public static ITtsService Current { get; private set; } = null!;

    // Called once at startup: TTS_PROVIDER=local or elevenlabs
    public static void Init()
    {
        Current = Create(
            Environment.GetEnvironmentVariable("TTS_PROVIDER") ?? "local");
    }

    // For the slash command /tts elevenlabs or /tts local
    public static void Switch(string name) => Current = Create(name);

    private static ITtsService Create(string name) => name.ToLowerInvariant() switch
    {
        "elevenlabs" => new ElevenLabsTtsService(
            Env("ELEVENLABS_API_KEY"), Env("ELEVENLABS_VOICE_ID")),
        "local" => new LocalTtsService(
            Env("LOCAL_TTS_URL")),
        _ => throw new Exception(
            "TTS_PROVIDER must be 'elevenlabs' or 'local'.")
    };

    private static string Env(string n)
        => Environment.GetEnvironmentVariable(n)
           ?? throw new Exception($"{n} not set");
}