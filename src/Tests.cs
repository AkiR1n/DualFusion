using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using System.Collections.Generic;

namespace DualFusion;

static class Tests
{
    public static int Run(string mode)
    {
        var output=new List<string>();
        void Check(bool ok,string test){
            if(!ok)throw new Exception("FAIL: "+test);
            output.Add("PASS "+test);
        }
        try{
            byte[] b=new byte[64];b[0]=1;b[1]=b[2]=b[3]=b[4]=128;b[8]=8;b[33]=b[37]=128;
            var p=new Profile();
            var m=new Mapper();
            Output Read(){
                if(!Frame.Parse(b,out var f))throw new Exception("USB parse");
                return m.Apply(f,p,.004);
            }
            Check(Read()==default,"neutral");
            var original=new Profile{Exclusive=true,Left=23};
            var managed=original.Effective(true,false);
            Check(!managed.Managed && managed.Mode==OutputMode.Direct && !managed.Exclusive && managed.Left==23 && !original.Virtual && original.Exclusive,"direct overrides takeover, preserve profile");
            using(var releasedEngine=new Engine()){
                releasedEngine.Desired=managed;
                Check(SpinWait.SpinUntil(()=>releasedEngine.Current.Released,1500) && releasedEngine.Current.Raw==null && !releasedEngine.Current.Managed && !releasedEngine.Current.Virtual,"direct engine releases device without opening HID");
            }
            Check(!original.Effective(true,true).Managed && !original.Effective(true,true).Virtual,"pause bypasses filter");
            foreach(var protocol in new[]{OutputMode.DS4,OutputMode.DS5,OutputMode.DSE,OutputMode.XInput})
                Check((original with{Mode=protocol}).Effective(true,false).Mode==protocol,"managed "+protocol);
            const string id=@"HID\VID_054C&PID_0DF2&MI_03\9&AB&0&0000";
            Check(Takeover.DeviceId(@"\\?\hid#vid_054c&pid_0df2&mi_03#9&ab&0&0000#{guid}")==id,"HID instance selection");
            var owned=HideChange.Plan(id,"app",["other"],[],false,false);
            Check(owned.AddApp && owned.Activate && owned.Remove(["other",id,"new"],id).SequenceEqual(["other","new"]),"remove own rule only");
            var shared=HideChange.Plan(id,"app",["APP"],["other"],true,false);
            Check(!shared.AddApp && !shared.Activate,"preserve previous app and active flag");
            bool Rejected(string[] ids,bool active,bool inverse){
                try{HideChange.Plan(id,"app",[],ids,active,inverse);return false;}catch(IOException){return true;}
            }
            Check(Rejected(["other"],false,false) && Rejected([],true,true) && Rejected([id+"!1"],true,false),"reject inactive rules, inverse and session conflict");
            b[8]=0x21;b[5]=255;b[9]=0x11;
            Check(Read()==new Output(0x1129,255,0,0,0,0,0),"USB Cross, diagonal, Create, LB, LT");
            p.Keys[1]=2;
            Check(Read().Buttons==0x2129,"remap");
            b[1]=0;b[2]=0;b[3]=255;
            Check(Read().LX< -23000 && Read().LY>23000 && Read().RX==32767,"radial dead zone and axes");
            b[18]=64;b[19]=6;p.Gyro=1;
            Check(Read().RX<21000,"gyro stick");
            p.Gyro=3;Check(Read().DX<0,"gyro mouse");
            b[10]=0xc0;p.Keys[21]=4;p.Keys[22]=3;
            Check((Read().Buttons&0xc000)==0xc000,"Edge paddles");
            var bt=new byte[78];bt[0]=0x31;b.AsSpan(1).CopyTo(bt.AsSpan(2));
            BitConverter.GetBytes(Reports.Crc(0xa1,bt.AsSpan(0,74))).CopyTo(bt,74);
            Check(Frame.Parse(bt,out var f)&&f.BT&&f.Full&&f.Held(1)&&f.LT==255,"Bluetooth full report");
            bt[11]^=1;Check(!Frame.Parse(bt,out _) && !Frame.Parse(b.AsSpan(0,5),out _),"corrupt and short packets");
            Array.Clear(bt);bt[0]=1;bt[5]=0x28;bt[8]=187;
            Check(Frame.Parse(bt,out f)&&!f.Full&&f.Held(1)&&f.LT==187 && Frame.Parse(bt.AsSpan(0,10),out f) && f.BT,"Bluetooth simple report");
            {
                // BT simple report 0x01 byte 7 bits 2..7 are a 6-bit rolling packet counter — must NEVER leak into Mute (18) or Edge (19..22)!
                var btCounter=new byte[78]; btCounter[0]=1;
                var btMuteDet=new MuteTapDetector();
                var btRadDet=new RadialDetector();
                bool phantomMute=false,phantomEdge=false,phantomRadial=false;
                for(int step=0;step<64;step++){
                    btCounter[7]=(byte)((step<<2) | (step==32?3:0)); // counter 0..63, plus PS+TouchClick on step 32
                    Check(Frame.Parse(btCounter,out var bf) && bf.BT && !bf.Full,"BT simple counter frame parse");
                    if(bf.Held(18))phantomMute=true;
                    if(bf.Held(19) || bf.Held(20) || bf.Held(21) || bf.Held(22))phantomEdge=true;
                    if(btMuteDet.Update(bf,RadialTrigger.PsOptions,true,step*10))phantomMute=true;
                    if(btRadDet.Update(bf,RadialTrigger.MuteHold,step*20))phantomRadial=true;
                    if(step==32)Check(bf.Held(16) && bf.Held(17),"BT simple PS + TouchClick bits preserved");
                    else Check(!bf.Held(16) && !bf.Held(17),"BT simple PS + TouchClick clear when unpressed");
                }
                Check(!phantomMute && !phantomEdge && !phantomRadial,"BT simple rolling counter never leaks Mute/Edge/MuteHold");
            }
            Check(Reports.Crc((byte)'1',"23456789"u8)==0xcbf43926u,"CRC32 reference");
            var data=Reports.Make(true,1,p,0xffff,true,true,true);
            Check(data.Length==78 && data[5]==204 && data[6]==204 && data[1]==16,"BT feedback");
            var triggerPair=new TriggerPair(true,new(TriggerStyle.Progressive,20,100),new(TriggerStyle.Pulse,50,60,17));
            var game=new Profile{Mode=OutputMode.XInput,Resistance=2,Rumble=100};
            var custom=game with{TriggerEffects=triggerPair};
            var savedEffects=System.Text.Json.JsonSerializer.Deserialize<Profile>(System.Text.Json.JsonSerializer.Serialize(custom,Settings.Format))!;
            savedEffects.Validate();
            Check(savedEffects.Effective(false,false).Adaptive==triggerPair && game.TriggerEffects==null,"per-profile triggers saved independently");
            var overridePair=triggerPair with{Left=new(TriggerStyle.Constant)};
            Check(custom.Effective(true,false,overridePair).Adaptive==overridePair && custom.Effective(true,false,TriggerPair.Default).Adaptive==triggerPair,"trigger override priority and restore");
            Check(custom.Effective(false,true).Adaptive==null && (custom with{Mode=OutputMode.Keyboard}).Effective(false,false).Adaptive==null,"profile triggers released");
            var on=game.Effective(true,false,triggerPair);
            Check(on.HasResistance && game.Adaptive==null && TriggerPair.Parse(System.Text.Json.JsonSerializer.Serialize(triggerPair))==triggerPair,"trigger preference round trip and profile isolation");
            var effect=Reports.Make(false,0,on,0x7500,false,true,true);
            Check(effect[11]==0x26 && effect[12]==224 && effect[13]==3 && effect[20]==17,"right pulse zones and Hz");
            Check(effect[22]==0x21 && effect[23]==252 && effect[24]==3 && (effect[28]&56)==56,"left progressive ramp");
            Check(effect[3]==0 && effect[4]==117 && Reports.Make(false,0,on,0x0075,false,false,true)[3]==117,"isolated test motors");
            var wire=Reports.Make(true,2,on,0x7500,false,true,true);
            Check(wire.AsSpan(3,47).SequenceEqual(effect.AsSpan(1)) && Reports.Crc(0xa2,wire.AsSpan(0,74))==BitConverter.ToUInt32(wire,74),"trigger BT framing and checksum");
            var off=Reports.Make(false,0,game.Effective(false,false,TriggerPair.Default with{Enabled=true}),0,false,true,false);
            Check(off[11]==5 && off[22]==5,"global off overrides local resistance");
            Check(Reports.Make(false,0,game.Effective(false,false,TriggerPair.Default),0,false,true,false)[13]==120,"restore per application resistance");
            Check(game.Effective(true,true,triggerPair).Adaptive==null && new Profile().Effective(true,false,triggerPair).Adaptive==null &&
                new Profile{Mode=OutputMode.Keyboard}.Effective(false,false,triggerPair).Adaptive==null,"pause direct keyboard no trigger override");
            Check(!(triggerPair.Left with{Strength=255}).Valid && !(triggerPair.Right with{Frequency=0}).Valid,"invalid trigger bounds");
            var s=new Settings();s.Profiles.Add(new(){Exe=@"C:\Games\Test.exe",Xbox=true});
            Check(s.Match(@"c:\games\TEST.exe").Xbox && !s.Match(@"D:\Games\Test.exe").Xbox,"exact path / fallback");
            s.KeepRunning=true;
            Check(s.Resolve("",s.Profiles[1],_=>true).Xbox && !s.Resolve("",s.Profiles[1],_=>false).Xbox,"process lifetime");
            s.Auto=false;
            Check(!s.Resolve(s.Profiles[1].Exe,s.Profiles[1],_=>true).Xbox,"disabled auto");
            var layers=new Profile{Shift=11};
            layers.Alternate[1]=4;layers.Keys[10]=0;
            var layered=new Mapper();
            var cross=new Frame(128,128,128,128,0,0,2,0,0,100,false,true,false);
            Check(layered.Apply(cross with {Bits=1026},layers,.002).Buttons==0x8000,"shift chord");
            layers.Hold[1]=3;
            Check(layered.Apply(cross,layers,.1).Buttons==0 && layered.Apply(cross,layers,.31).Buttons==0x4000 &&
                  layered.Apply(cross with {Bits=0},layers,.01).Buttons==0,"hold without extra tap");
            layered.Apply(cross,layers,.06);
            Check(layered.Apply(cross with {Bits=0},layers,.01).Buttons==0x1000,"short tap");
            var keysProfile=new Profile{Mode=OutputMode.Keyboard,Exclusive=true,Trigger=10};
            keysProfile.KeyboardKeys[0]=keysProfile.KeyboardKeys[1]='K';
            keysProfile.KeyboardKeys[14]=32;
            var kb=keysProfile.Effective(true,false);
            Check(!kb.Managed && !kb.Virtual && !kb.Exclusive && kb.Mode==OutputMode.Keyboard && kb.Effective(true,true).Mode==OutputMode.Direct,"keyboard and pause outside virtual takeover");
            keysProfile.KeyboardKeys[1]='P';
            Check(kb.KeyboardKeys[1]=='K' && kb.Keys[1]==1,"independent keyboard and controller mappings");
            var events=new List<int>();
            var neutral=cross with{Bits=0};
            using(var writer=new KeyboardOutput((k,down)=>{events.Add(down?k:-k);return true;})){
                writer.Submit(cross,kb,true);
                writer.Submit(neutral,kb,true);
                Check(events.Count==0,"ignore buttons held when switching");
                writer.Submit(cross,kb,true);writer.Submit(cross,kb,true);
                writer.Submit(cross with{Bits=3},kb,true);
                writer.Submit(cross with{Bits=1},kb,true);
                Check(events.SequenceEqual(new[]{75}),"one down, two sources share one key");
                writer.Submit(neutral,kb,true);
                Check(events.SequenceEqual(new[]{75,-75}),"last source releases key");
                events.Clear();
                writer.Submit(cross with{Bits=1<<14,LT=25},kb,true);
                Check(events.Count==0,"trigger within dead zone");
                writer.Submit(cross with{Bits=1<<14,LT=26},kb,true);
                writer.Submit(cross,kb,false);writer.Submit(cross,kb,true);
                Check(events.SequenceEqual(new[]{32,-32}),"focus loss releases and held input stays blocked");
                events.Clear();
                writer.Submit(neutral,kb,true);writer.Submit(cross,kb,true);
                writer.Submit(cross,original,true);
                Check(events.SequenceEqual(new[]{75,-75}),"direct transition releases keys");
                events.Clear();
                writer.Submit(neutral,kb,true);writer.Submit(cross,kb,true);
            }
            Check(events.SequenceEqual(new[]{75,-75}),"keyboard dispose releases on disconnect");
            var restoredKeys=System.Text.Json.JsonSerializer.Deserialize<Profile>(System.Text.Json.JsonSerializer.Serialize(kb,Settings.Format))!;
            restoredKeys.Validate();
            Check(restoredKeys.KeyboardKeys.SequenceEqual(kb.KeyboardKeys) && restoredKeys.Mode==OutputMode.Keyboard,"keyboard profile round trip");
            foreach(int[] invalid in new[]{new int[2],Enumerable.Repeat(999,25).ToArray()}){
                try{(kb with{KeyboardKeys=invalid}).Validate();throw new Exception("invalid keyboard map accepted");}
                catch(InvalidDataException){Check(true,"reject invalid keyboard map "+invalid.Length);}
            }
            var touch=new Profile {TouchMouse=true};
            var firstContact=new Frame(128,128,128,128,0,0,0,0,0,100,false,true,false,500,500,1);
            var tm=new Mapper();
            Check(tm.Apply(firstContact,touch,.001).DX==0 && tm.Apply(firstContact with {TouchX=522},touch,.001).DX==22,"touch delta");
            Check(f.Contacts==0,"basic Bluetooth has no touch contacts");
            var pad=new byte[64];pad[0]=1;pad[8]=8;pad[10]=2;
            void Point(int offset,int id,int x,int y){
                pad[offset]=(byte)id;pad[offset+1]=(byte)x;
                pad[offset+2]=(byte)((x>>8)|(y<<4));pad[offset+3]=(byte)(y>>4);
            }
            Point(33,0,411,941);Point(37,127,1901,1033);
            Check(Frame.Parse(pad,out var pair) && pair is {Contacts:2,Finger:0,TouchX:411,TouchY:941,Finger2:127,TouchX2:1901,TouchY2:1033}
                && pair.Held(17) && pair.Held(23) && pair.Held(24),"USB two contacts and both click zones");
            Array.Clear(bt);bt[0]=0x31;pad.AsSpan(1).CopyTo(bt.AsSpan(2));
            BitConverter.GetBytes(Reports.Crc(0xa1,bt.AsSpan(0,74))).CopyTo(bt,74);
            Check(Frame.Parse(bt,out var wireless) && wireless==(pair with{BT=true}),"Bluetooth two contact coordinates");
            pad[33]=128;
            Check(Frame.Parse(pad,out var solo) && solo.Contacts==1 && solo.Finger==-1 && solo.Finger2==127
                && !solo.Held(23) && solo.Held(24),"second slot only");
            var pointer=new Mapper();
            Check(pointer.Apply(pair,touch,.01).DX==0 && pointer.Apply(solo,touch,.01).DX==0,"no jump on finger handoff");
            Check(pointer.Apply(solo with{TouchX2=1885},touch,.01).DX==-16,"second slot mouse motion");
            Point(33,127,1873,1033);Point(37,5,300,400);
            Check(Frame.Parse(pad,out var swap) && pointer.Apply(swap,touch,.01).DX==-12,"track pointer by ID across slots");
            pad[33]=pad[37]=128;
            Check(Frame.Parse(pad,out var up) && up.Contacts==0 && !up.Held(23) && !up.Held(24) &&
                pointer.Apply(up,touch,.01).DX==0 && pointer.Apply(solo,touch,.01).DX==0,"release and retouch");
            var released=firstContact with{Finger=-1};
            Mapper Flick(Profile profile,int step){
                var pointerMap=new Mapper();
                for(int ms=0;ms<=80;ms+=step)
                    pointerMap.Apply(firstContact with{TouchX=500+ms,TouchY=500-ms},profile,step*.001);
                return pointerMap;
            }
            int Distance(int amount,int step){
                var profile=touch with{TouchInertia=amount};
                var glide=Flick(profile,step);
                int total=0;
                for(int ms=0;ms<2000;ms+=step){
                    var motion=glide.Apply(released,profile,step*.001);
                    if(motion.DX<0 || motion.DX!=-motion.DY || (ms>=1900 && motion.DX!=0))throw new Exception("inertia direction or settling");
                    total+=motion.DX;
                }
                return total;
            }
            int shortRoll=Distance(35,1),longRoll=Distance(100,1);
            Check(Distance(0,1)==0 && shortRoll>0 && longRoll>shortRoll,"inertia off and strength");
            Check(Math.Abs(shortRoll-Distance(35,4))<=1 && Math.Abs(longRoll-Distance(100,8))<=1,"inertia 1/4/8ms "+shortRoll+" / "+longRoll);
            var moving=Flick(touch,4);
            Check(moving.Apply(released,touch,.008).DX>0 && moving.Apply(firstContact,touch,.008).DX==0 &&
                moving.Apply(released,touch,.008).DX==0,"touch cancels glide");
            moving=Flick(touch,4);
            for(int i=0;i<15;i++)moving.Apply(firstContact with{TouchX=580,TouchY=420},touch,.004);
            Check(moving.Apply(released,touch,.008).DX==0,"no glide after resting");
            foreach(var halt in new[]{released with{Bits=1<<17},pair,firstContact with{Finger=55}}){
                moving=Flick(touch,4);
                moving.Apply(halt,touch,.004);
                Check(moving.Apply(released,touch,.008).DX==0,"glide cancel on click, multi-touch or handoff "+halt.Bits);
            }
            moving=Flick(touch,4);
            Check(moving.Apply(released,touch,.1).DX==0 && moving.Apply(released,touch,.008).DX==0,"no stale report glide");
            moving=Flick(touch,4);
            Check(moving.Apply(released,touch with{TouchMouse=false},.008).DX==0 && moving.Apply(released,touch,.008).DX==0,"disabled stops glide");
            // Upgraded touchpad mouse: sensitivity scaling, click-drag left/right zones, click stabilization, tap-to-click, and two-finger scroll
            {
                var sens200=touch with{TouchSensitivity=200};
                var sens50=touch with{TouchSensitivity=50};
                var sm=new Mapper();
                sm.Apply(firstContact,sens200,.008);
                Check(sm.Apply(firstContact with{TouchX=505},sens200,.008).DX==10,"touch sensitivity 200%");
                sm=new Mapper();
                sm.Apply(firstContact,sens50,.008);
                int half1=sm.Apply(firstContact with{TouchX=501},sens50,.008).DX;
                int half2=sm.Apply(firstContact with{TouchX=502},sens50,.008).DX;
                Check(half1==0 && half2==1,"touch sensitivity 50% sub-pixel accumulation");

                // Physical left-zone click & drag (stabilizes <=3 micro-wobble, allows drag >3, suppresses default Xbox Back leak)
                var cm=new Mapper();
                var leftTouch=firstContact with{TouchX=600,TouchY=500,Finger=2};
                cm.Apply(leftTouch,touch,.008);
                var pressFrame=leftTouch with{Bits=1<<17,TouchX=602,TouchY=501}; // +2,+1 micro-wobble right on click
                var pressedOut=cm.Apply(pressFrame,touch,.008);
                Check(pressedOut.MouseButtons==1 && pressedOut.DX==0 && pressedOut.DY==0 && pressedOut.Buttons==0,"physical left click holds LMB, stabilizes wobble, suppresses Back leak");
                // Dragging across right zone while held keeps LMB latched!
                var dragOut=cm.Apply(pressFrame with{TouchX=630,TouchY=510},touch,.008);
                Check(dragOut.MouseButtons==1 && dragOut.DX==28 && dragOut.DY==9,"physical click-and-drag retains LMB");
                var relOut=cm.Apply(leftTouch with{TouchX=630,TouchY=510,Bits=0},touch,.008);
                Check(relOut.MouseButtons==0,"physical click release clears LMB");

                // Physical right-zone click (x >= 1280) -> RMB
                var rightClickOut=cm.Apply(firstContact with{TouchX=1500,TouchY=500,Finger=3,Bits=1<<17},touch,.008);
                Check(rightClickOut.MouseButtons==2,"physical right-zone press latches RMB");

                // 1-finger short tap -> LMB pulse then auto-release
                var tapM=new Mapper();
                tapM.Apply(firstContact with{Finger=7,TouchX=400,TouchY=400},touch,.01);
                tapM.Apply(firstContact with{Finger=7,TouchX=405,TouchY=402},touch,.04);
                var tapPulse=tapM.Apply(firstContact with{Finger=-1},touch,.01);
                Check(tapPulse.MouseButtons==1,"1-finger tap emits LMB pulse");
                var tapSettled=tapM.Apply(firstContact with{Finger=-1},touch,.04);
                Check(tapSettled.MouseButtons==0,"tap pulse auto-releases");

                // 2-finger short tap -> RMB pulse
                var tap2M=new Mapper();
                var twoDown=new Frame(128,128,128,128,0,0,0,0,0,100,false,true,false,400,400,10,900,400,11);
                tap2M.Apply(twoDown,touch,.01);
                tap2M.Apply(twoDown,touch,.04);
                var tap2Pulse=tap2M.Apply(firstContact with{Finger=-1},touch,.01);
                Check(tap2Pulse.MouseButtons==2,"2-finger tap emits RMB pulse");

                // Two-finger smooth scroll (vertical + horizontal, suppresses cursor move, no tap on lift)
                var scrM=new Mapper();
                scrM.Apply(twoDown,touch,.01);
                var scrDown=scrM.Apply(twoDown with{TouchY=430,TouchY2=430},touch,.01);
                var scrUp=scrM.Apply(twoDown with{TouchY=380,TouchY2=380},touch,.01);
                var scrLift=scrM.Apply(firstContact with{Finger=-1},touch,.01);
                Check(scrDown.WheelY>0 && scrDown.DX==0 && scrDown.DY==0 && scrUp.WheelY<0 && scrUp.DX==0 && scrLift.MouseButtons==0,
                    $"two-finger scroll wheelY={scrDown.WheelY}/{scrUp.WheelY} without cursor drift or false tap");

                // Profile validation & round-trip for new TouchSensitivity/TapClick/TwoFingerScroll
                foreach(int badSens in new[]{0,19,251,999}){
                    try{(touch with{TouchSensitivity=badSens}).Validate();throw new Exception("invalid touch sensitivity accepted");}
                    catch(InvalidDataException){Check(true,"reject invalid touch sensitivity "+badSens);}
                }
                var customTouch=touch with{TouchSensitivity=165,TouchTapClick=false,TouchTwoFingerScroll=false,TouchDial=TouchDialMode.Left};
                var rtTouch=System.Text.Json.JsonSerializer.Deserialize<Profile>(System.Text.Json.JsonSerializer.Serialize(customTouch,Settings.Format))!;
                rtTouch.Validate();
                Check(rtTouch.TouchSensitivity==165 && !rtTouch.TouchTapClick && !rtTouch.TouchTwoFingerScroll && rtTouch.TouchDial==TouchDialMode.Left,"touchpad mouse profile fields round-trip");

                // Touchpad iPod Click Wheel rotary scroll: Full, Left zone-latch, and Right zone-latch (including +-PI wraparound)
                int SpinTouchCircle(Mapper map,Profile prof,double cx,double cy,double rad,bool clockwise,int steps,int fingerId){
                    int totalW=0;
                    bool anyCursor=false;
                    for(int k=0;k<=steps;k++){
                        double a=(clockwise?1.0:-1.0)*(Math.PI*0.7+k*(Math.PI*1.4/steps)); // crosses +-PI boundary!
                        int tx=Math.Clamp((int)Math.Round(cx+Math.Cos(a)*rad),0,1919);
                        int ty=Math.Clamp((int)Math.Round(cy+Math.Sin(a)*rad),0,1079);
                        var o=map.Apply(firstContact with{Finger=fingerId,TouchX=tx,TouchY=ty},prof,.012);
                        totalW+=o.WheelY;
                        if(o.DX!=0 || o.DY!=0)anyCursor=true;
                    }
                    var lift=map.Apply(firstContact with{Finger=-1},prof,.012);
                    if(lift.MouseButtons!=0)throw new Exception("iPod dial spin triggered false tap click");
                    if(anyCursor)throw new Exception("iPod dial moved cursor");
                    return totalW;
                }
                var fullDialProf=touch with{TouchDial=TouchDialMode.Full};
                int fullCw=SpinTouchCircle(new Mapper(),fullDialProf,960,540,260,clockwise:true,24,20);
                int fullCcw=SpinTouchCircle(new Mapper(),fullDialProf,960,540,260,clockwise:false,24,21);
                Check(fullCw<-200 && fullCcw>200,$"touchpad iPod Full dial CW={fullCw} CCW={fullCcw}");

                var leftDialProf=touch with{TouchDial=TouchDialMode.Left};
                var leftMap=new Mapper();
                int leftCw=SpinTouchCircle(leftMap,leftDialProf,380,540,220,clockwise:true,20,22);
                leftMap.Apply(firstContact with{Finger=23,TouchX=1200,TouchY=540},leftDialProf,.01);
                var rightSideCursor=leftMap.Apply(firstContact with{Finger=23,TouchX=1225,TouchY=540},leftDialProf,.01);
                Check(leftCw<-150 && rightSideCursor.DX==25 && rightSideCursor.WheelY==0,$"touchpad iPod Left zone scrolls ({leftCw}) while right side moves cursor");

                var rightDialProf=touch with{TouchDial=TouchDialMode.Right};
                var rightMap=new Mapper();
                int rightCcw=SpinTouchCircle(rightMap,rightDialProf,1540,540,220,clockwise:false,20,24);
                rightMap.Apply(firstContact with{Finger=25,TouchX=400,TouchY=540},rightDialProf,.01);
                var leftSideCursor=rightMap.Apply(firstContact with{Finger=25,TouchX=420,TouchY=540},rightDialProf,.01);
                Check(rightCcw>150 && leftSideCursor.DX==20 && leftSideCursor.WheelY==0,$"touchpad iPod Right zone scrolls ({rightCcw}) while left side moves cursor");

                // Keyboard mode: Desktop preset, Stick iPod dial, Stick mouse/scroll, Stick WASD/Arrows, and Mouse L/R/M keys
                var desk=new Profile{Mode=OutputMode.Keyboard};
                desk.ApplyDesktopKeyboardPreset();
                desk.Validate();
                var deskRt=System.Text.Json.JsonSerializer.Deserialize<Profile>(System.Text.Json.JsonSerializer.Serialize(desk,Settings.Format))!;
                deskRt.Validate();
                Check(deskRt.KeyboardLeftStick==StickKeyboardMode.WheelDial && deskRt.KeyboardRightStick==StickKeyboardMode.MouseMove &&
                      deskRt.KeyboardKeys[1]==1 && deskRt.KeyboardKeys[2]==2 && deskRt.KeyboardKeys[13]==4 && deskRt.TouchMouse,
                      "desktop keyboard+mouse preset and round-trip");

                // Stick iPod WheelDial (left stick CW -> down, CCW -> up, center -> silent)
                var smm=new StickMouseMapper();
                smm.Apply(firstContact,desk,.01,out int zdx,out int zdy,out int zwy,out int zwx);
                Check(zdx==0 && zdy==0 && zwy==0 && zwx==0,"centered sticks emit zero mouse/scroll");
                int stickCw=0,stickCcw=0;
                for(int k=0;k<=24;k++){
                    double a=Math.PI*0.7+k*(Math.PI*1.4/24);
                    byte lx=(byte)Math.Clamp(Math.Round(127.5+Math.Cos(a)*115),0,255);
                    byte ly=(byte)Math.Clamp(Math.Round(127.5+Math.Sin(a)*115),0,255);
                    smm.Apply(firstContact with{LX=lx,LY=ly},desk,.012,out _,out _,out int wy,out _);
                    stickCw+=wy;
                }
                smm.Apply(firstContact,desk,.012,out _,out _,out _,out _); // release to center
                for(int k=0;k<=24;k++){
                    double a=-(Math.PI*0.7+k*(Math.PI*1.4/24));
                    byte lx=(byte)Math.Clamp(Math.Round(127.5+Math.Cos(a)*115),0,255);
                    byte ly=(byte)Math.Clamp(Math.Round(127.5+Math.Sin(a)*115),0,255);
                    smm.Apply(firstContact with{LX=lx,LY=ly},desk,.012,out _,out _,out int wy,out _);
                    stickCcw+=wy;
                }
                Check(stickCw<-200 && stickCcw>200,$"stick iPod WheelDial CW={stickCw} CCW={stickCcw}");

                // Stick MouseMove & MouseScroll
                smm.Reset();
                int moveX=0,moveY=0;
                for(int k=0;k<10;k++){
                    smm.Apply(firstContact with{RX=255,RY=220},desk,.01,out int mdx,out int mdy,out _,out _);
                    moveX+=mdx;moveY+=mdy;
                }
                Check(moveX>80 && moveY>30,$"stick MouseMove dx={moveX} dy={moveY}");
                var scrollProf=desk with{KeyboardLeftStick=StickKeyboardMode.MouseScroll,KeyboardRightStick=StickKeyboardMode.Off};
                smm.Reset();
                int upW=0,dnW=0;
                for(int k=0;k<10;k++){smm.Apply(firstContact with{LY=0},scrollProf,.01,out _,out _,out int wy,out _);upW+=wy;}
                for(int k=0;k<10;k++){smm.Apply(firstContact with{LY=255},scrollProf,.01,out _,out _,out int wy,out _);dnW+=wy;}
                Check(upW>100 && dnW<-100,$"stick MouseScroll up={upW} down={dnW}");

                // Stick WASD / Arrows + Mouse L/R/M keys in KeyboardOutput
                var kbSent=new List<(int Key,bool Down)>();
                using var kbStickOut=new KeyboardOutput((k,down)=>{kbSent.Add((k,down));return true;});
                var wasdProf=desk with{KeyboardLeftStick=StickKeyboardMode.Wasd,KeyboardRightStick=StickKeyboardMode.Arrows};
                kbStickOut.Submit(firstContact,wasdProf,true,out byte mb0);
                kbStickOut.Submit(firstContact with{LX=240,LY=10,RX=128,RY=245,Bits=(1<<1)|(1<<2)|(1<<13)},wasdProf,true,out byte mbAll);
                Check(mb0==0 && mbAll==7 && kbSent.Contains(('W',true)) && kbSent.Contains(('D',true)) && kbSent.Contains((40,true)) &&
                      !kbSent.Any(x=>x.Key is 1 or 2 or 4),
                      "KeyboardOutput maps sticks to WASD/Arrows and routes LMB/RMB/MMB out without keyboard SendInput");
                kbStickOut.Submit(firstContact,wasdProf,true,out byte mbRel);
                Check(mbRel==0 && kbSent.Contains(('W',false)) && kbSent.Contains(('D',false)) && kbSent.Contains((40,false)),
                      "KeyboardOutput releases stick keys and mouse buttons cleanly");

                foreach(int badSpd in new[]{0,19,251}){
                    try{(desk with{KeyboardMouseSpeed=badSpd}).Validate();throw new Exception("invalid stick mouse speed accepted");}
                    catch(InvalidDataException){Check(true,"reject invalid keyboard mouse speed "+badSpd);}
                }
                desk.ClearKeyboardPreset();
                Check(!desk.HasAnyKeyboardControl,"ClearKeyboardPreset resets keys and sticks");
            }
            var appConfig=new Settings();
            var first=appConfig.Profiles[appConfig.Bind(@"C:\One\App.exe")];
            var second=appConfig.Profiles[appConfig.Bind(@"C:\Two\App.exe")];
            first.Mode=OutputMode.DSE;first.Left=32;first.Right=38;first.Trigger=52;
            second.Mode=OutputMode.DS4;second.Left=1;second.Right=1;second.Trigger=1;
            var running=new HashSet<string>{first.Exe};
            Check(appConfig.Resolve("",null,running.Contains)==first,"launch in background applies DSE");
            running.Add(second.Exe);
            Check(appConfig.Resolve("",first,running.Contains)==second,"newly launched DS4 takes priority");
            Check(appConfig.Resolve(first.Exe,second,running.Contains)==first,"foreground overrides startup");
            Check(appConfig.Resolve("",first,running.Contains)==first,"background retention");
            running.Remove(first.Exe);
            Check(appConfig.Resolve("",first,running.Contains)==second,"exit restores previous app");
            second.WhileRunning=false;
            Check(appConfig.Resolve("",second,running.Contains)==appConfig.Profiles[0],"foreground only");
            second.Mode=OutputMode.XInput;
            Check(appConfig.Resolve(@"C:\WindowsApps\GameBar.exe",second,running.Contains)==second,"Game Bar retains XInput");
            running.Clear();
            Check(appConfig.Resolve("GameBar.exe",second,running.Contains)==appConfig.Profiles[0],"exit during overlay");
            var offset=cross with{LX=147,RX=154,LT=103,RT=80,Bits=0xc000};
            var near=new Mapper().Apply(offset,first,.004);
            var far=new Mapper().Apply(offset,second,.004);
            Check(near==default && far.LX>0 && far.RX>0 && far.LT>0 && far.RT>0,"independent stick and trigger dead zones");
            var ps=new Mapper().Apply(cross with{Bits=1<<16},second,.004);
            var key=new GuideSwitch();
            Check(ps.Buttons==0x400 && key.Rising(ps) && !key.Rising(ps) && !key.Rising(default) && key.Rising(ps),"PS -> Guide once per press");
            Check(GuideSwitch.NeedsShortcut(GuideMethod.Auto,false) && !GuideSwitch.NeedsShortcut(GuideMethod.Auto,true)
                && !GuideSwitch.NeedsShortcut(GuideMethod.Native,false) && GuideSwitch.NeedsShortcut(GuideMethod.GameBar,true),"Guide auto and override");
            var navigation=GuideSwitch.Navigation();
            Check(new Mapper().Apply(cross with{Bits=0,LX=127,RY=127},navigation,.004)==default,"Game Bar centered sticks stay neutral");
            var nav=new Mapper().Apply(cross with{Bits=2|4|16|128|1024|2048},navigation,.004);
            var chord=nav with{Buttons=(ushort)(nav.Buttons|0x400)};
            Check(GuideSwitch.Report(chord,GuideMethod.Auto)==chord && GuideSwitch.Report(chord,GuideMethod.Native)==chord &&
                GuideSwitch.Report(chord,GuideMethod.GameBar)==nav,"Guide chord routed without duplicate system calls");
            var disabled=new GuideSwitch();
            Check(new Profile().Guide==GuideMethod.Auto && !disabled.Pressed(chord,GuideMethod.Disabled) &&
                !GuideSwitch.NeedsShortcut(GuideMethod.Disabled,false) && !GuideSwitch.NeedsShortcut(GuideMethod.Disabled,true) &&
                GuideSwitch.Report(ps,GuideMethod.Disabled)==default,"default Guide enables Game Bar Auto and Disabled blocks Guide");
            Check(GuideSwitch.Report(chord,GuideMethod.Disabled)==nav && !disabled.Pressed(chord,GuideMethod.GameBar) &&
                !disabled.Pressed(default,GuideMethod.GameBar) && disabled.Pressed(chord,GuideMethod.GameBar),"disabled preserves chords and requires a new press to open");
            var mappedPS=new Profile{Xbox=true};
            mappedPS.Keys[16]=1;
            Check(GuideSwitch.Report(new Mapper().Apply(cross with{Bits=1<<16},mappedPS,.004),mappedPS.Guide).Buttons==0x1000,
                "PS remapped to A remains usable");
            var bindDefault=new Settings();
            bindDefault.Profiles[0].Guide=GuideMethod.Native;
            Check(bindDefault.Profiles[bindDefault.Bind(@"C:\Test\Guide.exe")].Guide==GuideMethod.Auto,"new Xbox bindings default to Guide Auto");
            byte[] packet=new byte[8+2*64],copy=new byte[64];
            packet[0]=64;packet[4]=2;packet[8]=packet[72]=1;packet[80]=0x22;
            Check(GameBarInput.CopyReport(packet,copy)==64 && Frame.Parse(copy,out var barFrame) &&
                new Mapper().Apply(barFrame,navigation,.004).Buttons==0x1008,"Game Bar USB report forwards right and A");
            Check(GameBarInput.CopyReport(packet.AsSpan(0,packet.Length-1),copy)==0 &&
                GameBarInput.CopyReport(packet,new byte[10])==0 && GameBarInput.CopyReport(packet.AsSpan(0,7),copy)==0,"reject truncated Raw Input");
            packet[72]=0;
            Check(GameBarInput.CopyReport(packet,copy)==0,"reject unexpected Raw Input ID");
            var heldGuide=new GuideSwitch();
            Check(Enumerable.Range(0,1500).Count(_=>heldGuide.Rising(chord))==1 && !heldGuide.Rising(nav) && heldGuide.Rising(chord),"Guide hold and release");
            var analog=new Mapper().Apply(firstContact with{Bits=(1<<14)|(1<<15),LT=6,RT=255,LX=190,RY=80},navigation,.004);
            Check(analog.LT==6 && analog.RT==255 && analog.LX>0 && analog.RY>0 && analog.DX==0 && analog.DY==0,"overlay analog and mouse isolation");
            Check(nav.Buttons==0x3309,"Game Bar A B dpad and bumpers");
            Check(SonyReport.Buttons(default)==8 && SonyReport.Buttons(nav)==0x361 && SonyReport.Buttons(new(0xf3f0,1,1,0,0,0,0))==0xfff8,
                "DS4 neutral, diagonal, face buttons, shoulders, triggers and clicks");
            Check(SonyReport.Special(ps,true)==3 && SonyReport.Axis(0)==128 && SonyReport.Axis(-32767)==0 && SonyReport.Axis(32767)==255,"Sony PS touch and axis limits");
            byte[] sony=new byte[64];sony[0]=1;
            var extreme=new Output(0x1409,3,171,-32767,32767,32767,-32767);
            bt[11]=0xf4;
            SonyReport.Pack(sony.AsSpan(1),extreme,bt,true,37,true);
            Check(Frame.Parse(sony,out var edge) && edge.LX==0 && edge.LY==0 && edge.RX==255 && edge.RY==255 && edge.LT==3 &&
                edge.RT==171 && edge.Held(1) && edge.Held(16) && edge.Held(17) && edge.Held(21) && edge.Contacts==2 &&
                edge.TouchX2==pair.TouchX2 && sony[7]==37,"BT to DSE USB body with both touches and Edge keys");
            SonyReport.Pack(sony.AsSpan(1),ps,bt,false,38,false);
            Check(Frame.Parse(sony,out var ds5) && !ds5.Held(21) && ds5.Held(16) && ds5.Held(18) && ds5.Contacts==2,"DS5 drops Edge-only bits");
            SonyReport.Pack(sony.AsSpan(1),default,default,false,39,false);
            Check(Frame.Parse(sony,out var idle) && idle.Contacts==0 && idle.Bits==0 && idle.LX==128,"neutral Sony report clears contacts");
            using(var context=new HIDMaestro.HMContext()){
                context.LoadDefaultProfiles();
                Check(VirtualSense.Persona(context,true).Id=="dualsense-edge" && VirtualSense.Persona(context,false).Id=="dualsense","HIDMaestro DSE and DS5 profiles + USB IDs");
            }
            var legacy=System.Text.Json.JsonSerializer.Deserialize<Profile>("{\"Xbox\":true}")!;
            Check(legacy.Mode==OutputMode.XInput && !new Profile().Virtual,"migrate 2.2 Xbox flag");
            Check(legacy.Guide==GuideMethod.Auto,"old Xbox profile without Guide defaults to Auto Game Bar");
            foreach(var method in new[]{GuideMethod.Auto,GuideMethod.Native,GuideMethod.GameBar,GuideMethod.Disabled}){
                var choice=System.Text.Json.JsonSerializer.Deserialize<Profile>("{\"Guide\":"+(int)method+"}")!;
                choice.Validate();
                Check(choice.Guide==method,"saved Guide mode "+method);
            }
            Check(legacy.TouchInertia==35 && !legacy.TouchMouse && legacy.KeyboardKeys.All(k=>k==0),"legacy defaults without keyboard output");
            first.TouchInertia=71;
            Check(second.TouchInertia==35,"independent inertia");
            foreach(int bad in new[]{-1,101}){
                try{(first with{TouchInertia=bad}).Validate();throw new Exception("invalid inertia accepted");}
                catch(InvalidDataException){Check(true,"invalid inertia rejected "+bad);}
            }
            foreach(var modeValue in Enum.GetValues<OutputMode>()){
                first.Mode=modeValue;
                var json=System.Text.Json.JsonSerializer.Serialize(first,Settings.Format);
                var saved=System.Text.Json.JsonSerializer.Deserialize<Profile>(json)!;
                saved.Validate();
                Check(saved.Mode==modeValue && saved.TouchInertia==71 && saved.Left==32 && saved.WhileRunning==true && !json.Contains("\"Xbox\""),"round trip "+modeValue);
            }
            string temp=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json");
            try{
                var fresh=Settings.Load(temp).Profiles[0];
                Check(fresh.Mode==OutputMode.Direct && fresh.Guide==GuideMethod.Auto && !fresh.Managed && !fresh.Exclusive,"first run Direct without takeover and Xbox Guide Auto");
                s.Save(temp);
                var loaded=Settings.Load(temp);
                Check(!loaded.Profiles[0].Virtual && loaded.Profiles[1].Xbox,"settings roundtrip preserves direct and Xbox");
            }finally{File.Delete(temp);}
            // DualSense hardware Mic Mute LED output report encoding (USB + BT CRC32)
            {
                var usbOn=Reports.MakeMicLed(false,0,true);
                var usbOff=Reports.MakeMicLed(false,0,false);
                var btOn=Reports.MakeMicLed(true,3,true);
                Check(usbOn.Length==48 && usbOn[0]==2 && usbOn[1]==0 && (usbOn[2]&1)==1 && usbOn[9]==1,"USB mic mute LED on packet");
                Check(usbOff.Length==48 && (usbOff[2]&1)==1 && usbOff[9]==0,"USB mic mute LED off packet");
                Check(btOn.Length==78 && btOn[0]==0x31 && btOn[1]==0x30 && (btOn[4]&1)==1 && btOn[11]==1 &&
                      Reports.Crc(0xa2,btOn.AsSpan(0,74))==BitConverter.ToUInt32(btOn,74),"BT mic mute LED framing and CRC32");
            }
            p.Keys[0]=19;try{p.Validate();throw new Exception("bad map accepted");}catch(InvalidDataException){output.Add("PASS invalid map rejected");}
            // AudioGuard quadraphonic detection & snappy simultaneous 4-channel haptic PCM
            Check(!AudioGuard.IsQuadraphonic(2,0x03u) && !AudioGuard.IsQuadraphonic(2,0u) &&
                  AudioGuard.IsQuadraphonic(4,0x33u) && !AudioGuard.IsQuadraphonic(4,0x03u) &&
                  !AudioGuard.IsQuadraphonic(4,0x0Fu) && AudioGuard.IsQuadraphonic(4,0u) &&
                  AudioGuard.IsQuadraphonic(6,0x3Fu),"AudioGuard.IsQuadraphonic masks");
            Check(AudioGuard.ReadChannelMask(new AudioGuard.QuadPcmWaveFormat(48000))==0x33u &&
                  AudioGuard.ReadChannelMask(new NAudio.Wave.WaveFormat(48000,16,2))==0u &&
                  AudioGuard.ReadChannelMask(new NAudio.Wave.WaveFormatExtensible(48000,16,4))==0x0Fu,
                  "AudioGuard.ReadChannelMask WaveFormatExtensible");
            _ = AudioGuard.Inspect();
            {
                var quadPcm=AudioGuard.BuildQuadHapticPcm(48000);
                int quadFrames=(int)Math.Round(48000*0.24);
                Check(quadPcm.Length==quadFrames*8,"quad haptic PCM length");
                bool frontSilent=true;
                int peakL=0,peakR=0;
                for(int i=0;i<quadFrames;i++){
                    int pcmOff=i*8;
                    short fl=System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(quadPcm.AsSpan(pcmOff,2));
                    short fr=System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(quadPcm.AsSpan(pcmOff+2,2));
                    short bl=System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(quadPcm.AsSpan(pcmOff+4,2));
                    short br=System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(quadPcm.AsSpan(pcmOff+6,2));
                    if(fl!=0 || fr!=0)frontSilent=false;
                    int al=Math.Abs((int)bl),ar=Math.Abs((int)br);
                    if(al>peakL)peakL=al;
                    if(ar>peakR)peakR=ar;
                }
                Check(frontSilent && peakL>20000 && peakR>20000,
                    $"quad haptic PCM dual-channel simultaneous pulse L={peakL} R={peakR}");
            }
            // RadialDetector immediate chord fire, full-release re-arm, PsChordGuard 90ms window, RadialReducer 60ms neutral gate, and batched RAWHID extraction
            {
                Check(RadialTriggers.Labels.Length==Enum.GetValues<RadialTrigger>().Length,"radial trigger labels count");
                var rd=new RadialDetector();
                var psOpt=neutral with{Bits=(1<<16)|(1<<9)};
                var psOnly=neutral with{Bits=1<<16};
                var optOnly=neutral with{Bits=1<<9};
                // Multi-button chord fires immediately on first simultaneous frame, does NOT re-arm on partial release, re-arms only after full release
                Check(rd.Update(psOpt,RadialTrigger.PsOptions,1000) &&
                      !rd.Update(psOpt,RadialTrigger.PsOptions,1050) &&
                      !rd.Update(psOnly,RadialTrigger.PsOptions,1100) &&
                      !rd.Update(psOpt,RadialTrigger.PsOptions,1150) &&
                      !rd.Update(optOnly,RadialTrigger.PsOptions,1200) &&
                      !rd.Update(psOpt,RadialTrigger.PsOptions,1250) &&
                      !rd.Update(neutral,RadialTrigger.PsOptions,1300) &&
                      rd.Update(psOpt,RadialTrigger.PsOptions,1350),"RadialDetector PsOptions immediate fire and full-release re-arm");

                // Switching trigger while buttons already held waits for neutral before firing
                Check(!rd.Update(psOpt,RadialTrigger.L1R1Options,1400) &&
                      !rd.Update(neutral with{Bits=(1<<10)|(1<<11)|(1<<9)},RadialTrigger.L1R1Options,1410) &&
                      !rd.Update(neutral,RadialTrigger.L1R1Options,1420) &&
                      rd.Update(neutral with{Bits=(1<<10)|(1<<11)|(1<<9)},RadialTrigger.L1R1Options,1430),"RadialDetector waits for neutral on trigger change");

                var muteKey=neutral with{Bits=1<<18};
                rd.Reset();
                Check(!rd.Update(muteKey,RadialTrigger.MuteHold,2000) &&
                      !rd.Update(muteKey,RadialTrigger.MuteHold,2419) &&
                      rd.Update(muteKey,RadialTrigger.MuteHold,2420) &&
                      !rd.Update(muteKey,RadialTrigger.MuteHold,3000) &&
                      !rd.Update(neutral,RadialTrigger.MuteHold,3050) &&
                      !rd.Update(muteKey,RadialTrigger.MuteHold,3100) &&
                      !rd.Update(muteKey,RadialTrigger.MuteHold,3300) &&
                      !rd.Update(neutral,RadialTrigger.MuteHold,3350) &&
                      !rd.Update(muteKey,RadialTrigger.MuteHold,3400) &&
                      rd.Update(muteKey,RadialTrigger.MuteHold,3820),"RadialDetector MuteHold 420ms and re-arm");
                Check(!rd.Update(psOpt,RadialTrigger.Disabled,4000) &&
                      !rd.Update(psOpt,RadialTrigger.Disabled,5000) &&
                      !rd.Update(muteKey,RadialTrigger.Disabled,6000) &&
                      !rd.Update(muteKey,RadialTrigger.Disabled,7000),"RadialDetector Disabled never fires");

                // PsChordGuard: reserves PS for 90ms when chord uses PS, replays clean tap if released alone, forwards after 90ms if held alone, suppresses consumed chord through release
                var guard=new PsChordGuard();
                var f0=guard.Filter(psOnly,RadialTrigger.PsOptions,1000,out bool psSup0,out _);
                var f1=guard.Filter(psOnly,RadialTrigger.PsOptions,1089,out bool psSup1,out _);
                var f2=guard.Filter(psOnly,RadialTrigger.PsOptions,1090,out bool psSup2,out _);
                Check(!f0.Held(16) && psSup0 && !f1.Held(16) && psSup1 && f2.Held(16) && !psSup2,"PsChordGuard 90ms PS hold reservation");

                guard.Reset();
                var tap0=guard.Filter(psOnly,RadialTrigger.PsOptions,2000,out _,out _);
                var tap1=guard.Filter(neutral,RadialTrigger.PsOptions,2040,out _,out _);
                var tap2=guard.Filter(neutral,RadialTrigger.PsOptions,2070,out _,out _);
                Check(!tap0.Held(16) && tap1.Held(16) && !tap2.Held(16),"PsChordGuard replays standalone quick PS tap");

                guard.Reset();
                guard.SuppressUntilRelease((1<<16)|(1<<9));
                var sup1=guard.Filter(psOpt,RadialTrigger.PsOptions,3000,out bool psSup3,out _);
                var sup2=guard.Filter(optOnly,RadialTrigger.PsOptions,3010,out _,out _);
                var sup3=guard.Filter(neutral,RadialTrigger.PsOptions,3020,out _,out _);
                var sup4=guard.Filter(optOnly,RadialTrigger.PsOptions,3030,out _,out _);
                Check(!sup1.Held(16) && !sup1.Held(9) && psSup3 && !sup2.Held(9) && !sup3.Held(9) && sup4.Held(9),"PsChordGuard suppresses consumed chord until release");

                // MuteTapDetector: immediate single-tap toggle, plus short-tap vs long-hold arbitration under MuteHold
                var mt=new MuteTapDetector();
                Check(!mt.Update(muteKey,RadialTrigger.PsOptions,true,100) && // held on startup must not fire
                      !mt.Update(neutral,RadialTrigger.PsOptions,true,120) &&
                      mt.Update(muteKey,RadialTrigger.PsOptions,true,140) &&
                      !mt.Update(muteKey,RadialTrigger.PsOptions,true,160) &&
                      !mt.Update(neutral,RadialTrigger.PsOptions,true,180),"MuteTapDetector single-click edge detection");
                mt.Reset();
                Check(!mt.Update(neutral,RadialTrigger.MuteHold,true,200) &&
                      !mt.Update(muteKey,RadialTrigger.MuteHold,true,220) &&
                      mt.Update(neutral,RadialTrigger.MuteHold,true,350) && // short tap < 360ms fires on release
                      !mt.Update(muteKey,RadialTrigger.MuteHold,true,400) &&
                      !mt.Update(muteKey,RadialTrigger.MuteHold,true,850) &&
                      !mt.Update(neutral,RadialTrigger.MuteHold,true,900),"MuteTapDetector short tap vs long hold under MuteHold");

                // RadialReducer: right stick selects mode (60ms neutral gate), left stick adjusts intensity,
                // △ Pause, □ HidHide, × SaveGameProfile, R1 OpenMapping, ○ Cancel beats everything.
                var red=new RadialReducer();
                OutputMode[] ds5Modes=[OutputMode.XInput,OutputMode.Direct,OutputMode.Keyboard,OutputMode.DS4];
                var actions=new System.Collections.Generic.List<RadialAction>();
                red.Begin(7,ds5Modes,OutputMode.XInput,80,true,(1<<10)|(1<<11)|(1<<9),1000);
                // Tilted right stick while opening must NOT arm or confirm on release
                red.Feed(neutral with{RX=245,RY=128,Bits=(1<<10)|(1<<11)|(1<<9)},1005,out _);
                red.Feed(neutral with{RX=128,RY=128,Bits=0},1010,out _);
                red.Drain(actions);
                Check(actions.Count==0 && red.Active && !red.Snapshot().StickArmed,"RadialReducer ignores tilted right stick before 60ms neutral gate");
                // Hold neutral for 60ms -> arms right stick!
                red.Feed(neutral,1070,out _);
                Check(red.Snapshot().StickArmed,"RadialReducer arms right stick after 60ms continuous neutral");
                // Tilt right stick right (Direct at 0 deg in [Xbox, Direct, Keyboard, DS4]) then release -> confirms Direct!
                red.Feed(neutral with{RX=245,RY=128},1080,out _);
                Check(red.Snapshot().PreviewMode==OutputMode.Direct,"RadialReducer right stick right selects Direct");
                red.Feed(neutral,1090,out _);
                actions.Clear();
                red.Drain(actions);
                Check(actions.Count==1 && actions[0].Kind==RadialActionKind.Confirm && actions[0].Mode==OutputMode.Direct && !red.Active,"RadialReducer confirms Direct on right stick release");

                // Face buttons & R1 dispatch exact actions; ○ Cancel beats × on same frame
                red.Begin(8,ds5Modes,OutputMode.XInput,80,true,0,2000);
                red.Feed(neutral,2005,out _);
                red.Feed(neutral with{Bits=(1<<3)},2010,out _); // △ Pause
                red.Feed(neutral with{Bits=(1<<0)},2015,out _); // □ HidHide
                red.Feed(neutral with{Bits=(1<<1)},2020,out _); // × SaveGameProfile
                red.Feed(neutral with{Bits=(1<<11)},2025,out _); // R1 OpenMapping
                actions.Clear();
                red.Drain(actions);
                Check(actions.Count==4 &&
                      actions[0].Kind==RadialActionKind.TogglePause &&
                      actions[1].Kind==RadialActionKind.ToggleHidHide &&
                      actions[2].Kind==RadialActionKind.SaveGameProfile &&
                      actions[3].Kind==RadialActionKind.OpenMapping,"RadialReducer face buttons △/□/× and R1 actions");

                red.Begin(81,ds5Modes,OutputMode.XInput,80,true,0,2100);
                red.Feed(neutral,2105,out _);
                red.Feed(neutral with{Bits=(1<<1)|(1<<2)},2110,out _);
                actions.Clear();
                red.Drain(actions);
                Check(actions.Count==1 && actions[0].Kind==RadialActionKind.Cancel,"RadialReducer ○ cancel beats × on same frame");

                // Left stick Y adjusts intensity at 1000Hz with bounded backlog and coalesced wake notifications
                red.Begin(9,ds5Modes,OutputMode.XInput,50,true,0,3000);
                int wakes=0;
                for(int k=0;k<1000;k++){
                    var burstFrame=neutral with{LY=(byte)(k<10?128:10)};
                    red.Feed(burstFrame,3000+k,out bool wake);
                    if(wake)wakes++;
                }
                actions.Clear();
                red.Drain(actions);
                Check(wakes==1 && actions.Count<=32 && actions.Count>0 && actions[^1].Intensity>50,"RadialReducer left stick adjusts intensity with coalesced 1000Hz wakes");

                // UI-driven mouse/keyboard hover SyncPreview must stay sticky across Drain() without snapping back,
                // while an active right-stick tilt still wins over SyncPreview.
                red.Begin(95,ds5Modes,OutputMode.Direct,80,true,0,3500);
                red.Feed(neutral,3500,out _);
                red.Feed(neutral,3570,out _);
                red.SyncPreview(95,OutputMode.DS5);
                actions.Clear();
                var syncedSnap=red.Drain(actions);
                Check(syncedSnap.PreviewMode==OutputMode.DS5,"RadialReducer SyncPreview persists across Drain (no mouse hover flicker)");
                red.SyncPreview(94,OutputMode.XInput);
                Check(red.Snapshot().PreviewMode==OutputMode.DS5,"RadialReducer SyncPreview ignores stale epoch");
                red.Feed(neutral with{RX=245,RY=128},3580,out _); // tilt right stick -> Direct
                red.SyncPreview(95,OutputMode.Keyboard);
                Check(red.Snapshot().PreviewMode==OutputMode.Direct,"RadialReducer SyncPreview does not clobber active right-stick tilt");

                // Batched RAWHID packet with 3 USB 64-byte reports where chord occurs only in report #2
                var batch=new byte[8+64*3];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(batch.AsSpan(0,4),64);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(batch.AsSpan(4,4),3);
                for(int r=0;r<3;r++){
                    int repOff=8+r*64;
                    batch[repOff]=1;
                    batch[repOff+1]=batch[repOff+2]=batch[repOff+3]=batch[repOff+4]=128;
                    batch[repOff+8]=0x08;
                }
                batch[8+64+9]=0x20; // Options on report #2
                batch[8+64+10]=0x01; // PS on report #2
                var extracted=new System.Collections.Generic.List<Frame>();
                int nFrames=GameBarInput.ExtractFrames(batch,extracted);
                Check(nFrames==3 && !extracted[0].Held(16) && extracted[1].Held(16) && extracted[1].Held(9) && !extracted[2].Held(16),"GameBarInput.ExtractFrames preserves middle-of-batch chord");
            }
            // Profile touch split mutual exclusion, WithParametersFrom, and single-profile JSON round-trip
            {
                var splitProfile=new Profile();
                Check(!splitProfile.IsTouchSplit && splitProfile.Keys[17]==9 && splitProfile.Keys[23]==0 && splitProfile.Keys[24]==0,"touch split default off");
                splitProfile.SetTouchSplit(true);
                Check(splitProfile.IsTouchSplit && splitProfile.Keys[17]==0 && splitProfile.Keys[23]==9 && splitProfile.Keys[24]==10,"touch split enables left/right defaults and clears whole click");
                splitProfile.Keys[23]=3;splitProfile.Keys[24]=4;
                splitProfile.SetTouchSplit(true);
                Check(splitProfile.IsTouchSplit && splitProfile.Keys[17]==0 && splitProfile.Keys[23]==3 && splitProfile.Keys[24]==4,"touch split preserves custom left/right bindings");
                splitProfile.SetTouchSplit(false);
                Check(!splitProfile.IsTouchSplit && splitProfile.Keys[17]==9 && splitProfile.Keys[23]==0 && splitProfile.Keys[24]==0,"touch split off clears left/right and restores whole click");
                splitProfile.Keys[17]=10;
                splitProfile.SetTouchSplit(false);
                Check(!splitProfile.IsTouchSplit && splitProfile.Keys[17]==10 && splitProfile.Keys[23]==0 && splitProfile.Keys[24]==0,"touch split off preserves custom whole click");
                splitProfile.Validate();

                var dst=new Profile{Exe=@"C:\Games\Target.exe",Name="目标方案",WhileRunning=false,Mode=OutputMode.Direct,Left=5};
                var src=new Profile{Exe=@"C:\Games\Source.exe",Name="来源方案",WhileRunning=true,Mode=OutputMode.XInput,Left=19,Rumble=42,Speaker=65};
                src.SetTouchSplit(true);
                var merged=dst.WithParametersFrom(src);
                src.Keys[23]=1;
                Check(merged.Exe==dst.Exe && merged.Name==dst.Name && merged.WhileRunning==dst.WhileRunning &&
                      merged.Mode==OutputMode.XInput && merged.Left==19 && merged.Rumble==42 && merged.Speaker==65 &&
                      merged.IsTouchSplit && merged.Keys[23]==9,"WithParametersFrom preserves identity and deep-copies parameters");

                string singleJson=merged.ToSingleJson();
                Check(!singleJson.Contains("Target.exe",StringComparison.OrdinalIgnoreCase),"ToSingleJson strips Exe");
                var imported=Profile.FromSingleJson(singleJson);
                Check(imported.Exe=="" && imported.Name=="目标方案" && imported.Mode==OutputMode.XInput &&
                      imported.Left==19 && imported.Rumble==42 && imported.Speaker==65 && imported.IsTouchSplit,
                      "ToSingleJson / FromSingleJson round trip");
                var withExeImported=Profile.FromSingleJson(System.Text.Json.JsonSerializer.Serialize(merged,Settings.Format));
                Check(withExeImported.Exe=="","FromSingleJson clears Exe");
                foreach(var badJson in new[]{"","{\"Left\":999}","{\"Speaker\":150}"}){
                    try{Profile.FromSingleJson(badJson);throw new Exception("invalid single json accepted");}
                    catch(InvalidDataException){Check(true,"FromSingleJson rejects invalid profile");}
                }
            }
            // Overclock (HIDUSBF NoPatch) pure filter & targeting helpers
            {
                Check(Overclock.IsDualSenseUsbTarget(@"USB\VID_054C&PID_0CE6\8&7917B58&0&1","usbccgp") &&
                      !Overclock.IsDualSenseUsbTarget(@"USB\VID_054C&PID_0CE6&MI_03\9&6B926DE&2&0003","HidUsb") &&
                      !Overclock.IsDualSenseUsbTarget(@"USB\VID_054C&PID_0CE6&MI_00\9&6B926DE&2&0000","usbaudio") &&
                      !Overclock.IsDualSenseUsbTarget(@"USB\VID_054C&PID_0DF2\8&1234&0&1","usbccgp") &&
                      !Overclock.IsDualSenseUsbTarget(@"USB\VID_046D&PID_C547\7&1234&0&1","usbccgp"),
                      "Overclock.IsDualSenseUsbTarget strictly targets standard DS5 USB composite device");
                var added=Overclock.AddFilter(["OtherFilter"]);
                Check(added.Length==2 && Overclock.HasFilter(added) && Overclock.AddFilter(added).Length==2,"Overclock.AddFilter deduplicates");
                var encoded=Overclock.EncodeMultiSz(added);
                var parsed=Overclock.ParseMultiSz(encoded);
                Check(parsed.SequenceEqual(added),"Overclock MultiSz roundtrip");
                var removed=Overclock.RemoveFilter(added);
                Check(removed.SequenceEqual(["OtherFilter"]) && !Overclock.HasFilter(removed),"Overclock.RemoveFilter preserves sibling filters");
                Check(Overclock.EncodeMultiSz(Overclock.RemoveFilter(["hidusbf"]))==null,"Overclock empty MultiSz encodes null for clean delete");
                Check(Overclock.NoPatchSha256.Length==64 && Overclock.TargetInterval1000Hz==4,"Overclock NoPatch SHA256 and HS 1000Hz bInterval=4 pinned");
                var ocHealth=Overclock.Inspect();
                Check(ocHealth.Summary.Length>0,"Overclock.Inspect succeeds");
            }
            // ModeCandidateController (520ms hover / 150ms leave with monotonic fill progress), PassiveRateMeter, and ProfileDraftSession
            {
                var mc = new ModeCandidateController();
                // 21 rapid scroll steps: timer resets on every step and commits at HoverDelayMs after last step while hovered
                OutputMode[] seq = [OutputMode.Direct, OutputMode.Keyboard, OutputMode.DS4, OutputMode.XInput];
                long t = 1000;
                for (int i = 0; i < 21; i++)
                {
                    t += 50;
                    mc.StartOrStep("<default>", OutputMode.XInput, seq[i % seq.Length], t, ModeCandidateController.HoverDelayMs, fromTray: false, direction: +1);
                }
                Check(mc.Active && mc.TargetMode == OutputMode.Direct, "21-step rapid scroll targets final step");
                Check(!mc.TryConsumeDue(t + ModeCandidateController.HoverDelayMs - 1, out _, out _, out _), "hovered candidate does not commit early");
                Check(mc.TryConsumeDue(t + ModeCandidateController.HoverDelayMs, out var dueMode, out var dueKey, out _) && dueMode == OutputMode.Direct && dueKey == "<default>", "hovered candidate commits once at HoverDelayMs");
                Check(!mc.Active && !mc.TryConsumeDue(t + ModeCandidateController.HoverDelayMs + 500, out _, out _, out _), "candidate is strictly one-shot");

                // Leaving orb mid-way shortens deadline to +LeaveDelayMs and keeps FillProgress monotonic
                mc.StartOrStep("<default>", OutputMode.Direct, OutputMode.Keyboard, 4000, ModeCandidateController.HoverDelayMs, fromTray: false, direction: +1);
                long leaveAt = 4000 + 200;
                double pBefore = mc.FillProgress(leaveAt);
                Check(pBefore > 0.30 && pBefore < 0.45, $"fill progress at +200ms is ~0.38 ({pBefore:0.00})");
                Check(mc.OnPointerLeft(leaveAt), "leaving orb accelerates remaining commit to LeaveDelayMs");
                double pAfter = mc.FillProgress(leaveAt);
                double pMid = mc.FillProgress(leaveAt + ModeCandidateController.LeaveDelayMs / 2);
                Check(Math.Abs(pAfter - pBefore) < 0.001 && pMid > pBefore && pMid < 1.0, "leave acceleration is monotonic with no jump");
                Check(!mc.TryConsumeDue(leaveAt + ModeCandidateController.LeaveDelayMs - 1, out _, out _, out _), "leave debounce waits full LeaveDelayMs");
                Check(mc.TryConsumeDue(leaveAt + ModeCandidateController.LeaveDelayMs, out var leftMode, out _, out _) && leftMode == OutputMode.Keyboard, "leave commits at +LeaveDelayMs");

                // Anti-jitter: re-entering orb within LeaveDelayMs cancels premature leave commit
                mc.StartOrStep("<default>", OutputMode.Direct, OutputMode.DS4, 4800, ModeCandidateController.HoverDelayMs, fromTray: false, direction: -1);
                mc.OnPointerLeft(4860);
                Check(mc.OnPointerEntered(4920) && !mc.TryConsumeDue(5020, out _, out _, out _), "re-entering orb cancels leave debounce");
                mc.Cancel();

                // Scroll back to origin cancels cleanly
                mc.StartOrStep("<default>", OutputMode.XInput, OutputMode.Direct, 5000);
                Check(mc.StartOrStep("<default>", OutputMode.XInput, OutputMode.XInput, 5200) == CandidateStepKind.RevertedToOrigin && !mc.Active, "scrolling back to committed mode cancels candidate");

                // One-shot explicit confirm cannot fire twice
                mc.StartOrStep("<default>", OutputMode.XInput, OutputMode.Keyboard, 6000);
                long gen = mc.Generation;
                Check(mc.TryConsumeConfirm(gen, out var cMode, out _) && cMode == OutputMode.Keyboard, "explicit confirm succeeds once");
                Check(!mc.TryConsumeConfirm(gen, out _, out _), "duplicate confirm rejected");

                // Outside dismiss / cancel stops any pending commit
                mc.StartOrStep("<default>", OutputMode.XInput, OutputMode.DS4, 7000);
                Check(mc.Cancel() && !mc.Active && !mc.TryConsumeDue(12000, out _, out _, out _), "cancel prevents delayed commit");

                // PassiveRateMeter sliding 1s window + silence timeout
                var meter = new PassiveRateMeter();
                for (int i = 0; i < 4; i++) meter.Record(250, i * 250);
                Check(meter.Measuring && meter.RateHz == 0, "PassiveRateMeter waits for first ~1s window");
                meter.Record(250, 1000);
                Check(!meter.Measuring && meter.Fresh && meter.RateHz is >= 980 and <= 1020, $"PassiveRateMeter measures 1000Hz accurately ({meter.RateHz}Hz)");
                meter.Tick(2600);
                Check(!meter.Fresh && meter.RateHz == 0, "PassiveRateMeter resets cleanly after 1500ms silence");

                // ProfileDraftSession field-level merge strictly preserves concurrent C-tier live edits
                var committed = new Profile { Mode = OutputMode.XInput, Left = 8, Rumble = 80, Speaker = 50, MuteMic = false };
                var draft = new ProfileDraftSession();
                draft.Bind(committed);
                Check(!draft.IsDirty, "fresh draft is clean");
                draft.Working.Left = 14;
                draft.Working.Keys[0] = 4;
                Check(draft.IsDirty && draft.DirtyCount == 2, "draft tracks exact dirty count");
                // Revert back to original clears dirty state
                draft.Working.Left = 8;
                draft.Working.Keys[0] = committed.Keys[0];
                Check(!draft.IsDirty, "reverting to baseline clears dirty flag");
                // Concurrent C-tier edit while B-tier draft is open
                draft.Working.Left = 16;
                committed.Rumble = 35;
                committed.Speaker = 92;
                committed.MuteMic = true;
                draft.MergeInto(committed);
                Check(committed.Left == 16 && committed.Rumble == 35 && committed.Speaker == 92 && committed.MuteMic && !draft.IsDirty,
                    "draft field-level merge preserves concurrent C-tier volume/rumble/mic changes");

                // Bilingual i18n (zh-CN / en-US / System) coverage
                var prevLang = L.Current;
                try
                {
                    L.Set(AppLanguage.ZhCn);
                    Check(!L.IsEnglish && L.T("中", "EN") == "中" && L.ProfileName("默认") == "默认", "L10n ZhCn mode");
                    Check(Profile.Targets[0] == "不输出" && Profile.Sources[0] == "□ 方块" && KeyboardOutput.Label(1) == "左键", "Chinese core labels");
                    Check(new Profile { Mode = OutputMode.Direct }.ModeName == "直连" && new Profile().DefaultTitle == "全局默认", "Chinese profile titles");

                    L.Set(AppLanguage.EnUs);
                    Check(L.IsEnglish && L.T("中", "EN") == "EN" && L.ProfileName("默认") == "Default" && L.ProfileName("Elden Ring") == "Elden Ring", "L10n EnUs mode");
                    Check(Profile.Targets[0] == "None" && Profile.Sources[0] == "□ Square" && KeyboardOutput.Label(1) == "LMB" && KeyboardOutput.Label(0) == "Unbound", "English core labels");
                    Check(RadialTriggers.Labels.Length == Enum.GetValues<RadialTrigger>().Length && RadialTriggers.Labels[^1].Contains("Mute"), "English radial trigger labels");
                    Check(new Profile { Mode = OutputMode.Direct }.ModeName == "Direct" && new Profile().DefaultTitle == "Global Default", "English profile titles");
                }
                finally
                {
                    L.Set(prevLang);
                }

                // Phase 1: Hardware Precision Telemetry (3MHz SensorTimestamp, Roll/Accel, Circularity, 256-step triggers, Packet loss, Button chatter)
                {
                    var rawTel = new byte[64];
                    rawTel[0] = 1; rawTel[1] = 128; rawTel[2] = 128; rawTel[3] = 128; rawTel[4] = 128; rawTel[8] = 8; rawTel[33] = rawTel[37] = 128;
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(rawTel.AsSpan(20), -321); // Roll
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(rawTel.AsSpan(22), 1100); // AccelX
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(rawTel.AsSpan(24), -2200); // AccelY
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(rawTel.AsSpan(26), 8192); // AccelZ
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rawTel.AsSpan(28), 3_000_000u); // 1.0s @ 3MHz
                    Check(Frame.Parse(rawTel, out var tf) && tf.SensorTimestamp == 3_000_000u && tf.Roll == -321 &&
                          tf.AccelX == 1100 && tf.AccelY == -2200 && tf.AccelZ == 8192,
                          "Frame.Parse extracts 3MHz SensorTimestamp, Roll, and AccelX/Y/Z");

                    var col = new TelemetryCollector();
                    var snap = new TelemetrySnapshot();
                    const double fakeFreq = 1_000_000.0; // 1 tick = 1 us
                    long qpc = 10_000;
                    uint ts = 30_000;
                    // Simulate 128-point full unit-circle sweep + 2 dropped frames (nominal 1000us = 3000 ticks @ 3MHz)
                    for (int k = 0; k < 128; k++)
                    {
                        double ang = (k + 0.5) * (Math.PI * 2.0 / 128.0);
                        byte lx = (byte)Math.Clamp(Math.Round(127.5 + Math.Cos(ang) * 127.5), 0, 255);
                        byte ly = (byte)Math.Clamp(Math.Round(127.5 + Math.Sin(ang) * 127.5), 0, 255);
                        int step = (k == 40 || k == 80) ? 2 : 1; // 2 dropped frames
                        qpc += 1000 * step;
                        ts += (uint)(3000 * step);
                        var rf = new Frame(lx, ly, 128, 128, (byte)(k * 2 % 256), (byte)(k * 2 % 256), 0,
                            (short)(k % 5), (short)(-(k % 5)), 80, false, true, false,
                            SensorTimestamp: ts, Roll: (short)(k % 3), AccelX: 100, AccelY: -100, AccelZ: 8192);
                        col.Record(rf, qpc, pipelineUs: 42.0, tickFrequency: fakeFreq);
                    }
                    // Simulate stick recenter with ~6% drift and a 9ms button chatter pulse on Cross (bit 1)
                    qpc += 1000; ts += 3000;
                    col.Record(new Frame(136, 128, 128, 128, 0, 0, 1 << 1, 0, 0, 80, false, true, false, SensorTimestamp: ts), qpc, 38.0, fakeFreq);
                    qpc += 9000; ts += 27000; // 9 ms pulse -> chatter (<15 ms)
                    col.Record(new Frame(136, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false, SensorTimestamp: ts), qpc, 38.0, fakeFreq);

                    col.CopyTo(snap);
                    Check(snap.HasFrame && snap.LeftCoverageSectors >= 60 && snap.LeftCircularityErrorPct < 3.5,
                          $"Telemetry circularity envelope covered={snap.LeftCoverageSectors} err={snap.LeftCircularityErrorPct:F2}%");
                    Check(snap.LeftScatterCount == 1 && snap.RecLeftDeadzone >= 8 && snap.RecLeftDeadzone <= 12,
                          $"Telemetry recenter drift recommends deadzone={snap.RecLeftDeadzone}%");
                    Check(snap.LtUniqueSteps >= 70 && snap.MeasuredHz is >= 850 and <= 1050,
                          $"Telemetry trigger steps={snap.LtUniqueSteps} measuredHz={snap.MeasuredHz}");
                    Check(snap.HasSensorClock && snap.DroppedFrames >= 2 && snap.PacketLossPct > 0.5,
                          $"Telemetry 3MHz packet loss dropped={snap.DroppedFrames} pct={snap.PacketLossPct:F2}%");
                    Check(snap.ChatterCount == 1 && (snap.ChatterMask & (1 << 1)) != 0 && snap.ShortestPulseMs is >= 8.5 and <= 9.5,
                          $"Telemetry button chatter detected minPulse={snap.ShortestPulseMs:F1}ms");
                    Check(snap.HasPipelineTiming && snap.PipelineAvgUs is >= 35.0 and <= 45.0,
                          $"Telemetry pipeline timing avg={snap.PipelineAvgUs:F1}us");
                    col.Reset();
                    col.CopyTo(snap);
                    Check(!snap.HasFrame && snap.TotalSamples == 0 && snap.ChatterCount == 0 && snap.LeftCoverageSectors == 0,
                          "Telemetry reset clears all buffers cleanly");
                }

                // Phase 2: Outer deadzone, Rapid Trigger, Turbo rapid-fire, Hybrid Keyboard/Mouse keys in virtual mode, and legacy JSON backward compatibility
                {
                    // Legacy JSON without new Phase 2 fields deserializes cleanly with safe defaults
                    var legacyJson = System.Text.Json.JsonSerializer.Serialize(new { Mode = OutputMode.XInput, Left = 10 });
                    var migrated = Profile.FromSingleJson(legacyJson);
                    Check(migrated.LeftOuter == 100 && migrated.RightOuter == 100 && !migrated.RapidTrigger &&
                          migrated.TurboMask == 0 && migrated.TurboHz == 12 && !migrated.HasHybridKeys,
                          "Legacy profile JSON migrates cleanly with Phase 2 defaults");

                    // Outer deadzone saturates early at 80% travel
                    double outAt80 = Mapper.Response(0.80, dead: 10, curve: 100, outer: 80);
                    double outAt45 = Mapper.Response(0.45, dead: 10, curve: 100, outer: 80);
                    Check(Math.Abs(outAt80 - 1.0) < 0.001 && Math.Abs(outAt45 - 0.5) < 0.001,
                          $"Outer deadzone saturates at 80% (at80={outAt80:F2}, at45={outAt45:F2})");

                    // Rapid Trigger fires on downstroke and resets immediately on slight release without returning to 0
                    var rtProf = new Profile { Mode = OutputMode.XInput, Trigger = 10, RapidTrigger = true };
                    var rtMap = new Mapper();
                    var rt1 = rtMap.Apply(new Frame(128, 128, 128, 128, 40, 0, 1 << 14, 0, 0, 80, false, true, false), rtProf, 0.004);
                    var rt2 = rtMap.Apply(new Frame(128, 128, 128, 128, 200, 0, 1 << 14, 0, 0, 80, false, true, false), rtProf, 0.004);
                    var rt3 = rtMap.Apply(new Frame(128, 128, 128, 128, 160, 0, 1 << 14, 0, 0, 80, false, true, false), rtProf, 0.004); // released 40 > 25 sens
                    var rt4 = rtMap.Apply(new Frame(128, 128, 128, 128, 195, 0, 1 << 14, 0, 0, 80, false, true, false), rtProf, 0.004); // re-pressed 35 > 25 sens
                    Check(rt1.LT == 255 && rt2.LT == 255 && rt3.LT == 0 && rt4.LT == 255,
                          $"Rapid Trigger fires/resets/refires mid-travel ({rt1.LT},{rt2.LT},{rt3.LT},{rt4.LT})");

                    // Turbo 10 Hz oscillates ON (0..50ms), OFF (50..100ms), ON (100..150ms) and resets cleanly on release
                    var tbProf = new Profile { Mode = OutputMode.XInput, TurboMask = 1 << 1, TurboHz = 10 };
                    var tbMap = new Mapper();
                    var fCross = new Frame(128, 128, 128, 128, 0, 0, 1 << 1, 0, 0, 80, false, true, false);
                    var fNone = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false);
                    bool t0 = (tbMap.Apply(fCross, tbProf, 0.030).Buttons & 4096) != 0; // clock 0 -> 0.030 (ON)
                    bool t1 = (tbMap.Apply(fCross, tbProf, 0.030).Buttons & 4096) != 0; // clock 0.030 -> 0.060 (ON)
                    bool t2 = (tbMap.Apply(fCross, tbProf, 0.030).Buttons & 4096) != 0; // clock 0.060 -> 0.090 (OFF)
                    bool t3 = (tbMap.Apply(fCross, tbProf, 0.030).Buttons & 4096) != 0; // clock 0.090 -> 0.120 (OFF -> next ON)
                    bool t4 = (tbMap.Apply(fCross, tbProf, 0.010).Buttons & 4096) != 0; // clock 0.120 -> ON
                    tbMap.Apply(fNone, tbProf, 0.010);
                    bool tReset = (tbMap.Apply(fCross, tbProf, 0.010).Buttons & 4096) != 0; // immediate fire after release
                    Check(t0 && t1 && !t2 && !t3 && t4 && tReset, "Turbo 10Hz duty cycle and release reset");

                    // Hybrid key (Edge Left Paddle bit 21 -> F12 VK 123, Right Paddle bit 22 -> LMB VK 1) works in Xbox mode without emitting gamepad bits
                    var hyProf = new Profile { Mode = OutputMode.XInput };
                    hyProf.HybridKeys[21] = 123; // F12
                    hyProf.HybridKeys[22] = 1;   // LMB
                    var hyMap = new Mapper();
                    var sentKeys = new List<(int vk, bool down)>();
                    using var hyOut = new KeyboardOutput((vk, dn) => { sentKeys.Add((vk, dn)); return true; });
                    var fIdle = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false);
                    var fPad = new Frame(128, 128, 128, 128, 0, 0, (1 << 21) | (1 << 22), 0, 0, 80, false, true, false);
                    hyMap.Apply(fIdle, hyProf, 0.004);
                    hyOut.SubmitHybrid(hyMap.ActiveHybridBits, hyProf, true, out _); // arm on idle
                    var hyOutFrame = hyMap.Apply(fPad, hyProf, 0.004);
                    bool hyOk = hyOut.SubmitHybrid(hyMap.ActiveHybridBits, hyProf, true, out byte hyMouse);
                    hyMap.Apply(fIdle, hyProf, 0.004);
                    hyOut.SubmitHybrid(hyMap.ActiveHybridBits, hyProf, true, out byte hyMouseUp);
                    Check(hyOk && hyOutFrame.Buttons == 0 && hyMouse == 1 && hyMouseUp == 0 &&
                          sentKeys.Count == 2 && sentKeys[0] == (123, true) && sentKeys[1] == (123, false),
                          "Hybrid keyboard/mouse bindings fire cleanly in virtual gamepad mode");

                    // Draft session tracks and merges Phase 2 fields
                    var hyBase = new Profile { Mode = OutputMode.XInput };
                    var hyDraft = new ProfileDraftSession();
                    hyDraft.Bind(hyBase);
                    hyDraft.Working.HybridKeys[21] = 123;
                    hyDraft.Working.TurboMask |= 1 << 1;
                    hyDraft.Working.LeftOuter = 85;
                    hyDraft.Working.RapidTrigger = true;
                    Check(hyDraft.DirtyCount == 4, $"Draft tracks Phase 2 fields (dirty={hyDraft.DirtyCount})");
                    hyDraft.MergeInto(hyBase);
                    Check(hyBase.HybridKeys[21] == 123 && (hyBase.TurboMask & (1 << 1)) != 0 &&
                          hyBase.LeftOuter == 85 && hyBase.RapidTrigger && !hyDraft.IsDirty,
                          "Draft merges Phase 2 fields onto committed profile");
                }

