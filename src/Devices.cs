using System;
using System.Buffers.Binary;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using HidSharp;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;

namespace DualFusion;

static class Reports
{
    public static uint Crc(byte prefix,ReadOnlySpan<byte> bytes)
    {
        uint c=uint.MaxValue;
        void Add(byte b){
            c^=b;
            for(int i=0;i<8;i++) c=(c>>1)^((c&1)==1?0xedb88320u:0u);
        }
        Add(prefix);
        foreach(byte b in bytes)Add(b);
        return ~c;
    }
    public static int WriteTo(Span<byte> data,bool bt,int seq,Profile p,int motors,bool light,bool triggers,bool vibration,bool micLed=false,bool micMuted=false,bool useVibrationV2=false,bool legacyHalfAmplitude=false,bool lightbarSetupOut=false)
    {
        int len=bt?78:48;
        data[..len].Clear();
        data[0]=(byte)(bt?0x31:2);
        if(bt){data[1]=(byte)(seq<<4);data[2]=0x10;}
        var b=data.Slice(bt?3:1,len-(bt?3:1));
        if(vibration){
            int mRight = (motors&255)*p.Rumble/100;
            int mLeft = ((motors>>8)&255)*p.Rumble/100;
            if (useVibrationV2)
            {
                // Per Linux hid-playstation.c & SDL3 SDL_hidapi_ps5.c (DualSense FW >= 2.21 & DualSense Edge):
                // HAPTICS_SELECT (0x02) + COMPATIBLE_VIBRATION2 (valid_flag2 0x04) with full linear amplitude.
                b[0] |= 0x02;
                b[38] |= 0x04;
                b[2] = (byte)mRight;
                b[3] = (byte)mLeft;
            }
            else
            {
                b[0] |= 0x03;
                if (legacyHalfAmplitude) { mRight >>= 1; mLeft >>= 1; }
                b[2] = (byte)mRight;
                b[3] = (byte)mLeft;
            }
        }
        if(triggers){
            b[0]|=12;
            if(p.Adaptive is {Enabled:true} pair){
                pair.Right.Encode(b.Slice(10,11));
                pair.Left.Encode(b.Slice(21,11));
            }else{
                b[10]=b[21]=(byte)(p.Resistance==0?5:1);
                b[11]=b[22]=48;
                b[12]=b[23]=(byte)(p.Resistance*60);
            }
        }
        if(micLed){
            b[1]|=1;
            b[8]=(byte)(micMuted?1:0);
        }
        if(lightbarSetupOut){
            // Per hid-playstation.c dualsense_reset_leds: release firmware BT startup lightbar animation (LIGHT_OUT = 0x02).
            b[38]|=0x02;
            b[41]=0x02;
        }
        if(light){
            if(p.Light==0){
                b[1]|=8;
                b[38]|=0x02;
                b[41]=0x02;
            }
            else {
                b[1]|=4;
                (int r,int g,int blue)=p.Light switch {1=>(26,110,255),2=>(8,190,130),3=>(152,55,235),4=>(255,65,12),_=>(0,0,0)};
                b[44]=(byte)r;b[45]=(byte)g;b[46]=(byte)blue;
            }
        }
        if(bt)BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(74,4),Crc(0xa2,data[..74]));
        return len;
    }

    public static byte[] Make(bool bt,int seq,Profile p,int motors,bool light,bool triggers,bool vibration,bool micLed=false,bool micMuted=false,bool useVibrationV2=false,bool legacyHalfAmplitude=false,bool lightbarSetupOut=false)
    {
        byte[] data=new byte[bt?78:48];
        WriteTo(data,bt,seq,p,motors,light,triggers,vibration,micLed,micMuted,useVibrationV2,legacyHalfAmplitude,lightbarSetupOut);
        return data;
    }

    public static byte[] MakeLightbarInit(bool bt, int seq) =>
        Make(bt, seq, new Profile(), 0, light: false, triggers: false, vibration: false, lightbarSetupOut: true);

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path,uint access,uint share,nint attr,uint mode,uint flags,nint template);

    public static byte[] MakeMicLed(bool bt,int seq,bool muted) =>
        Make(bt,seq,new Profile(),0,light:false,triggers:false,vibration:false,micLed:true,micMuted:muted);

    // DualSense actuator ownership helpers (verified against Sony firmware / DS5_Bridge controller_output_rumble_state.cpp):
    // - Classic rumble emulation is selected by valid_flag0 bit 1 (0x02 HAPTICS_SELECT) or valid_flag2 bit 3 (0x08 USE_RUMBLE_NOT_HAPTICS2).
    // - Explicit audio/voice-coil haptics restore is valid_flag0 bit 0 (0x01 COMPATIBLE_VIBRATION) with BOTH classic selectors (0x02 / f2&0x08) clear,
    //   taking precedence over the improved-emulation capability bit f2&0x04 (matches DS5_Bridge & ds5_membrane_sink.c FD/04 snapshot).
    // - Classic/enhanced rumble command is any packet with a classic selector (0x02 / f2&0x08) OR enhanced-only f2&0x04 without explicit restore bit 0.
    public static bool HasClassicRumbleSelector(ReadOnlySpan<byte> body47) =>
        body47.Length > 0 && ((body47[0] & 0x02) != 0 || (body47.Length > 38 && (body47[38] & 0x08) != 0));

    public static bool IsAudioHapticsRestore(ReadOnlySpan<byte> body47) =>
        body47.Length > 0 && (body47[0] & 0x01) != 0 && !HasClassicRumbleSelector(body47);

    public static bool IsClassicRumbleCommand(ReadOnlySpan<byte> body47) =>
        body47.Length > 0 && (HasClassicRumbleSelector(body47) || (!IsAudioHapticsRestore(body47) && body47.Length > 38 && (body47[38] & 0x04) != 0));

    // M3a: Prepare a 47-byte common state body from a game's USB 0x02 output report for BT passthrough.
    // Preserves native adaptive triggers, RGB lightbar, and player LEDs while keeping BT audio/haptics/trigger power intact.
    public static void PreparePassthroughBody47(
        Span<byte> dst47,
        ReadOnlySpan<byte> usbBody47,
        int rumblePct,
        bool voiceCoilActive = false,
        bool preserveMic = false,
        bool overrideTriggers = false,
        bool overrideLight = false,
        bool suppressGameRumble = false,
        bool suppressGameMicLed = false,
        bool allowMotorStop = false)
    {
        dst47.Clear();
        int copyLen = Math.Min(47, usbBody47.Length);
        usbBody47[..copyLen].CopyTo(dst47);
        bool isClassicRumble = IsClassicRumbleCommand(dst47);
        bool isRestore = IsAudioHapticsRestore(dst47);
        if (isClassicRumble)
        {
            if (suppressGameRumble)
            {
                dst47[0] = (byte)(dst47[0] & ~0x03);
                dst47[38] = (byte)(dst47[38] & ~0x0C);
                dst47[2] = 0;
                dst47[3] = 0;
            }
            else
            {
                int scale = Math.Clamp(rumblePct, 0, 100);
                dst47[2] = (byte)(dst47[2] * scale / 100);
                dst47[3] = (byte)(dst47[3] * scale / 100);
                // Strip idle zero-motor classic/enhanced rumble selector frames during active voice-coil haptics
                // so firmware never switches out of HD voice-coil mode on an idle zero packet.
                if (voiceCoilActive && !allowMotorStop && dst47[2] == 0 && dst47[3] == 0)
                {
                    dst47[0] = (byte)(dst47[0] & ~0x03);
                    dst47[38] = (byte)(dst47[38] & ~0x0C);
                }
            }
        }
        else if (isRestore)
        {
            // Explicit audio-haptics ownership restore (f0 bit 0 = 1, classic selectors 0x02 / f2&0x0C = 0, e.g. ZZZ f0=0x0D):
            // ALWAYS preserve bit 0 with zero motor bytes so DualSense firmware hands actuator control back to voice-coil PCM!
            dst47[2] = 0;
            dst47[3] = 0;
        }
        if (overrideTriggers)
            dst47[0] = (byte)(dst47[0] & ~0x0C);
        if (overrideLight)
        {
            dst47[1] = (byte)(dst47[1] & ~0x0C);
            dst47[38] = (byte)(dst47[38] & ~0x03);
        }
        if (suppressGameMicLed)
            dst47[1] = (byte)(dst47[1] & ~0x01);
        // In BT composite audio mode, DualFusion owns BT audio routing & DAC volume; don't let USB 0x02 reset BT audio flags.
        // Only force motor_power_reduction=0 when the packet still has active flags (never resurrect a fully-stripped packet).
        if (voiceCoilActive)
        {
            dst47[0] = (byte)(dst47[0] & ~0xF0);
            if (dst47[0] != 0 || dst47[1] != 0 || dst47[38] != 0)
            {
                dst47[1] |= 0x40;
                dst47[36] = 0x00;
            }
        }
        // When BT wireless mic duplex is active & unmuted, never let a game's power_save_control mute the mic DSP.
        if (preserveMic && (dst47[1] & 0x02) != 0)
            dst47[9] = (byte)(dst47[9] & ~0x10);
    }

    // Prepare a 47-byte common state body from a game's USB 0x02 HID output report for wired USB (or non-composite)
    // virtual DS5/DSE passthrough. Preserves native adaptive triggers, RGB lightbar, player LEDs, and audio control
    // while honoring user Rumble scaling, explicit manual trigger/lightbar overrides, and DualFusion's mute LED state.
    public static bool TryPrepareUsbPassthroughBody47(
        Span<byte> dst47,
        ReadOnlySpan<byte> usbBody47,
        int rumblePct,
        bool overrideTriggers = false,
        bool overrideLight = false,
        bool suppressGameRumble = false,
        bool suppressGameMicLed = false,
        bool voiceCoilActive = false,
        bool allowMotorStop = false)
    {
        dst47.Clear();
        if (usbBody47.Length < 4) return false;
        int copyLen = Math.Min(47, usbBody47.Length);
        usbBody47[..copyLen].CopyTo(dst47);

        bool hasClassicRumble = (dst47[0] & 0x03) != 0;
        bool hasEnhancedRumble = (dst47[38] & 0x04) != 0;
        if (hasClassicRumble || hasEnhancedRumble)
        {
            if (suppressGameRumble)
            {
                dst47[0] = (byte)(dst47[0] & ~0x03);
                dst47[38] = (byte)(dst47[38] & ~0x04);
                dst47[2] = 0;
                dst47[3] = 0;
            }
            else
            {
                int scale = Math.Clamp(rumblePct, 0, 100);
                dst47[2] = (byte)(dst47[2] * scale / 100);
                dst47[3] = (byte)(dst47[3] * scale / 100);
                if (voiceCoilActive && !allowMotorStop && dst47[2] == 0 && dst47[3] == 0)
                {
                    dst47[0] = (byte)(dst47[0] & ~0x03);
                    dst47[38] = (byte)(dst47[38] & ~0x04);
                }
            }
        }
        if (overrideTriggers)
            dst47[0] = (byte)(dst47[0] & ~0x0C);
        if (overrideLight)
        {
            dst47[1] = (byte)(dst47[1] & ~0x0C);
            dst47[38] = (byte)(dst47[38] & ~0x03);
        }
        if (suppressGameMicLed)
            dst47[1] = (byte)(dst47[1] & ~0x01);

        return dst47[0] != 0 || dst47[1] != 0 || dst47[38] != 0;
    }

    // Restores physical USB DualSense / DualSense Edge out of legacy/enhanced rumble latch
    // (valid_flag0 bits 0..1 = 0, valid_flag2 bit 2 = 0) and resets motor power reduction to 0x00
    // so native 4-channel USB audio haptics & speaker work immediately.
    public static byte[] MakeUsbRestoreAudioHaptics()
    {
        var data = new byte[48];
        data[0] = 0x02;
        data[1] = 0x00;  // valid_flag0: clear COMPATIBLE_VIBRATION (0x01) & UseRumbleNotHaptics (0x02)
        data[2] = 0x40;  // valid_flag1: motor_power_reduction valid
        data[37] = 0x00; // body[36] = 0x00 -> 100% voice-coil & trigger power
        data[39] = 0x00; // body[38] (valid_flag2): clear COMPATIBLE_VIBRATION2 (0x04)
        return data;
    }

    public static int WriteUsbState02(Span<byte> dst48, ReadOnlySpan<byte> body47)
    {
        dst48[..48].Clear();
        dst48[0] = 0x02;
        int copyLen = Math.Min(47, body47.Length);
        body47[..copyLen].CopyTo(dst48.Slice(1, 47));
        return 48;
    }

    public static byte[] MakeUsbState02(ReadOnlySpan<byte> body47)
    {
        var data = new byte[48];
        WriteUsbState02(data, body47);
        return data;
    }

    public static int WriteBtState31(Span<byte> dst78, int seq, ReadOnlySpan<byte> body47)
    {
        dst78[..78].Clear();
        dst78[0] = 0x31;
        dst78[1] = (byte)((seq & 0x0F) << 4);
        dst78[2] = 0x10;
        int copyLen = Math.Min(47, body47.Length);
        body47[..copyLen].CopyTo(dst78.Slice(3, 47));
        BinaryPrimitives.WriteUInt32LittleEndian(dst78.Slice(74, 4), Crc(0xa2, dst78[..74]));
        return 78;
    }

    public static byte[] MakeBtState31(int seq, ReadOnlySpan<byte> body47)
    {
        var data = new byte[78];
        WriteBtState31(data, seq, body47);
        return data;
    }

    // M3a: Full 47-byte USB 0x02 game output passthrough -> 78-byte Bluetooth 0x31 report.
    public static byte[] MakePassthrough(int seq, ReadOnlySpan<byte> usbBody47, int rumblePct, bool preserveMic = false)
    {
        Span<byte> body47 = stackalloc byte[47];
        PreparePassthroughBody47(body47, usbBody47, rumblePct, voiceCoilActive: false, preserveMic: preserveMic);
        return MakeBtState31(seq, body47);
    }

    // M3b/M3c: Fill 47-byte Bluetooth DSP voice-coil & audio routing activation body.
    // Sets valid_flag0 bit 0 (0x01 COMPATIBLE_VIBRATION) with classic selectors (0x02 / valid_flag2 0x0C) CLEAR and motors=(0,0),
    // which explicitly restores voice-coil HD haptics ownership on DualSense firmware (verified in DS5_Bridge & ds5_membrane_sink.c),
    // while setting audio volume/routing flags (0xF0) and power-save / motor-power-reduction / preamp flags in valid_flag1.
    public static void FillBtVoiceCoilInitBody(Span<byte> b, BtAudioRoute route, int speakerVolPct, bool micMuted, int micVolPct = 100)
    {
        b.Clear();
        // valid_flag0: 0x01 (explicit HD audio-haptics ownership restore, bit 1 HAPTICS_SELECT=0!) | 0xF0 (audio vol & routing)
        b[0] = 0x01 | 0x10 | 0x20 | 0x40 | 0x80;
        // valid_flag1: mic_led (0x01) | power_save_control (0x02) | motor_power_reduction (0x40) | audio_control2 (0x80)
        b[1] = 0x01 | 0x02 | 0x40 | 0x80;
        int vol = speakerVolPct < 0 ? 85 : Math.Clamp(speakerVolPct, 0, 100);
        b[4] = route == BtAudioRoute.Headphone ? (byte)(vol * 0x7F / 100) : (byte)0;
        // DualSense internal speaker responds cleanly in 0x3D..0x64
        b[5] = route == BtAudioRoute.Speaker && vol > 0 ? (byte)(0x3D + (0x64 - 0x3D) * vol / 100) : (byte)0;
        int mVol = micMuted ? 0 : Math.Clamp(micVolPct, 0, 100);
        b[6] = mVol > 0 ? (byte)Math.Clamp((int)Math.Round(mVol * 0x40 / 100.0), 1, 0x40) : (byte)0;
        // audio_control: bits 4..5 output path (0x30 speaker / 0x00 3.5mm), bit 3 noise cancel (0x08),
        // bit 0 force internal mic (0x01) in speaker mode or 0x00 (auto TRRS/internal) in 3.5mm mode.
        b[7] = route == BtAudioRoute.Speaker ? (byte)0x39 : (byte)0x08;
        b[8] = (byte)(micMuted ? 1 : 0); // mute_button_led
        b[9] = micMuted ? (byte)0x10 : (byte)0x00; // power_save_control: clear bit 4 (0x10) so mic DSP stays awake
        b[36] = 0x00;                    // motor_power_reduction: 0 = 100% full voice-coil & adaptive trigger amplitude
        b[37] = 0x02;                    // audio_control2: speaker preamp +6 dB
        // Leave valid_flag2 (b[38]) = 0x00 (bit 1 is LIGHTBAR_SETUP_CONTROL_ENABLE and must not clobber lightbar_setup/LIGHT_OUT).
    }

    public static byte[] MakeBtVoiceCoilInit(int seq, BtAudioRoute route, int speakerVolPct, bool micMuted, int micVolPct = 100)
    {
        Span<byte> b = stackalloc byte[47];
        FillBtVoiceCoilInitBody(b, route, speakerVolPct, micMuted, micVolPct);
        return MakeBtState31(seq, b);
    }

    public static readonly TriggerPair LoadTestTriggers = new(true,
        new TriggerSetting(TriggerStyle.Constant, 10, 50),
        new TriggerSetting(TriggerStyle.Constant, 10, 50));

    static bool TryWriteOverlappedBounded(string normPath, byte[] pkt, int timeoutMs = 150)
    {
        const uint FileFlagOverlapped = 0x40000000u;
        var handle = CreateFileW(normPath, 0x40000000u, 3u, 0, 3u, FileFlagOverlapped, 0);
        if (handle.IsInvalid) { handle.Dispose(); return false; }
        var fs = new FileStream(handle, FileAccess.Write, pkt.Length, isAsync: true);
        var cts = new System.Threading.CancellationTokenSource(timeoutMs);
        var writeTask = fs.WriteAsync(pkt.AsMemory(), cts.Token).AsTask();
        bool done;
        try { done = writeTask.Wait(timeoutMs); }
        catch { done = false; }
        if (done && writeTask.IsCompletedSuccessfully)
        {
            try { fs.Dispose(); } catch { }
            try { cts.Dispose(); } catch { }
            return true;
        }
        // Hard deadline exceeded or faulted: move cancellation & handle teardown off the caller thread
        // so a wedged HID driver can never block Direct-mode / Engine callers during cleanup.
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { cts.Cancel(); } catch { }
            try { fs.Dispose(); } catch { }
            _ = writeTask.ContinueWith(_ => { try { cts.Dispose(); } catch { } }, System.Threading.Tasks.TaskScheduler.Default);
        });
        return false;
    }

    // Parses DualSense Feature Report 0x20 (64 bytes): update_version at LE uint16 offset 44..45 (per hid-playstation.c & SDL3).
    // On Bluetooth, verifies the trailing 4-byte feature CRC32 (seed 0xA3 per hid-playstation.c:79,844).
    internal static ushort ParseFirmwareUpdateVersion20(ReadOnlySpan<byte> buf, bool isBluetooth = false)
    {
        if (buf.Length < 64 || buf[0] != 0x20) return 0;
        if (isBluetooth && BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(60, 4)) != Crc(0xa3, buf[..60]))
            return 0;
        return BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(44, 2));
    }

    // Per Linux hid-playstation.c: DS_FEATURE_VERSION(2, 21) = (2 << 8) | 21 = 0x0215 (DualSense Edge always supports V2).
    internal const ushort VibrationV2MinVersion = 0x0215;

    internal static bool ResolveUseVibrationV2(bool isEdge, bool isBluetooth, ushort updateVersion) =>
        isEdge || (updateVersion == 0 && isBluetooth) || updateVersion >= VibrationV2MinVersion;

    static byte[] PadUsbReportIfNeeded(byte[] pkt, int targetLen)
    {
        if (targetLen <= pkt.Length) return pkt;
        var padded = new byte[targetLen];
        Buffer.BlockCopy(pkt, 0, padded, 0, pkt.Length);
        return padded;
    }

    public static bool TryWriteTriggerLoad(string? devicePath, bool active, bool isBluetooth = false)
    {
        if (isBluetooth) return false;
        try
        {
            string norm = NormalizeDevicePath(devicePath);
            if (norm.Length == 0) return false;
            bool isEdge = norm.Contains("pid_0df2", StringComparison.OrdinalIgnoreCase);
            var prof = new Profile { Mode = OutputMode.XInput, Adaptive = active ? LoadTestTriggers : null, Resistance = 0 };
            var pkt = PadUsbReportIfNeeded(Make(false, 0, prof, 0, light: false, triggers: true, vibration: false), isEdge ? 64 : 48);
            return TryWriteOverlappedBounded(norm, pkt, timeoutMs: 150);
        }
        catch { return false; }
    }

    // Direct zero-enumeration USB mic LED write (<1 ms) when the physical HID path is already known.
    // Bluetooth DualSense has no USB microphone endpoint, so BT is skipped intentionally.
    public static bool TryWriteMicLed(string? devicePath,bool muted,bool isBluetooth=false)
    {
        if(isBluetooth)return false;
        try
        {
            string norm=NormalizeDevicePath(devicePath);
            if(norm.Length>0)
            {
                // Fast path: write USB report 0x02 directly without SetupDi HID enumeration (padded to 64B for DualSense Edge).
                bool isEdge = norm.Contains("pid_0df2", StringComparison.OrdinalIgnoreCase);
                var pkt=PadUsbReportIfNeeded(MakeMicLed(false,0,muted), isEdge ? 64 : 48);
                if(TryWriteOverlappedBounded(norm,pkt,timeoutMs:150)) return true;
            }
            HidDevice? target=null;
            foreach(var d in DeviceList.Local.GetHidDevices(0x054c))
            {
                if(d.ProductID is not (0x0ce6 or 0x0df2))continue;
                int len;
                try{len=d.GetMaxInputReportLength();}catch{continue;}
                if(len!=64)continue; // USB DualSense only
                if(!IsPhysical(d.DevicePath))continue;
                if(norm.Length==0 || NormalizeDevicePath(d.DevicePath).Equals(norm,StringComparison.OrdinalIgnoreCase))
                {
                    target=d;
                    break;
                }
            }
            if(target==null)return false;
            using var s=target.Open();
            s.WriteTimeout=120;
            var fallbackPkt=PadUsbReportIfNeeded(MakeMicLed(false,0,muted), target.ProductID == 0x0df2 ? 64 : 48);
            s.Write(fallbackPkt,0,fallbackPkt.Length);
            return true;
        }
        catch{return false;}
    }
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]
    static extern int CM_Locate_DevNodeW(out uint node,string id,int flags);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Get_Parent(out uint parent,uint node,int flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]
    static extern int CM_Get_Device_IDW(uint node,System.Text.StringBuilder id,int length,int flags);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Disable_DevNode(uint node,uint flags);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Enable_DevNode(uint node,uint flags);
    [DllImport("cfgmgr32.dll")]
    static extern int CM_Reenumerate_DevNode(uint node,uint flags);

    public static bool IsDevicePresent(string path){
        var parts=path.Split('#');
        if(parts.Length<4)return false;
        return CM_Locate_DevNodeW(out _,@"HID\"+parts[1]+@"\"+parts[2],0)==0;
    }

    internal const int CrRemoveVetoed = 0x17;
    internal const int CycleVetoRetryDelayMs = 120;

    internal static int DisableDevNodeWithVetoRetry(
        Func<int> disableOnce,
        Action<int> sleep,
        out int attempts,
        int maxVetoRetries = 1,
        int retryDelayMs = CycleVetoRetryDelayMs)
    {
        attempts = 1;
        int cr = disableOnce();
        int retries = 0;
        while (cr == CrRemoveVetoed && retries < maxVetoRetries)
        {
            retries++;
            sleep(retryDelayMs);
            attempts++;
            cr = disableOnce();
        }
        return cr;
    }

    // Cycles ONLY the single HID collection devnode (e.g. HID\VID_054C&PID_0CE6&MI_03\...)
    // without touching the USB composite parent or MI_00/01/02 audio/mic endpoints.
    // Severing pre-existing handles (such as Steam's persistent DualSense handle opened in Direct mode)
    // ensures HidHide cloaking takes effect immediately without replugging USB or restarting Steam.
    public static bool CycleHidDevice(string instanceId){
        if(!VirtualSense.Elevated || string.IsNullOrWhiteSpace(instanceId))return false;
        try{
            if(CM_Locate_DevNodeW(out uint node,instanceId,0)!=0)return false;
            int crDis=DisableDevNodeWithVetoRetry(() =>
            {
                if(CM_Locate_DevNodeW(out uint curNode,instanceId,0)!=0)return -1;
                node=curNode;
                return CM_Disable_DevNode(node,0);
            }, System.Threading.Thread.Sleep, out int disAttempts);
            if(crDis<0)return false;
            if(crDis!=0){
                string retryNote = disAttempts > 1 ? $", retries={disAttempts - 1}" : "";
                Log.Write($"HID 节点热重载跳过 (disable CR=0x{crDis:X}{retryNote}) {instanceId}");
                return false;
            }
            System.Threading.Thread.Sleep(90);
            int crEn=CM_Enable_DevNode(node,0);
            if(crEn!=0){
                System.Threading.Thread.Sleep(120);
                crEn=CM_Enable_DevNode(node,0);
            }
            if(crEn==0){
                // Wait briefly for Windows PnP to recreate the HID interface path.
                for(int i=0;i<15;i++){
                    System.Threading.Thread.Sleep(25);
                    if(CM_Locate_DevNodeW(out _,instanceId,0)==0)break;
                }
                Log.Write(disAttempts > 1
                    ? "HID 节点已热重载（重试后断开已有占用） "+instanceId
                    : "HID 节点已热重载（断开已有占用） "+instanceId);
                return true;
            }
            Log.Write($"HID 节点重新启用失败 (enable CR=0x{crEn:X}) {instanceId}");
            return false;
        }catch(Exception ex){
            Log.Write("HID 节点热重载异常："+ex.Message);
            return false;
        }
    }
    public static bool IsVirtualBusId(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;
        var key = deviceId.ToUpperInvariant();
        return key.StartsWith(@"ROOT\")
            || key.Contains("HIDMAESTRO")
            || key.Contains("VIGEM")
            || key.Contains("VIRTUALPAD")
            || key.Contains("USBIP")
            || key.Contains("ALKAID");
    }

    // Follow a devnode's parent chain to distinguish:
    //   true  = confirmed physical hardware root (PCI\ or ACPI\ bus, no virtual ancestor)
    //   false = confirmed virtual bus (ROOT\, HIDMAESTRO, VIGEM, USBIP, etc.)
    //   null  = unknown / devnode lookup failed (never misclassify unresolved physical devices as virtual!)
    public static bool? TryClassifyInstanceId(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;
        string self = instanceId.Trim().ToUpperInvariant();
        if (IsVirtualBusId(self)) return false;
        if (CM_Locate_DevNodeW(out var node, instanceId.Trim(), 0) != 0) return null;
        var id = new System.Text.StringBuilder(512);
        bool sawBus = self.StartsWith(@"USB\") || self.StartsWith(@"BTHENUM\") || self.StartsWith(@"BTHLEDEVICE\");
        bool sawHardwareRoot = false;
        for (int i = 0; i < 16 && CM_Get_Parent(out var parent, node, 0) == 0; i++)
        {
            node = parent;
            if (CM_Get_Device_IDW(node, id, id.Capacity, 0) != 0) return null;
            string key = id.ToString().ToUpperInvariant();
            if (IsVirtualBusId(key)) return false;
            if (key.StartsWith(@"USB\") || key.StartsWith(@"BTHENUM\") || key.StartsWith(@"BTHLEDEVICE\")) sawBus = true;
            if (key.StartsWith(@"PCI\") || key.StartsWith(@"ACPI\")) { sawHardwareRoot = true; break; }
        }
        return sawBus && sawHardwareRoot ? true : null;
    }

    public static bool IsPhysicalInstanceId(string instanceId) => TryClassifyInstanceId(instanceId) == true;

    public static bool IsPhysical(string path){
        var parts=path.Split('#');
        if(parts.Length<4)return false;
        return IsPhysicalInstanceId(@"HID\"+parts[1]+@"\"+parts[2]);
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey {public Guid Format;public uint Key;}
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]
    static extern int CM_Get_DevNode_PropertyW(uint node,ref PropertyKey key,out uint type,byte[] bytes,ref uint size,uint flags);
    public static bool FilterAttached(string id){
        var key=new PropertyKey{Format=new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"),Key=14};
        var data=new byte[8192];
        uint size=(uint)data.Length;
        return CM_Locate_DevNodeW(out var node,id,0)==0 &&
            CM_Get_DevNode_PropertyW(node,ref key,out _,data,ref size,0)==0 &&
            System.Text.Encoding.Unicode.GetString(data,0,(int)size).Split('\0').Contains(@"\Driver\HidHide",StringComparer.OrdinalIgnoreCase);
    }
    public static HidDevice Find() => DeviceList.Local.GetHidDevices(0x054c)
        .Where(d=>d.ProductID is 0x0ce6 or 0x0df2 && d.GetMaxInputReportLength()>=64 && IsPhysical(d.DevicePath))
        .OrderBy(d=>d.GetMaxInputReportLength()).FirstOrDefault() ?? throw new IOException(L.T("等待 DualSense 接入","Waiting for DualSense"));
    public readonly record struct ProbedDevice(string Model, bool Connected, bool Bluetooth, string Path);

    public static string NormalizeDevicePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string p = path.Trim();
        if (p.StartsWith(@"\??\", StringComparison.Ordinal)) p = @"\\?\" + p[4..];
        return p;
    }

    public static bool HasPhysicalUsb()
    {
        try
        {
            foreach (var d in DeviceList.Local.GetHidDevices(0x054c))
            {
                if (d.ProductID is not (0x0ce6 or 0x0df2)) continue;
                int len;
                try { len = d.GetMaxInputReportLength(); } catch { continue; }
                if (len == 64 && IsPhysical(d.DevicePath)) return true;
            }
        }
        catch { }
        return false;
    }

    public static ProbedDevice ProbePhysical(string? preferredPath = null)
    {
        try
        {
            string pref = NormalizeDevicePath(preferredPath);
            HidDevice? best = null;
            int bestLen = int.MaxValue;
            bool bestIsPreferred = false;
            foreach (var d in DeviceList.Local.GetHidDevices(0x054c))
            {
                if (d.ProductID is not (0x0ce6 or 0x0df2)) continue;
                int len;
                try { len = d.GetMaxInputReportLength(); } catch { continue; }
                if (len < 64) continue;
                if (!IsPhysical(d.DevicePath)) continue;
                string norm = NormalizeDevicePath(d.DevicePath);
                bool isPref = pref.Length > 0 && norm.Equals(pref, StringComparison.OrdinalIgnoreCase);
                // Wired USB (64B) ALWAYS preempts Bluetooth (>64B) so plugging in a cable switches immediately.
                if (isPref && len == 64)
                    return new(d.ProductID == 0x0df2 ? "DualSense Edge" : "DualSense", true, false, norm);
                if (len < bestLen || (len == bestLen && isPref && !bestIsPreferred))
                {
                    best = d;
                    bestLen = len;
                    bestIsPreferred = isPref;
                }
            }
            if (best == null) return new("", false, false, "");
            return new(best.ProductID == 0x0df2 ? "DualSense Edge" : "DualSense", true, bestLen > 64, NormalizeDevicePath(best.DevicePath));
        }
        catch
        {
            return new("", false, false, "");
        }
    }
    internal static bool TryRunBounded(Action work, int timeoutMs)
    {
        var t = System.Threading.Tasks.Task.Run(() => { try { work(); } catch { } });
        try { return t.Wait(timeoutMs); }
        catch { return false; }
    }

    public static HidStream Open(HidDevice d,bool enhanced=false)
    {
        var s=d.Open();
        s.ReadTimeout=450;s.WriteTimeout=120;
        if(enhanced && d.GetMaxInputReportLength()>64){
            byte[] calibration=new byte[41]; calibration[0]=5;
            if(!TryRunBounded(() => s.GetFeature(calibration), 400))
                Log.Write("蓝牙运动传感器初始化 (GetFeature 0x05) 超时，将继续以当前模式运行");
        }
        return s;
    }
}

sealed class WriteBusyException() : TimeoutException(L.T("手柄写入繁忙超时","Controller write busy timeout"));

sealed class InputStream : IDisposable
{
    readonly HidStream? shared;
    readonly FileStream? exclusive;
    readonly object readGate = new();
    readonly object writeGate = new();
    internal enum BtStreamWriteResult { Queued, PoolFull, FallbackSync, Failed }
    const int BtAsyncPoolSlots = 4;
    const long BtAsyncSlotStuckMs = 250;
    readonly string devicePath;
    volatile FileStream? btAsyncStream;
    bool btAsyncInitAttempted;
    readonly System.Threading.Tasks.Task?[] btAsyncSlots = new System.Threading.Tasks.Task?[BtAsyncPoolSlots];
    readonly long[] btAsyncSubmitTicks = new long[BtAsyncPoolSlots];
    byte[][]? btAsyncBufs;
    System.Threading.CancellationTokenSource? btAsyncCts = new();
    bool btAsyncCancelling;
    long btAsyncCancelSinceTick;
    System.Threading.Tasks.Task? btRetiringDrain;
    long btRetiringSinceTick;
    volatile System.Threading.Tasks.Task? btRetiringStreamClose;
    volatile bool hasPendingBtUnwind;
    volatile bool btWriteTransportFaulted;
    const long BtWriteTerminalStuckMs = 1500;
    internal const int DisposeRetiringHandleWaitMs = 250;
    int disposedFlag;
    bool readActive;
    bool readDisposed;
    internal const int WriteGateTimeoutMs = 250;
    public bool Locked=>exclusive!=null;
    public bool IsDisposed => System.Threading.Volatile.Read(ref disposedFlag) != 0;
    public bool IsBtWriteTransportFaulted
    {
        get
        {
            if (btWriteTransportFaulted) return true;
            if (!isBtTransport || !hasPendingBtUnwind || IsDisposed) return false;
            return CheckBtTerminalStuckNonBlocking();
        }
    }
    public bool IsBtAsyncPoolActive => !IsDisposed && !btWriteTransportFaulted && (btAsyncStream != null || (isBtTransport && exclusive != null));
    public int MaxOutputReportLength { get; }
    public ImuCalibration Calibration { get; private set; } = ImuCalibration.Identity;
    public ushort FirmwareUpdateVersion { get; private set; }
    public bool UseVibrationV2 { get; private set; }
    public bool UseLegacyHalfRumble => !UseVibrationV2 && FirmwareUpdateVersion > 0 && FirmwareUpdateVersion < Reports.VibrationV2MinVersion;
    readonly bool isBtTransport;
    internal InputStream(FileStream exclusiveStream, bool isBt = false, int maxOutputReportLength = 64)
    {
        devicePath = "";
        exclusive = exclusiveStream;
        isBtTransport = isBt;
        MaxOutputReportLength = maxOutputReportLength;
    }
    public InputStream(HidDevice device,bool request,bool enhanced){
        devicePath = device.DevicePath;
        int maxOut = 0;
        try { maxOut = device.GetMaxOutputReportLength(); } catch { }
        MaxOutputReportLength = maxOut;
        bool isBt = false;
        try { isBt = device.GetMaxInputReportLength() > 64; } catch { }
        isBtTransport = isBt;
        bool isEdge = device.ProductID == 0x0df2;
        if(request){
            try{
                exclusive=new FileStream(device.DevicePath,FileMode.Open,FileAccess.ReadWrite,FileShare.None,0,FileOptions.Asynchronous);
                if(enhanced) InitializeDeviceFeatures(isBt, isEdge);
                else UseVibrationV2 = Reports.ResolveUseVibrationV2(isEdge, isBt, 0);
                return;
            }catch(Exception e) when(e is IOException or UnauthorizedAccessException){
                exclusive?.Dispose();exclusive=null;
            }
        }
        shared=Reports.Open(device,enhanced: false);
        if(enhanced) InitializeDeviceFeatures(isBt, isEdge);
        else UseVibrationV2 = Reports.ResolveUseVibrationV2(isEdge, isBt, 0);
    }
    [DllImport("hid.dll")] static extern bool HidD_GetFeature(Microsoft.Win32.SafeHandles.SafeFileHandle handle,[In,Out]byte[] buffer,int length);
    bool TryGetFeature(byte[] buf, int timeoutMs = 400)
    {
        bool ok = false;
        if (exclusive != null)
            Reports.TryRunBounded(() => { ok = HidD_GetFeature(exclusive.SafeFileHandle, buf, buf.Length); }, timeoutMs);
        else if (shared != null)
            Reports.TryRunBounded(() => { shared.GetFeature(buf); ok = true; }, timeoutMs);
        return ok;
    }
    void InitializeDeviceFeatures(bool isBt, bool isEdge)
    {
        // Feature Report 0x05: activates BT 0x31 enhanced input AND supplies factory 6-axis gyro/accel calibration (USB & BT).
        EnableMotion();
        // Feature Report 0x20: supplies DualSense update_version (LE uint16 at bytes 44..45) for FW >= 0x0215 V2 rumble selection.
        var fwBuf = new byte[64];
        fwBuf[0] = 0x20;
        if (TryGetFeature(fwBuf, 400))
            FirmwareUpdateVersion = Reports.ParseFirmwareUpdateVersion20(fwBuf, isBluetooth: isBt);
        UseVibrationV2 = Reports.ResolveUseVibrationV2(isEdge, isBt, FirmwareUpdateVersion);
    }
    public void EnableMotion(){
        var buf=new byte[41];buf[0]=5;
        if(TryGetFeature(buf, 400))
        {
            var cal = ImuCalibration.ParseFeature05(buf, isBluetooth: isBtTransport);
            if (cal.Valid) Calibration = cal;
        }
    }
    internal bool TryGetFeature09(byte[] buf20)
    {
        if (IsDisposed || buf20.Length < 20) return false;
        buf20[0] = 0x09;
        return TryGetFeature(buf20, 400);
    }
    System.Threading.CancellationTokenSource? readTimeout = new();
    System.Threading.CancellationTokenSource? writeTimeout = new();
    System.Threading.Tasks.Task<int>? pendingExclusiveRead;
    System.Threading.Tasks.Task? pendingExclusiveWrite;
    long pendingExclusiveWriteTick;

    internal static void ObserveTask(System.Threading.Tasks.Task? task)
    {
        if (task == null) return;
        if (task.IsCompleted)
        {
            if (task.IsFaulted) _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(
            static t => { _ = t.Exception; },
            System.Threading.CancellationToken.None,
            System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted | System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
            System.Threading.Tasks.TaskScheduler.Default);
    }

    internal static void ObserveAndDisposeCts(System.Threading.Tasks.Task? task, System.Threading.CancellationTokenSource? cts)
    {
        if (task == null || task.IsCompleted)
        {
            if (task is { IsFaulted: true }) _ = task.Exception;
            if (cts != null) { try { cts.Dispose(); } catch { } }
            return;
        }
        _ = task.ContinueWith(
            static (t, state) =>
            {
                if (t.IsFaulted) _ = t.Exception;
                if (state is System.Threading.CancellationTokenSource c)
                {
                    try { c.Dispose(); } catch { }
                }
            },
            cts,
            System.Threading.CancellationToken.None,
            System.Threading.Tasks.TaskContinuationOptions.None,
            System.Threading.Tasks.TaskScheduler.Default);
    }

    internal static System.Threading.Tasks.Task? CombineRetiringDrain(System.Threading.Tasks.Task? existing, System.Threading.Tasks.Task? added)
    {
        if (existing != null && existing.IsCompleted)
        {
            if (existing.IsFaulted) _ = existing.Exception;
            existing = null;
        }
        if (added != null && added.IsCompleted)
        {
            if (added.IsFaulted) _ = added.Exception;
            added = null;
        }
        if (existing == null) return added;
        if (added == null) return existing;
        return System.Threading.Tasks.Task.WhenAll(existing, added);
    }

    public int Read(byte[] data,int wait=450){
        if (IsDisposed) throw new ObjectDisposedException(nameof(InputStream));
        if(shared!=null){
            if(shared.ReadTimeout!=wait)shared.ReadTimeout=wait;
            return shared.Read(data,0,data.Length);
        }
        // Never overlap a second ReadAsync while an earlier timed-out exclusive read is still stuck in the kernel;
        // wait up to min(wait, 50ms) so callers never hot-spin when Raw Input registration fails.
        System.Threading.Tasks.Task<int>? prevPending;
        lock (readGate)
        {
            if (readDisposed || IsDisposed) throw new ObjectDisposedException(nameof(InputStream));
            prevPending = pendingExclusiveRead;
        }
        if (prevPending != null)
        {
            if (!prevPending.IsCompleted)
            {
                try { prevPending.Wait(Math.Clamp(wait, 10, 50)); } catch { }
            }
            if (!prevPending.IsCompleted)
                throw new TimeoutException(L.T("手柄读取超时","Controller read timed out"));
            // Discard stale bytes from the previously timed-out read and issue a fresh read below.
            if (prevPending.IsFaulted) _ = prevPending.Exception;
            lock (readGate)
            {
                if (ReferenceEquals(pendingExclusiveRead, prevPending))
                    pendingExclusiveRead = null;
            }
        }
        System.Threading.CancellationTokenSource localCts;
        bool ownsSharedReadCts;
        lock (readGate)
        {
            if (readDisposed || IsDisposed) throw new ObjectDisposedException(nameof(InputStream));
            if (readActive || pendingExclusiveRead is { IsCompleted: false })
                throw new TimeoutException(L.T("手柄读取超时","Controller read timed out"));
            if (pendingExclusiveRead != null)
            {
                if (pendingExclusiveRead.IsFaulted) _ = pendingExclusiveRead.Exception;
                pendingExclusiveRead = null;
            }
            localCts = readTimeout ?? (readTimeout = new());
            readActive = true;
            ownsSharedReadCts = true;
        }
        var opBuf = new byte[data.Length];
        System.Threading.Tasks.Task<int>? readTask = null;
        bool detached = false;
        try
        {
            localCts.CancelAfter(wait);
            readTask = exclusive!.ReadAsync(opBuf, 0, opBuf.Length, localCts.Token);
            bool completed;
            try { completed = readTask.Wait(wait + 30); }
            catch (AggregateException ae) when (ae.InnerException is OperationCanceledException)
            {
                if (IsDisposed) throw new ObjectDisposedException(nameof(InputStream));
                throw new TimeoutException(L.T("手柄读取超时","Controller read timed out"));
            }
            catch (AggregateException ae) when (ae.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerException).Throw();
                return 0;
            }
            if (!completed)
            {
                detached = true;
                try { localCts.Cancel(); } catch { }
                lock (readGate)
                {
                    if (ownsSharedReadCts)
                    {
                        readActive = false;
                        if (readDisposed)
                        {
                            if (ReferenceEquals(readTimeout, localCts))
                                readTimeout = null;
                        }
                        else
                        {
                            ObserveTask(pendingExclusiveRead);
                            pendingExclusiveRead = readTask;
                            readTimeout = new();
                        }
                    }
                    else if (!readDisposed)
                    {
                        ObserveTask(pendingExclusiveRead);
                        pendingExclusiveRead = readTask;
                    }
                }
                ObserveAndDisposeCts(readTask, localCts);
                if (IsDisposed) throw new ObjectDisposedException(nameof(InputStream));
                throw new TimeoutException(L.T("手柄读取超时","Controller read timed out"));
            }
            int got = readTask.Result;
            if (got > 0) Buffer.BlockCopy(opBuf, 0, data, 0, Math.Min(got, data.Length));
            return got;
        }
        finally
        {
            if (!detached)
            {
                bool shouldDisposeLocal = !ownsSharedReadCts;
                if (ownsSharedReadCts)
                {
                    lock (readGate)
                    {
                        readActive = false;
                        if (readDisposed || IsDisposed)
                        {
                            if (ReferenceEquals(readTimeout, localCts))
                                readTimeout = null;
                            shouldDisposeLocal = true;
                        }
                        else if (!localCts.TryReset())
                        {
                            readTimeout = new();
                            shouldDisposeLocal = true;
                        }
                    }
                }
                if (shouldDisposeLocal)
                    ObserveAndDisposeCts(readTask, localCts);
            }
        }
    }
    internal static bool RunUnderBoundedGate(object gate, int timeoutMs, Func<bool> isDisposed, Action action)
    {
        if (isDisposed()) throw new ObjectDisposedException(nameof(InputStream));
        bool entered = System.Threading.Monitor.TryEnter(gate, timeoutMs);
        if (!entered) return false;
        try
        {
            if (isDisposed()) throw new ObjectDisposedException(nameof(InputStream));
            action();
            return true;
        }
        finally
        {
            System.Threading.Monitor.Exit(gate);
        }
    }

    // DualSense Edge USB HID descriptor requires 64-byte output report 0x02 (1 ID + 63 payload) vs 48 bytes for standard DualSense.
    // Pad USB 0x02 writes to MaxOutputReportLength (when 48 < maxOutLen <= 64) without altering BT 0x31/0x32/0x36 lengths.
    internal static int EffectiveWriteLength(byte reportId, int count, int maxOutLen) =>
        reportId == 0x02 && count < maxOutLen && maxOutLen <= 64 ? maxOutLen : count;

    // Must be called while holding writeGate. Cancels wedged overlapped IRPs WITHOUT forgetting them:
    // - On exclusive handles: cancels btAsyncCts and keeps unfinished slots in btAsyncSlots (marking btAsyncCancelling=true
    //   and detaching btAsyncBufs) until every IRP actually completes, so we NEVER exceed 4 concurrent IRPs or overtake writes.
    // - On shared handles: cancels & closes the dedicated async handle off-thread and tracks btRetiringDrain so no new
    //   streaming write or sync write can overtake unfinished IRPs on the retiring handle.
    void CancelStuckBtAsyncPoolLocked()
    {
        var oldCts = btAsyncCts;
        btAsyncBufs = null;
        try { oldCts?.Cancel(); } catch { }
        if (exclusive != null)
        {
            if (!btAsyncCancelling)
            {
                btAsyncCancelling = true;
                btAsyncCancelSinceTick = Environment.TickCount64;
            }
            UpdateHasPendingBtUnwindLocked();
            return;
        }
        var oldStream = btAsyncStream;
        var pending = new System.Collections.Generic.List<System.Threading.Tasks.Task>(BtAsyncPoolSlots);
        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            var t = btAsyncSlots[i];
            btAsyncSlots[i] = null;
            btAsyncSubmitTicks[i] = 0;
            if (t != null && !t.IsCompleted) pending.Add(t);
            else if (t != null && t.IsFaulted) _ = t.Exception;
        }
        btAsyncStream = null;
        btAsyncInitAttempted = false;
        btAsyncCts = IsDisposed ? null : new();
        var newPendingDrain = pending.Count > 0 ? System.Threading.Tasks.Task.WhenAll(pending) : null;
        var previousDrain = btRetiringDrain;
        bool hadActivePrevious = previousDrain != null && !previousDrain.IsCompleted;
        btRetiringDrain = CombineRetiringDrain(previousDrain, newPendingDrain);
        if (btRetiringDrain == null)
            btRetiringSinceTick = 0;
        else if (!hadActivePrevious || btRetiringSinceTick == 0)
            btRetiringSinceTick = Environment.TickCount64;
        if (oldStream != null && !ReferenceEquals(oldStream, exclusive))
        {
            var closeTask = System.Threading.Tasks.Task.Run(() =>
            {
                try { oldStream.Dispose(); } catch { }
            });
            btRetiringStreamClose = CombineRetiringDrain(btRetiringStreamClose, closeTask);
        }
        ObserveAndDisposeCts(newPendingDrain, oldCts);
        UpdateHasPendingBtUnwindLocked();
    }

    void UpdateHasPendingBtUnwindLocked()
    {
        hasPendingBtUnwind = btRetiringDrain != null || btAsyncCancelling || pendingExclusiveWrite != null;
    }

    // Allows Engine's 1500ms terminal BT circuit breaker to trip promptly even while BluetoothPacer
    // is in streaming backoff cooldown and not actively submitting writes.
    bool CheckBtTerminalStuckNonBlocking()
    {
        if (!System.Threading.Monitor.TryEnter(writeGate, 0))
            return btWriteTransportFaulted;
        try
        {
            if (btWriteTransportFaulted) return true;
            long nowTick = Environment.TickCount64;
            if (btRetiringDrain != null)
            {
                if (btRetiringDrain.IsCompleted)
                {
                    if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
                    btRetiringDrain = null;
                    btRetiringSinceTick = 0;
                }
                else if (btRetiringSinceTick != 0 && nowTick - btRetiringSinceTick >= BtWriteTerminalStuckMs)
                {
                    btWriteTransportFaulted = true;
                }
            }
            if (!btWriteTransportFaulted && btAsyncCancelling)
            {
                bool anyPending = false;
                for (int i = 0; i < BtAsyncPoolSlots; i++)
                {
                    var st = btAsyncSlots[i];
                    if (st == null) continue;
                    if (st.IsCompleted)
                    {
                        btAsyncSlots[i] = null;
                        btAsyncSubmitTicks[i] = 0;
                        if (st.IsFaulted) _ = st.Exception;
                    }
                    else
                    {
                        anyPending = true;
                    }
                }
                if (!anyPending)
                    CompleteExclusiveCancelIfDrainedLocked();
                else if (btAsyncCancelSinceTick != 0 && nowTick - btAsyncCancelSinceTick >= BtWriteTerminalStuckMs)
                    btWriteTransportFaulted = true;
            }
            if (!btWriteTransportFaulted && pendingExclusiveWrite != null)
            {
                if (pendingExclusiveWrite.IsCompleted)
                {
                    if (pendingExclusiveWrite.IsFaulted) _ = pendingExclusiveWrite.Exception;
                    pendingExclusiveWrite = null;
                    pendingExclusiveWriteTick = 0;
                }
                else if (pendingExclusiveWriteTick != 0 && nowTick - pendingExclusiveWriteTick >= BtWriteTerminalStuckMs)
                {
                    btWriteTransportFaulted = true;
                }
            }
            UpdateHasPendingBtUnwindLocked();
            return btWriteTransportFaulted;
        }
        finally
        {
            System.Threading.Monitor.Exit(writeGate);
        }
    }

    internal static bool WaitBoundedHandleClose(System.Threading.Tasks.Task? closeTask, int timeoutMs)
    {
        if (closeTask == null) return true;
        if (!closeTask.IsCompleted && timeoutMs > 0)
        {
            try { closeTask.Wait(timeoutMs); } catch { }
        }
        ObserveTask(closeTask);
        return closeTask.IsCompleted;
    }

    internal void TrackRetiringStreamCloseForTesting(System.Threading.Tasks.Task closeTask)
    {
        lock (writeGate)
        {
            btRetiringStreamClose = CombineRetiringDrain(btRetiringStreamClose, closeTask);
        }
    }

    // Must be called while holding writeGate. If an exclusive pool cancellation has finished unwinding all slots,
    // swaps in a fresh CancellationTokenSource and disposes the old one.
    void CompleteExclusiveCancelIfDrainedLocked()
    {
        if (!btAsyncCancelling) return;
        for (int i = 0; i < BtAsyncPoolSlots; i++)
            if (btAsyncSlots[i] != null) return;
        var doneCts = btAsyncCts;
        btAsyncCts = IsDisposed ? null : new();
        btAsyncCancelling = false;
        btAsyncCancelSinceTick = 0;
        UpdateHasPendingBtUnwindLocked();
        try { doneCts?.Dispose(); } catch { }
    }

    // Must be called while holding writeGate. Drains any in-flight overlapped streaming slots (and any retiring shared drain)
    // before a synchronous state/Reset write so control/motor-stop commands execute in strict FIFO order.
    bool DrainBtAsyncSlotsLocked(int budgetMs)
    {
        long deadline = Environment.TickCount64 + budgetMs;
        if (btRetiringDrain != null)
        {
            if (!btRetiringDrain.IsCompleted)
            {
                int rem = (int)Math.Max(0, deadline - Environment.TickCount64);
                if (rem > 0) { try { btRetiringDrain.Wait(rem); } catch { } }
            }
            if (!btRetiringDrain.IsCompleted)
            {
                if (btRetiringSinceTick != 0 && Environment.TickCount64 - btRetiringSinceTick >= BtWriteTerminalStuckMs)
                    btWriteTransportFaulted = true;
                return false;
            }
            if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
            btRetiringDrain = null;
            btRetiringSinceTick = 0;
            UpdateHasPendingBtUnwindLocked();
        }
        bool hasPending = false;
        bool anyStuck = false;
        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            var st = btAsyncSlots[i];
            if (st == null) continue;
            if (!st.IsCompleted)
            {
                int rem = (int)Math.Max(0, deadline - Environment.TickCount64);
                if (rem > 0) { try { st.Wait(rem); } catch { } }
            }
            if (!st.IsCompleted)
            {
                hasPending = true;
                if (btAsyncSubmitTicks[i] != 0 && Environment.TickCount64 - btAsyncSubmitTicks[i] >= BtAsyncSlotStuckMs)
                    anyStuck = true;
                continue;
            }
            btAsyncSlots[i] = null;
            btAsyncSubmitTicks[i] = 0;
            if (st.IsFaulted) _ = st.Exception;
        }
        if (!hasPending)
        {
            CompleteExclusiveCancelIfDrainedLocked();
            return true;
        }
        // Cancel stuck slots (or shared drain timeout) and wait up to 40ms for CancelIoEx unwind so Reset/state succeeds cleanly.
        if (anyStuck || exclusive == null)
        {
            CancelStuckBtAsyncPoolLocked();
            long cancelDeadline = Environment.TickCount64 + 40;
            if (btRetiringDrain != null)
            {
                int rem = (int)Math.Max(0, cancelDeadline - Environment.TickCount64);
                if (rem > 0) { try { btRetiringDrain.Wait(rem); } catch { } }
                if (!btRetiringDrain.IsCompleted)
            {
                if (btRetiringSinceTick != 0 && Environment.TickCount64 - btRetiringSinceTick >= BtWriteTerminalStuckMs)
                    btWriteTransportFaulted = true;
                return false;
            }
                if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
                btRetiringDrain = null;
                btRetiringSinceTick = 0;
                UpdateHasPendingBtUnwindLocked();
                return true;
            }
            bool allDone = true;
            for (int i = 0; i < BtAsyncPoolSlots; i++)
            {
                var st = btAsyncSlots[i];
                if (st == null) continue;
                if (!st.IsCompleted)
                {
                    int rem = (int)Math.Max(0, cancelDeadline - Environment.TickCount64);
                    if (rem > 0) { try { st.Wait(rem); } catch { } }
                }
                if (st.IsCompleted)
                {
                    btAsyncSlots[i] = null;
                    btAsyncSubmitTicks[i] = 0;
                    if (st.IsFaulted) _ = st.Exception;
                }
                else
                {
                    allDone = false;
                }
            }
            if (allDone)
            {
                CompleteExclusiveCancelIfDrainedLocked();
                return true;
            }
        }
        if (isBtTransport && btAsyncCancelling && btAsyncCancelSinceTick != 0 &&
            Environment.TickCount64 - btAsyncCancelSinceTick >= BtWriteTerminalStuckMs)
            btWriteTransportFaulted = true;
        return false;
    }

    // Non-blocking 4-slot overlapped HID write pool for stateless 93.75 Hz Bluetooth audio/haptics streaming (0x36/0x32).
    // State-bearing writes (hasState=true, LIGHT_OUT, Reset) use synchronous Write() for confirmed delivery & strict FIFO ordering.
    internal BtStreamWriteResult TrySubmitBtStreamingWrite(byte[] data, int count, out string? error)
    {
        error = null;
        if (!isBtTransport || count <= 0) return BtStreamWriteResult.FallbackSync;
        if (IsDisposed) { error = "InputStream disposed"; return BtStreamWriteResult.Failed; }
        if (!System.Threading.Monitor.TryEnter(writeGate, 5))
            return BtStreamWriteResult.PoolFull;
        try
        {
            if (IsDisposed) { error = "InputStream disposed"; return BtStreamWriteResult.Failed; }
            long nowTick = Environment.TickCount64;

            // Never submit over a retiring shared handle whose cancelled IRPs have not yet unwound.
            if (btRetiringDrain != null)
            {
                if (!btRetiringDrain.IsCompleted)
                {
                    long stuckMs = btRetiringSinceTick != 0 ? nowTick - btRetiringSinceTick : 0;
                    if (stuckMs >= BtWriteTerminalStuckMs)
                    {
                        btWriteTransportFaulted = true;
                        error = $"Retiring BT async handle permanently wedged >={BtWriteTerminalStuckMs}ms";
                        return BtStreamWriteResult.Failed;
                    }
                    if (stuckMs >= BtAsyncSlotStuckMs)
                    {
                        error = $"Retiring BT async write handle stuck >={BtAsyncSlotStuckMs}ms";
                        return BtStreamWriteResult.Failed;
                    }
                    return BtStreamWriteResult.PoolFull;
                }
                if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
                btRetiringDrain = null;
                btRetiringSinceTick = 0;
                UpdateHasPendingBtUnwindLocked();
            }

            if (!btAsyncInitAttempted && exclusive == null && shared != null)
            {
                btAsyncInitAttempted = true;
                FileStream? opened = null;
                try
                {
                    opened = new FileStream(devicePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0, FileOptions.Asynchronous);
                    if (IsDisposed)
                    {
                        try { opened.Dispose(); } catch { }
                        error = "InputStream disposed";
                        return BtStreamWriteResult.Failed;
                    }
                    btAsyncStream = opened;
                }
                catch
                {
                    try { opened?.Dispose(); } catch { }
                    btAsyncStream = null;
                }
            }
            var targetStream = exclusive ?? btAsyncStream;
            if (targetStream == null) return BtStreamWriteResult.FallbackSync;

            // If exclusive synchronous write had a pending timed-out task, reap it (or signal terminal fault past 1500ms).
            if (exclusive != null && pendingExclusiveWrite != null)
            {
                if (!pendingExclusiveWrite.IsCompleted)
                {
                    long stuckMs = pendingExclusiveWriteTick != 0 ? nowTick - pendingExclusiveWriteTick : 0;
                    if (stuckMs >= BtWriteTerminalStuckMs)
                    {
                        btWriteTransportFaulted = true;
                        error = $"Previous exclusive write permanently wedged >={BtWriteTerminalStuckMs}ms";
                        return BtStreamWriteResult.Failed;
                    }
                    if (stuckMs >= BtAsyncSlotStuckMs)
                    {
                        error = $"Previous exclusive write stuck >={BtAsyncSlotStuckMs}ms";
                        return BtStreamWriteResult.Failed;
                    }
                    return BtStreamWriteResult.PoolFull;
                }
                var prev = pendingExclusiveWrite;
                pendingExclusiveWrite = null;
                pendingExclusiveWriteTick = 0;
                UpdateHasPendingBtUnwindLocked();
                if (prev.IsFaulted || prev.IsCanceled)
                {
                    error = (prev.Exception?.InnerException ?? prev.Exception)?.Message ?? "Previous exclusive write failed/canceled";
                    return BtStreamWriteResult.Failed;
                }
            }

            // Reap completed overlapped slots, surfacing both faults and unexpected cancellations.
            string? slotError = null;
            int freeSlot = -1;
            long oldestPendingTick = long.MaxValue;
            for (int i = 0; i < BtAsyncPoolSlots; i++)
            {
                var t = btAsyncSlots[i];
                if (t == null)
                {
                    if (freeSlot < 0) freeSlot = i;
                    continue;
                }
                if (t.IsCompleted)
                {
                    btAsyncSlots[i] = null;
                    btAsyncSubmitTicks[i] = 0;
                    if (t.IsFaulted)
                    {
                        var ex = t.Exception;
                        if (slotError == null)
                            slotError = (ex?.InnerException ?? ex)?.Message ?? "BT async write faulted";
                    }
                    else if (t.IsCanceled && !IsDisposed && !btAsyncCancelling && slotError == null)
                        slotError = "BT async write canceled";
                    if (freeSlot < 0) freeSlot = i;
                }
                else if (btAsyncSubmitTicks[i] < oldestPendingTick)
                {
                    oldestPendingTick = btAsyncSubmitTicks[i];
                }
            }
            CompleteExclusiveCancelIfDrainedLocked();
            if (btAsyncCancelling)
            {
                long cancelElapsed = btAsyncCancelSinceTick != 0 ? nowTick - btAsyncCancelSinceTick : 0;
                if (cancelElapsed >= BtWriteTerminalStuckMs)
                {
                    btWriteTransportFaulted = true;
                    error = $"BT exclusive async cancellation permanently wedged >={BtWriteTerminalStuckMs}ms";
                    return BtStreamWriteResult.Failed;
                }
                if (oldestPendingTick != long.MaxValue && nowTick - oldestPendingTick >= BtAsyncSlotStuckMs)
                {
                    error = $"BT exclusive async cancellation still pending >={BtAsyncSlotStuckMs}ms";
                    return BtStreamWriteResult.Failed;
                }
                return BtStreamWriteResult.PoolFull;
            }
            if (slotError != null)
            {
                error = slotError;
                return BtStreamWriteResult.Failed;
            }
            if (oldestPendingTick != long.MaxValue && nowTick - oldestPendingTick >= BtAsyncSlotStuckMs)
            {
                CancelStuckBtAsyncPoolLocked();
                error = $"BT async write slot stuck >={BtAsyncSlotStuckMs}ms";
                return BtStreamWriteResult.Failed;
            }
            if (freeSlot < 0)
                return BtStreamWriteResult.PoolFull;

            int writeLen = isBtTransport && MaxOutputReportLength > count ? MaxOutputReportLength : count;
            if (btAsyncBufs == null)
            {
                int bufCap = Math.Max(547, writeLen);
                btAsyncBufs = new byte[BtAsyncPoolSlots][];
                for (int i = 0; i < BtAsyncPoolSlots; i++)
                    btAsyncBufs[i] = new byte[bufCap];
            }
            if (btAsyncBufs[freeSlot].Length < writeLen)
                btAsyncBufs[freeSlot] = new byte[writeLen];
            Buffer.BlockCopy(data, 0, btAsyncBufs[freeSlot], 0, count);
            if (writeLen > count)
                Array.Clear(btAsyncBufs[freeSlot], count, writeLen - count);
            btAsyncSubmitTicks[freeSlot] = nowTick;
            var activeBtCts = btAsyncCts ?? (btAsyncCts = new());
            btAsyncSlots[freeSlot] = targetStream.WriteAsync(btAsyncBufs[freeSlot], 0, writeLen, activeBtCts.Token);
            return BtStreamWriteResult.Queued;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return BtStreamWriteResult.Failed;
        }
        finally
        {
            System.Threading.Monitor.Exit(writeGate);
        }
    }

    public void Write(byte[] data) => Write(data, data.Length);
    public void Write(byte[] data, int count){
        int effLen = count > 0 ? EffectiveWriteLength(data[0], count, MaxOutputReportLength) : count;
        bool entered = RunUnderBoundedGate(writeGate, WriteGateTimeoutMs, () => IsDisposed, () =>
        {
            if(shared!=null){
                // Drain in-flight overlapped BT streaming packets (bounded 80ms + 40ms cancel unwind) so synchronous
                // state/Reset writes execute in strict FIFO order without overtaking queued audio/haptics frames.
                if (!DrainBtAsyncSlotsLocked(80))
                    throw new WriteBusyException();
                // Keep all BT writes on the SINGLE btAsyncStream FileObject handle when active (never alternate two
                // separate OS HID handles, which allows hidbth/bthport to reorder 0x36 Opus packets!).
                var unifiedBt = btAsyncStream;
                if (unifiedBt != null)
                {
                    int rawLen = Math.Max(effLen, MaxOutputReportLength);
                    var syncBuf = new byte[rawLen];
                    Buffer.BlockCopy(data, 0, syncBuf, 0, count);
                    var activeBtCts = btAsyncCts ?? (btAsyncCts = new());
                    var syncTask = unifiedBt.WriteAsync(syncBuf, 0, rawLen, activeBtCts.Token);
                    bool syncOk;
                    try { syncOk = syncTask.Wait(180); }
                    catch (AggregateException ae) when (ae.InnerException != null)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerException).Throw();
                        return;
                    }
                    if (!syncOk)
                    {
                        btAsyncSlots[0] = syncTask;
                        btAsyncSubmitTicks[0] = Environment.TickCount64;
                        CancelStuckBtAsyncPoolLocked();
                        throw new TimeoutException(L.T("手柄写入超时","Controller write timed out"));
                    }
                    return;
                }
                if (effLen > count)
                {
                    var padBuf = new byte[effLen];
                    Buffer.BlockCopy(data, 0, padBuf, 0, count);
                    shared.Write(padBuf, 0, effLen);
                }
                else
                {
                    shared.Write(data, 0, count);
                }
                return;
            }
            // Wait briefly (bounded 100ms + 40ms cancel unwind) for any in-flight overlapped streaming BT slots on exclusive.
            if (!DrainBtAsyncSlotsLocked(100))
                throw new WriteBusyException();
            // Never overlap a new exclusive WriteAsync while an earlier timed-out write is still pending in the kernel;
            // wait briefly (40ms) for in-flight completion, otherwise throw WriteBusyException so callers requeue without burning retry budget.
            if (pendingExclusiveWrite != null)
            {
                if (!pendingExclusiveWrite.IsCompleted)
                {
                    try { pendingExclusiveWrite.Wait(40); } catch { }
                }
                if (!pendingExclusiveWrite.IsCompleted)
                {
                    if (isBtTransport && pendingExclusiveWriteTick != 0 &&
                        Environment.TickCount64 - pendingExclusiveWriteTick >= BtWriteTerminalStuckMs)
                    {
                        btWriteTransportFaulted = true;
                        throw new IOException(L.T("蓝牙输出句柄已失效，正在自动重连", "Bluetooth output handle stalled; reconnecting"));
                    }
                    // Keep throwing WriteBusyException before the terminal 1500ms threshold so state retries
                    // never burn their 5-retry budget while an earlier cancelled write is still unwinding.
                    throw new WriteBusyException();
                }
                var finishedWrite = pendingExclusiveWrite;
                pendingExclusiveWrite = null;
                pendingExclusiveWriteTick = 0;
                UpdateHasPendingBtUnwindLocked();
                if (finishedWrite.IsFaulted) _ = finishedWrite.Exception;
            }
            var localCts = writeTimeout ?? (writeTimeout = new());
            // Copy into an operation-owned buffer (padded to MaxOutputReportLength on BT or Edge 64B USB 0x02)
            // so caller buffer reuse can never mutate in-flight I/O and raw Win32 HID WriteFile always sees full report length.
            int exclLen = isBtTransport ? Math.Max(effLen, MaxOutputReportLength) : effLen;
            var opBuf = new byte[exclLen];
            Buffer.BlockCopy(data, 0, opBuf, 0, count);
            System.Threading.Tasks.Task? writeTask = null;
            bool detached = false;
            try
            {
                localCts.CancelAfter(150);
                writeTask = exclusive!.WriteAsync(opBuf, 0, exclLen, localCts.Token);
                bool completed;
                try { completed = writeTask.Wait(180); }
                catch (AggregateException ae) when (ae.InnerException is OperationCanceledException)
                {
                    if (IsDisposed) throw new ObjectDisposedException(nameof(InputStream));
                    throw new TimeoutException(L.T("手柄写入超时","Controller write timed out"));
                }
                catch (AggregateException ae) when (ae.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerException).Throw();
                    return;
                }
                if (!completed)
                {
                    detached = true;
                    try { localCts.Cancel(); } catch { }
                    // Detach timed-out CTS so Reset/Dispose never races with the still-running async I/O.
                    if (!IsDisposed)
                    {
                        pendingExclusiveWrite = writeTask;
                        pendingExclusiveWriteTick = Environment.TickCount64;
                        writeTimeout = new();
                        UpdateHasPendingBtUnwindLocked();
                    }
                    else
                    {
                        writeTimeout = null;
                    }
                    ObserveAndDisposeCts(writeTask, localCts);
                    if (IsDisposed) throw new ObjectDisposedException(nameof(InputStream));
                    throw new TimeoutException(L.T("手柄写入超时","Controller write timed out"));
                }
            }
            finally
            {
                if (!detached)
                {
                    if (IsDisposed)
                    {
                        if (ReferenceEquals(writeTimeout, localCts))
                            writeTimeout = null;
                        ObserveAndDisposeCts(writeTask, localCts);
                    }
                    else if (!localCts.TryReset())
                    {
                        writeTimeout = new();
                        ObserveAndDisposeCts(writeTask, localCts);
                    }
                }
            }
        });
        if (!entered)
            throw new WriteBusyException();
    }

    void CleanupWriteStateLocked(
        FileStream? alreadyDisposedAsync,
        System.Threading.CancellationTokenSource? alreadyCancelledBtCts,
        out System.Collections.Generic.List<System.Threading.Tasks.Task> pendingBtTasks,
        out System.Threading.CancellationTokenSource? btCtsToDispose,
        out System.Threading.Tasks.Task? pendingExclWrite,
        out System.Threading.CancellationTokenSource? writeCtsToDispose,
        out System.Threading.Tasks.Task? retiringDrain,
        out System.Threading.Tasks.Task? retiringClose)
    {
        pendingBtTasks = new System.Collections.Generic.List<System.Threading.Tasks.Task>(BtAsyncPoolSlots);
        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            var t = btAsyncSlots[i];
            btAsyncSlots[i] = null;
            btAsyncSubmitTicks[i] = 0;
            if (t != null && !t.IsCompleted) pendingBtTasks.Add(t);
            else if (t != null && t.IsFaulted) _ = t.Exception;
        }
        var lateAsync = btAsyncStream;
        btAsyncStream = null;
        if (lateAsync != null && !ReferenceEquals(lateAsync, alreadyDisposedAsync) && !ReferenceEquals(lateAsync, exclusive))
        {
            try { lateAsync.Dispose(); } catch { }
        }
        btCtsToDispose = btAsyncCts;
        btAsyncCts = null;
        if (btCtsToDispose != null && !ReferenceEquals(btCtsToDispose, alreadyCancelledBtCts))
        {
            try { btCtsToDispose.Cancel(); } catch { }
        }
        retiringDrain = btRetiringDrain;
        btRetiringDrain = null;
        btRetiringSinceTick = 0;
        retiringClose = btRetiringStreamClose;
        btRetiringStreamClose = null;
        pendingExclWrite = pendingExclusiveWrite;
        pendingExclusiveWrite = null;
        pendingExclusiveWriteTick = 0;
        hasPendingBtUnwind = false;
        writeCtsToDispose = writeTimeout;
        writeTimeout = null;
        if (writeCtsToDispose != null)
        {
            try { writeCtsToDispose.Cancel(); } catch { }
        }
    }

    static void FinalizeWriteCleanup(
        System.Collections.Generic.List<System.Threading.Tasks.Task> pendingBtTasks,
        System.Threading.CancellationTokenSource? btCtsToDispose,
        System.Threading.Tasks.Task? pendingExclWrite,
        System.Threading.CancellationTokenSource? writeCtsToDispose,
        System.Threading.Tasks.Task? retiringDrain,
        System.Threading.Tasks.Task? retiringClose)
    {
        ObserveTask(retiringDrain);
        ObserveTask(retiringClose);
        ObserveTask(pendingExclWrite);
        try { writeCtsToDispose?.Dispose(); } catch { }
        if (pendingBtTasks.Count == 0)
        {
            try { btCtsToDispose?.Dispose(); } catch { }
        }
        else
        {
            ObserveAndDisposeCts(System.Threading.Tasks.Task.WhenAll(pendingBtTasks), btCtsToDispose);
        }
    }

    public void Dispose(){
        if (System.Threading.Interlocked.Exchange(ref disposedFlag, 1) != 0) return;

        // Snapshot and cancel read CTS under short non-blocking readGate so Dispose() never disposes
        // a CTS still owned by an active Read() thread (which defers disposal via ObserveAndDisposeCts).
        System.Threading.CancellationTokenSource? readCtsToCancel;
        System.Threading.CancellationTokenSource? readCtsToDisposeNow = null;
        System.Threading.Tasks.Task? pendingReadToObserve;
        lock (readGate)
        {
            readDisposed = true;
            readCtsToCancel = readTimeout;
            if (!readActive)
            {
                readCtsToDisposeNow = readTimeout;
                readTimeout = null;
            }
            pendingReadToObserve = pendingExclusiveRead;
            pendingExclusiveRead = null;
        }
        try { readCtsToCancel?.Cancel(); } catch { }

        // Cancel pending async write tokens and close underlying HID handles FIRST so any stalled BT/USB
        // HidStream.Write or overlapped BT streaming IRP unwinds immediately instead of deadlocking Dispose() on writeGate.
        var writeCtsCopy = System.Threading.Volatile.Read(ref writeTimeout);
        try { writeCtsCopy?.Cancel(); } catch { }
        var ctsCopy = System.Threading.Volatile.Read(ref btAsyncCts);
        try { ctsCopy?.Cancel(); } catch { }
        var asyncCopy = btAsyncStream;
        var retiringCloseCopy = btRetiringStreamClose;
        if (asyncCopy != null && !ReferenceEquals(asyncCopy, exclusive)) { try{asyncCopy.Dispose();}catch{} }
        try{shared?.Dispose();}catch{}
        try{exclusive?.Dispose();}catch{}
        try{readCtsToDisposeNow?.Dispose();}catch{}
        ObserveTask(pendingReadToObserve);

        bool enteredGate = System.Threading.Monitor.TryEnter(writeGate, WriteGateTimeoutMs);
        if (enteredGate)
        {
            System.Collections.Generic.List<System.Threading.Tasks.Task> pendingBtTasks;
            System.Threading.CancellationTokenSource? btCtsToDispose;
            System.Threading.Tasks.Task? pendingExclWrite;
            System.Threading.CancellationTokenSource? writeCtsToDispose;
            System.Threading.Tasks.Task? retiringDrain;
            System.Threading.Tasks.Task? retiringClose;
            try
            {
                CleanupWriteStateLocked(asyncCopy, ctsCopy, out pendingBtTasks, out btCtsToDispose, out pendingExclWrite, out writeCtsToDispose, out retiringDrain, out retiringClose);
            }
            finally { System.Threading.Monitor.Exit(writeGate); }
            // Ensure any off-thread oldStream.Dispose() scheduled by CancelStuckBtAsyncPoolLocked() closes
            // its kernel HID handle within a bounded window before Dispose() returns (prevents PnP CR=0x17 veto).
            WaitBoundedHandleClose(retiringClose ?? retiringCloseCopy, DisposeRetiringHandleWaitMs);
            FinalizeWriteCleanup(pendingBtTasks, btCtsToDispose, pendingExclWrite, writeCtsToDispose, retiringDrain, retiringClose);
        }
        else
        {
            // Dispose() timed out acquiring writeGate: handles & CTSs are already cancelled/closed above so the gate
            // holder will unwind; wait boundedly for any already-retiring handle close and finish cleanup off-thread.
            WaitBoundedHandleClose(retiringCloseCopy, DisposeRetiringHandleWaitMs);
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                System.Collections.Generic.List<System.Threading.Tasks.Task> pendingBtTasks;
                System.Threading.CancellationTokenSource? btCtsToDispose;
                System.Threading.Tasks.Task? pendingExclWrite;
                System.Threading.CancellationTokenSource? writeCtsToDispose;
                System.Threading.Tasks.Task? retiringDrain;
                System.Threading.Tasks.Task? retiringClose;
                lock (writeGate)
                {
                    CleanupWriteStateLocked(asyncCopy, ctsCopy, out pendingBtTasks, out btCtsToDispose, out pendingExclWrite, out writeCtsToDispose, out retiringDrain, out retiringClose);
                }
                FinalizeWriteCleanup(pendingBtTasks, btCtsToDispose, pendingExclWrite, writeCtsToDispose, retiringDrain, retiringClose);
            });
        }
    }
}

interface ITarget:IDisposable
{
    int Motors {get;}
    void Submit(Output o,ReadOnlySpan<byte> raw=default,bool touch=false);
}
readonly record struct ImpulseTriggerTelemetry(long Generation, ushort VendorId, ushort ProductId, int PreExistingXInputCount, bool HandshakeObserved, long LeftPackets, long RightPackets);

interface IImpulseTarget:ITarget
{
    (int Left, int Right) GetImpulseTriggers(long nowMs);
    ImpulseTriggerTelemetry GetImpulseTelemetry();
}
sealed class Xbox : ITarget
{
    readonly ViGEmClient client=new();
    readonly IXbox360Controller pad;
    volatile int motors;
    public int Motors => motors;
    public int Slot => pad.UserIndex;
    public Xbox()
    {
        try {
            pad=client.CreateXbox360Controller();
            pad.AutoSubmitReport=false;
            pad.FeedbackReceived+=(_,e)=>motors=(e.LargeMotor<<8)|e.SmallMotor;
            pad.Connect();
            // XUSB may publish its startup packet after Connect returns. Wait for the
            // slot, then force a changed report inside the dead zone and verify zero.
            bool synchronized=false;
            int slot=-1;
            for(int i=0;i<80;i++){
                if(slot<0){
                    try{slot=pad.UserIndex;}
                    catch(Nefarius.ViGEm.Client.Targets.Xbox360.Exceptions.Xbox360UserIndexNotReportedException){
                        System.Threading.Thread.Sleep(10);
                        continue;
                    }
                }
                if(Native.XInputGetState(slot,out var state)==0){
                    if(i>0 && state.Packet>1 && state.LX==0 && state.LY==0 && state.RX==0 && state.RY==0){
                        synchronized=true;
                        break;
                    }
                    Submit(new Output(0,0,0,1,0,0,0));
                    System.Threading.Thread.Sleep(3);
                    Submit(default);
                }
                System.Threading.Thread.Sleep(10);
            }
            if(!synchronized){
                pad.Disconnect();
                throw new IOException(L.T("Windows 未确认空闲的 XInput 槽位，请重连或检查其它映射程序。","Windows did not confirm an available XInput slot. Reconnect or check other remappers."));
            }
        } catch {client.Dispose(); throw;}
    }
    public void Submit(Output o,ReadOnlySpan<byte> raw=default,bool touch=false)
    {
        try
        {
            pad.SetButtonsFull(o.Buttons);
            pad.LeftTrigger=o.LT;pad.RightTrigger=o.RT;
            pad.LeftThumbX=o.LX;pad.LeftThumbY=o.LY;
            pad.RightThumbX=o.RX;pad.RightThumbY=o.RY;
            pad.SubmitReport();
        }
        catch
        {
            motors = 0;
            throw;
        }
    }
    public void Dispose(){
        motors = 0;
        try{try{Submit(default);}catch{}finally{try{pad.Disconnect();}catch{}}}finally{client.Dispose();}
    }
}

sealed class AudioScope : IDisposable
{
    readonly AudioGuard guard = new();
    public static string Describe() => AudioGuard.Describe();
    public void Apply(Profile p) => guard.Apply(p);
    public void Dispose() => guard.Dispose();
}

static class Native
{
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr h,int id,uint modifiers,uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr h,int id);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,int dx,int dy,uint data,UIntPtr extra);
    public static void Move(int dx,int dy)=>mouse_event(1,dx,dy,0,UIntPtr.Zero);
    [DllImport("kernel32.dll")]
    static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access,bool inherit,int id);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(Microsoft.Win32.SafeHandles.SafeProcessHandle process,uint flags,
        System.Text.StringBuilder buffer,ref int length);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool OpenProcessToken(Microsoft.Win32.SafeHandles.SafeProcessHandle process,uint access,
        out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,int infoClass,
        IntPtr buffer,int length,out int returnLength);
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,int infoClass,
        out int value,int length,out int returnLength);

    public static bool TryGetProcessUserSid(int id,out string userSid){
        userSid="";
        const uint QueryLimitedInformation=0x1000;
        const uint TokenQuery=0x0008;
        const int TokenUserClass=1;
        if(id<=0)return false;
        try{
            using var proc=OpenProcess(QueryLimitedInformation,false,id);
            if(proc.IsInvalid)return false;
            if(!OpenProcessToken(proc,TokenQuery,out var token)){
                token?.Dispose();
                return false;
            }
            using(token){
                if(token.IsInvalid)return false;
                GetTokenInformation(token,TokenUserClass,IntPtr.Zero,0,out int len);
                if(len<=0 || len>65536)return false;
                IntPtr buf=Marshal.AllocHGlobal(len);
                try{
                    if(!GetTokenInformation(token,TokenUserClass,buf,len,out _))return false;
                    IntPtr sidPtr=Marshal.ReadIntPtr(buf);
                    if(sidPtr==IntPtr.Zero)return false;
                    userSid=new System.Security.Principal.SecurityIdentifier(sidPtr).Value;
                    return !string.IsNullOrWhiteSpace(userSid);
                }finally{
                    Marshal.FreeHGlobal(buf);
                }
            }
        }catch{
            userSid="";
            return false;
        }
    }

    static readonly object fgElevGate=new();
    static IntPtr lastFgElevHwnd;
    static int lastFgElevPid;
    static bool lastFgElevated;

    public static bool IsForegroundElevated(){
        IntPtr hwnd=GetForegroundWindow();
        if(hwnd==IntPtr.Zero || GetWindowThreadProcessId(hwnd,out int pid)==0 || pid<=0 || pid==Environment.ProcessId)
            return false;
        lock(fgElevGate){
            if(hwnd==lastFgElevHwnd && pid==lastFgElevPid)return lastFgElevated;
        }
        bool elevated=QueryProcessElevatedOrProtected(pid);
        lock(fgElevGate){
            lastFgElevHwnd=hwnd;
            lastFgElevPid=pid;
            lastFgElevated=elevated;
        }
        return elevated;
    }

    static bool QueryProcessElevatedOrProtected(int pid){
        const uint QueryLimitedInformation=0x1000;
        const uint TokenQuery=0x0008;
        const int TokenElevationClass=20;
        try{
            using var proc=OpenProcess(QueryLimitedInformation,false,pid);
            if(proc.IsInvalid)return true;
            if(!OpenProcessToken(proc,TokenQuery,out var token)){
                token?.Dispose();
                return true;
            }
            using(token){
                if(token.IsInvalid)return true;
                if(!GetTokenInformation(token,TokenElevationClass,out int elev,sizeof(int),out _))return true;
                return elev!=0;
            }
        }catch{
            return true;
        }
    }

    public static string ImagePath(int id){
        const uint QueryLimitedInformation=0x1000;
        if(id<=0)return "";
        using var h=OpenProcess(QueryLimitedInformation,false,id);
        if(h.IsInvalid)return "";
        var buffer=new System.Text.StringBuilder(512);
        int n=buffer.Capacity;
        if(QueryFullProcessImageName(h,0,buffer,ref n))return buffer.ToString();
        buffer.EnsureCapacity(32768);
        n=buffer.Capacity;
        return QueryFullProcessImageName(h,0,buffer,ref n)?buffer.ToString():"";
    }
    public static int ForegroundPid(){
        var hwnd=GetForegroundWindow();
        if(hwnd==IntPtr.Zero || GetWindowThreadProcessId(hwnd,out int id)==0 || id==Environment.ProcessId)return 0;
        return id;
    }
    public static string WindowImagePath(nint hwnd){
        if(hwnd==IntPtr.Zero || GetWindowThreadProcessId(hwnd,out int id)==0 || id==Environment.ProcessId)return "";
        return ImagePath(id);
    }
    public static string Foreground(){
        return WindowImagePath(GetForegroundWindow());
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct State {public uint Packet;public ushort Buttons;public byte LT,RT;public short LX,LY,RX,RY;}
    [DllImport("xinput1_4.dll")] internal static extern uint XInputGetState(int index,out State state);
    [DllImport("xinput1_4.dll")] internal static extern uint XInputSetState(int index,ref uint motors);
    public static int Count()=>Enumerable.Range(0,4).Count(i=>XInputGetState(i,out _)==0);
}

