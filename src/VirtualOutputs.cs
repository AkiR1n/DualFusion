using System;
using System.Buffers.Binary;
using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using HIDMaestro;

namespace DualFusion;

static class SonyReport
{
    // XInput uses signed Y-up axes, Sony uses unsigned Y-down axes.
    public static byte Axis(int n)=>(byte)Math.Clamp((n+32768)>>8,0,255);
    public static ushort Buttons(Output o)
    {
        int x=o.Buttons;
        int h=(x&12)==12?0:x&12,v=(x&3)==3?0:x&3;
        int hat=(h|v) switch {1=>0,9=>1,8=>2,10=>3,2=>4,6=>5,4=>6,5=>7,_=>8};
        return (ushort)(hat | ((x&0x4000)>>10) | ((x&0x3000)>>7) | ((x&0x8000)>>8)
            | (x&0x300) | (o.LT>0?0x400:0) | (o.RT>0?0x800:0)
            | ((x&32)<<7) | ((x&16)<<9) | ((x&192)<<8));
    }
    public static byte Special(Output o,bool touch)=>(byte)(((o.Buttons>>10)&1)|(touch?2:0));
    public static void Pack(Span<byte> data,Output o,ReadOnlySpan<byte> raw,bool edge,byte sequence,bool touch)
    {
        // Strip the Bluetooth transport byte and CRC. USB and enhanced BT share the common body.
        bool full=(raw.Length==64 && raw[0]==0x01) || (raw.Length==78 && raw[0]==0x31 && Frame.IsGamepadBt31Header(raw[1]));
        if(full)raw.Slice(raw[0]==0x31?2:1,63).CopyTo(data);
        else {data.Clear();data[32]=data[36]=128;data[52]=0x20;}
        data[0]=Axis(o.LX);data[1]=Axis(-o.LY);data[2]=Axis(o.RX);data[3]=Axis(-o.RY);
        data[4]=o.LT;data[5]=o.RT;data[6]=sequence;
        ushort b=Buttons(o);
        data[7]=(byte)b;data[8]=(byte)(b>>8);
        data[9]=(byte)(Special(o,touch)|(data[9]&(edge?0xf4:4)));
        data[10]=0;
    }

    static void PackDs4TouchSlot(ReadOnlySpan<byte> ds5Slot4, Span<byte> ds4Slot4)
    {
        if (ds5Slot4.Length < 4 || (ds5Slot4[0] & 0x80) != 0)
        {
            ds4Slot4[0] = (byte)(0x80 | (ds5Slot4.Length > 0 ? (ds5Slot4[0] & 0x7F) : 0));
            ds4Slot4[1] = 0;
            ds4Slot4[2] = 0;
            ds4Slot4[3] = 0;
            return;
        }
        int x = Math.Clamp(ds5Slot4[1] | ((ds5Slot4[2] & 0x0F) << 8), 0, 1919);
        int y5 = Math.Clamp((ds5Slot4[2] >> 4) | (ds5Slot4[3] << 4), 0, 1079);
        // DualSense touchpad is 1920x1080 while DualShock 4 touchpad is 1920x943 (0..942).
        int y4 = Math.Clamp((y5 * 942 + 539) / 1079, 0, 942);
        ds4Slot4[0] = (byte)(ds5Slot4[0] & 0x7F);
        ds4Slot4[1] = (byte)(x & 0xFF);
        ds4Slot4[2] = (byte)(((x >> 8) & 0x0F) | ((y4 & 0x0F) << 4));
        ds4Slot4[3] = (byte)((y4 >> 4) & 0xFF);
    }

