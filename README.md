# Vibe coding a real time conversational discord bot in C# using DisCatSharp.
- STT ( Local Whisper ) Chat API and TTS ( Elevenlabs / XTTS )
- TTS ( Elevenlabs API, or local Qwewen3 / pocket tts )
- Chat completion through api ( nanogpt / openrouter )


For now only Nanogpt has been tested and confirmed working.
You need to have a local STT model like faster-whisper-small installed.

You need to create an .env file in the projects root folder.

# .env - local secrets. NEVER show this to anyone. 

Discord
DISCORD_TOKEN= Your discord bot token

NanoGPT chat completion
NANO_GPT_API_KEY= Your private API Key

Which chat model to use (exact ID from nano-gpt.com/models)
NANO_GPT_MODEL=google/gemma-4-31b-it

Local STT Model
LOCAL_STT_MODEL= Your local STT Model

TTS switch: 'elevenlabs' or 'local'
TTS_PROVIDER=elevenlabs

ElevenLabs (only needed for TTS_PROVIDER=elevenlabs)
ELEVENLABS_API_KEY= Your Elevenlabs API Key

ELEVENLABS_VOICE_ID= Your chosen Voice ID. Free trial can not use community voices in API as of writing this.

Local XTTS server (only needed for TTS_PROVIDER=local)
LOCAL_TTS_URL=http://localhost:8765/tts
