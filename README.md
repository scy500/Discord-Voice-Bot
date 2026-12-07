# Discord Voice Bot

A real-time conversational Discord bot in C# using DisCatSharp.
Listens in a voice channel, transcribes speech (local Whisper), answers
via a chat completion API (NanoGPT) and talks back with TTS 
locally (Qwen3 / pocket-tts) or via ElevenLabs.

## Pipeline

Discord voice → STT (faster-whisper, :8000) → Chat (NanoGPT API)
→ TTS (Qwen3 :8765 / pocket-tts :8766 / ElevenLabs) → Discord voice

Per-sentence playback: the first sentence starts playing while the
rest of the reply is still being generated.

## Features

- `/join`, `/leave` - connect to your voice channel
- `/tts <qwen|pocket|elevenlabs>` - switch TTS provider at runtime
- `/model <id>` - switch chat model at runtime (nano-gpt.com/models)
- Conversation history (last 5 exchanges, reset on `/join`)
- Per-stage latency logging (`[Lat] STT / LLM / TTS`)
- `BOT_DEBUG=1` for verbose voice debug logs

## Setup

1. Discord Developer Portal: create a bot, enable *Server Members
   Intent* (privileged) and invite it with voice permissions.
2. Create a `.env` file in the project root (template below,
   also see `.env.example`). Never show your `.env` and api keys to anyone.
3. Start the local services (see *Ports*).
4. `dotnet run`

## .env template

```dotenv
# Discord
DISCORD_TOKEN=your-bot-token

# Chat completion (NanoGPT tested, OpenRouter-style API)
NANO_GPT_API_KEY=your-key
NANO_GPT_MODEL=google/gemma-4-31b-it

# STT - local faster-whisper, OpenAI-compatible endpoint
LOCAL_STT_MODEL=small
LOCAL_STT_URL=http://127.0.0.1:8000/v1/audio/transcriptions

# TTS - 'qwen' | 'pocket' | 'elevenlabs'
TTS_PROVIDER=qwen
QWEN3_TTS_URL=http://127.0.0.1:8765/tts
POCKET_TTS_URL=http://127.0.0.1:8766/tts

# ElevenLabs (only needed for TTS_PROVIDER=elevenlabs)
ELEVENLABS_API_KEY=your-key
ELEVENLABS_VOICE_ID= Choose a voice ID. Clone and Community voices not available in free elevenlabs trial

# optional
# BOT_DEBUG=1
```

## Ports

| Port | Service | Set via |
|------|---------|---------|
| 8000 | Whisper STT (OpenAI-compatible) | `LOCAL_STT_URL` |
| 8765 | Qwen3 TTS server | `LOCAL_TTS_URL` |
| 8766 | pocket-tts server | `POCKET_TTS_URL` |

The TTS servers are small Flask apps (`tts-server/`) that expose
`POST /tts` with `{"text": "..."}` and answer with a WAV file
(16-bit PCM, mono). Any TTS implementing that contract can be
added by pointing a new `*_TTS_URL` variable at it.

## Project layout

- `Program.cs` - bot boot + voice pipeline
- `Audio/` - PCM conversion, WAV parsing, VAD (utterance detection)
- `Services/` - chat, STT and the switchable TTS providers
- `tts-server/` - local TTS server scripts (Qwen3, pocket-tts)
