// Program.cs - Discord voice bot (NetCord 1.0.0-beta.31)
// All APIs verified against github.com/NetCordDev/NetCord docs

using System.Collections.Concurrent;
using System.Reflection;
using NetCord;
using NetCord.Gateway;
using NetCord.Gateway.Voice;
using NetCord.Logging;
using NetCord.Services;
using NetCord.Services.ApplicationCommands;

// ============ 1. Boot services ============
BotState.Chat = new ChatService(Env("NANO_GPT_API_KEY"));
BotState.Stt = new SttService(Env("NANO_GPT_API_KEY"));
TtsProvider.Init();
Console.WriteLine("TTS provider: "
    + (Environment.GetEnvironmentVariable("TTS_PROVIDER") ?? "local"));

// ============ 2. Gateway client ============
var client = new GatewayClient(
    new BotToken(Env("DISCORD_TOKEN")),
    new GatewayClientConfig
    {
        Intents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates
    });
BotState.Client = client;

// ============ 3. Register slash commands ============
var commands = new ApplicationCommandService<SlashCommandContext>();
await commands.AddModulesAsync(Assembly.GetExecutingAssembly());

client.Ready += async () =>
{
    await commands.CreateAsync(client);
    Console.WriteLine("Bot is online - use /join to get started.");
};

client.SlashCommandExecuted += async (interaction) =>
{
    try
    {
        var result = await commands.ExecuteAsync(
            new SlashCommandContext(interaction, commands));
        if (result is IFailResult fail)
            Console.WriteLine($"Command error: {fail.ErrorMessage}");
    }
    catch (Exception ex)
    {
        Console.WriteLine(ex);
    }
};

await client.StartAsync();
await Task.Delay(-1);

static string Env(string name)
    => Environment.GetEnvironmentVariable(name)
       ?? throw new InvalidOperationException(
           $"Missing environment variable '{name}'!");

// ============ 4. Shared state ============
public static class BotState
{
    public static GatewayClient Client = null!;
    public static ChatService Chat = null!;
    public static SttService Stt = null!;
    public static VoiceClient? Voice;                       // was: VoiceConnection (does not exist)
    public static ulong GuildId;
    public static readonly OpusDecoder Decoder = new(VoiceChannels.Stereo); // 48 kHz s16le
    public static readonly ConcurrentDictionary<ulong, string> UserNames = new();
    public static readonly ConcurrentDictionary<ulong, UtteranceDetector> Detectors = new();
    public static readonly SemaphoreSlim SpeakLock = new(1, 1);
    public static volatile bool BotIsSpeaking;
}

// ============ 5. The pipeline: listen -> think -> speak ============
public static class VoicePipeline
{
    // Real NetCord event: Func<VoiceReceiveEventArgs, ValueTask>
    public static ValueTask OnVoiceReceive(VoiceReceiveEventArgs args)
    {
        var voice = BotState.Voice;
        if (voice is null || BotState.BotIsSpeaking)
            return ValueTask.CompletedTask;

        // Resolve which user this SSRC belongs to
        if (!voice.Cache.SsrcUsers.TryGetValue(args.Ssrc, out var userId))
            return ValueTask.CompletedTask;

        // Never listen to ourselves - prevents an echo loop
        if (userId == BotState.Client.CurrentUser.Id)
            return ValueTask.CompletedTask;

        // Opus -> PCM 48 kHz stereo s16le
        // frameSize = max samples per channel (120 ms @ 48 kHz = 5760)
        var pcm = new byte[5760 * 2 * 2];
        int samplesPerChannel =
            BotState.Decoder.Decode(args.Frame, pcm, 5760, false);
        int byteCount = samplesPerChannel * 2 /* channels */ * 2 /* s16 */;

        var detector = BotState.Detectors.GetOrAdd(
            userId, _ => new UtteranceDetector());

        if (detector.Process(pcm.AsSpan(0, byteCount)) is { } utterance)
            _ = RespondAsync(utterance, userId);

        return ValueTask.CompletedTask;
    }

