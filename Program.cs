// Program.cs - Discord voice bot (DisCatSharp 10.7)
// Migrated from NetCord 1.0.0-beta.31 to DisCatSharp.
//
// Pipeline: listen (timer-based VAD) -> STT (Whisper via NanoGPT)
//           -> chat (NanoGPT) -> TTS (ElevenLabs / local XTTS)
//           -> speak (Voice transmit sink).
//
// All DisCatSharp APIs used here were verified against the official
// source code and docs (Aiko-IT-Systems/DisCatSharp, branch "main").

using System.Collections.Concurrent;
using DisCatSharp;
using DisCatSharp.ApplicationCommands;
using DisCatSharp.ApplicationCommands.Attributes;
using DisCatSharp.ApplicationCommands.Context;
using DisCatSharp.Entities;
using DisCatSharp.Enums;
using DisCatSharp.Voice;
using DisCatSharp.Voice.EventArgs;

// Load secrets from the .env file (KEY=value, one per line).
// Must run BEFORE any Env(...) call below.
DotNetEnv.Env.Load();

// ============ 1. Boot services ============
var chatModel = Environment.GetEnvironmentVariable("NANO_GPT_MODEL")
    ?? "openai/gpt-4o-mini";
BotState.Chat = new ChatService(Env("NANO_GPT_API_KEY"), chatModel);
//BotState.Stt = new SttService(Env("NANO_GPT_API_KEY"));
BotState.Stt = new LocalSttService();
TtsProvider.Init();

Console.WriteLine($"Chat model:  {BotState.Chat.Model}");
Console.WriteLine("TTS provider: "
    + (Environment.GetEnvironmentVariable("TTS_PROVIDER") ?? "local"));

// ============ 2. Discord client ============
// GuildMembers = privileged intent! Enable it in the Discord
// Developer Portal first (Bot -> Server Members Intent).
var discord = new DiscordClient(new DiscordConfiguration
{
    Token = Env("DISCORD_TOKEN"),
    TokenType = TokenType.Bot,
    Intents = DiscordIntents.Guilds
        | DiscordIntents.GuildVoiceStates
        | DiscordIntents.GuildMembers,
});
BotState.Client = discord;

// ============ 3. Voice module ============
discord.UseVoice(new VoiceConfiguration
{
    EnableIncoming = true,
    EnableDebugLogging = true,
    MaxDaveProtocolVersion = 1,
});

// ============ 4. Slash commands ============
// UseApplicationCommands enables the extension; the actual command
// registration runs automatically from the gateway Ready lifecycle.
var appCommands = discord.UseApplicationCommands(
    new ApplicationCommandsConfiguration());

// Dev mode: with DISCORD_GUILD_ID set in .env the commands are
// registered on that one guild (instant, no propagation delay).
// Without it (or 0) they are registered globally (~up to 1 hour).
var guildIdRaw = Environment.GetEnvironmentVariable("DISCORD_GUILD_ID");
if (ulong.TryParse(guildIdRaw, out var guildId) && guildId != 0)
    appCommands.RegisterGuildCommands<VoiceCommands>(guildId);
else
    appCommands.RegisterGlobalCommands<VoiceCommands>();

discord.Ready += (_, _) =>
{
    Console.WriteLine("Bot is online - use /join to get started.");
    return Task.CompletedTask;
};

// ============ 5. Start ============
await discord.ConnectAsync();
await Task.Delay(-1);

static string Env(string name)
    => Environment.GetEnvironmentVariable(name)
       ?? throw new InvalidOperationException(
           $"Missing environment variable '{name}'! "
           + "Put it in the .env file next to VoiceBot.csproj.");

// ============ 6. Shared state ============
public static class BotState
{
    public static DiscordClient Client = null!;
    public static ChatService Chat = null!;
    //public static SttService Stt = null!;
    public static LocalSttService Stt = null!;
    public static VoiceConnection? Voice;
    public static readonly ConcurrentDictionary<ulong, string> UserNames = new();
    public static readonly ConcurrentDictionary<ulong, UtteranceDetector> Detectors = new();
    public static readonly SemaphoreSlim SpeakLock = new(1, 1);
    public static volatile bool BotIsSpeaking;
}

