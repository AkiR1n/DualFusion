using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualFusion;

internal enum EndpointState
{
    Missing = 0,
    Unique = 1,
    Ambiguous = 2,
    Error = 3
}

internal sealed record AudioHealth(
    bool Found,
    bool HasRender,
    bool HasCapture,
    int Channels,
    uint ChannelMask,
    bool Quadraphonic,
    int VolumePercent,
    bool RenderMuted,
    bool MicMuted,
    bool DefaultRenderHijacked,
    bool DefaultCaptureHijacked,
    string DeviceName,
    EndpointState RenderState = EndpointState.Missing,
    EndpointState CaptureState = EndpointState.Missing,
    bool VolumeValid = false,
    bool MicMuteValid = false,
    bool InspectFailed = false,
    string RenderId = "",
    string CaptureId = "");

internal sealed class AudioGuard : IDisposable
{
    static readonly AudioHealth Empty = new(false, false, false, 0, 0u, false, 0, false, false, false, false, "");
    static readonly AudioHealth Failed = new(false, false, false, 0, 0u, false, 0, false, false, false, false, "",
        EndpointState.Error, EndpointState.Error, false, false, true);
    static readonly byte[] CachedQuadPulse48k = BuildQuadHapticPcm(48000);
    static volatile string? cachedRenderId;

