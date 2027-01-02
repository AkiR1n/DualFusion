using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualFusion;

internal enum EndpointState
{
    Missing = 0,
    Unique = 1,
    Ambiguous = 2,
    Error = 3,
    Disabled = 4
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
    string CaptureId = "",
    bool HasUnpluggedRender = false);

internal readonly record struct DefaultAudioSnapshot(
    string RenderConsole,
    string RenderMultimedia,
    string RenderCommunications,
    string CaptureConsole,
    string CaptureMultimedia,
    string CaptureCommunications)
{
    public static readonly DefaultAudioSnapshot Empty = new("", "", "", "", "", "");
    public bool HasAnyRender => !string.IsNullOrEmpty(RenderConsole) || !string.IsNullOrEmpty(RenderMultimedia) || !string.IsNullOrEmpty(RenderCommunications);
    public bool HasAnyCapture => !string.IsNullOrEmpty(CaptureConsole) || !string.IsNullOrEmpty(CaptureMultimedia) || !string.IsNullOrEmpty(CaptureCommunications);
}

internal sealed class AudioGuard : IDisposable
{
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    sealed class PolicyConfigClient { }

    // Standard Windows 7/10/11 IPolicyConfig COM vtable; SetDeviceFormat (slot 6) and SetDefaultEndpoint (slot 13, incl. IUnknown)
    // are used on Desktop builds, while preceding/unused slots use opaque nint placeholders to preserve exact vtable offsets cleanly.
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out nint ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out nint ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pEndpointFormat, nint pMixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, nint pMode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, nint key, nint pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, nint key, nint pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, Role eRole);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }

    public static DefaultAudioSnapshot CaptureNonDualSenseDefaults()
    {
        static string ReadNonDsDefault(MMDeviceEnumerator en, DataFlow flow, Role role)
        {
            try
            {
                if (!en.HasDefaultAudioEndpoint(flow, role)) return "";
                using var dev = en.GetDefaultAudioEndpoint(flow, role);
                if (dev.State != DeviceState.Active) return "";
                return ReadMeta(dev).IsDualSense ? "" : dev.ID;
            }
            catch { return ""; }
        }
        try
        {
            using var en = new MMDeviceEnumerator();
            return new DefaultAudioSnapshot(
                ReadNonDsDefault(en, DataFlow.Render, Role.Console),
                ReadNonDsDefault(en, DataFlow.Render, Role.Multimedia),
                ReadNonDsDefault(en, DataFlow.Render, Role.Communications),
                ReadNonDsDefault(en, DataFlow.Capture, Role.Console),
                ReadNonDsDefault(en, DataFlow.Capture, Role.Multimedia),
                ReadNonDsDefault(en, DataFlow.Capture, Role.Communications));
        }
        catch { return DefaultAudioSnapshot.Empty; }
    }

    internal static DefaultAudioSnapshot MergeDefaultSnapshots(DefaultAudioSnapshot primary, DefaultAudioSnapshot fallback) => new(
        !string.IsNullOrEmpty(primary.RenderConsole) ? primary.RenderConsole : fallback.RenderConsole,
        !string.IsNullOrEmpty(primary.RenderMultimedia) ? primary.RenderMultimedia : fallback.RenderMultimedia,
        !string.IsNullOrEmpty(primary.RenderCommunications) ? primary.RenderCommunications : fallback.RenderCommunications,
        !string.IsNullOrEmpty(primary.CaptureConsole) ? primary.CaptureConsole : fallback.CaptureConsole,
        !string.IsNullOrEmpty(primary.CaptureMultimedia) ? primary.CaptureMultimedia : fallback.CaptureMultimedia,
        !string.IsNullOrEmpty(primary.CaptureCommunications) ? primary.CaptureCommunications : fallback.CaptureCommunications);

    [Flags]
    internal enum AudioRoleMask : byte
    {
        None = 0,
        RenderConsole = 1 << 0,
        RenderMultimedia = 1 << 1,
        RenderCommunications = 1 << 2,
        CaptureConsole = 1 << 3,
        CaptureMultimedia = 1 << 4,
        CaptureCommunications = 1 << 5,
        AllRender = RenderConsole | RenderMultimedia | RenderCommunications,
        AllCapture = CaptureConsole | CaptureMultimedia | CaptureCommunications,
        All = AllRender | AllCapture,
    }

    // Per-role mount-window default-audio anti-hijack guard:
    // - Independently tracks each of the 6 (DataFlow, ERole) roles so restoring Console never disarms
    //   a delayed Multimedia/Communications hijack during the initial 8s settle window.
    // - OnQuadFormatWriteAccepted arms a 2.5s post-Quad grace across all 3 Render roles whenever
    //   SetDeviceFormat succeeds (even if immediate 300ms readback hasn't confirmed 4ch yet).
    // - Once a role has been restored (outside an active post-Quad grace) or its settle window expires,
    //   that role is permanently disarmed so deliberate user default-device choices are never fought.
    internal struct MountAntiHijackGuard
    {
        public const long SettleWindowMs = 8_000;
        public const long PostQuadGraceMs = 2_500;

        bool renderInitialized;
        long renderWindowEndMs;
        AudioRoleMask renderRestoredMask;
        AudioRoleMask renderQuadPendingMask;
        long renderQuadGraceEndMs;

        bool captureInitialized;
        long captureWindowEndMs;
        AudioRoleMask captureRestoredMask;

        public void OnQuadFormatWriteAccepted(long nowMs)
        {
            long graceEnd = nowMs + PostQuadGraceMs;
            renderQuadGraceEndMs = graceEnd;
            if (!renderInitialized || graceEnd > renderWindowEndMs)
            {
                renderInitialized = true;
                renderWindowEndMs = graceEnd;
            }
            renderQuadPendingMask = AudioRoleMask.AllRender;
        }

        public void OnQuadPromoted(long nowMs) => OnQuadFormatWriteAccepted(nowMs);

        public AudioRoleMask GetRenderRolesToCheck(bool hasRender, string? renderId, long nowMs)
        {
            if (!hasRender || string.IsNullOrEmpty(renderId)) return AudioRoleMask.None;
            if (!renderInitialized)
            {
                renderInitialized = true;
                renderWindowEndMs = nowMs + SettleWindowMs;
            }
            AudioRoleMask eligible = nowMs <= renderWindowEndMs
                ? (AudioRoleMask.AllRender & ~renderRestoredMask)
                : AudioRoleMask.None;
            if (renderQuadPendingMask != AudioRoleMask.None)
            {
                if (nowMs <= renderQuadGraceEndMs)
                    eligible |= renderQuadPendingMask;
                else
                    renderQuadPendingMask = AudioRoleMask.None;
            }
            return eligible;
        }

        public void RecordRenderAttempt(AudioRoleMask restoredRoles)
        {
            AudioRoleMask r = restoredRoles & AudioRoleMask.AllRender;
            if (r != AudioRoleMask.None)
            {
                renderRestoredMask |= r;
                renderQuadPendingMask &= ~r;
            }
        }

        public AudioRoleMask GetCaptureRolesToCheck(bool hasCapture, string? captureId, long nowMs)
        {
            if (!hasCapture || string.IsNullOrEmpty(captureId)) return AudioRoleMask.None;
            if (!captureInitialized)
            {
                captureInitialized = true;
                captureWindowEndMs = nowMs + SettleWindowMs;
            }
            if (nowMs > captureWindowEndMs) return AudioRoleMask.None;
            return AudioRoleMask.AllCapture & ~captureRestoredMask;
        }

        public void RecordCaptureAttempt(AudioRoleMask restoredRoles)
        {
            AudioRoleMask c = restoredRoles & AudioRoleMask.AllCapture;
            if (c != AudioRoleMask.None)
                captureRestoredMask |= c;
        }

        public readonly bool IsAnyWindowActive(long nowMs)
        {
            bool renderBaseActive = renderInitialized && (AudioRoleMask.AllRender & ~renderRestoredMask) != AudioRoleMask.None && nowMs <= renderWindowEndMs;
            bool renderQuadActive = renderQuadPendingMask != AudioRoleMask.None && nowMs <= renderQuadGraceEndMs;
            bool captureActive = captureInitialized && (AudioRoleMask.AllCapture & ~captureRestoredMask) != AudioRoleMask.None && nowMs <= captureWindowEndMs;
            return renderBaseActive || renderQuadActive || captureActive;
        }
    }

    internal static bool IsRoleHijackedByDualSense(
        MMDeviceEnumerator en, DataFlow flow, Role role, bool virtualOnly, string? expectedEndpointId = null)
    {
        try
        {
            if (!en.HasDefaultAudioEndpoint(flow, role)) return false;
            using var cur = en.GetDefaultAudioEndpoint(flow, role);
            if (!string.IsNullOrEmpty(expectedEndpointId))
                return string.Equals(cur.ID, expectedEndpointId, StringComparison.OrdinalIgnoreCase);
            var meta = ReadMeta(cur);
            if (!meta.IsDualSense) return false;
            return !virtualOnly || meta.IsPhysical == false;
        }
        catch { return false; }
    }

    internal static AudioRoleMask RestoreHijackedDefaultsDetailed(
        DefaultAudioSnapshot snap,
        AudioRoleMask allowedRoles,
        bool virtualOnly = true,
        string? expectedRenderId = null,
        string? expectedCaptureId = null,
        Func<bool>? shouldContinue = null)
    {
        // Microsoft Store Policy 10.2.8: never call undocumented IPolicyConfig::SetDefaultEndpoint on Store/MSIX builds.
        if (StoreEnv.IsStoreBuild || StoreEnv.IsPackaged) return AudioRoleMask.None;
        if (allowedRoles == AudioRoleMask.None || (!snap.HasAnyRender && !snap.HasAnyCapture)) return AudioRoleMask.None;
        if (shouldContinue != null && !shouldContinue()) return AudioRoleMask.None;
        AudioRoleMask restored = AudioRoleMask.None;
        object? rawPolicy = null;
        try
        {
            using var en = new MMDeviceEnumerator();
            IPolicyConfig? policy = null;
            bool TryRestore(AudioRoleMask bit, DataFlow flow, Role role, string? savedId, string? expectedId)
            {
                if ((allowedRoles & bit) == AudioRoleMask.None) return false;
                if (string.IsNullOrEmpty(savedId)) return false;
                if (shouldContinue != null && !shouldContinue()) return false;
                if (!IsRoleHijackedByDualSense(en, flow, role, virtualOnly, expectedId)) return false;
                try
                {
                    using var saved = en.GetDevice(savedId);
                    if (saved == null || saved.State != DeviceState.Active) return false;
                }
                catch { return false; }
                if (policy == null)
                {
                    rawPolicy = new PolicyConfigClient();
                    policy = (IPolicyConfig)rawPolicy;
                }
                // Re-verify immediately before SetDefaultEndpoint in case the session was cancelled
                // or the user already switched away from DualSense during COM activation / device probing.
                if (shouldContinue != null && !shouldContinue()) return false;
                if (!IsRoleHijackedByDualSense(en, flow, role, virtualOnly, expectedId)) return false;
                return policy.SetDefaultEndpoint(savedId, role) == 0;
            }

            if (TryRestore(AudioRoleMask.RenderConsole, DataFlow.Render, Role.Console, snap.RenderConsole, expectedRenderId)) restored |= AudioRoleMask.RenderConsole;
            if (TryRestore(AudioRoleMask.RenderMultimedia, DataFlow.Render, Role.Multimedia, snap.RenderMultimedia, expectedRenderId)) restored |= AudioRoleMask.RenderMultimedia;
            if (TryRestore(AudioRoleMask.RenderCommunications, DataFlow.Render, Role.Communications, snap.RenderCommunications, expectedRenderId)) restored |= AudioRoleMask.RenderCommunications;
            if (TryRestore(AudioRoleMask.CaptureConsole, DataFlow.Capture, Role.Console, snap.CaptureConsole, expectedCaptureId)) restored |= AudioRoleMask.CaptureConsole;
            if (TryRestore(AudioRoleMask.CaptureMultimedia, DataFlow.Capture, Role.Multimedia, snap.CaptureMultimedia, expectedCaptureId)) restored |= AudioRoleMask.CaptureMultimedia;
            if (TryRestore(AudioRoleMask.CaptureCommunications, DataFlow.Capture, Role.Communications, snap.CaptureCommunications, expectedCaptureId)) restored |= AudioRoleMask.CaptureCommunications;
        }
        catch (Exception ex)
        {
            Log.Write("自动还原默认音频设备失败：" + ex.Message);
        }
        finally
        {
            if (rawPolicy != null && Marshal.IsComObject(rawPolicy))
                try { Marshal.ReleaseComObject(rawPolicy); } catch { }
        }
        return restored;
    }

    public static (bool RestoredRender, bool RestoredCapture) RestoreHijackedDefaults(
        DefaultAudioSnapshot snap,
        bool virtualOnly = true,
        string? expectedRenderId = null,
        string? expectedCaptureId = null)
    {
        AudioRoleMask mask = RestoreHijackedDefaultsDetailed(snap, AudioRoleMask.All, virtualOnly, expectedRenderId, expectedCaptureId);
        return ((mask & AudioRoleMask.AllRender) != AudioRoleMask.None, (mask & AudioRoleMask.AllCapture) != AudioRoleMask.None);
    }

    static readonly Guid KsDataFormatSubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    const uint QuadChannelMask = 0x00000033u; // FL | FR | BL | BR

    // Exact 40-byte native WAVEFORMATEXTENSIBLE for 4-channel Quadraphonic (0x33) 48 kHz audio.
    internal static byte[] BuildQuadWaveFormatExtensibleBytes(int sampleRate = 48000, ushort bitsPerSample = 16, bool ieeeFloat = false)
    {
        var bytes = new byte[40];
        ushort channels = 4;
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        uint avgBytesPerSec = (uint)sampleRate * blockAlign;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0, 2), 0xFFFE); // WAVE_FORMAT_EXTENSIBLE
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), avgBytesPerSec);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12, 2), blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14, 2), bitsPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16, 2), 22); // cbSize
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18, 2), bitsPerSample); // wValidBitsPerSample
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), QuadChannelMask);
        (ieeeFloat ? KsDataFormatSubtypeIeeeFloat : KsDataFormatSubtypePcm).TryWriteBytes(bytes.AsSpan(24, 16));
        return bytes;
    }

    // Desktop-only (NEVER called on Microsoft Store / MSIX builds, keeping Store strictly read-only per Store Policy 10.2.8):
    // Promotes a specific already-inspected DualSense playback endpoint from Windows' default 2ch Stereo to 4ch Quadraphonic (0x33)
    // via IPolicyConfig::SetDeviceFormat (slot 6, universal 3-arg signature across Win7/10/11) so ch3/ch4 HD haptics work immediately.
    // Avoids SetPropertyValue (whose bFxStore parameter differs across historical headers) and never alters FullRangeSpeakers.
    public static (bool IsQuad, bool Changed, string Message) TryEnsureQuadraphonicById(string? endpointId, bool allowSystemFormatChange = true)
    {
        var (isQuad, changed, _, msg) = TryEnsureQuadraphonicByIdDetailed(endpointId, allowSystemFormatChange);
        return (isQuad, changed, msg);
    }

    internal static (bool IsQuad, bool Changed, bool FormatWriteAccepted, string Message) TryEnsureQuadraphonicByIdDetailed(string? endpointId, bool allowSystemFormatChange = true)
    {
        if (!allowSystemFormatChange || StoreEnv.IsStoreBuild || StoreEnv.IsPackaged || string.IsNullOrWhiteSpace(endpointId))
            return (false, false, false, "");

        string targetId = endpointId.Trim();
        try
        {
            using var en = new MMDeviceEnumerator();
            using var initialDev = en.GetDevice(targetId);
            if (initialDev == null || initialDev.State != DeviceState.Active || !IsDualSense(initialDev))
                return (false, false, false, "endpoint unavailable");
            using (var client = initialDev.AudioClient)
            {
                var mix = client.MixFormat;
                if (IsQuadraphonic(mix.Channels, ReadChannelMask(mix)))
                    return (true, false, false, "");
            }
        }
        catch (Exception ex)
        {
            return (false, false, false, ex.Message);
        }

        object? rawPolicy = null;
        nint pPcm = 0, pFloat = 0;
        bool writeAccepted = false;
        try
        {
            byte[] pcmBytes = BuildQuadWaveFormatExtensibleBytes(48000, 16, ieeeFloat: false);
            byte[] floatBytes = BuildQuadWaveFormatExtensibleBytes(48000, 32, ieeeFloat: true);

            pPcm = Marshal.AllocHGlobal(pcmBytes.Length);
            pFloat = Marshal.AllocHGlobal(floatBytes.Length);
            Marshal.Copy(pcmBytes, 0, pPcm, pcmBytes.Length);
            Marshal.Copy(floatBytes, 0, pFloat, floatBytes.Length);

            rawPolicy = new PolicyConfigClient();
            var policy = (IPolicyConfig)rawPolicy;
            int hr = policy.SetDeviceFormat(targetId, pPcm, pFloat);
            if (hr < 0)
                return (false, false, false, $"SetDeviceFormat hr=0x{hr:X8}");
            writeAccepted = true;

            // Allow Windows Audio Service brief settling time before reading back the exact same endpoint.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0) Thread.Sleep(100);
                InvalidateCache();
                using var en = new MMDeviceEnumerator();
                using var verifyDev = en.GetDevice(targetId);
                if (verifyDev != null && verifyDev.State == DeviceState.Active)
                {
                    using var client = verifyDev.AudioClient;
                    var mix = client.MixFormat;
                    uint mask = ReadChannelMask(mix);
                    if (IsQuadraphonic(mix.Channels, mask))
                        return (true, true, true, L.T("已自动配置为四声道 (4ch Quadraphonic)", "Automatically configured to Quadraphonic (4ch)"));
                }
            }
            return (false, false, true, $"SetDeviceFormat hr=0x{hr:X8} (readback not 4ch)");
        }
        catch (Exception ex)
        {
            return (false, false, writeAccepted, ex.Message);
        }
        finally
        {
            if (pPcm != 0) Marshal.FreeHGlobal(pPcm);
            if (pFloat != 0) Marshal.FreeHGlobal(pFloat);
            if (rawPolicy != null && Marshal.IsComObject(rawPolicy))
                try { Marshal.ReleaseComObject(rawPolicy); } catch { }
        }
    }

    public const int OptimalDirectSpeakerPercent = 80;
    public const int SafeHeadphoneMaxPercent = 35;

    static readonly object physicalVolumeGate = new();
    static int physicalHeadphoneSafetyState = -1; // -1 = unknown, 0 = confirmed unplugged, 1 = confirmed plugged

    public static int PhysicalHeadphoneSafetyState => Volatile.Read(ref physicalHeadphoneSafetyState);
    public static bool IsPhysicalHeadphoneSafetyActive => Volatile.Read(ref physicalHeadphoneSafetyState) != 0;
    public static void SetPhysicalHeadphoneSafetyState(int state)
    {
        int norm = state > 0 ? 1 : state == 0 ? 0 : -1;
        if (Volatile.Read(ref physicalHeadphoneSafetyState) == norm) return;
        lock (physicalVolumeGate)
        {
            Volatile.Write(ref physicalHeadphoneSafetyState, norm);
        }
    }

    static readonly AudioHealth Empty = new(false, false, false, 0, 0u, false, 0, false, false, false, false, "");
    static readonly AudioHealth Failed = new(false, false, false, 0, 0u, false, 0, false, false, false, false, "",
        EndpointState.Error, EndpointState.Error, false, false, true);
    static readonly byte[] CachedQuadPulse48k = BuildQuadHapticPcm(48000);
    sealed record EndpointMeta(string DisplayName, string InstanceId, bool IsDualSense, bool? IsPhysical);

    static readonly ConcurrentDictionary<string, EndpointMeta> EndpointMetaCache = new(StringComparer.OrdinalIgnoreCase);
    static volatile string? cachedRenderId;
    static volatile string? cachedCaptureId;
    static long lastInspectErrLogTick;
    static readonly PropertyKey PkeyDeviceInstanceId = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2);
    static readonly PropertyKey PkeyDeviceHardwareId = new(new Guid("80f111c3-b103-42e1-afb6-db7a6fa8be1f"), 0);

    public static void InvalidateCache()
    {
        EndpointMetaCache.Clear();
        cachedRenderId = null;
        cachedCaptureId = null;
    }

    internal static bool IsRecognizedHardwareDevNode(string? devNodeId)
    {
        if (string.IsNullOrWhiteSpace(devNodeId)) return false;
        string s = devNodeId.Trim();
        // Reject endpoint-only SWD\MMDEVAPI\... IDs so negative caching never locks out a pending USB/HID hardware ID.
        if (s.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)) return false;
        return s.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"BTHHFENUM\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"HDAUDIO\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"INTELAUDIO\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"DISPLAY\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"ACPI\", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase)
            || s.Contains("VID_", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ShouldCacheMeta(bool isDualSense, string? devNodeId, bool? isPhysical = null) =>
        isDualSense ? isPhysical.HasValue : IsRecognizedHardwareDevNode(devNodeId);

    static string ReadRegStringOrMulti(object? raw) => raw switch
    {
        string s => s,
        string[] arr => arr.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) && IsDualSenseHardwareId(x))
                        ?? arr.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x) && IsRecognizedHardwareDevNode(x))
                        ?? arr.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
                        ?? "",
        _ => ""
    };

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

    // Hardware-ID-first metadata lookup from HKLM MMDevices (~0.1ms) with COM FriendlyName fallback.
    // Matches Sony DualSense (VID_054C&PID_0CE6) & DualSense Edge (VID_054C&PID_0DF2) even if the user
    // renamed the endpoint or Windows exposes a generic "Wireless Controller" name, and NEVER caches
    // empty or incomplete desc-only strings during USB hotplug initialization.
    internal static bool IsDualSenseHardwareId(string? instanceId) =>
        !string.IsNullOrEmpty(instanceId)
        && instanceId.Contains("VID_054C", StringComparison.OrdinalIgnoreCase)
        && (instanceId.Contains("PID_0CE6", StringComparison.OrdinalIgnoreCase)
            || instanceId.Contains("PID_0DF2", StringComparison.OrdinalIgnoreCase));

    internal static string ExtractDevNodeId(string? rawInstanceId)
    {
        if (string.IsNullOrWhiteSpace(rawInstanceId)) return "";
        string s = rawInstanceId.Trim();
        // MMDevices PKEY_Device_InstanceId often starts with "{1}." or "{0.0.0.00000000}." before "USB\..."
        int usbIdx = s.IndexOf(@"USB\", StringComparison.OrdinalIgnoreCase);
        if (usbIdx >= 0) return s[usbIdx..];
        int hidIdx = s.IndexOf(@"HID\", StringComparison.OrdinalIgnoreCase);
        if (hidIdx >= 0) return s[hidIdx..];
        int bthIdx = s.IndexOf(@"BTHENUM\", StringComparison.OrdinalIgnoreCase);
        if (bthIdx >= 0) return s[bthIdx..];
        return s;
    }

    static EndpointMeta ReadMeta(MMDevice d)
    {
        string id;
        try { id = d.ID; }
        catch { return new("", "", false, null); }
        if (string.IsNullOrEmpty(id)) return new("", "", false, null);
        if (EndpointMetaCache.TryGetValue(id, out var cached)) return cached;

        var (regName, regIface, regInst) = TryReadPropertiesFromRegistry(id);
        string displayName = regName;
        if (string.IsNullOrEmpty(regIface))
        {
            // Never settle for desc-only ("Speakers" / "扬声器") without asking COM FriendlyName.
            try
            {
                string comName = d.FriendlyName ?? "";
                if (!string.IsNullOrEmpty(comName)) displayName = comName;
            }
            catch { }
        }

        string devNode = ExtractDevNodeId(regInst);
        if (!IsRecognizedHardwareDevNode(devNode))
        {
            // COM PropertyStore fallback when direct HKLM MMDevices lookup returned empty or SWD-only instance ID
            // (prevents missing DualSense speakers named "Wireless Controller" on Win10/older firmware/restricted registry).
            try
            {
                var props = d.Properties;
                string comInst = props?.Contains(PkeyDeviceInstanceId) == true ? ReadRegStringOrMulti(props[PkeyDeviceInstanceId].Value) : "";
                if (!IsRecognizedHardwareDevNode(ExtractDevNodeId(comInst)) && props?.Contains(PkeyDeviceHardwareId) == true)
                {
                    string hwStr = ReadRegStringOrMulti(props[PkeyDeviceHardwareId].Value);
                    if (!string.IsNullOrWhiteSpace(hwStr)) comInst = hwStr;
                }
                string extracted = ExtractDevNodeId(comInst);
                if (IsRecognizedHardwareDevNode(extracted) || (string.IsNullOrEmpty(devNode) && !string.IsNullOrEmpty(extracted)))
                    devNode = extracted;
            }
            catch { }
        }

        bool hwMatch = IsDualSenseHardwareId(devNode);
        bool nameMatch = !string.IsNullOrEmpty(displayName) && displayName.Contains("DualSense", StringComparison.OrdinalIgnoreCase);
        bool isDs = hwMatch || nameMatch;

        bool? isPhysical = null;
        if (isDs && !string.IsNullOrEmpty(devNode))
        {
            if (Reports.IsVirtualBusId(devNode)) isPhysical = false;
            else
            {
                try { isPhysical = Reports.TryClassifyInstanceId(devNode); }
                catch { isPhysical = null; }
            }
        }

        var meta = new EndpointMeta(displayName, devNode, isDs, isPhysical);
        // NEVER cache a negative result solely because regIface ("Wireless Controller") populated before devNode,
        // and NEVER cache a DualSense endpoint whose physical-vs-virtual classification is still unresolved during hotplug!
        if (ShouldCacheMeta(isDs, devNode, isPhysical))
        {
            if (EndpointMetaCache.Count > 256) EndpointMetaCache.Clear();
            EndpointMetaCache[id] = meta;
        }
        return meta;
    }

    static (string DisplayName, string InterfaceName, string InstanceId) TryReadPropertiesFromRegistry(string endpointId)
    {
        try
        {
            // Format: {0.0.0.00000000}.{GUID} (Render) or {0.0.1.00000000}.{GUID} (Capture)
            int dot = endpointId.LastIndexOf('.');
            if (dot <= 0 || dot >= endpointId.Length - 1) return ("", "", "");
            string prefix = endpointId[..dot];
            string guid = endpointId[(dot + 1)..];
            string flow = prefix.StartsWith("{0.0.0.", StringComparison.Ordinal) ? "Render"
                : prefix.StartsWith("{0.0.1.", StringComparison.Ordinal) ? "Capture"
                : "";
            if (flow.Length == 0 || !guid.StartsWith('{') || !guid.EndsWith('}')) return ("", "", "");

            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flow}\{guid}\Properties");
            if (key == null) return ("", "", "");
            string inst = ReadRegStringOrMulti(key.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},2"));
            if (!IsRecognizedHardwareDevNode(ExtractDevNodeId(inst)))
            {
                string hw = ReadRegStringOrMulti(key.GetValue("{80f111c3-b103-42e1-afb6-db7a6fa8be1f},0"));
                if (!string.IsNullOrWhiteSpace(hw)) inst = hw;
            }
            string iface = key.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string ?? "";
            string desc = key.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},2") as string ?? "";
            string name = iface.Length > 0 && desc.Length > 0 ? $"{desc} ({iface})"
                : iface.Length > 0 ? iface
                : desc;
            return (name, iface, inst);
        }
        catch
        {
            return ("", "", "");
        }
    }

    static bool IsDualSense(MMDevice d)
    {
        try { return ReadMeta(d).IsDualSense; }
        catch { return false; }
    }

    internal static List<T> SelectScope<T>(IReadOnlyList<T> all, Func<T, bool?> isPhysical, bool preferVirtual, bool strictScope)
    {
        if (strictScope)
            return all.Where(x => preferVirtual ? isPhysical(x) == false : isPhysical(x) == true).ToList();
        if (all.Count <= 1) return [.. all];
        var scoped = all.Where(x => preferVirtual ? isPhysical(x) == false : isPhysical(x) == true).ToList();
        return scoped.Count > 0 ? scoped : [.. all];
    }

    static List<(MMDevice Dev, EndpointMeta Meta)> SelectPreferredScope(List<(MMDevice Dev, EndpointMeta Meta)> all, bool preferVirtual, bool strictScope = false) =>
        SelectScope(all, x => x.Meta.IsPhysical, preferVirtual, strictScope);

    public static AudioHealth Inspect(bool preferVirtual = false, bool strictScope = false)
    {
        var activeRenders = new List<(MMDevice Dev, EndpointMeta Meta)>();
        var activeCaptures = new List<(MMDevice Dev, EndpointMeta Meta)>();
        int disabledRenders = 0, disabledCaptures = 0, unpluggedRenders = 0;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active | DeviceState.Disabled | DeviceState.Unplugged))
            {
                EndpointMeta meta;
                DeviceState state;
                try
                {
                    meta = ReadMeta(d);
                    state = d.State;
                }
                catch
                {
                    d.Dispose();
                    continue;
                }
                if (!meta.IsDualSense)
                {
                    d.Dispose();
                    continue;
                }

                if (state == DeviceState.Disabled)
                {
                    bool scopeMatch = !strictScope || (preferVirtual ? meta.IsPhysical == false : meta.IsPhysical == true);
                    if (scopeMatch)
                    {
                        if (d.DataFlow == DataFlow.Render) disabledRenders++;
                        else if (d.DataFlow == DataFlow.Capture) disabledCaptures++;
                    }
                    d.Dispose();
                    continue;
                }
                if (state == DeviceState.Unplugged)
                {
                    bool scopeMatch = !strictScope || (preferVirtual ? meta.IsPhysical == false : meta.IsPhysical == true);
                    if (scopeMatch && d.DataFlow == DataFlow.Render) unpluggedRenders++;
                    d.Dispose();
                    continue;
                }

                if (d.DataFlow == DataFlow.Render) activeRenders.Add((d, meta));
                else if (d.DataFlow == DataFlow.Capture) activeCaptures.Add((d, meta));
                else d.Dispose();
            }

            var chosenRenders = SelectPreferredScope(activeRenders, preferVirtual, strictScope);
            var chosenCaptures = SelectPreferredScope(activeCaptures, preferVirtual, strictScope);

            var renderState = chosenRenders.Count == 1 ? EndpointState.Unique
                : chosenRenders.Count > 1 ? EndpointState.Ambiguous
                : disabledRenders > 0 ? EndpointState.Disabled
                : EndpointState.Missing;
            var captureState = chosenCaptures.Count == 1 ? EndpointState.Unique
                : chosenCaptures.Count > 1 ? EndpointState.Ambiguous
                : disabledCaptures > 0 ? EndpointState.Disabled
                : EndpointState.Missing;

            int channels = 0, volumePercent = 0;
            uint channelMask = 0u;
            bool renderMuted = false, micMuted = false;
            bool volumeValid = false, micMuteValid = false;
            string deviceName = "", renderId = "", captureId = "";

            if (renderState == EndpointState.Unique)
            {
                var (d, meta) = chosenRenders[0];
                deviceName = meta.DisplayName;
                renderId = d.ID;
                if (!preferVirtual) cachedRenderId = renderId;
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
            else if (!preferVirtual)
            {
                cachedRenderId = null;
            }

            if (captureState == EndpointState.Unique)
            {
                var (d, meta) = chosenCaptures[0];
                if (string.IsNullOrEmpty(deviceName)) deviceName = meta.DisplayName;
                captureId = d.ID;
                if (!preferVirtual) cachedCaptureId = captureId;
                try
                {
                    micMuted = d.AudioEndpointVolume.Mute;
                    micMuteValid = true;
                }
                catch { }
            }
            else if (!preferVirtual)
            {
                cachedCaptureId = null;
            }

            var dualSenseRenderIds = new HashSet<string>(chosenRenders.Select(x => x.Dev.ID), StringComparer.OrdinalIgnoreCase);
            var dualSenseCaptureIds = new HashSet<string>(chosenCaptures.Select(x => x.Dev.ID), StringComparer.OrdinalIgnoreCase);

            bool defaultRenderHijacked = false;
            if (dualSenseRenderIds.Count > 0)
            {
                foreach (var role in new[] { Role.Multimedia, Role.Console })
                {
                    try
                    {
                        if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, role))
                        {
                            using var defRender = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role);
                            if (dualSenseRenderIds.Contains(defRender.ID))
                            {
                                defaultRenderHijacked = true;
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }

            bool defaultCaptureHijacked = false;
            if (dualSenseCaptureIds.Count > 0)
            {
                foreach (var role in new[] { Role.Multimedia, Role.Console, Role.Communications })
                {
                    try
                    {
                        if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, role))
                        {
                            using var defCapture = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                            if (dualSenseCaptureIds.Contains(defCapture.ID))
                            {
                                defaultCaptureHijacked = true;
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }

            bool hasRender = renderState == EndpointState.Unique;
            bool hasCapture = captureState == EndpointState.Unique;
            bool found = chosenRenders.Count > 0 || chosenCaptures.Count > 0 || disabledRenders > 0 || disabledCaptures > 0;
            bool quad = hasRender && IsQuadraphonic(channels, channelMask);
            return new AudioHealth(
                found, hasRender, hasCapture,
                channels, channelMask, quad,
                volumePercent, renderMuted, micMuted,
                defaultRenderHijacked, defaultCaptureHijacked,
                deviceName,
                renderState, captureState,
                volumeValid, micMuteValid, false,
                renderId, captureId,
                HasUnpluggedRender: unpluggedRenders > 0);
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastInspectErrLogTick) > 10000)
            {
                Interlocked.Exchange(ref lastInspectErrLogTick, now);
                Log.Write("音频检测异常：" + ex.GetType().Name + " " + ex.Message);
            }
            return Failed;
        }
        finally
        {
            foreach (var (d, _) in activeRenders) { try { d.Dispose(); } catch { } }
            foreach (var (d, _) in activeCaptures) { try { d.Dispose(); } catch { } }
        }
    }

    static (MMDevice? Device, EndpointState State, string? Error) FindUniqueCaptureEndpoint(bool allowCache = false, bool preferVirtual = false, bool strictScope = false)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (allowCache && !preferVirtual && !strictScope && cachedCaptureId is { Length: > 0 } id)
        {
            try
            {
                var fast = enumerator.GetDevice(id);
                if (fast != null && fast.State == DeviceState.Active && IsDualSense(fast))
                    return (fast, EndpointState.Unique, null);
                fast?.Dispose();
            }
            catch { }
            cachedCaptureId = null;
        }

        var found = new List<(MMDevice Dev, EndpointMeta Meta)>();
        int disabledCount = 0;
        try
        {
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active | DeviceState.Disabled))
            {
                EndpointMeta meta;
                DeviceState state;
                try { meta = ReadMeta(d); state = d.State; }
                catch { d.Dispose(); continue; }
                if (!meta.IsDualSense) { d.Dispose(); continue; }
                if (state == DeviceState.Disabled)
                {
                    if (!strictScope || (preferVirtual ? meta.IsPhysical == false : meta.IsPhysical == true))
                        disabledCount++;
                    d.Dispose();
                    continue;
                }
                found.Add((d, meta));
            }

            var scoped = SelectPreferredScope(found, preferVirtual, strictScope);
            if (scoped.Count > 1)
            {
                if (!preferVirtual) cachedCaptureId = null;
                return (null, EndpointState.Ambiguous, L.T("检测到多个 DualSense 麦克风，请只连接一只手柄。", "Multiple DualSense microphones detected. Connect only one controller."));
            }
            if (scoped.Count == 0)
            {
                if (!preferVirtual) cachedCaptureId = null;
                return disabledCount > 0
                    ? (null, EndpointState.Disabled, L.T("DualSense 麦克风已在 Windows 声音设置中被禁用。", "DualSense microphone is disabled in Windows Sound settings."))
                    : (null, EndpointState.Missing, L.T("未找到 DualSense USB 麦克风。", "DualSense USB microphone not found."));
            }

            var chosen = scoped[0].Dev;
            for (int i = 0; i < found.Count; i++)
                if (!ReferenceEquals(found[i].Dev, chosen)) found[i].Dev.Dispose();
            found.Clear();
            if (!preferVirtual) cachedCaptureId = chosen.ID;
            return (chosen, EndpointState.Unique, null);
        }
        finally
        {
            foreach (var (d, _) in found) { try { d.Dispose(); } catch { } }
        }
    }

    // Explicit user action on the DualSense USB microphone endpoint with cached direct lookup (~2 ms)
    // and one automatic cache-bypass retry if USB was replugged.
    public static (bool Ok, bool Muted, string Message) SetMicMuteExplicit(bool mute)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            MMDevice? mic = null;
            try
            {
                var (dev, _, err) = FindUniqueCaptureEndpoint(allowCache: pass == 0);
                mic = dev;
                if (mic == null) return (false, false, err ?? L.T("未找到手柄麦克风", "Controller mic not found"));
                var vol = mic.AudioEndpointVolume;
                vol.Mute = mute;
                bool actual = vol.Mute;
                if (actual != mute)
                    return (false, actual, L.T("系统未接受麦克风状态修改。", "Windows rejected the microphone mute change."));
                return (true, actual, actual ? L.T("手柄麦克风已静音", "Controller mic muted") : L.T("手柄麦克风已开启", "Controller mic unmuted"));
            }
            catch (Exception ex)
            {
                cachedCaptureId = null;
                if (pass == 1) return (false, false, L.T("无法修改麦克风状态：", "Failed to change mic state: ") + ex.Message);
            }
            finally
            {
                mic?.Dispose();
            }
        }
        return (false, false, L.T("无法修改麦克风状态。", "Failed to change mic state."));
    }

    // Single-shot physical Mute button toggle: reads current mute and flips it on the cached
    // DualSense capture endpoint in one COM hop (~2-5 ms instead of dual full endpoint scans).
    public static (bool Ok, bool Muted, EndpointState State, string Message) ToggleMicMuteFast()
    {
        for (int pass = 0; pass < 2; pass++)
        {
            MMDevice? mic = null;
            try
            {
                var (dev, state, err) = FindUniqueCaptureEndpoint(allowCache: pass == 0);
                mic = dev;
                if (mic == null) return (false, false, state, err ?? L.T("未找到手柄麦克风", "Controller mic not found"));
                var vol = mic.AudioEndpointVolume;
                bool target = !vol.Mute;
                vol.Mute = target;
                bool actual = vol.Mute;
                if (actual != target)
                    return (false, actual, EndpointState.Unique, L.T("系统未接受麦克风状态修改。", "Windows rejected the microphone mute change."));
                return (true, actual, EndpointState.Unique, actual ? L.T("手柄麦克风已静音", "Controller mic muted") : L.T("手柄麦克风已开启", "Controller mic unmuted"));
            }
            catch (Exception ex)
            {
                cachedCaptureId = null;
                if (pass == 1) return (false, false, EndpointState.Error, L.T("无法修改麦克风状态：", "Failed to change mic state: ") + ex.Message);
            }
            finally
            {
                mic?.Dispose();
            }
        }
        return (false, false, EndpointState.Error, L.T("无法修改麦克风状态。", "Failed to change mic state."));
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

    static (MMDevice? Device, string? Error) FindUniqueRenderEndpoint(bool allowCache = false, bool preferVirtual = false, bool strictScope = false)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (allowCache && !preferVirtual && !strictScope && cachedRenderId is { Length: > 0 } id)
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

        var found = new List<(MMDevice Dev, EndpointMeta Meta)>();
        int disabledCount = 0;
        try
        {
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active | DeviceState.Disabled))
            {
                EndpointMeta meta;
                DeviceState state;
                try { meta = ReadMeta(d); state = d.State; }
                catch { d.Dispose(); continue; }
                if (!meta.IsDualSense) { d.Dispose(); continue; }
                if (state == DeviceState.Disabled)
                {
                    if (!strictScope || (preferVirtual ? meta.IsPhysical == false : meta.IsPhysical == true))
                        disabledCount++;
                    d.Dispose();
                    continue;
                }
                found.Add((d, meta));
            }

            var scoped = SelectPreferredScope(found, preferVirtual, strictScope);
            if (scoped.Count > 1)
            {
                if (!preferVirtual) cachedRenderId = null;
                return (null, L.T("发现多个 DualSense 播放设备，请只连接一只手柄。", "Multiple DualSense playback devices detected. Connect only one controller."));
            }
            if (scoped.Count == 0)
            {
                if (!preferVirtual) cachedRenderId = null;
                if (disabledCount > 0)
                    return (null, L.T("DualSense 扬声器已在 Windows 声音设置中被禁用，请启用后重试。", "DualSense speaker is disabled in Windows Sound settings. Enable it and retry."));
                return strictScope && preferVirtual
                    ? (null, L.T("未找到虚拟 DualSense 播放设备，正在等待蓝牙声卡挂载。", "Virtual DualSense playback device not found; waiting for Bluetooth audio mount."))
                    : (null, L.T("未找到 DualSense 播放设备，请用 USB 连接并检查 Windows 音频设置。", "DualSense playback device not found. Connect via USB and check Windows Sound settings."));
            }

            var chosen = scoped[0].Dev;
            for (int i = 0; i < found.Count; i++)
                if (!ReferenceEquals(found[i].Dev, chosen)) found[i].Dev.Dispose();
            found.Clear();
            if (!preferVirtual && !strictScope) cachedRenderId = chosen.ID;
            return (chosen, null);
        }
        finally
        {
            foreach (var (d, _) in found) { try { d.Dispose(); } catch { } }
        }
    }

    internal static MMDevice? OpenPhysicalRenderEndpointForBridge(out int channels, out uint channelMask, out string? error)
    {
        channels = 0;
        channelMask = 0u;
        var (dev, err) = FindUniqueRenderEndpoint(allowCache: false, preferVirtual: false, strictScope: true);
        error = err;
        if (dev == null) return null;
        try
        {
            using var client = dev.AudioClient;
            var mix = client.MixFormat;
            channels = mix.Channels;
            channelMask = ReadChannelMask(mix);
            return dev;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            dev.Dispose();
            return null;
        }
    }

    // Persistently set the DualSense playback endpoint volume/unmute WITHOUT restoring on Dispose.
    // Used by BT composite init and BT Debug ("Audio 100%") so the change actually sticks!
    public static (bool Ok, string Message) SetRenderVolumePersistent(int percent, bool unmute = true, bool preferVirtual = true, bool strictScope = false)
    {
        MMDevice? speaker = null;
        try
        {
            (speaker, string? err) = FindUniqueRenderEndpoint(allowCache: false, preferVirtual: preferVirtual, strictScope: strictScope);
            if (speaker == null) return (false, err ?? L.T("未找到 DualSense 播放设备。", "DualSense playback device not found."));
            var vol = speaker.AudioEndpointVolume;
            if (unmute && vol.Mute) vol.Mute = false;
            vol.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
            int actual = Math.Clamp((int)Math.Round(vol.MasterVolumeLevelScalar * 100f), 0, 100);
            return (true, L.F("声卡已设为 {0}%", "Audio set to {0}%", actual));
        }
        catch (Exception ex)
        {
            return (false, L.T("设置声卡音量失败：", "Failed to set audio volume: ") + ex.Message);
        }
        finally
        {
            speaker?.Dispose();
        }
    }

    // Documented public CoreAudio IAudioEndpointVolume cap for 3.5mm headset insertion hearing safety.
    // Works identically on both Desktop and Microsoft Store builds without calling undocumented COM APIs.
    public static (bool Ok, bool Capped, int PreviousPercent, int FinalPercent, string Message) CapPhysicalRenderVolumeIfAbove(int maxPercent = SafeHeadphoneMaxPercent)
    {
        int cap = Math.Clamp(maxPercent, 0, 100);
        MMDevice? speaker = null;
        try
        {
            (speaker, string? err) = FindUniqueRenderEndpoint(allowCache: false, preferVirtual: false, strictScope: true);
            if (speaker == null) return (false, false, 0, 0, err ?? L.T("未找到 DualSense USB 播放设备。", "Physical DualSense playback device not found."));
            lock (physicalVolumeGate)
            {
                var vol = speaker.AudioEndpointVolume;
                int prev = Math.Clamp((int)Math.Round(vol.MasterVolumeLevelScalar * 100f), 0, 100);
                if (prev <= cap)
                    return (true, false, prev, prev, "");
                vol.MasterVolumeLevelScalar = cap / 100f;
                int actual = Math.Clamp((int)Math.Round(vol.MasterVolumeLevelScalar * 100f), 0, 100);
                if (actual > cap)
                    return (false, false, prev, actual, L.F("音量限幅未生效（当前 {0}%）", "Volume cap did not apply (currently {0}%)", actual));
                return (true, true, prev, actual, L.F("已自动限幅至 {0}%", "Capped to {0}%", actual));
            }
        }
        catch (Exception ex)
        {
            return (false, false, 0, 0, ex.Message);
        }
        finally
        {
            speaker?.Dispose();
        }
    }

    // Compute target volume for 1-click Wired Direct setup:
    // - Confirmed speaker only (false): OptimalDirectSpeakerPercent (80%) for crisp ch3/ch4 haptics & non-clipping internal speaker.
    // - 3.5mm headset plugged in (true) OR jack state unknown (null): cap >35% or 0% to SafeHeadphoneMaxPercent (35%), preserving quiet 1..35% levels.
    internal static int ComputeDirectSetupTargetVolume(int currentPercent, bool? headphonePlugged) =>
        headphonePlugged == false
            ? OptimalDirectSpeakerPercent
            : (currentPercent <= 0 || currentPercent > SafeHeadphoneMaxPercent ? SafeHeadphoneMaxPercent : currentPercent);

    public static (bool Ok, bool IsQuad, bool ChangedQuad, int FinalVolume, bool RestoredDefaults, string RenderId, string Message) ConfigurePhysicalDirectAudio(
        Func<bool?> getHeadphoneState,
        DefaultAudioSnapshot savedDefaults,
        long expectedDeviceGen = 0,
        Func<long>? getDeviceGen = null,
        string? physicalHidPath = null)
    {
        InvalidateCache();
        var before = Inspect(preferVirtual: false, strictScope: true);
        if (before.RenderState == EndpointState.Disabled)
            return (false, false, false, 0, false, "", L.T("DualSense 扬声器已在 Windows 声音设置中被禁用，请先启用。", "DualSense speaker is disabled in Windows Sound settings. Enable it first."));
        if (before.RenderState == EndpointState.Ambiguous)
            return (false, false, false, 0, false, "", L.T("检测到多个 DualSense 播放设备，请只连接一只手柄。", "Multiple DualSense playback devices detected. Connect only one controller."));
        if (before.RenderState != EndpointState.Unique || string.IsNullOrEmpty(before.RenderId))
            return (false, false, false, 0, false, "", L.T("未找到 DualSense USB 播放设备，请检查 USB 连接。", "Physical DualSense playback device not found. Check USB connection."));

        bool changedQuad = false;
        string quadErr = "";
        if (!before.Quadraphonic && !StoreEnv.IsStoreBuild && !StoreEnv.IsPackaged)
        {
            var (_, changed, qMsg) = TryEnsureQuadraphonicById(before.RenderId, allowSystemFormatChange: true);
            changedQuad = changed;
            if (!changed) quadErr = qMsg;
        }

        int finalVol = before.VolumeValid ? before.VolumePercent : SafeHeadphoneMaxPercent;
        bool? liveHp;
        MMDevice? speaker = null;
        try
        {
            // Enumerate endpoint OUTSIDE physicalVolumeGate so Engine's SetPhysicalHeadphoneSafetyState
            // is never blocked by COM enumeration latency.
            (speaker, string? findErr) = FindUniqueRenderEndpoint(allowCache: false, preferVirtual: false, strictScope: true);
            if (speaker == null)
                return (false, before.Quadraphonic, changedQuad, finalVol, false, before.RenderId, findErr ?? L.T("无法访问 DualSense 播放设备。", "Unable to access DualSense playback device."));
            if (!string.Equals(speaker.ID, before.RenderId, StringComparison.OrdinalIgnoreCase))
                return (false, before.Quadraphonic, changedQuad, finalVol, false, before.RenderId, L.T("手柄音频端点已切换，请重试。", "Controller audio endpoint changed; please retry."));

            lock (physicalVolumeGate)
            {
                if (expectedDeviceGen != 0 && getDeviceGen != null && getDeviceGen() != expectedDeviceGen)
                    return (false, before.Quadraphonic, changedQuad, finalVol, false, before.RenderId, L.T("手柄连接状态已变化，已取消音量写入。", "Controller connection changed; volume update canceled."));

                // Sample jack state inside the short physicalVolumeGate critical section
                // AFTER endpoint enumeration so SetPhysicalHeadphoneSafetyState cannot race mid-write.
                int safetyState = PhysicalHeadphoneSafetyState;
                bool? cbHp = getHeadphoneState();
                liveHp = (safetyState == 1 || cbHp == true) ? true
                    : (safetyState == 0 && cbHp == false) ? false
                    : (bool?)null;

                var vol = speaker.AudioEndpointVolume;
                int curPct = Math.Clamp((int)Math.Round(vol.MasterVolumeLevelScalar * 100f), 0, 100);
                int targetPct = ComputeDirectSetupTargetVolume(curPct, liveHp);
                // ALWAYS apply & verify the safe volume BEFORE unmuting so muted 100% headphones are never blasted!
                if (curPct != targetPct)
                    vol.MasterVolumeLevelScalar = targetPct / 100f;
                finalVol = Math.Clamp((int)Math.Round(vol.MasterVolumeLevelScalar * 100f), 0, 100);
                if (liveHp != false && finalVol > SafeHeadphoneMaxPercent)
                    return (false, before.Quadraphonic, changedQuad, finalVol, false, before.RenderId, L.F("未能确认安全耳机音量（当前 {0}%），已保持静音。", "Could not verify safe headset volume ({0}%); kept muted.", finalVol));
                if (vol.Mute) vol.Mute = false;
            }
        }
        catch (Exception ex)
        {
            return (false, before.Quadraphonic, changedQuad, finalVol, false, before.RenderId, L.T("调节音量失败：", "Failed to adjust volume: ") + ex.Message);
        }
        finally
        {
            speaker?.Dispose();
        }

        bool restoredDefaults = false;
        if (liveHp == false && !StoreEnv.IsStoreBuild && !StoreEnv.IsPackaged)
        {
            // Restore playback defaults ONLY (never touch user's microphone default during 4ch playback calibration).
            var playbackOnlySnap = new DefaultAudioSnapshot(
                savedDefaults.RenderConsole,
                savedDefaults.RenderMultimedia,
                savedDefaults.RenderCommunications,
                "", "", "");
            var (rr, _) = RestoreHijackedDefaults(
                playbackOnlySnap,
                virtualOnly: false,
                expectedRenderId: before.RenderId,
                expectedCaptureId: null);
            restoredDefaults = rr;
        }

        InvalidateCache();
        var after = Inspect(preferVirtual: false, strictScope: true);
        if (after.RenderState != EndpointState.Unique || !string.Equals(after.RenderId, before.RenderId, StringComparison.OrdinalIgnoreCase))
            return (false, false, changedQuad, finalVol, restoredDefaults, before.RenderId, L.T("手柄音频端点在配置过程中已变化，请重试。", "Controller audio endpoint changed during setup; please retry."));

        bool isQuad = after.Quadraphonic;
        if (after.VolumeValid)
            finalVol = after.VolumePercent;

        if (isQuad && !string.IsNullOrWhiteSpace(physicalHidPath))
            Reports.TryWriteUsbRestoreAudioHaptics(physicalHidPath, isBluetooth: false);

        string msg;
        if (isQuad)
        {
            msg = liveHp == true
                ? L.F("四声道已就绪 · 耳机安全音量 {0}%", "Quad 4ch ready · Headset safe {0}%", finalVol)
                : liveHp == null
                    ? L.F("四声道已就绪 · 保守安全音量 {0}%", "Quad 4ch ready · Safe volume {0}%", finalVol)
                    : restoredDefaults
                        ? L.F("四声道已就绪 · {0}% · 已还原系统默认声卡", "Quad 4ch ready · {0}% · Default playback restored", finalVol)
                        : L.F("四声道已就绪 · 音量 {0}%", "Quad 4ch ready · Volume {0}%", finalVol);
        }
        else if (StoreEnv.IsStoreBuild || StoreEnv.IsPackaged)
        {
            msg = L.F("音量已调至 {0}% · 请在声音设置中选「四声道」", "Volume set to {0}% · Select Quadraphonic in Sound settings", finalVol);
        }
        else
        {
            msg = string.IsNullOrEmpty(quadErr)
                ? L.F("音量已调至 {0}% · 请在声音设置中确认四声道", "Volume set to {0}% · Confirm Quadraphonic in Sound settings", finalVol)
                : L.F("自动切四声道未生效（{0}），请在声音设置手动选择", "Auto 4ch did not apply ({0}); select Quadraphonic in Sound settings", quadErr);
        }
        return (true, isQuad, changedQuad, finalVol, restoredDefaults, before.RenderId, msg);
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
                return new TimeoutException(L.T("触觉播放超时，请检查手柄音频设备。", "Haptics playback timed out; check the controller audio device."));
            }
            return done.Task.Result;
        }
        finally
        {
            output?.Dispose();
        }
    }

    public static string PlayQuadHapticsTest() => PlayQuadHapticsTest(null);

    public static string PlayQuadHapticsTest(string? physicalHidPath)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            MMDevice? speaker = null;
            try
            {
                (speaker, string? findError) = FindUniqueRenderEndpoint(allowCache: pass == 0);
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
                    return L.F("当前为 {0} 声道，无法驱动 3/4 声道原生触觉，请先配置为四声道。", "Currently {0}-channel. Configure Quadraphonic (4ch) to drive native ch3/4 haptics.", channels);

                var vol = speaker.AudioEndpointVolume;
                if (vol.Mute || vol.MasterVolumeLevelScalar <= 0f)
                    return L.T("手柄音频已静音或音量为零，请调高音量。", "Controller audio is muted or at 0%. Increase volume first.");

                // Clear any stale HID classic/V2 rumble latch left by another app/mode so ch3/ch4 voice-coil PCM is audible immediately.
                if (pass == 0 && !string.IsNullOrWhiteSpace(physicalHidPath))
                    Reports.TryWriteUsbRestoreAudioHaptics(physicalHidPath, isBluetooth: false);

                uint playMask = (mask == 0u || (mask & 0x33u) == 0x33u) ? 0x33u : 0x603u;
                var waveFormat = new QuadPcmWaveFormat(48000, 16, 4, playMask);
                using var memory = new MemoryStream(CachedQuadPulse48k, writable: false);
                using var stream = new RawSourceWaveStream(memory, waveFormat);
                var error = PlayWasapiLowLatency(speaker, stream, 1500);
                if (error != null)
                {
                    cachedRenderId = null;
                    if (pass == 0) continue;
                    return L.T("振动测试出错 · ", "Rumble test failed · ") + error.Message;
                }
                return L.T("已发送振动测试", "Rumble test sent");
            }
            catch (Exception ex)
            {
                cachedRenderId = null;
                if (pass == 1) return L.T("振动测试出错 · ", "Rumble test failed · ") + ex.Message;
            }
            finally
            {
                speaker?.Dispose();
            }
        }
        return L.T("振动测试未完成。", "Rumble test did not complete.");
    }

    internal static Guid? ParseContainerGuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return Guid.TryParse(raw.Trim(), out var parsed) && parsed != Guid.Empty ? parsed : null;
    }

    internal static string NormalizedModelLabel(string? instanceId, string? displayName)
    {
        if ((!string.IsNullOrEmpty(instanceId) && instanceId.Contains("PID_0DF2", StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(displayName) && displayName.Contains("Edge", StringComparison.OrdinalIgnoreCase)))
            return "DualSense Edge";
        return "DualSense";
    }

    internal static Guid? TryReadContainerGuidFromRegistry(string? devNodeId)
    {
        if (string.IsNullOrWhiteSpace(devNodeId)) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{devNodeId}");
            return ParseContainerGuid(key?.GetValue("ContainerID") as string);
        }
        catch { }
        return null;
    }

    static Guid? TryReadEndpointContainerGuid(string endpointId, string? devNodeId)
    {
        try
        {
            int dot = endpointId.LastIndexOf('.');
            if (dot > 0 && dot < endpointId.Length - 1)
            {
                string prefix = endpointId[..dot];
                string guid = endpointId[(dot + 1)..];
                string flow = prefix.StartsWith("{0.0.0.", StringComparison.Ordinal) ? "Render"
                    : prefix.StartsWith("{0.0.1.", StringComparison.Ordinal) ? "Capture"
                    : "";
                if (flow.Length > 0 && guid.StartsWith('{') && guid.EndsWith('}'))
                {
                    using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\{flow}\{guid}\Properties");
                    object? raw = key?.GetValue("{8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c},2");
                    if (raw is byte[] bytes && bytes.Length == 16)
                    {
                        var g = new Guid(bytes);
                        if (g != Guid.Empty) return g;
                    }
                    if (raw is string s && ParseContainerGuid(s) is Guid parsed)
                        return parsed;
                }
            }
        }
        catch { }
        return TryReadContainerGuidFromRegistry(devNodeId);
    }

    internal static AudioEndpointDiagnostic[] DescribeEndpointsForDiagnostics(Func<Guid?, string?> aliasFor, bool includeRawNames = false)
    {
        var list = new List<AudioEndpointDiagnostic>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active | DeviceState.Disabled))
            {
                try
                {
                    var meta = ReadMeta(d);
                    if (!meta.IsDualSense) continue;
                    int ch = 0;
                    uint mask = 0;
                    int vol = -1;
                    bool? muted = null;
                    if (d.State == DeviceState.Active)
                    {
                        try
                        {
                            using var client = d.AudioClient;
                            var mix = client.MixFormat;
                            ch = mix.Channels;
                            mask = ReadChannelMask(mix);
                        }
                        catch { }
                        try
                        {
                            var epv = d.AudioEndpointVolume;
                            vol = Math.Clamp((int)Math.Round(epv.MasterVolumeLevelScalar * 100f), 0, 100);
                            muted = epv.Mute;
                        }
                        catch { }
                    }
                    string model = NormalizedModelLabel(meta.InstanceId, meta.DisplayName);
                    string scopeLabel = meta.IsPhysical == false ? "Virtual" : meta.IsPhysical == true ? "Physical" : "Unknown";
                    list.Add(new AudioEndpointDiagnostic(
                        Flow: d.DataFlow.ToString(),
                        State: d.State.ToString(),
                        Model: model,
                        Name: includeRawNames ? meta.DisplayName : $"{model} ({scopeLabel})",
                        IsPhysical: meta.IsPhysical,
                        Channels: ch,
                        ChannelMask: mask != 0 ? $"0x{mask:X}" : "",
                        Quadraphonic: d.DataFlow == DataFlow.Render && IsQuadraphonic(ch, mask),
                        VolumePercent: vol,
                        Muted: muted,
                        ContainerAlias: aliasFor(TryReadEndpointContainerGuid(d.ID, meta.InstanceId))));
                }
                catch { }
                finally { try { d.Dispose(); } catch { } }
            }
        }
        catch { }
        return list.ToArray();
    }

    public static string PlaySpeakerChime() => PlaySpeakerChime(preferVirtual: false, strictScope: false);

    public static string PlaySpeakerChime(bool preferVirtual, bool strictScope = false)
    {
        MMDevice? speaker = null;
        try
        {
            string? findError;
            (speaker, findError) = FindUniqueRenderEndpoint(preferVirtual: preferVirtual, strictScope: strictScope);
            if (speaker == null) return findError!;

            var vol = speaker.AudioEndpointVolume;
            if (vol.Mute || vol.MasterVolumeLevelScalar <= 0f)
                return L.T("手柄音频已静音或音量为零。", "Controller audio is muted or at 0%.");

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
                return L.T("播放超时，请检查手柄音频设备。", "Playback timed out; check the controller audio device.");
            }
            var error = done.Task.Result;
            return error == null ? L.T("测试音已播放。", "Test chime played.") : L.T("播放出错 · ", "Playback error · ") + error.Message;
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
                    labels.Add(L.T("扬声器", "Speaker") + suffix);
                }
                else
                {
                    labels.Add(L.T("麦克风", "Mic"));
                }
            }
        }
        return string.Join(" · ", labels);
    }

    public void NoteManualMicOverride() => manualMicOverride = true;

    public void ClearManualMicOverride() => manualMicOverride = false;

    public void AdoptSavedRenderBaseline(int percent, bool clampOnly)
    {
        lock (physicalVolumeGate)
        {
            if (!renderOwned) return;
            float scalar = Math.Clamp(percent, 0, 100) / 100f;
            renderSavedVol = clampOnly ? Math.Min(renderSavedVol, scalar) : scalar;
        }
    }

    internal static float ComputeSafeReleaseRestoreScalar(float savedBaseline, bool headphoneSafetyActive) =>
        headphoneSafetyActive ? Math.Min(savedBaseline, SafeHeadphoneMaxPercent / 100f) : savedBaseline;

    internal float SavedRenderBaselineForTest => renderSavedVol;
    internal void SeedOwnedRenderBaselineForTest(float baseline) { renderOwned = true; renderSavedVol = baseline; }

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
                lock (physicalVolumeGate)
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
        var renders = new List<(MMDevice Dev, EndpointMeta Meta)>();
        var captures = new List<(MMDevice Dev, EndpointMeta Meta)>();
        int disabledRenders = 0, disabledCaptures = 0;
        MMDevice? chosenRender = null;
        MMDevice? chosenCapture = null;
        try
        {
            foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active | DeviceState.Disabled))
            {
                EndpointMeta meta;
                DeviceState state;
                try { meta = ReadMeta(d); state = d.State; }
                catch { d.Dispose(); continue; }
                if (!meta.IsDualSense) { d.Dispose(); continue; }

                if (state == DeviceState.Disabled)
                {
                    if (d.DataFlow == DataFlow.Render) disabledRenders++;
                    else if (d.DataFlow == DataFlow.Capture) disabledCaptures++;
                    d.Dispose();
                    continue;
                }

                if (d.DataFlow == DataFlow.Render) renders.Add((d, meta));
                else if (d.DataFlow == DataFlow.Capture) captures.Add((d, meta));
                else d.Dispose();
            }

            var scopedRenders = SelectPreferredScope(renders, preferVirtual: false);
            var scopedCaptures = SelectPreferredScope(captures, preferVirtual: false);

            if (needRender && scopedRenders.Count > 1)
                throw new IOException(L.T("检测到多个 DualSense 扬声器，请只连接一只手柄", "Multiple DualSense speakers detected. Connect only one controller."));
            if (needCapture && scopedCaptures.Count > 1)
                throw new IOException(L.T("检测到多个 DualSense 麦克风，请只连接一只手柄", "Multiple DualSense microphones detected. Connect only one controller."));
            if (needRender && scopedRenders.Count == 0 && !needCapture)
                throw new IOException(disabledRenders > 0
                    ? L.T("DualSense 扬声器已在 Windows 声音设置中被禁用", "DualSense speaker is disabled in Windows Sound settings")
                    : L.T("未找到 DualSense USB 音频设备", "DualSense USB audio device not found"));
            if (needCapture && scopedCaptures.Count == 0 && !needRender)
                throw new IOException(disabledCaptures > 0
                    ? L.T("DualSense 麦克风已在 Windows 声音设置中被禁用", "DualSense microphone is disabled in Windows Sound settings")
                    : L.T("未找到 DualSense USB 麦克风设备", "DualSense USB microphone not found"));
            if (needRender && needCapture && scopedRenders.Count == 0 && scopedCaptures.Count == 0)
                throw new IOException(disabledRenders > 0 || disabledCaptures > 0
                    ? L.T("DualSense 音频设备已在 Windows 声音设置中被禁用", "DualSense audio device is disabled in Windows Sound settings")
                    : L.T("未找到 DualSense USB 音频设备", "DualSense USB audio device not found"));

            if (needRender && scopedRenders.Count == 1)
            {
                chosenRender = scopedRenders[0].Dev;
                if (renderDevice == null || !string.Equals(renderId, chosenRender.ID, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseRender(restoreBaseline: true);
                    renderDevice = chosenRender;
                    renderId = chosenRender.ID;
                    chosenRender = null;
                }
            }
            if (needCapture && scopedCaptures.Count == 1)
            {
                chosenCapture = scopedCaptures[0].Dev;
                if (captureDevice == null || !string.Equals(captureId, chosenCapture.ID, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseCapture(restoreBaseline: true);
                    captureDevice = chosenCapture;
                    captureId = chosenCapture.ID;
                    chosenCapture = null;
                }
            }
        }
        finally
        {
            foreach (var (d, _) in renders)
                if (!ReferenceEquals(d, renderDevice)) { try { d.Dispose(); } catch { } }
            foreach (var (d, _) in captures)
                if (!ReferenceEquals(d, captureDevice)) { try { d.Dispose(); } catch { } }
            chosenRender?.Dispose();
            chosenCapture?.Dispose();
        }
    }

    void ReleaseRender(bool restoreBaseline = true)
    {
        lock (physicalVolumeGate)
        {
            if (renderDevice != null)
            {
                if (restoreBaseline && renderOwned)
                {
                    try
                    {
                        var vol = renderDevice.AudioEndpointVolume;
                        if (Math.Abs(vol.MasterVolumeLevelScalar - renderLastWritten) < 0.005f)
                            vol.MasterVolumeLevelScalar = ComputeSafeReleaseRestoreScalar(renderSavedVol, IsPhysicalHeadphoneSafetyActive);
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
