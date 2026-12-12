// Program.cs - Discord voice bot (DisCatSharp 10.7)
// Migrated from NetCord 1.0.0-beta.31 to DisCatSharp.
//
// Pipeline: listen (timer-based VAD) -> STT (local Whisper)
//   -> chat (NanoGPT) -> TTS (ElevenLabs / local Qwen3 / local Pocket-TTS)
//   -> speak (Voice transmit sink).
//
// All DisCatSharp APIs used here were verified against the official
// source code and docs (Aiko-IT-Systems/DisCatSharp, branch "main").

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Threading.Channels;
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

// Debug spam (dave decryptor/encryptor logs, RX frames) is OFF by
// default - console output costs real time at 50 frames/s/user.
// Set BOT_DEBUG=1 in .env to get the old chatty behavior back.
BotState.DebugLogging =
Environment.GetEnvironmentVariable("BOT_DEBUG") == "1";

// ============ 1. Boot services ============
var chatModel = Environment.GetEnvironmentVariable("NANO_GPT_MODEL")
?? "openai/gpt-4o-mini";
BotState.Chat = new ChatService(Env("NANO_GPT_API_KEY"), chatModel);
BotState.Stt = new LocalSttService();
TtsProvider.Init();   // scans .env for *_TTS_URL vars + elevenlabs

Console.WriteLine($"Chat model:  {BotState.Chat.Model}");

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
EnableDebugLogging = BotState.DebugLogging,   // was: true (spam)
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
public static bool DebugLogging;
public static DiscordClient Client = null!;
public static ChatService Chat = null!;
public static LocalSttService Stt = null!;
public static VoiceConnection? Voice;
public static readonly ConcurrentDictionary<ulong, string> UserNames = new();
public static readonly ConcurrentDictionary<ulong, UtteranceDetector> Detectors = new();
public static readonly SemaphoreSlim SpeakLock = new(1, 1);
public static volatile bool BotIsSpeaking;
public static CancellationTokenSource? VoiceSessionCts;
public static readonly SemaphoreSlim SessionLock = new(1, 1);
public static readonly object SessionSync = new();
}

