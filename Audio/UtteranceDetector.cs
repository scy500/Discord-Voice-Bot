// Audio/UtteranceDetector.cs - energy-based VAD, timer-gesteuert.
// NEU: Das Ende einer Aeußerung wird per Timer erkannt, NICHT per
// Silence-Frame-Zaehlung. Grund: libdave/Discord verwerfen Silence-Frames
// bevor sie im Handler ankommen - frame-basierte Silence-Erkennung
// funktioniert deshalb bei DisCatSharp nicht zuverlaessig.

public sealed class UtteranceDetector : IDisposable
{
    private const int FrameMs = 20;          // Discord/Opus-Frame = 20 ms
    private const int EndSilenceMs = 900;    // Ruhe, die eine Aeußerung beendet
    private const int MaxMs = 20_000;        // Hard Cap als Sicherheitsbremse
    private const double VoiceThreshold = 500; // RMS-Schwelle, ggf. tunen!

    private readonly object _lock = new();
    private readonly List<byte> _buffer = new();
    private readonly Action<byte[]> _onUtterance;
    private Timer? _timer;

    private bool _recording;
    private long _lastVoiceTick;
    private int _recordedMs;

    public UtteranceDetector(Action<byte[]> onUtterance)
    {
        _onUtterance = onUtterance;
        _timer = new Timer(_ => CheckSilence(), null, 250, 250);
    }

    // frame = 20 ms Discord-PCM (48 kHz, stereo, s16le)
    public void Process(ReadOnlySpan<byte> frame)
    {
        bool voice = Rms(frame) > VoiceThreshold;
        long now = Environment.TickCount64;

        lock (_lock)
        {
            if (!voice && !_recording)
                return; // nur Ruhe vor der Aufnahme: egal

            if (voice)
            {
                if (!_recording)
                {
                    _recording = true;
                    _recordedMs = 0;
                    _buffer.Clear();
                }
                _buffer.AddRange(frame.ToArray());
                _recordedMs += FrameMs;
                _lastVoiceTick = now;
            }
            else
            {
                // Silence-Frames: nur als "es ist noch ruhig" vermerken,
                // NICHT puffern (Whisper braucht die Stille nicht).
                _lastVoiceTick = now;
            }

            if (_recording && _recordedMs >= MaxMs)
                Flush();
        }
    }

    // Timer-Callback: 900 ms keine Stimme mehr gehoert? -> fertig.
    private void CheckSilence()
    {
        lock (_lock)
        {
            if (_recording
                && Environment.TickCount64 - _lastVoiceTick >= EndSilenceMs)
                Flush();
        }
    }

    private void Flush()
    {
        byte[] utterance = _buffer.ToArray();
        _buffer.Clear();
        _recording = false;
        if (utterance.Length > 0)
            _ = Task.Run(() => _onUtterance(utterance));
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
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