    // Packs a 63-byte ViGEmBus DS4_REPORT_EX USB payload (sticks, triggers, buttons, 6-axis Gyro/Accel,
    // 5.33us sensor timestamp, battery status, and 2-finger Touchpad coordinates scaled from DualSense).
    public static void PackDs4Ex(Span<byte> dst63, Output o, ReadOnlySpan<byte> raw, byte counter, bool touch)
    {
        dst63.Clear();
        dst63[0] = Axis(o.LX);
        dst63[1] = Axis(-o.LY);
        dst63[2] = Axis(o.RX);
        dst63[3] = Axis(-o.RY);
        ushort buttons = Buttons(o);
        dst63[4] = (byte)buttons;
        dst63[5] = (byte)(buttons >> 8);
        dst63[6] = (byte)((Special(o, touch) & 0x03) | ((counter & 0x3F) << 2));
        dst63[7] = o.LT;
        dst63[8] = o.RT;

        bool full = (raw.Length == 64 && raw[0] == 0x01) || (raw.Length == 78 && raw[0] == 0x31 && Frame.IsGamepadBt31Header(raw[1]));
        if (full)
        {
            var body = raw.Slice(raw[0] == 0x31 ? 2 : 1, 63);
            // DualSense SensorTimestamp (0.333us ticks) >> 4 = exact DS4 wTimestamp (5.333us ticks).
            uint ds5Ts = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(27, 4));
            BinaryPrimitives.WriteUInt16LittleEndian(dst63.Slice(9, 2), (ushort)(ds5Ts >> 4));
            dst63[11] = 0x20; // nominal sensor temperature byte
            // Copy 6-axis IMU directly (GyroX/Y/Z + AccelX/Y/Z: 12 bytes, identical Sony PlayStation frame).
            body.Slice(15, 12).CopyTo(dst63.Slice(12, 12));
            // Battery level (0..10) + cable bit (0x10); per Linux hid-playstation.c DS4_BATTERY_STATUS_FULL = 11 (0x0B) -> 0x1B when full.
            byte power = body[52];
            int status = (power >> 4) & 0x0F;
            int lvl = Math.Clamp(power & 0x0F, 0, 10);
            bool cable = raw[0] != 0x31 || status is 1 or 2;
            int ds4Lvl = status == 2 ? 11 : lvl;
            dst63[29] = (byte)((cable ? 0x10 : 0) | ds4Lvl);
            // Active 2-finger touchpad packet
            dst63[32] = 1;
            dst63[33] = body[40]; // touch packet counter
            PackDs4TouchSlot(body.Slice(32, 4), dst63.Slice(34, 4));
            PackDs4TouchSlot(body.Slice(36, 4), dst63.Slice(38, 4));
        }
        else
        {
            dst63[11] = 0x20;
            dst63[29] = 0x1B; // USB connected, full battery
            dst63[32] = 1;
            dst63[34] = 0x80;
            dst63[38] = 0x80;
        }
        // Mark previous touch history slots inactive (bTouchPacketsN = 1).
        dst63[43] = 0x80;
        dst63[47] = 0x80;
        dst63[52] = 0x80;
        dst63[56] = 0x80;
    }
}