    static async Task RespondAsync(byte[] pcm48k, ulong userId)
    {
        // Only one response at a time
        if (!await BotState.SpeakLock.WaitAsync(0)) return;
        try
        {
            BotState.BotIsSpeaking = true;

            // --- 1. STT ---
            var wav = AudioHelper.ToWav16kMono(pcm48k);
            var heard = await BotState.Stt.TranscribeAsync(wav);
            if (string.IsNullOrWhiteSpace(heard)) return;

            if (!BotState.UserNames.TryGetValue(userId, out var name))
            {
                try { name = (await BotState.Client.Rest.GetUserAsync(userId)).Username; }
                catch { name = userId.ToString(); }
                BotState.UserNames[userId] = name;
            }
            Console.WriteLine($"{name}: {heard}");

            // --- 2. Chat ---
            var reply = await BotState.Chat.GetReplyAsync(name, heard);
            Console.WriteLine($"Bot: {reply}");

            // --- 3. TTS ---
            var audio = await TtsProvider.Current.SynthesizeAsync(reply);
            var pcm48 = AudioHelper.ResampleTo48kStereo(audio.Pcm, audio.SampleRate);

            // --- 4. Play it back: wrap PCM in an OpusEncodeStream ---
            var voiceClient = BotState.Voice!;
            using var voiceStream = voiceClient.CreateVoiceStream();
            using OpusEncodeStream encodeStream = new(
                voiceStream, PcmFormat.Short, VoiceChannels.Stereo, OpusApplication.Audio);
            await encodeStream.WriteAsync(pcm48);
            await encodeStream.FlushAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
        }
        finally
        {
            BotState.BotIsSpeaking = false;
            BotState.SpeakLock.Release();
        }
    }
}

// ============ 6. Slash commands ============
public class VoiceCommands : ApplicationCommandModule<SlashCommandContext>
{
    [SlashCommand("join", "Bot joins your voice channel",
        Contexts = [InteractionContextType.Guild])]
    public async Task Join()
    {
        var guild = Context.Guild
            ?? throw new Exception("Only usable inside a server.");

        // Which voice channel is the caller in?
        if (!guild.VoiceStates.TryGetValue(Context.User.Id, out var voiceState)
            || voiceState.ChannelId is not { } channelId)
        {
            await RespondAsync("You are not in a voice channel!");
            return;
        }

        // Join returns an UNCONNECTED VoiceClient - StartAsync is required
        var voiceClient = await BotState.Client.JoinVoiceChannelAsync(
            guild.Id,
            channelId,
            new VoiceClientConfiguration
            {
                Logger = new ConsoleLogger(),
            });
        await voiceClient.StartAsync();

        // Required before we are allowed to send voice
        await voiceClient.EnterSpeakingStateAsync(
            new SpeakingProperties(SpeakingFlags.Microphone));

        // Hook up the receive event
        voiceClient.VoiceReceive += VoicePipeline.OnVoiceReceive;

        BotState.Voice = voiceClient;
        BotState.GuildId = guild.Id;

        await RespondAsync("I'm here! Just talk to me.");
    }

    [SlashCommand("leave", "Bot leaves the voice channel",
        Contexts = [InteractionContextType.Guild])]
    public async Task Leave()
    {
        if (BotState.Voice is null)
        {
            await RespondAsync("I'm not in a voice channel right now.");
            return;
        }

        await BotState.Voice.CloseAsync();
        // Update the voice state so Discord actually moves us out
        await BotState.Client.UpdateVoiceStateAsync(
            new VoiceStateProperties(BotState.GuildId, channelId: null));

        BotState.Voice = null;
        await RespondAsync("Bye! o/");
    }

    [SlashCommand("tts", "Switch between ElevenLabs and the local voice",
        Contexts = [InteractionContextType.Guild])]
    public async Task Switch(string provider)
    {
        // Plain parameter - NetCord generates the option from the name,
        // no SlashCommandParameter attribute exists in beta.31
        if (provider is not ("local" or "elevenlabs"))
        {
            await RespondAsync("Only 'local' or 'elevenlabs' allowed.");
            return;
        }
        TtsProvider.Switch(provider);
        await RespondAsync($"Voice switched to: {provider}");
    }
}