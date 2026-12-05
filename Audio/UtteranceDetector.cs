// Audio/UtteranceDetector.cs - energy-based VAD that segments speech
// into complete utterances (ends after ~900 ms of silence)

public sealed class UtteranceDetector
{
    private const int FrameMs = 20;
    private const int EndSilenceMs = 900;      // silence that ends an utterance
    private const int MaxMs = 20_000;          // hard cap, safety brake
    private const double VoiceThreshold = 500; // RMS threshold (0-32767), tune this!

    private readonly List<byte> _buffer = new();
    private bool _recording;
    private int _silenceMs, _recordedMs;

    // frame = 20 ms of Discord PCM (48 kHz, stereo, s16le)
    public byte[]? Process(ReadOnlySpan<byte> frame)
    {
        bool voice = Rms(frame) > VoiceThreshold;

        if (!_recording)
        {
            if (!voice) return null;
            _recording = true;
            _silenceMs = 0;
            _recordedMs = 0;
            _buffer.Clear();
        }

        _buffer.AddRange(frame.ToArray());
        _recordedMs += FrameMs;
        _silenceMs = voice ? 0 : _silenceMs + FrameMs;

        if (_silenceMs < EndSilenceMs && _recordedMs < MaxMs) return null;

        byte[] utterance = _buffer.ToArray();
        _buffer.Clear();
        _recording = false;
        return utterance;
    }

    private static double Rms(ReadOnlySpan<byte> frame)
    {
        double sum = 0;
        int samples = frame.Length / 2;
        for (int i = 0; i < samples; i++)
        {
            short s = BitConverter.ToInt16(frame.Slice(i * 2, 2));
            sum += s * (double)s;
        }
        return Math.Sqrt(sum / Math.Max(samples, 1));
    }
}