sealed class DualShock : ITarget
{
    readonly ViGEmClient client=new();
    readonly IDualShock4Controller pad;
    readonly byte[] rawEx=new byte[63];
    byte reportCounter;
    bool useRawEx=true;
    volatile int motors;
    public int Motors=>motors;
    readonly Thread feedback;
    volatile bool closing;
    int disposedFlag;
    int cleanupParticipants;
    void CompleteClientCleanup(){
        // Dispose ViGEmClient ONLY after both Dispose() and the feedback thread have finished touching pad/client.
        if(Interlocked.Increment(ref cleanupParticipants)==2){
            try{client.Dispose();}catch{}
        }
    }
    void Feedback(){
        try{
            while(!closing){
                var bytes=pad.AwaitRawOutputReport(100,out bool timedOut);
                if(timedOut)continue;
                var report=bytes as byte[] ?? System.Linq.Enumerable.ToArray(bytes);
                // ViGEm DS4 USB output report 0x05 has small / large motors at offsets 4 / 5.
                if(report.Length>=6 && report[0]==5 && (report[1]&1)!=0)motors=(report[5]<<8)|report[4];
            }
        }catch(Exception e){if(!closing)Log.Write("DS4 反馈："+e.Message);}
        finally{
            motors=0;
            CompleteClientCleanup();
        }
    }
    public DualShock(){
        try{
            pad=client.CreateDualShock4Controller();
            pad.AutoSubmitReport=false;
            pad.Connect();
            Submit(default);
            feedback=new Thread(Feedback){IsBackground=true,Name="DS4 feedback"};
            feedback.Start();
        }catch{client.Dispose();throw;}
    }
    public void Submit(Output o,ReadOnlySpan<byte> raw=default,bool touch=false){
        if(useRawEx){
            try{
                SonyReport.PackDs4Ex(rawEx,o,raw,reportCounter++,touch);
                pad.SubmitRawReport(rawEx);
                return;
            }catch(Exception e){
                useRawEx=false;
                Log.Write("DS4 扩展报告回退基础模式（触控/陀螺仪需 ViGEmBus 1.17+）："+e.Message);
            }
        }
        pad.LeftThumbX=SonyReport.Axis(o.LX);pad.LeftThumbY=SonyReport.Axis(-o.LY);
        pad.RightThumbX=SonyReport.Axis(o.RX);pad.RightThumbY=SonyReport.Axis(-o.RY);
        pad.LeftTrigger=o.LT;pad.RightTrigger=o.RT;
        pad.SetButtonsFull(SonyReport.Buttons(o));
        pad.SetSpecialButtonsFull(SonyReport.Special(o,touch));
        pad.SubmitReport();
    }
    public void Dispose(){
        if(Interlocked.Exchange(ref disposedFlag,1)!=0)return;
        closing=true;
        try{
            try{Submit(default);}catch{}
            try{pad.Disconnect();}catch{}
            try{
                if(!feedback.Join(600))
                    Log.Write("DS4 反馈线程关闭超时（将在后台安全释放 ViGEmClient）");
            }catch{}
        }finally{
            motors=0;
            CompleteClientCleanup();
        }
    }
}

sealed class VirtualSense : ITarget
{
    readonly HMContext context;
    readonly HMController pad;
    readonly bool edge;
    readonly bool composite;
    byte sequence;
    volatile int motors;
    public int Motors=>motors;
    public bool IsComposite => composite;
    public HMUsbAudio? UsbAudio => composite ? pad.UsbAudio : null;
    public delegate void HidOutputHandler(ReadOnlySpan<byte> body47);
    public event HidOutputHandler? FullOutputReceived;