                // Phase 3: Bluetooth Full-Feature Composite DualSense (M3a loopback guard + 47B passthrough, M3b 0x32 haptics DSP, M3c 512->480 resampler + NativeOpus 200B CBR + 0x36, M3d 0xD4 mic filter)
                {
                    // M3a: USBIP / ROOT\USB loopback guard rejects ALL ROOT\ virtual buses while allowing physical USB / Bluetooth buses
                    Check(Reports.IsVirtualBusId(@"ROOT\USB\0001") &&
                          Reports.IsVirtualBusId(@"ROOT\USB\0000") &&
                          Reports.IsVirtualBusId(@"ROOT\USBIP_WIN2\0000") &&
                          Reports.IsVirtualBusId(@"USBIP_WIN2\UDE\VID_054C&PID_0CE6") &&
                          Reports.IsVirtualBusId(@"ROOT\HIDMAESTRO\0000") &&
                          !Reports.IsVirtualBusId(@"USB\VID_054C&PID_0CE6\6&1A2B3C&0&0") &&
                          !Reports.IsVirtualBusId(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6"),
                          "M3a Reports.IsVirtualBusId blocks ROOT\\USB / USBIP virtual devices and allows physical USB/BT");

                    // M3a: 47-byte USB 0x02 passthrough -> 78-byte BT 0x31 with scaled rumble, preserved adaptive triggers/RGB, and valid CRC32(0xA2)
                    var usb47 = new byte[47];
                    usb47[0] = 0x0F; // rumble + triggers
                    usb47[2] = 200; usb47[3] = 100; // right/left motors
                    usb47[10] = 0x26; usb47[21] = 0x21; // adaptive trigger modes
                    usb47[44] = 0x11; usb47[45] = 0x22; usb47[46] = 0x33; // RGB lightbar
                    var pt31 = Reports.MakePassthrough(5, usb47, rumblePct: 50);
                    Check(pt31.Length == 78 && pt31[0] == 0x31 && pt31[1] == 0x50 && pt31[2] == 0x10 &&
                          pt31[5] == 100 && pt31[6] == 50 && pt31[13] == 0x26 && pt31[24] == 0x21 &&
                          pt31[47] == 0x11 && pt31[48] == 0x22 && pt31[49] == 0x33 &&
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pt31.AsSpan(74)) == Reports.Crc(0xa2, pt31.AsSpan(0, 74)),
                          "M3a 47-byte 0x02 -> 78-byte BT 0x31 passthrough preserves triggers/RGB and valid CRC32");

                    // M3b: Voice-coil init packet keeps classic rumble OFF (bits 0..1 = 0), sets audio flags + mic route + power reduction=0 + CRC32
                    var vcInit = Reports.MakeBtVoiceCoilInit(3, BtAudioRoute.Speaker, 80, micMuted: false);
                    Check(vcInit.Length == 78 && vcInit[0] == 0x31 && (vcInit[3] & 0x03) == 0 && (vcInit[3] & 0xF0) == 0xF0 &&
                          (vcInit[4] & 0xC3) == 0xC3 && vcInit[8] >= 0x3D && vcInit[9] == 0x40 && vcInit[10] == 0x39 && vcInit[12] == 0x00 &&
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(vcInit.AsSpan(74)) == Reports.Crc(0xa2, vcInit.AsSpan(0, 74)),
                          "M3b BT voice-coil init packet configures DSP audio/haptics/mic and CRC32");

                    // M3b: 48 kHz 512-frame stereo haptics -> Butterworth LPF + 16:1 decimation -> 32 stereo frames (64B) -> 0x32 padded to 547B
                    var pcm512 = new short[BluetoothPacer.TickInputFrames * 2];
                    for (int i = 0; i < BluetoothPacer.TickInputFrames; i++)
                    {
                        double wave = Math.Sin(2.0 * Math.PI * 180.0 * i / 48000.0);
                        pcm512[i * 2] = (short)(wave * 24000);
                        pcm512[i * 2 + 1] = (short)(-wave * 24000);
                    }
                    var hap64 = new byte[64];
                    BluetoothPacer.BiquadState lpfL = default, lpfR = default;
                    bool hapActive = BluetoothPacer.DownsampleHaptics512To32(pcm512, hap64, 1.0, ref lpfL, ref lpfR);
                    var pkt32 = new byte[BluetoothPacer.WindowsBtOutputPadLen];
                    int seqA = 7;
                    BluetoothPacer.BuildReport32(pkt32, ref seqA, hap64, duplexMic: false);
                    Check(hapActive && pkt32[0] == 0x32 && pkt32[2] == 0x91 && pkt32[4] == 0xFE && pkt32[9] == BluetoothPacer.DefaultHapticsBufferDepth &&
                          pkt32[11] == 0x92 && pkt32[12] == 0x40 &&
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pkt32.AsSpan(BluetoothPacer.Report32LogicalLen - 4, 4)) ==
                          Reports.Crc(0xa2, pkt32.AsSpan(0, BluetoothPacer.Report32LogicalLen - 4)),
                          "M3b 0x32 3kHz haptics LPF+decimation + 547B padded packet (0x91/depth/0x92) + CRC32");