// ============ 7. The pipeline: listen -> think -> speak ============
public static class VoicePipeline
{
    private static int _rxFrames;

    // DisCatSharp: VoiceReceived is an event ON the VoiceConnection.
    // e.PcmData is already decoded PCM (s16le), format in e.AudioFormat.
    public static Task OnVoiceReceived(
        VoiceConnection sender, VoiceReceiveEventArgs e)
    {
        if (BotState.Voice is null || BotState.BotIsSpeaking)
            return Task.CompletedTask;

        // Packet-loss concealment is synthesized, not real speech
        if (e.IsConcealmentFrame)
            return Task.CompletedTask;

        var user = e.User;
        if (user is null)
        {
            // Diagnostics: SSRC -> user mapping not (yet) established
            Console.WriteLine($"[RX] Frame WITHOUT user mapping! ssrc={e.Ssrc}");
            return Task.CompletedTask;
        }

        // Never listen to ourselves - prevents an echo loop
        if (user.Id == BotState.Client.CurrentUser.Id)
            return Task.CompletedTask;

        // Normalize to 48 kHz stereo s16le (what the VAD expects).
        // Usually a no-op: Discord decodes to 48 kHz stereo by default.
        var pcm48k = NormalizeTo48kStereo(
            e.PcmData,
            (int)e.AudioFormat.SampleRate,
            (int)e.AudioFormat.ChannelCount);

        // Diagnostics: log the first frames, then every 500th
        int n = Interlocked.Increment(ref _rxFrames);
        if (n <= 10 || n % 500 == 0)
            Console.WriteLine(
                $"[RX #{n}] user={user.Username} bytes={pcm48k.Length} " +
                $"rate={e.AudioFormat.SampleRate} ch={e.AudioFormat.ChannelCount}");

        // One VAD per user; finished utterances arrive via callback
        var detector = BotState.Detectors.GetOrAdd(
            user.Id,
            id => new UtteranceDetector(
                pcm => _ = RespondAsync(pcm, id)));

        detector.Process(pcm48k);
        return Task.CompletedTask;
    }

    // Incoming PCM (any rate/channels, s16le interleaved)
    // -> 48 kHz stereo s16le.
    private static byte[] NormalizeTo48kStereo(
        ReadOnlyMemory<byte> pcm, int rate, int channels)
    {
        byte[] data = pcm.ToArray();

        if (rate == 48000 && channels == 2)
            return data; // already in the target format

        if (rate == 48000 && channels == 1)
        {
            // mono -> stereo (duplicate the channel)
            var stereo = new byte[data.Length * 2];
            for (int i = 0; i < data.Length / 2; i++)
            {
                stereo[i * 4] = data[i * 2];
                stereo[i * 4 + 1] = data[i * 2 + 1];
                stereo[i * 4 + 2] = data[i * 2];
                stereo[i * 4 + 3] = data[i * 2 + 1];
            }
            return stereo;
        }

        // Any other combination: downmix to mono,
        // then resample to 48 kHz stereo via AudioHelper.
        byte[] mono = data;
        if (channels >= 2)
        {
            int frames = data.Length / (channels * 2);
            mono = new byte[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                long sum = 0;
                for (int c = 0; c < channels; c++)
                    sum += BitConverter.ToInt16(data, (i * channels + c) * 2);
                short m = (short)(sum / channels);
                mono[i * 2] = (byte)m;
                mono[i * 2 + 1] = (byte)(m >> 8);
            }
        }
        return AudioHelper.ResampleTo48kStereo(mono, rate);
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
                try { name = (await BotState.Client.GetUserAsync(userId)).Username; }
                catch { name = userId.ToString(); }
                BotState.UserNames[userId] = name;
            }
            Console.WriteLine($"{name}: {heard}");

            // --- 2. Chat: personality replies ---
            var reply = await BotState.Chat.GetReplyAsync(name, heard);
            Console.WriteLine($"Bot: {reply}");

            // --- 3. TTS: ElevenLabs or local ---
            var audio = await TtsProvider.Current.SynthesizeAsync(reply);
            var pcm48 = AudioHelper.ResampleTo48kStereo(audio.Pcm, audio.SampleRate);