    static readonly bool cachedElevated = QueryCurrentProcessElevated();
    static bool QueryCurrentProcessElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }
    public static bool Elevated => cachedElevated;
    public static bool IsUsbipAvailable()
    {
        try { return HMContext.IsUsbipBackendAvailable; }
        catch { return false; }
    }
    public static bool IsVigemAvailable()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ViGEmBus");
            return key != null;
        }
        catch { return false; }
    }
    public static bool IsBaseDriverInstalled()
    {
        try
        {
            using var ctx = new HMContext();
            return ctx.IsDriverInstalled;
        }
        catch { return false; }
    }
    public static bool CheckPrerequisites(bool composite, out string? error, bool isBluetooth = false, bool isStoreBuild = false)
    {
        bool usbip = IsUsbipAvailable();
        if (!Elevated)
        {
            error = usbip
                ? L.T("DS5 / DSE 需要管理员权限运行（已检测到 USB/IP 驱动，请以管理员身份启动）。",
                      "DS5 / DSE requires Administrator privileges (USB/IP driver detected; run DualFusion as administrator).")
                : isStoreBuild
                    ? L.T("DS5 / DSE 需要安装 USB/IP 驱动并以管理员权限运行，请在「设置 → 驱动」查看安装入口。",
                          "DS5 / DSE requires the USB/IP driver and Administrator privileges. See Settings → Drivers.")
                    : L.T("DS5 / DSE 需要管理员权限，首次使用请在「设置 → 驱动」安装驱动。",
                          "DS5 / DSE requires Administrator privileges. Install the driver in Settings → Drivers first.");
            return false;
        }
        if (composite)
        {
            if (!usbip)
            {
                error = isBluetooth
                    ? L.T("蓝牙完整触觉/音频需要安装 USB/IP 驱动，请在「设置 → 驱动」一键安装。",
                          "Bluetooth full haptics/audio requires the USB/IP driver. Install it in Settings → Drivers.")
                    : L.T("虚拟复合 DS5 需要安装 USB/IP 驱动，请在「设置 → 驱动」安装后重试。",
                          "Virtual composite DS5 requires the USB/IP driver. Install it in Settings → Drivers.");
                return false;
            }
            error = null;
            return true;
        }
        if (isStoreBuild)
        {
            error = L.T("Microsoft Store 版虚拟 DS5 需要安装 USB/IP 驱动，请在「设置 → 驱动」打开 USB/IP ↗ 安装。",
                        "Microsoft Store edition requires the USB/IP driver for virtual DS5. Open USB/IP ↗ in Settings → Drivers.");
            return false;
        }
        if (!IsBaseDriverInstalled())
        {
            error = L.T("未检测到 HIDMaestro 基础驱动或 USB/IP 驱动，请在「设置 → 驱动」安装后重试。",
                        "Neither HIDMaestro base driver nor USB/IP driver was detected. Install one in Settings → Drivers.");
            return false;
        }
        error = null;
        return true;
    }
    public static void InstallUsbip(Action<string>? progress = null)
    {
        if (!Elevated) throw new IOException(L.T("安装蓝牙全功能驱动（USB/IP）需要管理员权限。", "Installing the BT full-features driver (USB/IP) requires Administrator privileges."));
        HMContext.InstallUsbipBackend(progress ?? (_ => { }));
    }
    public static HMProfile Persona(HMContext context,bool edge,bool composite=false){
        string id = composite
            ? (edge ? "dualsense-edge-composite" : "dualsense-composite")
            : (edge ? "dualsense-edge" : "dualsense");
        var profile=context.GetProfile(id);
        if(profile==null || profile.VendorId!=0x054c || profile.ProductId!=(edge?0x0df2:0x0ce6))
            throw new IOException(L.T("HIDMaestro 设备描述不匹配","HIDMaestro device profile mismatch"));
        return profile;
    }
    // HIDMaestro already separates ReportId (2) into packet.ReportId, leaving raw payload bytes (47B for DualSense, 63B for DualSense Edge).
    // Only strip a leading report-ID 0x02 byte when the buffer actually carries a report-ID-prefixed USB report (48B DS5 or 64B Edge/padded);
    // never strip byte 0 from a 47-byte DS5 or 63-byte Edge payload whose valid_flag0 happens to equal 0x02 (HAPTICS_SELECT)!
    internal static ReadOnlySpan<byte> ExtractUsbOutputBody(ReadOnlySpan<byte> rawData, bool edge)
    {
        if ((rawData.Length == 48 || rawData.Length == 64) && rawData[0] == 2)
            return rawData[1..];
        return rawData;
    }

    public VirtualSense(bool edge,bool composite=false){
        if(!Elevated)throw new IOException(IsUsbipAvailable()
            ? L.T("DS5 / DSE 需要管理员权限运行（已检测到 USB/IP 驱动，请以管理员身份启动）。","DS5 / DSE requires Administrator privileges (USB/IP driver detected; run as administrator).")
            : L.T("DS5 / DSE 需要管理员权限，首次使用请在「设置 → 驱动」安装驱动。","DS5 / DSE requires Administrator privileges. Install driver in Settings → Drivers first."));
        this.edge=edge;
        this.composite=composite;
        context=new();
        try{
            if(composite){
                if(!HMContext.IsUsbipBackendAvailable)
                    throw new IOException(L.T("虚拟复合 DS5 需要安装 USB/IP 驱动，请在「设置 → 驱动」安装后重试。","Virtual composite DS5 requires the USB/IP driver. Install it in Settings → Drivers."));
            }else if(StoreEnv.IsStoreBuild){
                throw new IOException(L.T("Microsoft Store 版虚拟 DS5 需要安装 USB/IP 驱动，请在「设置 → 驱动」打开 USB/IP ↗ 安装。","Microsoft Store edition requires the USB/IP driver for virtual DS5. Open USB/IP ↗ in Settings → Drivers."));
            }else if(!context.IsDriverInstalled){
                throw new IOException(L.T("未检测到 HIDMaestro 基础驱动或 USB/IP 驱动，请在「设置 → 驱动」安装后重试。","Neither HIDMaestro base driver nor USB/IP driver was detected. Install one in Settings → Drivers."));
            }
            context.LoadDefaultProfiles();
            pad=context.CreateController(Persona(context,edge,composite));
            pad.OutputReceived+=(_,packet)=>{
                if(packet.ReportId!=2 || packet.Source!=HMOutputSource.HidOutput)return;
                var body=ExtractUsbOutputBody(packet.Data.Span, edge);
                if(body.Length>=4 && Reports.IsClassicRumbleCommand(body))motors=(body[3]<<8)|body[2];
                else if(body.Length>=4 && Reports.IsAudioHapticsRestore(body))motors=0;
                if(body.Length>=4){
                    FullOutputReceived?.Invoke(body.Length > 47 ? body[..47] : body);
                }
            };
            Submit(default);
        }catch{try{context.Dispose();}catch{}throw;}
    }
    public void Submit(Output o,ReadOnlySpan<byte> raw=default,bool touch=false){
        Span<byte> data=stackalloc byte[63];
        SonyReport.Pack(data,o,raw,edge,sequence++,touch);
        pad.SubmitRawReport(data);
    }
    public void Dispose(){
        try{Submit(default);}finally{context.Dispose();}
    }
}

