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
    public static int WriteTo(Span<byte> data,bool bt,int seq,Profile p,int motors,bool light,bool triggers,bool vibration,bool micLed=false,bool micMuted=false,bool useVibrationV2=false,bool legacyHalfAmplitude=false,bool lightbarSetupOut=false,int playerLeds=-1)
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
        if(playerLeds>=0){
            b[1]|=0x10;
            b[43]=(byte)(playerLeds & 0x1F);
        }
        if(bt)BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(74,4),Crc(0xa2,data[..74]));
        return len;
    }

    public static byte[] Make(bool bt,int seq,Profile p,int motors,bool light,bool triggers,bool vibration,bool micLed=false,bool micMuted=false,bool useVibrationV2=false,bool legacyHalfAmplitude=false,bool lightbarSetupOut=false,int playerLeds=-1)
    {
        byte[] data=new byte[bt?78:48];
        WriteTo(data,bt,seq,p,motors,light,triggers,vibration,micLed,micMuted,useVibrationV2,legacyHalfAmplitude,lightbarSetupOut,playerLeds);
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
    // - Explicit audio/voice-coil haptics restore is valid_flag0 bit 0 (0x01 COMPATIBLE_VIBRATION) with BOTH classic selectors (0x02 / f2&0x08) clear
    //   AND zero motor amplitudes (motors == 0,0), taking precedence over the improved-emulation capability bit f2&0x04 (matches DS5_Bridge & ds5_membrane_sink.c FD/04 snapshot).
    // - Classic/enhanced rumble command is any packet with a classic selector (0x02 / f2&0x08), OR bit 0 (0x01) with non-zero motors
    //   (used by third-party HID mods/libs such as RE4R DualSense mods), OR enhanced-only f2&0x04 without explicit zero-motor restore.
    public static bool HasClassicRumbleSelector(ReadOnlySpan<byte> body47) =>
        body47.Length > 0 && ((body47[0] & 0x02) != 0 || (body47.Length > 38 && (body47[38] & 0x08) != 0));

    public static bool HasNonZeroMotorPayload(ReadOnlySpan<byte> body47) =>
        body47.Length >= 4 && (body47[2] != 0 || body47[3] != 0);

    public static bool IsAudioHapticsRestore(ReadOnlySpan<byte> body47) =>
        body47.Length > 0 && (body47[0] & 0x01) != 0 && !HasClassicRumbleSelector(body47) && !HasNonZeroMotorPayload(body47);

    public static bool IsClassicRumbleCommand(ReadOnlySpan<byte> body47) =>
        body47.Length > 0 && (
            HasClassicRumbleSelector(body47) ||
            ((body47[0] & 0x01) != 0 && HasNonZeroMotorPayload(body47)) ||
            (!IsAudioHapticsRestore(body47) && body47.Length > 38 && (body47[38] & 0x04) != 0));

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
        bool allowMotorStop = false,
        bool overridePlayerLeds = false,
        bool ownBtAudio = false)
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
                if (dst47[2] != 0 || dst47[3] != 0)
                {
                    // Ensure HAPTICS_SELECT (0x02) is asserted whenever a game/MOD requests non-zero rumble
                    // using only COMPATIBLE_VIBRATION (0x01) or COMPATIBLE_VIBRATION2 (f2&0x04), so firmware
                    // cleanly switches out of voice-coil HD haptics mode instead of ignoring the motors.
                    if (!HasClassicRumbleSelector(dst47))
                        dst47[0] |= 0x02;
                }
                else if (voiceCoilActive && !allowMotorStop)
                {
                    // Strip idle zero-motor classic/enhanced rumble selector frames during active voice-coil haptics
                    // so firmware never switches out of HD voice-coil mode on an idle zero packet.
                    dst47[0] = (byte)(dst47[0] & ~0x03);
                    dst47[38] = (byte)(dst47[38] & ~0x0C);
                }
            }
        }
        else if (isRestore)
        {
            if (suppressGameRumble)
            {
                // During an active UI rumble test pulse, strip game audio-haptics restore bits (0x01 & f2&0x0C)
                // so a game's FD/04 or 0x0D packet cannot prematurely cancel the UI test vibration.
                dst47[0] = (byte)(dst47[0] & ~0x03);
                dst47[38] = (byte)(dst47[38] & ~0x0C);
            }
            // Explicit audio-haptics ownership restore (f0 bit 0 = 1, classic selectors 0x02 / f2&0x0C = 0, e.g. ZZZ f0=0x0D):
            // ALWAYS preserve bit 0 (when not suppressed) with zero motor bytes so DualSense firmware hands actuator control back to voice-coil PCM!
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
        if (overridePlayerLeds)
        {
            dst47[1] = (byte)(dst47[1] & ~0x18);
            dst47[43] = 0;
        }
        if (suppressGameMicLed)
            dst47[1] = (byte)(dst47[1] & ~0x01);
        // In BT composite audio mode (even while classic rumble is active), DualFusion owns BT audio routing,
        // DAC volumes (valid_flag0 0xF0), and speaker preamp gain (valid_flag1 0x80 / audio_control2 bits 0..2).
        // Preserve any non-preamp bits in audio_control2 (e.g., bit 4 beamforming) if set by the game.
        if (voiceCoilActive || ownBtAudio)
        {
            dst47[0] = (byte)(dst47[0] & ~0xF0);
            dst47[4] = 0;
            dst47[5] = 0;
            dst47[6] = 0;
            dst47[7] = 0;
            if ((dst47[1] & 0x80) != 0)
            {
                byte nonPreamp = (byte)(dst47[37] & ~0x07);
                if (nonPreamp == 0)
                {
                    dst47[1] = (byte)(dst47[1] & ~0x80);
                    dst47[37] = 0;
                }
                else
                {
                    dst47[37] = nonPreamp;
                }
            }
        }
        // Only force motor_power_reduction=0 when voice-coil HD haptics are active and the packet still has active flags.
        if (voiceCoilActive && (dst47[0] != 0 || dst47[1] != 0 || dst47[38] != 0))
        {
            dst47[1] |= 0x40;
            dst47[36] = 0x00;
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
        bool allowMotorStop = false,
        bool overridePlayerLeds = false)
    {
        dst47.Clear();
        if (usbBody47.Length < 4) return false;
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
                if (dst47[2] != 0 || dst47[3] != 0)
                {
                    if (!HasClassicRumbleSelector(dst47))
                        dst47[0] |= 0x02;
                }
                else if (voiceCoilActive && !allowMotorStop)
                {
                    dst47[0] = (byte)(dst47[0] & ~0x03);
                    dst47[38] = (byte)(dst47[38] & ~0x0C);
                }
            }
        }
        else if (isRestore)
        {
            if (suppressGameRumble)
            {
                // During an active UI rumble test pulse, strip game audio-haptics restore bits (0x01 & f2&0x0C)
                // so a game's FD/04 or 0x0D packet cannot prematurely cancel the UI test vibration while keeping
                // independent triggers, audio routing, and lightbar/LEDs intact.
                dst47[0] = (byte)(dst47[0] & ~0x03);
                dst47[38] = (byte)(dst47[38] & ~0x0C);
            }
            // Explicit audio-haptics ownership restore (f0 bit 0 = 1, classic selectors 0x02 / f2&0x08 clear, motors = 0,0):
            // ALWAYS preserve bit 0 (when not suppressed) so DualSense firmware hands actuator control back to 4ch USB voice-coil PCM.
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
        if (overridePlayerLeds)
        {
            dst47[1] = (byte)(dst47[1] & ~0x18);
            dst47[43] = 0;
        }
        if (suppressGameMicLed)
            dst47[1] = (byte)(dst47[1] & ~0x01);

        return dst47[0] != 0 || dst47[1] != 0 || dst47[38] != 0;
    }

    // Explicitly restores physical USB DualSense / DualSense Edge out of classic/V2 HID rumble latch
    // back to native 4-channel USB voice-coil audio haptics: sets valid_flag0 bit 0 (0x01 COMPATIBLE_VIBRATION)
    // with classic selectors (valid_flag0 0x02 / valid_flag2 0x0C) CLEAR, motors=(0,0), and motor_power_reduction=0
    // so native 4-channel USB audio haptics & speaker work immediately.
    public static byte[] MakeUsbRestoreAudioHaptics()
    {
        var data = new byte[48];
        data[0] = 0x02;
        data[1] = 0x01;  // valid_flag0: COMPATIBLE_VIBRATION (0x01) with HAPTICS_SELECT (0x02) clear -> explicit HD audio-haptics restore
        data[2] = 0x40;  // valid_flag1: motor_power_reduction valid
        data[37] = 0x00; // body[36] = 0x00 -> 100% voice-coil & trigger power
        data[39] = 0x00; // body[38] (valid_flag2): clear COMPATIBLE_VIBRATION2 (0x04) & USE_RUMBLE_NOT_HAPTICS2 (0x08)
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

    public static int WriteBtKeepAlive31(Span<byte> dst78, int seq)
    {
        // Zero-flag Bluetooth 0x31 keepalive: valid_flag0/1/2 = 0x00 leaves adaptive triggers, RGB lightbar,
        // RELEASE_LEDS (0x08), LIGHT_OUT, mic LED, audio routing, and 5-LED player indicators (0x10) untouched.
        // IMPORTANT (per SDL3 SDL_hidapi_ps5.c): callers MUST NOT send zero-flag 0x31 while classic rumble is
        // active/latched or during actuator ownership transitions, as firmware may exit classic rumble mode.
        dst78[..78].Clear();
        dst78[0] = 0x31;
        dst78[1] = (byte)((seq & 0x0F) << 4);
        dst78[2] = 0x10;
        BinaryPrimitives.WriteUInt32LittleEndian(dst78.Slice(74, 4), Crc(0xa2, dst78[..74]));
        return 78;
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

    // M3b/M3c: Fill 47-byte Bluetooth DSP audio routing & DAC volume body, optionally including explicit
    // voice-coil HD haptics ownership restore (valid_flag0 bit 0 = 0x01, classic selectors clear).
    // Decoupling includeVoiceCoilRestore=false allows headphone/speaker volume & route updates to transmit
    // immediately even while classic rumble is latched without disturbing motor ownership.
    public static void FillBtAudioRouteAndVolumeBody(Span<byte> b, BtAudioRoute route, int speakerVolPct, bool micMuted, int micVolPct = 100, bool includeVoiceCoilRestore = true)
    {
        b.Clear();
        // valid_flag0: optional 0x01 (explicit HD audio-haptics ownership restore, bit 1 HAPTICS_SELECT=0!) | 0xF0 (audio vol & routing)
        b[0] = (byte)((includeVoiceCoilRestore ? 0x01 : 0x00) | 0x10 | 0x20 | 0x40 | 0x80);
        // valid_flag1: mic_led (0x01) | power_save_control (0x02) | optional motor_power_reduction (0x40) | audio_control2 (0x80)
        b[1] = (byte)(0x01 | 0x02 | (includeVoiceCoilRestore ? 0x40 : 0x00) | 0x80);
        int vol = speakerVolPct < 0 ? 85 : Math.Clamp(speakerVolPct, 0, 100);
        b[4] = route == BtAudioRoute.Headphone ? (byte)(vol * 0x7F / 100) : (byte)0;
        // DualSense internal speaker responds cleanly in 0x3D..0x64
        b[5] = route == BtAudioRoute.Speaker && vol > 0 ? (byte)(0x3D + (0x64 - 0x3D) * vol / 100) : (byte)0;
        int mVol = micMuted ? 0 : Math.Clamp(micVolPct, 0, 100);
        b[6] = mVol > 0 ? (byte)Math.Clamp((int)Math.Round(mVol * 0x40 / 100.0), 1, 0x40) : (byte)0;
        // audio_control: bits 4..5 output path (0x30 speaker / 0x00 3.5mm or muted speaker), bit 3 noise cancel (0x08),
        // bit 0 force internal mic (0x01) in speaker mode or 0x00 (auto TRRS/internal) in 3.5mm mode.
        // When speaker volume is 0%, clear bits 4..5 (0x09 instead of 0x39) so the internal speaker route is physically
        // switched off in DualSense DSP in addition to speaker_volume=0x00 and stopping 0x39/0xD3 audio packets.
        b[7] = route == BtAudioRoute.Speaker ? (vol > 0 ? (byte)0x39 : (byte)0x09) : (byte)0x08;
        b[8] = (byte)(micMuted ? 1 : 0); // mute_button_led
        b[9] = micMuted ? (byte)0x10 : (byte)0x00; // power_save_control: clear bit 4 (0x10) so mic DSP stays awake
        b[36] = 0x00;                    // motor_power_reduction: 0 = 100% full voice-coil & adaptive trigger amplitude
        b[37] = 0x00;                    // audio_control2: unity 0 dB speaker preamp (avoid +6 dB Class-D amp clipping/buzz on internal speaker)
        // Leave valid_flag2 (b[38]) = 0x00 (bit 1 is LIGHTBAR_SETUP_CONTROL_ENABLE and must not clobber lightbar_setup/LIGHT_OUT).
    }

    public static void FillBtVoiceCoilInitBody(Span<byte> b, BtAudioRoute route, int speakerVolPct, bool micMuted, int micVolPct = 100) =>
        FillBtAudioRouteAndVolumeBody(b, route, speakerVolPct, micMuted, micVolPct, includeVoiceCoilRestore: true);

    public static byte[] MakeBtVoiceCoilInit(int seq, BtAudioRoute route, int speakerVolPct, bool micMuted, int micVolPct = 100)
    {
        Span<byte> b = stackalloc byte[47];
        FillBtVoiceCoilInitBody(b, route, speakerVolPct, micMuted, micVolPct);
        return MakeBtState31(seq, b);
    }

    public static readonly TriggerPair LoadTestTriggers = new(true,
        new TriggerSetting(TriggerStyle.Constant, 10, 50),
        new TriggerSetting(TriggerStyle.Constant, 10, 50));

    internal readonly record struct BoundedWriteOutcome(
        bool Succeeded,
        System.Threading.Tasks.Task? DeferredCleanupTask,
        Func<bool>? HasCloseFailure)
    {
        public bool IsSettled => DeferredCleanupTask == null && (HasCloseFailure == null || !HasCloseFailure());
    }

    internal static bool IsPhysicalUsbDualSensePath(string? devicePath, Func<string, bool>? isPhysicalCheck = null)
    {
        string norm = NormalizeDevicePath(devicePath);
        if (norm.Length == 0) return false;
        // Strictly reject Bluetooth HID paths (BTH / BTHENUM / BTHLEDEVICE / Bluetooth HID Service UUID {00001124-...})
        // even if a caller mistakenly passes isBluetooth: false.
        if (norm.Contains("bthenum", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("bthledevice", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("#bth", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\bth", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("_bth", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("{00001124-", StringComparison.OrdinalIgnoreCase))
            return false;
        // Require explicit Sony USB DualSense (0CE6) or DualSense Edge (0DF2) VID/PID tokens.
        if (!norm.Contains("vid_054c", StringComparison.OrdinalIgnoreCase)
            || (!norm.Contains("pid_0ce6", StringComparison.OrdinalIgnoreCase)
                && !norm.Contains("pid_0df2", StringComparison.OrdinalIgnoreCase)))
            return false;
        return (isPhysicalCheck ?? IsPhysicalUsb)(norm);
    }

    internal static BoundedWriteOutcome TryWriteOverlappedBoundedCore(
        string normPath,
        byte[] pkt,
        int timeoutMs = 150,
        Func<string, Stream?>? openStreamOverride = null)
    {
        const uint FileFlagOverlapped = 0x40000000u;
        Stream? fs = null;
        System.Threading.CancellationTokenSource? cts = null;
        bool handoffToBackground = false;
        bool syncCloseFailed = false;
        try
        {
            if (openStreamOverride != null)
            {
                fs = openStreamOverride(normPath);
                if (fs == null) return default;
            }
            else
            {
                var handle = CreateFileW(normPath, 0x40000000u, 3u, 0, 3u, FileFlagOverlapped, 0);
                if (handle.IsInvalid) { handle.Dispose(); return default; }
                try
                {
                    fs = new FileStream(handle, FileAccess.Write, pkt.Length, isAsync: true);
                }
                catch
                {
                    try { handle.Dispose(); } catch { }
                    return default;
                }
            }

            cts = new System.Threading.CancellationTokenSource(timeoutMs);
            var writeTask = fs.WriteAsync(pkt.AsMemory(), cts.Token).AsTask();
            bool done;
            try { done = writeTask.Wait(timeoutMs); }
            catch { done = false; }
            if (done && writeTask.IsCompletedSuccessfully)
            {
                try { fs.Dispose(); } catch { syncCloseFailed = true; }
                fs = null;
                try { cts.Dispose(); } catch { }
                cts = null;
                return new BoundedWriteOutcome(true, null, syncCloseFailed ? static () => true : null);
            }

            // Hard deadline exceeded or faulted: return promptly to the caller while DeferredCleanupTask
            // cancels, disposes the handle, and awaits real completion of bgWrite so Engine.UnsettledCleanupTracker
            // NEVER re-enables physical devnode cycling while the kernel IRP is still outstanding (B1-R2 / AGENTS.md §4.3).
            var bgFs = fs;
            var bgCts = cts;
            var bgWrite = writeTask;
            fs = null;
            cts = null;
            handoffToBackground = true;
            int bgCloseFailed = 0;
            var cleanupTask = System.Threading.Tasks.Task.Run(async () =>
            {
                try { bgCts.Cancel(); } catch { }
                try { bgFs.Dispose(); }
                catch { System.Threading.Volatile.Write(ref bgCloseFailed, 1); }
                try { await bgWrite.ConfigureAwait(false); } catch { }
                try { bgCts.Dispose(); } catch { }
            });
            return new BoundedWriteOutcome(false, cleanupTask, () => System.Threading.Volatile.Read(ref bgCloseFailed) != 0);
        }
        catch
        {
            if (!handoffToBackground && fs != null)
            {
                try { fs.Dispose(); } catch { syncCloseFailed = true; }
                fs = null;
            }
            return new BoundedWriteOutcome(false, null, syncCloseFailed ? static () => true : null);
        }
        finally
        {
            if (!handoffToBackground)
            {
                if (fs != null) { try { fs.Dispose(); } catch { } }
                if (cts != null) { try { cts.Dispose(); } catch { } }
            }
        }
    }

    static bool TryWriteOverlappedBounded(string normPath, byte[] pkt, int timeoutMs = 150) =>
        TryWriteOverlappedBoundedCore(normPath, pkt, timeoutMs).Succeeded;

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

    internal static BoundedWriteOutcome TryWriteUsbRestoreAudioHapticsTracked(
        string? devicePath,
        bool isBluetooth = false,
        int timeoutMs = 150,
        Func<string, bool>? isPhysicalCheck = null,
        Func<string, Stream?>? openStreamOverride = null)
    {
        if (isBluetooth) return default;
        try
        {
            if (!IsPhysicalUsbDualSensePath(devicePath, isPhysicalCheck)) return default;
            string norm = NormalizeDevicePath(devicePath);
            bool isEdge = norm.Contains("pid_0df2", StringComparison.OrdinalIgnoreCase);
            var pkt = PadUsbReportIfNeeded(MakeUsbRestoreAudioHaptics(), isEdge ? 64 : 48);
            return TryWriteOverlappedBoundedCore(norm, pkt, timeoutMs, openStreamOverride);
        }
        catch { return default; }
    }

    public static bool TryWriteUsbRestoreAudioHaptics(string? devicePath, bool isBluetooth = false) =>
        TryWriteUsbRestoreAudioHapticsTracked(devicePath, isBluetooth).Succeeded;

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

    internal const int CrSuccess = 0x00;
    internal const int CrRemoveVetoed = 0x17;
    internal const int CycleVetoRetryDelayMs = 120;

    internal static int DisableDevNodeWithVetoRetry(Func<int> disableOnce, Action<int> sleep)
    {
        int cr = disableOnce();
        if (cr == CrRemoveVetoed)
        {
            sleep(CycleVetoRetryDelayMs);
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
            if(CM_Locate_DevNodeW(out uint node,instanceId,0)!=CrSuccess)return false;
            int attempt=0;
            int crDis=DisableDevNodeWithVetoRetry(
                ()=>{
                    if(attempt++>0 && CM_Locate_DevNodeW(out node,instanceId,0)!=CrSuccess)
                        return -1;
                    return CM_Disable_DevNode(node,0);
                },
                System.Threading.Thread.Sleep);
            if(crDis<0)return false;
            if(crDis!=CrSuccess){
                Log.Write($"HID 节点热重载跳过 (disable CR=0x{crDis:X}) {instanceId}");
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
                Log.Write("HID 节点已热重载（断开已有占用） "+instanceId);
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

    // Strict USB-only devnode ancestor check: requires a real USB\ bus ancestor + PCI\/ACPI\ hardware root
    // while explicitly rejecting Bluetooth (BTH\ / BTHENUM\ / BTHLEDEVICE\) and virtual bus ancestors (M6).
    internal static bool? TryClassifyUsbPhysicalInstanceId(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;
        string self = instanceId.Trim().ToUpperInvariant();
        if (IsVirtualBusId(self) || self.StartsWith(@"BTH\") || self.StartsWith(@"BTHENUM\") || self.StartsWith(@"BTHLEDEVICE\"))
            return false;
        if (CM_Locate_DevNodeW(out var node, instanceId.Trim(), 0) != 0) return null;
        var id = new System.Text.StringBuilder(512);
        bool sawUsbBus = self.StartsWith(@"USB\");
        bool sawHardwareRoot = false;
        for (int i = 0; i < 16 && CM_Get_Parent(out var parent, node, 0) == 0; i++)
        {
            node = parent;
            if (CM_Get_Device_IDW(node, id, id.Capacity, 0) != 0) return null;
            string key = id.ToString().ToUpperInvariant();
            if (IsVirtualBusId(key) || key.StartsWith(@"BTH\") || key.StartsWith(@"BTHENUM\") || key.StartsWith(@"BTHLEDEVICE\"))
                return false;
            if (key.StartsWith(@"USB\")) sawUsbBus = true;
            if (key.StartsWith(@"PCI\") || key.StartsWith(@"ACPI\")) { sawHardwareRoot = true; break; }
        }
        return sawUsbBus && sawHardwareRoot ? true : null;
    }

    public static bool IsPhysicalUsb(string path)
    {
        var parts = path.Split('#');
        if (parts.Length < 4) return false;
        return TryClassifyUsbPhysicalInstanceId(@"HID\" + parts[1] + @"\" + parts[2]) == true;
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

    // Reads DEVPKEY_Device_LastArrivalDate (DEVPROP_TYPE_FILETIME = 0x10) on the physical HID devnode.
    // Advances whenever the physical controller actually disconnects/reconnects or cycles, while staying
    // unchanged on unrelated USB WM_DEVICECHANGE notifications (e.g. plugging in a mouse or flash drive).
    public static long TryGetDeviceLastArrivalFileTime(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        var parts = path.Split('#');
        if (parts.Length < 4) return 0;
        string id = @"HID\" + parts[1] + @"\" + parts[2];
        if (CM_Locate_DevNodeW(out uint node, id, 0) != CrSuccess) return 0;
        var key = new PropertyKey { Format = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), Key = 102 };
        var data = new byte[8];
        uint size = 8;
        if (CM_Get_DevNode_PropertyW(node, ref key, out uint propType, data, ref size, 0) != CrSuccess || propType != 0x10u || size != 8)
            return 0;
        return BinaryPrimitives.ReadInt64LittleEndian(data);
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
    internal static bool TryRunBounded(Action work, int timeoutMs) =>
        TryRunBoundedWithTask(work, timeoutMs) == null;

    // Runs a potentially blocking Win32/HID ioctl off-thread with a bounded wait.
    // Returns null if completed within timeoutMs; otherwise returns the still-running Task so callers
    // (e.g. InputStream.Dispose) can await/observe it before signaling handle closure.
    internal static System.Threading.Tasks.Task? TryRunBoundedWithTask(Action work, int timeoutMs)
    {
        var t = System.Threading.Tasks.Task.Run(() => { try { work(); } catch { } });
        try { return t.Wait(timeoutMs) ? null : t; }
        catch { return t; }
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
    readonly object featureOpGate = new();
    internal enum BtStreamWriteResult { Queued, PoolFull, FallbackSync, Failed }
    internal enum BtCompletionKind : byte
    {
        None = 0,
        Audio39Ok = 1,
        Audio39Failed = 2,
        Haptics32Ok = 3,
        Haptics32Failed = 4,
        OtherOk = 5,
        OtherFailed = 6,
        KeepAliveOk = 7,
        KeepAliveFailed = 8
    }
    // Allocation-free, strictly ordered fixed buffer of up to 32 completed streaming slot outcomes
    // packed as 4-bit nibbles across two ulongs (preserves exact submission order across mixed batches).
    internal struct BtStreamCompletionBatch
    {
        public const int MaxEvents = 32;
        ulong packedLo;
        ulong packedHi;
        int count;

        public readonly int Count => count;
        public readonly bool HasAny => count > 0;

        public void Add(BtCompletionKind kind)
        {
            if (kind == BtCompletionKind.None) return;
            ulong nib = (ulong)kind & 0xFu;
            if (count < 16)
            {
                packedLo |= nib << (count * 4);
                count++;
            }
            else if (count < MaxEvents)
            {
                packedHi |= nib << ((count - 16) * 4);
                count++;
            }
            // Bounded submission backpressure guarantees count never exceeds MaxEvents (32);
            // never shift out earliest policy-critical outcomes if ever called synthetically past capacity.
        }

        public readonly BtCompletionKind this[int index] =>
            index >= 0 && index < count
                ? (BtCompletionKind)((index < 16 ? (packedLo >> (index * 4)) : (packedHi >> ((index - 16) * 4))) & 0xFu)
                : BtCompletionKind.None;

        public readonly int CountOf(BtCompletionKind kind)
        {
            int n = 0;
            for (int i = 0; i < count; i++)
                if (this[i] == kind) n++;
            return n;
        }

        public void AppendFrom(in BtStreamCompletionBatch other)
        {
            for (int i = 0; i < other.count; i++)
                Add(other[i]);
        }
    }
    const int BtAsyncPoolSlots = 4;
    internal const int BtReorderCapacity = 28;
    internal const long BtAsyncSlotStuckMs = 250;
    readonly string devicePath;
    volatile FileStream? btAsyncStream;
    bool btAsyncInitAttempted;
    readonly System.Threading.Tasks.Task?[] btAsyncSlots = new System.Threading.Tasks.Task?[BtAsyncPoolSlots];
    readonly long[] btAsyncSubmitTicks = new long[BtAsyncPoolSlots];
    readonly long[] btAsyncSubmitSeq = new long[BtAsyncPoolSlots];
    readonly byte[] btAsyncReportIds = new byte[BtAsyncPoolSlots];
    readonly bool[] btAsyncIsKeepAlive = new bool[BtAsyncPoolSlots];
    readonly bool[] btAsyncOutcomeRecorded = new bool[BtAsyncPoolSlots];
    readonly long[] reorderSeq = new long[BtReorderCapacity];
    readonly BtCompletionKind[] reorderKind = new BtCompletionKind[BtReorderCapacity];
    int reorderCount;
    long btAsyncNextSeq;
    long btAsyncOldestSubmitTick;
    BtStreamCompletionBatch pendingCompletions;
    byte[][]? btAsyncBufs;
    System.Threading.CancellationTokenSource? btAsyncCts = new();
    bool btAsyncCancelling;
    long btAsyncCancelSinceTick;
    System.Threading.Tasks.Task? btRetiringDrain;
    long btRetiringSinceTick;
    volatile System.Threading.Tasks.Task? btRetiringClose;
    volatile System.Threading.Tasks.Task? pendingFeatureOp;
    volatile System.Threading.Tasks.Task? unsettledCleanupTask;
    volatile bool btWriteTransportFaulted;
    internal const long BtWriteTerminalStuckMs = 1500;
    internal const int BtRetiringCloseWaitMs = 250;
    int disposedFlag;
    int disposeHandlesSettled = 1;
    int disposeCloseFailed;
    bool readActive;
    bool readDisposed;
    byte[]? exclusiveReadBuf;
    internal int ExclusiveReadBufAllocCountForTesting { get; private set; }
    internal const int WriteGateTimeoutMs = 250;
    public bool Locked=>exclusive!=null;
    public bool IsDisposed => System.Threading.Volatile.Read(ref disposedFlag) != 0;
    public bool DisposeHandlesSettled =>
        System.Threading.Volatile.Read(ref disposeHandlesSettled) != 0 &&
        System.Threading.Volatile.Read(ref disposeCloseFailed) == 0;
    internal bool HasDisposeCloseFailure => System.Threading.Volatile.Read(ref disposeCloseFailed) != 0;
    internal System.Threading.Tasks.Task? UnsettledCleanupTask => unsettledCleanupTask;
    internal bool HasPendingBtAsyncWrites =>
        System.Threading.Volatile.Read(ref btAsyncOldestSubmitTick) != 0 ||
        System.Threading.Volatile.Read(ref btRetiringSinceTick) != 0 ||
        System.Threading.Volatile.Read(ref btAsyncCancelSinceTick) != 0 ||
        System.Threading.Volatile.Read(ref pendingExclusiveWriteTick) != 0;
    public bool IsBtWriteTransportFaulted => EvaluateBtWriteTerminalFault(Environment.TickCount64);
    // Pure read-only diagnostic property (never triggers cancellation or transport state changes).
    public bool IsBtAsyncPoolActive => !IsDisposed && !btWriteTransportFaulted && (btAsyncStream != null || (isBtTransport && exclusive != null));
    sealed class CalibrationBox(ImuCalibration value)
    {
        public readonly ImuCalibration Value = value;
    }
    CalibrationBox calibrationBox = new(ImuCalibration.Identity);
    public int MaxOutputReportLength { get; }
    public int MaxFeatureReportLength { get; }
    public ImuCalibration Calibration => System.Threading.Volatile.Read(ref calibrationBox).Value;
    void PublishCalibration(ImuCalibration cal) => System.Threading.Volatile.Write(ref calibrationBox, new CalibrationBox(cal));
    public ushort FirmwareUpdateVersion { get; private set; }
    public bool UseVibrationV2 { get; private set; }
    public bool UseLegacyHalfRumble => !UseVibrationV2 && FirmwareUpdateVersion > 0 && FirmwareUpdateVersion < Reports.VibrationV2MinVersion;
    readonly bool isBtTransport;
    internal InputStream(FileStream exclusiveStream, bool isBt = false, int maxOutputReportLength = 64, int maxFeatureReportLength = 64)
    {
        devicePath = "";
        exclusive = exclusiveStream;
        isBtTransport = isBt;
        MaxOutputReportLength = maxOutputReportLength;
        MaxFeatureReportLength = maxFeatureReportLength;
    }
    InputStream(FileStream sharedAsyncStream, int maxOutputReportLength)
    {
        devicePath = "";
        btAsyncStream = sharedAsyncStream;
        btAsyncInitAttempted = true;
        isBtTransport = true;
        MaxOutputReportLength = maxOutputReportLength;
        MaxFeatureReportLength = 64;
    }
    internal static InputStream CreateSharedAsyncForTesting(FileStream sharedAsyncStream, int maxOutputReportLength = 547) =>
        new(sharedAsyncStream, maxOutputReportLength);
    public InputStream(HidDevice device,bool request,bool enhanced){
        devicePath = device.DevicePath;
        int maxOut = 0;
        try { maxOut = device.GetMaxOutputReportLength(); } catch { }
        MaxOutputReportLength = maxOut;
        int maxFeat = 0;
        try { maxFeat = device.GetMaxFeatureReportLength(); } catch { }
        MaxFeatureReportLength = maxFeat;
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
    internal static int EffectiveFeatureLength(int requestedLen, int maxFeatureLen) =>
        maxFeatureLen > requestedLen && maxFeatureLen <= 512 ? maxFeatureLen : requestedLen;

    internal Func<byte[], bool>? Feature05OverrideForTesting { get; set; }
    internal bool IsFeature05InFlightForTesting => System.Threading.Volatile.Read(ref feature05InFlight) != 0;

    bool TryGetFeature(byte[] buf, int timeoutMs = 400) => TryGetFeature(buf, timeoutMs, out _);

    bool TryGetFeature(byte[] buf, int timeoutMs, out System.Threading.Tasks.Task? timedOut)
    {
        timedOut = null;
        if (IsDisposed) return false;
        bool ok = false;
        int ioLen = EffectiveFeatureLength(buf.Length, MaxFeatureReportLength);
        byte[] ioBuf = ioLen > buf.Length ? new byte[ioLen] : buf;
        if (!ReferenceEquals(ioBuf, buf)) ioBuf[0] = buf[0];
        var testOverride = buf.Length > 0 && buf[0] == 0x05 ? Feature05OverrideForTesting : null;
        if (testOverride != null)
            timedOut = Reports.TryRunBoundedWithTask(() => { if (!IsDisposed) ok = testOverride(ioBuf); }, timeoutMs);
        else if (exclusive != null)
            timedOut = Reports.TryRunBoundedWithTask(() => { if (!IsDisposed) ok = HidD_GetFeature(exclusive.SafeFileHandle, ioBuf, ioBuf.Length); }, timeoutMs);
        else if (shared != null)
            timedOut = Reports.TryRunBoundedWithTask(() => { if (!IsDisposed) { shared.GetFeature(ioBuf); ok = true; } }, timeoutMs);
        if (timedOut != null)
        {
            lock (featureOpGate)
            {
                pendingFeatureOp = CombineRetiringDrain(pendingFeatureOp, timedOut);
            }
        }
        if (ok && !ReferenceEquals(ioBuf, buf))
            Buffer.BlockCopy(ioBuf, 0, buf, 0, buf.Length);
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
    int loggedBtFeature05Fail;
    int feature05InFlight;
    int btAsyncPoolRecovering;
    byte[]? feature05AsyncBuf;
    internal Func<FileStream?>? BtAsyncRecoveryOpenOverrideForTesting { get; set; }
    internal bool IsBtAsyncPoolRecoveringForTesting => System.Threading.Volatile.Read(ref btAsyncPoolRecovering) != 0;
    internal bool IsWriteGateHeldByCurrentThreadForTesting => System.Threading.Monitor.IsEntered(writeGate);
    public bool EnableMotion()
    {
        if (IsDisposed || (exclusive == null && shared == null && Feature05OverrideForTesting == null)) return false;
        if (System.Threading.Interlocked.CompareExchange(ref feature05InFlight, 1, 0) != 0)
            return false;
        bool deferredRelease = false;
        try
        {
            var buf = new byte[EffectiveFeatureLength(41, MaxFeatureReportLength)];
            buf[0] = 0x05;
            if (TryGetFeature(buf, 400, out var timedOut))
            {
                var cal = ImuCalibration.ParseFeature05(buf, isBluetooth: isBtTransport);
                if (cal.Valid) PublishCalibration(cal);
                return true;
            }
            if (timedOut != null)
            {
                deferredRelease = true;
                _ = timedOut.ContinueWith(
                    _ => System.Threading.Volatile.Write(ref feature05InFlight, 0),
                    System.Threading.CancellationToken.None,
                    System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                    System.Threading.Tasks.TaskScheduler.Default);
            }
            if (isBtTransport && System.Threading.Interlocked.Exchange(ref loggedBtFeature05Fail, 1) == 0)
                Log.Write($"蓝牙增强报告初始化 (GetFeature 0x05) 失败或超时（MaxFeat={MaxFeatureReportLength}B，Exclusive={exclusive != null}），将稍后重试");
            return false;
        }
        finally
        {
            if (!deferredRelease)
                System.Threading.Volatile.Write(ref feature05InFlight, 0);
        }
    }

    // Non-blocking, single-flight off-thread Feature Report 0x05 retry for BT 0x01 -> 0x31 recovery.
    // Shares feature05InFlight with synchronous EnableMotion() and registers in pendingFeatureOp so
    // InputStream.Dispose() tracks handle settlement before Takeover.Release cycling.
    internal bool TryStartEnableMotionAsync()
    {
        if (IsDisposed || (exclusive == null && shared == null && Feature05OverrideForTesting == null)) return false;
        if (System.Threading.Interlocked.CompareExchange(ref feature05InFlight, 1, 0) != 0)
            return false;
        lock (featureOpGate)
        {
            if (IsDisposed)
            {
                System.Threading.Volatile.Write(ref feature05InFlight, 0);
                return false;
            }
            int bufLen = EffectiveFeatureLength(41, MaxFeatureReportLength);
            var buf = feature05AsyncBuf;
            if (buf == null || buf.Length < bufLen)
                feature05AsyncBuf = buf = new byte[bufLen];
            var testOverride = Feature05OverrideForTesting;
            var op = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (IsDisposed) return;
                    Array.Clear(buf, 0, buf.Length);
                    buf[0] = 0x05;
                    bool ok = false;
                    if (testOverride != null)
                        ok = testOverride(buf);
                    else if (exclusive != null)
                        ok = HidD_GetFeature(exclusive.SafeFileHandle, buf, buf.Length);
                    else if (shared != null)
                    {
                        shared.GetFeature(buf);
                        ok = true;
                    }
                    if (ok && !IsDisposed)
                    {
                        var cal = ImuCalibration.ParseFeature05(buf, isBluetooth: isBtTransport);
                        if (cal.Valid) PublishCalibration(cal);
                    }
                    else if (!ok && isBtTransport && !IsDisposed && System.Threading.Interlocked.Exchange(ref loggedBtFeature05Fail, 1) == 0)
                    {
                        Log.Write($"蓝牙增强报告初始化 (GetFeature 0x05) 失败（MaxFeat={MaxFeatureReportLength}B，Exclusive={exclusive != null}）");
                    }
                }
                catch
                {
                    if (isBtTransport && !IsDisposed && System.Threading.Interlocked.Exchange(ref loggedBtFeature05Fail, 1) == 0)
                        Log.Write($"蓝牙增强报告初始化 (GetFeature 0x05) 异常（MaxFeat={MaxFeatureReportLength}B，Exclusive={exclusive != null}）");
                }
                finally
                {
                    System.Threading.Volatile.Write(ref feature05InFlight, 0);
                }
            });
            pendingFeatureOp = CombineRetiringDrain(pendingFeatureOp, op);
            return true;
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

    internal static bool WaitTaskBounded(System.Threading.Tasks.Task? task, int timeoutMs)
    {
        if (task == null) return true;
        if (task.IsCompleted)
        {
            if (task.IsFaulted) _ = task.Exception;
            return true;
        }
        bool completed = false;
        try { completed = task.Wait(Math.Max(0, timeoutMs)); }
        catch (AggregateException) { completed = true; }
        if (completed && task.IsFaulted) _ = task.Exception;
        else if (!completed) ObserveTask(task);
        return completed;
    }

    internal void TrackRetiringCloseForTesting(System.Threading.Tasks.Task closeTask)
    {
        lock (writeGate)
        {
            btRetiringClose = CombineRetiringDrain(btRetiringClose, closeTask);
        }
    }

    internal void SetRetiringDrainForTesting(System.Threading.Tasks.Task drainTask, long sinceTick)
    {
        lock (writeGate)
        {
            btRetiringDrain = drainTask;
            System.Threading.Volatile.Write(ref btRetiringSinceTick, sinceTick);
        }
    }

    internal void SetActiveSlotForTesting(int slot, byte reportId, System.Threading.Tasks.Task task, long submitTick, bool cancelling = false, long cancelSinceTick = 0, bool isKeepAlive = false)
    {
        lock (writeGate)
        {
            ObserveTask(btAsyncSlots[slot]);
            btAsyncSlots[slot] = task;
            btAsyncSubmitTicks[slot] = submitTick;
            btAsyncSubmitSeq[slot] = ++btAsyncNextSeq;
            btAsyncReportIds[slot] = reportId;
            btAsyncIsKeepAlive[slot] = isKeepAlive;
            btAsyncOutcomeRecorded[slot] = false;
            if (cancelling)
            {
                btAsyncCancelling = true;
                System.Threading.Volatile.Write(ref btAsyncCancelSinceTick, cancelSinceTick);
            }
            UpdateOldestActiveSlotTickLocked();
        }
    }

    internal void SetPendingExclusiveWriteForTesting(System.Threading.Tasks.Task writeTask, long sinceTick)
    {
        lock (writeGate)
        {
            pendingExclusiveWrite = writeTask;
            System.Threading.Volatile.Write(ref pendingExclusiveWriteTick, sinceTick);
        }
    }

    internal System.Threading.CancellationToken GetActiveBtAsyncTokenForTesting()
    {
        lock (writeGate)
        {
            return (btAsyncCts ?? (btAsyncCts = new())).Token;
        }
    }

    internal void RunWithWriteGateHeldForTesting(Action whileHeld)
    {
        lock (writeGate)
        {
            whileHeld();
        }
    }

    void UpdateOldestActiveSlotTickLocked()
    {
        long oldest = long.MaxValue;
        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            if (btAsyncSlots[i] != null && btAsyncSubmitTicks[i] != 0 && btAsyncSubmitTicks[i] < oldest)
                oldest = btAsyncSubmitTicks[i];
        }
        System.Threading.Volatile.Write(ref btAsyncOldestSubmitTick, oldest == long.MaxValue ? 0 : oldest);
    }

    static BtCompletionKind ClassifyReportOutcome(byte reportId, bool failed, bool isKeepAlive = false)
    {
        if (isKeepAlive)
            return failed ? BtCompletionKind.KeepAliveFailed : BtCompletionKind.KeepAliveOk;
        if (reportId == 0x39)
            return failed ? BtCompletionKind.Audio39Failed : BtCompletionKind.Audio39Ok;
        // 0x32 (haptics-only) and 0x33 (state+haptics) intentionally share the haptics streaming backoff counter
        // so persistent haptics failures back off 1000 ms while state delivery falls through to standalone 0x31.
        if (reportId is 0x32 or 0x33)
            return failed ? BtCompletionKind.Haptics32Failed : BtCompletionKind.Haptics32Ok;
        return failed ? BtCompletionKind.OtherFailed : BtCompletionKind.OtherOk;
    }

    // Buffers a completed/decided outcome tagged with its submission sequence number, then flushes
    // head-of-line outcomes whose sequence precedes all remaining undecided pending slots.
    // Bounded backpressure in TrySubmitBtStreamingWrite guarantees reorderCount + undecidedSlots <= BtReorderCapacity (28)
    // and pendingCompletions.Count + reorderCount + undecidedSlots <= BtStreamCompletionBatch.MaxEvents (32), so
    // ordered completions are strictly lossless with zero per-packet heap allocations.
    void BufferOrderedOutcomeLocked(long seq, byte reportId, bool failed, bool isKeepAlive = false)
    {
        var kind = ClassifyReportOutcome(reportId, failed, isKeepAlive);
        if (kind == BtCompletionKind.None) return;
        if (reorderCount >= BtReorderCapacity)
            FlushOrderedCompletionsLocked();
        if (reorderCount >= BtReorderCapacity)
            return; // Unreachable under TrySubmitBtStreamingWrite backpressure; never emit out-of-order ahead of older undecided slot.
        reorderSeq[reorderCount] = seq;
        reorderKind[reorderCount] = kind;
        reorderCount++;
    }

    void FlushOrderedCompletionsLocked()
    {
        if (reorderCount == 0) return;
        long minUndecidedSeq = long.MaxValue;
        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            if (btAsyncSlots[i] != null && !btAsyncOutcomeRecorded[i] && btAsyncSubmitSeq[i] < minUndecidedSeq)
                minUndecidedSeq = btAsyncSubmitSeq[i];
        }
        while (reorderCount > 0)
        {
            int bestIdx = -1;
            long bestSeq = minUndecidedSeq;
            for (int i = 0; i < reorderCount; i++)
            {
                if (reorderSeq[i] < bestSeq)
                {
                    bestSeq = reorderSeq[i];
                    bestIdx = i;
                }
            }
            if (bestIdx < 0) break;
            pendingCompletions.Add(reorderKind[bestIdx]);
            reorderCount--;
            reorderSeq[bestIdx] = reorderSeq[reorderCount];
            reorderKind[bestIdx] = reorderKind[reorderCount];
        }
    }

    void RecordCompletedSlotLocked(long seq, byte reportId, bool isKeepAlive, System.Threading.Tasks.Task t, bool alreadyRecorded, bool wasCancelledIntentionally, ref string? firstError)
    {
        if (t.IsFaulted)
        {
            var ex = t.Exception;
            if (!isKeepAlive && firstError == null)
                firstError = (ex?.InnerException ?? ex)?.Message ?? "BT async write faulted";
            if (!alreadyRecorded)
                BufferOrderedOutcomeLocked(seq, reportId, failed: true, isKeepAlive: isKeepAlive);
            return;
        }
        if (t.IsCanceled)
        {
            if (!IsDisposed && !wasCancelledIntentionally)
            {
                if (!isKeepAlive && firstError == null)
                    firstError = "BT async write canceled";
                if (!alreadyRecorded)
                    BufferOrderedOutcomeLocked(seq, reportId, failed: true, isKeepAlive: isKeepAlive);
            }
            return;
        }
        if (!alreadyRecorded)
            BufferOrderedOutcomeLocked(seq, reportId, failed: false, isKeepAlive: isKeepAlive);
    }

    BtStreamCompletionBatch TakeCompletionsLocked()
    {
        FlushOrderedCompletionsLocked();
        var batch = pendingCompletions;
        pendingCompletions = default;
        return batch;
    }

    // Reaps completed overlapped slots into the submission-ordered reorder buffer and flushes all
    // head-of-line completions preceding any still-undecided older pending slot.
    void ReapCompletedSlotsLocked(
        out string? slotError,
        out int freeSlot,
        out long oldestPendingTick,
        out int oldestPendingSlot,
        bool forceIntentionalCancel = false)
    {
        slotError = null;
        freeSlot = -1;
        oldestPendingTick = long.MaxValue;
        oldestPendingSlot = -1;
        bool intentionalCancel = forceIntentionalCancel || btAsyncCancelling;

        while (true)
        {
            int nextDone = -1;
            long bestSeq = long.MaxValue;
            for (int i = 0; i < BtAsyncPoolSlots; i++)
            {
                var t = btAsyncSlots[i];
                if (t != null && t.IsCompleted && btAsyncSubmitSeq[i] < bestSeq)
                {
                    bestSeq = btAsyncSubmitSeq[i];
                    nextDone = i;
                }
            }
            if (nextDone < 0) break;
            var doneTask = btAsyncSlots[nextDone]!;
            long seq = btAsyncSubmitSeq[nextDone];
            byte rid = btAsyncReportIds[nextDone];
            bool isKa = btAsyncIsKeepAlive[nextDone];
            bool alreadyRec = btAsyncOutcomeRecorded[nextDone];
            btAsyncSlots[nextDone] = null;
            btAsyncSubmitTicks[nextDone] = 0;
            btAsyncSubmitSeq[nextDone] = 0;
            btAsyncReportIds[nextDone] = 0;
            btAsyncIsKeepAlive[nextDone] = false;
            btAsyncOutcomeRecorded[nextDone] = false;
            RecordCompletedSlotLocked(seq, rid, isKa, doneTask, alreadyRec, intentionalCancel, ref slotError);
        }

        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            if (btAsyncSlots[i] == null)
            {
                if (freeSlot < 0) freeSlot = i;
            }
            else if (btAsyncSubmitTicks[i] != 0 && btAsyncSubmitTicks[i] < oldestPendingTick)
            {
                oldestPendingTick = btAsyncSubmitTicks[i];
                oldestPendingSlot = i;
            }
        }
        UpdateOldestActiveSlotTickLocked();
        CompleteExclusiveCancelIfDrainedLocked();
        FlushOrderedCompletionsLocked();
    }

    internal bool TryDrainBtStreamingCompletions(out BtStreamCompletionBatch completions, out string? error)
    {
        completions = default;
        error = null;
        if (!isBtTransport || IsDisposed) return false;
        if (!System.Threading.Monitor.TryEnter(writeGate, 0)) return false;
        try
        {
            if (IsDisposed) return false;
            ReapCompletedSlotsLocked(out error, out _, out _, out _);
            completions = TakeCompletionsLocked();
            return completions.HasAny || error != null;
        }
        finally
        {
            System.Threading.Monitor.Exit(writeGate);
        }
    }

    // Evaluates the 1500 ms BT terminal stuck-write circuit breaker live (non-blocking) so a wedged
    // kernel IRP (including ordinary outstanding streaming slots after streaming ceases) initiates
    // cancellation after 250 ms and trips the terminal breaker 1500 ms later even during backoff/idle.
    internal bool EvaluateBtWriteTerminalFault(long nowTick)
    {
        if (btWriteTransportFaulted) return true;
        if (!isBtTransport || IsDisposed) return false;
        long retTick = System.Threading.Volatile.Read(ref btRetiringSinceTick);
        long cancelTick = System.Threading.Volatile.Read(ref btAsyncCancelSinceTick);
        long exclTick = System.Threading.Volatile.Read(ref pendingExclusiveWriteTick);
        long activeSlotTick = System.Threading.Volatile.Read(ref btAsyncOldestSubmitTick);
        if (retTick == 0 && cancelTick == 0 && exclTick == 0 && activeSlotTick == 0) return false;

        bool maybeActionNeeded =
            (retTick != 0 && nowTick - retTick >= BtWriteTerminalStuckMs) ||
            (cancelTick != 0 && nowTick - cancelTick >= BtWriteTerminalStuckMs) ||
            (exclTick != 0 && nowTick - exclTick >= BtWriteTerminalStuckMs) ||
            (activeSlotTick != 0 && nowTick - activeSlotTick >= BtAsyncSlotStuckMs);
        if (!maybeActionNeeded) return false;

        if (!System.Threading.Monitor.TryEnter(writeGate, 0))
            return btWriteTransportFaulted;
        try
        {
            if (btWriteTransportFaulted) return true;
            if (btRetiringDrain != null)
            {
                if (btRetiringDrain.IsCompleted)
                {
                    if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
                    btRetiringDrain = null;
                    System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
                }
                else if (btRetiringSinceTick != 0 && nowTick - btRetiringSinceTick >= BtWriteTerminalStuckMs)
                {
                    btWriteTransportFaulted = true;
                    return true;
                }
            }
            ReapCompletedSlotsLocked(out _, out _, out long oldestPendingTick, out int oldestPendingSlot);
            if (btAsyncCancelling)
            {
                if (btAsyncCancelSinceTick != 0 && nowTick - btAsyncCancelSinceTick >= BtWriteTerminalStuckMs)
                {
                    btWriteTransportFaulted = true;
                    return true;
                }
            }
            else if (oldestPendingSlot >= 0 && nowTick - oldestPendingTick >= BtAsyncSlotStuckMs)
            {
                // Ordinary outstanding streaming slot became overdue with no further submissions:
                // attribute exactly ONE failure to that slot's originating report ID, mark outcome recorded
                // (so a subsequent fault/cancel cannot double-count), and start cancellation with full 1500 ms grace.
                if (!btAsyncOutcomeRecorded[oldestPendingSlot])
                {
                    btAsyncOutcomeRecorded[oldestPendingSlot] = true;
                    BufferOrderedOutcomeLocked(btAsyncSubmitSeq[oldestPendingSlot], btAsyncReportIds[oldestPendingSlot], failed: true, isKeepAlive: btAsyncIsKeepAlive[oldestPendingSlot]);
                }
                CancelStuckBtAsyncPoolLocked(nowTick);
            }
            if (pendingExclusiveWrite != null)
            {
                if (pendingExclusiveWrite.IsCompleted)
                {
                    if (pendingExclusiveWrite.IsFaulted) _ = pendingExclusiveWrite.Exception;
                    pendingExclusiveWrite = null;
                    System.Threading.Volatile.Write(ref pendingExclusiveWriteTick, 0);
                }
                else if (pendingExclusiveWriteTick != 0 && nowTick - pendingExclusiveWriteTick >= BtWriteTerminalStuckMs)
                {
                    btWriteTransportFaulted = true;
                    return true;
                }
            }
            return btWriteTransportFaulted;
        }
        finally
        {
            System.Threading.Monitor.Exit(writeGate);
        }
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
        if (added == null || ReferenceEquals(existing, added)) return existing;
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
        byte[] opBuf;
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
            // Transfer sole ownership of the reusable buffer to this active ReadAsync so hot-path
            // 250-1000 Hz reads incur zero per-report heap allocations, while a timed-out/detached
            // IRP keeps exclusive ownership of its detached buffer without aliasing future reads.
            if (exclusiveReadBuf != null && exclusiveReadBuf.Length == data.Length)
            {
                opBuf = exclusiveReadBuf;
                exclusiveReadBuf = null;
            }
            else
            {
                exclusiveReadBuf = null;
                opBuf = new byte[data.Length];
                ExclusiveReadBufAllocCountForTesting++;
            }
        }
        System.Threading.Tasks.Task<int>? readTask = null;
        bool detached = false;
        bool completedCleanly = false;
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
            completedCleanly = true;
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
                        if (completedCleanly && !readDisposed && !IsDisposed)
                            exclusiveReadBuf = opBuf;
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
    void CancelStuckBtAsyncPoolLocked(long nowTick = 0)
    {
        long now = nowTick != 0 ? nowTick : Environment.TickCount64;
        var oldCts = btAsyncCts;
        btAsyncBufs = null;
        if (exclusive != null)
        {
            try { oldCts?.Cancel(); } catch { }
            if (!btAsyncCancelling)
            {
                btAsyncCancelling = true;
                System.Threading.Volatile.Write(ref btAsyncCancelSinceTick, now);
            }
            FlushOrderedCompletionsLocked();
            return;
        }
        // Shared handle: first reap slots that ALREADY completed before cancellation (preserving genuine Ok/Failed),
        // then cancel oldCts and reap newly-cancelled sibling slots explicitly as intentional cancellations (B3-R3c).
        ReapCompletedSlotsLocked(out _, out _, out _, out _, forceIntentionalCancel: false);
        try { oldCts?.Cancel(); } catch { }
        ReapCompletedSlotsLocked(out _, out _, out _, out _, forceIntentionalCancel: true);
        var oldStream = btAsyncStream;
        var pending = new System.Collections.Generic.List<System.Threading.Tasks.Task>(BtAsyncPoolSlots);
        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            var t = btAsyncSlots[i];
            btAsyncSlots[i] = null;
            btAsyncSubmitTicks[i] = 0;
            btAsyncSubmitSeq[i] = 0;
            btAsyncReportIds[i] = 0;
            btAsyncIsKeepAlive[i] = false;
            btAsyncOutcomeRecorded[i] = false;
            if (t != null && !t.IsCompleted) pending.Add(t);
            else if (t != null && t.IsFaulted) _ = t.Exception;
        }
        UpdateOldestActiveSlotTickLocked();
        FlushOrderedCompletionsLocked();
        btAsyncStream = null;
        btAsyncInitAttempted = false;
        btAsyncCts = IsDisposed ? null : new();
        var newPendingDrain = pending.Count > 0 ? System.Threading.Tasks.Task.WhenAll(pending) : null;
        var previousDrain = btRetiringDrain;
        bool hadActivePrevious = previousDrain != null && !previousDrain.IsCompleted;
        btRetiringDrain = CombineRetiringDrain(previousDrain, newPendingDrain);
        if (btRetiringDrain == null)
            System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
        else if (!hadActivePrevious || btRetiringSinceTick == 0)
            System.Threading.Volatile.Write(ref btRetiringSinceTick, now);
        if (oldStream != null && !ReferenceEquals(oldStream, exclusive))
        {
            var closeTask = System.Threading.Tasks.Task.Run(() =>
            {
                try { oldStream.Dispose(); }
                catch (ObjectDisposedException) { }
                catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
            });
            btRetiringClose = CombineRetiringDrain(btRetiringClose, closeTask);
        }
        ObserveAndDisposeCts(newPendingDrain, oldCts);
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
        System.Threading.Volatile.Write(ref btAsyncCancelSinceTick, 0);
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
            System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
        }
        for (int i = 0; i < BtAsyncPoolSlots; i++)
        {
            var st = btAsyncSlots[i];
            if (st != null && !st.IsCompleted)
            {
                int rem = (int)Math.Max(0, deadline - Environment.TickCount64);
                if (rem > 0) { try { st.Wait(rem); } catch { } }
            }
        }
        ReapCompletedSlotsLocked(out _, out _, out long oldestPendingTick, out int oldestPendingSlot);
        if (oldestPendingSlot < 0)
            return true;
        bool anyStuck = Environment.TickCount64 - oldestPendingTick >= BtAsyncSlotStuckMs;
        // Cancel stuck slots (or shared drain timeout) and wait up to 40ms for CancelIoEx unwind so Reset/state succeeds cleanly.
        if (anyStuck || exclusive == null)
        {
            if (anyStuck && !btAsyncCancelling && !btAsyncOutcomeRecorded[oldestPendingSlot])
            {
                btAsyncOutcomeRecorded[oldestPendingSlot] = true;
                BufferOrderedOutcomeLocked(btAsyncSubmitSeq[oldestPendingSlot], btAsyncReportIds[oldestPendingSlot], failed: true, isKeepAlive: btAsyncIsKeepAlive[oldestPendingSlot]);
            }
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
                System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
                return true;
            }
            for (int i = 0; i < BtAsyncPoolSlots; i++)
            {
                var st = btAsyncSlots[i];
                if (st != null && !st.IsCompleted)
                {
                    int rem = (int)Math.Max(0, cancelDeadline - Environment.TickCount64);
                    if (rem > 0) { try { st.Wait(rem); } catch { } }
                }
            }
            ReapCompletedSlotsLocked(out _, out _, out _, out int remainingSlot, forceIntentionalCancel: true);
            if (remainingSlot < 0)
                return true;
        }
        if (isBtTransport && btAsyncCancelling && btAsyncCancelSinceTick != 0 &&
            Environment.TickCount64 - btAsyncCancelSinceTick >= BtWriteTerminalStuckMs)
            btWriteTransportFaulted = true;
        return false;
    }

    // Must be called while holding writeGate. Allocates or sizes the 4-slot pooled BT async write buffers and CTS.
    void EnsureBtAsyncBuffersLocked()
    {
        int bufCap = Math.Max(547, MaxOutputReportLength);
        if (btAsyncBufs == null)
        {
            btAsyncBufs = new byte[BtAsyncPoolSlots][];
            for (int i = 0; i < BtAsyncPoolSlots; i++)
                btAsyncBufs[i] = new byte[bufCap];
        }
        else
        {
            for (int i = 0; i < BtAsyncPoolSlots; i++)
                if (btAsyncBufs[i].Length < bufCap)
                    btAsyncBufs[i] = new byte[bufCap];
        }
        btAsyncCts ??= new();
    }

    // Pre-opens the shared async HID write handle (when applicable) and pre-allocates the 4-slot overlapped
    // buffer pool + CTS once during session setup so HID hot-path keepalive writes perform zero file opens
    // and zero buffer/CTS allocations.
    internal void PrewarmBtAsyncPool()
    {
        if (!isBtTransport || IsDisposed) return;
        if (!System.Threading.Monitor.TryEnter(writeGate, WriteGateTimeoutMs)) return;
        try
        {
            if (IsDisposed) return;
            if (!btAsyncInitAttempted && exclusive == null && shared != null && !string.IsNullOrEmpty(devicePath))
            {
                btAsyncInitAttempted = true;
                FileStream? opened = null;
                try
                {
                    opened = new FileStream(devicePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0, FileOptions.Asynchronous);
                    if (IsDisposed)
                    {
                        try { opened.Dispose(); }
                        catch (ObjectDisposedException) { }
                        catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
                        return;
                    }
                    btAsyncStream = opened;
                }
                catch
                {
                    try { opened?.Dispose(); } catch { }
                    btAsyncStream = null;
                }
            }
            if ((exclusive ?? btAsyncStream) != null)
                EnsureBtAsyncBuffersLocked();
        }
        finally
        {
            System.Threading.Monitor.Exit(writeGate);
        }
    }

    // Single-flight, off-thread BT async pool recovery after a recoverable 250ms CancelStuckBtAsyncPoolLocked()
    // (when IRPs unwind cleanly before the 1500ms terminal circuit breaker). Waits for any retiring drain,
    // re-opens the shared async handle off the HID input thread, rebuilds the 4-slot pooled buffers/CTS, and
    // registers in pendingFeatureOp so InputStream.Dispose() tracks handle settlement before Takeover.Release.
    internal bool TryScheduleBtAsyncPoolRecovery()
    {
        if (!isBtTransport || IsDisposed || btWriteTransportFaulted) return false;
        if (System.Threading.Interlocked.CompareExchange(ref btAsyncPoolRecovering, 1, 0) != 0)
            return false;
        lock (featureOpGate)
        {
            if (IsDisposed || btWriteTransportFaulted)
            {
                System.Threading.Volatile.Write(ref btAsyncPoolRecovering, 0);
                return false;
            }
            var openOverride = BtAsyncRecoveryOpenOverrideForTesting;
            var recoveryOp = System.Threading.Tasks.Task.Run(() =>
            {
                FileStream? reopened = null;
                try
                {
                    if (IsDisposed || btWriteTransportFaulted) return;
                    System.Threading.Tasks.Task? drainToWait = null;
                    bool needOpenShared = false;
                    bool canRebuildNow = false;
                    if (!System.Threading.Monitor.TryEnter(writeGate, WriteGateTimeoutMs)) return;
                    try
                    {
                        if (IsDisposed || btWriteTransportFaulted) return;
                        if (btRetiringDrain != null)
                        {
                            if (!btRetiringDrain.IsCompleted)
                            {
                                drainToWait = btRetiringDrain;
                            }
                            else
                            {
                                if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
                                btRetiringDrain = null;
                                System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
                            }
                        }
                        if (drainToWait == null)
                        {
                            ReapCompletedSlotsLocked(out _, out _, out _, out _);
                            if (btAsyncCancelling) return;
                            needOpenShared = exclusive == null && btAsyncStream == null &&
                                ((shared != null && !string.IsNullOrEmpty(devicePath)) || openOverride != null);
                            canRebuildNow = !needOpenShared && (exclusive ?? btAsyncStream) != null;
                            if (canRebuildNow)
                                EnsureBtAsyncBuffersLocked();
                        }
                    }
                    finally { System.Threading.Monitor.Exit(writeGate); }

                    if (canRebuildNow) return;

                    if (drainToWait != null)
                    {
                        try { drainToWait.Wait((int)BtWriteTerminalStuckMs); } catch { }
                        if (IsDisposed || btWriteTransportFaulted || !drainToWait.IsCompleted) return;
                        if (!System.Threading.Monitor.TryEnter(writeGate, WriteGateTimeoutMs)) return;
                        try
                        {
                            if (IsDisposed || btWriteTransportFaulted) return;
                            if (ReferenceEquals(btRetiringDrain, drainToWait))
                            {
                                if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
                                btRetiringDrain = null;
                                System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
                            }
                            else if (btRetiringDrain != null && !btRetiringDrain.IsCompleted)
                            {
                                return;
                            }
                            ReapCompletedSlotsLocked(out _, out _, out _, out _);
                            if (btAsyncCancelling) return;
                            needOpenShared = exclusive == null && btAsyncStream == null &&
                                ((shared != null && !string.IsNullOrEmpty(devicePath)) || openOverride != null);
                            if (!needOpenShared && (exclusive ?? btAsyncStream) != null)
                            {
                                EnsureBtAsyncBuffersLocked();
                                return;
                            }
                        }
                        finally { System.Threading.Monitor.Exit(writeGate); }
                    }

                    if (!needOpenShared || IsDisposed || btWriteTransportFaulted) return;

                    // Open the replacement shared async HID handle outside writeGate so kernel CreateFile never stalls Write().
                    try
                    {
                        reopened = openOverride != null
                            ? openOverride()
                            : new FileStream(devicePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0, FileOptions.Asynchronous);
                    }
                    catch
                    {
                        reopened = null;
                    }
                    if (reopened == null || IsDisposed || btWriteTransportFaulted) return;
                    if (!System.Threading.Monitor.TryEnter(writeGate, WriteGateTimeoutMs)) return;
                    try
                    {
                        if (IsDisposed || btWriteTransportFaulted || exclusive != null || btAsyncStream != null ||
                            (btRetiringDrain != null && !btRetiringDrain.IsCompleted))
                            return; // Outer finally disposes `reopened` strictly after releasing writeGate.
                        btAsyncStream = reopened;
                        btAsyncInitAttempted = true;
                        reopened = null;
                        EnsureBtAsyncBuffersLocked();
                    }
                    finally { System.Threading.Monitor.Exit(writeGate); }
                }
                finally
                {
                    if (reopened != null)
                    {
                        try { reopened.Dispose(); }
                        catch (ObjectDisposedException) { }
                        catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
                    }
                    System.Threading.Volatile.Write(ref btAsyncPoolRecovering, 0);
                }
            });
            pendingFeatureOp = CombineRetiringDrain(pendingFeatureOp, recoveryOp);
            return true;
        }
    }

    // Non-blocking 4-slot overlapped HID write pool for stateless Bluetooth audio/haptics streaming (0x39/0x32).
    // State-bearing writes (hasState=true, LIGHT_OUT, Reset) use synchronous Write() for confirmed delivery & strict FIFO ordering.
    // Returns completed outcomes of previously queued slots in `completions` in exact submission order keyed by
    // their originating report IDs. Transport-unavailable rejections (retiring drain / exclusive cancel / previous
    // exclusive write) never fabricate synthetic report failures for the unsubmitted request.
    internal BtStreamWriteResult TrySubmitBtStreamingWrite(
        byte[] data,
        int count,
        out string? error,
        out BtStreamCompletionBatch completions,
        long nowTickOverride = 0,
        bool isKeepAlive = false,
        int tryEnterMs = 5,
        bool allowLazyInit = true)
    {
        error = null;
        completions = default;
        if (!isBtTransport || count <= 0) return BtStreamWriteResult.FallbackSync;
        if (IsDisposed) { error = "InputStream disposed"; return BtStreamWriteResult.Failed; }
        if (!System.Threading.Monitor.TryEnter(writeGate, tryEnterMs))
            return BtStreamWriteResult.PoolFull;
        try
        {
            if (IsDisposed) { error = "InputStream disposed"; return BtStreamWriteResult.Failed; }
            long nowTick = nowTickOverride != 0 ? nowTickOverride : Environment.TickCount64;
            byte reqReportId = data[0];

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
                        completions = TakeCompletionsLocked();
                        return BtStreamWriteResult.Failed;
                    }
                    if (stuckMs >= BtAsyncSlotStuckMs)
                    {
                        error = $"Retiring BT async write handle stuck >={BtAsyncSlotStuckMs}ms";
                        completions = TakeCompletionsLocked();
                        return BtStreamWriteResult.Failed;
                    }
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.PoolFull;
                }
                if (btRetiringDrain.IsFaulted) _ = btRetiringDrain.Exception;
                btRetiringDrain = null;
                System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
            }
            if (btRetiringClose is { IsCompleted: true } doneClose)
            {
                if (doneClose.IsFaulted) _ = doneClose.Exception;
                btRetiringClose = null;
            }

            if (allowLazyInit && !btAsyncInitAttempted && exclusive == null && shared != null)
            {
                btAsyncInitAttempted = true;
                FileStream? opened = null;
                try
                {
                    opened = new FileStream(devicePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0, FileOptions.Asynchronous);
                    if (IsDisposed)
                    {
                        try { opened.Dispose(); }
                        catch (ObjectDisposedException) { }
                        catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
                        error = "InputStream disposed";
                        completions = TakeCompletionsLocked();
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
            if (targetStream == null)
            {
                completions = TakeCompletionsLocked();
                return BtStreamWriteResult.FallbackSync;
            }

            // If exclusive synchronous write had a pending timed-out task, reap it (or signal terminal fault past 1500ms).
            // Never attribute an earlier synchronous exclusive write failure to reqReportId.
            if (exclusive != null && pendingExclusiveWrite != null)
            {
                if (!pendingExclusiveWrite.IsCompleted)
                {
                    long stuckMs = pendingExclusiveWriteTick != 0 ? nowTick - pendingExclusiveWriteTick : 0;
                    if (stuckMs >= BtWriteTerminalStuckMs)
                    {
                        btWriteTransportFaulted = true;
                        error = $"Previous exclusive write permanently wedged >={BtWriteTerminalStuckMs}ms";
                        completions = TakeCompletionsLocked();
                        return BtStreamWriteResult.Failed;
                    }
                    if (stuckMs >= BtAsyncSlotStuckMs)
                    {
                        error = $"Previous exclusive write stuck >={BtAsyncSlotStuckMs}ms";
                        completions = TakeCompletionsLocked();
                        return BtStreamWriteResult.Failed;
                    }
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.PoolFull;
                }
                var prev = pendingExclusiveWrite;
                pendingExclusiveWrite = null;
                System.Threading.Volatile.Write(ref pendingExclusiveWriteTick, 0);
                if (prev.IsFaulted || prev.IsCanceled)
                {
                    error = (prev.Exception?.InnerException ?? prev.Exception)?.Message ?? "Previous exclusive write failed/canceled";
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.Failed;
                }
            }

            // Reap completed overlapped slots in exact submission order, attributing every outcome strictly to its originating report ID.
            ReapCompletedSlotsLocked(out string? slotError, out int freeSlot, out long oldestPendingTick, out int oldestPendingSlot);
            if (btAsyncCancelling)
            {
                long cancelElapsed = btAsyncCancelSinceTick != 0 ? nowTick - btAsyncCancelSinceTick : 0;
                if (cancelElapsed >= BtWriteTerminalStuckMs)
                {
                    btWriteTransportFaulted = true;
                    error = $"BT exclusive async cancellation permanently wedged >={BtWriteTerminalStuckMs}ms";
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.Failed;
                }
                if (oldestPendingSlot >= 0 && nowTick - oldestPendingTick >= BtAsyncSlotStuckMs)
                {
                    error = $"BT exclusive async cancellation still pending >={BtAsyncSlotStuckMs}ms";
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.Failed;
                }
                completions = TakeCompletionsLocked();
                return BtStreamWriteResult.PoolFull;
            }
            if (slotError != null)
            {
                // Faulted slots were already attributed to their own originating report IDs inside ReapCompletedSlotsLocked.
                error = slotError;
                completions = TakeCompletionsLocked();
                return BtStreamWriteResult.Failed;
            }
            if (oldestPendingSlot >= 0 && nowTick - oldestPendingTick >= BtAsyncSlotStuckMs)
            {
                if (!btAsyncOutcomeRecorded[oldestPendingSlot])
                {
                    btAsyncOutcomeRecorded[oldestPendingSlot] = true;
                    BufferOrderedOutcomeLocked(btAsyncSubmitSeq[oldestPendingSlot], btAsyncReportIds[oldestPendingSlot], failed: true, isKeepAlive: btAsyncIsKeepAlive[oldestPendingSlot]);
                }
                CancelStuckBtAsyncPoolLocked(nowTick);
                error = $"BT async write slot stuck >={BtAsyncSlotStuckMs}ms";
                completions = TakeCompletionsLocked();
                return BtStreamWriteResult.Failed;
            }
            int undecidedSlots = 0;
            for (int i = 0; i < BtAsyncPoolSlots; i++)
            {
                if (btAsyncSlots[i] != null && !btAsyncOutcomeRecorded[i])
                    undecidedSlots++;
            }
            // Enforce bounded backpressure BEFORE reorder/batch capacity exhaustion (B3-R4) so an older pending
            // slot holding back head-of-line flushing can NEVER cause newer or older outcomes to be silently dropped.
            if (freeSlot < 0 ||
                reorderCount + undecidedSlots + 1 > BtReorderCapacity ||
                pendingCompletions.Count + reorderCount + undecidedSlots + 1 > BtStreamCompletionBatch.MaxEvents)
            {
                completions = TakeCompletionsLocked();
                return BtStreamWriteResult.PoolFull;
            }

            int writeLen = isBtTransport && MaxOutputReportLength > count ? MaxOutputReportLength : count;
            if (btAsyncBufs == null)
            {
                if (!allowLazyInit)
                {
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.FallbackSync;
                }
                int bufCap = Math.Max(547, writeLen);
                btAsyncBufs = new byte[BtAsyncPoolSlots][];
                for (int i = 0; i < BtAsyncPoolSlots; i++)
                    btAsyncBufs[i] = new byte[bufCap];
            }
            if (btAsyncBufs[freeSlot].Length < writeLen)
            {
                if (!allowLazyInit)
                {
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.FallbackSync;
                }
                btAsyncBufs[freeSlot] = new byte[writeLen];
            }
            Buffer.BlockCopy(data, 0, btAsyncBufs[freeSlot], 0, count);
            if (writeLen > count)
                Array.Clear(btAsyncBufs[freeSlot], count, writeLen - count);
            var activeBtCts = btAsyncCts;
            if (activeBtCts == null)
            {
                if (!allowLazyInit)
                {
                    completions = TakeCompletionsLocked();
                    return BtStreamWriteResult.FallbackSync;
                }
                activeBtCts = btAsyncCts = new();
            }
            var writeTask = targetStream.WriteAsync(btAsyncBufs[freeSlot], 0, writeLen, activeBtCts.Token);
            btAsyncSubmitTicks[freeSlot] = nowTick;
            btAsyncSubmitSeq[freeSlot] = ++btAsyncNextSeq;
            btAsyncReportIds[freeSlot] = reqReportId;
            btAsyncIsKeepAlive[freeSlot] = isKeepAlive;
            btAsyncOutcomeRecorded[freeSlot] = false;
            btAsyncSlots[freeSlot] = writeTask;
            UpdateOldestActiveSlotTickLocked();
            completions = TakeCompletionsLocked();
            return BtStreamWriteResult.Queued;
        }
        catch (Exception ex)
        {
            if (count > 0) BufferOrderedOutcomeLocked(++btAsyncNextSeq, data[0], failed: true, isKeepAlive: isKeepAlive);
            error = ex.Message;
            completions = TakeCompletionsLocked();
            return BtStreamWriteResult.Failed;
        }
        finally
        {
            System.Threading.Monitor.Exit(writeGate);
        }
    }

    // Strictly non-blocking Bluetooth Anti-Sniff keepalive submission for HID/pacer paths:
    // reuses pre-allocated 4-slot pool buffers, never opens handles or allocates buffers/CTS on the caller thread
    // (returns FallbackSync if unprimed/recovering). Pending overlapped FileStream.WriteAsync IRPs use the existing
    // 4-slot Task completion mechanism (same as 0x39/0x32 streaming) at <= 4-10 Hz.
    internal BtStreamWriteResult TryWriteBtKeepAliveNonBlocking(byte[] kaBuf, int count, out BtStreamCompletionBatch completions) =>
        TrySubmitBtStreamingWrite(kaBuf, count, out _, out completions, isKeepAlive: true, tryEnterMs: 0, allowLazyInit: false);

    public void Write(byte[] data) => Write(data, data.Length, out _);
    public void Write(byte[] data, int count) => Write(data, count, out _);
    internal void Write(byte[] data, int count, out BtStreamCompletionBatch drainedCompletions)
    {
        drainedCompletions = default;
        BtStreamCompletionBatch capturedDrained = default;
        int effLen = count > 0 ? EffectiveWriteLength(data[0], count, MaxOutputReportLength) : count;
        try
        {
        bool entered = RunUnderBoundedGate(writeGate, WriteGateTimeoutMs, () => IsDisposed, () =>
        {
            if(shared!=null){
                // Drain in-flight overlapped BT streaming packets (bounded 80ms + 40ms cancel unwind) so synchronous
                // state/Reset writes execute in strict FIFO order without overtaking queued audio/haptics frames.
                bool drainedShared = DrainBtAsyncSlotsLocked(80);
                capturedDrained = TakeCompletionsLocked();
                if (!drainedShared)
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
                        btAsyncSubmitSeq[0] = ++btAsyncNextSeq;
                        btAsyncReportIds[0] = count > 0 ? data[0] : (byte)0;
                        btAsyncIsKeepAlive[0] = false;
                        btAsyncOutcomeRecorded[0] = true; // Sync TimeoutException is already surfaced to caller.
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
            bool drainedExcl = DrainBtAsyncSlotsLocked(100);
            capturedDrained = TakeCompletionsLocked();
            if (!drainedExcl)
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
                System.Threading.Volatile.Write(ref pendingExclusiveWriteTick, 0);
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
                        System.Threading.Volatile.Write(ref pendingExclusiveWriteTick, Environment.TickCount64);
                        writeTimeout = new();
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
        finally
        {
            drainedCompletions = capturedDrained;
        }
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
            btAsyncSubmitSeq[i] = 0;
            btAsyncReportIds[i] = 0;
            btAsyncIsKeepAlive[i] = false;
            btAsyncOutcomeRecorded[i] = false;
            if (t != null && !t.IsCompleted) pendingBtTasks.Add(t);
            else if (t != null && t.IsFaulted) _ = t.Exception;
        }
        System.Threading.Volatile.Write(ref btAsyncOldestSubmitTick, 0);
        var lateAsync = btAsyncStream;
        btAsyncStream = null;
        if (lateAsync != null && !ReferenceEquals(lateAsync, alreadyDisposedAsync) && !ReferenceEquals(lateAsync, exclusive))
        {
            try { lateAsync.Dispose(); }
            catch (ObjectDisposedException) { }
            catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
        }
        btCtsToDispose = btAsyncCts;
        btAsyncCts = null;
        btAsyncCancelling = false;
        System.Threading.Volatile.Write(ref btAsyncCancelSinceTick, 0);
        if (btCtsToDispose != null && !ReferenceEquals(btCtsToDispose, alreadyCancelledBtCts))
        {
            try { btCtsToDispose.Cancel(); } catch { }
        }
        retiringDrain = btRetiringDrain;
        btRetiringDrain = null;
        System.Threading.Volatile.Write(ref btRetiringSinceTick, 0);
        retiringClose = btRetiringClose;
        btRetiringClose = null;
        pendingExclWrite = pendingExclusiveWrite;
        pendingExclusiveWrite = null;
        System.Threading.Volatile.Write(ref pendingExclusiveWriteTick, 0);
        writeCtsToDispose = writeTimeout;
        writeTimeout = null;
        if (writeCtsToDispose != null)
        {
            try { writeCtsToDispose.Cancel(); } catch { }
        }
    }

    System.Threading.Tasks.Task? TakePendingFeatureOp()
    {
        lock (featureOpGate)
        {
            var t = pendingFeatureOp;
            pendingFeatureOp = null;
            return t;
        }
    }

    static void FinalizeWriteCleanup(
        System.Collections.Generic.List<System.Threading.Tasks.Task> pendingBtTasks,
        System.Threading.CancellationTokenSource? btCtsToDispose,
        System.Threading.Tasks.Task? pendingExclWrite,
        System.Threading.CancellationTokenSource? writeCtsToDispose,
        System.Threading.Tasks.Task? retiringDrain)
    {
        ObserveTask(retiringDrain);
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
            exclusiveReadBuf = null;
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
        var earlyRetiringClose = btRetiringClose;
        var featureOp = TakePendingFeatureOp();
        var asyncCopy = btAsyncStream;
        if (asyncCopy != null && !ReferenceEquals(asyncCopy, exclusive))
        {
            try { asyncCopy.Dispose(); }
            catch (ObjectDisposedException) { }
            catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
        }
        try { shared?.Dispose(); }
        catch (ObjectDisposedException) { }
        catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
        try { exclusive?.Dispose(); }
        catch (ObjectDisposedException) { }
        catch { System.Threading.Volatile.Write(ref disposeCloseFailed, 1); }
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
            FinalizeWriteCleanup(pendingBtTasks, btCtsToDispose, pendingExclWrite, writeCtsToDispose, retiringDrain);
            // Re-check featureOpGate once after primary handles closed in case a feature op timed out concurrently.
            featureOp = CombineRetiringDrain(featureOp, TakePendingFeatureOp());
            var allPendingClose = CombineRetiringDrain(
                CombineRetiringDrain(earlyRetiringClose, retiringClose),
                featureOp);
            bool settled = WaitTaskBounded(allPendingClose, BtRetiringCloseWaitMs);
            if (!settled) unsettledCleanupTask = allPendingClose;
            System.Threading.Volatile.Write(ref disposeHandlesSettled, settled ? 1 : 0);
        }
        else
        {
            // Dispose() timed out acquiring writeGate: cannot confirm late handles/retiring closes settled.
            // Mark unsettled and expose deferredCleanupTask so Engine guards both release AND next acquisition cycle.
            System.Threading.Volatile.Write(ref disposeHandlesSettled, 0);
            var earlyPending = CombineRetiringDrain(earlyRetiringClose, featureOp);
            WaitTaskBounded(earlyPending, Math.Min(120, BtRetiringCloseWaitMs));
            var deferredCleanup = System.Threading.Tasks.Task.Run(async () =>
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
                FinalizeWriteCleanup(pendingBtTasks, btCtsToDispose, pendingExclWrite, writeCtsToDispose, retiringDrain);
                var lateFeature = TakePendingFeatureOp();
                var rem = CombineRetiringDrain(retiringClose, lateFeature);
                if (rem != null)
                {
                    try { await rem.ConfigureAwait(false); } catch { }
                }
            });
            ObserveTask(deferredCleanup);
            unsettledCleanupTask = CombineRetiringDrain(earlyPending, deferredCleanup);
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
    public static int RawForegroundPid(){
        var hwnd=GetForegroundWindow();
        if(hwnd==IntPtr.Zero || GetWindowThreadProcessId(hwnd,out int id)==0 || id<=0)return 0;
        return id;
    }
    public static int ForegroundPid(){
        int id=RawForegroundPid();
        return id==Environment.ProcessId?0:id;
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
