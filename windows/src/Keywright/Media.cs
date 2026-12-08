// Microphones and cameras: list them, record sound to a .wav, take one still from a camera.
// Windows asks no per-app question for desktop programs; the switches in Settings › Privacy
// (microphone / camera, "Let desktop apps access…") decide, and only the human may change them.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Keywright.Core;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace Keywright;

static class Privacy
{
    /// allowed, denied (by the user or for desktop apps), or unknown.
    public static string Status(string capability)
    {
        string? Read(RegistryKey hive, string sub)
        {
            using var k = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}{sub}");
            return k?.GetValue("Value") as string;
        }
        var machine = Read(Registry.LocalMachine, "");
        if (machine == "Deny") return "denied (turned off for this device in Settings › Privacy)";
        if (Read(Registry.CurrentUser, "") == "Deny") return "denied (turned off in Settings › Privacy)";
        if (Read(Registry.CurrentUser, @"\NonPackaged") == "Deny") return "denied (\"Let desktop apps access\" is off in Settings › Privacy)";
        return "allowed";
    }

    public static void Require(string capability)
    {
        var s = Privacy.Status(capability);
        if (s.StartsWith("denied"))
            throw new ToolError($"Windows blocks the {capability}: {s}. Only the person at the PC may change that; ask them.");
    }
}