sealed class XboxOneGip : IImpulseTarget
{
    internal struct MotorChannel
    {
        public int Level;
        public long StartMs;
        public int OnMs;
        public int OffMs;
        public int Cycles; // 0 = continuous up to 10s safety watchdog
    }

    static long nextGeneration;
    readonly HMContext context;
    readonly HMController pad;
    readonly byte[] state15 = new byte[15];
    readonly object motorGate = new();
    readonly long generation = Interlocked.Increment(ref nextGeneration);
    readonly ushort vendorId, productId;
    readonly int preExistingXInputCount;
    MotorChannel leftMain, rightMain, leftTrig, rightTrig;
    long leftTriggerRxPackets, rightTriggerRxPackets;
    int handshakeObserved;
    int disposedFlag;

    public ImpulseTriggerTelemetry GetImpulseTelemetry() => new(
        generation,
        vendorId,
        productId,
        preExistingXInputCount,
        Volatile.Read(ref handshakeObserved) != 0,
        Interlocked.Read(ref leftTriggerRxPackets),
        Interlocked.Read(ref rightTriggerRxPackets));

    internal static int EvaluateMotor(ref MotorChannel ch, long nowMs)
    {
        if (ch.Level <= 0 || ch.OnMs <= 0) return 0;
        long elapsed = nowMs - ch.StartMs;
        if (elapsed < 0) return ch.Level;
        int period = ch.OnMs + ch.OffMs;
        if (period <= 0) { ch.Level = 0; return 0; }
        long totalMs = ch.Cycles <= 0
            ? 30_000L
            : Math.Min(30_000L, (long)ch.Cycles * period - ch.OffMs);
        if (elapsed >= totalMs)
        {
            ch.Level = 0;
            return 0;
        }
        if (ch.OffMs > 0 && (elapsed % period) >= ch.OnMs)
            return 0;
        return ch.Level;
    }

    internal static MotorChannel MakeMotorChannel(int level, byte duration, byte delay, byte repeat, long nowMs)
    {
        int clamped = Math.Clamp(level, 0, 100);
        if (clamped == 0 || duration == 0) return default;
        return new MotorChannel
        {
            Level = clamped,
            StartMs = nowMs,
            OnMs = duration * 10,
            OffMs = delay * 10,
            // Per Linux xone & Windows xboxgip.sys: 0xEB / 0xFF signal continuous playback (bounded by 30s safety watchdog);
            // finite repeat counts run repeat + 1 cycles.
            Cycles = repeat is 0xEB or 0xFF ? 0 : repeat + 1
        };
    }