            // --- 4. Play it back ---
            // The transmit sink encodes PCM (48 kHz stereo s16le) to
            // Opus and sends it. CopyToAsync is DisCatSharp's own
            // Stream -> VoiceTransmitSink helper.
            var vnc = BotState.Voice;
            if (vnc is null) return;
            var sink = vnc.GetTransmitSink();
            using var stream = new MemoryStream(pcm48);
            await stream.CopyToAsync(sink);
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

// ============ 8. Slash commands ============
public class VoiceCommands : ApplicationCommandsModule
{
    [SlashCommand("join", "Bot joins your voice channel")]
    public async Task Join(InteractionContext ctx)
    {
        await ctx.CreateResponseAsync(
            InteractionResponseType.DeferredChannelMessageWithSource,
            new DiscordInteractionResponseBuilder());

        try
        {
            Console.WriteLine("[JOIN] Command received.");

            var guild = ctx.Guild;
            if (guild is null)
            {
                await Edit(ctx, "Only usable inside a server.");
                return;
            }

            if (guild.VoiceStates is null
                || !guild.VoiceStates.TryGetValue(ctx.User.Id, out var voiceState)
                || voiceState.Channel is null)
            {
                await Edit(ctx, "You are not in a voice channel!");
                return;
            }

            Console.WriteLine("[JOIN] Connecting to voice...");

            var vnc = await voiceState.Channel.ConnectAsync();

            Console.WriteLine("[JOIN] Voice connection established.");

            vnc.EnableDebugLogging = true;
            vnc.VoiceReceived += VoicePipeline.OnVoiceReceived;

            BotState.Voice = vnc;

            await Edit(ctx, "I'm here! Just talk to me.");
            Console.WriteLine("[JOIN] Completed.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[JOIN ERROR] {ex}");

            await Edit(ctx, $"Voice connection failed: {ex.Message}");
        }
    }

    [SlashCommand("leave", "Bot leaves the voice channel")]
    public async Task Leave(InteractionContext ctx)
    {
        // Same defer pattern: also answers asynchronously.
        await ctx.CreateResponseAsync(
            InteractionResponseType.DeferredChannelMessageWithSource,
            new DiscordInteractionResponseBuilder());

        var vnc = BotState.Voice;
        if (vnc is null)
        {
            await Edit(ctx, "I'm not in a voice channel right now.");
            return;
        }

        BotState.Voice = null;

        // Stop all VAD timers and drop the per-user state
        foreach (var detector in BotState.Detectors.Values)
            detector.Dispose();
        BotState.Detectors.Clear();

        vnc.Disconnect();
        await Edit(ctx, "Bye! o/");
    }

    [SlashCommand("tts", "Switch between ElevenLabs and the local voice")]
    public async Task Switch(InteractionContext ctx,
        [Option("provider", "'local' or 'elevenlabs'")] string provider)
    {
        if (provider is not ("local" or "elevenlabs"))
        {
            await Respond(ctx, "Only 'local' or 'elevenlabs' allowed.");
            return;
        }
        TtsProvider.Switch(provider);
        await Respond(ctx, $"Voice switched to: {provider}");
    }

    [SlashCommand("model", "Switch the chat model (ID from nano-gpt.com/models)")]
    public async Task SetModel(InteractionContext ctx,
        [Option("model_id", "e.g. 'google/gemini-2.0-flash'")] string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            await Respond(ctx, "Please provide a model ID.");
            return;
        }
        BotState.Chat.Model = modelId;
        await Respond(ctx, $"Chat model switched to: {modelId}");
    }

    // After a defer you must use EditResponseAsync instead of
    // CreateResponseAsync - this helper shortens the calls.
    private static Task Edit(InteractionContext ctx, string text)
        => ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent(text));

    // Direct answer for commands that did NOT defer (fast paths)
    private static Task Respond(InteractionContext ctx, string text)
        => ctx.CreateResponseAsync(
            InteractionResponseType.ChannelMessageWithSource,
            new DiscordInteractionResponseBuilder().WithContent(text));
}