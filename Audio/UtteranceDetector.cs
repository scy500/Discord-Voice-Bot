public sealed class UtteranceDetector : IDisposable
{
    private const int FrameMs = 20;
    private const int EndSilenceMs = 600;
    private const int MaxMs = 20_000;
    private const double VoiceThreshold = 500;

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
        _timer = new Timer(_ => CheckSilence(), null, 100, 100);
    }

    // Frame = 20 ms Discord PCM (48 kHz, stereo, s16le)
    public void Process(ReadOnlySpan<byte> frame)
    {
        bool voice = Rms(frame) > VoiceThreshold;
        long now = Environment.TickCount64;

        lock (_lock)
        {
            if (!voice && !_recording)
                return; // Ignore silence before recording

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

            if (_recording && _recordedMs >= MaxMs)
                Flush();
        }
    }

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