// Program.cs - Discord voice bot (NetCord 1.0.0-beta.31)
// All NetCord APIs verified against the official docs/examples

using System.Collections.Concurrent;
using NetCord;
using NetCord.Gateway;
using NetCord.Gateway.Voice;
using NetCord.Logging;
using NetCord.Rest;
using NetCord.Services;
using NetCord.Services.ApplicationCommands;

// Load secrets from the .env file (KEY=value, one per line).
// Must run BEFORE any Env(...) call below.
DotNetEnv.Env.Load();

// ============ 1. Boot services ============
var chatModel = Environment.GetEnvironmentVariable("NANO_GPT_MODEL")
    ?? "openai/gpt-4o-mini";
BotState.Chat = new ChatService(Env("NANO_GPT_API_KEY"), chatModel);
BotState.Stt = new SttService(Env("NANO_GPT_API_KEY"));
TtsProvider.Init();

Console.WriteLine($"Chat model:  {BotState.Chat.Model}");
Console.WriteLine("TTS provider: "
    + (Environment.GetEnvironmentVariable("TTS_PROVIDER") ?? "local"));

// ============ 2. Gateway client ============
// GuildUsers = privileged intent! Enable it in the Discord
// Developer Portal first (Bot -> Server Members Intent).
var client = new GatewayClient(
    new BotToken(Env("DISCORD_TOKEN")),
    new GatewayClientConfiguration
    {
        Intents = GatewayIntents.Guilds
            | GatewayIntents.GuildVoiceStates
            | GatewayIntents.GuildUsers,
        Logger = new ConsoleLogger(),
    });
BotState.Client = client;

// ============ 3. Slash commands: register modules + handler ============
var commands = new ApplicationCommandService<SlashCommandContext>();
commands.AddModules(typeof(Program).Assembly);

client.Ready += _ =>
{
    Console.WriteLine("Bot is online - use /join to get started.");
    return ValueTask.CompletedTask;
};

client.InteractionCreate += async interaction =>
{
    try
    {
        if (interaction is not SlashCommandInteraction sci)
            return;

        var result = await commands.ExecuteAsync(
            new SlashCommandContext(sci, client));

        if (result is IFailResult fail)
            await sci.SendResponseAsync(InteractionCallback.Message(fail.Message));
    }
    catch (Exception ex)
    {
        Console.WriteLine(ex);
    }
};

// Register the commands so Discord knows about /join, /leave, /tts, /model
await commands.RegisterCommandsAsync(client.Rest, client.Id);

await client.StartAsync();
await Task.Delay(-1);

static string Env(string name)
    => Environment.GetEnvironmentVariable(name)
       ?? throw new InvalidOperationException(
           $"Missing environment variable '{name}'! "
           + "Put it in the .env file next to VoiceBot.csproj.");

// ============ 4. Shared state ============
public static class BotState
{
    public static GatewayClient Client = null!;
    public static ChatService Chat = null!;
    public static SttService Stt = null!;
    public static VoiceClient? Voice;
    public static ulong GuildId;
    // 48 kHz stereo decoder, created once
    public static readonly OpusDecoder Decoder = new(VoiceChannels.Stereo);
    public static readonly ConcurrentDictionary<ulong, string> UserNames = new();
    public static readonly ConcurrentDictionary<ulong, UtteranceDetector> Detectors = new();
    public static readonly SemaphoreSlim SpeakLock = new(1, 1);
    public static volatile bool BotIsSpeaking;
}

// ============ 5. The pipeline: listen -> think -> speak ============
public static class VoicePipeline
{
    // NetCord event: Func<VoiceReceiveEventArgs, ValueTask>
    public static ValueTask OnVoiceReceive(VoiceReceiveEventArgs args)
    {
        var voice = BotState.Voice;
        if (voice is null || BotState.BotIsSpeaking)
            return ValueTask.CompletedTask;

        // Resolve which user this SSRC belongs to
        if (!voice.Cache.SsrcUsers.TryGetValue(args.Ssrc, out var userId))
            return ValueTask.CompletedTask;

        // Never listen to ourselves - prevents an echo loop
        if (userId == BotState.Client.Cache.User?.Id)
            return ValueTask.CompletedTask;

        // Opus -> PCM 48 kHz stereo s16le
        var pcm = new byte[5760 * 2 * 2]; // 120 ms max @ 48 kHz stereo s16
        int samplesPerChannel = BotState.Decoder.Decode(
            args.Frame, pcm, 5760, false);
        int byteCount = samplesPerChannel * 2 /* channels */ * 2 /* s16 */;

        var detector = BotState.Detectors.GetOrAdd(
            userId, _ => new UtteranceDetector());

        if (detector.Process(pcm.AsSpan(0, byteCount)) is { } utterance)
            _ = RespondAsync(utterance.ToArray(), userId);

        return ValueTask.CompletedTask;
    }