                    // M3c: 512 -> 480 clock-ratio resampler + Native libopus (opus.dll) 160 kbps CBR 200-byte encoding + 0x36 packet
                    var pcm480 = new short[BluetoothPacer.OpusInputFrames * 2];
                    bool audActive = BluetoothPacer.Resample512To480(pcm512, pcm480, 0.85);
                    using var opus = new NativeOpusEncoder(160000, complexity: 5);
                    Check(audActive && opus.IsAvailable, $"M3c native opus.dll loaded ({opus.Version})");
                    var opus200 = new byte[200];
                    int encBytes = opus.Encode48kStereo10ms(pcm480, opus200);
                    var pkt36 = new byte[BluetoothPacer.WindowsBtOutputPadLen];
                    BluetoothPacer.BuildReport36(pkt36, ref seqA, hap64, opus200, headset: false, duplexMic: true);
                    Check(encBytes == 200 && pkt36[0] == 0x36 && pkt36[2] == 0x91 && pkt36[4] == 0xFF &&
                          pkt36[5] == BluetoothPacer.MinAudioBufferDepth && pkt36[9] == BluetoothPacer.MinAudioBufferDepth &&
                          pkt36[11] == 0x92 && pkt36[77] == 0x93 && pkt36[78] == 0xC8 &&
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pkt36.AsSpan(BluetoothPacer.Report36LogicalLen - 4, 4)) ==
                          Reports.Crc(0xa2, pkt36.AsSpan(0, BluetoothPacer.Report36LogicalLen - 4)),
                          $"M3c native libopus 160kbps CBR produced {encBytes}B frame + 0x36 duplex packet (0x91/depth/0x92/0x93) + CRC32");

                    // M3d: 0xD4 wireless mic Opus uplink packet (TOC at offset 3) stripped cleanly before Frame.Parse,
                    // while a normal BT 0x31 gamepad frame (even with LY == 0xD4!) passes untouched.
                    var micIn = new byte[78];
                    micIn[0] = 0x31; micIn[1] = 0x10; micIn[2] = 0x47; micIn[3] = BluetoothPacer.MicSubpacketTag; micIn[4] = 0xFF; micIn[5] = 0xFE;
                    Check(BluetoothPacer.TryExtractBtMicPacket(micIn, out var micSpan) && micSpan.Length == 71 && micSpan[0] == BluetoothPacer.MicSubpacketTag,
                          "M3d 0xD4 BT mic Opus uplink packet extracted cleanly at offset 3 before Frame.Parse");
                    var gpWithLyD4 = (byte[])bt.Clone();
                    gpWithLyD4[1] = 0x01; gpWithLyD4[3] = BluetoothPacer.MicSubpacketTag; gpWithLyD4[4] = 0x80; gpWithLyD4[5] = 0x80;
                    Check(!BluetoothPacer.TryExtractBtMicPacket(bt, out _) && !BluetoothPacer.TryExtractBtMicPacket(gpWithLyD4, out _),
                          "M3d normal BT 0x31 gamepad input packet (including LY==0xD4) not misclassified as mic");
                    using var opusDec = new NativeOpusDecoder();
                    Check(opusDec.IsAvailable, "M3d native libopus 48 kHz mono decoder initializes cleanly");
                    Check(BluetoothPacer.MapHostSpeakerDbToPct(0) == 100 && BluetoothPacer.MapHostSpeakerDbToPct(-100) == 0 &&
                          BluetoothPacer.MapHostSpeakerDbToPct(-12) is >= 45 and <= 55 &&
                          BluetoothPacer.MapHostMicDbToPct(0) == 0 && BluetoothPacer.MapHostMicDbToPct(24) == 50 && BluetoothPacer.MapHostMicDbToPct(48) == 100,
                          "M3d Windows UAC speaker (-100..0 dB) and microphone (0..+48 dB) host volume mapping");

                    // M3e: Lossless state coalescing + atomic 0x90 0x3F state multiplexing inside 0x33 and 0x36 (no dropped adaptive triggers!)
                    var merged47 = new byte[47];
                    var trigOnly = new byte[47];
                    trigOnly[0] = 0x0D; trigOnly[10] = 0x26; trigOnly[11] = 0xFF; trigOnly[21] = 0x21; trigOnly[22] = 0xAA;
                    var prepTrig = new byte[47];
                    Reports.PreparePassthroughBody47(prepTrig, trigOnly, rumblePct: 80, voiceCoilActive: true, preserveMic: true);
                    Check((prepTrig[0] & 0x03) == 0 && (prepTrig[0] & 0x0C) == 0x0C && (prepTrig[1] & 0x40) != 0 && prepTrig[36] == 0,
                          "M3e voice-coil passthrough preserves triggers, clears zero-motor classic rumble, and forces 100% trigger power");
                    var ledOnly = new byte[47];
                    ledOnly[1] = 0x04; ledOnly[44] = 0x10; ledOnly[45] = 0x20; ledOnly[46] = 0x30;
                    BluetoothPacer.MergeStateBody47(merged47, prepTrig);
                    BluetoothPacer.MergeStateBody47(merged47, ledOnly);
                    Check((merged47[0] & 0x0C) == 0x0C && merged47[10] == 0x26 && merged47[21] == 0x21 &&
                          (merged47[1] & 0x04) != 0 && merged47[44] == 0x10 && merged47[46] == 0x30,
                          "M3e MergeStateBody47 preserves both adaptive triggers and subsequent LED update in one tick");

                    var pkt33 = new byte[BluetoothPacer.WindowsBtOutputPadLen];
                    BluetoothPacer.BuildReport33WithState(pkt33, ref seqA, merged47, hap64, duplexMic: false);
                    Check(pkt33[0] == 0x33 && pkt33[11] == 0x90 && pkt33[12] == 0x3F && pkt33[13 + 10] == 0x26 && pkt33[76] == 0x92 && pkt33[77] == 0x40 &&
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pkt33.AsSpan(BluetoothPacer.Report33LogicalLen - 4, 4)) ==
                          Reports.Crc(0xa2, pkt33.AsSpan(0, BluetoothPacer.Report33LogicalLen - 4)),
                          "M3e Report 0x33 multiplexes 0x90 0x3F state + 0x92 0x40 haptics with valid CRC32");

                    var pkt36State = new byte[BluetoothPacer.WindowsBtOutputPadLen];
                    BluetoothPacer.BuildReport36(pkt36State, ref seqA, hap64, opus200, headset: false, duplexMic: false, state47: merged47);
                    Check(pkt36State[0] == 0x36 && pkt36State[11] == 0x90 && pkt36State[12] == 0x3F && pkt36State[13 + 10] == 0x26 &&
                          pkt36State[76] == 0x92 && pkt36State[77] == 0x40 && pkt36State[142] == 0x93 && pkt36State[143] == 0xC8 &&
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(pkt36State.AsSpan(BluetoothPacer.Report36LogicalLen - 4, 4)) ==
                          Reports.Crc(0xa2, pkt36State.AsSpan(0, BluetoothPacer.Report36LogicalLen - 4)),
                          "M3e Report 0x36 multiplexes 0x90 0x3F state + 0x92 haptics + 0x93 Opus with valid CRC32");

                    // Custom Gyro activation key (buttons + touchpad touch/click) & modes (Hold/Suppress/Toggle/Always) + DS5 native trigger passthrough
                    {
                        var gm = new Mapper();
                        var pHoldTouch = new Profile { Mode = OutputMode.XInput, Gyro = 3, GyroMode = GyroTriggerMode.Hold, GyroKey = Profile.GyroKeyTouchLeft, Gain = 150, Smooth = 0 };
                        var fIdle = new Frame(128, 128, 128, 128, 0, 0, 0, 400, -400, 80, false, true, false);
                        var fLeftTouch = fIdle with { TouchX = 320, TouchY = 400, Finger = 1 };
                        var fRightTouch = fIdle with { TouchX = 1500, TouchY = 400, Finger = 1 };
                        Check(gm.Apply(fIdle, pHoldTouch, 0.01).DX == 0 && gm.Apply(fRightTouch, pHoldTouch, 0.01).DX == 0 &&
                              gm.Apply(fLeftTouch, pHoldTouch, 0.01).DX != 0,
                              "Gyro Hold mode activates exclusively on Touchpad Left touch");

                        var pSup = pHoldTouch with { GyroMode = GyroTriggerMode.Suppress, GyroKey = 17 }; // Touchpad Click suppresses gyro
                        Check(gm.Apply(fIdle, pSup, 0.01).DX != 0 && gm.Apply(fIdle with { Bits = 1 << 17 }, pSup, 0.01).DX == 0,
                              "Gyro Suppress mode pauses while Touchpad Click is held");

                        var gmTog = new Mapper();
                        var pTog = pHoldTouch with { GyroMode = GyroTriggerMode.Toggle, GyroKey = 11 }; // R1 toggles gyro
                        Check(gmTog.Apply(fIdle, pTog, 0.01).DX == 0 &&
                              gmTog.Apply(fIdle with { Bits = 1 << 11 }, pTog, 0.01).DX != 0 &&
                              gmTog.Apply(fIdle, pTog, 0.01).DX != 0 &&
                              gmTog.Apply(fIdle with { Bits = 1 << 11 }, pTog, 0.01).DX == 0,
                              "Gyro Toggle mode latches on rising edge of custom key (R1)");

                        var trigPair = new TriggerPair(true, new TriggerSetting(TriggerStyle.Constant, 10, 80), new TriggerSetting(TriggerStyle.Constant, 10, 80));
                        var ds5Native = new Profile { Mode = OutputMode.DS5, TriggerEffects = trigPair, OverrideNativeTriggers = false }.Effective(true, false, trigPair);
                        var ds5Over = new Profile { Mode = OutputMode.DS5, TriggerEffects = trigPair, OverrideNativeTriggers = true }.Effective(true, false, trigPair);
                        var xboxManual = new Profile { Mode = OutputMode.XInput, TriggerEffects = trigPair }.Effective(true, false, trigPair);
                        Check(ds5Native.Adaptive == null && ds5Over.Adaptive != null && xboxManual.Adaptive != null,
                              "DS5 defaults to native game trigger passthrough unless OverrideNativeTriggers is enabled");

                        // Per-transport USB vs Bluetooth OutputMode persistence + atomic Effective.ForTransport resolution
                        var split = new Profile { Mode = OutputMode.Direct, BluetoothMode = OutputMode.DS5, TriggerEffects = trigPair };
                        Check(split.ModeFor(false) == OutputMode.Direct && split.ModeFor(true) == OutputMode.DS5,
                              "ModeFor resolves independent USB Direct and Bluetooth DS5 slots");
                        string splitJson = split.ToSingleJson();
                        var splitRt = Profile.FromSingleJson(splitJson);
                        Check(splitRt.Mode == OutputMode.Direct && splitRt.BluetoothMode == OutputMode.DS5 && splitRt.ContentEquals(split),
                              "BluetoothMode round-trips cleanly through single-profile JSON");
                        string defaultJson = new Profile { Mode = OutputMode.Direct }.ToSingleJson();
                        Check(!defaultJson.Contains("BluetoothMode", StringComparison.Ordinal),
                              "Unset BluetoothMode is omitted from JSON for backward compatibility");

                        var effSplit = split.Effective(manage: true, paused: false, adaptive: trigPair);
                        var usbResolved = effSplit.ForTransport(false);
                        var btResolved = effSplit.ForTransport(true);
                        Check(usbResolved.Mode == OutputMode.Direct && !usbResolved.Managed &&
                              btResolved.Mode == OutputMode.DS5 && btResolved.Managed && btResolved.Adaptive == null,
                              "Effective.ForTransport atomically restores Managed & native-trigger rules on BT while keeping USB Direct unmanaged");
                        var btXbox = new Profile { Mode = OutputMode.Direct, BluetoothMode = OutputMode.XInput, TriggerEffects = trigPair }
                            .Effective(manage: true, paused: false, adaptive: trigPair).ForTransport(true);
                        Check(btXbox.Mode == OutputMode.XInput && btXbox.Managed && btXbox.Adaptive != null,
                              "Effective.ForTransport enables manual triggers & HidHide when BT slot is XInput");
                        var pausedSplit = split.Effective(manage: true, paused: true, adaptive: trigPair).ForTransport(true);
                        Check(pausedSplit.Mode == OutputMode.Direct && !pausedSplit.Managed,
                              "Paused profile stays Direct & unmanaged on Bluetooth transport");

                        var invalidBt = new Profile { BluetoothMode = (OutputMode)99 };
                        bool rejectedBt = false;
                        try { invalidBt.Validate(); } catch (InvalidDataException) { rejectedBt = true; }
                        Check(rejectedBt, "Profile.Validate rejects undefined BluetoothMode");

                        var bindSettings = new Settings { Profiles = [new Profile { Mode = OutputMode.Direct, BluetoothMode = OutputMode.DS5 }] };
                        int boundIdx = bindSettings.Bind(@"C:\Games\Test.exe");
                        Check(bindSettings.Profiles[boundIdx].Mode == OutputMode.XInput && bindSettings.Profiles[boundIdx].BluetoothMode == null,
                              "Settings.Bind clears BluetoothMode on newly bound game profiles");

                        var draftSession = new ProfileDraftSession();
                        var committedP = new Profile { Mode = OutputMode.Direct };
                        draftSession.Bind(committedP);
                        committedP.SetModeFor(true, OutputMode.DS5);
                        draftSession.SyncLiveFieldsFrom(committedP);
                        Check(draftSession.Working.BluetoothMode == OutputMode.DS5 && !draftSession.IsDirty,
                              "ProfileDraftSession.SyncLiveFieldsFrom syncs BluetoothMode without marking draft dirty");

                        // AudioGuard hardware VID/PID matching & DevNode extraction (independent of user-renamed speaker names)
                        Check(AudioGuard.IsDualSenseHardwareId(AudioGuard.ExtractDevNodeId(@"{1}.USB\VID_054C&PID_0CE6&MI_00\7&123456&0&0000")) &&
                              AudioGuard.IsDualSenseHardwareId(AudioGuard.ExtractDevNodeId(@"{1}.USB\VID_054C&PID_0DF2&MI_00\7&abcdef&0&0000")) &&
                              !AudioGuard.IsDualSenseHardwareId(AudioGuard.ExtractDevNodeId(@"{1}.USB\VID_045E&PID_028E\1234")),
                              "AudioGuard identifies DualSense & Edge audio endpoints by Sony VID/PID regardless of friendly name");

                        // Stage 3: Wired USB 0x02 passthrough preparation, flag filtering & coalescing
                        var trigBody = new byte[47];
                        trigBody[0] = 0x0F; // rumble R/L + R2/L2 adaptive triggers
                        trigBody[1] = 0x15; // mic LED + lightbar RGB + player LEDs
                        trigBody[2] = 200; trigBody[3] = 100;
                        trigBody[8] = 1; // game mute LED
                        trigBody[10] = 0x02; trigBody[11] = 0x30; trigBody[12] = 0xFF; // R2 weapon trigger
                        trigBody[21] = 0x06; trigBody[22] = 0x20; trigBody[23] = 0xAA; // L2 vibration trigger
                        trigBody[43] = 0x04; // player LED
                        trigBody[44] = 0x10; trigBody[45] = 0x80; trigBody[46] = 0xFF; // RGB lightbar

                        Span<byte> usbOut = stackalloc byte[47];
                        Check(Reports.TryPrepareUsbPassthroughBody47(usbOut, trigBody, rumblePct: 50,
                                  overrideTriggers: false, overrideLight: false, suppressGameRumble: false, suppressGameMicLed: true) &&
                              usbOut[0] == 0x0F && usbOut[2] == 100 && usbOut[3] == 50 &&
                              usbOut[10] == 0x02 && usbOut[21] == 0x06 &&
                              usbOut[1] == 0x14 && usbOut[43] == 0x04 && usbOut[44] == 0x10 && usbOut[46] == 0xFF,
                              "USB 0x02 passthrough scales rumble, preserves native triggers/RGB/player LEDs, and protects managed mute LED");

                        var pkt02 = Reports.MakeUsbState02(usbOut);
                        Check(pkt02.Length == 48 && pkt02[0] == 0x02 && pkt02[1] == 0x0F && pkt02[11] == 0x02 && pkt02[22] == 0x06,
                              "MakeUsbState02 wraps 47-byte passthrough body into valid 48-byte USB report 0x02");

                        Check(Reports.TryPrepareUsbPassthroughBody47(usbOut, trigBody, rumblePct: 100,
                                  overrideTriggers: true, overrideLight: true, suppressGameRumble: true, suppressGameMicLed: true) &&
                              usbOut[0] == 0x00 && usbOut[1] == 0x10 && usbOut[2] == 0 && usbOut[3] == 0 && usbOut[43] == 0x04,
                              "USB 0x02 passthrough cleanly strips overridden triggers/light/rumble/mic while keeping player LEDs");

                        var onlyTrig = new byte[47];
                        onlyTrig[0] = 0x0C; onlyTrig[10] = 0x02; onlyTrig[21] = 0x02;
                        Check(!Reports.TryPrepareUsbPassthroughBody47(usbOut, onlyTrig, 100, overrideTriggers: true),
                              "USB 0x02 passthrough skips empty report when all incoming flags are overridden");

                        var coalesced = new byte[47];
                        BluetoothPacer.MergeStateBody47(coalesced, onlyTrig);
                        var onlyRgb = new byte[47]; onlyRgb[1] = 0x04; onlyRgb[44] = 0xEE; onlyRgb[45] = 0x22; onlyRgb[46] = 0x11;
                        BluetoothPacer.MergeStateBody47(coalesced, onlyRgb);
                        Check(Reports.TryPrepareUsbPassthroughBody47(usbOut, coalesced, 100) &&
                              usbOut[0] == 0x0C && usbOut[10] == 0x02 && usbOut[1] == 0x04 && usbOut[44] == 0xEE,
                              "Coalesced USB 0x02 trigger + RGB frames retain both payloads losslessly");

                        // DS4_REPORT_EX 63-byte packing: 6-axis Gyro/Accel, 5.33us timestamp, and 2-finger scaled Touchpad
                        var ds5Usb = new byte[64];
                        ds5Usb[0] = 0x01;
                        BinaryPrimitives.WriteInt16LittleEndian(ds5Usb.AsSpan(16, 2), -1234); // Pitch (GyroX)
                        BinaryPrimitives.WriteInt16LittleEndian(ds5Usb.AsSpan(18, 2), 2345);  // Yaw   (GyroY)
                        BinaryPrimitives.WriteInt16LittleEndian(ds5Usb.AsSpan(20, 2), -345);  // Roll  (GyroZ)
                        BinaryPrimitives.WriteInt16LittleEndian(ds5Usb.AsSpan(22, 2), 120);   // AccelX
                        BinaryPrimitives.WriteInt16LittleEndian(ds5Usb.AsSpan(24, 2), -240);  // AccelY
                        BinaryPrimitives.WriteInt16LittleEndian(ds5Usb.AsSpan(26, 2), 8192);  // AccelZ
                        BinaryPrimitives.WriteUInt32LittleEndian(ds5Usb.AsSpan(28, 4), 0x0001_2340u); // SensorTimestamp -> 0x1234
                        // Finger 1 active: id=7, x=1919, y=1079 -> DS4 x=1919, y=942
                        ds5Usb[33] = 7;
                        ds5Usb[34] = (byte)(1919 & 0xFF);
                        ds5Usb[35] = (byte)(((1919 >> 8) & 0x0F) | ((1079 & 0x0F) << 4));
                        ds5Usb[36] = (byte)(1079 >> 4);
                        // Finger 2 inactive: bit7=1, id=9
                        ds5Usb[37] = 0x89;
                        ds5Usb[41] = 42; // touch packet counter
                        ds5Usb[53] = 0x18; // charging, level 8
                        var ds4Ex = new byte[63];
                        SonyReport.PackDs4Ex(ds4Ex, new Output(0, 128, 255, 0, 0, 0, 0), ds5Usb, counter: 15, touch: true);
                        int ds4X1 = ds4Ex[35] | ((ds4Ex[36] & 0x0F) << 8);
                        int ds4Y1 = (ds4Ex[36] >> 4) | (ds4Ex[37] << 4);
                        Check(ds4Ex[6] == ((15 << 2) | 2) &&
                              ds4Ex[7] == 128 && ds4Ex[8] == 255 &&
                              BinaryPrimitives.ReadUInt16LittleEndian(ds4Ex.AsSpan(9, 2)) == 0x1234 &&
                              BinaryPrimitives.ReadInt16LittleEndian(ds4Ex.AsSpan(12, 2)) == -1234 &&
                              BinaryPrimitives.ReadInt16LittleEndian(ds4Ex.AsSpan(14, 2)) == 2345 &&
                              BinaryPrimitives.ReadInt16LittleEndian(ds4Ex.AsSpan(16, 2)) == -345 &&
                              BinaryPrimitives.ReadInt16LittleEndian(ds4Ex.AsSpan(22, 2)) == 8192 &&
                              ds4Ex[29] == 0x18 && ds4Ex[32] == 1 && ds4Ex[33] == 42 &&
                              ds4Ex[34] == 7 && ds4X1 == 1919 && ds4Y1 == 942 &&
                              ds4Ex[38] == 0x89 && ds4Ex[43] == 0x80 && ds4Ex[52] == 0x80,
                              $"DS4_REPORT_EX packs gyro/accel/timestamp/2-finger scaled touchpad (x={ds4X1}, y={ds4Y1})");

                        // Phase 1+2 performance primitives: zero-alloc Reports.WriteTo / WriteUsbState02 / WriteBtState31
                        var refProf = new Profile { Rumble = 80, Light = 2, Resistance = 2 };
                        var refUsb = Reports.Make(false, 5, refProf, 0x7050, light: true, triggers: true, vibration: true, micLed: true, micMuted: true);
                        var spanUsb = new byte[48];
                        int spanUsbLen = Reports.WriteTo(spanUsb, false, 5, refProf, 0x7050, light: true, triggers: true, vibration: true, micLed: true, micMuted: true);
                        Check(spanUsbLen == 48 && spanUsb.SequenceEqual(refUsb), "Reports.WriteTo USB matches Reports.Make byte-for-byte");

                        var refBt = Reports.Make(true, 7, refProf, 0x4030, light: true, triggers: true, vibration: true);
                        var spanBt = new byte[78];
                        int spanBtLen = Reports.WriteTo(spanBt, true, 7, refProf, 0x4030, light: true, triggers: true, vibration: true);
                        Check(spanBtLen == 78 && spanBt.SequenceEqual(refBt), "Reports.WriteTo BT matches Reports.Make byte-for-byte with CRC");

                        var state02Ref = Reports.MakeUsbState02(onlyRgb);
                        var state02Buf = new byte[48];
                        Check(Reports.WriteUsbState02(state02Buf, onlyRgb) == 48 && state02Buf.SequenceEqual(state02Ref),
                              "Reports.WriteUsbState02 matches MakeUsbState02 byte-for-byte");

                        var state31Ref = Reports.MakeBtState31(9, onlyRgb);
                        var state31Buf = new byte[78];
                        Check(Reports.WriteBtState31(state31Buf, 9, onlyRgb) == 78 && state31Buf.SequenceEqual(state31Ref),
                              "Reports.WriteBtState31 matches MakeBtState31 byte-for-byte");

                        // GetRawInputBuffer x64 aligned binary walker (2 packets back-to-back with padding alignment)
                        int hdr = IntPtr.Size == 8 ? 24 : 16;
                        int block1Size = hdr + 8 + 64; // 96 on x64 (already 8-byte aligned)
                        int block2Size = hdr + 8 + 10; // 42 on x64 -> next aligned offset = 48
                        int block1Stride = (block1Size + IntPtr.Size - 1) & ~(IntPtr.Size - 1);
                        int block2Stride = (block2Size + IntPtr.Size - 1) & ~(IntPtr.Size - 1);
                        var rawBatchBuf = new byte[block1Stride + block2Stride];
                        // Packet 1: USB 64-byte DualSense report (LX=200)
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(0, 4), 2u); // RIM_TYPEHID
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(4, 4), (uint)block1Size);
                        if (IntPtr.Size == 8) BinaryPrimitives.WriteInt64LittleEndian(rawBatchBuf.AsSpan(8, 8), 0x1111);
                        else BinaryPrimitives.WriteInt32LittleEndian(rawBatchBuf.AsSpan(8, 4), 0x1111);
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(hdr, 4), 64u);
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(hdr + 4, 4), 1u);
                        rawBatchBuf[hdr + 8] = 0x01;
                        rawBatchBuf[hdr + 8 + 1] = 200;
                        rawBatchBuf[hdr + 8 + 2] = 128;
                        rawBatchBuf[hdr + 8 + 3] = 128;
                        rawBatchBuf[hdr + 8 + 4] = 128;
                        rawBatchBuf[hdr + 8 + 8] = 8;
                        // Packet 2: 10-byte BT brief DualSense report (LX=42)
                        int off2 = block1Stride;
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(off2, 4), 2u);
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(off2 + 4, 4), (uint)block2Size);
                        if (IntPtr.Size == 8) BinaryPrimitives.WriteInt64LittleEndian(rawBatchBuf.AsSpan(off2 + 8, 8), 0x2222);
                        else BinaryPrimitives.WriteInt32LittleEndian(rawBatchBuf.AsSpan(off2 + 8, 4), 0x2222);
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(off2 + hdr, 4), 10u);
                        BinaryPrimitives.WriteUInt32LittleEndian(rawBatchBuf.AsSpan(off2 + hdr + 4, 4), 1u);
                        rawBatchBuf[off2 + hdr + 8] = 0x01;
                        rawBatchBuf[off2 + hdr + 8 + 1] = 42;
                        rawBatchBuf[off2 + hdr + 8 + 2] = 128;
                        rawBatchBuf[off2 + hdr + 8 + 3] = 128;
                        rawBatchBuf[off2 + hdr + 8 + 4] = 128;
                        rawBatchBuf[off2 + hdr + 8 + 5] = 8;
                        var parsedRawBatch = new List<GameBarInput.RawFrame>();
                        int parsedCount = GameBarInput.ExtractBufferedRawInput(
                            rawBatchBuf, 2,
                            dev => dev == 0x1111 ? "usb-path" : dev == 0x2222 ? "bt-path" : null,
                            parsedRawBatch, hdr);
                        Check(parsedCount == 2 && parsedRawBatch.Count == 2 &&
                              parsedRawBatch[0].DevicePath == "usb-path" && parsedRawBatch[0].Frame.LX == 200 &&
                              parsedRawBatch[1].DevicePath == "bt-path" && parsedRawBatch[1].Frame.LX == 42,
                              "GetRawInputBuffer aligned multi-packet walker extracts both USB and BT frames");

                        // RadialDetector.IsHolding & MuteTapDetector.IsHolding adaptive fast-path triggers
                        var rdHold = new RadialDetector();
                        var mtHold = new MuteTapDetector();
                        var neutralF = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 100, false, true, false);
                        var muteF = neutralF with { Bits = 1 << 18 };
                        mtHold.Update(neutralF, RadialTrigger.MuteHold, true, 100);
                        Check(!rdHold.IsHolding && !mtHold.IsHolding, "detectors idle before mute press");
                        rdHold.Update(muteF, RadialTrigger.MuteHold, 200);
                        mtHold.Update(muteF, RadialTrigger.MuteHold, true, 200);
                        Check(rdHold.IsHolding && mtHold.IsHolding, "detectors flag IsHolding immediately on Mute press for 0ms fast-path");
                        rdHold.Update(neutralF, RadialTrigger.MuteHold, 300);
                        bool tapFired = mtHold.Update(neutralF, RadialTrigger.MuteHold, true, 300);
                        Check(tapFired && !rdHold.IsHolding && !mtHold.IsHolding, "detectors return to idle immediately on release");
                    }
                    {
                        var guard = new UiExceptionGuard(maxInWindow: 3, windowMs: 1000, logCooldownMs: 500);
                        var nonFatal = new UnauthorizedAccessException("OpacityTransition conflict");
                        Check(guard.TryAbsorb(nonFatal, 1000, out bool log1, out int c1) && log1 && c1 == 1, "UiExceptionGuard absorbs first non-fatal UI exception and logs");
                        Check(guard.TryAbsorb(nonFatal, 1200, out bool log2, out int c2) && !log2 && c2 == 2, "UiExceptionGuard deduplicates rapid identical UI error logs");
                        Check(guard.TryAbsorb(new InvalidOperationException("detached"), 1300, out bool log3, out int c3) && log3 && c3 == 3, "UiExceptionGuard logs distinct non-fatal UI error");
                        Check(!guard.TryAbsorb(nonFatal, 1400, out bool log4, out int c4) && log4 && c4 == 4, "UiExceptionGuard breaks UI exception storm once window threshold exceeded");
                        Check(guard.TryAbsorb(nonFatal, 2600, out bool log5, out int c5) && log5 && c5 == 1, "UiExceptionGuard recovers cleanly after sliding window expires");
                        Check(!guard.TryAbsorb(new OutOfMemoryException(), 3000, out _, out _) &&
                              !guard.TryAbsorb(new InvalidOperationException("wrap", new BadImageFormatException()), 3000, out _, out _),
                              "UiExceptionGuard never absorbs fatal CLR exceptions");
                    }

                    // Lightweight Unified OOBE & One-Click Single-UAC Bluetooth Full Mode
                    {
                        // 1. OOBE state machine & veteran upgrade migration
                        Check(!OobePolicy.ResolveInitialCompleted(generalFileExists: false, profilesFileExists: false, jsonOobeCompleted: null),
                              "brand-new install starts with OobeCompleted = false");
                        Check(OobePolicy.ResolveInitialCompleted(generalFileExists: false, profilesFileExists: true, jsonOobeCompleted: null),
                              "existing profiles.json without general.json auto-graduates veteran users");
                        Check(OobePolicy.ResolveInitialCompleted(generalFileExists: true, profilesFileExists: false, jsonOobeCompleted: null),
                              "legacy general.json lacking OobeCompleted key auto-graduates veteran users");
                        Check(!OobePolicy.ResolveInitialCompleted(generalFileExists: true, profilesFileExists: true, jsonOobeCompleted: false),
                              "explicit OobeCompleted=false in general.json remains active until first connect or dismiss");
                        Check(OobePolicy.ResolveInitialCompleted(generalFileExists: true, profilesFileExists: true, jsonOobeCompleted: true),
                              "explicit OobeCompleted=true stays completed");

                        Check(OobePolicy.ShouldShow(oobeCompleted: false, connected: false, paused: false) &&
                              !OobePolicy.ShouldShow(oobeCompleted: true, connected: false, paused: false) &&
                              !OobePolicy.ShouldShow(oobeCompleted: false, connected: true, paused: false) &&
                              !OobePolicy.ShouldShow(oobeCompleted: false, connected: false, paused: true),
                              "OobePolicy.ShouldShow only activates for first-run disconnected unpaused state");

                        Check(OobePolicy.ShouldGraduate(oobeCompleted: false, connected: true) &&
                              !OobePolicy.ShouldGraduate(oobeCompleted: true, connected: true) &&
                              !OobePolicy.ShouldGraduate(oobeCompleted: false, connected: false),
                              "OobePolicy.ShouldGraduate fires once on first USB or Bluetooth connection");

                        // GeneralOptions legacy migration vs fresh serialization round-trip
                        var legacyGeneral = GeneralOptions.Parse("{\"Silent\":false,\"Bindings\":[{\"Modifiers\":3,\"Key\":123},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0}]}");
                        Check(legacyGeneral.OobeCompleted && !legacyGeneral.BtFullTipsShown,
                              "GeneralOptions.Parse treats legacy JSON without OobeCompleted as graduated");
                        var freshRoundTrip = GeneralOptions.Parse(System.Text.Json.JsonSerializer.Serialize(new GeneralOptions()));
                        Check(!freshRoundTrip.OobeCompleted && !freshRoundTrip.BtFullTipsShown,
                              "fresh GeneralOptions round-trip preserves OobeCompleted=false");
                        var doneRoundTrip = GeneralOptions.Parse(System.Text.Json.JsonSerializer.Serialize(new GeneralOptions { OobeCompleted = true, BtFullTipsShown = true }));
                        Check(doneRoundTrip.OobeCompleted && doneRoundTrip.BtFullTipsShown,
                              "completed GeneralOptions round-trip persists OobeCompleted & BtFullTipsShown");

                        // 2. Win32 Bluetooth struct x64 layout & strict DualSense/Edge hardware matcher
                        Check(System.Runtime.InteropServices.Marshal.SizeOf<BtEnvironmentProbe.BluetoothFindRadioParams>() == 4 &&
                              System.Runtime.InteropServices.Marshal.SizeOf<BtEnvironmentProbe.BluetoothDeviceSearchParams>() == 40 &&
                              System.Runtime.InteropServices.Marshal.SizeOf<BtEnvironmentProbe.BluetoothDeviceInfo>() == 560,
                              "Win32 BluetoothAPIs x64 P/Invoke struct sizes match SDK ABI (4 / 40 / 560)");

                        Check(BtDeviceMatcher.IsBluetoothAdapterDeviceId(@"USB\VID_0489&PID_E10A\8&27B05CFF&0&16") &&
                              BtDeviceMatcher.IsBluetoothAdapterDeviceId(@"BTH\MS_BTHBRB\9&2C654C2&0&1") &&
                              BtDeviceMatcher.IsBluetoothAdapterDeviceId(@"PCI\VEN_8086&DEV_2725\4&1A2B") &&
                              !BtDeviceMatcher.IsBluetoothAdapterDeviceId(@"BTHENUM\DEV_D42F4B267F64\A&26AF450F") &&
                              !BtDeviceMatcher.IsBluetoothAdapterDeviceId(@"BTHLEDEVICE\{00001812}\7&1") &&
                              !BtDeviceMatcher.IsBluetoothAdapterDeviceId(@"ROOT\USB\0001"),
                              "BtDeviceMatcher distinguishes real BT adapters from remote BTHENUM/BTHLE/ROOT nodes");

                        Check(BtDeviceMatcher.TryMatchDualSenseBthenumId(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\A&26AF450F&0&D42F4B267F64_C00000000", out bool dsEdge, out string dsMac) &&
                              !dsEdge && dsMac == "D42F4B267F64",
                              "BtDeviceMatcher matches DualSense BTHENUM HID VID 054C PID 0CE6 and extracts MAC");
                        Check(BtDeviceMatcher.TryMatchDualSenseBthenumId(@"BTHENUM\{00001200-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0DF2\A&1&0&AABBCCDDEEFF_C00000000", out bool dseEdge, out string dseMac) &&
                              dseEdge && dseMac == "AABBCCDDEEFF",
                              "BtDeviceMatcher matches DualSense Edge BTHENUM VID 054C PID 0DF2");
                        Check(!BtDeviceMatcher.TryMatchDualSenseBthenumId(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&09CC\A&1&0&112233445566_C00000000", out _, out _) &&
                              !BtDeviceMatcher.TryMatchDualSenseBthenumId(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&05C4\A&1&0&112233445566_C00000000", out _, out _) &&
                              !BtDeviceMatcher.TryMatchDualSenseBthenumId(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0D58\A&1&0&112233445566_C00000000", out _, out _) &&
                              !BtDeviceMatcher.TryMatchDualSenseBthenumId(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002045E_PID&02FD\A&1&0&112233445566_C00000000", out _, out _),
                              "BtDeviceMatcher strictly rejects DS4 (05C4/09CC), Sony audio, and non-Sony pads");

                        Check(BtDeviceMatcher.IsDualSenseBtName("DualSense Wireless Controller", out bool n1Edge) && !n1Edge &&
                              BtDeviceMatcher.IsDualSenseBtName("DualSense Edge Wireless Controller", out bool n2Edge) && n2Edge &&
                              !BtDeviceMatcher.IsDualSenseBtName("Wireless Controller", out _) &&
                              !BtDeviceMatcher.IsDualSenseBtName("DUALSHOCK 4 Wireless Controller", out _) &&
                              !BtDeviceMatcher.IsDualSenseBtName("WH-1000XM5", out _) &&
                              !BtDeviceMatcher.IsDualSenseBtName("PULSE 3D Wireless Headset", out _),
                              "BtDeviceMatcher name matching strictly accepts DualSense/Edge and rejects DS4 & Sony headphones");

                        // Environment classification across all 4 states + anti-spoofing cross-check
                        Check(BtDeviceMatcher.ClassifyEnvironment(false, false, [], []).Status == BtEnvStatus.NoAdapter &&
                              BtDeviceMatcher.ClassifyEnvironment(false, true, [], []).Status == BtEnvStatus.RadioOff,
                              "ClassifyEnvironment separates NoAdapter from RadioOff");

                        var nonDsPaired = new[]
                        {
                            new PairedBtEntry("112233445566", "Wireless Controller", Remembered: true, Authenticated: true, Connected: false),
                            new PairedBtEntry("665544332211", "WH-1000XM5", Remembered: true, Authenticated: true, Connected: false),
                            new PairedBtEntry("998877665544", "DualSense Renamed DS4", Remembered: true, Authenticated: true, Connected: false)
                        };
                        var nonDsBth = new[]
                        {
                            @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&09CC\A&1&0&112233445566_C00000000",
                            @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&09CC\A&1&0&998877665544_C00000000"
                        };
                        Check(BtDeviceMatcher.ClassifyEnvironment(true, true, nonDsPaired, nonDsBth).Status == BtEnvStatus.ReadyToPair,
                              "ClassifyEnvironment ignores DS4, Sony headphones, and renamed DS4 PIDs");

                        var dsPaired = new[]
                        {
                            new PairedBtEntry("D42F4B267F64", "Wireless Controller", Remembered: true, Authenticated: true, Connected: false)
                        };
                        var dsBth = new[]
                        {
                            @"BTHENUM\{00001200-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\A&26AF450F&0&D42F4B267F64_C00000000"
                        };
                        var envPaired = BtDeviceMatcher.ClassifyEnvironment(true, true, dsPaired, dsBth);
                        Check(envPaired.Status == BtEnvStatus.PairedDualSense && !envPaired.HasEdgePaired && envPaired.PairedCount == 1,
                              "ClassifyEnvironment detects paired DualSense by BTHENUM VID/PID even under generic name");

                        var dsePaired = new[]
                        {
                            new PairedBtEntry("AABBCCDDEEFF", "DualSense Edge Wireless Controller", Remembered: true, Authenticated: true, Connected: false)
                        };
                        var envEdge = BtDeviceMatcher.ClassifyEnvironment(true, true, dsePaired, []);
                        Check(envEdge.Status == BtEnvStatus.PairedDualSense && envEdge.HasEdgePaired && envEdge.PairedCount == 1,
                              "ClassifyEnvironment detects paired DualSense Edge by name");

                        var liveBt = BtEnvironmentProbe.Inspect();
                        Check(Enum.IsDefined(liveBt.Status), $"BtEnvironmentProbe.Inspect executes cleanly on host (status={liveBt.Status}, paired={liveBt.PairedCount})");

                        // 3. BtFullSetupPlanner full 8-case truth table (Desktop & Store x Elevated x USB/IP)
                        var p000 = BtFullSetupPlanner.Plan(isStoreBuild: false, isElevated: false, isUsbipInstalled: false);
                        var p001 = BtFullSetupPlanner.Plan(isStoreBuild: false, isElevated: false, isUsbipInstalled: true);
                        var p010 = BtFullSetupPlanner.Plan(isStoreBuild: false, isElevated: true, isUsbipInstalled: false);
                        var p011 = BtFullSetupPlanner.Plan(isStoreBuild: false, isElevated: true, isUsbipInstalled: true);
                        var p100 = BtFullSetupPlanner.Plan(isStoreBuild: true, isElevated: false, isUsbipInstalled: false);
                        var p101 = BtFullSetupPlanner.Plan(isStoreBuild: true, isElevated: false, isUsbipInstalled: true);
                        var p110 = BtFullSetupPlanner.Plan(isStoreBuild: true, isElevated: true, isUsbipInstalled: false);
                        var p111 = BtFullSetupPlanner.Plan(isStoreBuild: true, isElevated: true, isUsbipInstalled: true);

                        Check(p000 == new BtFullSetupPlan(BtFullSetupAction.SingleUacBootstrap, NeedsUsbipInstall: true, NeedsUac: true) &&
                              p001 == new BtFullSetupPlan(BtFullSetupAction.SingleUacBootstrap, NeedsUsbipInstall: false, NeedsUac: true) &&
                              p010 == new BtFullSetupPlan(BtFullSetupAction.InstallInPlace, NeedsUsbipInstall: true, NeedsUac: false) &&
                              p011 == new BtFullSetupPlan(BtFullSetupAction.Ready, NeedsUsbipInstall: false, NeedsUac: false) &&
                              p100 == new BtFullSetupPlan(BtFullSetupAction.StoreGuide, NeedsUsbipInstall: true, NeedsUac: false) &&
                              p101 == new BtFullSetupPlan(BtFullSetupAction.Ready, NeedsUsbipInstall: false, NeedsUac: false, NeedsAdminNote: true) &&
                              p110 == new BtFullSetupPlan(BtFullSetupAction.StoreGuide, NeedsUsbipInstall: true, NeedsUac: false) &&
                              p111 == new BtFullSetupPlan(BtFullSetupAction.Ready, NeedsUsbipInstall: false, NeedsUac: false, NeedsAdminNote: false),
                              "BtFullSetupPlanner resolves all 8 Desktop/Store x Admin x USB/IP combinations accurately");

                        // 4. Single-UAC --enable-bt-full CLI parser & validator
                        var ticket = Guid.NewGuid();
                        string sid = "S-1-5-21-123456789-987654321-111111111-1001";
                        string formatted = BtFullLaunchArgs.Format(ticket, 4242, sid, installUsbip: true, profileIndex: 2, rememberAdmin: true);
                        string[] mainTokens = formatted.Split(' ');
                        string[] cmdLineTokens = ["DualFusion.exe", .. mainTokens];
                        Check(BtFullLaunchArgs.TryParse(mainTokens, out var parsedMain, out _) &&
                              parsedMain == new BtFullLaunchArgs(ticket, 4242, sid, InstallUsbip: true, ProfileIndex: 2, RememberAdmin: true) &&
                              BtFullLaunchArgs.TryParse(cmdLineTokens, out var parsedCmd, out _) &&
                              parsedCmd == parsedMain,
                              "BtFullLaunchArgs round-trips both Main(args) and GetCommandLineArgs() formats");

                        string minimal = BtFullLaunchArgs.Format(ticket, 99, sid, installUsbip: false, profileIndex: 0, rememberAdmin: false);
                        Check(BtFullLaunchArgs.TryParse(minimal.Split(' '), out var parsedMin, out _) &&
                              !parsedMin.InstallUsbip && parsedMin.ProfileIndex == 0 && !parsedMin.RememberAdmin,
                              "BtFullLaunchArgs parses minimal elevation-only bootstrap cleanly");

                        Check(!BtFullLaunchArgs.TryParse([BtFullLaunchArgs.CommandFlag, "bad-guid", "10", sid], out _, out _) &&
                              !BtFullLaunchArgs.TryParse([BtFullLaunchArgs.CommandFlag, Guid.Empty.ToString("N"), "10", sid], out _, out _) &&
                              !BtFullLaunchArgs.TryParse([BtFullLaunchArgs.CommandFlag, ticket.ToString("N"), "0", sid], out _, out _) &&
                              !BtFullLaunchArgs.TryParse([BtFullLaunchArgs.CommandFlag, ticket.ToString("N"), "10", "not-a-sid"], out _, out _) &&
                              !BtFullLaunchArgs.TryParse([BtFullLaunchArgs.CommandFlag, ticket.ToString("N"), "10", sid + ";calc"], out _, out _) &&
                              !BtFullLaunchArgs.TryParse([BtFullLaunchArgs.CommandFlag, ticket.ToString("N"), "10", sid, "--profile-index", "-1"], out _, out _) &&
                              !BtFullLaunchArgs.TryParse([BtFullLaunchArgs.CommandFlag, ticket.ToString("N"), "10", sid, "--unknown"], out _, out _),
                              "BtFullLaunchArgs rejects malformed tickets, PIDs, SIDs, negative indexes, and unknown flags");
                    }
                }
            }
            if(mode=="--overclock-test"){
                int MeasureUsbHz(){
                    var dev=Reports.Find();
                    using var st=Reports.Open(dev);
                    var buf=new byte[dev.GetMaxInputReportLength()];
                    var sw=Stopwatch.StartNew();
                    int frames=0;
                    while(sw.ElapsedMilliseconds<1000){
                        int n=st.Read(buf,0,buf.Length);
                        if(Frame.Parse(buf.AsSpan(0,n),out var parsed) && !parsed.BT)frames++;
                    }
                    return (int)Math.Round(frames*1000.0/Math.Max(1,sw.ElapsedMilliseconds));
                }
                // Start from clean stock baseline
                string preRestore=Overclock.RestoreDefault();
                output.Add("PreRestore: "+preRestore);
                Thread.Sleep(600);
                var beforeHealth=Overclock.Inspect();
                int hzBefore=MeasureUsbHz();
                output.Add($"Baseline: rate={hzBefore}Hz HVCI={beforeHealth.MemoryIntegrityOn} FilterOn={beforeHealth.FilterEnabled} NoPatch={beforeHealth.DriverIsNoPatch}");
                Check(!beforeHealth.FilterEnabled && hzBefore is >=150 and <=400,$"stock baseline ~250Hz ({hzBefore}Hz)");

                string enableMsg=Overclock.Enable1000Hz();
                output.Add("Enable1000Hz: "+enableMsg);
                Thread.Sleep(600);
                var afterEnable=Overclock.Inspect();
                int hzOverclocked=MeasureUsbHz();
                var audioAfter=AudioGuard.Inspect();
                output.Add($"Overclocked: rate={hzOverclocked}Hz FilterOn={afterEnable.FilterEnabled} Interval={afterEnable.ConfiguredInterval} HVCI={afterEnable.MemoryIntegrityOn} Audio4ch={audioAfter.Quadraphonic}");
                Check(afterEnable.FilterEnabled && afterEnable.ConfiguredInterval==Overclock.TargetInterval1000Hz && hzOverclocked is >=850 and <=1200,
                    $"live 1000Hz USB overclock under HVCI={afterEnable.MemoryIntegrityOn} ({hzBefore}Hz -> {hzOverclocked}Hz)");
                Check(audioAfter.Found && audioAfter.Quadraphonic,"DualSense 4ch audio remains intact after 1000Hz overclock");

                string restoreMsg=Overclock.RestoreDefault();
                output.Add("RestoreDefault: "+restoreMsg);
                Thread.Sleep(600);
                var afterRestore=Overclock.Inspect();
                int hzRestored=MeasureUsbHz();
                output.Add($"Restored: rate={hzRestored}Hz FilterOn={afterRestore.FilterEnabled}");
                Check(!afterRestore.FilterEnabled && hzRestored is >=150 and <=400,$"clean rollback to stock 250Hz ({hzRestored}Hz)");
            }
            if(mode=="--gamebar-test"){
                // Interactive hardware regression. The operator opens and closes
                // the overlay. Do not read profiles or synthesize any button presses.
                using var engine=new Engine();
                int frames=0,losses=0;
                engine.ObserveInput=op=>{
                    if(op.Raw==null)Interlocked.Increment(ref losses);
                    else Interlocked.Increment(ref frames);
                };
                engine.Desired=new Profile{Xbox=true,Rumble=0};
                Check(SpinWait.SpinUntil(()=>engine.Current.Xbox,5000),"live game bar target connected");
                var timer=Stopwatch.StartNew();
                int begin=-1,end=-1;
                long started=0;
                bool viaRaw=false;
                string last="";
                while(timer.ElapsedMilliseconds<20000){
                    bool focus=Windows.Gaming.UI.GameBar.IsInputRedirected || Settings.IsOverlay(Native.Foreground());
                    engine.GameBarFocused=focus;
                    var state=engine.Current;
                    int count=Volatile.Read(ref frames);
                    string stage=$"redirected={focus} Xbox={state.Xbox} rawInput={state.OverlayInput}";
                    if(stage!=last){
                        output.Add($"{timer.ElapsedMilliseconds}ms {stage} frames={count}");
                        last=stage;
                        File.WriteAllLines(Path.Combine(AppContext.BaseDirectory,"test-results.txt"),output);
                    }
                    if(focus){
                        if(begin<0){begin=count;started=timer.ElapsedMilliseconds;}
                        viaRaw|=state.OverlayInput;
                    }else if(begin>=0){
                        end=count;
                        break;
                    }
                    Thread.Sleep(15);
                }
                long duration=timer.ElapsedMilliseconds-started;
                Check(begin>=0 && duration>=1000 && end-begin>duration/20,$"live Game Bar reports={end-begin} in {duration}ms fallback={viaRaw}");
                Check(SpinWait.SpinUntil(()=>engine.Current.Xbox && !engine.Current.OverlayInput &&
                    Volatile.Read(ref frames)>end+40,2000),"HID resumed after overlay");
                Check(Volatile.Read(ref losses)==0,"same XInput session throughout");
            }
            if(mode=="--device" || mode=="--loopback"){
                var d=Reports.Find();using var stream=Reports.Open(d);
                var raw=new byte[d.GetMaxInputReportLength()];
                var sw=Stopwatch.StartNew();int n=0,peak=0;
                do{
                    int len=stream.Read(raw,0,raw.Length);
                    if(Frame.Parse(raw.AsSpan(0,len),out f)){n++;peak=Math.Max(peak,f.Contacts);}
                }while(sw.ElapsedMilliseconds<1050);
                Check(n>0,$"HID PID={d.ProductID:X4} frames={n} peakContacts={peak} in {sw.ElapsedMilliseconds}ms length={raw.Length} full={f.Full} BT={f.BT} battery={f.Battery} axes={f.LX},{f.LY},{f.RX},{f.RY}");
                // Live PassiveHidReader read-only shared HID check + fast mic mute & direct LED round-trip timing
                {
                    var probe=Reports.ProbePhysical(d.DevicePath);
                    using var pReader=new PassiveHidReader();
                    var pBatch=new List<GameBarInput.RawFrame>(16);
                    bool pOpen=pReader.TryEnsure(probe.Path,probe.Bluetooth,Environment.TickCount64);
                    int pFrames=0;
                    var pSw=Stopwatch.StartNew();
                    while(pOpen && pSw.ElapsedMilliseconds<120)pFrames+=pReader.DrainFrames(12,pBatch);
                    Check(pOpen && pFrames>0,$"PassiveHidReader live frames={pFrames} in {pSw.ElapsedMilliseconds}ms");
                    var aSw=Stopwatch.StartNew();
                    var ah=AudioGuard.Inspect();
                    long inspectMs=aSw.ElapsedMilliseconds;
                    if(!probe.Bluetooth && ah.CaptureState==EndpointState.Unique && ah.MicMuteValid){
                        aSw.Restart();
                        var r1=AudioGuard.ToggleMicMuteFast();
                        long t1Audio=aSw.ElapsedMilliseconds;
                        aSw.Restart();
                        bool led1=r1.Ok && Reports.TryWriteMicLed(probe.Path,r1.Muted,false);
                        long t1Led=aSw.ElapsedMilliseconds;
                        aSw.Restart();
                        var r2=AudioGuard.ToggleMicMuteFast();
                        long t2Audio=aSw.ElapsedMilliseconds;
                        aSw.Restart();
                        bool led2=r2.Ok && Reports.TryWriteMicLed(probe.Path,r2.Muted,false);
                        long t2Led=aSw.ElapsedMilliseconds;
                        Check(r1.Ok && r2.Ok && r1.Muted!=ah.MicMuted && r2.Muted==ah.MicMuted && led1 && led2,
                            $"Fast mic+LED round-trip inspect={inspectMs}ms t1={t1Audio}+{t1Led}ms t2={t2Audio}+{t2Led}ms");
                    }
                }
                output.Add("Audio: "+AudioScope.Describe());
                int before=Native.Count();
                output.Add("Existing XInput devices: "+before);
                if(mode=="--loopback"){
                    using(var xbox=new Xbox()){
                        xbox.Submit(default);
                        Thread.Sleep(450);
                        int slot=xbox.Slot;
                        var available=SpinWait.SpinUntil(()=>Native.Count()==before+1,5500);
                        var sample=m.Apply(f,new Profile(),.001);
                        xbox.Submit(sample with {Buttons=0,LT=0,RT=0,LX=121,LY=-234,RX=345,RY=-456});
                        Thread.Sleep(40);
                        Native.XInputGetState(slot,out var echo);
                        Check(echo.LX==121 && echo.LY==-234 && echo.RX==345 && echo.RY==-456,$"XInput axis loopback {echo.LX},{echo.LY},{echo.RX},{echo.RY}");
                        xbox.Submit(default);
                        Thread.Sleep(40);
                        var rc=Native.XInputGetState(slot,out var state);
                        Check(available && rc==0 && state.Buttons==0 && state.RX==0,$"ViGEm neutral -> XInput slot {slot}, count={Native.Count()}, rc={rc}, buttons={state.Buttons}, RX={state.RX}");
                        uint motors=0x80004000;
                        try{
                            Check(Native.XInputSetState(slot,ref motors)==0 && SpinWait.SpinUntil(()=>xbox.Motors!=0,1000),"XInput feedback -> ViGEm callback (physical rumble disabled)");
                        }finally{motors=0;Native.XInputSetState(slot,ref motors);}
                    }
                    Check(SpinWait.SpinUntil(()=>Native.Count()==before,5500),"virtual unplug");
                    using var engine=new Engine();
                    Check(SpinWait.SpinUntil(()=>engine.Current.Released,3000),"engine native");
                    engine.Desired=new Profile{Xbox=true,Rumble=0};
                    Check(SpinWait.SpinUntil(()=>engine.Current.Xbox && Native.Count()==before+1,5500),"live DualSense -> engine -> XInput");
                    Thread.Sleep(550);
                    var snapshot=engine.Current;
                    output.Add("Expected "+snapshot.Mapped.ToString());
                    for(int i=0;i<4;i++)if(Native.XInputGetState(i,out var actual)==0)output.Add($"Slot {i} packet {actual.Packet}: {actual.LX},{actual.LY},{actual.RX},{actual.RY}, triggers {actual.LT}/{actual.RT}");
                    Check(Enumerable.Range(0,4).Any(i=>Native.XInputGetState(i,out var actual)==0 &&
                        actual.LX==snapshot.Mapped.LX && actual.RY==snapshot.Mapped.RY && actual.LT==snapshot.Mapped.LT &&
                        actual.RX==snapshot.Mapped.RX && actual.LY==snapshot.Mapped.LY && actual.RT==snapshot.Mapped.RT),"live axes & triggers match");
                    engine.Desired=new Profile();
                    Check(SpinWait.SpinUntil(()=>engine.Current.Released && Native.Count()==before,5500),"engine return to native");
                }
            }
            return 0;
        }catch(Exception e){output.Add(e.ToString());return 1;}
        finally{File.WriteAllLines(Path.Combine(AppContext.BaseDirectory,"test-results.txt"),output);}
    }
}