    MMDevice? renderDevice;
    MMDevice? captureDevice;
    string renderId = "";
    string captureId = "";
    bool renderOwned;
    float renderSavedVol;
    float renderLastWritten;
    bool captureOwned;
    bool manualMicOverride;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 2)]
    internal sealed class QuadPcmWaveFormat : WaveFormat
    {
        static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
        readonly short wValidBitsPerSample;
        readonly int dwChannelMask;
        readonly Guid subFormat;

        public QuadPcmWaveFormat(int sampleRate, int bits = 16, int channels = 4, uint channelMask = 0x33u)
            : base(sampleRate, bits, channels)
        {
            waveFormatTag = WaveFormatEncoding.Extensible;
            extraSize = 22;
            wValidBitsPerSample = (short)bits;
            dwChannelMask = unchecked((int)channelMask);
            subFormat = PcmSubFormat;
        }

        public override void Serialize(BinaryWriter writer)
        {
            base.Serialize(writer);
            writer.Write(wValidBitsPerSample);
            writer.Write(dwChannelMask);
            byte[] guid = subFormat.ToByteArray();
            writer.Write(guid, 0, guid.Length);
        }
    }

    public static bool IsQuadraphonic(int channels, uint channelMask) =>
        channels >= 4 && (channelMask == 0u || (channelMask & 0x33u) == 0x33u || (channelMask & 0x603u) == 0x603u);

    internal static uint ReadChannelMask(WaveFormat fmt)
    {
        if (fmt.Encoding != WaveFormatEncoding.Extensible || fmt.ExtraSize < 22) return 0u;
        using var ms = new MemoryStream(48);
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            fmt.Serialize(bw);
        return ms.Length >= 28 ? BinaryPrimitives.ReadUInt32LittleEndian(ms.GetBuffer().AsSpan(24, 4)) : 0u;
    }

    static bool IsDualSense(MMDevice d)
    {
        try { return d.FriendlyName.Contains("DualSense", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    public static AudioHealth Inspect()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            int renderCount = 0, captureCount = 0;
            int channels = 0, volumePercent = 0;
            uint channelMask = 0u;
            bool renderMuted = false, micMuted = false;
            bool volumeValid = false, micMuteValid = false;
            string deviceName = "", renderId = "", captureId = "";

            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active))
            {
                using (d)
                {
                    if (!IsDualSense(d)) continue;
                    if (d.DataFlow == DataFlow.Render)
                    {
                        renderCount++;
                        if (renderCount == 1)
                        {
                            deviceName = d.FriendlyName;
                            renderId = d.ID;
                            try
                            {
                                using var client = d.AudioClient;
                                var mix = client.MixFormat;
                                channels = mix.Channels;
                                channelMask = ReadChannelMask(mix);
                            }
                            catch { }
                            try
                            {
                                var vol = d.AudioEndpointVolume;
                                volumePercent = Math.Clamp((int)Math.Round(vol.MasterVolumeLevelScalar * 100f), 0, 100);
                                renderMuted = vol.Mute;
                                volumeValid = true;
                            }
                            catch { }
                        }
                    }
                    else if (d.DataFlow == DataFlow.Capture)
                    {
                        captureCount++;
                        if (captureCount == 1)
                        {
                            if (string.IsNullOrEmpty(deviceName)) deviceName = d.FriendlyName;
                            captureId = d.ID;
                            try
                            {
                                micMuted = d.AudioEndpointVolume.Mute;
                                micMuteValid = true;
                            }
                            catch { }
                        }
                    }
                }
            }

            var renderState = renderCount == 0 ? EndpointState.Missing : renderCount == 1 ? EndpointState.Unique : EndpointState.Ambiguous;
            var captureState = captureCount == 0 ? EndpointState.Missing : captureCount == 1 ? EndpointState.Unique : EndpointState.Ambiguous;
            if (renderState != EndpointState.Unique)
            {
                channels = 0; channelMask = 0u; volumePercent = 0; renderMuted = false; volumeValid = false; renderId = "";
            }
            if (captureState != EndpointState.Unique)
            {
                micMuted = false; micMuteValid = false; captureId = "";
            }

            bool defaultRenderHijacked = false;
            try
            {
                if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                {
                    using var defRender = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    defaultRenderHijacked = IsDualSense(defRender);
                }
            }
            catch { }

            bool defaultCaptureHijacked = false;
            try
            {
                if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
                {
                    using var defCapture = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                    defaultCaptureHijacked = IsDualSense(defCapture);
                }
            }
            catch { }

            bool hasRender = renderState == EndpointState.Unique;
            bool hasCapture = captureState == EndpointState.Unique;
            bool found = renderCount > 0 || captureCount > 0;
            bool quad = hasRender && IsQuadraphonic(channels, channelMask);
            return new AudioHealth(
                found, hasRender, hasCapture,
                channels, channelMask, quad,
                volumePercent, renderMuted, micMuted,
                defaultRenderHijacked, defaultCaptureHijacked,
                deviceName,
                renderState, captureState,
                volumeValid, micMuteValid, false,
                renderId, captureId);
        }
        catch
        {
            return Failed;
        }
    }

    static (MMDevice? Device, string? Error) FindUniqueCaptureEndpoint()
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? mic = null;
        try
        {
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                if (!IsDualSense(d)) { d.Dispose(); continue; }
                if (mic != null)
                {
                    d.Dispose();
                    mic.Dispose();
                    return (null, "检测到多个 DualSense 麦克风，请只连接一只手柄。");
                }
                mic = d;
            }
            if (mic == null)
                return (null, "未找到 DualSense USB 麦克风。");
            return (mic, null);
        }
        catch
        {
            mic?.Dispose();
            throw;
        }
    }

    // Explicit user action on the DualSense USB microphone endpoint with readback verification.
    public static (bool Ok, bool Muted, string Message) SetMicMuteExplicit(bool mute)
    {
        MMDevice? mic = null;
        try
        {
            string? err;
            (mic, err) = FindUniqueCaptureEndpoint();
            if (mic == null) return (false, false, err ?? "未找到手柄麦克风");
            var vol = mic.AudioEndpointVolume;
            vol.Mute = mute;
            bool actual = vol.Mute;
            if (actual != mute)
                return (false, actual, "系统未接受麦克风状态修改。");
            return (true, actual, actual ? "手柄麦克风已静音" : "手柄麦克风已开启");
        }
        catch (Exception ex)
        {
            return (false, false, "无法修改麦克风状态：" + ex.Message);
        }
        finally
        {
            mic?.Dispose();
        }
    }

    // Snappy simultaneous dual-channel haptic pulse on ch3 + ch4 (front ch1/ch2 strictly zero).
    // Uses DualSense actuator sweet-spot frequency (~78Hz + subtle 156Hz harmonic) for immediate, crisp rumble feedback.
    public static byte[] BuildQuadHapticPcm(int sampleRate = 48000)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        int frames = (int)Math.Round(sampleRate * 0.24);
        var pcm = new byte[frames * 8];
        const double f1 = 78.0;
        const double f2 = 156.0;
        const double amp = 25500.0;
        double dur = frames / (double)sampleRate;

        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)sampleRate;
            double attack = Math.Min(1.0, t / 0.015);
            double release = Math.Min(1.0, Math.Max(0.0, (dur - t) / 0.045));
            double env = attack * release;
            double wave = 0.80 * Math.Sin(2.0 * Math.PI * f1 * t) + 0.20 * Math.Sin(2.0 * Math.PI * f2 * t);
            short val = (short)Math.Clamp(Math.Round(amp * env * wave), short.MinValue, short.MaxValue);
            int offset = i * 8;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset + 4, 2), val);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset + 6, 2), val);
        }
        return pcm;
    }

    public static byte[] BuildSpeakerChimePcm(int sampleRate = 48000)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        int frames = (int)Math.Round(sampleRate * 0.45);
        int half = frames / 2;
        double halfDur = half / (double)sampleRate;
        var pcm = new byte[frames * 4];
        for (int i = 0; i < frames; i++)
        {
            bool second = i >= half;
            double t = (second ? i - half : i) / (double)sampleRate;
            double envelope = Math.Min(1.0, t * 80.0) * Math.Min(1.0, Math.Max(0.0, (halfDur - t) * 10.0));
            short sample = (short)Math.Round(3000.0 * envelope * Math.Sin(2.0 * Math.PI * (second ? 659.0 : 523.0) * t));
            int offset = i * 4;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset, 2), sample);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset + 2, 2), sample);
        }
        return pcm;
    }

    static (MMDevice? Device, string? Error) FindUniqueRenderEndpoint(bool allowCache = false)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (allowCache && cachedRenderId is { Length: > 0 } id)
        {
            try
            {
                var fast = enumerator.GetDevice(id);
                if (fast != null && fast.State == DeviceState.Active && IsDualSense(fast))
                    return (fast, null);
                fast?.Dispose();
            }
            catch { }
            cachedRenderId = null;
        }

        MMDevice? speaker = null;
        try
        {
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (!IsDualSense(d)) { d.Dispose(); continue; }
                if (speaker != null)
                {
                    d.Dispose();
                    speaker.Dispose();
                    cachedRenderId = null;
                    return (null, "发现多个 DualSense 播放设备，请只连接一只手柄。");
                }
                speaker = d;
            }
            if (speaker == null)
            {
                cachedRenderId = null;
                return (null, "未找到 DualSense 播放设备，请用 USB 连接并检查 Windows 音频设置。");
            }
            cachedRenderId = speaker.ID;
            return (speaker, null);
        }
        catch
        {
            speaker?.Dispose();
            throw;
        }
    }

    static Exception? PlayWasapiLowLatency(MMDevice speaker, IWaveProvider provider, int timeoutMs)
    {
        WasapiOut? output = null;
        try
        {
            try
            {
                output = new WasapiOut(speaker, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
                output.Init(provider);
            }
            catch
            {
                output?.Dispose();
                output = new WasapiOut(speaker, AudioClientShareMode.Shared, useEventSync: false, latency: 25);
                output.Init(provider);
            }
            var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, e) => done.TrySetResult(e.Exception);
            output.Play();
            if (!done.Task.Wait(timeoutMs))
            {
                output.Stop();
                return new TimeoutException("触觉播放超时，请检查手柄音频设备。");
            }
            return done.Task.Result;
        }
        finally
        {
            output?.Dispose();
        }
    }

    public static string PlayQuadHapticsTest()
    {
        MMDevice? speaker = null;
        try
        {
            string? findError;
            (speaker, findError) = FindUniqueRenderEndpoint(allowCache: true);
            if (speaker == null) return findError!;

            int channels;
            uint mask;
            using (var client = speaker.AudioClient)
            {
                var fmt = client.MixFormat;
                channels = fmt.Channels;
                mask = ReadChannelMask(fmt);
            }
            if (!IsQuadraphonic(channels, mask))
                return "当前为 " + channels + " 声道，无法驱动 3/4 声道原生触觉，请先配置为四声道。";

            var vol = speaker.AudioEndpointVolume;
            if (vol.Mute || vol.MasterVolumeLevelScalar <= 0f)
                return "手柄音频已静音或音量为零，请调高音量。";

            uint playMask = (mask == 0u || (mask & 0x33u) == 0x33u) ? 0x33u : 0x603u;
            var waveFormat = new QuadPcmWaveFormat(48000, 16, 4, playMask);
            using var memory = new MemoryStream(CachedQuadPulse48k, writable: false);
            using var stream = new RawSourceWaveStream(memory, waveFormat);
            var error = PlayWasapiLowLatency(speaker, stream, 1500);
            if (error != null) cachedRenderId = null;
            return error == null ? "已发送振动测试" : "振动测试出错 · " + error.Message;
        }
        finally
        {
            speaker?.Dispose();
        }
    }

    public static string PlaySpeakerChime()
    {
        MMDevice? speaker = null;
        try
        {
            string? findError;
            (speaker, findError) = FindUniqueRenderEndpoint();
            if (speaker == null) return findError!;

            var vol = speaker.AudioEndpointVolume;
            if (vol.Mute || vol.MasterVolumeLevelScalar <= 0f)
                return "手柄音频已静音或音量为零。";

            using var memory = new MemoryStream(BuildSpeakerChimePcm(48000));
            using var stream = new RawSourceWaveStream(memory, new WaveFormat(48000, 16, 2));
            using var output = new WasapiOut(speaker, AudioClientShareMode.Shared, false, 60);
            var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, e) => done.TrySetResult(e.Exception);
            output.Init(stream);
            output.Play();
            if (!done.Task.Wait(3000))
            {
                output.Stop();
                return "播放超时，请检查手柄音频设备。";
            }
            var error = done.Task.Result;
            return error == null ? "测试音已播放。" : "播放出错 · " + error.Message;
        }
        finally
        {
            speaker?.Dispose();
        }
    }

    public static void OpenSoundControlPanel()
    {
        using var proc = Process.Start(new ProcessStartInfo("rundll32.exe", "shell32.dll,Control_RunDLL mmsys.cpl,,0")
        {
            UseShellExecute = true
        });
    }

    public static string Describe()
    {
        using var enumerator = new MMDeviceEnumerator();
        var labels = new List<string>();
        foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active))
        {
            using (d)
            {
                if (!IsDualSense(d)) continue;
                if (d.DataFlow == DataFlow.Render)
                {
                    string suffix = "";
                    try
                    {
                        using var client = d.AudioClient;
                        int ch = client.MixFormat.Channels;
                        if (ch > 0) suffix = $" ({ch}ch)";
                    }
                    catch { }
                    labels.Add("扬声器" + suffix);
                }
                else
                {
                    labels.Add("麦克风");
                }
            }
        }
        return string.Join(" · ", labels);
    }

    public void NoteManualMicOverride() => manualMicOverride = true;

    public void ClearManualMicOverride() => manualMicOverride = false;

    public void Apply(Profile p) => Apply(p.Speaker, p.MuteMic);

    // Persistent session-scoped audio takeover: dragging volume sliders updates the active endpoint
    // in place without disposing and bouncing back to the saved baseline between frames.
    public void Apply(int speaker, bool muteMic)
    {
        if (speaker < 0 && !muteMic)
        {
            Dispose();
            return;
        }

        if (speaker < 0) ReleaseRender();
        if (!muteMic) ReleaseCapture();

        bool needRender = speaker >= 0;
        bool needCapture = muteMic && !manualMicOverride;

        if ((needRender && renderDevice == null) || (needCapture && captureDevice == null))
        {
            EnsureEndpoints(needRender, needCapture);
        }

        if (needRender && renderDevice != null)
        {
            try
            {
                var vol = renderDevice.AudioEndpointVolume;
                float target = Math.Clamp(speaker, 0, 100) / 100f;
                if (!renderOwned)
                {
                    renderSavedVol = vol.MasterVolumeLevelScalar;
                    renderOwned = true;
                }
                vol.MasterVolumeLevelScalar = target;
                renderLastWritten = vol.MasterVolumeLevelScalar;
            }
            catch
            {
                ReleaseRender(restoreBaseline: false);
                throw;
            }
        }

        if (needCapture && captureDevice != null)
        {
            try
            {
                var vol = captureDevice.AudioEndpointVolume;
                if (!captureOwned && !vol.Mute)
                {
                    vol.Mute = true;
                    captureOwned = true;
                }
            }
            catch
            {
                ReleaseCapture(restoreBaseline: false);
                throw;
            }
        }
    }

    void EnsureEndpoints(bool needRender, bool needCapture)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? foundRender = null;
        MMDevice? foundCapture = null;
        int renderCount = 0, captureCount = 0;
        try
        {
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active))
            {
                bool keep;
                try { keep = IsDualSense(d); }
                catch { d.Dispose(); throw; }
                if (!keep) { d.Dispose(); continue; }

                if (d.DataFlow == DataFlow.Render)
                {
                    renderCount++;
                    if (needRender && renderCount == 1) foundRender = d;
                    else d.Dispose();
                }
                else if (d.DataFlow == DataFlow.Capture)
                {
                    captureCount++;
                    if (needCapture && captureCount == 1) foundCapture = d;
                    else d.Dispose();
                }
                else d.Dispose();
            }

            if (needRender && renderCount > 1)
                throw new IOException("检测到多个 DualSense 扬声器，请只连接一只手柄");
            if (needCapture && captureCount > 1)
                throw new IOException("检测到多个 DualSense 麦克风，请只连接一只手柄");
            if (needRender && renderCount == 0 && !needCapture)
                throw new IOException("未找到 DualSense USB 音频设备");
            if (needCapture && captureCount == 0 && !needRender)
                throw new IOException("未找到 DualSense USB 麦克风设备");
            if (needRender && needCapture && renderCount == 0 && captureCount == 0)
                throw new IOException("未找到 DualSense USB 音频设备");

            if (needRender && foundRender != null)
            {
                if (renderDevice == null || !string.Equals(renderId, foundRender.ID, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseRender(restoreBaseline: true);
                    renderDevice = foundRender;
                    renderId = foundRender.ID;
                    foundRender = null;
                }
            }
            if (needCapture && foundCapture != null)
            {
                if (captureDevice == null || !string.Equals(captureId, foundCapture.ID, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseCapture(restoreBaseline: true);
                    captureDevice = foundCapture;
                    captureId = foundCapture.ID;
                    foundCapture = null;
                }
            }
        }
        finally
        {
            foundRender?.Dispose();
            foundCapture?.Dispose();
        }
    }

    void ReleaseRender(bool restoreBaseline = true)
    {
        if (renderDevice != null)
        {
            if (restoreBaseline && renderOwned)
            {
                try
                {
                    var vol = renderDevice.AudioEndpointVolume;
                    if (Math.Abs(vol.MasterVolumeLevelScalar - renderLastWritten) < 0.005f)
                        vol.MasterVolumeLevelScalar = renderSavedVol;
                }
                catch (Exception e) { Log.Write(e.Message); }
            }
            try { renderDevice.Dispose(); } catch { }
            renderDevice = null;
        }
        renderId = "";
        renderOwned = false;
        renderSavedVol = 0f;
        renderLastWritten = 0f;
    }

    void ReleaseCapture(bool restoreBaseline = true)
    {
        if (captureDevice != null)
        {
            if (restoreBaseline && captureOwned)
            {
                try
                {
                    var vol = captureDevice.AudioEndpointVolume;
                    if (vol.Mute) vol.Mute = false;
                }
                catch (Exception e) { Log.Write(e.Message); }
            }
            try { captureDevice.Dispose(); } catch { }
            captureDevice = null;
        }
        captureId = "";
        captureOwned = false;
        manualMicOverride = false;
    }

    public void Dispose()
    {
        ReleaseRender(restoreBaseline: true);
        ReleaseCapture(restoreBaseline: true);
    }
}
