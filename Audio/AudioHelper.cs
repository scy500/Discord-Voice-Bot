// Mono-PCM beliebiger Rate -> 48 kHz Stereo (linear interpoliert)
using System;
using System.IO;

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
        buf[i * 4] = (byte)v; buf[i * 4 + 1] = (byte)(v >> 8);
        buf[i * 4 + 2] = (byte)v; buf[i * 4 + 3] = (byte)(v >> 8);
    }
    return buf;
}

// WAV-Header parsen -> (PCM-Daten, Sample-Rate, Kanäle)
public static (byte[] Pcm, int Rate, int Channels) ParseWav(byte[] wav)
{
    using var ms = new MemoryStream(wav);
    using var r = new BinaryReader(ms);

    if (r.ReadString(4) != "RIFF" || r.ReadString(4) != "WAVE")
        throw new Exception("Kein WAV-File erhalten.");

    int rate = 0, channels = 0;
    var pcm = new byte[0];

    while (ms.Position + 8 <= ms.Length)
    {
        string chunk = r.ReadString(4);
        int size = r.ReadInt32();
        long end = ms.Position + size;

        if (chunk == "fmt ")
        {
            r.ReadInt16();                 // Format (PCM = 1)
            channels = r.ReadInt16();
            rate = r.ReadInt32();
            r.ReadBytes(8);                // ByteRate, BlockAlign
        }
        else if (chunk == "data")
            pcm = r.ReadBytes(size);

        ms.Position = end + (size % 2);    // Padding überspringen
    }
    return (pcm, rate, channels);
}