    public int Motors
    {
        get
        {
            long now = Environment.TickCount64;
            lock (motorGate)
            {
                int lm = EvaluateMotor(ref leftMain, now);
                int rm = EvaluateMotor(ref rightMain, now);
                int big = lm * 255 / 100;
                int small = rm * 255 / 100;
                return (big << 8) | small;
            }
        }
    }

    public static bool CanUse(Profile p) =>
        p.Xbox && p.XboxImpulseTriggers && VirtualSense.Elevated && VirtualSense.IsUsbipAvailable();

    // Packs canonical XInput Output into HIDMaestro xbox-one-s-full 15-byte GIP stateBlock.
    // Verified against Microsoft GIP spec H001419 Table 468 & HIDMaestro xbox-one-s-full:
    //   byte 0: bits 2=Start, 3=Back, 4=A, 5=B, 6=X, 7=Y
    //   byte 1: bits 0..3=DPAD U/D/L/R, 4=LB, 5=RB, 6=LS, 7=RS
    //   bytes 2..5: 10-bit LT/RT (0..1023 LE)
    //   bytes 6..13: int16 LX, LY, RX, RY (up positive, identical to XInput)
    //   byte 14: bit 0=Share, bit 1=Guide
    public static void PackState15(Span<byte> dst15, Output o, bool sharePressed = false)
    {
        dst15[..15].Clear();
        ushort b = o.Buttons;
        byte b0 = 0;
        if ((b & 0x0010) != 0) b0 |= 0x04; // Start
        if ((b & 0x0020) != 0) b0 |= 0x08; // Back
        if ((b & 0x1000) != 0) b0 |= 0x10; // A
        if ((b & 0x2000) != 0) b0 |= 0x20; // B
        if ((b & 0x4000) != 0) b0 |= 0x40; // X
        if ((b & 0x8000) != 0) b0 |= 0x80; // Y
        dst15[0] = b0;

        byte b1 = (byte)(b & 0x000F);      // DPAD U/D/L/R
        if ((b & 0x0100) != 0) b1 |= 0x10; // LB
        if ((b & 0x0200) != 0) b1 |= 0x20; // RB
        if ((b & 0x0040) != 0) b1 |= 0x40; // LS
        if ((b & 0x0080) != 0) b1 |= 0x80; // RS
        dst15[1] = b1;

        BinaryPrimitives.WriteUInt16LittleEndian(dst15.Slice(2, 2), (ushort)((o.LT * 1023 + 127) / 255));
        BinaryPrimitives.WriteUInt16LittleEndian(dst15.Slice(4, 2), (ushort)((o.RT * 1023 + 127) / 255));
        BinaryPrimitives.WriteInt16LittleEndian(dst15.Slice(6, 2), o.LX);
        BinaryPrimitives.WriteInt16LittleEndian(dst15.Slice(8, 2), o.LY);
        BinaryPrimitives.WriteInt16LittleEndian(dst15.Slice(10, 2), o.RX);
        BinaryPrimitives.WriteInt16LittleEndian(dst15.Slice(12, 2), o.RY);

        byte b14 = 0;
        if (sharePressed) b14 |= 0x01;
        if ((b & 0x0400) != 0) b14 |= 0x02; // Guide
        dst15[14] = b14;
    }

