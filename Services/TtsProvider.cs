// Services/TtsProvider.cs
using System;

public static class TtsProvider
{
    // Die aktuell aktive Stimme – kann zur Laufzeit getauscht werden
    public static ITtsService Current { get; private set; } = null!;

    // Beim Start aufrufen: TTS_PROVIDER=local oder elevenlabs
    public static void Init()
    {
        Current = Create(
            Environment.GetEnvironmentVariable("TTS_PROVIDER") ?? "local");
    }

    // Für den Slash-Command /tts elevenlabs bzw. /tts local
    public static void Switch(string name) => Current = Create(name);

    private static ITtsService Create(string name) => name.ToLowerInvariant() switch
    {
        "elevenlabs" => new ElevenLabsTtsService(
            Env("ELEVENLABS_API_KEY"), Env("ELEVENLABS_VOICE_ID")),
        "local" => new LocalTtsService(
            Env("LOCAL_TTS_URL")),
        _ => throw new Exception(
            "TTS_PROVIDER muss 'elevenlabs' oder 'local' sein.")
    };

    private static string Env(string n)
        => Environment.GetEnvironmentVariable(n)
           ?? throw new Exception($"{n} nicht gesetzt");
}