// Batched SendInput mouse emitter for touchpad cursor motion, left/right clicks/drags, and two-finger wheel.
// Tracks held button mask so virtual mouse buttons are ALWAYS released on radial open, pause, or disconnect.
sealed class MouseOutput : IDisposable
{
    [StructLayout(LayoutKind.Explicit,Size=40)]
    internal struct MouseInput
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public int DX;
        [FieldOffset(12)] public int DY;
        [FieldOffset(16)] public int Data;
        [FieldOffset(20)] public uint Flags;
    }

    [DllImport("user32.dll")]
    static extern uint SendInput(uint count,[In] MouseInput[] inputs,int size);

    const uint FlagMove=0x0001u;
    const uint FlagLeftDown=0x0002u;
    const uint FlagLeftUp=0x0004u;
    const uint FlagRightDown=0x0008u;
    const uint FlagRightUp=0x0010u;
    const uint FlagMiddleDown=0x0020u;
    const uint FlagMiddleUp=0x0040u;
    const uint FlagWheel=0x0800u;
    const uint FlagHWheel=0x1000u;

    readonly Func<MouseInput[],int,uint>? customSend;
    readonly MouseInput[] batch=new MouseInput[4];
    byte held;
    public bool HasButtons => held != 0;
    internal byte HeldMask => held;

    public MouseOutput(Func<MouseInput[],int,uint>? writer=null)=>customSend=writer;

    public bool Submit(int dx,int dy,int wheelY,int wheelX,byte buttons)
    {
        byte desired=(byte)(buttons&7);
        int count=0;
        uint moveAndBtnFlags=0;
        if(dx!=0 || dy!=0)moveAndBtnFlags|=FlagMove;

        bool wantLeft=(desired&1)!=0,hadLeft=(held&1)!=0;
        if(wantLeft && !hadLeft)moveAndBtnFlags|=FlagLeftDown;
        else if(!wantLeft && hadLeft)moveAndBtnFlags|=FlagLeftUp;

        bool wantRight=(desired&2)!=0,hadRight=(held&2)!=0;
        if(wantRight && !hadRight)moveAndBtnFlags|=FlagRightDown;
        else if(!wantRight && hadRight)moveAndBtnFlags|=FlagRightUp;

        bool wantMiddle=(desired&4)!=0,hadMiddle=(held&4)!=0;
        if(wantMiddle && !hadMiddle)moveAndBtnFlags|=FlagMiddleDown;
        else if(!wantMiddle && hadMiddle)moveAndBtnFlags|=FlagMiddleUp;

        if(moveAndBtnFlags!=0)
            batch[count++]=new MouseInput{Type=0,DX=dx,DY=dy,Flags=moveAndBtnFlags};
        if(wheelY!=0)
            batch[count++]=new MouseInput{Type=0,Data=wheelY,Flags=FlagWheel};
        if(wheelX!=0)
            batch[count++]=new MouseInput{Type=0,Data=wheelX,Flags=FlagHWheel};

        if(count==0)return true;
        uint sent=customSend!=null?customSend(batch,count):SendInput((uint)count,batch,Marshal.SizeOf<MouseInput>());
        if(moveAndBtnFlags==0 || sent>=1)held=desired;
        return sent==(uint)count;
    }

    public bool Reset()
    {
        if(held==0)return true;
        return Submit(0,0,0,0,0) && held==0;
    }

    internal byte DrainHeldButtons()
    {
        byte remaining=held;
        held=0;
        return remaining;
    }

    internal static bool TryReleaseButtons(byte mask, Func<MouseInput[],int,uint>? writer=null)
    {
        byte m=(byte)(mask&7);
        if(m==0)return true;
        uint flags=0;
        if((m&1)!=0)flags|=FlagLeftUp;
        if((m&2)!=0)flags|=FlagRightUp;
        if((m&4)!=0)flags|=FlagMiddleUp;
        var input=new[]{new MouseInput{Type=0,Flags=flags}};
        uint sent=writer!=null?writer(input,1):SendInput(1,input,Marshal.SizeOf<MouseInput>());
        return sent>=1;
    }

    public void Dispose()
    {
        for(int i=0;i<3;i++)if(Reset())return;
        if(held!=0)Log.Write(L.T("Windows 未接受鼠标松开事件","Windows rejected mouse button-up event"));
    }
}
static class Log
{
    static readonly object Gate=new();
    static string lastMsg="";
    static long lastTickMs;
    static int suppressed;

    static void AppendRaw(string path,string line){
        if(File.Exists(path)&&new FileInfo(path).Length>512000)File.Move(path,path+".old",true);
        File.AppendAllText(path,line+Environment.NewLine);
    }

    public static void Flush(){
        lock(Gate)try{
            if(suppressed<=0)return;
            Directory.CreateDirectory(Settings.Folder);
            string path=Path.Combine(Settings.Folder,"helper.log");
            AppendRaw(path,$"{DateTimeOffset.Now:O}  (以上消息重复 {suppressed} 次)");
            suppressed=0;
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }

    public static void Write(string msg){
        lock(Gate)try{
            long now=Environment.TickCount64;
            if(msg==lastMsg && now-lastTickMs<60_000){
                suppressed++;
                return;
            }
            Directory.CreateDirectory(Settings.Folder);
            string path=Path.Combine(Settings.Folder,"helper.log");
            if(suppressed>0){
                AppendRaw(path,$"{DateTimeOffset.Now:O}  (以上消息重复 {suppressed} 次)");
                suppressed=0;
            }
            AppendRaw(path,DateTimeOffset.Now.ToString("O")+"  "+msg);
            lastMsg=msg;
            lastTickMs=now;
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