    // Parses the emitOutput payload generated by HIDMaestro's gip-gamepad.json for
    // GIP 0x09 Direct Motor and GIP 0x05 power-stop:
    //   HIDMaestro splits byte 0 (motorBitmap: 0x08=LT, 0x04=RT, 0x02=LM, 0x01=RM) into packet.ReportId,
    //   leaving 7 bytes in packet.Data: [0]=lt, [1]=rt, [2]=lm, [3]=rm, [4]=duration (10ms), [5]=delay (10ms), [6]=repeat.
    //   Also accepts the 8-byte prefixed layout when data[0] == reportId for compatibility.
    public static bool ParseGipRumble(
        byte reportId,
        ReadOnlySpan<byte> data,
        out byte bitmap,
        out byte lt,
        out byte rt,
        out byte lm,
        out byte rm,
        out byte duration,
        out byte delay,
        out byte repeat)
    {
        bitmap = lt = rt = lm = rm = duration = delay = repeat = 0;
        int off;
        byte bm;
        if (data.Length == 7)
        {
            bm = reportId;
            off = 0;
        }
        else if (data.Length == 8 && data[0] == reportId)
        {
            bm = data[0];
            off = 1;
        }
        else
        {
            return false;
        }
        if (bm == 0 || (bm & 0xF0) != 0) return false;
        // Validate motor intensity (0..100) strictly for channels enabled in bitmap so unmasked padding bytes cannot drop valid packets.
        if (((bm & 0x08) != 0 && data[off] > 100) ||
            ((bm & 0x04) != 0 && data[off + 1] > 100) ||
            ((bm & 0x02) != 0 && data[off + 2] > 100) ||
            ((bm & 0x01) != 0 && data[off + 3] > 100)) return false;
        bitmap = bm;
        lt = (bm & 0x08) != 0 ? data[off] : (byte)0;
        rt = (bm & 0x04) != 0 ? data[off + 1] : (byte)0;
        lm = (bm & 0x02) != 0 ? data[off + 2] : (byte)0;
        rm = (bm & 0x01) != 0 ? data[off + 3] : (byte)0;
        duration = data[off + 4];
        delay = data[off + 5];
        repeat = data[off + 6];
        return true;
    }

    internal static bool ClassifyTriggerReceipt(byte bitmap, byte lt, byte rt, byte duration, out bool leftActive, out bool rightActive)
    {
        leftActive = duration > 0 && (bitmap & 0x08) != 0 && lt > 0;
        rightActive = duration > 0 && (bitmap & 0x04) != 0 && rt > 0;
        return leftActive || rightActive;
    }

    // Translates Xbox One L/R impulse trigger intensities (0..100) into DualSense L2/R2 adaptive pulse (0x26).
    public static TriggerPair? BuildImpulseTriggerPair(int leftImpulse, int rightImpulse, int strengthPct)
    {
        int scale = Math.Clamp(strengthPct, 0, 100);
        int l = Math.Clamp(leftImpulse, 0, 100) * scale / 100;
        int r = Math.Clamp(rightImpulse, 0, 100) * scale / 100;
        if (l <= 2 && r <= 2) return null;

        static TriggerSetting Make(int lvl) => lvl <= 2
            ? new TriggerSetting(TriggerStyle.Off)
            : new TriggerSetting(
                TriggerStyle.Pulse,
                Start: 0,
                Strength: Math.Clamp(12 + lvl * 88 / 100, 12, 100),
                Frequency: Math.Clamp(16 + lvl * 24 / 100, 16, 40));

        return new TriggerPair(true, Make(l), Make(r));
    }

    internal Action<HMOutputPacket>? RawOutputObserver;

    public XboxOneGip()
    {
        if (!VirtualSense.Elevated)
            throw new IOException(L.T("Xbox One 扳机震动模式需要管理员权限。", "Xbox One impulse triggers require Administrator privileges."));
        if (!VirtualSense.IsUsbipAvailable())
            throw new IOException(L.T("Xbox One 扳机震动模式需要安装 USB/IP 驱动。", "Xbox One impulse triggers require the USB/IP driver."));

        preExistingXInputCount = Native.Count();
        context = new HMContext();
        try
        {
            context.LoadDefaultProfiles();
            var profile = context.GetProfile("xbox-one-s-full")
                ?? throw new IOException(L.T("HIDMaestro 缺少 xbox-one-s-full 描述文件。", "HIDMaestro xbox-one-s-full profile not found."));
            vendorId = profile.VendorId;
            productId = profile.ProductId;
            pad = context.CreateController(profile);
            pad.OutputReceived += OnOutputReceived;
            Submit(default);
        }
        catch
        {
            try { context.Dispose(); } catch { }
            throw;
        }
    }