    static async Task RespondAsync(byte[] pcm48k, ulong userId)
    {
        // Only one response at a time
        if (!await BotState.SpeakLock.WaitAsync(0)) return;
        try
        {
            BotState.BotIsSpeaking = true;

            // --- 1. STT: what was said? ---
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

            // --- 2. Chat: personality replies ---
            var reply = await BotState.Chat.GetReplyAsync(name, heard);
            Console.WriteLine($"Bot: {reply}");

            // --- 3. TTS: ElevenLabs or local, depending on the switch ---
            var audio = await TtsProvider.Current.SynthesizeAsync(reply);
            var pcm48 = AudioHelper.ResampleTo48kStereo(audio.Pcm, audio.SampleRate);

            // --- 4. Play it back: PCM -> Opus -> Discord ---
            var voiceClient = BotState.Voice!;
            using var voiceStream = voiceClient.CreateVoiceStream();
            using OpusEncodeStream encodeStream = new(
                voiceStream, PcmFormat.Short, VoiceChannels.Stereo,
                OpusApplication.Audio);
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
            await RespondAsync(
                InteractionCallback.Message("You are not in a voice channel!"));
            return;
        }

        // JoinVoiceChannelAsync returns an UNCONNECTED client
        var voiceClient = await BotState.Client.JoinVoiceChannelAsync(
    guild.Id, channelId,
    new VoiceClientConfiguration
    {
        Version = VoiceApiVersion.V7,        // <-- skip DAVE entirely
        Logger = new ConsoleLogger(LogLevel.Debug),
    });

        // --- NetCord beta.31 workaround -----------------------------------
        // The voice cache (which feeds the DAVE MLS group with user IDs)
        // is only populated when someone subscribes to UserConnect/Speaking.
        // ClientConnect arrives right after Identify, so these handlers
        // MUST be attached BEFORE StartAsync()!
        voiceClient.UserConnect += _ => ValueTask.CompletedTask;
        voiceClient.Speaking += _ => ValueTask.CompletedTask;

        // Actually establish the voice/websocket connection
        await voiceClient.StartAsync();

        // Dump the cache after Ready so we can SEE whether the user IDs
        // made it in (diagnosis for the MLS issue)
        voiceClient.Ready += () =>
        {
            Console.WriteLine($"Voice cache users: "
                + string.Join(", ", voiceClient.Cache.Users));
            return ValueTask.CompletedTask;
        };

        // Required before we are allowed to send voice
        await voiceClient.EnterSpeakingStateAsync(
            new SpeakingProperties(SpeakingFlags.Microphone));

        voiceClient.VoiceReceive += VoicePipeline.OnVoiceReceive;

        BotState.Voice = voiceClient;
        BotState.GuildId = guild.Id;

        await RespondAsync(InteractionCallback.Message("I'm here! Just talk to me."));
    }

    [SlashCommand("leave", "Bot leaves the voice channel",
        Contexts = [InteractionContextType.Guild])]
    public async Task Leave()
    {
        if (BotState.Voice is null)
        {
            await RespondAsync(InteractionCallback.Message(
                "I'm not in a voice channel right now."));
            return;
        }

        await BotState.Voice.CloseAsync();
        // Also update the voice state so Discord actually moves us out
        await BotState.Client.UpdateVoiceStateAsync(
            new VoiceStateProperties(BotState.GuildId, channelId: null));

        BotState.Voice = null;
        await RespondAsync(InteractionCallback.Message("Bye! o/"));
    }

    [SlashCommand("tts", "Switch between ElevenLabs and the local voice",
        Contexts = [InteractionContextType.Guild])]
    public async Task Switch(string provider)
    {
        if (provider is not ("local" or "elevenlabs"))
        {
            await RespondAsync(InteractionCallback.Message(
                "Only 'local' or 'elevenlabs' allowed."));
            return;
        }
        TtsProvider.Switch(provider);
        await RespondAsync(
            InteractionCallback.Message($"Voice switched to: {provider}"));
    }

    [SlashCommand("model", "Switch the chat model (ID from nano-gpt.com/models)",
        Contexts = [InteractionContextType.Guild])]
    public async Task SetModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            await RespondAsync(InteractionCallback.Message(
                "Please provide a model ID, e.g. 'google/gemini-2.0-flash'."));
            return;
        }
        BotState.Chat.Model = modelId;
        await RespondAsync(
            InteractionCallback.Message($"Chat model switched to: {modelId}"));
    }
}