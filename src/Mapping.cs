using System;
using System.Buffers.Binary;

namespace DualFusion;

readonly record struct ImuCalibration(
    bool Valid,
    short GyroPitchBias, float GyroPitchScale,
    short GyroYawBias, float GyroYawScale,
    short GyroRollBias, float GyroRollScale,
    short AccelXBias, float AccelXScale,
    short AccelYBias, float AccelYScale,
    short AccelZBias, float AccelZScale)
{
    public static readonly ImuCalibration Identity = new(false, 0, 1f, 0, 1f, 0, 1f, 0, 1f, 0, 1f, 0, 1f);

    // Parses Sony DualSense / DualSense Edge Feature Report 0x05 (41 bytes) per Linux hid-playstation.c & SDL3 SDL_hidapi_ps5.c.
    // Returns Identity (Valid=false) if report is truncated (<41B), fails BT 0xA3 CRC, or has degenerate/corrupt factory values.
    public static ImuCalibration ParseFeature05(ReadOnlySpan<byte> buf, bool isBluetooth = false)
    {
        if (buf.Length < 41 || buf[0] != 0x05) return Identity;
        if (isBluetooth && BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(37, 4)) != Reports.Crc(0xa3, buf[..37]))
            return Identity;
        short gpBias = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(1, 2));
        short gyBias = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(3, 2));
        short grBias = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(5, 2));
        short gpPlus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(7, 2));
        short gpMinus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(9, 2));
        short gyPlus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(11, 2));
        short gyMinus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(13, 2));
        short grPlus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(15, 2));
        short grMinus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(17, 2));
        short speedPlus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(19, 2));
        short speedMinus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(21, 2));
        short axPlus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(23, 2));
        short axMinus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(25, 2));
        short ayPlus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(27, 2));
        short ayMinus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(29, 2));
        short azPlus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(31, 2));
        short azMinus = BinaryPrimitives.ReadInt16LittleEndian(buf.Slice(33, 2));

        int speed2x = speedPlus + speedMinus;
        int gpDenom = Math.Abs(gpPlus - gpBias) + Math.Abs(gpMinus - gpBias);
        int gyDenom = Math.Abs(gyPlus - gyBias) + Math.Abs(gyMinus - gyBias);
        int grDenom = Math.Abs(grPlus - grBias) + Math.Abs(grMinus - grBias);
        int axRange = axPlus - axMinus;
        int ayRange = ayPlus - ayMinus;
        int azRange = azPlus - azMinus;
        if (speed2x <= 0 || gpDenom <= 0 || gyDenom <= 0 || grDenom <= 0 || axRange <= 0 || ayRange <= 0 || azRange <= 0)
            return Identity;

        // Normalize around nominal DualSense gyro scale (16 LSB/deg/s -> 1024/64 = 16) and accel scale (8192 LSB/g).
        float gpScale = (speed2x * 16.0f) / gpDenom;
        float gyScale = (speed2x * 16.0f) / gyDenom;
        float grScale = (speed2x * 16.0f) / grDenom;
        short axBias = (short)(axPlus - axRange / 2);
        short ayBias = (short)(ayPlus - ayRange / 2);
        short azBias = (short)(azPlus - azRange / 2);
        float axScale = (2.0f * 8192.0f) / axRange;
        float ayScale = (2.0f * 8192.0f) / ayRange;
        float azScale = (2.0f * 8192.0f) / azRange;

        static bool OkBias(short b) => Math.Abs((int)b) <= 1024;
        static bool OkScale(float s) => float.IsFinite(s) && s >= 0.5f && s <= 1.5f;
        if (!OkBias(gpBias) || !OkBias(gyBias) || !OkBias(grBias) ||
            !OkBias(axBias) || !OkBias(ayBias) || !OkBias(azBias) ||
            !OkScale(gpScale) || !OkScale(gyScale) || !OkScale(grScale) ||
            !OkScale(axScale) || !OkScale(ayScale) || !OkScale(azScale))
            return Identity;

        return new ImuCalibration(true,
            gpBias, gpScale, gyBias, gyScale, grBias, grScale,
            axBias, axScale, ayBias, ayScale, azBias, azScale);
    }

    static short ApplyAxis(short raw, short bias, float scale) =>
        (short)Math.Clamp((int)Math.Round((raw - bias) * scale), short.MinValue, short.MaxValue);

    public Frame Apply(Frame f)
    {
        if (!Valid || !f.Full) return f;
        return f with
        {
            Pitch = ApplyAxis(f.Pitch, GyroPitchBias, GyroPitchScale),
            Yaw = ApplyAxis(f.Yaw, GyroYawBias, GyroYawScale),
            Roll = ApplyAxis(f.Roll, GyroRollBias, GyroRollScale),
            AccelX = ApplyAxis(f.AccelX, AccelXBias, AccelXScale),
            AccelY = ApplyAxis(f.AccelY, AccelYBias, AccelYScale),
            AccelZ = ApplyAxis(f.AccelZ, AccelZBias, AccelZScale)
        };
    }
}