    void OnOutputReceived(object? sender, HMOutputPacket packet)
    {
        if (Volatile.Read(ref disposedFlag) != 0) return;
        if (packet.Data.Length > 0 && (packet.Source == HMOutputSource.HidOutput || packet.ReportId != 0))
            Volatile.Write(ref handshakeObserved, 1);
        RawOutputObserver?.Invoke(packet);
        if (packet.Source != HMOutputSource.HidOutput) return;
        if (!ParseGipRumble(packet.ReportId, packet.Data.Span,
            out byte bitmap, out byte lt, out byte rt, out byte lm, out byte rm,
            out byte duration, out byte delay, out byte repeat))
            return;

        long now = Environment.TickCount64;
        lock (motorGate)
        {
            if (Volatile.Read(ref disposedFlag) != 0) return;
            if ((bitmap & 0x08) != 0) leftTrig = MakeMotorChannel(lt, duration, delay, repeat, now);
            if ((bitmap & 0x04) != 0) rightTrig = MakeMotorChannel(rt, duration, delay, repeat, now);
            if ((bitmap & 0x02) != 0) leftMain = MakeMotorChannel(lm, duration, delay, repeat, now);
            if ((bitmap & 0x01) != 0) rightMain = MakeMotorChannel(rm, duration, delay, repeat, now);
        }
        if (ClassifyTriggerReceipt(bitmap, lt, rt, duration, out bool leftRx, out bool rightRx))
        {
            if (leftRx) Interlocked.Increment(ref leftTriggerRxPackets);
            if (rightRx) Interlocked.Increment(ref rightTriggerRxPackets);
        }
    }

    public (int Left, int Right) GetImpulseTriggers(long nowMs)
    {
        lock (motorGate)
        {
            return (EvaluateMotor(ref leftTrig, nowMs), EvaluateMotor(ref rightTrig, nowMs));
        }
    }

    public void Submit(Output o, ReadOnlySpan<byte> raw = default, bool touch = false)
    {
        if (Volatile.Read(ref disposedFlag) != 0) return;
        PackState15(state15, o);
        pad.SubmitRawReport(state15);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) return;
        RawOutputObserver = null;
        try { pad.OutputReceived -= OnOutputReceived; } catch { }
        lock (motorGate)
        {
            leftMain = default;
            rightMain = default;
            leftTrig = default;
            rightTrig = default;
        }
        try
        {
            PackState15(state15, default);
            pad.SubmitRawReport(state15);
        }
        catch (Exception ex)
        {
            Log.Write("Xbox One GIP 释放中性帧异常：" + ex.Message);
        }
        finally
        {
            try { context.Dispose(); }
            catch (Exception ex) { Log.Write("Xbox One GIP 释放上下文异常：" + ex.Message); }
        }
    }
}

sealed class GuideSwitch
{
    bool held;
    public static bool NeedsShortcut(GuideMethod method,bool? enabled)=>
        method==GuideMethod.GameBar || (method==GuideMethod.Auto && enabled==false);
    // Suppress only Guide. Keep simultaneous buttons, axes and triggers intact.
    public static Output Report(Output mapped,GuideMethod method)=>
        method is GuideMethod.Disabled or GuideMethod.GameBar?mapped with{Buttons=(ushort)(mapped.Buttons&~0x400)}:mapped;
    // The two center values of an 8-bit stick straddle 127.5. Keep both neutral.
    public static Profile Navigation()=>new(){Mode=OutputMode.XInput,Left=1,Right=1,Trigger=0};
    public static bool? SystemEnabled(){
        try{
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\GameBar",
                "UseNexusForGameBarEnabled",null) is int n?n!=0:null;
        }catch(Exception){return null;}
    }
    public bool Pressed(Output mapped,GuideMethod method){
        bool rising=Rising(mapped);
        return method!=GuideMethod.Disabled && rising;
    }
    public bool Rising(Output o){
        bool was=held;
        held=(o.Buttons&0x400)!=0;
        return held && !was;
    }
    public static void Open(){
        ThreadPool.QueueUserWorkItem(_=>{
            try{using var launched=Process.Start(new ProcessStartInfo("ms-gamebar:"){UseShellExecute=true});}
            catch(Exception e){Log.Write("Game Bar: "+e.Message);}
        });
    }
}