static class MediaDevices
{
    public static Dictionary<string, object?> List()
    {
        using var en = new MMDeviceEnumerator();
        string? defaultMic = null;
        try { defaultMic = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).ID; } catch { }
        var mics = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active | DeviceState.Unplugged | DeviceState.Disabled)
            .Select(d => new Dictionary<string, object?>
            {
                ["id"] = d.ID, ["name"] = d.FriendlyName, ["mediaTypes"] = new[] { "audio" }, ["state"] = d.State.ToString().ToLowerInvariant(),
                ["isDefault"] = d.ID == defaultMic,
            }).ToList();
        var cams = DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask().GetAwaiter().GetResult()
            .Select(d => new Dictionary<string, object?>
            {
                ["id"] = d.Id, ["name"] = d.Name, ["mediaTypes"] = new[] { "video" }, ["enabled"] = d.IsEnabled,
                ["panel"] = d.EnclosureLocation?.Panel.ToString().ToLowerInvariant(), ["builtIn"] = d.EnclosureLocation?.InDock == false && d.EnclosureLocation?.InLid == true ? true : d.EnclosureLocation != null,
            }).ToList();
        return new()
        {
            ["audioInputs"] = mics, ["cameras"] = cams,
            ["defaultAudioInput"] = defaultMic,
            ["microphonePermission"] = Privacy.Status("microphone"), ["cameraPermission"] = Privacy.Status("webcam"),
        };
    }

    public static MMDevice Mic(string? want)
    {
        using var en = new MMDeviceEnumerator();
        if (want == null) return en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        var all = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        var exact = all.FirstOrDefault(d => d.ID == want || string.Equals(d.FriendlyName, want, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        var part = all.Where(d => d.FriendlyName.Contains(want, StringComparison.OrdinalIgnoreCase)).ToList();
        return part.Count == 1 ? part[0] : throw new ToolError(part.Count == 0 ? $"no microphone matches '{want}' (see list_media_devices)" : $"'{want}' matches {part.Count} microphones: {string.Join(", ", part.Select(p => p.FriendlyName))}");
    }

    public static DeviceInformation Camera(string? want)
    {
        var all = DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask().GetAwaiter().GetResult().ToList();
        if (all.Count == 0) throw new ToolError("no camera found (see list_media_devices)");
        if (want == null) return all.FirstOrDefault(d => d.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front) ?? all[0];
        var exact = all.FirstOrDefault(d => d.Id == want || string.Equals(d.Name, want, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;
        var part = all.Where(d => d.Name.Contains(want, StringComparison.OrdinalIgnoreCase)).ToList();
        return part.Count == 1 ? part[0] : throw new ToolError(part.Count == 0 ? $"no camera matches '{want}'" : $"'{want}' matches {part.Count} cameras");
    }
}

/// One recording from a microphone, written as it goes; levels are measured for the result.
sealed class AudioRecording
{
    static readonly Dictionary<string, AudioRecording> running = new();
    static int next;

    public readonly string Id, Path, Device;
    readonly WasapiCapture capture;
    readonly WaveFileWriter writer;
    readonly int channels, rate;
    readonly bool isFloat;
    readonly List<float> windowPeaks = new();   // per 10 ms
    float windowPeak; int windowCount, windowSize;
    double sumSquares; long samples; float peak; bool anyNonZero;
    readonly ManualResetEventSlim stopped = new();
    readonly DateTime started = DateTime.UtcNow;
    readonly Timer? limit;
    readonly double loudDb;

    AudioRecording(MMDevice dev, string path, double maxSeconds, double loudDb)
    {
        Id = $"rec{Interlocked.Increment(ref next)}"; Path = path; Device = dev.FriendlyName; this.loudDb = loudDb;
        capture = new WasapiCapture(dev);
        var f = capture.WaveFormat;
        channels = f.Channels; rate = f.SampleRate;
        isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat || (f is WaveFormatExtensible x && x.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
        windowSize = Math.Max(1, rate / 100);
        writer = new WaveFileWriter(path, f);
        capture.DataAvailable += (_, e) => { writer.Write(e.Buffer, 0, e.BytesRecorded); Measure(e.Buffer, e.BytesRecorded, f.BitsPerSample); };
        capture.RecordingStopped += (_, _) => { writer.Dispose(); capture.Dispose(); stopped.Set(); };
        capture.StartRecording();
        if (maxSeconds > 0) limit = new Timer(_ => { lock (running) running.Remove(Id); capture.StopRecording(); }, null, TimeSpan.FromSeconds(maxSeconds), Timeout.InfiniteTimeSpan);
    }

    void Measure(byte[] buf, int n, int bits)
    {
        int bytesPer = bits / 8;
        for (int i = 0; i + bytesPer * channels <= n; i += bytesPer * channels)
        {
            float v = 0;
            for (int c = 0; c < channels; c++)
            {
                int o = i + c * bytesPer;
                float s = isFloat && bits == 32 ? BitConverter.ToSingle(buf, o)
                    : bits == 16 ? BitConverter.ToInt16(buf, o) / 32768f
                    : bits == 32 ? BitConverter.ToInt32(buf, o) / 2147483648f
                    : bits == 24 ? ((buf[o] | (buf[o + 1] << 8) | ((sbyte)buf[o + 2] << 16)) / 8388608f) : 0;
                v = Math.Max(v, Math.Abs(s));
            }
            if (v != 0) anyNonZero = true;
            sumSquares += v * v; samples++;
            peak = Math.Max(peak, v);
            windowPeak = Math.Max(windowPeak, v);
            if (++windowCount >= windowSize) { windowPeaks.Add(windowPeak); windowPeak = 0; windowCount = 0; }
        }
    }

    static double Db(double x) => x <= 0 ? -160 : Math.Round(20 * Math.Log10(x), 1);

    Dictionary<string, object?> Result()
    {
        var loud = new List<Dictionary<string, object?>>();
        double threshold = Math.Pow(10, loudDb / 20);
        int? startW = null; float p = 0; int quiet = 0;
        for (int i = 0; i <= windowPeaks.Count; i++)
        {
            bool isLoud = i < windowPeaks.Count && windowPeaks[i] >= threshold;
            if (isLoud) { startW ??= i; p = Math.Max(p, windowPeaks[i]); quiet = 0; continue; }
            if (startW == null) continue;
            // Gaps under 300 ms don't split a stretch.
            if (i < windowPeaks.Count && ++quiet < 30) continue;
            int end = i - quiet;
            loud.Add(new() { ["start"] = startW.Value / 100.0, ["end"] = (end + 1) / 100.0, ["peakDb"] = Db(p) });
            startW = null; p = 0; quiet = 0;
        }
        return new()
        {
            ["id"] = Id, ["path"] = Path, ["device"] = Device, ["bytes"] = File.Exists(Path) ? new FileInfo(Path).Length : 0,
            ["durationSeconds"] = Math.Round(samples / (double)rate, 2), ["peakDb"] = Db(peak),
            ["rmsDb"] = Db(samples == 0 ? 0 : Math.Sqrt(sumSquares / samples)), ["digitalSilence"] = !anyNonZero,
            ["loud"] = loud.Take(200).ToList(), ["sampleRate"] = rate, ["channels"] = channels,
        };
    }

    static string DefaultPath() => System.IO.Path.Combine(Paths.Media, $"audio-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.wav");

    public static AudioRecording Start(string? device, string? path, double maxSeconds, double loudDb)
    {
        Privacy.Require("microphone");
        var rec = new AudioRecording(MediaDevices.Mic(device), path ?? DefaultPath(), maxSeconds, loudDb);
        lock (running) running[rec.Id] = rec;
        Log.Write($"recording audio {rec.Id} from {rec.Device} to {rec.Path}");
        return rec;
    }

    public Dictionary<string, object?> Stop()
    {
        lock (running) running.Remove(Id);
        limit?.Dispose();
        try { capture.StopRecording(); } catch { }
        stopped.Wait(3000);
        Log.Write($"recording {Id} stopped");
        return Result();
    }

    public static AudioRecording Find(string? id)
    {
        lock (running)
        {
            if (id != null) return running.TryGetValue(id, out var r) ? r : throw new ToolError($"no running recording {id} (see action list)");
            return running.Count == 1 ? running.Values.First() : throw new ToolError(running.Count == 0 ? "no recording is running" : "several recordings are running: pass id");
        }
    }

    public static List<Dictionary<string, object?>> ListRunning()
    {
        lock (running) return running.Values.Select(r => new Dictionary<string, object?> { ["id"] = r.Id, ["device"] = r.Device, ["path"] = r.Path, ["seconds"] = Math.Round((DateTime.UtcNow - r.started).TotalSeconds, 1) }).ToList();
    }

    /// Lock or pause: stop every recording and delete its file.
    public static void DiscardAll(string why)
    {
        List<AudioRecording> all;
        lock (running) { all = running.Values.ToList(); running.Clear(); }
        foreach (var r in all)
        {
            try { r.capture.StopRecording(); r.stopped.Wait(2000); File.Delete(r.Path); } catch { }
            Log.Write($"recording {r.Id} discarded ({why})");
        }
    }
}

static class Camera
{
    public static Dictionary<string, object?> Still(string? device, string? path, double warmupMs, double timeoutMs, out byte[] bytes, out string mime)
    {
        Privacy.Require("webcam");
        var cam = MediaDevices.Camera(device);
        var mc = new MediaCapture();
        try
        {
            var init = mc.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = cam.Id, StreamingCaptureMode = StreamingCaptureMode.Video, MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            }).AsTask();
            if (!init.Wait(TimeSpan.FromMilliseconds(timeoutMs))) throw new ToolError($"the camera {cam.Name} didn't start within {timeoutMs} ms");
            Control.Sleep(warmupMs, checkPause: false);
            var png = path?.EndsWith(".png", StringComparison.OrdinalIgnoreCase) == true;
            var stream = new InMemoryRandomAccessStream();
            mc.CapturePhotoToStreamAsync(png ? ImageEncodingProperties.CreatePng() : ImageEncodingProperties.CreateJpeg(), stream).AsTask().Wait(TimeSpan.FromMilliseconds(timeoutMs));
            bytes = new byte[stream.Size];
            using (var reader = new DataReader(stream.GetInputStreamAt(0)))
            {
                reader.LoadAsync((uint)stream.Size).AsTask().Wait();
                reader.ReadBytes(bytes);
            }
            mime = png ? "image/png" : "image/jpeg";
            var file = path ?? System.IO.Path.Combine(Paths.Media, $"camera-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.jpg");
            File.WriteAllBytes(file, bytes);
            using var img = System.Drawing.Image.FromStream(new MemoryStream(bytes));
            Log.Write($"camera still from {cam.Name} to {file}");
            return new() { ["path"] = file, ["bytes"] = bytes.Length, ["width"] = img.Width, ["height"] = img.Height, ["device"] = new Dictionary<string, object?> { ["id"] = cam.Id, ["name"] = cam.Name } };
        }
        catch (AggregateException e) when (e.InnerException is UnauthorizedAccessException)
        {
            throw new ToolError("Windows refused the camera (Settings › Privacy › Camera). Only the person at the PC may allow it; ask them.");
        }
        finally { mc.Dispose(); }
    }
}