readonly record struct Frame(byte LX,byte LY,byte RX,byte RY,byte LT,byte RT,int Bits,short Pitch,short Yaw,int Battery,bool Charging,bool Full,bool BT,int TouchX=-1,int TouchY=-1,int Finger=-1,int TouchX2=-1,int TouchY2=-1,int Finger2=-1,uint SensorTimestamp=0,short Roll=0,short AccelX=0,short AccelY=0,short AccelZ=0,bool HeadphonePlugged=false,byte BatteryStatus=0xFF)
{
    public bool BatteryFull => BatteryStatus == 2;
    public int Contacts=>(Finger>=0?1:0)+(Finger2>=0?1:0);
    static (int id,int x,int y) Contact(ReadOnlySpan<byte> data){
        if((data[0]&128)!=0)return (-1,-1,-1);
        int x=data[1]+((data[2]&15)<<8), y=(data[2]>>4)+(data[3]<<4);
        if(x>1919 || y>1079)return (-1,-1,-1);
        return (data[0],x,y);
    }
    public bool Held(int i) => (Bits & (1<<i))!=0;
    // Real Sony DualSense / DualSense Edge BT 0x31 gamepad input reports carry low-nibble tag 0x01 in byte 1
    // (per Linux HID 0x31 tag 1=gamepad / tag 2=mic patch spec; high nibble carries the rolling BT sequence).
    // Non-gamepad 0x31 sub-frames (e.g., 0x31 0x10 ... audio/mic/DSP sub-packets with tag 0x00, or tag 0x02 mic)
    // MUST be ignored so zeroed/audio payload bytes at offset 9 never decode as D-Pad hat 0 (Up).
    internal static bool IsGamepadBt31Header(byte btHeader) => (btHeader & 0x0F) == 0x01;
    internal static bool IsNonGamepadBt31(ReadOnlySpan<byte> raw) => raw.Length >= 2 && raw[0] == 0x31 && !IsGamepadBt31Header(raw[1]);
    public static bool Parse(ReadOnlySpan<byte> b,out Frame frame)
    {
        frame=default;
        if(b.Length<10 || b[0] is not (1 or 0x31)) return false;
        if(b[0]==1 && b.Length is not (10 or 64 or 78))return false;
        bool bt=b[0]==0x31 || b.Length!=64;
        bool full=b[0]==0x31 || b.Length==64;
        if(b[0]==0x31 && (b.Length!=78 || !IsGamepadBt31Header(b[1]) || BinaryPrimitives.ReadUInt32LittleEndian(b[74..])!=Reports.Crc(0xa1,b[..74])))return false;
        b=b[(b[0]==0x31?2:1)..];
        byte f=b[full?7:4], s=b[full?8:5], t=b[full?9:6];
        int bits=(f>>4) | ((f&15) switch {0=>16,1=>144,2=>128,3=>160,4=>32,5=>96,6=>64,7=>80,_=>0});
        // On BT simple report 0x01 (!full), byte t bits 2..7 are a 6-bit rolling packet counter — never read them as Mute/Edge buttons!
        bits |= ((s&0x30)<<4) | ((s&3)<<10) | ((s&0xc0)<<6) | (full ? (((t&7)<<16) | ((t&0xf0)<<15)) : ((t&3)<<16));
        byte l=b[full?4:7],r=b[full?5:8];
        // Per SDL3 SDL_hidapi_ps5.c: treat asserted digital L2/R2 bits with zero analog values as full press (Edge trigger-lock/simple-report edge cases).
        if(l==0 && (s&0x04)!=0) l=255;
        if(r==0 && (s&0x08)!=0) r=255;
        if(l>0) bits|=1<<14;
        if(r>0) bits|=1<<15;
        // Both slots have an independent activity bit and 7-bit tracking ID.
        var (id,x,y)=full?Contact(b[32..]):(-1,-1,-1);
        var (id2,x2,y2)=full?Contact(b[36..]):(-1,-1,-1);
        if((t&2)!=0){
            if(id>=0)bits|=1<<(x<960?23:24);
            if(id2>=0)bits|=1<<(x2<960?23:24);
        }
        int power=full?b[52]:255;
        bool hpPlugged=full && b.Length>53 && (b[53]&0x01)!=0;
        byte batteryStatus=full?(byte)((power>>4)&0x0F):(byte)0xFF;
        frame=new(b[0],b[1],b[2],b[3],l,r,bits,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[15..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[17..]):(short)0,
            (power>>4) switch {0 or 1=>Math.Min(100,(power&15)*10+5),2=>100,_=>-1},(power>>4)==1,full,bt,x,y,id,x2,y2,id2,
            full?BinaryPrimitives.ReadUInt32LittleEndian(b[27..]):0u,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[19..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[21..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[23..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[25..]):(short)0,
            hpPlugged,
            batteryStatus);
        return true;
    }
}

readonly record struct Output(ushort Buttons,byte LT,byte RT,short LX,short LY,short RX,short RY,int DX=0,int DY=0,int WheelY=0,int WheelX=0,byte MouseButtons=0,bool TouchClick=false);
sealed class Mapper
{
    static readonly int[] Masks=[0,4096,8192,16384,32768,1,2,4,8,32,16,256,512,64,128,0,0,1024];
    double gx,gy,mx,my;
    readonly double[] heldFor=new double[Profile.Sources.Length];
    readonly double[] tapFor=new double[Profile.Sources.Length];
    readonly double[] turboClock=new double[Profile.Sources.Length];
    readonly bool[] rtActive=new bool[2];
    readonly byte[] rtPeak=new byte[2];
    readonly byte[] rtTrough=new byte[2];
    bool gyroToggleOn,gyroKeyWasDown;
    int lastId=-1,lastOtherId=-1,lastX,lastY;
    double vx,vy,carryX,carryY,still;
    double moveCarryX,moveCarryY;
    // Selective lift-off / landing outlier filter state (zero latency on normal pointer motion)
    double ptrVelX,ptrVelY,ptrStill,ptrFingerAge,ptrMoveDt;
    int ptrFingerFrames;
    bool ptrHasPending;
    int ptrPendDx,ptrPendDy,ptrPendFollowX,ptrPendFollowY;
    double ptrPendDt,ptrPendAge;
    // Two-finger smooth scroll state
    bool prevTwoValid;
    int twoId1=-1,twoId2=-1,twoX1,twoY1,twoX2,twoY2;
    double scrollCarryX,scrollCarryY;
    // Touchpad iPod Click Wheel rotary scroll state (Full / Left / Right zone-latched on touchdown)
    bool touchDialLatched;
    int touchDialFingerId=-1;
    bool touchDialAngleValid;
    double touchDialPrevAngle;
    double touchDialScrollCarry;
    // Physical click-and-drag + tap-to-click state
    bool prevPhysClick;
    byte physPressBtn;
    double pressStabilize,releaseStabilize,tapStabilize,doubleTapWindow,clickLockTravel;
    int doubleTapX,doubleTapY,lastTouchX,lastTouchY;
    bool tapActive,tapHadPress,tapDisqualified;
    int tapPeakContacts,tapTravel;
    double tapElapsed;
    byte tapPulseBtn;
    double tapPulseRemaining;

    void StopGlide()=>vx=vy=carryX=carryY=still=0;
    void ClearPendingPointer(bool foldCoherentToTap=false){
        if(foldCoherentToTap && ptrHasPending && (ptrPendFollowX!=0 || ptrPendFollowY!=0)){
            long dot=(long)ptrPendFollowX*ptrPendDx+(long)ptrPendFollowY*ptrPendDy;
            if(dot>=0)tapTravel+=Math.Abs(ptrPendDx)+Math.Abs(ptrPendDy)+Math.Abs(ptrPendFollowX)+Math.Abs(ptrPendFollowY);
        }
        ptrHasPending=false;ptrPendDx=0;ptrPendDy=0;ptrPendFollowX=0;ptrPendFollowY=0;ptrPendDt=0;ptrPendAge=0;
    }
    void ResetPointer(){
        lastId=-1;
        lastOtherId=-1;
        StopGlide();
        moveCarryX=moveCarryY=0;
        ptrVelX=ptrVelY=ptrStill=ptrFingerAge=ptrMoveDt=0;
        ptrFingerFrames=0;
        ClearPendingPointer();
        prevTwoValid=false;
        scrollCarryX=scrollCarryY=0;
        touchDialLatched=false;
        touchDialFingerId=-1;
        touchDialAngleValid=false;
        touchDialScrollCarry=0;
        prevPhysClick=false;
        physPressBtn=0;
        pressStabilize=0;
        releaseStabilize=0;
        tapStabilize=0;
        doubleTapWindow=0;
        doubleTapX=doubleTapY=0;
        lastTouchX=lastTouchY=0;
        clickLockTravel=0;
        tapActive=false;
        tapHadPress=false;
        tapDisqualified=false;
        tapPeakContacts=0;
        tapTravel=0;
        tapElapsed=0;
        tapPulseBtn=0;
        tapPulseRemaining=0;
    }

    internal static bool UsesTouchClickAsMouse(Profile p) =>
        p.TouchMouse
        && p.Keys[17] == 9
        && p.HybridKeys[17] == 0
        && p.Hold[17] < 0
        && p.HoldHybridKeys[17] == 0
        && !(p.Shift > 0 && (p.Alternate[17] >= 0 || p.AltHybridKeys[17] > 0))
        && !p.IsTouchSplit
        && (p.Chords == null || !p.Chords.Exists(c => c.KeyA == 17 || c.KeyB == 17));

    void Pointer(Frame f,Profile p,double dt,ref int dx,ref int dy,out int wheelY,out int wheelX,out byte mouseButtons,bool allowPhysicalClick=true){
        wheelY=0;wheelX=0;mouseButtons=0;
        if(!p.TouchMouse){ResetPointer();return;}

        bool continuous=dt>0 && dt<=.05;
        double safeDt=continuous?dt:0.004;
        bool physClick=allowPhysicalClick && f.Held(17);

        // Age all stabilization deadlines once per report (and expire on timing discontinuities),
        // independent of whether pointer motion is emitted or absorbed by multi-touch/scroll.
        if(!continuous){
            if(tapActive)tapDisqualified=true;
            pressStabilize=0;
            releaseStabilize=0;
            tapStabilize=0;
            doubleTapWindow=0;
            clickLockTravel=0;
            ClearPendingPointer(foldCoherentToTap:true);
        }else{
            if(pressStabilize>0){
                pressStabilize=Math.Max(0,pressStabilize-safeDt);
                if(pressStabilize==0)clickLockTravel=0;
            }
            if(releaseStabilize>0){
                releaseStabilize=Math.Max(0,releaseStabilize-safeDt);
                if(releaseStabilize==0)clickLockTravel=0;
            }
            if(tapStabilize>0){
                tapStabilize=Math.Max(0,tapStabilize-safeDt);
                if(tapStabilize==0){
                    tapTravel+=(int)Math.Round(clickLockTravel);
                    clickLockTravel=0;
                }
            }
            if(doubleTapWindow>0 && f.Contacts!=1)
                doubleTapWindow=Math.Max(0,doubleTapWindow-safeDt);
        }

        // Slot continuity: a contact can move between slot 1 and slot 2 while still on the surface.
        bool second=f.Finger2>=0 && (f.Finger<0 || f.Finger2==lastId);
        int id=second?f.Finger2:f.Finger,x=second?f.TouchX2:f.TouchX,y=second?f.TouchY2:f.TouchY;
        if(id>=0){lastTouchX=x;lastTouchY=y;}

        // Multi-touch cancels single-finger tap anchors & double-tap windows immediately.
        if(f.Contacts>=2){
            if(tapStabilize>0){
                tapTravel+=(int)Math.Round(clickLockTravel);
                tapStabilize=0;
                clickLockTravel=0;
            }
            doubleTapWindow=0;
        }

        // 1. Physical touchpad press -> mouse left/right hold (supports drag-select across full pad).
        if(physClick && !prevPhysClick){
            // Right click when pressing with 2 fingers or in the rightmost 1/3 zone (x >= 1280 of 1920).
            bool rightZone=f.Contacts>=2 || (id>=0 && x>=1280);
            physPressBtn=(byte)(rightZone?2:1);
            pressStabilize=0.130;
            releaseStabilize=0;
            tapStabilize=0;
            doubleTapWindow=0;
            clickLockTravel=0;
            ClearPendingPointer();
            StopGlide();
            moveCarryX=moveCarryY=0;
        }else if(!physClick && prevPhysClick){
            physPressBtn=0;
            pressStabilize=0;
            releaseStabilize=0.080;
            tapStabilize=0;
            doubleTapWindow=0;
            clickLockTravel=0;
            ClearPendingPointer();
            StopGlide();
            moveCarryX=moveCarryY=0;
        }else if(!physClick){
            physPressBtn=0;
            pressStabilize=0;
        }
        prevPhysClick=physClick;

        // 2. Two-finger smooth scroll (only after BOTH fingers were already down on the prior frame,
        //    preserving seamless single-finger slot handoff on the landing frame).
        bool handledTwoFingerScroll=false;
        if(p.TouchTwoFingerScroll && f.Contacts==2 && !physClick && continuous){
            if(prevTwoValid){
                bool directMatch=f.Finger==twoId1 && f.Finger2==twoId2;
                bool swappedMatch=f.Finger==twoId2 && f.Finger2==twoId1;
                if(directMatch || swappedMatch){
                    int curX1=directMatch?f.TouchX:f.TouchX2;
                    int curY1=directMatch?f.TouchY:f.TouchY2;
                    int curX2=directMatch?f.TouchX2:f.TouchX;
                    int curY2=directMatch?f.TouchY2:f.TouchY;
                    int dx1=Math.Clamp(curX1-twoX1,-100,100),dy1=Math.Clamp(curY1-twoY1,-100,100);
                    int dx2=Math.Clamp(curX2-twoX2,-100,100),dy2=Math.Clamp(curY2-twoY2,-100,100);
                    double avgDx=(dx1+dx2)*0.5,avgDy=(dy1+dy2)*0.5;
                    tapTravel+=(int)Math.Round(Math.Abs(avgDx)+Math.Abs(avgDy));

                    // Natural precision-touchpad scroll direction with subtle primary-axis lock.
                    double absX=Math.Abs(avgDx),absY=Math.Abs(avgDy);
                    double effDy=absX>absY*2.4?0:avgDy;
                    double effDx=absY>absX*2.4?0:avgDx;
                    scrollCarryY+=effDy*(120.0/52.0);
                    scrollCarryX-=effDx*(120.0/64.0);
                    if(Math.Abs(scrollCarryY)>=15.0){
                        wheelY=(int)scrollCarryY;
                        scrollCarryY-=wheelY;
                    }
                    if(Math.Abs(scrollCarryX)>=15.0){
                        wheelX=(int)scrollCarryX;
                        scrollCarryX-=wheelX;
                    }
                    StopGlide();
                    moveCarryX=moveCarryY=0;
                    twoX1=curX1;twoY1=curY1;twoX2=curX2;twoY2=curY2;
                    handledTwoFingerScroll=true;
                }
            }
            if(!handledTwoFingerScroll){
                prevTwoValid=true;
                twoId1=f.Finger;twoX1=f.TouchX;twoY1=f.TouchY;
                twoId2=f.Finger2;twoX2=f.TouchX2;twoY2=f.TouchY2;
            }
        }else{
            prevTwoValid=false;
            scrollCarryX=scrollCarryY=0;
        }

        // 3. Single-finger Touchpad iPod Click Wheel rotary scroll (Full / Left / Right zone-latched)
        bool handledSingleFingerDial=false;
        if(!handledTwoFingerScroll && p.TouchDial!=TouchDialMode.Off && f.Contacts==1 && !physClick && id>=0){
            if(id!=touchDialFingerId){
                touchDialFingerId=id;
                touchDialAngleValid=false;
                touchDialScrollCarry=0;
                touchDialLatched=p.TouchDial switch{
                    TouchDialMode.Full=>true,
                    TouchDialMode.Left=>x<760,
                    TouchDialMode.Right=>x>=1160,
                    _=>false
                };
            }
            if(touchDialLatched){
                handledSingleFingerDial=true;
                StopGlide();
                moveCarryX=moveCarryY=0;
                double cx=p.TouchDial switch{TouchDialMode.Left=>380.0,TouchDialMode.Right=>1540.0,_=>960.0};
                double rx=x-cx;
                double ry=(y-540.0)*0.79; // Aspect-normalize DualSense 52x23mm pad so circular motion feels round
                double dist=Math.Sqrt(rx*rx+ry*ry);
                if(dist>=70.0){
                    double angle=Math.Atan2(ry,rx);
                    if(touchDialAngleValid && continuous){
                        double dTheta=angle-touchDialPrevAngle;
                        if(dTheta>Math.PI)dTheta-=2.0*Math.PI;
                        else if(dTheta<-Math.PI)dTheta+=2.0*Math.PI;
                        if(Math.Abs(dTheta)<=1.1){
                            tapTravel+=(int)Math.Round(Math.Abs(dTheta)*Math.Max(dist,80.0));
                            double angVel=Math.Abs(dTheta)/safeDt;
                            double accel=angVel>5.0?Math.Min(2.2,1.0+(angVel-5.0)*0.14):1.0;
                            double sens=Math.Clamp(p.TouchSensitivity,5,250)*0.01;
                            // Clockwise (dTheta > 0) -> scroll DOWN (WheelY < 0); CCW -> scroll UP (WheelY > 0)
                            touchDialScrollCarry-=dTheta*172.0*accel*sens;
                            if(Math.Abs(touchDialScrollCarry)>=15.0){
                                int wy=(int)touchDialScrollCarry;
                                wheelY+=wy;
                                touchDialScrollCarry-=wy;
                            }
                        }
                    }
                    touchDialPrevAngle=angle;
                    touchDialAngleValid=true;
                }else{
                    touchDialAngleValid=false;
                }
            }
        }else{
            touchDialLatched=false;
            touchDialFingerId=-1;
            touchDialAngleValid=false;
            touchDialScrollCarry=0;
        }

        // 4. Single-finger pointer motion, sensitivity scaling, click stabilization, selective lift-off spike suppression, and inertia glide.
        bool glide=continuous && p.TouchInertia>0 && !physClick && f.Contacts<2 && !handledSingleFingerDial;
        if(!glide || (id>=0 && id!=lastId))StopGlide();
        if(handledTwoFingerScroll || handledSingleFingerDial){
            ClearPendingPointer();
            ptrVelX=ptrVelY=ptrStill=ptrFingerAge=ptrMoveDt=0;
            ptrFingerFrames=0;
            pressStabilize=releaseStabilize=tapStabilize=0;
            doubleTapWindow=0;
            clickLockTravel=0;
        }else{
            double sens=Math.Clamp(p.TouchSensitivity,5,250)*0.01;
            if(id>=0 && id==lastId && continuous){
                int rawDx=x-lastX,rawDy=y-lastY;
                ptrFingerAge+=dt;
                ptrFingerFrames++;
                int sx=0,sy=0;
                double effDt=dt;
                bool emitDelta=false;
                bool checkSuspiciousNow=false;

                if(ptrHasPending){
                    // Always check the 16ms confirmation deadline (with FP epsilon tolerance for 16x 0.001s sums)
                    // BEFORE evaluating confirmation on any sample.
                    ptrPendAge+=dt;
                    if(ptrPendAge>0.016001){
                        // Pending outlier expired: fold coherent follow travel for tap classification, discard suspect jump,
                        // and evaluate the current sample independently as fresh motion.
                        ClearPendingPointer(foldCoherentToTap:true);
                        checkSuspiciousNow=true;
                    }else if(rawDx!=0 || rawDy!=0){
                        // Accumulate coherent follow-up movement (including small +1..+2 steps at 1000Hz) from the pending endpoint.
                        ptrPendFollowX+=rawDx;
                        ptrPendFollowY+=rawDy;
                        long dotPend=(long)ptrPendFollowX*ptrPendDx+(long)ptrPendFollowY*ptrPendDy;
                        double pendMag=Math.Sqrt((double)ptrPendDx*ptrPendDx+(double)ptrPendDy*ptrPendDy);
                        double followMag=Math.Sqrt((double)ptrPendFollowX*ptrPendFollowX+(double)ptrPendFollowY*ptrPendFollowY);
                        if(dotPend<0){
                            // Distinguish a true return-to-origin snap-back (e.g. +85 then -83 -> net ~0) from a
                            // substantial orthogonal/new-direction swipe (e.g. +27, +5, then (-6,+40)).
                            int prevFollowX=ptrPendFollowX-rawDx,prevFollowY=ptrPendFollowY-rawDy;
                            bool returnToOrigin=Math.Abs(ptrPendFollowX+ptrPendDx)<=24 && Math.Abs(ptrPendFollowY+ptrPendDy)<=24;
                            if(!returnToOrigin){
                                if((long)prevFollowX*ptrPendDx+(long)prevFollowY*ptrPendDy>=0)
                                    tapTravel+=Math.Abs(ptrPendDx)+Math.Abs(ptrPendDy)+Math.Abs(prevFollowX)+Math.Abs(prevFollowY);
                                ClearPendingPointer();
                                checkSuspiciousNow=true;
                            }else{
                                ClearPendingPointer();
                            }
                        }else if(dotPend>0 && followMag>=Math.Max(4.0,pendMag*0.20)){
                            // Meaningful same-direction continuation -> commit held jump + accumulated follow with single-counted elapsed dt.
                            sx=Math.Clamp(ptrPendDx,-100,100)+Math.Clamp(ptrPendFollowX,-100,100);
                            sy=Math.Clamp(ptrPendDy,-100,100)+Math.Clamp(ptrPendFollowY,-100,100);
                            effDt=Math.Min(0.05,ptrPendDt+ptrPendAge);
                            ptrMoveDt=0;
                            emitDelta=true;
                            ClearPendingPointer();
                        }else if(dotPend==0 && followMag>=Math.Max(4.0,pendMag*0.20)){
                            sx=Math.Clamp(ptrPendFollowX,-100,100);
                            sy=Math.Clamp(ptrPendFollowY,-100,100);
                            effDt=Math.Min(0.05,ptrPendAge);
                            ptrMoveDt=0;
                            emitDelta=true;
                            ClearPendingPointer();
                        }
                    }
                }else{
                    checkSuspiciousNow=true;
                }

                if(checkSuspiciousNow){
                    double rawMag=Math.Sqrt((double)rawDx*rawDx+(double)rawDy*rawDy);
                    double recentSpeed=Math.Sqrt(ptrVelX*ptrVelX+ptrVelY*ptrVelY);
                    double stepDt=Math.Min(0.05,ptrMoveDt+dt);
                    double expectedStep=recentSpeed*stepDt;
                    bool inAnchorLock=pressStabilize>0 || releaseStabilize>0 || tapStabilize>0;
                    // Allow genuine progressive breakout while already moving inside an anchor lock without resting,
                    // while keeping full post-rest and sudden-peel lift-off filtering active during stabilization.
                    bool progressiveLockBreakout=inAnchorLock && clickLockTravel>0 && ptrStill<0.028;
                    bool suspicious=false;
                    if(!physClick && rawMag>0){
                        if(ptrFingerFrames==1 && (Math.Abs(rawDx)>=60 || Math.Abs(rawDy)>=60)){
                            suspicious=true;
                        }else if(ptrStill>=0.028 && (Math.Abs(rawDx)>=14 || Math.Abs(rawDy)>=14)){
                            suspicious=true;
                        }else if(progressiveLockBreakout){
                            if(Math.Abs(rawDx)>=60 || Math.Abs(rawDy)>=60)suspicious=true;
                        }else if(ptrFingerAge>0.015){
                            if(recentSpeed<450.0 && (Math.Abs(rawDx)>=24 || Math.Abs(rawDy)>=24)){
                                suspicious=true;
                            }else if(recentSpeed>=450.0 && rawMag>=32.0){
                                double dotVel=rawDx*ptrVelX+rawDy*ptrVelY;
                                double alignedMult=dotVel>0.5*rawMag*recentSpeed?3.8:3.2;
                                if(dotVel<-0.25*rawMag*recentSpeed || rawMag>Math.Max(36.0,expectedStep*alignedMult))
                                    suspicious=true;
                            }
                        }
                    }

                    if(suspicious){
                        ptrHasPending=true;
                        ptrPendDx=rawDx;
                        ptrPendDy=rawDy;
                        ptrPendFollowX=0;
                        ptrPendFollowY=0;
                        ptrPendDt=stepDt; // Consume pre-jump ptrMoveDt exactly once
                        ptrPendAge=0;
                        ptrMoveDt=0;
                        if(rawMag>=28.0)tapDisqualified=true;
                    }else{
                        sx=Math.Clamp(rawDx,-100,100);
                        sy=Math.Clamp(rawDy,-100,100);
                        if(sx!=0 || sy!=0){
                            effDt=stepDt;
                            ptrMoveDt=0;
                        }
                        emitDelta=true;
                    }
                }

                if(emitDelta){
                    int preLockSx=sx,preLockSy=sy;
                    // Suppress capacitive centroid wobble when physically pressing down (130 ms / <=28 units),
                    // releasing the mechanical dome (80 ms / <=24 units), or landing Tap #2 near Tap #1
                    // (160 ms / <=36 units), breaking out immediately on intentional drag/sweeps in any direction.
                    if(pressStabilize>0){
                        clickLockTravel+=Math.Sqrt((double)sx*sx+(double)sy*sy);
                        if(clickLockTravel<=28.0){
                            sx=0;sy=0;
                            moveCarryX=moveCarryY=0;
                        }else{
                            pressStabilize=0;
                            clickLockTravel=0;
                        }
                    }else if(releaseStabilize>0){
                        clickLockTravel+=Math.Sqrt((double)sx*sx+(double)sy*sy);
                        if(clickLockTravel<=24.0){
                            sx=0;sy=0;
                            moveCarryX=moveCarryY=0;
                        }else{
                            releaseStabilize=0;
                            clickLockTravel=0;
                        }
                    }else if(tapStabilize>0){
                        clickLockTravel+=Math.Sqrt((double)sx*sx+(double)sy*sy);
                        if(clickLockTravel<=36.0){
                            sx=0;sy=0;
                            moveCarryX=moveCarryY=0;
                        }else{
                            tapTravel+=(int)Math.Round(clickLockTravel);
                            tapDisqualified=true;
                            tapStabilize=0;
                            clickLockTravel=0;
                        }
                    }

                    tapTravel+=Math.Abs(sx)+Math.Abs(sy);

                    if(sx==0 && sy==0)ptrMoveDt=Math.Min(0.05,ptrMoveDt+effDt);
                    else ptrMoveDt=0;

                    if(Math.Abs(preLockSx)<=1 && Math.Abs(preLockSy)<=1){
                        ptrStill+=dt;
                        if(ptrStill>=0.040){ptrVelX=0;ptrVelY=0;}
                    }else{
                        ptrStill=0;
                        if(Math.Abs(sx)>1 || Math.Abs(sy)>1){
                            double vGain=1.0-Math.Exp(-effDt/0.020);
                            ptrVelX+=(sx/effDt-ptrVelX)*vGain;
                            ptrVelY+=(sy/effDt-ptrVelY)*vGain;
                        }
                    }

                    if(p.TouchSensitivity==100){
                        dx+=sx;dy+=sy;
                    }else{
                        moveCarryX+=sx*sens;
                        moveCarryY+=sy*sens;
                        int mdx=(int)moveCarryX,mdy=(int)moveCarryY;
                        dx+=mdx;dy+=mdy;
                        moveCarryX-=mdx;moveCarryY-=mdy;
                    }
                    if(glide){
                        // Polling-rate-invariant release velocity estimator: do NOT decay on duplicate 0,0 HID polls
                        // (which are already included in effDt of the next real touch update); stop only after true rest.
                        if(sx==0 && sy==0){
                            still+=dt;
                            if(still>=.045)StopGlide();
                        }else{
                            double gain=1-Math.Exp(-effDt/.024);
                            vx+=(sx*sens/effDt-vx)*gain;vy+=(sy*sens/effDt-vy)*gain;
                            still=0;
                        }
                    }
                }
            }else if(id<0 && glide && (vx!=0 || vy!=0)){
                if(tapStabilize>0)tapTravel+=(int)Math.Round(clickLockTravel);
                ClearPendingPointer(foldCoherentToTap:true);
                ptrVelX=ptrVelY=ptrStill=ptrFingerAge=ptrMoveDt=0;
                ptrFingerFrames=0;
                moveCarryX=moveCarryY=0;
                pressStabilize=releaseStabilize=tapStabilize=0;
                clickLockTravel=0;
                double speed=Math.Sqrt(vx*vx+vy*vy);
                if(speed<(lastId>=0?115:9))StopGlide();
                else{
                    double strength=p.TouchInertia*.01;
                    double tau=.035+.25*strength;
                    if(lastId>=0){
                        double scale=Math.Min(1,2800/speed)*Math.Sqrt(strength);
                        vx*=scale;vy*=scale;
                    }
                    // Integrate the exponential over this report, preserving subpixel travel.
                    double decay=Math.Exp(-dt/tau);
                    carryX+=vx*tau*(1-decay);carryY+=vy*tau*(1-decay);
                    vx*=decay;vy*=decay;
                    int px=(int)carryX,py=(int)carryY;
                    dx+=px;dy+=py;carryX-=px;carryY-=py;
                }
            }else{
                ClearPendingPointer(foldCoherentToTap:true);
                ptrVelX=ptrVelY=ptrStill=ptrFingerAge=ptrMoveDt=0;
                ptrFingerFrames=0;
                moveCarryX=moveCarryY=0;
                if(id>=0 && lastId<0 && !physClick && f.Contacts==1 && p.TouchTapClick && doubleTapWindow>0){
                    long nearDx=x-doubleTapX,nearDy=y-doubleTapY;
                    doubleTapWindow=0;
                    releaseStabilize=0;
                    clickLockTravel=0;
                    if(nearDx*nearDx+nearDy*nearDy<=160L*160L)tapStabilize=0.160;
                    else tapStabilize=0;
                }else if(id<0 || id!=lastId){
                    if(tapStabilize>0)tapTravel+=(int)Math.Round(clickLockTravel);
                    // A genuine new finger ID replacement (not a surviving secondary contact from a 2-finger tap)
                    // during an active tap disqualifies the tap so finger swap cannot fake a click.
                    if(id>=0 && lastId>=0 && id!=lastId && id!=lastOtherId && tapActive)
                        tapDisqualified=true;
                    // Keep pressStabilize across a delayed first contact (id<0 && lastId<0 while physClick),
                    // but clear it on lift after contact (lastId>=0) or finger handoff (id!=lastId).
                    if(lastId>=0 || !physClick)pressStabilize=0;
                    releaseStabilize=0;
                    tapStabilize=0;
                    clickLockTravel=0;
                }
            }
        }
        lastId=id;lastOtherId=second?f.Finger:f.Finger2;lastX=x;lastY=y;

        // 4. Tap-to-click gesture (1-finger tap = Left click, 2-finger tap = Right click).
        bool tapJustFired=false;
        if(f.Contacts>0){
            if(!tapActive){
                tapActive=true;
                tapElapsed=0;
                tapPeakContacts=f.Contacts;
                tapTravel=0;
                tapHadPress=physClick;
                tapDisqualified=false;
            }else{
                tapElapsed+=safeDt;
                if(f.Contacts>tapPeakContacts)tapPeakContacts=f.Contacts;
                if(physClick)tapHadPress=true;
            }
        }else{
            if(tapActive){
                tapActive=false;
                if(p.TouchTapClick && !tapHadPress && !tapDisqualified && tapElapsed>=0.025 && tapElapsed<=0.20 && tapTravel<=34){
                    tapPulseBtn=(byte)(tapPeakContacts>=2?2:1);
                    tapPulseRemaining=0.030;
                    tapJustFired=true;
                    if(tapPulseBtn==1){
                        doubleTapWindow=0.400;
                        doubleTapX=lastTouchX;
                        doubleTapY=lastTouchY;
                    }
                }
            }
        }

        byte tapBit=0;
        if(tapPulseRemaining>0){
            if(!tapJustFired)tapPulseRemaining-=safeDt;
            if(tapPulseRemaining>0)tapBit=tapPulseBtn;
            else{tapPulseRemaining=0;tapPulseBtn=0;}
        }
        mouseButtons=(byte)(physPressBtn | tapBit);
    }

    public Output ApplyPointerOnly(Frame f,Profile p,double dt)
    {
        int dx=0,dy=0;
        if (suppressPointerOnResume)
        {
            ResetPointer();
            prevPhysClick = f.Held(17);
            if (f.Contacts > 0) { tapActive = true; tapDisqualified = true; }
            suppressPointerOnResume = false;
        }
        Pointer(f,p,dt,ref dx,ref dy,out int wheelY,out int wheelX,out byte mouseButtons);
        return new(0,0,0,0,0,0,0,dx,dy,wheelY,wheelX,mouseButtons);
    }

    public double PitchBias,YawBias;
    // Links a deferred hold action to its source on the threshold frame.
    public int HoldStarted {get;private set;}
    public int ActiveHybridBits {get;private set;}
    public bool SuppressNativeTouchClick {get;private set;}
    readonly System.Collections.Generic.List<int> activeKeyCodes=new(8);
    readonly System.Collections.Generic.List<int> persistentShortcutCodes=new(8);
    readonly int[] tapKeyCode=new int[Profile.Sources.Length];
    readonly int[] tapPadTarget=new int[Profile.Sources.Length];
    readonly int[] tapHybridCode=new int[Profile.Sources.Length];
    readonly int[] heldPadTarget=new int[Profile.Sources.Length];
    readonly int[] heldHybridCode=new int[Profile.Sources.Length];
    public System.Collections.Generic.IReadOnlyList<int> ActiveKeyCodes=>activeKeyCodes;
    int chordLatchedSources;
    int staleGapHeldMask;
    int pendingHoldMask;
    int heldWasSuppressedMask;
    bool pendingGapLatch;
    int shortcutSuppressMask;
    int kbShortcutSuppressMask;
    int heldWasKbSuppressedMask;
    bool suppressResumePending;
    bool kbSuppressResumePending;
    bool suppressPointerOnResume;
    internal bool HasSuppressedUniversalShortcuts => suppressResumePending || shortcutSuppressMask != 0 || staleGapHeldMask != 0;
    internal bool HasSuppressedKeyboardShortcuts => kbSuppressResumePending || kbShortcutSuppressMask != 0 || swipeKbLockUntilRelease || swipeKbLockResumePending;
    internal bool HasSuppressedShortcuts => HasSuppressedUniversalShortcuts || HasSuppressedKeyboardShortcuts;
    static bool IsKeyboardCode(int code) => code > 0 && !KeyboardOutput.IsMouseKey(code);
    // Touchpad 4-way swipe gesture state (active when TouchSwipe == true && !TouchMouse)
    int swipeFingerId=-1,swipeStartX,swipeStartY;
    double swipeElapsed;
    bool swipeLockUntilRelease;
    bool swipeKbLockUntilRelease;
    bool swipeKbLockResumePending;
    int swipePadTarget,swipeKeyCode;
    double swipePadRemaining,swipeKeyRemaining;
    bool transientReleasePending;

    public bool HasActiveTransientPulse
    {
        get
        {
            if (swipeKeyRemaining > 0 || swipePadRemaining > 0 || transientReleasePending) return true;
            for (int i = 0; i < tapFor.Length; i++) if (tapFor[i] > 0) return true;
            return false;
        }
    }

    public void ArmShortcutSuppressionOnResume()
    {
        suppressResumePending = true;
        suppressPointerOnResume = true;
        swipeFingerId = -1;
        swipeElapsed = 0;
        swipeLockUntilRelease = true;
        swipeKeyCode = 0;
        swipeKeyRemaining = 0;
        transientReleasePending = false;
    }

    void ClearPendingKeyboardTapHoldState()
    {
        heldWasKbSuppressedMask |= pendingHoldMask;
        for (int i = 0; i < tapHybridCode.Length; i++)
        {
            if (IsKeyboardCode(tapHybridCode[i]))
            {
                tapHybridCode[i] = 0;
                if (tapPadTarget[i] == 0) tapFor[i] = 0;
            }
            if (IsKeyboardCode(heldHybridCode[i]))
                heldHybridCode[i] = 0;
        }
        if (IsKeyboardCode(swipeKeyCode))
        {
            swipeKeyCode = 0;
            swipeKeyRemaining = 0;
        }
    }

    public void ArmKeyboardShortcutSuppressionOnResume()
    {
        kbSuppressResumePending = true;
        swipeKbLockResumePending = true;
        ClearPendingKeyboardTapHoldState();
    }

    public void ResetTransientState(bool preserveFingerLock = false, bool suppressHeldOnResume = false)
    {
        Array.Clear(heldFor);
        Array.Clear(tapFor);
        Array.Clear(tapKeyCode);
        Array.Clear(tapPadTarget);
        Array.Clear(tapHybridCode);
        Array.Clear(heldPadTarget);
        Array.Clear(heldHybridCode);
        Array.Clear(turboClock);
        heldWasSuppressedMask = 0;
        heldWasKbSuppressedMask = 0;
        chordLatchedSources = 0;
        if (!preserveFingerLock)
        {
            staleGapHeldMask = 0;
            shortcutSuppressMask = 0;
            kbShortcutSuppressMask = 0;
            suppressResumePending = false;
            kbSuppressResumePending = false;
            suppressPointerOnResume = false;
            swipeKbLockUntilRelease = false;
            swipeKbLockResumePending = false;
        }
        if (suppressHeldOnResume)
        {
            suppressResumePending = true;
            suppressPointerOnResume = true;
        }
        if (preserveFingerLock && pendingHoldMask != 0)
            pendingGapLatch = true;
        else
        {
            pendingHoldMask = 0;
            pendingGapLatch = false;
        }
        activeKeyCodes.Clear();
        persistentShortcutCodes.Clear();
        ActiveHybridBits = 0;
        HoldStarted = 0;
        swipeFingerId = -1;
        swipeElapsed = 0;
        if (!preserveFingerLock) swipeLockUntilRelease = false;
        else swipeLockUntilRelease = true;
        swipePadTarget = 0;
        swipeKeyCode = 0;
        swipePadRemaining = 0;
        swipeKeyRemaining = 0;
        transientReleasePending = false;
        ResetPointer();
    }

    public System.Collections.Generic.IReadOnlyList<int> AdvanceIdleShortcuts(double dt)
    {
        // Preserve continuous held shortcuts (chords / normal / shift / hold keys) while expiring ONLY timed pulses!
        activeKeyCodes.Clear();
        for (int i = 0; i < persistentShortcutCodes.Count; i++)
            activeKeyCodes.Add(persistentShortcutCodes[i]);
        if (dt <= 0) return activeKeyCodes;
        if (dt > 0.1)
        {
            swipeFingerId = -1;
            swipeElapsed = 0;
        }
        bool anyTransientActive = false;
        if (swipeKeyRemaining > 0)
        {
            swipeKeyRemaining -= dt;
            if (swipeKeyRemaining > 0 && swipeKeyCode > 0)
            {
                activeKeyCodes.Add(swipeKeyCode);
                anyTransientActive = true;
            }
            else
            {
                swipeKeyRemaining = 0;
                swipeKeyCode = 0;
            }
        }
        if (swipePadRemaining > 0)
        {
            swipePadRemaining -= dt;
            if (swipePadRemaining <= 0) { swipePadRemaining = 0; swipePadTarget = 0; }
        }
        for (int i = 0; i < tapFor.Length; i++)
        {
            if (tapFor[i] > 0)
            {
                tapFor[i] -= dt;
                if (tapFor[i] > 0 && tapKeyCode[i] > 0)
                {
                    activeKeyCodes.Add(tapKeyCode[i]);
                    anyTransientActive = true;
                }
                else
                {
                    tapFor[i] = 0;
                    tapKeyCode[i] = 0;
                }
            }
        }
        transientReleasePending = anyTransientActive;
        return activeKeyCodes;
    }

    static void ApplyGamepadTarget(int target, int analogValue, bool isXbox, ref int btn, ref int lt, ref int rt, ref int stickDirMask, ref bool touchClick)
    {
        if (target <= 0) return;
        if (!GamepadCombo.IsCombo(target))
        {
            if (target == 15) lt = Math.Max(lt, analogValue);
            else if (target == 16) rt = Math.Max(rt, analogValue);
            else if (analogValue >= 128 && target < Masks.Length) btn |= Masks[target];
            return;
        }
        // Multi-button gamepad combos activate atomically once the source reaches the digital threshold (>= 128).
        if (analogValue < 128) return;
        int mask = GamepadCombo.MaskOf(target);
        int digital = mask & GamepadCombo.DigitalMaskBits;
        while (digital != 0)
        {
            int t = System.Numerics.BitOperations.TrailingZeroCount((uint)digital);
            digital &= digital - 1;
            if (t < Masks.Length) btn |= Masks[t];
        }
        if ((mask & (1 << GamepadCombo.TargetLT)) != 0) lt = 255;
        if ((mask & (1 << GamepadCombo.TargetRT)) != 0) rt = 255;
        int stickBits = (mask >> GamepadCombo.TargetStickUp) & 0x0F;
        if (stickBits != 0) stickDirMask |= stickBits;
        if (!isXbox && (mask & (1 << GamepadCombo.TargetTouchClick)) != 0) touchClick = true;
    }

    void UpdateTouchSwipe(Frame f, Profile p, double dt, bool isXbox, ref int btn, ref int lt, ref int rt, ref int stickDirMask, ref bool touchClick, bool touchClickSuppressed = false, bool suppressKeyboardSwipes = false)
    {
        double pulseDt = dt > 0 ? dt : 0.004;
        bool gapStale = dt > 0.1;
        if (p.TouchMouse || !p.TouchSwipe)
        {
            swipeFingerId = -1;
            swipeElapsed = 0;
            swipeLockUntilRelease = false;
            swipePadTarget = 0;
            swipeKeyCode = 0;
            swipePadRemaining = 0;
            swipeKeyRemaining = 0;
            return;
        }
        if (gapStale)
        {
            // Stale report gap (>100 ms): expire leftover swipe origin & pulses; if a finger is still down, require full lift-off.
            swipeFingerId = -1;
            swipeElapsed = 0;
            swipePadTarget = 0;
            swipeKeyCode = 0;
            swipePadRemaining = 0;
            swipeKeyRemaining = 0;
            if (f.Contacts > 0) swipeLockUntilRelease = true;
        }

        // Support a sole finger occupying either Touch slot 1 or Touch slot 2 seamlessly.
        bool hasSlot1 = f.Finger >= 0;
        bool hasSlot2 = f.Finger2 >= 0;
        int fid = hasSlot1 ? f.Finger : hasSlot2 ? f.Finger2 : -1;
        int fx = hasSlot1 ? f.TouchX : f.TouchX2;
        int fy = hasSlot1 ? f.TouchY : f.TouchY2;
        bool padClicked = f.Held(17) || touchClickSuppressed;
        bool swipeJustFired = false;

        if (f.Contacts == 0 || fid < 0)
        {
            swipeFingerId = -1;
            swipeElapsed = 0;
            swipeLockUntilRelease = false;
        }
        else if (f.Contacts > 1 || padClicked)
        {
            // Multi-touch or physical touchpad click locks out swipe until all fingers physically lift off.
            swipeFingerId = -1;
            swipeElapsed = 0;
            swipeLockUntilRelease = true;
        }
        else if (!swipeLockUntilRelease)
        {
            if (fid != swipeFingerId)
            {
                swipeFingerId = fid;
                swipeStartX = fx;
                swipeStartY = fy;
                swipeElapsed = 0;
            }
            else
            {
                swipeElapsed += pulseDt;
                if (swipeElapsed > 0.45)
                {
                    swipeFingerId = -1;
                    swipeLockUntilRelease = true;
                }
                else
                {
                    int ddx = fx - swipeStartX;
                    int ddy = fy - swipeStartY;
                    int absX = Math.Abs(ddx);
                    int absY = Math.Abs(ddy);
                    int dir = -1;
                    if (absX >= 280 && absX >= absY * 1.8) dir = ddx < 0 ? 2 : 3;
                    else if (absY >= 240 && absY >= absX * 1.8) dir = ddy < 0 ? 0 : 1;
                    if (dir >= 0)
                    {
                        swipeLockUntilRelease = true;
                        swipeFingerId = -1;
                        int k = p.TouchSwipeKeys != null && dir < p.TouchSwipeKeys.Length ? p.TouchSwipeKeys[dir] : 0;
                        int t = p.TouchSwipeTargets != null && dir < p.TouchSwipeTargets.Length ? p.TouchSwipeTargets[dir] : 0;
                        if (k > 0)
                        {
                            if (!suppressKeyboardSwipes || !IsKeyboardCode(k))
                            {
                                swipeKeyCode = k;
                                swipeKeyRemaining = 0.045;
                                swipeJustFired = true;
                            }
                        }
                        else if (t > 0)
                        {
                            swipePadTarget = t;
                            swipePadRemaining = 0.120;
                            swipeJustFired = true;
                        }
                    }
                }
            }
        }

        if (swipeKeyRemaining > 0 && suppressKeyboardSwipes && IsKeyboardCode(swipeKeyCode))
        {
            swipeKeyRemaining = 0;
            swipeKeyCode = 0;
        }
        if (swipeKeyRemaining > 0)
        {
            // Never deduct pre-swipe frame dt on the trigger frame itself; mark transientReleasePending
            // so even if the final frame drains remaining to 0, Direct mode still schedules the clean key-up.
            if (!swipeJustFired) swipeKeyRemaining -= pulseDt;
            if (swipeKeyRemaining > 0 || swipeJustFired)
            {
                activeKeyCodes.Add(swipeKeyCode);
                transientReleasePending = true;
            }
            else
            {
                swipeKeyRemaining = 0;
                swipeKeyCode = 0;
            }
        }
        if (swipePadRemaining > 0)
        {
            if (!swipeJustFired) swipePadRemaining -= pulseDt;
            if (swipePadRemaining > 0 || swipeJustFired)
            {
                ApplyGamepadTarget(swipePadTarget, 255, isXbox, ref btn, ref lt, ref rt, ref stickDirMask, ref touchClick);
            }
            else
            {
                swipePadRemaining = 0;
                swipePadTarget = 0;
            }
        }
    }

    // Lightweight Direct-mode shortcut evaluator (fires keyboard/combo shortcuts from Normal/Shift/Hold/Chords/Swipes
    // on passive RawInput frames without touching or blocking the physical DualSense HID).
    public System.Collections.Generic.IReadOnlyList<int> EvaluateShortcutsOnly(Frame f, Profile p, double dt, bool touchClickSuppressed = false)
    {
        activeKeyCodes.Clear();
        persistentShortcutCodes.Clear();
        transientReleasePending = false;
        ActiveHybridBits = 0;
        if (!p.HasHybridKeys) { chordLatchedSources = 0; swipeFingerId = -1; swipeKeyRemaining = 0; swipePadRemaining = 0; return activeKeyCodes; }
        double safeDt = dt > 0 ? Math.Min(dt, 0.1) : 0.016;
        double decayDt = dt > 0 ? dt : 0.016;
        int physMask = f.Bits;
        if (f.LT < 128) physMask &= ~(1 << 14);
        if (f.RT < 128) physMask &= ~(1 << 15);
        int retainMask = physMask | (f.LT >= 16 ? (1 << 14) : 0) | (f.RT >= 16 ? (1 << 15) : 0);
        chordLatchedSources &= physMask;

        if (suppressResumePending)
        {
            // Suppression / dangling-release recovery: require a fresh physical press for any source already held on resume.
            staleGapHeldMask |= retainMask;
            Array.Clear(heldFor);
            Array.Clear(tapFor);
            Array.Clear(tapKeyCode);
            Array.Clear(tapPadTarget);
            Array.Clear(tapHybridCode);
            Array.Clear(heldPadTarget);
            Array.Clear(heldHybridCode);
            pendingHoldMask = 0;
            heldWasSuppressedMask = 0;
            pendingGapLatch = false;
            suppressResumePending = false;
            suppressPointerOnResume = false;
        }
        else if (dt > 0.1 || pendingGapLatch)
        {
            // Stale gap (>100 ms) or post-silence/radial reset: discard pending tap/hold accumulation and mask
            // ONLY dual-function keys that were already pending before the gap (never swallowing newly pressed normal keys).
            staleGapHeldMask |= retainMask & pendingHoldMask;
            Array.Clear(heldFor);
            Array.Clear(tapFor);
            Array.Clear(tapKeyCode);
            Array.Clear(tapPadTarget);
            Array.Clear(tapHybridCode);
            Array.Clear(heldPadTarget);
            Array.Clear(heldHybridCode);
            pendingHoldMask = 0;
            heldWasSuppressedMask = 0;
            pendingGapLatch = false;
        }
        staleGapHeldMask &= retainMask;

        int chordConsumed = 0;
        if (p.Chords is { Count: > 0 })
        {
            for (int c = 0; c < p.Chords.Count; c++)
            {
                var ch = p.Chords[c];
                if (ch.TargetKey <= 0) continue;
                int pairMask = (1 << ch.KeyA) | (1 << ch.KeyB);
                if ((chordConsumed & pairMask) != 0) continue; // Deterministic priority for overlapping chords
                if ((physMask & pairMask) == pairMask)
                {
                    chordConsumed |= pairMask;
                    chordLatchedSources |= pairMask;
                    if ((staleGapHeldMask & pairMask) == 0)
                    {
                        persistentShortcutCodes.Add(ch.TargetKey);
                        activeKeyCodes.Add(ch.TargetKey);
                    }
                }
            }
        }
        int suppressed = chordConsumed | chordLatchedSources;
        for (int i = 0; i < p.Keys.Length; i++)
        {
            if ((suppressed & (1 << i)) != 0 || (staleGapHeldMask & (1 << i)) != 0) { heldFor[i] = 0; tapFor[i] = 0; tapKeyCode[i] = 0; pendingHoldMask &= ~(1 << i); continue; }
            int normKey = p.HybridKeys != null && i < p.HybridKeys.Length ? p.HybridKeys[i] : 0;
            int altKey = p.AltHybridKeys != null && i < p.AltHybridKeys.Length ? p.AltHybridKeys[i] : 0;
            int holdKey = p.HoldHybridKeys != null && i < p.HoldHybridKeys.Length ? p.HoldHybridKeys[i] : 0;
            if (normKey == 0 && altKey == 0 && holdKey == 0) continue;
            bool down = (physMask & (1 << i)) != 0;
            bool useAlt = p.Shift > 0 && f.Held(p.Shift - 1) && altKey > 0;
            if (holdKey > 0)
            {
                if (down)
                {
                    pendingHoldMask |= 1 << i;
                    heldFor[i] += safeDt * 1000.0;
                    tapFor[i] = 0;
                    tapKeyCode[i] = 0;
                    if (heldFor[i] >= p.HoldMs)
                    {
                        persistentShortcutCodes.Add(holdKey);
                        activeKeyCodes.Add(holdKey);
                    }
                }
                else
                {
                    pendingHoldMask &= ~(1 << i);
                    bool tapJustFired = false;
                    int resolvedTap = useAlt ? altKey : normKey;
                    if (heldFor[i] > 0 && heldFor[i] < p.HoldMs && resolvedTap > 0)
                    {
                        tapFor[i] = 0.045;
                        tapKeyCode[i] = resolvedTap;
                        tapJustFired = true;
                    }
                    heldFor[i] = 0;
                    if (tapFor[i] > 0)
                    {
                        if (!tapJustFired && dt > 0.1)
                        {
                            tapFor[i] = 0;
                            tapKeyCode[i] = 0;
                        }
                        else
                        {
                            if (!tapJustFired) tapFor[i] -= decayDt;
                            if (tapFor[i] > 0 || tapJustFired)
                            {
                                int tapCode = tapKeyCode[i] > 0 ? tapKeyCode[i] : resolvedTap;
                                if (tapCode > 0)
                                {
                                    activeKeyCodes.Add(tapCode);
                                    transientReleasePending = true;
                                }
                            }
                            else
                            {
                                tapFor[i] = 0;
                                tapKeyCode[i] = 0;
                            }
                        }
                    }
                }
            }
            else if (down)
            {
                int k = useAlt ? altKey : normKey;
                if (k > 0)
                {
                    persistentShortcutCodes.Add(k);
                    activeKeyCodes.Add(k);
                }
            }
        }
        int dummyBtn = 0, dummyLt = 0, dummyRt = 0, dummyStick = 0;
        bool dummyTouch = false;
        UpdateTouchSwipe(f, p, dt, isXbox: false, ref dummyBtn, ref dummyLt, ref dummyRt, ref dummyStick, ref dummyTouch, touchClickSuppressed);
        return activeKeyCodes;
    }
    internal static double Response(double radius,int dead,int curve,int outer=100){
        double z=dead*.01;
        double hi=Math.Clamp(outer,dead+5,100)*.01;
        if(radius<=z)return 0;
        double norm=Math.Clamp((radius-z)/(hi-z),0,1);
        return Math.Pow(norm,curve*.01);
    }
    internal static int TriggerValue(int value,int dead)=>Math.Max(0,(value*100-255*dead)/(100-dead));
    int RapidTriggerValue(int side,byte raw,int dead){
        int sens=Math.Clamp(Math.Max(dead,4)*255/100,10,128);
        if(!rtActive[side]){
            if(raw<rtTrough[side])rtTrough[side]=raw;
            if(raw>=sens && raw-rtTrough[side]>=sens){
                rtActive[side]=true;
                rtPeak[side]=raw;
            }
        }else{
            if(raw>rtPeak[side])rtPeak[side]=raw;
            if(raw<=4 || rtPeak[side]-raw>=sens){
                rtActive[side]=false;
                rtTrough[side]=raw;
            }
        }
        return rtActive[side]?255:0;
    }
    internal static (double x,double y) Stick(byte x,byte y,int dead,int curve,int outer=100)
    {
        double a=(x-127.5)/127.5,b=(127.5-y)/127.5,d=Math.Sqrt(a*a+b*b);
        if(d==0)return (0,0);
        var scale=Response(d,dead,curve,outer)/d;
        return (a*scale,b*scale);
    }
    static short Axis(double v)=>(short)Math.Round(Math.Clamp(v,-1,1)*32767);
    public Output Apply(Frame f,Profile p,double dt,bool touchClickSuppressed=false,bool suppressShortcuts=false,bool suppressKeyboardShortcuts=false)
    {
        HoldStarted=0;
        ActiveHybridBits=0;
        activeKeyCodes.Clear();
        var pointerDt=dt;
        var l=Stick(f.LX,f.LY,p.Left,p.Curve,p.LeftOuter);
        var r=Stick(f.RX,f.RY,p.Right,p.Curve,p.RightOuter);
        if(p.Swap) (l,r)=(r,l);
        if(p.Flip) r.y=-r.y;
        bool mouseClickOwnsPad=UsesTouchClickAsMouse(p);
        int rapidLT=p.RapidTrigger?RapidTriggerValue(0,f.LT,p.Trigger):-1;
        int rapidRT=p.RapidTrigger?RapidTriggerValue(1,f.RT,p.Trigger):-1;
        if(!p.RapidTrigger){rtActive[0]=rtActive[1]=false;rtPeak[0]=rtPeak[1]=0;rtTrough[0]=rtTrough[1]=0;}
        double turboPeriod=1.0/Math.Clamp(p.TurboHz,4,25);
        int btn=0,lt=0,rt=0,dx=0,dy=0,stickDirMask=0;
        bool comboTouchClick=false;
        bool ltActive = rapidLT >= 0 ? rapidLT > 0 : TriggerValue(f.LT, p.Trigger) >= 128;
        bool rtActiveNow = rapidRT >= 0 ? rapidRT > 0 : TriggerValue(f.RT, p.Trigger) >= 128;
        // Derive recovery-mask retention strictly from physical deadzone-adjusted analog position (independent of Rapid Trigger oscillation)
        // so triggers must physically return to analog neutral before clearing suppression.
        bool ltNonNeutral = TriggerValue(f.LT, p.Trigger) > 0;
        bool rtNonNeutral = TriggerValue(f.RT, p.Trigger) > 0;
        int physMask = f.Bits;
        if (!ltActive) physMask &= ~(1 << 14);
        if (!rtActiveNow) physMask &= ~(1 << 15);
        int retainMask = physMask | (ltNonNeutral ? (1 << 14) : 0) | (rtNonNeutral ? (1 << 15) : 0);
        chordLatchedSources &= physMask;

        if (suppressShortcuts)
        {
            shortcutSuppressMask |= retainMask;
            suppressResumePending = false;
            suppressPointerOnResume = false;
            Array.Clear(tapHybridCode);
            swipeFingerId = -1;
            swipeElapsed = 0;
            swipeLockUntilRelease = true;
            swipeKeyCode = 0;
            swipeKeyRemaining = 0;
            transientReleasePending = false;
        }
        else if (suppressResumePending)
        {
            shortcutSuppressMask |= retainMask;
            suppressResumePending = false;
            Array.Clear(tapHybridCode);
        }
        shortcutSuppressMask &= retainMask;

        if (suppressKeyboardShortcuts)
        {
            kbShortcutSuppressMask |= retainMask;
            kbSuppressResumePending = false;
            ClearPendingKeyboardTapHoldState();
            if (f.Contacts > 0) swipeKbLockUntilRelease = true;
            swipeKbLockResumePending = false;
        }
        else if (kbSuppressResumePending)
        {
            kbShortcutSuppressMask |= retainMask;
            kbSuppressResumePending = false;
            ClearPendingKeyboardTapHoldState();
            if (swipeKbLockResumePending && f.Contacts > 0) swipeKbLockUntilRelease = true;
            swipeKbLockResumePending = false;
        }
        if (f.Contacts == 0)
        {
            swipeKbLockUntilRelease = false;
            swipeKbLockResumePending = false;
        }
        kbShortcutSuppressMask &= retainMask;

        int chordConsumed=0;
        if(p.Chords is {Count:>0}){
            for(int c=0;c<p.Chords.Count;c++){
                var ch=p.Chords[c];
                if(ch.TargetGamepad==0 && ch.TargetKey==0)continue;
                int pairMask=(1<<ch.KeyA)|(1<<ch.KeyB);
                if((chordConsumed & pairMask)!=0)continue; // First chord wins on overlap
                if((physMask & pairMask)==pairMask){
                    chordConsumed|=pairMask;
                    chordLatchedSources|=pairMask;
                    if(ch.TargetKey>0)
                    {
                        bool chordKbBlocked = IsKeyboardCode(ch.TargetKey) && (suppressKeyboardShortcuts || (kbShortcutSuppressMask & pairMask) != 0);
                        if (!suppressShortcuts && (shortcutSuppressMask & pairMask) == 0 && !chordKbBlocked)
                            activeKeyCodes.Add(ch.TargetKey);
                    }
                    else
                        ApplyGamepadTarget(ch.TargetGamepad, 255, p.Xbox, ref btn, ref lt, ref rt, ref stickDirMask, ref comboTouchClick);
                }
            }
        }
        int suppressed = chordConsumed | chordLatchedSources;
        bool touchShiftActive = p.Shift > 0 && f.Held(p.Shift - 1) && (p.Alternate[17] >= 0 || p.AltHybridKeys[17] > 0);
        bool touchClickNative = !p.Xbox
            && !mouseClickOwnsPad
            && (suppressed & (1 << 17)) == 0
            && p.Keys[17] == 9 && p.HybridKeys[17] == 0
            && p.Hold[17] < 0 && p.HoldHybridKeys[17] == 0
            && !touchShiftActive;
        SuppressNativeTouchClick = !touchClickNative;
        if (pointerDt > 0.5 || pendingGapLatch)
        {
            // Genuine >500 ms stale gap or post-silence/radial reset in virtual mode (preserves legacy 100+310 ms synthetic hold step tests).
            staleGapHeldMask |= retainMask & pendingHoldMask;
            Array.Clear(heldFor);
            Array.Clear(tapFor);
            Array.Clear(tapKeyCode);
            Array.Clear(tapPadTarget);
            Array.Clear(tapHybridCode);
            Array.Clear(heldPadTarget);
            Array.Clear(heldHybridCode);
            pendingHoldMask = 0;
            heldWasSuppressedMask = 0;
            heldWasKbSuppressedMask = 0;
            pendingGapLatch = false;
        }
        staleGapHeldMask &= retainMask;

        for(int i=0;i<p.Keys.Length;i++)
        {
            if((suppressed & (1<<i))!=0 || (staleGapHeldMask & (1<<i))!=0){heldFor[i]=0;tapFor[i]=0;tapKeyCode[i]=0;tapPadTarget[i]=0;tapHybridCode[i]=0;heldPadTarget[i]=0;heldHybridCode[i]=0;pendingHoldMask&=~(1<<i);heldWasSuppressedMask&=~(1<<i);heldWasKbSuppressedMask&=~(1<<i);turboClock[i]=0;continue;}
            if(mouseClickOwnsPad && i is 17 or 23 or 24)continue;
            bool down=i==14 && rapidLT>=0 ? rapidLT>0 : i==15 && rapidRT>=0 ? rapidRT>0 : f.Held(i);
            int normHybrid=p.HybridKeys is {Length:>0} && i<p.HybridKeys.Length ? p.HybridKeys[i] : 0;
            int altHybrid=p.AltHybridKeys is {Length:>0} && i<p.AltHybridKeys.Length ? p.AltHybridKeys[i] : 0;
            int holdHybrid=p.HoldHybridKeys is {Length:>0} && i<p.HoldHybridKeys.Length ? p.HoldHybridKeys[i] : 0;
            bool useAlt=p.Shift>0 && f.Held(p.Shift-1) && (p.Alternate[i]>=0 || altHybrid>0);
            int target=useAlt?(p.Alternate[i]>=0?p.Alternate[i]:0):p.Keys[i];
            int activeHybrid=useAlt?altHybrid:normHybrid;
            bool hasHold=p.Hold[i]>=0 || holdHybrid>0;
            bool sourceShortcutSuppressed = suppressShortcuts || (shortcutSuppressMask & (1 << i)) != 0;
            bool sourceKbSuppressed = suppressKeyboardShortcuts || (kbShortcutSuppressMask & (1 << i)) != 0;
            // Filter ONLY active shortcut/hybrid layers so pure gamepad normal layers (e.g. Square=Gamepad, Shift+Square=F12) stay live!
            if (sourceShortcutSuppressed && (activeHybrid > 0 || (hasHold && holdHybrid > 0)))
            {
                heldFor[i] = 0;
                tapFor[i] = 0;
                tapKeyCode[i] = 0;
                tapPadTarget[i] = 0;
                tapHybridCode[i] = 0;
                heldPadTarget[i] = 0;
                heldHybridCode[i] = 0;
                pendingHoldMask &= ~(1 << i);
                heldWasSuppressedMask &= ~(1 << i);
                heldWasKbSuppressedMask &= ~(1 << i);
                turboClock[i] = 0;
                continue;
            }
            if (!hasHold && sourceKbSuppressed && IsKeyboardCode(activeHybrid))
            {
                turboClock[i] = 0;
                continue;
            }
            // In Sony modes the default touch click is its own button, not Share.
            if(i==17 && !p.Xbox && activeHybrid==0 && target==9 && p.Keys[17]==9 && !hasHold && !useAlt)continue;
            int v=i==14?(rapidLT>=0?rapidLT:f.LT):i==15?(rapidRT>=0?rapidRT:f.RT):255;
            if(hasHold){
                bool holdDown = i == 14 ? ltActive : i == 15 ? rtActiveNow : (down && v >= 128);
                if(holdDown){
                    pendingHoldMask |= 1 << i;
                    if (sourceShortcutSuppressed) heldWasSuppressedMask |= 1 << i;
                    if (sourceKbSuppressed) heldWasKbSuppressedMask |= 1 << i;
                    bool kbBlockedOnPress = sourceKbSuppressed || (heldWasKbSuppressedMask & (1 << i)) != 0;
                    heldPadTarget[i] = activeHybrid == 0 ? target : 0;
                    heldHybridCode[i] = (sourceShortcutSuppressed || (heldWasSuppressedMask & (1 << i)) != 0 || (kbBlockedOnPress && IsKeyboardCode(activeHybrid))) ? 0 : activeHybrid;
                    bool pending=heldFor[i]<p.HoldMs;
                    heldFor[i]+=dt*1000;tapFor[i]=0;tapPadTarget[i]=0;tapHybridCode[i]=0;
                    if(heldFor[i]<p.HoldMs){turboClock[i]=0;continue;}
                    int resolvedHoldPad = p.Hold[i] >= 0 ? p.Hold[i] : 0;
                    int resolvedHoldHybrid = holdHybrid;
                    if (kbBlockedOnPress && IsKeyboardCode(resolvedHoldHybrid))
                    {
                        turboClock[i] = 0;
                        continue;
                    }
                    if(pending && (resolvedHoldPad>0 || resolvedHoldHybrid>0))HoldStarted|=1<<i;
                    target=resolvedHoldPad;
                    activeHybrid=resolvedHoldHybrid;
                }else{
                    pendingHoldMask &= ~(1 << i);
                    bool wasSup = (heldWasSuppressedMask & (1 << i)) != 0;
                    bool wasKbSup = (heldWasKbSuppressedMask & (1 << i)) != 0;
                    heldWasSuppressedMask &= ~(1 << i);
                    heldWasKbSuppressedMask &= ~(1 << i);
                    if(heldFor[i]>0 && heldFor[i]<p.HoldMs){
                        int resolvedTapPad = heldPadTarget[i];
                        int resolvedTapHybrid = (wasSup || sourceShortcutSuppressed || ((wasKbSup || sourceKbSuppressed) && IsKeyboardCode(heldHybridCode[i]))) ? 0 : heldHybridCode[i];
                        // Freeze resolved tap target and shortcut eligibility from the press itself so neither a simultaneous
                        // Shift press on the release frame nor a Shift press on a later frame can transmute a gamepad tap into a shortcut!
                        if (resolvedTapPad > 0 || resolvedTapHybrid > 0)
                        {
                            tapFor[i] = .045;
                            tapPadTarget[i] = resolvedTapPad;
                            tapHybridCode[i] = resolvedTapHybrid;
                        }
                    }
                    heldFor[i]=0;heldPadTarget[i]=0;heldHybridCode[i]=0;
                    if(tapFor[i]<=0){tapPadTarget[i]=0;tapHybridCode[i]=0;turboClock[i]=0;continue;}
                    if(pointerDt>0.1){tapFor[i]=0;tapPadTarget[i]=0;tapHybridCode[i]=0;turboClock[i]=0;continue;}
                    tapFor[i]-=dt;v=255;
                    target=tapPadTarget[i];
                    activeHybrid=(sourceShortcutSuppressed || (sourceKbSuppressed && IsKeyboardCode(tapHybridCode[i])))?0:tapHybridCode[i];
                    if(target==0 && activeHybrid==0){tapFor[i]=0;turboClock[i]=0;continue;}
                }
            }else if(!down){turboClock[i]=0;continue;}
            if(i is not (14 or 15) || !p.RapidTrigger)
                v=TriggerValue(v,p.Trigger);
            if(v==0){turboClock[i]=0;continue;}
            if((p.TurboMask & (1<<i))!=0){
                double phase=turboClock[i]%turboPeriod;
                turboClock[i]+=Math.Clamp(dt,0,0.1);
                if(phase>=turboPeriod*0.5)continue;
            }else turboClock[i]=0;
            if(activeHybrid>0){
                if(v>=128){
                    ActiveHybridBits|=1<<i;
                    activeKeyCodes.Add(activeHybrid);
                }
                continue;
            }
            ApplyGamepadTarget(target, v, p.Xbox, ref btn, ref lt, ref rt, ref stickDirMask, ref comboTouchClick);
        }
        if (!suppressShortcuts)
            UpdateTouchSwipe(f,p,pointerDt,p.Xbox,ref btn,ref lt,ref rt,ref stickDirMask,ref comboTouchClick,touchClickSuppressed,suppressKeyboardSwipes:suppressKeyboardShortcuts || swipeKbLockUntilRelease);
        else if (p.TouchSwipe && !p.TouchMouse)
        {
            // Still allow gamepad-only swipe targets if any? No: swipeLockUntilRelease is armed while shortcut barrier is active.
            swipePadTarget = 0;
            swipePadRemaining = 0;
        }
        // Neutral SOCD for cross-source opposing D-Pad directions so Xbox/GIP matches Sony DS5/DSE/DS4 consistently.
        if ((btn & 3) == 3) btn &= ~3;
        if ((btn & 12) == 12) btn &= ~12;
        if (stickDirMask != 0)
        {
            bool up = (stickDirMask & 1) != 0;
            bool down = (stickDirMask & 2) != 0;
            bool left = (stickDirMask & 4) != 0;
            bool right = (stickDirMask & 8) != 0;
            int cy = (up ? 1 : 0) - (down ? 1 : 0);
            int cx = (right ? 1 : 0) - (left ? 1 : 0);
            if (up || down) l.y = cy;
            if (left || right) l.x = cx;
            // Normalize blended physical+combo or diagonal combo vector onto the unit circle (||l|| <= 1).
            double mag = Math.Sqrt(l.x * l.x + l.y * l.y);
            if (mag > 1.0)
            {
                l.x /= mag;
                l.y /= mag;
            }
        }
        bool gyroActive=false;
        if(f.Full && p.Gyro>0){
            var gMode=p.EffectiveGyroMode;
            bool gPressed=gMode!=GyroTriggerMode.Always && p.IsGyroTriggerPressed(f);
            if(gMode==GyroTriggerMode.Toggle && gPressed && !gyroKeyWasDown)gyroToggleOn=!gyroToggleOn;
            gyroKeyWasDown=gPressed;
            gyroActive=gMode switch {
                GyroTriggerMode.Always=>true,
                GyroTriggerMode.Hold=>gPressed,
                GyroTriggerMode.Suppress=>!gPressed,
                GyroTriggerMode.Toggle=>gyroToggleOn,
                _=>false
            };
        }else{
            gyroToggleOn=false;
            gyroKeyWasDown=false;
        }
        if(gyroActive)
        {
            double Clean(double n)=>Math.Abs(n)<12?0:n/16.4*p.Gain*.01;
            dt=Math.Clamp(dt,.0001,.03);
            double k=p.Smooth==0?1:1-Math.Pow(p.Smooth*.01,dt/.004);
            gx+=(-Clean(f.Yaw-YawBias)-gx)*k;
            gy+=(Clean(f.Pitch-PitchBias)*(p.InvertGyro?-1:1)-gy)*k;
            if(p.Gyro<=2){r.x+=gx/180;r.y+=gy/180;}
            else {mx+=gx*dt*12; my-=gy*dt*12; dx=(int)mx;dy=(int)my;mx-=dx;my-=dy;}
        }
        else gx=gy=mx=my=0;
        int wheelY = 0, wheelX = 0;
        byte mouseButtons = 0;
        if (suppressShortcuts)
        {
            ResetPointer();
            prevPhysClick = mouseClickOwnsPad && f.Held(17);
            if (f.Contacts > 0) { tapActive = true; tapDisqualified = true; }
            if (p.Gyro > 2) { dx = 0; dy = 0; }
        }
        else
        {
            if (suppressPointerOnResume)
            {
                ResetPointer();
                prevPhysClick = mouseClickOwnsPad && f.Held(17);
                if (f.Contacts > 0) { tapActive = true; tapDisqualified = true; }
                suppressPointerOnResume = false;
            }
            Pointer(f,p,pointerDt,ref dx,ref dy,out wheelY,out wheelX,out mouseButtons,allowPhysicalClick:mouseClickOwnsPad);
        }
        return new((ushort)btn,(byte)lt,(byte)rt,Axis(l.x),Axis(l.y),Axis(r.x),Axis(r.y),dx,dy,wheelY,wheelX,mouseButtons,comboTouchClick);
    }
}

// Stick-to-Mouse / Stick-to-Scroll / Stick iPod Click Wheel rotary dial engine for Keyboard mode.
// Supports independent Left and Right stick modes with quadratic precision curves and velocity-adaptive rotary acceleration.
sealed class StickMouseMapper
{
    struct DialState
    {
        public bool Armed;
        public double PrevAngle;
        public double Carry;
    }

    double moveCarryX,moveCarryY;
    double scrollCarryX,scrollCarryY;
    DialState leftDial,rightDial;

    public void Reset()
    {
        moveCarryX=moveCarryY=0;
        scrollCarryX=scrollCarryY=0;
        leftDial=default;
        rightDial=default;
    }

    public void Apply(Frame f,Profile p,double dt,out int dx,out int dy,out int wheelY,out int wheelX)
    {
        dx=0;dy=0;wheelY=0;wheelX=0;
        if(p.Mode!=OutputMode.Keyboard)
        {
            Reset();
            return;
        }

        bool continuous=dt>0 && dt<=0.05;
        double safeDt=continuous?dt:0.004;
        double speedScale=Math.Clamp(p.KeyboardMouseSpeed,20,250)*0.01;

        bool anyMove=false,anyScroll=false;
        ProcessStick(f.LX,f.LY,p.Left,p.KeyboardLeftStick,safeDt,continuous,speedScale,ref leftDial,ref anyMove,ref anyScroll,ref wheelY);
        ProcessStick(f.RX,f.RY,p.Right,p.KeyboardRightStick,safeDt,continuous,speedScale,ref rightDial,ref anyMove,ref anyScroll,ref wheelY);

        if(anyMove)
        {
            dx=(int)moveCarryX;
            dy=(int)moveCarryY;
            moveCarryX-=dx;
            moveCarryY-=dy;
        }
        else
        {
            moveCarryX=moveCarryY=0;
        }

        if(anyScroll)
        {
            if(Math.Abs(scrollCarryY)>=15.0)
            {
                int wy=(int)scrollCarryY;
                wheelY+=wy;
                scrollCarryY-=wy;
            }
            if(Math.Abs(scrollCarryX)>=15.0)
            {
                int wx=(int)scrollCarryX;
                wheelX+=wx;
                scrollCarryX-=wx;
            }
        }
        else
        {
            scrollCarryX=scrollCarryY=0;
        }
    }

    void ProcessStick(byte rawX,byte rawY,int deadPct,StickKeyboardMode mode,double safeDt,bool continuous,
        double speedScale,ref DialState dial,ref bool anyMove,ref bool anyScroll,ref int wheelY)
    {
        if(mode!=StickKeyboardMode.WheelDial)
            dial=default;

        if(mode is not (StickKeyboardMode.MouseMove or StickKeyboardMode.MouseScroll or StickKeyboardMode.WheelDial))
            return;

        // Screen Y-down coordinates: right = +X, down = +Y (matches Atan2 clockwise rotation).
        double x=(rawX-127.5)/127.5;
        double y=(rawY-127.5)/127.5;
        double r=Math.Sqrt(x*x+y*y);

        if(mode==StickKeyboardMode.MouseMove)
        {
            anyMove=true;
            double dz=Math.Clamp(Math.Max(deadPct,8),0,50)*0.01;
            if(r<=dz)return;
            double norm=Math.Min(1.0,(r-dz)/(1.0-dz));
            // Quadratic response: crisp pixel precision at small tilts, fast full-screen sweep at rim.
            double vel=norm*norm*1350.0*speedScale;
            moveCarryX+=(x/r)*vel*safeDt;
            moveCarryY+=(y/r)*vel*safeDt;
        }
        else if(mode==StickKeyboardMode.MouseScroll)
        {
            anyScroll=true;
            double dz=Math.Clamp(Math.Max(deadPct,12),0,50)*0.01;
            if(r<=dz)return;
            double norm=Math.Min(1.0,(r-dz)/(1.0-dz));
            double vel=norm*norm*1800.0*speedScale;
            // Push stick UP (y < 0) -> scroll UP (WheelY > 0); push DOWN (y > 0) -> scroll DOWN (WheelY < 0).
            scrollCarryY+=(-y/r)*vel*safeDt;
            scrollCarryX+=(x/r)*vel*safeDt*0.8;
        }
        else if(mode==StickKeyboardMode.WheelDial)
        {
            // Outer-rim hysteresis gate (arm >= 0.48, disarm < 0.38) prevents center jitter.
            if(!dial.Armed)
            {
                if(r<0.48)return;
                dial.Armed=true;
                dial.PrevAngle=Math.Atan2(y,x);
                dial.Carry=0;
                return;
            }
            if(r<0.38)
            {
                dial=default;
                return;
            }
            double angle=Math.Atan2(y,x);
            if(continuous)
            {
                double dTheta=angle-dial.PrevAngle;
                if(dTheta>Math.PI)dTheta-=2.0*Math.PI;
                else if(dTheta<-Math.PI)dTheta+=2.0*Math.PI;
                if(Math.Abs(dTheta)<=1.2)
                {
                    double angVel=Math.Abs(dTheta)/safeDt;
                    double accel=angVel>6.0?Math.Min(2.3,1.0+(angVel-6.0)*0.14):1.0;
                    // Clockwise (dTheta > 0) -> scroll DOWN (WheelY < 0); CCW -> scroll UP (WheelY > 0).
                    dial.Carry-=dTheta*165.0*accel*speedScale;
                    if(Math.Abs(dial.Carry)>=15.0)
                    {
                        int wy=(int)dial.Carry;
                        wheelY+=wy;
                        dial.Carry-=wy;
                    }
                }
            }
            dial.PrevAngle=angle;
        }
    }
}
