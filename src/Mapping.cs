using System;
using System.Buffers.Binary;

namespace DualFusion;

readonly record struct Frame(byte LX,byte LY,byte RX,byte RY,byte LT,byte RT,int Bits,short Pitch,short Yaw,int Battery,bool Charging,bool Full,bool BT,int TouchX=-1,int TouchY=-1,int Finger=-1,int TouchX2=-1,int TouchY2=-1,int Finger2=-1,uint SensorTimestamp=0,short Roll=0,short AccelX=0,short AccelY=0,short AccelZ=0)
{
    public int Contacts=>(Finger>=0?1:0)+(Finger2>=0?1:0);
    static (int id,int x,int y) Contact(ReadOnlySpan<byte> data){
        if((data[0]&128)!=0)return (-1,-1,-1);
        int x=data[1]+((data[2]&15)<<8), y=(data[2]>>4)+(data[3]<<4);
        if(x>1919 || y>1079)return (-1,-1,-1);
        return (data[0],x,y);
    }
    public bool Held(int i) => (Bits & (1<<i))!=0;
    public static bool Parse(ReadOnlySpan<byte> b,out Frame frame)
    {
        frame=default;
        if(b.Length<10 || b[0] is not (1 or 0x31)) return false;
        if(b[0]==1 && b.Length is not (10 or 64 or 78))return false;
        bool bt=b[0]==0x31 || b.Length!=64;
        bool full=b[0]==0x31 || b.Length==64;
        // Standard DualSense BT 0x31 gamepad input has low nibble 0x01 (high nibble may carry rolling BT seq) or 0x00 in synthetic tests.
        // Non-gamepad 0x31 sub-frames (e.g., 0xD4 mic audio, low nibble != 0/1) MUST NOT be parsed as controller input!
        if(b[0]==0x31 && (b.Length!=78 || (b[1]&0x0F) is not (0x00 or 0x01) || BinaryPrimitives.ReadUInt32LittleEndian(b[74..])!=Reports.Crc(0xa1,b[..74])))return false;
        b=b[(b[0]==0x31?2:1)..];
        byte f=b[full?7:4], s=b[full?8:5], t=b[full?9:6];
        int bits=(f>>4) | ((f&15) switch {0=>16,1=>144,2=>128,3=>160,4=>32,5=>96,6=>64,7=>80,_=>0});
        // On BT simple report 0x01 (!full), byte t bits 2..7 are a 6-bit rolling packet counter — never read them as Mute/Edge buttons!
        bits |= ((s&0x30)<<4) | ((s&3)<<10) | ((s&0xc0)<<6) | (full ? (((t&7)<<16) | ((t&0xf0)<<15)) : ((t&3)<<16));
        byte l=b[full?4:7],r=b[full?5:8];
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
        frame=new(b[0],b[1],b[2],b[3],l,r,bits,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[15..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[17..]):(short)0,
            (power>>4) switch {0 or 1=>Math.Min(100,(power&15)*10+5),2=>100,_=>-1},(power>>4)==1,full,bt,x,y,id,x2,y2,id2,
            full?BinaryPrimitives.ReadUInt32LittleEndian(b[27..]):0u,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[19..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[21..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[23..]):(short)0,
            full?BinaryPrimitives.ReadInt16LittleEndian(b[25..]):(short)0);
        return true;
    }
}

readonly record struct Output(ushort Buttons,byte LT,byte RT,short LX,short LY,short RX,short RY,int DX=0,int DY=0,int WheelY=0,int WheelX=0,byte MouseButtons=0);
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
    int lastId=-1,lastX,lastY;
    double vx,vy,carryX,carryY,still;
    double moveCarryX,moveCarryY;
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
    double pressStabilize;
    bool tapActive,tapHadPress;
    int tapPeakContacts,tapTravel;
    double tapElapsed;
    byte tapPulseBtn;
    double tapPulseRemaining;

    void StopGlide()=>vx=vy=carryX=carryY=still=0;
    void ResetPointer(){
        lastId=-1;
        StopGlide();
        moveCarryX=moveCarryY=0;
        prevTwoValid=false;
        scrollCarryX=scrollCarryY=0;
        touchDialLatched=false;
        touchDialFingerId=-1;
        touchDialAngleValid=false;
        touchDialScrollCarry=0;
        prevPhysClick=false;
        physPressBtn=0;
        pressStabilize=0;
        tapActive=false;
        tapHadPress=false;
        tapPeakContacts=0;
        tapTravel=0;
        tapElapsed=0;
        tapPulseBtn=0;
        tapPulseRemaining=0;
    }

    internal static bool UsesTouchClickAsMouse(Profile p) =>
        p.TouchMouse && p.Keys[17] == 9 && p.Hold[17] < 0 && !p.IsTouchSplit;

    void Pointer(Frame f,Profile p,double dt,ref int dx,ref int dy,out int wheelY,out int wheelX,out byte mouseButtons){
        wheelY=0;wheelX=0;mouseButtons=0;
        if(!p.TouchMouse){ResetPointer();return;}

        bool continuous=dt>0 && dt<=.05;
        double safeDt=continuous?dt:0.004;
        bool physClick=f.Held(17);

        // Slot continuity: a contact can move between slot 1 and slot 2 while still on the surface.
        bool second=f.Finger2>=0 && (f.Finger<0 || f.Finger2==lastId);
        int id=second?f.Finger2:f.Finger,x=second?f.TouchX2:f.TouchX,y=second?f.TouchY2:f.TouchY;

        // 1. Physical touchpad press -> mouse left/right hold (supports drag-select across full pad).
        if(physClick && !prevPhysClick){
            // Right click when pressing with 2 fingers or in the rightmost 1/3 zone (x >= 1280 of 1920).
            bool rightZone=f.Contacts>=2 || (id>=0 && x>=1280);
            physPressBtn=(byte)(rightZone?2:1);
            pressStabilize=0.045;
            StopGlide();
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
                            double sens=Math.Clamp(p.TouchSensitivity,20,250)*0.01;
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

        // 4. Single-finger pointer motion, sensitivity scaling, click stabilization, and inertia glide.
        bool glide=continuous && p.TouchInertia>0 && !physClick && f.Contacts<2 && !handledSingleFingerDial;
        if(!glide || (id>=0 && id!=lastId))StopGlide();
        if(!handledTwoFingerScroll && !handledSingleFingerDial){
            double sens=Math.Clamp(p.TouchSensitivity,20,250)*0.01;
            if(id>=0 && id==lastId && continuous){
                int sx=Math.Clamp(x-lastX,-100,100),sy=Math.Clamp(y-lastY,-100,100);
                tapTravel+=Math.Abs(sx)+Math.Abs(sy);

                // Suppress micro capacitive wobble for 45 ms right as the pad is physically pressed.
                if(pressStabilize>0){
                    pressStabilize-=safeDt;
                    if(Math.Abs(sx)<=3 && Math.Abs(sy)<=3){sx=0;sy=0;}
                    else pressStabilize=0;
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
                    // Filter release velocity in units/second, leaving direct motion untouched.
                    double gain=1-Math.Exp(-dt/.024);
                    vx+=(sx*sens/dt-vx)*gain;vy+=(sy*sens/dt-vy)*gain;
                    still=sx==0 && sy==0?still+dt:0;
                    if(still>=.045)StopGlide();
                }
            }else if(id<0 && glide && (vx!=0 || vy!=0)){
                moveCarryX=moveCarryY=0;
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
            }else if(id>=0 && id!=lastId){
                moveCarryX=moveCarryY=0;
            }
        }
        lastId=id;lastX=x;lastY=y;

        // 4. Tap-to-click gesture (1-finger tap = Left click, 2-finger tap = Right click).
        bool tapJustFired=false;
        if(f.Contacts>0){
            if(!tapActive){
                tapActive=true;
                tapElapsed=0;
                tapPeakContacts=f.Contacts;
                tapTravel=0;
                tapHadPress=physClick;
            }else{
                tapElapsed+=safeDt;
                if(f.Contacts>tapPeakContacts)tapPeakContacts=f.Contacts;
                if(physClick)tapHadPress=true;
            }
        }else if(tapActive){
            tapActive=false;
            if(p.TouchTapClick && !tapHadPress && tapElapsed>=0.025 && tapElapsed<=0.20 && tapTravel<=34){
                tapPulseBtn=(byte)(tapPeakContacts>=2?2:1);
                tapPulseRemaining=0.030;
                tapJustFired=true;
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
        Pointer(f,p,dt,ref dx,ref dy,out int wheelY,out int wheelX,out byte mouseButtons);
        return new(0,0,0,0,0,0,0,dx,dy,wheelY,wheelX,mouseButtons);
    }

    public double PitchBias,YawBias;
    // Links a deferred hold action to its source on the threshold frame.
    public int HoldStarted {get;private set;}
    public int ActiveHybridBits {get;private set;}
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
    public Output Apply(Frame f,Profile p,double dt)
    {
        HoldStarted=0;
        ActiveHybridBits=0;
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
        int btn=0,lt=0,rt=0,dx=0,dy=0;
        for(int i=0;i<p.Keys.Length;i++)
        {
            if(mouseClickOwnsPad && i is 17 or 23 or 24)continue;
            bool down=i==14 && rapidLT>=0 ? rapidLT>0 : i==15 && rapidRT>=0 ? rapidRT>0 : f.Held(i);
            bool useAlt=p.Shift>0 && f.Held(p.Shift-1) && p.Alternate[i]>=0;
            int target=useAlt?p.Alternate[i]:p.Keys[i];
            bool isHybrid=!useAlt && p.HybridKeys is {Length:>0} && i<p.HybridKeys.Length && p.HybridKeys[i]>0;
            // In Sony modes the default touch click is its own button, not Share.
            if(i==17 && !p.Xbox && !isHybrid && target==9 && p.Keys[17]==9 && p.Hold[17]<0 && !useAlt)continue;
            int v=i==14?(rapidLT>=0?rapidLT:f.LT):i==15?(rapidRT>=0?rapidRT:f.RT):255;
            bool usingHoldTarget=false;
            if(p.Hold[i]>=0){
                if(down && v>=128){
                    bool pending=heldFor[i]<p.HoldMs;
                    heldFor[i]+=dt*1000;tapFor[i]=0;
                    if(heldFor[i]<p.HoldMs){turboClock[i]=0;continue;}
                    if(pending && p.Hold[i]>0)HoldStarted|=1<<i;
                    target=p.Hold[i];
                    usingHoldTarget=true;
                }else{
                    if(heldFor[i]>0 && heldFor[i]<p.HoldMs)tapFor[i]=.045;
                    heldFor[i]=0;
                    if(tapFor[i]<=0){turboClock[i]=0;continue;}
                    tapFor[i]-=dt;v=255;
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
            if(isHybrid && !usingHoldTarget){
                if(v>=128)ActiveHybridBits|=1<<i;
                continue;
            }
            if(target==15)lt=Math.Max(lt,v);
            else if(target==16)rt=Math.Max(rt,v);
            else if(v>=128)btn|=Masks[target];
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
        Pointer(f,p,pointerDt,ref dx,ref dy,out int wheelY,out int wheelX,out byte mouseButtons);
        return new((ushort)btn,(byte)lt,(byte)rt,Axis(l.x),Axis(l.y),Axis(r.x),Axis(r.y),dx,dy,wheelY,wheelX,mouseButtons);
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
