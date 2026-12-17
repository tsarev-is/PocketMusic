using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using PocketMusic.Core.Analysis;

namespace PocketMusic.Tests.Analysis;

/// <summary>
/// Generates reproducible audio without reading any library or downloading samples.
/// </summary>
internal sealed class GeneratedAudio : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("pm-audio-").FullName;

    public string PathFor(string name) => Path.Combine(_directory, name);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    public static void Require(string executable, string option)
    {
        try { Run(executable, option); }
        catch (System.ComponentModel.Win32Exception) { Assert.Ignore(executable + " is required for generated sample checks."); }
    }

    public static byte[] Run(string executable, params string[] args)
    {
        var settings = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) settings.ArgumentList.Add(arg);
        using var process = Process.Start(settings)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var result = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(result);
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, errors.GetAwaiter().GetResult());
        return result.ToArray();
    }

    public static float[] Music(int seed, int seconds, int rate = 16000, int channels = 2)
    {
        var random = new Random(seed);
        var audio = new float[seconds * rate * channels];
        var notes = new double[6];
        int part = rate / 4;
        for (int section = 0; section < seconds * 4; section++)
        {
            for (int note = 0; note < notes.Length; note++)
                notes[note] = random.Next(95, 690) + note * 120;
            for (int frame = 0; frame < part; frame++)
            {
                double time = (double)frame / rate;
                double envelope = Math.Min(1, Math.Min(time / 0.008, (0.25 - time) / 0.012));
                double left = 0, right = 0;
                for (int note = 0; note < notes.Length; note++)
                {
                    double phase = time * notes[note] * Math.Tau;
                    double wave = Math.Sin(phase) + 0.35 * Math.Sin(phase * 2);
                    left += (note % 2 == 0 ? 1 : 0.64) * wave;
                    right += (note % 2 == 0 ? 0.64 : 1) * wave;
                }
                int index = (section * part + frame) * channels;
                audio[index] = (float)(left * envelope * 0.06);
                if (channels == 2) audio[index + 1] = (float)(right * envelope * 0.06);
            }
        }
        return audio;
    }

    public string Write(string name, float[] samples, int rate, int channels)
    {
        var path = PathFor(name);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + samples.Length * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * channels * 2);
        writer.Write((short)(2 * channels));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length * 2);
        foreach (var sample in samples) writer.Write((short)Math.Round(Math.Clamp(sample, -1, 0.999969f) * 32768));
        return path;
    }

    public string Encode(string input, string name, params string[] options)
    {
        var path = PathFor(name);
        Run("ffmpeg", ["-v", "error", "-y", "-i", input, .. options, path]);
        return path;
    }

    public static (float[] Pcm, int Rate, int Channels, long Bytes) Decode(string input, bool packetCount = false)
    {
        string entries = packetCount ? "stream=sample_rate,channels:packet=size" : "stream=sample_rate,channels";
        using var probe = JsonDocument.Parse(Run("ffprobe", "-v", "error", "-select_streams", "a:0", "-show_entries", entries, "-of", "json", input));
        var stream = probe.RootElement.GetProperty("streams")[0];
        var channels = stream.GetProperty("channels").GetInt32();
        var rate = int.Parse(stream.GetProperty("sample_rate").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        var audioBytes = packetCount ? probe.RootElement.GetProperty("packets").EnumerateArray()
            .Sum(p => long.Parse(p.GetProperty("size").GetString()!, System.Globalization.CultureInfo.InvariantCulture)) : 0;
        var pcm = Run("ffmpeg", "-v", "error", "-i", input, "-map", "0:a:0", "-f", "f32le", "pipe:1");
        return (MemoryMarshal.Cast<byte, float>(pcm).ToArray(), rate, channels, audioBytes);
    }

    public static void Feed(NativeAnalyzer analyzer, float[] pcm, int channels)
    {
        for (int i = 0; i < pcm.Length; i += 4096 * channels)
            analyzer.Feed(pcm.AsSpan(i, Math.Min(pcm.Length - i, 4096 * channels)));
    }

    public static (NativeAnalyzer Analyzer, AudioMeasurements Audio) Analyze(float[] pcm, int rate, int channels)
    {
        var analyzer = new NativeAnalyzer(rate, channels, CopyComparison.WholeTrack);
        try
        {
            Feed(analyzer, pcm, channels);
            return (analyzer, analyzer.Finish());
        }
        catch
        {
            analyzer.Dispose();
            throw;
        }
    }
}