// ============ 7. The pipeline: listen -> think -> speak ============
public static class VoicePipeline
{
// Compiled once, not per call
private static readonly Regex SentenceRx = new(
@"[^.!?…]+[.!?…]+[""')\]]*|[^.!?…]+$",
RegexOptions.Compiled);

private static int WordCount(string s)
=> s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

// Split a reply into spoken sentences (., !, ?, ...).
//
// Tiny fragments (like "Siehst?" or "Übrig?") cost a FULL TTS
// roundtrip (~1-1.5s base overhead) for half a second of audio.
// Merging them into their neighbor sentence makes the first
// chunk longer (which is fine: it starts playing while the
// rest is still generating) and saves whole roundtrips.
private static List<string> SplitSentences(string text)
{
// below this word count a fragment merges into its neighbor
const int MinWords = 4;

var raw = new List<string>();
foreach (Match m in SentenceRx.Matches(text.Trim()))
{
var s = m.Value.Trim();
if (s.Length > 0) raw.Add(s);
}
if (raw.Count == 0) return raw;

// 1) forward merge: tiny fragment + following sentence
var result = new List<string>();
for (int i = 0; i < raw.Count; i++)
{
if (i + 1 < raw.Count && WordCount(raw[i]) < MinWords)
{
result.Add(raw[i] + " " + raw[i + 1]);
i++;   // skip the merged-in neighbor
}
else
result.Add(raw[i]);
}

// 2) backward merge: a tiny trailing fragment (nothing after
//it to merge forward into) joins the last chunk instead
if (result.Count > 1 && WordCount(result[^1]) < MinWords)
{
result[^2] += " " + result[^1];
result.RemoveAt(result.Count - 1);
}

return result;
}

// DisCatSharp: VoiceReceived is an event ON the VoiceConnection.
// e.PcmData is already decoded PCM (s16le), format in e.AudioFormat.
public static Task OnVoiceReceived(
VoiceConnection sender, VoiceReceiveEventArgs e)
{
lock (BotState.SessionSync)
{
if (!ReferenceEquals(BotState.Voice, sender)
|| BotState.BotIsSpeaking
|| BotState.VoiceSessionCts is null)
{
return Task.CompletedTask;
}

var ct = BotState.VoiceSessionCts.Token;

// Packet-loss concealment is synthesized, not real speech
if (e.IsConcealmentFrame)
return Task.CompletedTask;

var user = e.User;
if (user is null)
{
// Rare + important enough to always log: SSRC mapping lost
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

if (BotState.DebugLogging)
Console.WriteLine(
$"[RX] user={user.Username} bytes={pcm48k.Length} " +
$"rate={e.AudioFormat.SampleRate} ch={e.AudioFormat.ChannelCount}");

if (!BotState.Detectors.TryGetValue(user.Id, out var detector))
detector = BotState.Detectors.GetOrAdd(
user.Id,
id => new UtteranceDetector(
pcm => _ = RespondAsync(pcm, id, sender, ct)));

detector.Process(pcm48k);
return Task.CompletedTask;
}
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



static async Task RespondAsync(
byte[] pcm48k,
ulong userId,
VoiceConnection vnc,
CancellationToken ct)
{
if (ct.IsCancellationRequested)
return;

if (!await BotState.SpeakLock.WaitAsync(0))
return;

try
{
ct.ThrowIfCancellationRequested();

var swTotal = System.Diagnostics.Stopwatch.StartNew();
BotState.BotIsSpeaking = true;

var sw = System.Diagnostics.Stopwatch.StartNew();

// --- 1. STT ---
var wav = AudioHelper.ToWav16kMono(pcm48k);
var heard = await BotState.Stt.TranscribeAsync(wav, ct);

if (string.IsNullOrWhiteSpace(heard))
return;

Console.WriteLine(
$"[Lat] STT:  {sw.ElapsedMilliseconds,5} ms");

ct.ThrowIfCancellationRequested();

// Resolve username.
if (!BotState.UserNames.TryGetValue(userId, out var name))
{
try
{
name = (await BotState.Client.GetUserAsync(userId)
.WaitAsync(ct)).Username;
}
catch (OperationCanceledException)
when (ct.IsCancellationRequested)
{
throw;
}
catch
{
name = userId.ToString();
}

BotState.UserNames[userId] = name;
}

Console.WriteLine($"{name}: {heard}");

// --- 2. LLM ---
sw.Restart();

var reply = await BotState.Chat.GetReplyAsync(
name, heard, ct);

Console.WriteLine(
$"[Lat] LLM:  {sw.ElapsedMilliseconds,5} ms");

Console.WriteLine($"Bot: {reply}");

ct.ThrowIfCancellationRequested();

var sink = vnc.GetTransmitSink();

// --- 3. Split reply into sentences ---
var sentences = SplitSentences(reply);

Console.WriteLine(
$"[Lat] Split: {sentences.Count} sentences");

var queue = Channel.CreateBounded<byte[]>(
new BoundedChannelOptions(2)
{
SingleReader = true,
SingleWriter = true,
});

using var pipelineCts =
CancellationTokenSource.CreateLinkedTokenSource(ct);

var pipelineCt = pipelineCts.Token;

// --- 4. Background audio playback ---
var playback = Task.Run(async () =>
{
try
{
await foreach (var pcm in
queue.Reader.ReadAllAsync(pipelineCt))
{
pipelineCt.ThrowIfCancellationRequested();

using var stream = new MemoryStream(pcm);

pipelineCt.ThrowIfCancellationRequested();

await stream.CopyToAsync(
sink,
bufferSize: null,
cancellationToken: pipelineCt);

pipelineCt.ThrowIfCancellationRequested();
}

await sink.FlushAsync(pipelineCt);
}
catch
{
pipelineCts.Cancel();
throw;
}
});

// --- 5. TTS generation ---
try
{
foreach (var chunk in sentences)
{
pipelineCt.ThrowIfCancellationRequested();

sw.Restart();

var audio = await TtsProvider.Current
.SynthesizeAsync(chunk, pipelineCt);

Console.WriteLine(
$"[Lat] TTS: {sw.ElapsedMilliseconds,5} ms  {chunk}");

pipelineCt.ThrowIfCancellationRequested();

sw.Restart();

var pcm48 = AudioHelper.ResampleTo48kStereo(
audio.Pcm, audio.SampleRate);

Console.WriteLine(
$"[Lat] Resample: {sw.ElapsedMilliseconds,5} ms");

await queue.Writer.WriteAsync(
pcm48, pipelineCt);
}
}
catch
{
pipelineCts.Cancel();
throw;
}
finally
{
queue.Writer.TryComplete();

try
{
await playback;
}
catch (OperationCanceledException)
when (pipelineCt.IsCancellationRequested)
{
// Playback was cancelled.
}
}
ct.ThrowIfCancellationRequested();

Console.WriteLine(
$"[Lat] TOTAL: {swTotal.ElapsedMilliseconds,5} ms");
}
catch (OperationCanceledException)
when (ct.IsCancellationRequested)
{
Console.WriteLine("[VOICE] Response cancelled.");
}
catch (Exception ex)
{
Console.WriteLine($"[VOICE ERROR] {ex}");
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

await BotState.SessionLock.WaitAsync();

try
{
Console.WriteLine("[JOIN] Command received.");

if (BotState.Voice is not null)
{
await Edit(ctx, "Already connected. Use /leave first.");
return;
}

var guild = ctx.Guild;

if (guild is null)
{
await Edit(ctx, "Only usable inside a server.");
return;
}

if (guild.VoiceStates is null
|| !guild.VoiceStates.TryGetValue(
ctx.User.Id, out var voiceState)
|| voiceState.Channel is null)
{
await Edit(ctx, "You are not in a voice channel!");
return;
}

// Wait for previous processing to finish.
await BotState.SpeakLock.WaitAsync();

try
{
BotState.Chat.ResetHistory();
}
finally
{
BotState.SpeakLock.Release();
}

Console.WriteLine("[JOIN] Chat context reset.");
Console.WriteLine("[JOIN] Connecting to voice...");

var vnc = await voiceState.Channel.ConnectAsync();

Console.WriteLine("[JOIN] Voice connection established.");

vnc.EnableDebugLogging = BotState.DebugLogging;

lock (BotState.SessionSync)
{
BotState.VoiceSessionCts =
new CancellationTokenSource();

BotState.Voice = vnc;

vnc.VoiceReceived += VoicePipeline.OnVoiceReceived;
}

await Edit(ctx, "Hallo Leute! Ich bin bereit!");

Console.WriteLine("[JOIN] Completed.");
}
catch (Exception ex)
{
Console.WriteLine($"[JOIN ERROR] {ex}");

await Edit(ctx, $"Voice connection failed: {ex.Message}");
}
finally
{
BotState.SessionLock.Release();
}
}

[SlashCommand("leave", "Bot leaves your voice channel")]
public async Task Leave(InteractionContext ctx)
{
await ctx.CreateResponseAsync(
InteractionResponseType.DeferredChannelMessageWithSource,
new DiscordInteractionResponseBuilder());

await BotState.SessionLock.WaitAsync();

try
{
var vnc = BotState.Voice;

if (vnc is null)
{
await Edit(ctx, "I'm not in a voice channel.");
return;
}

CancellationTokenSource? sessionCts;

lock (BotState.SessionSync)
{
sessionCts = BotState.VoiceSessionCts;

BotState.Voice = null;
BotState.VoiceSessionCts = null;

vnc.VoiceReceived -= VoicePipeline.OnVoiceReceived;
}

sessionCts?.Cancel();

Console.WriteLine("[VOICE] Session cancelled.");

foreach (var detector in BotState.Detectors.Values)
detector.Dispose();

BotState.Detectors.Clear();

Console.WriteLine("[VOICE] Waiting for pipeline...");

await BotState.SpeakLock.WaitAsync();

try
{
Console.WriteLine("[VOICE] Pipeline stopped.");

vnc.Disconnect();

Console.WriteLine("[VOICE] Disconnected.");
}
finally
{
sessionCts?.Dispose();
BotState.SpeakLock.Release();
}

await Edit(ctx, "Tschaui! o/");
}
catch (Exception ex)
{
Console.WriteLine($"[LEAVE ERROR] {ex}");
await Edit(ctx, $"Disconnect failed: {ex.Message}");
}
finally
{
BotState.SessionLock.Release();
}
}

[SlashCommand("tts", "Switch the TTS provider")]
public async Task Switch(InteractionContext ctx,
[Option("provider", "e.g. 'qwen3', 'pocket', 'elevenlabs'")] string provider)
{
// No hardcoded whitelist - TtsProvider validates against
// whatever is registered via .env (*_TTS_URL vars).
try
{
TtsProvider.Switch(provider);
await Respond(ctx, $"Voice switched to: {provider} "
+ $"(available: {string.Join(", ", TtsProvider.Names)})");
}
catch (Exception ex)
{
await Respond(ctx, ex.Message);
}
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