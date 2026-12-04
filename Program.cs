// Grobe Struktur (NetCord) – Signaturen in der NetCord-Doku prüfen!
using NetCord.Gateway;
using NetCord.Gateway.Voice;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

var chat = new ChatService(Env("NANO_GPT_API_KEY"));
var stt = new SttService(Env("NANO_GPT_API_KEY"));
var tts = new TtsService(Env("ELEVENLABS_API_KEY"), Env("ELEVENLABS_VOICE_ID"));

var client = new GatewayClient(
    new BotToken(Env("DISCORD_TOKEN")),
    new GatewayClientConfig
    {
        Intents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates
    });

var speakLock = new SemaphoreSlim(1, 1);
var detectors = new ConcurrentDictionary<ulong, UtteranceDetector>();
bool botIsSpeaking = false;
VoiceConnection? voice = null;   // wird bei /join gesetzt

// 1. Slash-Command /join: Channel ermitteln (Parameter oder VoiceState des
//    Aufrufers), dann verbinden und Empfangs-Event abonnieren.
//    Etwa: voice = await client.JoinVoiceChannelAsync(guildId, channelId);
//          voice.VoiceReceive += e => OnVoiceFrame(e.UserId, e.Data);
//    Eigene Pakete (client.CurrentUser.Id) und andere Bots ignorieren!

// 2. Empfangene 20-ms-Frames je User durch den Detektor jagen
void OnVoiceFrame(ulong userId, byte[] opusData)
{
    if (botIsSpeaking || voice is null) return;   // verhindert Selbst-Echo

    var pcm48k = voice.OpusDecodeAsync(opusData);  // -> 48 kHz Stereo s16le
    var det = detectors.GetOrAdd(userId, _ => new UtteranceDetector());

    if (det.Process(pcm48k) is { } utterance)
        _ = RespondAsync(utterance, userId);
}

// 3. Der eigentliche Loop: Hoeren -> Denken -> Sprechen
async Task RespondAsync(byte[] pcm48k, ulong userId)
{
    await speakLock.WaitAsync();
    try
    {
        botIsSpeaking = true;

        var text = await stt.TranscribeAsync(AudioHelper.ToWav16kMono(pcm48k));
        if (string.IsNullOrWhiteSpace(text)) return;
        Console.WriteLine($"User {userId}: {text}");

        var reply = await chat.GetReplyAsync("Nutzer", text);
        Console.WriteLine($"Bot: {reply}");

        var pcm16k = await tts.SynthesizeAsync(reply);
        using var stream = new MemoryStream(
            AudioHelper.UpsampleTo48kStereo(pcm16k));

        await voice.SendAsync(stream);   // NetCord macht Opus-Encoding + Framing
    }
    finally
    {
        botIsSpeaking = false;
        speakLock.Release();
    }
}

await client.StartAsync();
await Task.Delay(-1);

static string Env(string name) =>
    Environment.GetEnvironmentVariable(name)
    ?? throw new Exception($"{name} nicht gesetzt");