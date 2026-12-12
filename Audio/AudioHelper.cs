// Audio/AudioHelper.cs - PCM conversions and WAV wrapping/parsing

using System.IO;
using System.Text;

public static class AudioHelper
{
    // Discord receive format (48 kHz stereo) -> WAV 16 kHz mono for Whisper
    public static byte[] ToWav16kMono(byte[] pcm48kStereo)
    {
        int frames = pcm48kStereo.Length / 4;
        int outSamples = frames / 3;
        var pcm = new byte[outSamples * 2];

        for (int i = 0; i < outSamples; i++)
        {
            int src = i * 3 * 4;
            short mono = (short)((BitConverter.ToInt16(pcm48kStereo, src)
                                + BitConverter.ToInt16(pcm48kStereo, src + 2)) / 2);
            pcm[i * 2] = (byte)mono;
            pcm[i * 2 + 1] = (byte)(mono >> 8);
        }
        return WrapWav(pcm, 16000, 1);
    }

    // Mono PCM at any rate -> 48 kHz stereo (linear interpolation)
    public static byte[] ResampleTo48kStereo(byte[] pcmMono, int sourceRate)
    {
        int inSamples = pcmMono.Length / 2;
        if (inSamples == 0) return Array.Empty<byte>();

        double ratio = 48000.0 / sourceRate;
        int outSamples = (int)Math.Round(inSamples * ratio);
        var buf = new byte[outSamples * 4];

        for (int i = 0; i < outSamples; i++)
        {
            double pos = i / ratio;
            int i0 = Math.Min((int)pos, inSamples - 1);
            int i1 = Math.Min(i0 + 1, inSamples - 1);
            double s = BitConverter.ToInt16(pcmMono, i0 * 2)
                        + (BitConverter.ToInt16(pcmMono, i1 * 2)
                        - BitConverter.ToInt16(pcmMono, i0 * 2)) * (pos - i0);
            short v = (short)Math.Round(s);
            buf[i * 4] = (byte)v;
            buf[i * 4 + 1] = (byte)(v >> 8);
            buf[i * 4 + 2] = (byte)v;
            buf[i * 4 + 3] = (byte)(v >> 8);
        }
        return buf;
    }

    // Parse a WAV header -> (PCM data, sample rate, channels)
    public static (byte[] Pcm, int Rate, int Channels) ParseWav(byte[] wav)
    {
        using var ms = new MemoryStream(wav);
        using var r = new BinaryReader(ms);

        // RIFF header: "RIFF" + 4-byte chunk size + "WAVE"
        if (Encoding.ASCII.GetString(r.ReadBytes(4)) != "RIFF")
            throw new Exception("Did not receive a WAV file.");

        r.ReadInt32(); // RIFF chunk size: previously wrongly compared
                       // against "WAVE" -> rejected every valid WAV

        if (Encoding.ASCII.GetString(r.ReadBytes(4)) != "WAVE")
            throw new Exception("Did not receive a WAV file.");

        int rate = 0, channels = 0;
        byte[] pcm = Array.Empty<byte>();

        while (ms.Position + 8 <= ms.Length)
        {
            string chunk = Encoding.ASCII.GetString(r.ReadBytes(4));
            int size = r.ReadInt32();
            long end = ms.Position + size;

            if (chunk == "fmt ")
            {
                r.ReadInt16();              // format (PCM = 1)
                channels = r.ReadInt16();
                rate = r.ReadInt32();
                r.ReadBytes(8);             // byte rate, block align
            }
            else if (chunk == "data")
                pcm = r.ReadBytes(size);

            ms.Position = end + (size % 2); // skip chunk padding
        }

        if (rate == 0 || channels == 0 || pcm.Length == 0)
            throw new Exception("WAV header incomplete.");

        return (pcm, rate, channels);
    }

    // Wrap raw PCM in a minimal WAV header
    private static byte[] WrapWav(byte[] pcm, int rate, int channels)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int blockAlign = channels * 2;
        int byteRate = rate * blockAlign;

        w.Write("RIFF"u8);
        w.Write(36 + pcm.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels);
        w.Write(rate);
        w.Write(byteRate);
        w.Write((short)blockAlign);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(pcm.Length);
        w.Write(pcm);
        return ms.ToArray();
    }
}