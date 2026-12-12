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
# .env - local secrets. Never commit, never show this file to anyone. 
# Rename this file to .env
# Never commit or share your .env file.

# Discord
DISCORD_TOKEN=YOUR_DISCORD_TOKEN

# NanoGPT
NANO_GPT_API_KEY=YOUR_NANO_GPT_API_KEY

# Which chat model to use (exact ID from nano-gpt.com/models)
NANO_GPT_MODEL=google/gemma-4-31b-it

# Local STT (Whisper)
# You can also try the small or turbo models
LOCAL_STT_MODEL=Systran/faster-whisper-medium
LOCAL_STT_URL=http://127.0.0.1:8000/v1/audio/transcriptions

# TTS Providers
# qwen3  - Local, higher-quality voice cloning, much slower
# pocket - Local, fast, lightweight voice cloning
# elevenlabs - Cloud-based, high-quality, API costs may apply. Community & Custom Voice not included in free mode.
TTS_PROVIDER=qwen
QWEN3_TTS_URL=http://127.0.0.1:8765/tts
POCKET_TTS_URL=http://127.0.0.1:8766/tts


# ElevenLabs (only required when selected)
ELEVENLABS_API_KEY=YOUR_ELEVENLABS_API_KEY
ELEVENLABS_VOICE_ID=YOUR_WANTED_ELEVENLABS_VOICE_ID
```

## Ports

| Port | Service | Set via |
|------|---------|---------|
| 8000 | Whisper STT (OpenAI-compatible) | `LOCAL_STT_URL` |
| 8765 | Qwen3 TTS server | `QWEN3_TTS_URL` |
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
