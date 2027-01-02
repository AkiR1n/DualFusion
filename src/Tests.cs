using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using System.Collections.Generic;

namespace DualFusion;

static class Tests
{
    sealed class DirectRestoreTestStream : Stream
    {
        readonly bool blockWriteUntilCancel;
        readonly ManualResetEventSlim? disposeGate;
        readonly bool throwOnDispose;
        readonly bool throwOnWriteAsyncSync;
        readonly System.Threading.Tasks.Task? externalWriteTask;
        public byte[]? LastPacket;
        public bool Disposed;
        public ManualResetEventSlim DisposeEntered { get; } = new(false);
        public ManualResetEventSlim WriteEntered { get; } = new(false);

        public DirectRestoreTestStream(
            bool blockWriteUntilCancel = false,
            ManualResetEventSlim? disposeGate = null,
            bool throwOnDispose = false,
            bool throwOnWriteAsyncSync = false,
            System.Threading.Tasks.Task? externalWriteTask = null)
        {
            this.blockWriteUntilCancel = blockWriteUntilCancel;
            this.disposeGate = disposeGate;
            this.throwOnDispose = throwOnDispose;
            this.throwOnWriteAsyncSync = throwOnWriteAsyncSync;
            this.externalWriteTask = externalWriteTask;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            LastPacket = buffer.AsSpan(offset, count).ToArray();
        }
        public override System.Threading.Tasks.ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            LastPacket = buffer.ToArray();
            WriteEntered.Set();
            if (throwOnWriteAsyncSync)
                throw new IOException("simulated sync WriteAsync failure");
            if (externalWriteTask != null)
                return new System.Threading.Tasks.ValueTask(externalWriteTask);
            if (!blockWriteUntilCancel)
                return System.Threading.Tasks.ValueTask.CompletedTask;
            var tcs = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return new System.Threading.Tasks.ValueTask(tcs.Task);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeEntered.Set();
                disposeGate?.Wait(3000);
                Disposed = true;
                if (throwOnDispose) throw new IOException("simulated close failure");
            }
            base.Dispose(disposing);
        }
    }

    // Exercise the actual parent/child pipes and timeout without touching Game Bar or a controller.
    internal static int GameBarStall(string stage)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected || Console.ReadLine() != "start") return 87;
        if (stage == "active")
        {
            Console.WriteLine("0");
            Console.WriteLine("1");
            Console.WriteLine("1");
        }
        Thread.Sleep(15000);
        return 1;
    }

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
            var bt=new byte[78];bt[0]=0x31;bt[1]=0x01;b.AsSpan(1).CopyTo(bt.AsSpan(2));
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
            var savedEffects=System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(custom,ProfilesJsonContext.Relaxed.Profile),CoreJsonContext.Default.Profile)!;
            savedEffects.Validate();
            Check(savedEffects.Effective(false,false).Adaptive==triggerPair && game.TriggerEffects==null,"per-profile triggers saved independently");
            var overridePair=triggerPair with{Left=new(TriggerStyle.Constant)};
            Check(custom.Effective(true,false,overridePair).Adaptive==overridePair && custom.Effective(true,false,TriggerPair.Default).Adaptive==triggerPair,"trigger override priority and restore");
            Check(custom.Effective(false,true).Adaptive==null && (custom with{Mode=OutputMode.Keyboard}).Effective(false,false).Adaptive==null,"profile triggers released");
            var on=game.Effective(true,false,triggerPair);
            Check(on.HasResistance && game.Adaptive==null && TriggerPair.Parse(System.Text.Json.JsonSerializer.Serialize(triggerPair,CoreJsonContext.Default.TriggerPair))==triggerPair,"trigger preference round trip and profile isolation");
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
            var restoredKeys=System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(kb,ProfilesJsonContext.Relaxed.Profile),CoreJsonContext.Default.Profile)!;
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
            Array.Clear(bt);bt[0]=0x31;bt[1]=0x01;pad.AsSpan(1).CopyTo(bt.AsSpan(2));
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
            var touchGlide=touch with{TouchInertia=35};
            var moving=Flick(touchGlide,4);
            Check(moving.Apply(released,touchGlide,.008).DX>0 && moving.Apply(firstContact,touchGlide,.008).DX==0 &&
                moving.Apply(released,touchGlide,.008).DX==0,"touch cancels glide");
            moving=Flick(touchGlide,4);
            for(int i=0;i<15;i++)moving.Apply(firstContact with{TouchX=580,TouchY=420},touchGlide,.004);
            Check(moving.Apply(released,touchGlide,.008).DX==0,"no glide after resting");
            foreach(var halt in new[]{released with{Bits=1<<17},pair,firstContact with{Finger=55}}){
                moving=Flick(touchGlide,4);
                moving.Apply(halt,touchGlide,.004);
                Check(moving.Apply(released,touchGlide,.008).DX==0,"glide cancel on click, multi-touch or handoff "+halt.Bits);
            }
            moving=Flick(touchGlide,4);
            Check(moving.Apply(released,touchGlide,.1).DX==0 && moving.Apply(released,touchGlide,.008).DX==0,"no stale report glide");
            moving=Flick(touchGlide,4);
            Check(moving.Apply(released,touchGlide with{TouchMouse=false},.008).DX==0 && moving.Apply(released,touchGlide,.008).DX==0,"disabled stops glide");
            Check(Flick(touch,4).Apply(released,touch,.008).DX==0,"default TouchInertia=0 disables post-release glide");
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

                // Physical left-zone click & drag: absorbs mechanical press-down wobble (<=28u / 130ms) and release spring-back (<=24u / 80ms),
                // breaks out immediately on intentional drag (>28u), and suppresses default Xbox Back leak.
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

                // Multi-frame press-down dome flattening wobble (cumulative 18u <= 28u over 60ms) + release bounce (14u <= 24u over 30ms) are both suppressed
                var stabM=new Mapper();
                var stabBase=firstContact with{TouchX=700,TouchY=500,Finger=9};
                stabM.Apply(stabBase,touch,.008);
                var p1=stabM.Apply(stabBase with{Bits=1<<17,TouchX=709,TouchY=504},touch,.016);
                var p2=stabM.Apply(stabBase with{Bits=1<<17,TouchX=716,TouchY=507},touch,.020);
                var r1=stabM.Apply(stabBase with{Bits=0,TouchX=706,TouchY=502},touch,.016); // dome spring-back on release
                var r2=stabM.Apply(stabBase with{Bits=0,TouchX=702,TouchY=500},touch,.016);
                Check(p1.MouseButtons==1 && p1.DX==0 && p1.DY==0 && p2.DX==0 && p2.DY==0 && r1.MouseButtons==0 && r1.DX==0 && r1.DY==0 && r2.DX==0 && r2.DY==0,
                    "physical touchpad press-down flattening and release spring-back wobble stay rock-solid");
                // Intentional multi-frame sweep right after release (>24u net from release anchor) breaks out cleanly
                stabM.Apply(stabBase with{Bits=0,TouchX=720,TouchY=500},touch,.016);
                var sweepAfterRel=stabM.Apply(stabBase with{Bits=0,TouchX=736,TouchY=500},touch,.016);
                Check(sweepAfterRel.DX>0 && sweepAfterRel.DY==0,$"intentional sweep after click release breaks out cleanly (dx={sweepAfterRel.DX})");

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

                // 2-finger short tap -> RMB pulse (both simultaneous lift AND primary-first / secondary-first staggered lifts!)
                var tap2M=new Mapper();
                var twoDown=new Frame(128,128,128,128,0,0,0,0,0,100,false,true,false,400,400,10,900,400,11);
                tap2M.Apply(twoDown,touch,.01);
                tap2M.Apply(twoDown,touch,.04);
                var tap2Pulse=tap2M.Apply(firstContact with{Finger=-1},touch,.01);
                Check(tap2Pulse.MouseButtons==2,"2-finger tap emits RMB pulse");

                var tap2PrimFirst=new Mapper();
                tap2PrimFirst.Apply(twoDown,touch,.01);
                tap2PrimFirst.Apply(twoDown,touch,.04);
                tap2PrimFirst.Apply(twoDown with{Finger=-1},touch,.008); // primary lifts 1 frame before secondary
                var tap2PrimOut=tap2PrimFirst.Apply(firstContact with{Finger=-1},touch,.008);
                var tap2SecFirst=new Mapper();
                tap2SecFirst.Apply(twoDown,touch,.01);
                tap2SecFirst.Apply(twoDown,touch,.04);
                tap2SecFirst.Apply(twoDown with{Finger2=-1},touch,.008); // secondary lifts 1 frame before primary
                var tap2SecOut=tap2SecFirst.Apply(firstContact with{Finger=-1},touch,.008);
                Check(tap2PrimOut.MouseButtons==2 && tap2SecOut.MouseButtons==2,
                    "2-finger tap emits RMB symmetrically regardless of whether primary or secondary finger lifts first");

                // Two-finger smooth scroll (vertical + horizontal, suppresses cursor move, no tap on lift)
                var scrM=new Mapper();
                scrM.Apply(twoDown,touch,.01);
                var scrDown=scrM.Apply(twoDown with{TouchY=430,TouchY2=430},touch,.01);
                var scrUp=scrM.Apply(twoDown with{TouchY=380,TouchY2=380},touch,.01);
                var scrLift=scrM.Apply(firstContact with{Finger=-1},touch,.01);
                Check(scrDown.WheelY>0 && scrDown.DX==0 && scrDown.DY==0 && scrUp.WheelY<0 && scrUp.DX==0 && scrLift.MouseButtons==0,
                    $"two-finger scroll wheelY={scrDown.WheelY}/{scrUp.WheelY} without cursor drift or false tap");

                // Profile validation & round-trip for new TouchSensitivity/TapClick/TwoFingerScroll
                foreach(int badSens in new[]{0,4,251,999}){
                    try{(touch with{TouchSensitivity=badSens}).Validate();throw new Exception("invalid touch sensitivity accepted");}
                    catch(InvalidDataException){Check(true,"reject invalid touch sensitivity "+badSens);}
                }
                (touch with{TouchSensitivity=5}).Validate();
                Check(true,"accept fine low-end TouchSensitivity=5");

                // Selective lift-off & landing outlier suppression (zero latency on normal motion, zero drift on lift-off)
                {
                    var lowTouch = touch with { TouchSensitivity = 20, TouchInertia = 0 };
                    var driftMap = new Mapper();
                    driftMap.Apply(firstContact with { Finger = 30, TouchX = 500, TouchY = 500 }, lowTouch, .008);
                    driftMap.Apply(firstContact with { Finger = 30, TouchX = 500, TouchY = 500 }, lowTouch, .016);
                    driftMap.Apply(firstContact with { Finger = 30, TouchX = 500, TouchY = 500 }, lowTouch, .016); // rested >=25ms
                    var peelOut = driftMap.Apply(firstContact with { Finger = 30, TouchX = 560, TouchY = 440 }, lowTouch, .008); // lift-off centroid jump
                    var liftOut = driftMap.Apply(firstContact with { Finger = -1 }, lowTouch, .008);
                    Check(peelOut.DX == 0 && peelOut.DY == 0 && liftOut.DX == 0 && liftOut.DY == 0,
                          "Touchpad mouse drops sudden post-rest capacitive lift-off jump without drifting cursor");

                    // Landing spike followed by snap-back is absorbed cleanly
                    var landMap = new Mapper();
                    landMap.Apply(firstContact with { Finger = 31, TouchX = 500, TouchY = 500 }, lowTouch, .008);
                    var spikeOut = landMap.Apply(firstContact with { Finger = 31, TouchX = 585, TouchY = 500 }, lowTouch, .008);
                    var snapOut = landMap.Apply(firstContact with { Finger = 31, TouchX = 502, TouchY = 500 }, lowTouch, .008);
                    Check(spikeOut.DX == 0 && snapOut.DX == 0,
                          "Touchpad mouse absorbs landing centroid spike that snaps back");

                    // Genuine fast flick from rest confirms on next same-direction frame with zero lost distance
                    var flickConfirmMap = new Mapper();
                    var noInertia = touch with { TouchSensitivity = 100, TouchInertia = 0 };
                    flickConfirmMap.Apply(firstContact with { Finger = 32, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    flickConfirmMap.Apply(firstContact with { Finger = 32, TouchX = 500, TouchY = 500 }, noInertia, .030);
                    var holdFrame = flickConfirmMap.Apply(firstContact with { Finger = 32, TouchX = 535, TouchY = 500 }, noInertia, .008);
                    var confirmFrame = flickConfirmMap.Apply(firstContact with { Finger = 32, TouchX = 570, TouchY = 500 }, noInertia, .008);
                    Check(holdFrame.DX == 0 && confirmFrame.DX == 70,
                          $"Touchpad mouse commits full distance ({confirmFrame.DX}) when fast flick from rest continues");

                    // Small 15-unit post-rest move + 5-unit continuation does NOT double-count tapTravel (net 20 <= 34 still taps!)
                    var smallTapMap = new Mapper();
                    smallTapMap.Apply(firstContact with { Finger = 33, TouchX = 500, TouchY = 500 }, lowTouch, .008);
                    smallTapMap.Apply(firstContact with { Finger = 33, TouchX = 500, TouchY = 500 }, lowTouch, .030);
                    smallTapMap.Apply(firstContact with { Finger = 33, TouchX = 515, TouchY = 500 }, lowTouch, .008);
                    smallTapMap.Apply(firstContact with { Finger = 33, TouchX = 520, TouchY = 500 }, lowTouch, .008);
                    var smallTapOut = smallTapMap.Apply(firstContact with { Finger = -1 }, lowTouch, .008);
                    Check(smallTapOut.MouseButtons == 1,
                          "Selective outlier confirmation does not double-count tapTravel on short 20-unit taps");

                    // 1000Hz USB polling with interleaved 0,0 HID reports between 8ms touchpad updates does not drop flat-fingerpad motion
                    var usb1kMap = new Mapper();
                    int usb1kX = 400, usb1kTotalDx = 0;
                    usb1kMap.Apply(firstContact with { Finger = 34, TouchX = usb1kX, TouchY = 500 }, noInertia, .001);
                    for (int step = 0; step < 12; step++)
                    {
                        for (int dup = 0; dup < 7; dup++)
                            usb1kTotalDx += usb1kMap.Apply(firstContact with { Finger = 34, TouchX = usb1kX, TouchY = 500 }, noInertia, .001).DX;
                        usb1kX += 26;
                        usb1kTotalDx += usb1kMap.Apply(firstContact with { Finger = 34, TouchX = usb1kX, TouchY = 500 }, noInertia, .001).DX;
                    }
                    Check(usb1kTotalDx == 12 * 26,
                          $"1000Hz USB interleaved duplicate HID polls preserve full fingerpad travel ({usb1kTotalDx}/{12 * 26})");

                    // P2 #1/#6: exact Round 1 trace (rest 20ms -> +40 in 4ms -> +8 in 4ms -> +43 in 10ms -> lift = full 91u)
                    // plus 1000Hz 7-dup confirmation (+40 / 7x 1ms dups / +40 -> 80u).
                    var origTraceMap = new Mapper();
                    origTraceMap.Apply(firstContact with { Finger = 39, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    origTraceMap.Apply(firstContact with { Finger = 39, TouchX = 500, TouchY = 500 }, noInertia, .020);
                    int ot1 = origTraceMap.Apply(firstContact with { Finger = 39, TouchX = 540, TouchY = 500 }, noInertia, .004).DX;
                    int ot2 = origTraceMap.Apply(firstContact with { Finger = 39, TouchX = 548, TouchY = 500 }, noInertia, .004).DX;
                    int ot3 = origTraceMap.Apply(firstContact with { Finger = 39, TouchX = 591, TouchY = 500 }, noInertia, .010).DX;
                    origTraceMap.Apply(firstContact with { Finger = -1 }, noInertia, .004);
                    Check(ot1 == 0 && ot2 == 48 && ot3 == 43,
                          $"Confirmed +40/+8 keeps aligned velocity for subsequent +43 in 10ms ({ot1}/{ot2}/{ot3})");

                    var usbConfirmMap = new Mapper();
                    usbConfirmMap.Apply(firstContact with { Finger = 40, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    usbConfirmMap.Apply(firstContact with { Finger = 40, TouchX = 500, TouchY = 500 }, noInertia, .020);
                    var first40 = usbConfirmMap.Apply(firstContact with { Finger = 40, TouchX = 540, TouchY = 500 }, noInertia, .004);
                    int dupDx = 0;
                    for (int d = 0; d < 7; d++)
                        dupDx += usbConfirmMap.Apply(firstContact with { Finger = 40, TouchX = 540, TouchY = 500 }, noInertia, .001).DX;
                    var second40 = usbConfirmMap.Apply(firstContact with { Finger = 40, TouchX = 580, TouchY = 500 }, noInertia, .001);
                    var follow43 = usbConfirmMap.Apply(firstContact with { Finger = 40, TouchX = 623, TouchY = 500 }, noInertia, .010);
                    Check(first40.DX == 0 && dupDx == 0 && second40.DX == 80 && follow43.DX == 43,
                          $"1000Hz pending confirm holds first +40, commits full +80 after 7 dups, and keeps single-counted speed for +43 ({first40.DX}/{dupDx}/{second40.DX}/{follow43.DX})");

                    // P2 #4: Sixteen consecutive 0.001s intervals (FP sum ~0.016000000000000007) match two 0.008s intervals at 16ms deadline
                    var fp16Map = new Mapper();
                    fp16Map.Apply(firstContact with { Finger = 48, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    fp16Map.Apply(firstContact with { Finger = 48, TouchX = 500, TouchY = 500 }, noInertia, .032);
                    int fpDx = fp16Map.Apply(firstContact with { Finger = 48, TouchX = 530, TouchY = 500 }, noInertia, .004).DX;
                    for (int ms = 1; ms <= 16; ms++)
                    {
                        int tx = ms < 8 ? 530 : (ms < 16 ? 533 : 536);
                        fpDx += fp16Map.Apply(firstContact with { Finger = 48, TouchX = tx, TouchY = 500 }, noInertia, .001).DX;
                    }
                    Check(fpDx == 36, $"Sixteen consecutive 1ms polls confirm +30/+3/+3 at 16ms without FP cutoff loss (dx={fpDx})");

                    // P1 #1 (Round 2): Unresolved coherent pending movement (+10, rest 32ms, +27 pending, +3, +5, lift) NEVER emits false LMB click
                    var cohLiftMap = new Mapper();
                    cohLiftMap.Apply(firstContact with { Finger = 49, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    cohLiftMap.Apply(firstContact with { Finger = 49, TouchX = 510, TouchY = 500 }, noInertia, .004);
                    cohLiftMap.Apply(firstContact with { Finger = 49, TouchX = 510, TouchY = 500 }, noInertia, .032);
                    cohLiftMap.Apply(firstContact with { Finger = 49, TouchX = 537, TouchY = 500 }, noInertia, .004);
                    cohLiftMap.Apply(firstContact with { Finger = 49, TouchX = 540, TouchY = 500 }, noInertia, .004);
                    cohLiftMap.Apply(firstContact with { Finger = 49, TouchX = 542, TouchY = 500 }, noInertia, .004);
                    var cohLiftOut = cohLiftMap.Apply(firstContact with { Finger = -1 }, noInertia, .004);
                    Check(cohLiftOut.MouseButtons == 0, "Unresolved coherent pending travel folded on lift suppresses false LMB click");

                    // P1 #1 (Round 4): Substantial orthogonal turns ((-6,+40) and (-6,+26)) after pending jump NEVER emit false LMB
                    foreach (int turnDy in new[] { 40, 26 })
                    {
                        var orthoTurnMap = new Mapper();
                        orthoTurnMap.Apply(firstContact with { Finger = 58, TouchX = 500, TouchY = 500 }, noInertia, .004);
                        orthoTurnMap.Apply(firstContact with { Finger = 58, TouchX = 510, TouchY = 500 }, noInertia, .004);
                        orthoTurnMap.Apply(firstContact with { Finger = 58, TouchX = 510, TouchY = 500 }, noInertia, .032);
                        orthoTurnMap.Apply(firstContact with { Finger = 58, TouchX = 537, TouchY = 500 }, noInertia, .004);
                        orthoTurnMap.Apply(firstContact with { Finger = 58, TouchX = 542, TouchY = 500 }, noInertia, .004);
                        orthoTurnMap.Apply(firstContact with { Finger = 58, TouchX = 536, TouchY = 500 + turnDy }, noInertia, .004);
                        var orthoLift = orthoTurnMap.Apply(firstContact with { Finger = -1 }, noInertia, .004);
                        Check(orthoLift.MouseButtons == 0, $"Substantial orthogonal turn (-6,+{turnDy}) after pending jump never emits false LMB click");
                    }

                    // P2 #2: Opt-in inertia post-release glide is invariant across 1ms / 4ms / 8ms HID polling for 8u-every-8ms touch cadence
                    int InterleavedGlide(int hidStepMs)
                    {
                        var gm = new Mapper();
                        var gp = touch with { TouchInertia = 35, TouchSensitivity = 100 };
                        int gx = 500;
                        gm.Apply(firstContact with { Finger = 50, TouchX = gx, TouchY = 500 }, gp, hidStepMs * .001);
                        for (int ms = hidStepMs; ms <= 80; ms += hidStepMs)
                        {
                            if (ms % 8 == 0) gx += 8;
                            gm.Apply(firstContact with { Finger = 50, TouchX = gx, TouchY = 500 }, gp, hidStepMs * .001);
                        }
                        int coast = 0;
                        for (int ms = 0; ms < 1000; ms += 4)
                            coast += gm.Apply(firstContact with { Finger = -1 }, gp, .004).DX;
                        return coast;
                    }
                    int g1 = InterleavedGlide(1), g4 = InterleavedGlide(4), g8 = InterleavedGlide(8);
                    Check(g8 > 0 && Math.Abs(g1 - g8) <= 2 && Math.Abs(g4 - g8) <= 2,
                          $"Opt-in inertia glide stays polling-rate invariant across duplicate 0,0 polls (1ms={g1}, 4ms={g4}, 8ms={g8})");

                    // P1 #5: 1kHz rest 32ms -> +30 -> small +2,+2,+2,+2 follow steps over 16ms confirms motion and NEVER emits false LMB tap;
                    // conversely a late sample after 16ms expires the old +60 jump and processes +6 independently (NOT +66).
                    var smallFollowMap = new Mapper();
                    smallFollowMap.Apply(firstContact with { Finger = 41, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    smallFollowMap.Apply(firstContact with { Finger = 41, TouchX = 500, TouchY = 500 }, noInertia, .032);
                    int sfDx = 0;
                    sfDx += smallFollowMap.Apply(firstContact with { Finger = 41, TouchX = 530, TouchY = 500 }, noInertia, .004).DX;
                    for (int k = 1; k <= 4; k++)
                    {
                        sfDx += smallFollowMap.Apply(firstContact with { Finger = 41, TouchX = 530 + (k - 1) * 2, TouchY = 500 }, noInertia, .001).DX;
                        sfDx += smallFollowMap.Apply(firstContact with { Finger = 41, TouchX = 530 + k * 2, TouchY = 500 }, noInertia, .003).DX;
                    }
                    var sfLift = smallFollowMap.Apply(firstContact with { Finger = -1 }, noInertia, .004);
                    Check(sfDx == 38 && sfLift.MouseButtons == 0,
                          $"Small coherent +2 follow steps confirm pending +30 (dx={sfDx}) without false tap (btn={sfLift.MouseButtons})");

                    var lateExpMap = new Mapper();
                    lateExpMap.Apply(firstContact with { Finger = 42, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    lateExpMap.Apply(firstContact with { Finger = 42, TouchX = 500, TouchY = 500 }, noInertia, .032);
                    var lateHold = lateExpMap.Apply(firstContact with { Finger = 42, TouchX = 560, TouchY = 500 }, noInertia, .004);
                    var lateAfter = lateExpMap.Apply(firstContact with { Finger = 42, TouchX = 566, TouchY = 500 }, noInertia, .021);
                    Check(lateHold.DX == 0 && lateAfter.DX == 6,
                          $"Expired pending +60 after 21ms does not confirm with late +6 (dx={lateAfter.DX})");

                    // P2 #7: Short-rest +30 peel and +60 peel with tiny +3 noise tail are both dropped without drifting or clicking
                    var peel30Map = new Mapper();
                    peel30Map.Apply(firstContact with { Finger = 43, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    peel30Map.Apply(firstContact with { Finger = 43, TouchX = 500, TouchY = 500 }, noInertia, .020);
                    var p30a = peel30Map.Apply(firstContact with { Finger = 43, TouchX = 530, TouchY = 500 }, noInertia, .004);
                    var p30b = peel30Map.Apply(firstContact with { Finger = 43, TouchX = 530, TouchY = 500 }, noInertia, .004);
                    var p30Lift = peel30Map.Apply(firstContact with { Finger = -1 }, noInertia, .004);
                    Check(p30a.DX == 0 && p30b.DX == 0 && p30Lift.DX == 0 && p30Lift.MouseButtons == 0,
                          "Short-rest +30 lift-off peel is dropped cleanly without pointer drift or false tap");

                    var noisyTailMap = new Mapper();
                    noisyTailMap.Apply(firstContact with { Finger = 44, TouchX = 500, TouchY = 500 }, noInertia, .004);
                    noisyTailMap.Apply(firstContact with { Finger = 44, TouchX = 500, TouchY = 500 }, noInertia, .032);
                    var nt1 = noisyTailMap.Apply(firstContact with { Finger = 44, TouchX = 560, TouchY = 500 }, noInertia, .003);
                    var nt2 = noisyTailMap.Apply(firstContact with { Finger = 44, TouchX = 560, TouchY = 500 }, noInertia, .003);
                    var nt3 = noisyTailMap.Apply(firstContact with { Finger = 44, TouchX = 563, TouchY = 500 }, noInertia, .003);
                    var ntLift = noisyTailMap.Apply(firstContact with { Finger = -1 }, noInertia, .003);
                    Check(nt1.DX == 0 && nt2.DX == 0 && nt3.DX == 0 && ntLift.DX == 0 && ntLift.MouseButtons == 0,
                          "Tiny +3 tail after +60 peel does not falsely confirm 63-unit lift-off drift");

                    // Double-tap pins cursor during Tap #2 landing/roll (<=36u / 160ms) near Tap #1 and still fires LMB #2 on the exact same pixel
                    var dtMap = new Mapper();
                    dtMap.Apply(firstContact with { Finger = 35, TouchX = 600, TouchY = 500 }, noInertia, .008);
                    dtMap.Apply(firstContact with { Finger = 35, TouchX = 600, TouchY = 500 }, noInertia, .040);
                    var tap1 = dtMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    dtMap.Apply(firstContact with { Finger = -1 }, noInertia, .040); // settles pulse, stays within 400ms double-tap window
                    dtMap.Apply(firstContact with { Finger = 36, TouchX = 610, TouchY = 505 }, noInertia, .008);
                    var tap2Roll1 = dtMap.Apply(firstContact with { Finger = 36, TouchX = 622, TouchY = 511 }, noInertia, .020);
                    var tap2Roll2 = dtMap.Apply(firstContact with { Finger = 36, TouchX = 616, TouchY = 507 }, noInertia, .020);
                    var tap2 = dtMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    Check(tap1.MouseButtons == 1 && tap2Roll1.DX == 0 && tap2Roll1.DY == 0 && tap2Roll2.DX == 0 && tap2Roll2.DY == 0 && tap2.MouseButtons == 1,
                          "Double-tap freezes Tap #2 finger roll (zero cursor drift) and fires clean second LMB click");

                    // P1 #1: Intentional swipe right after Tap #1 breaks out cleanly AND NEVER clicks on lift (tapElapsed=32ms >= 25ms!);
                    // P2 #3: resting 32ms inside Tap #2 anchor then sudden +45 peel + lift is dropped without moving cursor!
                    // P1 #4: Finger replacement mid-double-tap anchor disqualifies tap cleanly!
                    var postTapSwipeMap = new Mapper();
                    postTapSwipeMap.Apply(firstContact with { Finger = 37, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    postTapSwipeMap.Apply(firstContact with { Finger = 37, TouchX = 500, TouchY = 500 }, noInertia, .040);
                    postTapSwipeMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    postTapSwipeMap.Apply(firstContact with { Finger = -1 }, noInertia, .040);
                    postTapSwipeMap.Apply(firstContact with { Finger = 38, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    postTapSwipeMap.Apply(firstContact with { Finger = 38, TouchX = 520, TouchY = 500 }, noInertia, .008);
                    var postTapBreakout = postTapSwipeMap.Apply(firstContact with { Finger = 38, TouchX = 545, TouchY = 500 }, noInertia, .008);
                    postTapSwipeMap.Apply(firstContact with { Finger = 38, TouchX = 545, TouchY = 500 }, noInertia, .008);
                    postTapSwipeMap.Apply(firstContact with { Finger = 38, TouchX = 545, TouchY = 500 }, noInertia, .008); // tapElapsed=32ms >= 25ms
                    var postTapLift = postTapSwipeMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    Check(postTapBreakout.DX > 0 && postTapLift.MouseButtons == 0,
                          $"Intentional swipe after Tap #1 breaks out (dx={postTapBreakout.DX}) and never emits spurious LMB on lift (32ms)");

                    // P1 #1 (Round 3): Progressive small-step post-tap swipe (500->505->510->515->520->545->Lift) breaks out and NEVER emits spurious LMB
                    var progSwipeMap = new Mapper();
                    progSwipeMap.Apply(firstContact with { Finger = 56, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    progSwipeMap.Apply(firstContact with { Finger = 56, TouchX = 500, TouchY = 500 }, noInertia, .040);
                    progSwipeMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    progSwipeMap.Apply(firstContact with { Finger = -1 }, noInertia, .040);
                    progSwipeMap.Apply(firstContact with { Finger = 57, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    progSwipeMap.Apply(firstContact with { Finger = 57, TouchX = 505, TouchY = 500 }, noInertia, .008);
                    progSwipeMap.Apply(firstContact with { Finger = 57, TouchX = 510, TouchY = 500 }, noInertia, .008);
                    progSwipeMap.Apply(firstContact with { Finger = 57, TouchX = 515, TouchY = 500 }, noInertia, .008);
                    progSwipeMap.Apply(firstContact with { Finger = 57, TouchX = 520, TouchY = 500 }, noInertia, .008);
                    var progBreak = progSwipeMap.Apply(firstContact with { Finger = 57, TouchX = 545, TouchY = 500 }, noInertia, .008);
                    var progLift = progSwipeMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    Check(progBreak.DX == 25 && progLift.MouseButtons == 0,
                          $"Progressive 500->505->510->515->520->545 swipe after Tap #1 breaks out (dx={progBreak.DX}) with zero false click");

                    var anchorPeelMap = new Mapper();
                    anchorPeelMap.Apply(firstContact with { Finger = 51, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    anchorPeelMap.Apply(firstContact with { Finger = 51, TouchX = 500, TouchY = 500 }, noInertia, .040);
                    anchorPeelMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    anchorPeelMap.Apply(firstContact with { Finger = -1 }, noInertia, .040);
                    anchorPeelMap.Apply(firstContact with { Finger = 52, TouchX = 505, TouchY = 500 }, noInertia, .008);
                    anchorPeelMap.Apply(firstContact with { Finger = 52, TouchX = 505, TouchY = 500 }, noInertia, .032); // rested 32ms inside Tap #2 anchor
                    var apPeel = anchorPeelMap.Apply(firstContact with { Finger = 52, TouchX = 550, TouchY = 500 }, noInertia, .008);
                    var apLift = anchorPeelMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    Check(apPeel.DX == 0 && apLift.DX == 0 && apLift.MouseButtons == 0,
                          "Post-rest +45 peel inside double-tap stabilization anchor is still caught and dropped on lift");

                    var repFingerMap = new Mapper();
                    repFingerMap.Apply(firstContact with { Finger = 53, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    repFingerMap.Apply(firstContact with { Finger = 53, TouchX = 500, TouchY = 500 }, noInertia, .040);
                    repFingerMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    repFingerMap.Apply(firstContact with { Finger = -1 }, noInertia, .040);
                    repFingerMap.Apply(firstContact with { Finger = 54, TouchX = 500, TouchY = 500 }, noInertia, .008);
                    repFingerMap.Apply(firstContact with { Finger = 54, TouchX = 530, TouchY = 500 }, noInertia, .008);
                    repFingerMap.Apply(firstContact with { Finger = 55, TouchX = 540, TouchY = 500 }, noInertia, .008); // finger B replaces A
                    repFingerMap.Apply(firstContact with { Finger = 55, TouchX = 550, TouchY = 500 }, noInertia, .008);
                    repFingerMap.Apply(firstContact with { Finger = 55, TouchX = 550, TouchY = 500 }, noInertia, .008);
                    var repLift = repFingerMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    Check(repLift.MouseButtons == 0, "Finger replacement inside double-tap anchor disqualifies spurious LMB click");

                    var farRetouchMap = new Mapper();
                    farRetouchMap.Apply(firstContact with { Finger = 45, TouchX = 300, TouchY = 500 }, noInertia, .008);
                    farRetouchMap.Apply(firstContact with { Finger = 45, TouchX = 300, TouchY = 500 }, noInertia, .040);
                    farRetouchMap.Apply(firstContact with { Finger = -1 }, noInertia, .008);
                    farRetouchMap.Apply(firstContact with { Finger = -1 }, noInertia, .040);
                    farRetouchMap.Apply(firstContact with { Finger = 46, TouchX = 1200, TouchY = 500 }, noInertia, .008);
                    var farAim = farRetouchMap.Apply(firstContact with { Finger = 46, TouchX = 1210, TouchY = 500 }, noInertia, .008);
                    Check(farAim.DX == 10, $"Far retouch after Tap #1 preserves immediate fine aiming (dx={farAim.DX})");

                    // P2 #8: Release lock ages out during 2-finger scroll; 2-finger hold >400ms clears double-tap window;
                    // dome press arriving before contact preserves press stabilization when finger lands.
                    var scrollReleaseMap = new Mapper();
                    scrollReleaseMap.Apply(twoDown with { Bits = 1 << 17 }, noInertia, .010);
                    scrollReleaseMap.Apply(twoDown with { Bits = 0 }, noInertia, .010); // dome release with 2 contacts
                    for (int k = 1; k <= 20; k++)
                        scrollReleaseMap.Apply(twoDown with { Bits = 0, TouchY = 400 + k * 2, TouchY2 = 400 + k * 2 }, noInertia, .010); // 200ms scroll
                    scrollReleaseMap.Apply(firstContact with { Finger = 10, TouchX = 400, TouchY = 440 }, noInertia, .010);
                    var afterScrollMove = scrollReleaseMap.Apply(firstContact with { Finger = 10, TouchX = 410, TouchY = 440 }, noInertia, .010);
                    Check(afterScrollMove.DX == 10, $"Release stabilization expires during two-finger scroll (dx={afterScrollMove.DX})");

                    var delayedContactMap = new Mapper();
                    delayedContactMap.Apply(firstContact with { Finger = -1, Bits = 1 << 17 }, noInertia, .008); // dome pressed before contact reported
                    delayedContactMap.Apply(firstContact with { Finger = 47, TouchX = 600, TouchY = 500, Bits = 1 << 17 }, noInertia, .016);
                    var delayedWobble = delayedContactMap.Apply(firstContact with { Finger = 47, TouchX = 610, TouchY = 504, Bits = 1 << 17 }, noInertia, .016);
                    Check(delayedWobble.MouseButtons == 1 && delayedWobble.DX == 0 && delayedWobble.DY == 0,
                          "Delayed first contact within physical click press window retains press stabilization");
                }
                var customTouch=touch with{TouchSensitivity=165,TouchTapClick=false,TouchTwoFingerScroll=false,TouchDial=TouchDialMode.Left};
                var rtTouch=System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(customTouch,ProfilesJsonContext.Relaxed.Profile),CoreJsonContext.Default.Profile)!;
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
                var deskRt=System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(desk,ProfilesJsonContext.Relaxed.Profile),CoreJsonContext.Default.Profile)!;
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
            if (mode == "--test")
            {
                var changes = new List<bool>();
                var messages = new List<string>();
                using var monitor = new GameBarMonitor(changes.Add, messages.Add, "--test --gamebar-stall active", 2000);
                Check(monitor.Completion.Wait(7000) && changes.SequenceEqual([true, false]) &&
                    messages.Count == 1 && messages[0].Contains("超时"),
                    "Game Bar lost heartbeat clears redirection once and falls back");
            }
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
            var legacy=System.Text.Json.JsonSerializer.Deserialize("{\"Xbox\":true}",CoreJsonContext.Default.Profile)!;
            Check(legacy.Mode==OutputMode.XInput && !new Profile().Virtual,"migrate 2.2 Xbox flag");
            Check(legacy.Guide==GuideMethod.Auto,"old Xbox profile without Guide defaults to Auto Game Bar");
            foreach(var method in new[]{GuideMethod.Auto,GuideMethod.Native,GuideMethod.GameBar,GuideMethod.Disabled}){
                var choice=System.Text.Json.JsonSerializer.Deserialize("{\"Guide\":"+(int)method+"}",CoreJsonContext.Default.Profile)!;
                choice.Validate();
                Check(choice.Guide==method,"saved Guide mode "+method);
            }
            Check(legacy.TouchInertia==0 && !legacy.TouchMouse && legacy.KeyboardKeys.All(k=>k==0),"legacy defaults without keyboard output");
            first.TouchInertia=71;
            Check(second.TouchInertia==0,"independent inertia");
            foreach(int bad in new[]{-1,101}){
                try{(first with{TouchInertia=bad}).Validate();throw new Exception("invalid inertia accepted");}
                catch(InvalidDataException){Check(true,"invalid inertia rejected "+bad);}
            }
            foreach(var modeValue in Enum.GetValues<OutputMode>()){
                first.Mode=modeValue;
                var json=System.Text.Json.JsonSerializer.Serialize(first,ProfilesJsonContext.Relaxed.Profile);
                var saved=System.Text.Json.JsonSerializer.Deserialize(json,CoreJsonContext.Default.Profile)!;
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
                var withExeImported=Profile.FromSingleJson(System.Text.Json.JsonSerializer.Serialize(merged,ProfilesJsonContext.Relaxed.Profile));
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
                Check(!Overclock.DeviceNeedsReplug(0, 0, true) &&
                      Overclock.DeviceNeedsReplug(Overclock.DnNeedRestart, 0, true) &&
                      Overclock.DeviceNeedsReplug(0, 0, false) &&
                      !Overclock.DeviceNeedsReplug(Overclock.DnNeedRestart, 1, true),
                      "Overclock.DeviceNeedsReplug detects DN_NEED_RESTART and failed PnP restarts accurately");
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
                    var legacyJson = $"{{\"Mode\":{(int)OutputMode.XInput},\"Left\":10}}";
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

                    // M3b: Voice-coil init packet asserts explicit 0x01 HD audio-haptics restore (classic selector 0x02 clear), sets audio flags + mic route + power reduction=0 + CRC32
                    var vcInit = Reports.MakeBtVoiceCoilInit(3, BtAudioRoute.Speaker, 80, micMuted: false);
                    Check(vcInit.Length == 78 && vcInit[0] == 0x31 && (vcInit[3] & 0x03) == 0x01 && (vcInit[3] & 0xF0) == 0xF0 &&
                          (vcInit[4] & 0xC3) == 0xC3 && vcInit[8] >= 0x3D && vcInit[9] == 0x40 && vcInit[10] == 0x39 && vcInit[12] == 0x00 && vcInit[41] == 0x00 &&
                          System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(vcInit.AsSpan(74)) == Reports.Crc(0xa2, vcInit.AsSpan(0, 74)),
                          "M3b BT voice-coil init packet configures DSP audio/haptics/mic (0xF1 restore) and CRC32");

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
                    BinaryPrimitives.WriteUInt32LittleEndian(micIn.AsSpan(74, 4), Reports.Crc(0xa1, micIn.AsSpan(0, 74)));
                    var micBadCrc = (byte[])micIn.Clone();
                    micBadCrc[74] ^= 0xFF;
                    Check(BluetoothPacer.TryExtractBtMicPacket(micIn, out var micSpan) && micSpan.Length == 71 && micSpan[0] == BluetoothPacer.MicSubpacketTag &&
                          !BluetoothPacer.TryExtractBtMicPacket(micBadCrc, out _),
                          "M3d 0xD4 BT mic Opus uplink packet extracted cleanly at offset 3 and rejects bad CRC");
                    var gpWithLyD4 = (byte[])bt.Clone();
                    gpWithLyD4[1] = 0x01; gpWithLyD4[3] = BluetoothPacer.MicSubpacketTag; gpWithLyD4[4] = 0xFF; gpWithLyD4[5] = 0xFE;
                    BinaryPrimitives.WriteUInt32LittleEndian(gpWithLyD4.AsSpan(74, 4), Reports.Crc(0xa1, gpWithLyD4.AsSpan(0, 74)));
                    Check(!BluetoothPacer.TryExtractBtMicPacket(bt, out _) && !BluetoothPacer.TryExtractBtMicPacket(gpWithLyD4, out _),
                          "M3d normal BT 0x31 gamepad input packet (including LY=0xD4 RX=0xFF RY=0xFE) not misclassified as mic");
                    Check(!Frame.Parse(micIn, out _) && Frame.Parse(gpWithLyD4, out _),
                          "M3d Frame.Parse rejects 0x31 0x10 0x47 0xD4 mic packet while accepting BT gamepad frame with LY=0xD4");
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
                    Check((prepTrig[0] & 0x03) == 0x01 && (prepTrig[0] & 0x0C) == 0x0C && (prepTrig[1] & 0x40) != 0 && prepTrig[36] == 0,
                          "M3e voice-coil passthrough preserves triggers and explicit 0x01 HD-haptics restore while keeping classic selector 0x02 clear");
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

                        // AudioGuard strict scope filtering (H3) & validated container GUID + normalized model labels (M10)
                        var physOnly = new (string Name, bool? Phys)[] { ("USB", true) };
                        var both = new (string Name, bool? Phys)[] { ("USB", true), ("Virtual", false) };
                        Check(AudioGuard.SelectScope(physOnly, x => x.Phys, preferVirtual: true, strictScope: true).Count == 0 &&
                              AudioGuard.SelectScope(physOnly, x => x.Phys, preferVirtual: true, strictScope: false).Count == 1 &&
                              AudioGuard.SelectScope(both, x => x.Phys, preferVirtual: true, strictScope: true).Single().Name == "Virtual" &&
                              AudioGuard.SelectScope(both, x => x.Phys, preferVirtual: false, strictScope: true).Single().Name == "USB",
                              "AudioGuard.SelectScope enforces strict virtual/physical isolation with zero cross-device fallback");
                        Check(AudioGuard.ParseContainerGuid("{12345678-1234-1234-1234-123456789abc}") != null &&
                              AudioGuard.ParseContainerGuid("00000000-0000-0000-0000-000000000000") == null &&
                              AudioGuard.ParseContainerGuid("not-a-guid-string") == null &&
                              AudioGuard.NormalizedModelLabel(@"USB\VID_054C&PID_0DF2\1", "Aki Personal Mic") == "DualSense Edge" &&
                              AudioGuard.NormalizedModelLabel(@"USB\VID_054C&PID_0CE6\1", "Aki Personal Speaker") == "DualSense",
                              "AudioGuard validates container GUIDs strictly and normalizes model labels without leaking friendly names");

                        // ElevatedStartupTask HRESULT / exception classification (H5) & enabled/disabled/folder cleanup state model
                        Check(ElevatedStartupTask.ClassifyException(new FileNotFoundException()) == TaskQueryOutcome.Absent &&
                              ElevatedStartupTask.ClassifyException(new DirectoryNotFoundException()) == TaskQueryOutcome.Absent &&
                              ElevatedStartupTask.ClassifyException(new UnauthorizedAccessException()) == TaskQueryOutcome.AccessDenied &&
                              ElevatedStartupTask.ClassifyException(new System.Runtime.InteropServices.COMException("denied", unchecked((int)0x80070005))) == TaskQueryOutcome.AccessDenied &&
                              ElevatedStartupTask.ClassifyException(new System.Runtime.InteropServices.COMException("missing", unchecked((int)0x80070002))) == TaskQueryOutcome.Absent,
                              "ElevatedStartupTask.ClassifyException cleanly separates confirmed absence from access denied");
                        Check(ElevatedStartupTask.ClassifyRegisteredTask(false, true) == TaskQueryOutcome.Absent &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, true) == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, (short)-1) == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, 1) == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, false) == TaskQueryOutcome.Disabled &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, (short)0) == TaskQueryOutcome.Disabled &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, 0) == TaskQueryOutcome.Disabled &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, null) == TaskQueryOutcome.Error &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, "unexpected") == TaskQueryOutcome.Error,
                              "ElevatedStartupTask.ClassifyRegisteredTask distinguishes enabled, disabled, absent, and invalid task states");
                        Check(ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Present, TaskQueryOutcome.Disabled) == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Disabled, TaskQueryOutcome.Present) == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Present, TaskQueryOutcome.StalePath) == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.StalePath, TaskQueryOutcome.Present) == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.AccessDenied, TaskQueryOutcome.StalePath) == TaskQueryOutcome.AccessDenied &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Error, TaskQueryOutcome.StalePath) == TaskQueryOutcome.Error &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.StalePath, TaskQueryOutcome.Disabled) == TaskQueryOutcome.StalePath &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Disabled, TaskQueryOutcome.StalePath) == TaskQueryOutcome.StalePath &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.StalePath, TaskQueryOutcome.Absent) == TaskQueryOutcome.StalePath &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.AccessDenied, TaskQueryOutcome.Disabled) == TaskQueryOutcome.AccessDenied &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Disabled, TaskQueryOutcome.AccessDenied) == TaskQueryOutcome.AccessDenied &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Error, TaskQueryOutcome.Disabled) == TaskQueryOutcome.Error &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Disabled, TaskQueryOutcome.Absent) == TaskQueryOutcome.Disabled &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Absent, TaskQueryOutcome.Disabled) == TaskQueryOutcome.Disabled &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Disabled, TaskQueryOutcome.Disabled) == TaskQueryOutcome.Disabled &&
                              ElevatedStartupTask.CombineOutcomes(TaskQueryOutcome.Absent, TaskQueryOutcome.Absent) == TaskQueryOutcome.Absent &&
                              ElevatedStartupTask.ToActiveState(TaskQueryOutcome.Present) == true &&
                              ElevatedStartupTask.ToActiveState(TaskQueryOutcome.Absent) == false &&
                              ElevatedStartupTask.ToActiveState(TaskQueryOutcome.Disabled) == false &&
                              ElevatedStartupTask.ToActiveState(TaskQueryOutcome.StalePath) == false &&
                              ElevatedStartupTask.ToActiveState(TaskQueryOutcome.AccessDenied) == null &&
                              ElevatedStartupTask.ToActiveState(TaskQueryOutcome.Error) == null &&
                              ElevatedStartupTask.ShouldDeleteFolder(0, 0) &&
                              !ElevatedStartupTask.ShouldDeleteFolder(1, 0) &&
                              !ElevatedStartupTask.ShouldDeleteFolder(0, 1) &&
                              !ElevatedStartupTask.ShouldDeleteFolder(2, 1),
                              "ElevatedStartupTask outcome combination, active-state mapping, and empty-folder guard preserve other users' tasks and AccessDenied semantics");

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
                    {
                        // Default-on HidHide takeover preference resolution
                        Check(Takeover.ResolvePreference(enabledFileExists: false, disabledFileExists: false, driverAvailable: true),
                              "HidHide defaults ON when driver is available and user has not opted out");
                        Check(!Takeover.ResolvePreference(enabledFileExists: false, disabledFileExists: false, driverAvailable: false),
                              "HidHide defaults OFF when driver is not installed");
                        Check(!Takeover.ResolvePreference(enabledFileExists: false, disabledFileExists: true, driverAvailable: true),
                              "HidHide respects explicit user opt-out (takeover.disabled)");
                        Check(Takeover.ResolvePreference(enabledFileExists: true, disabledFileExists: false, driverAvailable: false),
                              "HidHide preserves explicit enabled preference");

                        // Read-only Win32 Bluetooth DualSense / Edge matcher & x64 struct ABI sizes
                        Check(BluetoothProbe.DeviceInfoStructSize == 560 && BluetoothProbe.SearchParamsStructSize == 40,
                              $"BluetoothAPIs x64 struct sizes match ABI (info={BluetoothProbe.DeviceInfoStructSize}, search={BluetoothProbe.SearchParamsStructSize})");
                        Check(BluetoothProbe.MatchDualSense("", @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\8&1234", out bool e1) && !e1,
                              "BluetoothProbe matches BTHENUM DualSense VID/PID");
                        Check(BluetoothProbe.MatchDualSense("", @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0DF2\8&1234", out bool e2) && e2,
                              "BluetoothProbe matches BTHENUM DualSense Edge VID/PID");
                        Check(BluetoothProbe.MatchDualSense("DualSense Edge Wireless Controller", "", out bool e3) && e3,
                              "BluetoothProbe matches DualSense Edge friendly name");
                        Check(!BluetoothProbe.MatchDualSense("Wireless Controller", @"BTHENUM\DEV_VID&0002054C_PID&09CC\8&1234", out _) &&
                              !BluetoothProbe.MatchDualSense("DualSense Wireless Controller", @"BTHENUM\DEV_VID&0002054C_PID&09CC\8&1234", out _) &&
                              !BluetoothProbe.MatchDualSense("WH-1000XM5", @"BTHENUM\DEV_VID&0002054C_PID&0D58\8&1234", out _),
                              "BluetoothProbe excludes DualShock 4, Sony headphones, and contradictory VID/PID");
                        Check(BluetoothProbe.MatchDualSense("DualSense Edge", @"BTHENUM\DEV_VID&0002054C_PID&0CE6\8&1234", out bool e4) && !e4,
                              "BluetoothProbe trusts explicit hardware PID over friendly name");
                        Check(BluetoothProbe.ResolveRadioState(anyConnectable: true, sawAnyRadio: true, hasPresentDevice: true) == BluetoothRadioState.On &&
                              BluetoothProbe.ResolveRadioState(anyConnectable: false, sawAnyRadio: true, hasPresentDevice: true) == BluetoothRadioState.Off &&
                              BluetoothProbe.ResolveRadioState(anyConnectable: false, sawAnyRadio: false, hasPresentDevice: true) == BluetoothRadioState.Off &&
                              BluetoothProbe.ResolveRadioState(anyConnectable: false, sawAnyRadio: false, hasPresentDevice: false) == BluetoothRadioState.NoAdapter &&
                              BluetoothProbe.ResolveRadioState(anyConnectable: false, sawAnyRadio: false, hasPresentDevice: null) == BluetoothRadioState.Unknown,
                              "BluetoothProbe.ResolveRadioState treats non-connectable enumerated radios as Off");

                        // Single-UAC ElevationSetupPlan flag round-trip (including ProfileIndex & Step 3 InitialMode) & HeadlessHost detection
                        var plan = new ElevationSetupPlan(InstallUsbip: true, EnableBtDs5: true, EnableOverclock: true, SetHidHide: true, SetAlwaysAdmin: true, MarkOobeDone: true, ShowBtReadyHud: true, ProfileIndex: 2, InitialMode: OutputMode.XInput, InitialModeBluetooth: true);
                        string[] planArgs = ElevationSetupPlan.ToFlags(plan).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var parsedPlan = ElevationSetupPlan.Parse(planArgs);
                        Check(parsedPlan == plan && CoreRuntime.HasSetupFlags(planArgs),
                              "ElevationSetupPlan flags, ProfileIndex & InitialMode round-trip cleanly and bypass HeadlessHost");
                        var modeOnlyPlan = new ElevationSetupPlan(InitialMode: OutputMode.Keyboard, InitialModeBluetooth: false);
                        string[] modeOnlyArgs = ElevationSetupPlan.ToFlags(modeOnlyPlan).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        Check(modeOnlyPlan.HasAny && ElevationSetupPlan.Parse(modeOnlyArgs) == modeOnlyPlan && CoreRuntime.HasSetupFlags(modeOnlyArgs),
                              "ElevationSetupPlan mode-only USB plan round-trips cleanly");
                        var badModeParsed = ElevationSetupPlan.Parse(["--setup-mode", "999", "--setup-mode-bt"]);
                        Check(badModeParsed.InitialMode == null && !badModeParsed.InitialModeBluetooth,
                              "ElevationSetupPlan rejects undefined OutputMode values safely");

                        // Elevated Task Scheduler SID-scoped naming & XML builder escaping + HighestAvailable attributes
                        Check(ElevatedStartupTask.TaskNameForSid("S-1-5-21-1000") == @"\DualFusion\AutoStart-S-1-5-21-1000",
                              "ElevatedStartupTask scopes task name per Windows user SID");
                        string taskXml = ElevatedStartupTask.BuildXml("S-1-5-21-1000", @"C:\Users\A&B\DualFusion\DualFusion.exe");
                        Check(taskXml.Contains("<RunLevel>HighestAvailable</RunLevel>", StringComparison.Ordinal) &&
                              taskXml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", StringComparison.Ordinal) &&
                              taskXml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", StringComparison.Ordinal) &&
                              taskXml.Contains("<Arguments>--login</Arguments>", StringComparison.Ordinal) &&
                              taskXml.Contains(@"C:\Users\A&amp;B\DualFusion\DualFusion.exe", StringComparison.Ordinal),
                              "ElevatedStartupTask XML builds valid escaped HighestAvailable logon task");

                        // Custom install path detection (CoreRuntime.IsInstalledAt) & relocated task XML path detection
                        const string defaultInstallDir = @"C:\Users\Tester\AppData\Local\Programs\DualFusion";
                        Check(CoreRuntime.TryNormalizeDirectoryPath(@"  ""D:\My Tools\DualFusion\""  ") == @"D:\My Tools\DualFusion" &&
                              CoreRuntime.TryNormalizeDirectoryPath(@"D:/Games/DualFusion/") == @"D:\Games\DualFusion" &&
                              CoreRuntime.TryNormalizeDirectoryPath(@"D:\") == null &&
                              CoreRuntime.TryNormalizeDirectoryPath(@"\\server\share\DualFusion") == null &&
                              CoreRuntime.TryNormalizeDirectoryPath(@"\\?\C:\DualFusion") == null &&
                              CoreRuntime.TryNormalizeDirectoryPath(@"relative\DualFusion") == null &&
                              CoreRuntime.TryNormalizeDirectoryPath("") == null,
                              "CoreRuntime.TryNormalizeDirectoryPath normalizes local drive paths and rejects drive roots, UNC/device paths, and relative paths");
                        Check(CoreRuntime.IsInstalledAt(@"D:\Tools\DualFusion\DualFusion.exe", @"D:\Tools\DualFusion", defaultInstallDir, false, false, false) &&
                              CoreRuntime.IsInstalledAt(@"d:\tools\dualfusion\DualFusion.exe", @"D:\Tools\DualFusion\", defaultInstallDir, false, false, false) &&
                              CoreRuntime.IsInstalledAt(@"D:\My Apps\DualFusion\DualFusion.exe", @"""D:\My Apps\DualFusion""", defaultInstallDir, false, false, false) &&
                              !CoreRuntime.IsInstalledAt(defaultInstallDir + @"\DualFusion.exe", @"D:\Tools\DualFusion", defaultInstallDir, false, false, false) &&
                              CoreRuntime.IsInstalledAt(defaultInstallDir + @"\DualFusion.exe", CoreRuntime.RegisteredInstallLocationState.Absent, null, defaultInstallDir, false, false, false) &&
                              CoreRuntime.IsInstalledAt(defaultInstallDir + @"\DualFusion.exe", null, defaultInstallDir, false, false, false) &&
                              !CoreRuntime.IsInstalledAt(defaultInstallDir + @"\DualFusion.exe", CoreRuntime.RegisteredInstallLocationState.InvalidOrUnreadable, null, defaultInstallDir, false, false, false) &&
                              !CoreRuntime.IsInstalledAt(@"\\server\share\DualFusion\DualFusion.exe", @"\\server\share\DualFusion", defaultInstallDir, false, false, false) &&
                              !CoreRuntime.IsInstalledAt(defaultInstallDir + @"\DualFusion.exe", @"relative\bad", defaultInstallDir, false, false, false) &&
                              !CoreRuntime.IsInstalledAt(@"D:\DualFusion.exe", @"D:\", defaultInstallDir, false, false, false) &&
                              !CoreRuntime.IsInstalledAt(@"D:\Tools\DualFusion\DualFusion.exe", @"D:\Tools\DualFusion", defaultInstallDir, true, false, false) &&
                              !CoreRuntime.IsInstalledAt(@"D:\Tools\DualFusion\DualFusion.exe", @"D:\Tools\DualFusion", defaultInstallDir, false, true, false) &&
                              !CoreRuntime.IsInstalledAt(@"D:\Tools\DualFusion\DualFusion.exe", @"D:\Tools\DualFusion", defaultInstallDir, false, false, true),
                              "CoreRuntime.IsInstalledAt supports custom InstallLocation, fails closed on unreadable/invalid/UNC registration, prevents split-brain, and enforces Store/Portable guards");

                        string customTaskXml = ElevatedStartupTask.BuildXml("S-1-5-21-1000", @"D:\My Tools\DualFusion\DualFusion.exe");
                        Check(ElevatedStartupTask.TryExtractTaskCommand(taskXml) == @"C:\Users\A&B\DualFusion\DualFusion.exe" &&
                              ElevatedStartupTask.TryExtractTaskCommand(customTaskXml) == @"D:\My Tools\DualFusion\DualFusion.exe" &&
                              ElevatedStartupTask.TryExtractTaskCommand("<invalid") == null &&
                              ElevatedStartupTask.TaskCommandMatchesExe(@"D:\My Tools\DualFusion\DualFusion.exe", @"d:\my tools\dualfusion\DualFusion.exe") &&
                              !ElevatedStartupTask.TaskCommandMatchesExe(@"C:\Old\DualFusion\DualFusion.exe", @"D:\My Tools\DualFusion\DualFusion.exe") &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, true, customTaskXml, @"D:\My Tools\DualFusion\DualFusion.exe") == TaskQueryOutcome.Present &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, true, taskXml, @"D:\My Tools\DualFusion\DualFusion.exe") == TaskQueryOutcome.StalePath &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, false, taskXml, @"D:\My Tools\DualFusion\DualFusion.exe") == TaskQueryOutcome.Disabled &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, true, null, @"D:\My Tools\DualFusion\DualFusion.exe") == TaskQueryOutcome.Error &&
                              ElevatedStartupTask.ClassifyRegisteredTask(true, true, "<broken", @"D:\My Tools\DualFusion\DualFusion.exe") == TaskQueryOutcome.Error &&
                              ElevatedStartupTask.ShouldRunDelayedStartupMaintenance(7, 7, alwaysAdminNow: true) &&
                              !ElevatedStartupTask.ShouldRunDelayedStartupMaintenance(7, 8, alwaysAdminNow: true) &&
                              !ElevatedStartupTask.ShouldRunDelayedStartupMaintenance(7, 7, alwaysAdminNow: false) &&
                              !ElevatedStartupTask.SyncStartupOnElevatedLaunch(@"D:\My Tools\DualFusion\DualFusion.exe", alwaysAdmin: false),
                              "ElevatedStartupTask extracts escaped XML command, distinguishes matching vs stale vs indeterminate XML, and revalidates mutation generation and AlwaysAdmin");

                        // Legacy general.json defaults OnboardingVersion=0 (and v0.4.2 saved 1) so upgrading users see the 3-step OOBE once
                        var legacyGeneral = GeneralOptions.Parse("{\"Silent\":true,\"HudEnabled\":true}");
                        var v1General = GeneralOptions.Parse("{\"OnboardingVersion\":1}");
                        var doneGeneral = GeneralOptions.Parse($"{{\"OnboardingVersion\":{GeneralOptions.CurrentOnboardingVersion}}}");
                        Check(legacyGeneral.OnboardingVersion == 0 &&
                              v1General.OnboardingVersion == 1 &&
                              v1General.OnboardingVersion < GeneralOptions.CurrentOnboardingVersion &&
                              doneGeneral.OnboardingVersion == GeneralOptions.CurrentOnboardingVersion,
                              "GeneralOptions.OnboardingVersion triggers 3-step OOBE for legacy/v1 upgrades and persists current version");

                        // Transport-split Virtual mode check (USB Direct + BT DS5 must resolve Virtual=true on BT for Hardware Test rumble)
                        var splitProf = new Profile { Mode = OutputMode.Direct, BluetoothMode = OutputMode.DS5, Rumble = 80 };
                        var usbResolved = splitProf.ForTransport(bluetooth: false);
                        var btResolved = splitProf.ForTransport(bluetooth: true);
                        Check(!usbResolved.Virtual && btResolved.Virtual && btResolved.Mode == OutputMode.DS5 && btResolved.Rumble == 80,
                              "Profile.ForTransport resolves BT DS5 as Virtual=true even when USB mode is Direct");
                        Check(AudioGuard.TryReadContainerGuidFromRegistry(null) == null && AudioGuard.TryReadContainerGuidFromRegistry("") == null,
                              "AudioGuard.TryReadContainerGuidFromRegistry handles empty devnode safely");
                    }
                    {
                        // Win64 KEYBDINPUT binary layout & scan-code verification (guards against Flags at wrong offset sticking F12 / combos down!)
                        Check(System.Runtime.InteropServices.Marshal.SizeOf<KeyboardOutput.Input>() == 40 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<KeyboardOutput.Input>(nameof(KeyboardOutput.Input.Type)) == 0 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<KeyboardOutput.Input>(nameof(KeyboardOutput.Input.Key)) == 8 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<KeyboardOutput.Input>(nameof(KeyboardOutput.Input.Scan)) == 10 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<KeyboardOutput.Input>(nameof(KeyboardOutput.Input.Flags)) == 12 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<KeyboardOutput.Input>(nameof(KeyboardOutput.Input.Time)) == 16 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<KeyboardOutput.Input>(nameof(KeyboardOutput.Input.ExtraInfo)) == 24,
                              "KeyboardOutput.Input matches exact Win64 INPUT/KEYBDINPUT byte offsets (dwFlags=12, wScan=10)");

                        var f12DnIn = KeyboardOutput.MakeInput(123, true);
                        var f12UpIn = KeyboardOutput.MakeInput(123, false);
                        var leftUpIn = KeyboardOutput.MakeInput(37, false);
                        var prtUpIn = KeyboardOutput.MakeInput(44, false);
                        var muteUpIn = KeyboardOutput.MakeInput(173, false);
                        Check(f12DnIn.Type == 1 && f12DnIn.Key == 123 && f12DnIn.Scan == 0x58 && f12DnIn.Flags == 0u && f12DnIn.Time == 0u &&
                              f12UpIn.Type == 1 && f12UpIn.Key == 123 && f12UpIn.Scan == 0x58 && f12UpIn.Flags == 2u && f12UpIn.Time == 0u &&
                              leftUpIn.Key == 37 && leftUpIn.Scan != 0 && leftUpIn.Flags == 3u &&
                              prtUpIn.Key == 44 && prtUpIn.Scan != 0 && prtUpIn.Flags == 3u &&
                              muteUpIn.Key == 173 && muteUpIn.Flags == 3u,
                              $"KeyboardOutput.MakeInput sets real scan codes & KEYEVENTF_KEYUP/EXTENDEDKEY (F12=0x{f12UpIn.Scan:X2}, flags={f12DnIn.Flags}/{f12UpIn.Flags})");

                        // Win64 MOUSEINPUT layout & rejected-release retention (UIPI must never clear held button ownership!)
                        Check(System.Runtime.InteropServices.Marshal.SizeOf<MouseOutput.MouseInput>() == 40 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<MouseOutput.MouseInput>(nameof(MouseOutput.MouseInput.Type)) == 0 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<MouseOutput.MouseInput>(nameof(MouseOutput.MouseInput.DX)) == 8 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<MouseOutput.MouseInput>(nameof(MouseOutput.MouseInput.DY)) == 12 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<MouseOutput.MouseInput>(nameof(MouseOutput.MouseInput.Data)) == 16 &&
                              (int)System.Runtime.InteropServices.Marshal.OffsetOf<MouseOutput.MouseInput>(nameof(MouseOutput.MouseInput.Flags)) == 20,
                              "MouseOutput.MouseInput matches exact Win64 INPUT/MOUSEINPUT byte offsets");

                        bool allowMouseSend = true;
                        uint lastMouseFlags = 0;
                        using (var mo = new MouseOutput((arr, cnt) =>
                        {
                            if (!allowMouseSend) return 0u;
                            lastMouseFlags = arr[0].Flags;
                            return (uint)cnt;
                        }))
                        {
                            allowMouseSend = false;
                            bool rmbRejected = mo.Submit(0, 0, 0, 0, 2);
                            bool noGhostHeld = !rmbRejected && !mo.HasButtons;
                            allowMouseSend = true;
                            bool lmbPressed = mo.Submit(0, 0, 0, 0, 1);
                            allowMouseSend = false;
                            bool resetBlocked = mo.Reset();
                            bool retainedOnBlock = !resetBlocked && mo.HasButtons && mo.HeldMask == 1;
                            allowMouseSend = true;
                            bool resetRecovered = mo.Reset();
                            Check(noGhostHeld && lmbPressed && retainedOnBlock && resetRecovered && !mo.HasButtons && lastMouseFlags == 0x0004u,
                                  "MouseOutput retains held buttons on UIPI-rejected release and retries cleanly until accepted");
                        }

                        // Independent production retry helpers (TryResetPendingKey / TryResetPendingMouse):
                        // asymmetric deadlines, independent recovery, AND immediate logical disarming during physical retry backoff!
                        bool allowRetryKey = false, allowRetryMouse = false;
                        int keyUpAttempts = 0, replayAfterSuppression = 0;
                        using (var rKo = new KeyboardOutput((vk, dn) =>
                        {
                            if (!dn) { keyUpAttempts++; return allowRetryKey; }
                            if (vk == 65) replayAfterSuppression++;
                            return true;
                        }))
                        using (var rMo = new MouseOutput((arr, cnt) => (arr[0].Flags & 0x0002u) != 0 || allowRetryMouse ? (uint)cnt : 0u))
                        {
                            rKo.SubmitCodes(Array.Empty<int>(), true, out _);
                            rKo.SubmitCodes(new[] { 123 }, true, out _);
                            rMo.Submit(0, 0, 0, 0, 1);
                            long nextKeyRetry = 0, nextMouseRetry = 0;
                            bool keyFail = Engine.TryResetPendingKey(rKo, 1000, ref nextKeyRetry);
                            bool mouseFail = Engine.TryResetPendingMouse(rMo, 1020, ref nextMouseRetry);
                            // Asymmetric recovery: mouse recovers at 1120 ms while key stays backed off until 1100 ms.
                            allowRetryMouse = true;
                            bool keySkippedEarly = Engine.TryResetPendingKey(rKo, 1050, ref nextKeyRetry);
                            int attemptsAfterEarlySkip = keyUpAttempts;
                            // Verify logical disarming happened at 1050 ms even though physical SendInput was skipped:
                            // if suppression ends early and 'A' (65) is already held on resume, it must be blocked until released!
                            allowRetryKey = true;
                            bool keyClearedAtDue = Engine.TryResetPendingKey(rKo, 1100, ref nextKeyRetry);
                            bool mouseSkippedEarly = Engine.TryResetPendingMouse(rMo, 1100, ref nextMouseRetry);
                            bool mouseClearedAtDue = Engine.TryResetPendingMouse(rMo, 1120, ref nextMouseRetry);
                            // Also prove disarming during backoff blocks a held code on premature resume before retry deadline:
                            allowRetryKey = false;
                            rKo.SubmitCodes(Array.Empty<int>(), true, out _); // arm on neutral
                            rKo.SubmitCodes(new[] { 123 }, true, out _);      // press F12
                            long disarmDeadline = 2100;
                            Engine.TryResetPendingKey(rKo, 2050, ref disarmDeadline); // skipped SendInput, MUST still Disarm!
                            allowRetryKey = true;
                            rKo.SubmitCodes(new[] { 65 }, true, out _);       // 'A' already held on resume -> must block 'A' while releasing F12!
                            Check(!keyFail && !mouseFail && !keySkippedEarly && attemptsAfterEarlySkip == 1 &&
                                  keyClearedAtDue && nextKeyRetry == 0 && !rKo.HasHeldKeys &&
                                  !mouseSkippedEarly && mouseClearedAtDue && nextMouseRetry == 0 && !rMo.HasButtons &&
                                  replayAfterSuppression == 0,
                                  "Engine.TryResetPendingKey/Mouse enforce independent backoff, asymmetric recovery, and logical disarming during backoff");
                        }

                        // P1 recovery regression: dual-function tap/hold source pressed DURING dangling-release barrier or suppression
                        // must NOT fire short-tap OR long-hold on recovery until physically released, then fresh press works cleanly (Direct & Virtual)!
                        {
                            var barProf = new Profile { Mode = OutputMode.Direct, HoldMs = 400 };
                            barProf.HybridKeys[8] = KeyboardOutput.PresetWinScreenshot;   // Create short tap -> screenshot
                            barProf.HoldHybridKeys[8] = KeyboardOutput.PresetNvidiaReplay; // Create long hold -> replay
                            var fBase = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false);
                            var fCreate = fBase with { Bits = 1 << 8 };

                            // Direct mode: Create pressed while barrier suppresses EvaluateShortcutsOnly -> recovers while still held
                            var dBarMap = new Mapper();
                            dBarMap.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                            var dOnResume = dBarMap.EvaluateShortcutsOnly(fCreate, barProf, 0.016).ToArray();
                            var dOnRelease = dBarMap.EvaluateShortcutsOnly(fBase, barProf, 0.016).ToArray();
                            // Also test holding past 400 ms after recovery -> still zero hold fire!
                            dBarMap.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                            int dLongHoldFires = 0;
                            for (int step = 0; step < 12; step++)
                                dLongHoldFires += dBarMap.EvaluateShortcutsOnly(fCreate, barProf, 0.050).Count;
                            dBarMap.EvaluateShortcutsOnly(fBase, barProf, 0.016);
                            // Fresh press + short release fires PresetWinScreenshot cleanly!
                            dBarMap.EvaluateShortcutsOnly(fCreate, barProf, 0.016);
                            var dFreshTap = dBarMap.EvaluateShortcutsOnly(fBase, barProf, 0.016).ToArray();
                            Check(dOnResume.Length == 0 && dOnRelease.Length == 0 && dLongHoldFires == 0 &&
                                  dFreshTap.Length == 1 && dFreshTap[0] == KeyboardOutput.PresetWinScreenshot,
                                  "Direct mode suppresses dual-function tap/hold pressed during dangling-release barrier until physical release");

                            // Virtual mode: Create pressed during suppressShortcuts=true (t=100ms), recovers at t=150ms while held, releases at t=180ms
                            var vBarProf = new Profile { Mode = OutputMode.XInput, HoldMs = 400 };
                            vBarProf.HybridKeys[8] = KeyboardOutput.PresetWinScreenshot;
                            vBarProf.HoldHybridKeys[8] = KeyboardOutput.PresetNvidiaReplay;
                            var vBarMap = new Mapper();
                            vBarMap.Apply(fCreate, vBarProf, 0.016, suppressShortcuts: true);
                            int vDuringBarrier = vBarMap.ActiveKeyCodes.Count;
                            vBarMap.Apply(fCreate, vBarProf, 0.016, suppressShortcuts: false);
                            int vOnRecover = vBarMap.ActiveKeyCodes.Count;
                            vBarMap.Apply(fBase, vBarProf, 0.016, suppressShortcuts: false);
                            int vOnRelease = vBarMap.ActiveKeyCodes.Count;
                            // Also test holding past 400 ms after ArmShortcutSuppressionOnResume() (when barrier cleared before first Apply)
                            vBarMap.ArmShortcutSuppressionOnResume();
                            int vLongHoldFires = 0;
                            for (int step = 0; step < 12; step++)
                            {
                                vBarMap.Apply(fCreate, vBarProf, 0.050, suppressShortcuts: false);
                                vLongHoldFires += vBarMap.ActiveKeyCodes.Count;
                            }
                            vBarMap.Apply(fBase, vBarProf, 0.016, suppressShortcuts: false);
                            // Fresh press + short release fires PresetWinScreenshot cleanly!
                            vBarMap.Apply(fCreate, vBarProf, 0.016, suppressShortcuts: false);
                            vBarMap.Apply(fBase, vBarProf, 0.016, suppressShortcuts: false);
                            var vFreshTap = vBarMap.ActiveKeyCodes.ToArray();
                            Check(vDuringBarrier == 0 && vOnRecover == 0 && vOnRelease == 0 && vLongHoldFires == 0 &&
                                  vFreshTap.Length == 1 && vFreshTap[0] == KeyboardOutput.PresetWinScreenshot,
                                  "Virtual mode suppresses dual-function tap/hold held across dangling-release barrier until physical release");

                            // Round 4 P1 #2 + Round 5 P2 #1: L2/R2 analog triggers (both normal 3% deadzone 200->130->0 AND Rapid Trigger 200->185->200->0)
                            // must remain suppressed until physical return to analog neutral!
                            var l2Prof = new Profile { Mode = OutputMode.XInput, Trigger = 3, HoldMs = 400 };
                            l2Prof.HybridKeys[14] = KeyboardOutput.PresetSteamScreenshot; // L2 tap -> F12
                            l2Prof.HoldHybridKeys[14] = KeyboardOutput.PresetNvidiaReplay; // L2 hold -> Alt+F10
                            var l2Map = new Mapper();
                            l2Map.Apply(fBase with { Bits = 1 << 14, LT = 200 }, l2Prof, 0.016, suppressShortcuts: true);
                            l2Map.Apply(fBase with { Bits = 1 << 14, LT = 130 }, l2Prof, 0.016, suppressShortcuts: false); // adjusted=126 < 128, raw=130 >= 128!
                            int l2Mid = l2Map.ActiveKeyCodes.Count;
                            l2Map.Apply(fBase with { Bits = 0, LT = 0 }, l2Prof, 0.016, suppressShortcuts: false);
                            int l2Rel = l2Map.ActiveKeyCodes.Count;
                            bool l2ClearedNeutral = !l2Map.HasSuppressedShortcuts;
                            // Fresh L2 pull (200) + release (0) fires F12 tap cleanly
                            l2Map.Apply(fBase with { Bits = 1 << 14, LT = 200 }, l2Prof, 0.016, suppressShortcuts: false);
                            l2Map.Apply(fBase with { Bits = 0, LT = 0 }, l2Prof, 0.016, suppressShortcuts: false);
                            var l2Fresh = l2Map.ActiveKeyCodes.ToArray();
                            Check(l2Mid == 0 && l2Rel == 0 && l2ClearedNeutral && l2Fresh.Length == 1 && l2Fresh[0] == KeyboardOutput.PresetSteamScreenshot,
                                  "Virtual L2/R2 analog partial release (200->130->0) cannot escape suppression and clears HasSuppressedShortcuts on neutral");

                            var l2RtProf = new Profile { Mode = OutputMode.XInput, Trigger = 3, RapidTrigger = true, HoldMs = 400 };
                            l2RtProf.HybridKeys[14] = KeyboardOutput.PresetSteamScreenshot;
                            l2RtProf.HoldHybridKeys[14] = KeyboardOutput.PresetNvidiaReplay;
                            var l2RtMap = new Mapper();
                            l2RtMap.Apply(fBase with { Bits = 1 << 14, LT = 200 }, l2RtProf, 0.016, suppressShortcuts: true);
                            l2RtMap.Apply(fBase with { Bits = 1 << 14, LT = 185 }, l2RtProf, 0.016, suppressShortcuts: false); // Rapid Trigger drops digital state while still analog-held
                            l2RtMap.Apply(fBase with { Bits = 1 << 14, LT = 200 }, l2RtProf, 0.016, suppressShortcuts: false); // Rapid Trigger re-activates before neutral -> MUST stay suppressed!
                            l2RtMap.Apply(fBase with { Bits = 0, LT = 0 }, l2RtProf, 0.016, suppressShortcuts: false);
                            int l2RtSupFires = l2RtMap.ActiveKeyCodes.Count;
                            bool l2RtCleared = !l2RtMap.HasSuppressedShortcuts;
                            l2RtMap.Apply(fBase with { Bits = 1 << 14, LT = 200 }, l2RtProf, 0.016, suppressShortcuts: false);
                            l2RtMap.Apply(fBase with { Bits = 0, LT = 0 }, l2RtProf, 0.016, suppressShortcuts: false);
                            var l2RtFresh = l2RtMap.ActiveKeyCodes.ToArray();
                            Check(l2RtSupFires == 0 && l2RtCleared && l2RtFresh.Length == 1 && l2RtFresh[0] == KeyboardOutput.PresetSteamScreenshot,
                                  "Rapid Trigger retains suppression across 200->185->200 oscillation until physical analog neutral");

                            // Round 4 P2 #1: Virtual TouchMouse tap pulse and held physical click cannot survive suppression into recovery
                            var tmSupProf = new Profile { Mode = OutputMode.DS5, TouchMouse = true, TouchTapClick = true };
                            var tmSupMap = new Mapper();
                            // Tap completes during suppression -> zero click on recovery
                            tmSupMap.Apply(fBase with { Finger = 1, TouchX = 500, TouchY = 500 }, tmSupProf, 0.016, suppressShortcuts: true);
                            tmSupMap.Apply(fBase with { Finger = 1, TouchX = 500, TouchY = 500 }, tmSupProf, 0.030, suppressShortcuts: true);
                            tmSupMap.Apply(fBase, tmSupProf, 0.016, suppressShortcuts: true);
                            var tmAfterTapRecover = tmSupMap.Apply(fBase, tmSupProf, 0.010, suppressShortcuts: false);
                            // Touch begins during suppression and lifts after recovery -> disqualified, zero click
                            tmSupMap.Apply(fBase with { Finger = 2, TouchX = 500, TouchY = 500 }, tmSupProf, 0.016, suppressShortcuts: true);
                            tmSupMap.Apply(fBase with { Finger = 2, TouchX = 500, TouchY = 500 }, tmSupProf, 0.030, suppressShortcuts: false);
                            var tmAfterSpanLift = tmSupMap.Apply(fBase, tmSupProf, 0.016, suppressShortcuts: false);
                            // Physical touchpad click held across suppression -> zero button-down until released and freshly pressed
                            tmSupMap.Apply(fBase with { Bits = 1 << 17, Finger = 3, TouchX = 500, TouchY = 500 }, tmSupProf, 0.016, suppressShortcuts: true);
                            var tmHeldClickRecover = tmSupMap.Apply(fBase with { Bits = 1 << 17, Finger = 3, TouchX = 500, TouchY = 500 }, tmSupProf, 0.016, suppressShortcuts: false);
                            tmSupMap.Apply(fBase, tmSupProf, 0.016, suppressShortcuts: false);
                            var tmFreshClick = tmSupMap.Apply(fBase with { Bits = 1 << 17, Finger = 4, TouchX = 500, TouchY = 500 }, tmSupProf, 0.016, suppressShortcuts: false);
                            Check(tmAfterTapRecover.MouseButtons == 0 && tmAfterSpanLift.MouseButtons == 0 &&
                                  tmHeldClickRecover.MouseButtons == 0 && tmFreshClick.MouseButtons == 1,
                                  "Virtual TouchMouse suppresses taps and held physical clicks across suppression until fresh press");

                            // Round 4 P2 #2: Mixed-layer binding (Square = gamepad, Shift+Square = F12) keeps gamepad Square live during suppression while suppressing Shift+Square F12
                            var mixProf = new Profile { Mode = OutputMode.XInput, Shift = 10 + 1 }; // L1 Shift
                            mixProf.AltHybridKeys[0] = KeyboardOutput.PresetSteamScreenshot; // L1 + Square -> F12
                            var mixMap = new Mapper();
                            var mixDuringSq = mixMap.Apply(fBase with { Bits = 1 << 0 }, mixProf, 0.016, suppressShortcuts: true);
                            var mixDuringShiftSq = mixMap.Apply(fBase with { Bits = (1 << 0) | (1 << 10) }, mixProf, 0.016, suppressShortcuts: true);
                            int mixSupF12During = mixMap.ActiveKeyCodes.Count;
                            // Recover while Square is STILL held: gamepad Square works, Shift+Square F12 remains suppressed until Square releases!
                            var mixRecoverSq = mixMap.Apply(fBase with { Bits = 1 << 0 }, mixProf, 0.016, suppressShortcuts: false);
                            mixMap.Apply(fBase with { Bits = (1 << 0) | (1 << 10) }, mixProf, 0.016, suppressShortcuts: false);
                            int mixSupF12Held = mixMap.ActiveKeyCodes.Count;
                            mixMap.Apply(fBase, mixProf, 0.016, suppressShortcuts: false);
                            mixMap.Apply(fBase with { Bits = (1 << 0) | (1 << 10) }, mixProf, 0.016, suppressShortcuts: false);
                            var mixFreshF12 = mixMap.ActiveKeyCodes.ToArray();
                            Check(mixDuringSq.Buttons != 0 && mixSupF12During == 0 && mixRecoverSq.Buttons != 0 &&
                                  mixSupF12Held == 0 && mixFreshF12.Length == 1 && mixFreshF12[0] == KeyboardOutput.PresetSteamScreenshot &&
                                  !dBarMap.HasSuppressedShortcuts && !vBarMap.HasSuppressedShortcuts && !mixMap.HasSuppressedShortcuts,
                                  "Mixed-layer Virtual binding preserves gamepad normal layer during suppression while gating Shift shortcut until release");

                            // Round 5 P1 #1: Mixed-layer gamepad tap+hold (Square=Gamepad 3, Hold=1, Shift+Square=F12) must freeze its tap target
                            // from the press itself so neither a simultaneous Shift press on release nor a Shift press on the next frame can emit F12!
                            var mixHoldProf = new Profile { Mode = OutputMode.XInput, Shift = 10 + 1, HoldMs = 400 };
                            mixHoldProf.Keys[0] = 3;
                            mixHoldProf.Hold[0] = 1;
                            mixHoldProf.AltHybridKeys[0] = KeyboardOutput.PresetSteamScreenshot;
                            var mixHoldMap = new Mapper();
                            mixHoldMap.Apply(fBase with { Bits = 1 << 0 }, mixHoldProf, 0.016, suppressShortcuts: true);
                            mixHoldMap.Apply(fBase with { Bits = 1 << 0 }, mixHoldProf, 0.016, suppressShortcuts: false);
                            var mixHoldRelOut = mixHoldMap.Apply(fBase, mixHoldProf, 0.016, suppressShortcuts: false); // tap pulse starts (gamepad 3)
                            var mixHoldShiftNext = mixHoldMap.Apply(fBase with { Bits = 1 << 10 }, mixHoldProf, 0.016, suppressShortcuts: false); // L1 pressed while tap pulse active!
                            int mixHoldF12Leak = mixHoldMap.ActiveKeyCodes.Count;
                            // Also test releasing Square on the EXACT same frame L1 is pressed: still gamepad 3, ZERO F12!
                            mixHoldMap.Apply(fBase, mixHoldProf, 0.060, suppressShortcuts: false);
                            mixHoldMap.Apply(fBase with { Bits = 1 << 0 }, mixHoldProf, 0.016, suppressShortcuts: true);
                            mixHoldMap.Apply(fBase with { Bits = 1 << 0 }, mixHoldProf, 0.016, suppressShortcuts: false);
                            var mixHoldSimul = mixHoldMap.Apply(fBase with { Bits = 1 << 10 }, mixHoldProf, 0.016, suppressShortcuts: false);
                            int mixHoldSimulLeak = mixHoldMap.ActiveKeyCodes.Count;
                            Check((mixHoldRelOut.Buttons & 0x4000) != 0 && (mixHoldShiftNext.Buttons & 0x4000) != 0 && mixHoldF12Leak == 0 &&
                                  (mixHoldSimul.Buttons & 0x4000) != 0 && mixHoldSimulLeak == 0,
                                  "Mixed-layer gamepad tap pulse freezes its destination and never transmutes into Shift shortcut F12 on simultaneous or subsequent Shift press");
                        }

                        // Session teardown dangling key/mouse capture & background retry (plus cross-session barrier & short-lived ownership reconciliation)
                        using (var dEng = new Engine(autoStart: false))
                        {
                            using (var dKo = new KeyboardOutput((_, dn) => dn)) // rejects all key-up
                            using (var dMo = new MouseOutput((arr, cnt) => (arr[0].Flags & 0x0002u) != 0 ? (uint)cnt : 0u)) // rejects LMB up
                            {
                                dKo.SubmitCodes(Array.Empty<int>(), true, out _);
                                dKo.SubmitCodes(new[] { 123, 18 }, true, out _); // F12 + Alt held
                                dMo.Submit(0, 0, 0, 0, 1); // LMB held
                                dEng.CaptureDanglingInputs(dKo, dMo);
                                Check(!dKo.HasHeldKeys && !dMo.HasButtons && dEng.HasDanglingInputs,
                                      "Engine.CaptureDanglingInputs drains stuck keys/mouse on teardown so Dispose does not lose ownership");
                            }
                            var bgKeys = new List<int>();
                            uint bgMouseFlags = 0;
                            bool failAttempt = dEng.RetryDanglingInputs(1000, keyWriter: (_, _) => false, mouseWriter: (_, _) => 0u);
                            // Simulate a short-lived press + release of F12 INSIDE the 150 ms backoff window:
                            // active-session ownership must reconcile BEFORE backoff so F12 is never sent a stale key-up at 1150 ms!
                            using (var shortKo = new KeyboardOutput((_, _) => true))
                            {
                                shortKo.SubmitCodes(Array.Empty<int>(), true, out _);
                                shortKo.SubmitCodes(new[] { 123 }, true, out _); // holds F12 at 1050 ms
                                bool backoffWithActive = dEng.RetryDanglingInputs(1050, activeKeys: shortKo,
                                    keyWriter: (vk, _) => { bgKeys.Add(vk); return true; }, mouseWriter: (_, c) => (uint)c);
                                shortKo.SubmitCodes(Array.Empty<int>(), true, out _); // releases F12 at 1095 ms BEFORE retry deadline!
                                Check(!backoffWithActive && bgKeys.Count == 0 && dEng.HasDanglingInputs,
                                      "RetryDanglingInputs enforces 150 ms backoff while reconciling short-lived active ownership before deadline");
                            }
                            bool recovered = dEng.RetryDanglingInputs(1150,
                                keyWriter: (vk, dn) => { if (!dn) bgKeys.Add(vk); return true; },
                                mouseWriter: (arr, c) => { bgMouseFlags = arr[0].Flags; return (uint)c; });
                            Check(!failAttempt && recovered && !dEng.HasDanglingInputs && dEng.HasPendingRecoverySuppress &&
                                  bgKeys.Count == 1 && bgKeys[0] == 18 && bgMouseFlags == 0x0004u &&
                                  dEng.ConsumePendingRecoverySuppress() && !dEng.HasPendingRecoverySuppress,
                                  "Engine.RetryDanglingInputs releases remaining Alt + LMB cleanly, retains recovery-rearm across session gap, and never emits stale F12 up");
                        }

                        // Keyboard-mode idle watchdog eligibility matches live ProcessFrame (global profile allows pointer even when ForegroundPid == 0,
                        // allows DualFusion self-window clicks & keys unless hotkey capture or hardware diagnostics suppress keyboard keys,
                        // keeps app-scoped profiles isolated from DualFusion itself, and enforces dangling-release barrier).
                        var (kbUnmGlobal, msUnmGlobal) = Engine.KeyboardWatchdogEligibility("", matched: false, suppressed: false, hasDangling: false);
                        var (kbUnmScoped, msUnmScoped) = Engine.KeyboardWatchdogEligibility("game.exe", matched: false, suppressed: false, hasDangling: false);
                        var (kbDang, msDang) = Engine.KeyboardWatchdogEligibility("", matched: true, suppressed: false, hasDangling: true);
                        var (kbSelfNorm, msSelfNorm) = Engine.KeyboardWatchdogEligibility("", matched: true, suppressed: false, hasDangling: false, suppressSelfKeys: false);
                        var (kbSelfCap, msSelfCap) = Engine.KeyboardWatchdogEligibility("", matched: true, suppressed: false, hasDangling: false, suppressSelfKeys: true);
                        bool resolveCalledForSelf = false;
                        bool matchGlobalSelf = Engine.IsKeyboardForegroundMatched("", 4242, 4242, _ => { resolveCalledForSelf = true; return @"C:\DualFusion.exe"; });
                        bool matchGlobalNone = Engine.IsKeyboardForegroundMatched("", 0, 4242, _ => @"C:\DualFusion.exe");
                        bool matchGlobalExt = Engine.IsKeyboardForegroundMatched("", 9001, 4242, _ => @"C:\Windows\explorer.exe");
                        bool matchScopedSelf = Engine.IsKeyboardForegroundMatched(@"C:\Games\Game.exe", 4242, 4242, _ => { resolveCalledForSelf = true; return @"C:\Games\Game.exe"; });
                        bool matchScopedHit = Engine.IsKeyboardForegroundMatched(@"C:\Games\Game.exe", 9001, 4242, _ => @"c:\games\game.exe");
                        bool matchScopedMiss = Engine.IsKeyboardForegroundMatched(@"C:\Games\Game.exe", 9002, 4242, _ => @"C:\Windows\notepad.exe");
                        Check(!kbUnmGlobal && msUnmGlobal && !kbUnmScoped && !msUnmScoped && !kbDang && !msDang &&
                              kbSelfNorm && msSelfNorm && !kbSelfCap && msSelfCap &&
                              matchGlobalSelf && !matchGlobalNone && matchGlobalExt &&
                              !matchScopedSelf && !resolveCalledForSelf && matchScopedHit && !matchScopedMiss,
                              "Engine keyboard foreground matching & watchdog eligibility keep global UI clicks/keys live while guarding capture/diagnostics and app-scoped isolation");

                        // Lock-free Engine keyboard capture ref-count guard (nested + idempotent double-dispose)
                        // and shared ShouldSuppressSelfKeyboard predicate (zero native probe when idle, guards Hardware Test only when self foreground)
                        {
                            Check(!Engine.IsKeyboardCaptureActive, "Engine.IsKeyboardCaptureActive defaults to false");
                            var cap1 = Engine.EnterKeyboardCapture();
                            var cap2 = Engine.EnterKeyboardCapture();
                            bool activeNested = Engine.IsKeyboardCaptureActive;
                            cap1.Dispose();
                            cap1.Dispose(); // double-dispose must NOT decrement twice
                            bool stillActiveAfterDoubleDispose = Engine.IsKeyboardCaptureActive;
                            cap2.Dispose();
                            int fgProbes = 0;
                            bool supIdle = Engine.ShouldSuppressSelfKeyboard(false, false, () => { fgProbes++; return true; });
                            bool supCap = Engine.ShouldSuppressSelfKeyboard(true, false, () => { fgProbes++; return false; });
                            int fgProbesBeforeDiag = fgProbes;
                            bool supDiagSelf = Engine.ShouldSuppressSelfKeyboard(false, true, () => { fgProbes++; return true; });
                            bool supDiagExt = Engine.ShouldSuppressSelfKeyboard(false, true, () => { fgProbes++; return false; });
                            Check(activeNested && stillActiveAfterDoubleDispose && !Engine.IsKeyboardCaptureActive &&
                                  !supIdle && supCap && fgProbesBeforeDiag == 0 && supDiagSelf && !supDiagExt && fgProbes == 2,
                                  "Engine.EnterKeyboardCapture and ShouldSuppressSelfKeyboard guard capture/Hardware Test with zero idle probes");
                        }

                        // Independent keyboard vs mouse-button gating, digital stick neutral rearming, bare Win hold, Alt+Tab & owned-key FireCombo
                        {
                            var kbSelfProf = new Profile { Mode = OutputMode.Keyboard };
                            kbSelfProf.ApplyDesktopKeyboardPreset();
                            kbSelfProf.KeyboardKeys[8] = 91;                           // Create -> Win
                            kbSelfProf.KeyboardKeys[10] = KeyboardOutput.PresetAltTab; // L1 -> Alt+Tab
                            var fZero = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false);
                            var emitted = new List<(int vk, bool down)>();
                            using var koSplit = new KeyboardOutput((vk, dn) => { emitted.Add((vk, dn)); return true; });

                            // After Reset() (focus transition into DualFusion), held Cross (LMB) must stay blocked until released
                            koSplit.Submit(fZero with { Bits = 1 << 1 }, kbSelfProf, allowKeys: true, allowMouseButtons: true, out byte blockedLmb);
                            koSplit.Submit(fZero, kbSelfProf, allowKeys: true, allowMouseButtons: true, out byte clearLmb);
                            koSplit.Submit(fZero with { Bits = (1 << 1) | (1 << 0) }, kbSelfProf, allowKeys: true, allowMouseButtons: true, out byte bothLmb);
                            bool spaceDownSent = emitted.Count == 1 && emitted[0] == (32, true) && koSplit.IsKeyHeld(32);

                            // Entering capture/diagnostics (allowKeys=false, allowMouseButtons=true): Space releases immediately while LMB stays live
                            bool capStepOk = koSplit.Submit(fZero with { Bits = (1 << 1) | (1 << 0) }, kbSelfProf, allowKeys: false, allowMouseButtons: true, out byte capLmb);
                            bool spaceReleasedDuringCap = emitted.Count == 2 && emitted[1] == (32, false) && !koSplit.HasHeldKeys;

                            // Leaving capture while Space is still held: Space MUST stay disarmed/blocked until released, while LMB remains uninterrupted
                            koSplit.Submit(fZero with { Bits = (1 << 1) | (1 << 0) }, kbSelfProf, allowKeys: true, allowMouseButtons: true, out byte resumeLmb);
                            bool noSpaceReplay = emitted.Count == 2 && !koSplit.HasHeldKeys;
                            koSplit.Submit(fZero with { Bits = 1 << 1 }, kbSelfProf, allowKeys: true, allowMouseButtons: true, out byte holdLmbOnly);
                            koSplit.Submit(fZero with { Bits = (1 << 1) | (1 << 0) }, kbSelfProf, allowKeys: true, allowMouseButtons: true, out byte freshSpaceLmb);
                            bool freshSpaceFired = emitted.Count == 3 && emitted[2] == (32, true);

                            // Bare Win (91) continuous hold & Alt+Tab rising-edge atomic chord
                            emitted.Clear();
                            koSplit.Submit(fZero, kbSelfProf, true, true, out _);
                            emitted.Clear();
                            koSplit.Submit(fZero with { Bits = 1 << 8 }, kbSelfProf, true, true, out _);
                            koSplit.Submit(fZero with { Bits = 1 << 8 }, kbSelfProf, true, true, out _); // hold does not re-send down
                            koSplit.Submit(fZero, kbSelfProf, true, true, out _);
                            bool winHoldOk = emitted.Count == 2 && emitted[0] == (91, true) && emitted[1] == (91, false);

                            emitted.Clear();
                            koSplit.Submit(fZero with { Bits = 1 << 10 }, kbSelfProf, true, true, out _);
                            koSplit.Submit(fZero with { Bits = 1 << 10 }, kbSelfProf, true, true, out _); // held does not re-fire
                            koSplit.Reset(); // simulated focus switch after Alt+Tab
                            koSplit.Submit(fZero with { Bits = 1 << 10 }, kbSelfProf, true, true, out _); // still held across switch -> must NOT double-bounce!
                            bool altTabOk = emitted.Count == 4 &&
                                emitted[0] == (18, true) && emitted[1] == (9, true) &&
                                emitted[2] == (9, false) && emitted[3] == (18, false);

                            // Digital stick WASD/Arrows neutral rearming across Reset() and capture (L-stick held blocked while R-stick stays live)
                            var stickProf = new Profile { Mode = OutputMode.Keyboard, KeyboardLeftStick = StickKeyboardMode.Wasd, KeyboardRightStick = StickKeyboardMode.Arrows };
                            stickProf.KeyboardKeys[1] = 1; // Cross -> LMB
                            var stickEv = new List<(int vk, bool down)>();
                            using var koStick = new KeyboardOutput((vk, dn) => { stickEv.Add((vk, dn)); return true; });
                            koStick.Submit(fZero, stickProf, true, true, out _);
                            koStick.Submit(fZero with { LY = 10 }, stickProf, true, true, out _); // W down
                            koStick.Reset(); // simulated focus change while L-stick stays pushed forward
                            stickEv.Clear();
                            koStick.Submit(fZero with { LY = 10 }, stickProf, true, true, out _); // still deflected -> blocked
                            koStick.Submit(fZero with { LX = 245, LY = 10, RX = 245 }, stickProf, true, true, out _); // L-stick still deflected (blocked), R-stick newly pushed -> Right Arrow!
                            bool rStickUnblocked = stickEv.Count == 1 && stickEv[0] == (39, true) && !koStick.IsKeyHeld('W') && !koStick.IsKeyHeld('D');
                            koStick.Submit(fZero with { RX = 245 }, stickProf, true, true, out _); // L-stick returns inside threshold
                            koStick.Submit(fZero with { LY = 10, RX = 245 }, stickProf, true, true, out _); // fresh L-stick push -> W fires
                            bool lStickRearmed = stickEv.Count == 2 && stickEv[1] == ('W', true);
                            // Capture (allowKeys=false, allowMouseButtons=true) releases W & blocks replay until L-stick centers while keeping LMB live
                            koStick.Submit(fZero with { LY = 10, Bits = 1 << 1 }, stickProf, allowKeys: false, allowMouseButtons: true, out byte stickCapMb);
                            stickEv.Clear();
                            koStick.Submit(fZero with { LY = 10, Bits = 1 << 1 }, stickProf, allowKeys: true, allowMouseButtons: true, out byte stickResMb);
                            bool stickNoReplayAfterCap = stickCapMb == 1 && stickResMb == 1 && stickEv.Count == 0 && !koStick.HasHeldKeys;

                            // Owned primary key + combo (held D + Win+D, held Tab + Alt+Tab, held Win + Win+Tab, plus partial-failure ownership safety)
                            var ownedComboEv = new List<(int vk, bool down)>();
                            using var koOwnedCombo = new KeyboardOutput((vk, dn) => { ownedComboEv.Add((vk, dn)); return true; });
                            int cWinD = KeyboardOutput.Pack('D', win: true);
                            int cAltTab = KeyboardOutput.PresetAltTab;
                            int cWinTab = KeyboardOutput.PresetWinTab;
                            int[] noCodes = Array.Empty<int>();
                            koOwnedCombo.SubmitCodes(noCodes, true, true, out _);
                            koOwnedCombo.SubmitCodes((int[])['D'], true, true, out _);
                            ownedComboEv.Clear();
                            koOwnedCombo.SubmitCodes((int[])['D', cWinD], true, true, out _); // must send Win↓, D↓, Win↑ (NOT bare Win↓ Win↑!) and keep D held
                            bool heldDWinDOk = ownedComboEv.Count == 3 &&
                                ownedComboEv[0] == (91, true) && ownedComboEv[1] == ('D', true) && ownedComboEv[2] == (91, false) &&
                                koOwnedCombo.IsKeyHeld('D');
                            koOwnedCombo.SubmitCodes(noCodes, true, true, out _);
                            koOwnedCombo.SubmitCodes((int[])[9], true, true, out _);
                            ownedComboEv.Clear();
                            koOwnedCombo.SubmitCodes((int[])[9, cAltTab], true, true, out _); // Alt↓, Tab↓, Alt↑ while preserving Tab
                            bool heldTabAltTabOk = ownedComboEv.Count == 3 &&
                                ownedComboEv[0] == (18, true) && ownedComboEv[1] == (9, true) && ownedComboEv[2] == (18, false) &&
                                koOwnedCombo.IsKeyHeld(9);
                            koOwnedCombo.SubmitCodes(noCodes, true, true, out _);
                            koOwnedCombo.SubmitCodes((int[])[91], true, true, out _);
                            ownedComboEv.Clear();
                            koOwnedCombo.SubmitCodes((int[])[91, cWinTab], true, true, out _); // Tab↓, Tab↑ while preserving Win
                            bool heldWinWinTabOk = ownedComboEv.Count == 2 &&
                                ownedComboEv[0] == (9, true) && ownedComboEv[1] == (9, false) &&
                                koOwnedCombo.IsKeyHeld(91);
                            koOwnedCombo.SubmitCodes(noCodes, true, true, out _);

                            // Partial failure during held D + Win+D (Win↑ fails on step 3): never release pre-owned D, retain only Win for retry
                            int partialStep = 0;
                            var partialEv = new List<(int vk, bool down)>();
                            using var koOwnedFail = new KeyboardOutput((vk, dn) =>
                            {
                                if (partialStep > 0)
                                {
                                    partialStep++;
                                    if (partialStep is 4 or 5) return false; // fail Win↑ and its immediate retry
                                }
                                partialEv.Add((vk, dn));
                                return true;
                            });
                            koOwnedFail.SubmitCodes(noCodes, true, true, out _);
                            koOwnedFail.SubmitCodes((int[])['D'], true, true, out _);
                            partialEv.Clear();
                            partialStep = 1;
                            bool ownedPartialOk = koOwnedFail.SubmitCodes((int[])['D', cWinD], true, true, out _);
                            bool dNotPrematurelyReleased = !ownedPartialOk && koOwnedFail.IsKeyHeld('D') && koOwnedFail.IsKeyHeld(91) &&
                                !partialEv.Contains(('D', false));
                            partialStep = 0;
                            koOwnedFail.Reset();

                            // SubmitCodes independent gating (Virtual/Direct hybrid keys during capture)
                            var hybridEv = new List<(int vk, bool down)>();
                            using var koHybridSplit = new KeyboardOutput((vk, dn) => { hybridEv.Add((vk, dn)); return true; });
                            int[] lmbAndSpace = [1, 32];
                            koHybridSplit.SubmitCodes(noCodes, allowKeys: true, allowMouseButtons: true, out _);
                            koHybridSplit.SubmitCodes(lmbAndSpace, allowKeys: true, allowMouseButtons: true, out byte hMb1);
                            koHybridSplit.SubmitCodes(lmbAndSpace, allowKeys: false, allowMouseButtons: true, out byte hMbCap);
                            koHybridSplit.SubmitCodes(lmbAndSpace, allowKeys: true, allowMouseButtons: true, out byte hMbResume);
                            bool hybridSplitOk = hMb1 == 1 && hMbCap == 1 && hMbResume == 1 &&
                                hybridEv.Count == 2 && hybridEv[0] == (32, true) && hybridEv[1] == (32, false);

                            // Failed release while allowKeys=false must zero mouseButtons and return false (even with simultaneous touchpad click)
                            bool failRelease = false;
                            using var koFail = new KeyboardOutput((_, dn) => dn || !failRelease);
                            koFail.Submit(fZero, kbSelfProf, true, true, out _);
                            koFail.Submit(fZero with { Bits = (1 << 1) | (1 << 0) }, kbSelfProf, true, true, out _);
                            failRelease = true;
                            bool failCapOk = koFail.Submit(fZero with { Bits = (1 << 1) | (1 << 0) | (1 << 17) }, kbSelfProf, allowKeys: false, allowMouseButtons: true, out byte failCapMb);
                            failRelease = false;
                            koFail.Reset();

                            // Touchpad physical click held across Keyboard-mode focus reset must NOT replay on ApplyPointerOnly
                            var ptrMapper = new Mapper();
                            ptrMapper.ResetTransientState(preserveFingerLock: false, suppressHeldOnResume: true);
                            var ptrHeldAfterReset = ptrMapper.ApplyPointerOnly(fZero with { Bits = 1 << 17, Finger = 1, TouchX = 500, TouchY = 500 }, kbSelfProf, 0.008);
                            var ptrReleased = ptrMapper.ApplyPointerOnly(fZero, kbSelfProf, 0.008);
                            var ptrFreshClick = ptrMapper.ApplyPointerOnly(fZero with { Bits = 1 << 17, Finger = 2, TouchX = 500, TouchY = 500 }, kbSelfProf, 0.008);
                            bool ptrNoReplay = ptrHeldAfterReset.MouseButtons == 0 && ptrReleased.MouseButtons == 0 && ptrFreshClick.MouseButtons == 1;

                            // Virtual-mode Mapper.Apply suppressKeyboardShortcuts + ArmKeyboardShortcutSuppressionOnResume:
                            // blocks deferred tap/hold/swipe replay after capture while keeping mixed LMB/RMB, TouchMouse, and gamepad destinations live!
                            var vCapProf = new Profile { Mode = OutputMode.XInput, HoldMs = 400, TouchMouse = true };
                            vCapProf.HybridKeys[8] = KeyboardOutput.PresetAltTab;            // Create short -> Alt+Tab
                            vCapProf.HoldHybridKeys[8] = KeyboardOutput.Pack(115, alt: true); // Create hold -> Alt+F4
                            vCapProf.HybridKeys[1] = 1;                                      // Cross short -> LMB
                            vCapProf.HoldHybridKeys[1] = KeyboardOutput.Pack(115, alt: true); // Cross hold -> Alt+F4 (mixed: LMB tap must stay live!)
                            vCapProf.HoldHybridKeys[0] = 91;                                 // Square short -> Gamepad X (0x4000), Square hold -> Win (mixed: X tap must stay live!)
                            vCapProf.HybridKeys[2] = KeyboardOutput.PresetAltTab;            // Circle short -> Alt+Tab, Circle hold -> RMB (mixed: RMB hold must stay live!)
                            vCapProf.HoldHybridKeys[2] = 2;
                            vCapProf.HybridKeys[3] = 91;                                     // Triangle short -> Win, Triangle hold -> Gamepad A (0x1000) (mixed: A hold must stay live!)
                            vCapProf.Hold[3] = 1;
                            var vCapMap = new Mapper();
                            // Verify pure non-hold Gamepad + mixed tap/hold preservation during capture
                            var vOutCapPress = vCapMap.Apply(fZero with { Bits = (1 << 8) | (1 << 1) | (1 << 0) }, vCapProf, 0.05, suppressKeyboardShortcuts: true);
                            var vOutCapRelease = vCapMap.Apply(fZero with { Bits = 1 << 8 }, vCapProf, 0.05, suppressKeyboardShortcuts: true);
                            bool vCapPreservesMixedTaps = (vOutCapRelease.Buttons & 0x4000) != 0 && // Square XInput X tap preserved!
                                vCapMap.ActiveKeyCodes.Count == 1 && vCapMap.ActiveKeyCodes[0] == 1; // Cross LMB tap preserved!
                            // Capture ends while Create is STILL held below HoldMs -> release Create -> ZERO Alt+Tab / Alt+F4 replay!
                            vCapMap.Apply(fZero with { Bits = 1 << 8 }, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            vCapMap.Apply(fZero, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            bool vNoDeferredTapReplay = vCapMap.ActiveKeyCodes.Count == 0;
                            // Fresh Create press + release after lifting fires Alt+Tab cleanly
                            vCapMap.Apply(fZero with { Bits = 1 << 8 }, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            vCapMap.Apply(fZero, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            bool vFreshTapFires = vCapMap.ActiveKeyCodes.Count == 1 && vCapMap.ActiveKeyCodes[0] == KeyboardOutput.PresetAltTab;
                            // Mixed keyboard-tap + mouse/gamepad-hold during capture: RMB hold (Circle) & Gamepad A hold (Triangle) MUST fire, while short Alt+Tab/Win stay suppressed!
                            vCapMap.Apply(fZero, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            vCapMap.Apply(fZero with { Bits = (1 << 2) | (1 << 3) }, vCapProf, 0.15, suppressKeyboardShortcuts: true);
                            var vOutMixedHold = vCapMap.Apply(fZero with { Bits = (1 << 2) | (1 << 3) }, vCapProf, 0.30, suppressKeyboardShortcuts: true);
                            bool vMixedHoldsLive = (vOutMixedHold.Buttons & 0x1000) != 0 && // Triangle hold -> Gamepad A (0x1000)
                                vCapMap.ActiveKeyCodes.Count == 1 && vCapMap.ActiveKeyCodes[0] == 2; // Circle hold -> RMB (2)
                            // Mixed keyboard-hold (Cross hold=Alt+F4, Square hold=Win) suppressed past HoldMs during capture and after capture ends before release!
                            vCapMap.Apply(fZero, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            vCapMap.Apply(fZero with { Bits = (1 << 1) | (1 << 0) }, vCapProf, 0.25, suppressKeyboardShortcuts: true);
                            var vOutKbHoldBlocked = vCapMap.Apply(fZero with { Bits = (1 << 1) | (1 << 0) }, vCapProf, 0.25, suppressKeyboardShortcuts: false);
                            bool vMixedKbHoldsSuppressed = vCapMap.ActiveKeyCodes.Count == 0 && (vOutKbHoldBlocked.Buttons & 0x4000) == 0;
                            vCapMap.Apply(fZero, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            // Capture triggered during idle silence via ArmKeyboardShortcutSuppressionOnResume aborts mid-hold keyboard tap cleanly
                            vCapMap.Apply(fZero with { Bits = 1 << 8 }, vCapProf, 0.05, suppressKeyboardShortcuts: false); // mid-hold
                            vCapMap.ArmKeyboardShortcutSuppressionOnResume();
                            vCapMap.Apply(fZero with { Bits = 1 << 8 }, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            vCapMap.Apply(fZero, vCapProf, 0.05, suppressKeyboardShortcuts: false);
                            bool vIdleArmAbortsDeferredTap = vCapMap.ActiveKeyCodes.Count == 0;
                            // Mixed-direction TouchSwipe (Up=Win+D, Down=LMB, Left=Gamepad X):
                            // Down (LMB) and Left (Gamepad X) stay live during capture, while Up (Win+D) is blocked during capture and until finger lifts!
                            var vSwProf = new Profile { Mode = OutputMode.XInput, TouchMouse = false, TouchSwipe = true };
                            vSwProf.TouchSwipeKeys[0] = cWinD;  // Up -> Win+D (keyboard)
                            vSwProf.TouchSwipeKeys[1] = 1;      // Down -> LMB (mouse)
                            vSwProf.TouchSwipeTargets[2] = 3;   // Left -> Gamepad X (0x4000)
                            var vSwMap = new Mapper();
                            // Down -> LMB during capture works!
                            vSwMap.Apply(fZero with { Finger = 5, TouchX = 960, TouchY = 300 }, vSwProf, 0.01, suppressKeyboardShortcuts: true);
                            vSwMap.Apply(fZero with { Finger = 5, TouchX = 960, TouchY = 620 }, vSwProf, 0.01, suppressKeyboardShortcuts: true);
                            bool vSwipeMouseLive = vSwMap.ActiveKeyCodes.Count == 1 && vSwMap.ActiveKeyCodes[0] == 1;
                            vSwMap.Apply(fZero, vSwProf, 0.06, suppressKeyboardShortcuts: true);
                            // Left -> Gamepad X during capture works!
                            vSwMap.Apply(fZero with { Finger = 6, TouchX = 960, TouchY = 500 }, vSwProf, 0.01, suppressKeyboardShortcuts: true);
                            var vSwLeftOut = vSwMap.Apply(fZero with { Finger = 6, TouchX = 600, TouchY = 500 }, vSwProf, 0.01, suppressKeyboardShortcuts: true);
                            bool vSwipePadLive = (vSwLeftOut.Buttons & 0x4000) != 0;
                            vSwMap.Apply(fZero, vSwProf, 0.15, suppressKeyboardShortcuts: true);
                            // Up -> Win+D started during capture stays locked across mapper replacement until finger lifts!
                            vSwMap.Apply(fZero with { Finger = 7, TouchX = 960, TouchY = 720 }, vSwProf, 0.01, suppressKeyboardShortcuts: true);
                            vSwMap.Apply(fZero with { Finger = 7, TouchX = 960, TouchY = 680 }, vSwProf, 0.01, suppressKeyboardShortcuts: false); // capture ended, finger still down
                            bool vSwipeCarriesKbOnly = vSwMap.HasSuppressedKeyboardShortcuts && vSwMap.HasSuppressedShortcuts && !vSwMap.HasSuppressedUniversalShortcuts;
                            var vSwReplacement = new Mapper();
                            if (vSwMap.HasSuppressedKeyboardShortcuts) vSwReplacement.ArmKeyboardShortcutSuppressionOnResume();
                            vSwReplacement.Apply(fZero with { Finger = 7, TouchX = 960, TouchY = 660 }, vSwProf, 0.01, suppressKeyboardShortcuts: false);
                            vSwReplacement.Apply(fZero with { Finger = 7, TouchX = 960, TouchY = 320 }, vSwProf, 0.01, suppressKeyboardShortcuts: false);
                            bool vSwipeKbLockedAcrossReplace = vSwReplacement.ActiveKeyCodes.Count == 0;
                            vSwReplacement.Apply(fZero, vSwProf, 0.01, suppressKeyboardShortcuts: false); // lift-off clears lock
                            vSwReplacement.Apply(fZero with { Finger = 8, TouchX = 960, TouchY = 720 }, vSwProf, 0.01, suppressKeyboardShortcuts: false);
                            vSwReplacement.Apply(fZero with { Finger = 8, TouchX = 960, TouchY = 360 }, vSwProf, 0.01, suppressKeyboardShortcuts: false);
                            bool vSwipeKbFreshWorks = vSwReplacement.ActiveKeyCodes.Count == 1 && vSwReplacement.ActiveKeyCodes[0] == cWinD;

                            Check(blockedLmb == 0 && clearLmb == 0 && bothLmb == 1 && spaceDownSent &&
                                  capStepOk && capLmb == 1 && spaceReleasedDuringCap &&
                                  resumeLmb == 1 && noSpaceReplay && holdLmbOnly == 1 && freshSpaceLmb == 1 && freshSpaceFired,
                                  "KeyboardOutput supports independent key/mouse gating and neutral rearming across focus and capture");
                            Check(winHoldOk && altTabOk,
                                  "KeyboardOutput emits bare Win (91) continuous hold and non-bouncing atomic Alt+Tab");
                            Check(rStickUnblocked && lStickRearmed && stickNoReplayAfterCap,
                                  "KeyboardOutput enforces independent per-stick WASD/Arrow neutral rearming across focus changes and capture");
                            Check(heldDWinDOk && heldTabAltTabOk && heldWinWinTabOk && dNotPrematurelyReleased,
                                  "KeyboardOutput.FireCombo preserves continuously owned primary keys (Win+D, Alt+Tab, Win+Tab) including partial failure recovery");
                            Check(hybridSplitOk && !failCapOk && failCapMb == 0 && ptrNoReplay,
                                  "KeyboardOutput.SubmitCodes split gating, failed-release mouse zeroing, and ApplyPointerOnly physical-click suppression");
                            Check(vOutCapPress.Buttons == 0 && vCapPreservesMixedTaps && vNoDeferredTapReplay && vFreshTapFires &&
                                  vMixedHoldsLive && vMixedKbHoldsSuppressed && vIdleArmAbortsDeferredTap,
                                  "Mapper.Apply suppresses Virtual keyboard tap/hold replay while preserving mixed mouse/gamepad tap & hold destinations");
                            Check(vSwipeMouseLive && vSwipePadLive && vSwipeCarriesKbOnly && vSwipeKbLockedAcrossReplace && vSwipeKbFreshWorks,
                                  "Mapper mixed-direction TouchSwipe keeps mouse/gamepad swipes live and carries keyboard swipe lock across mapper replacement");
                        }

                        // v0.4.3 / v0.5.0 Phase 1 + Win / Alt+Tab / System shortcuts: Bit-packed combos, validation, formatting, scan flags & JSON round-trip
                        int nvidia = KeyboardOutput.Pack(121, alt: true); // Alt+F10
                        int winShot = KeyboardOutput.Pack(44, alt: true, win: true); // Win+Alt+PrtScn
                        int altTab = KeyboardOutput.Pack(9, alt: true); // Alt+Tab
                        int winTab = KeyboardOutput.Pack(9, win: true); // Win+Tab
                        int winD = KeyboardOutput.Pack('D', win: true); // Win+D
                        int altF4 = KeyboardOutput.Pack(115, alt: true); // Alt+F4
                        int taskMgr = KeyboardOutput.Pack(27, ctrl: true, shift: true); // Ctrl+Shift+Esc
                        var winDownInput = KeyboardOutput.MakeInput(91, true);
                        var winUpInput = KeyboardOutput.MakeInput(91, false);
                        Check(nvidia == KeyboardOutput.PresetNvidiaReplay && winShot == KeyboardOutput.PresetWinScreenshot &&
                              altTab == KeyboardOutput.PresetAltTab && winTab == KeyboardOutput.PresetWinTab &&
                              KeyboardOutput.IsCombo(nvidia) && KeyboardOutput.IsCombo(altTab) && KeyboardOutput.IsCombo(winTab) &&
                              !KeyboardOutput.IsCombo(123) && !KeyboardOutput.IsCombo(91) &&
                              KeyboardOutput.IsValidBinding(91) && KeyboardOutput.Labels.ContainsKey(91) &&
                              !KeyboardOutput.IsValidBinding(KeyboardOutput.ModCtrl | 91) && // no modifier+Win
                              !KeyboardOutput.IsValidBinding(92) &&
                              KeyboardOutput.IsValidBinding(nvidia) && KeyboardOutput.IsValidBinding(winShot) &&
                              KeyboardOutput.IsValidBinding(altTab) && KeyboardOutput.IsValidBinding(winTab) &&
                              KeyboardOutput.IsValidBinding(winD) && KeyboardOutput.IsValidBinding(altF4) && KeyboardOutput.IsValidBinding(taskMgr) &&
                              !KeyboardOutput.IsValidBinding(KeyboardOutput.ModAlt | 1) && // no modifier+mouse
                              KeyboardOutput.Format(91) == "Win" && KeyboardOutput.ShortFormat(91) == "Win" &&
                              KeyboardOutput.Format(altTab) == "Alt+Tab" && KeyboardOutput.ShortFormat(altTab) == "Alt+Tab" &&
                              KeyboardOutput.Format(winTab) == "Win+Tab" && KeyboardOutput.ShortFormat(winTab) == "Win+Tab" &&
                              KeyboardOutput.Format(winD) == "Win+D" && KeyboardOutput.Format(altF4) == "Alt+F4" &&
                              KeyboardOutput.Format(taskMgr) == "Ctrl+Shift+Esc" &&
                              KeyboardOutput.Presets.Any(pr => pr.Code == KeyboardOutput.PresetAltTab) &&
                              KeyboardOutput.Presets.Any(pr => pr.Code == KeyboardOutput.PresetWinTab) &&
                              winDownInput.Flags == 0x0001u && winUpInput.Flags == 0x0003u &&
                              KeyboardOutput.Format(nvidia) == "Alt+F10" && KeyboardOutput.Format(winShot) == "Alt+Win+PrtScn",
                              "KeyboardOutput packs, validates, encodes extended Win scan flags, and formats Win/Alt+Tab/system combos safely");

                        {
                            var sysProf = new Profile { Mode = OutputMode.Keyboard };
                            sysProf.KeyboardKeys[8] = 91;
                            sysProf.KeyboardKeys[10] = altTab;
                            sysProf.HybridKeys[11] = winTab;
                            sysProf.Chords.Add(new ChordBinding(12, 13, 0, winD));
                            sysProf.TouchSwipeKeys[0] = altF4;
                            var sysRt = Profile.FromSingleJson(sysProf.ToSingleJson());
                            Check(sysRt.KeyboardKeys[8] == 91 && sysRt.KeyboardKeys[10] == altTab &&
                                  sysRt.HybridKeys[11] == winTab && sysRt.Chords.Count == 1 && sysRt.Chords[0].TargetKey == winD &&
                                  sysRt.TouchSwipeKeys[0] == altF4,
                                  "Profile validates and JSON round-trips Win, Alt+Tab, Win+Tab, Win+D, and Alt+F4 bindings");
                        }

                        var comboEvents = new List<(int vk, bool down)>();
                        int[] singleNvidia = [nvidia];
                        int[] emptyCodes = [];
                        using (var ko = new KeyboardOutput((vk, dn) => { comboEvents.Add((vk, dn)); return true; }))
                        {
                            ko.SubmitCodes(emptyCodes, true, out _); // arm on idle
                            ko.SubmitCodes(singleNvidia, true, out _);
                            ko.SubmitCodes(singleNvidia, true, out _); // held second frame must NOT re-fire combo
                            ko.SubmitCodes(emptyCodes, true, out _);
                            ko.SubmitCodes(singleNvidia, true, out _); // fresh rising edge fires again
                            ko.Reset();
                            ko.SubmitCodes(singleNvidia, true, out _); // held across focus loss -> Reset must NOT replay until released!
                            ko.SubmitCodes(emptyCodes, true, out _);
                            ko.SubmitCodes(singleNvidia, true, out _); // released then re-pressed -> fires cleanly
                        }
                        Check(comboEvents.Count == 12 &&
                              comboEvents[0] == (18, true) && comboEvents[1] == (121, true) && comboEvents[2] == (121, false) && comboEvents[3] == (18, false) &&
                              comboEvents[4] == (18, true) && comboEvents[7] == (18, false) &&
                              comboEvents[8] == (18, true) && comboEvents[11] == (18, false),
                              "KeyboardOutput fires combos atomically on rising edge and blocks replay after Reset (H1/H2)");

                        // H1: Combo respects existing continuous Alt modifier ownership and retains failed releases for retry
                        var ownedEv = new List<(int vk, bool down)>();
                        using (var koOwned = new KeyboardOutput((vk, dn) => { ownedEv.Add((vk, dn)); return true; }))
                        {
                            koOwned.SubmitCodes(emptyCodes, true, out _);
                            koOwned.SubmitCodes(new[] { 18 }, true, out _); // continuous Alt held
                            koOwned.SubmitCodes(new[] { 18, nvidia }, true, out _); // Alt+F10 while Alt already held must NOT send Alt up!
                            koOwned.SubmitCodes(new[] { 18 }, true, out _);
                            koOwned.SubmitCodes(emptyCodes, true, out _);
                        }
                        Check(ownedEv.Count == 4 && ownedEv[0] == (18, true) && ownedEv[1] == (121, true) &&
                              ownedEv[2] == (121, false) && ownedEv[3] == (18, false),
                              "KeyboardOutput preserves continuous modifier ownership during combo fire (H1)");

                        int failStep = 0;
                        var retryEv = new List<(int vk, bool down)>();
                        using (var koRetry = new KeyboardOutput((vk, dn) =>
                        {
                            failStep++;
                            if (failStep is 2 or 3) return false; // Fail main key and immediate retry, recover on Reset
                            retryEv.Add((vk, dn));
                            return true;
                        }))
                        {
                            koRetry.SubmitCodes(emptyCodes, true, out _);
                            bool firstOk = koRetry.SubmitCodes(singleNvidia, true, out _);
                            Check(!firstOk && koRetry.HasHeldKeys, "Failed partial combo retains dangling Alt modifier in held for retry (H1)");
                            bool resetOk = koRetry.Reset();
                            Check(resetOk && !koRetry.HasHeldKeys && retryEv.Contains((18, false)),
                                  "Reset retries and clears dangling combo modifier after transient UIPI rejection (H1)");
                        }

                        // 2-key Chord (L3 + R3 -> Alt+F10) suppresses individual L3/R3 gamepad buttons AND latches until release (M2)
                        var chProf = new Profile { Mode = OutputMode.XInput };
                        chProf.Chords.Add(new ChordBinding(12, 13, 0, nvidia));
                        chProf.Chords.Add(new ChordBinding(12, 10, 0, 123)); // overlapping chord on L3: first chord wins!
                        chProf.HoldHybridKeys[8] = winShot; // Hold Create -> Win+Alt+PrtScn
                        chProf.Shift = 10 + 1; // L1 Shift
                        chProf.AltHybridKeys[8] = 123; // L1 + Create -> F12
                        var chMap = new Mapper();
                        var fNeutral = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false);
                        var fChord = fNeutral with { Bits = (1 << 12) | (1 << 13) | (1 << 10) };
                        var chOut = chMap.Apply(fChord, chProf, 0.004);
                        bool overlapFirstWon = chMap.ActiveKeyCodes.Count == 1 && chMap.ActiveKeyCodes[0] == nvidia;
                        // Release R3 while L3 remains held: L3 must remain latched-suppressed until released (M2)
                        var chHoldAfter = chMap.Apply(fNeutral with { Bits = 1 << 12 }, chProf, 0.004);
                        chMap.Apply(fNeutral, chProf, 0.004);
                        var chFreshL3 = chMap.Apply(fNeutral with { Bits = 1 << 12 }, chProf, 0.004);
                        Check((chOut.Buttons & (64 | 128)) == 0 && overlapFirstWon &&
                              (chHoldAfter.Buttons & 64) == 0 && (chFreshL3.Buttons & 64) != 0,
                              "2-key Chord enforces overlap priority and latches suppression until physical release (M2)");
                        chMap.Apply(fNeutral, chProf, 0.004);
                        var chSingleOut = chMap.Apply(fNeutral with { Bits = (1 << 12) | (1 << 13) }, chProf, 0.004);
                        Check(chSingleOut.Buttons == 0 && chMap.ActiveKeyCodes.Count == 1 && chMap.ActiveKeyCodes[0] == nvidia,
                              "2-key Chord fires PC shortcut and suppresses constituent gamepad buttons");

                        // M3: TouchMouse + TouchClick hybrid shortcut does NOT also fire physical mouse click
                        var tmProf = new Profile { Mode = OutputMode.DS5, TouchMouse = true };
                        tmProf.HybridKeys[17] = 123; // TouchClick -> F12
                        var tmMap = new Mapper();
                        var tmOut = tmMap.Apply(fNeutral with { Bits = 1 << 17, Finger = 1, TouchX = 500, TouchY = 500 }, tmProf, 0.01);
                        Check(tmOut.MouseButtons == 0 && tmMap.ActiveKeyCodes.Count == 1 && tmMap.ActiveKeyCodes[0] == 123 && tmMap.SuppressNativeTouchClick,
                              "TouchMouse respects custom TouchClick shortcut without double-firing LMB or native touch click (M3)");

                        // Direct-mode passive shortcut evaluation (Chord + Shift layer + Hold layer)
                        var dirMap = new Mapper();
                        var dirChord = dirMap.EvaluateShortcutsOnly(fNeutral with { Bits = (1 << 12) | (1 << 13) }, chProf, 0.016);
                        Check(dirChord.Count == 1 && dirChord[0] == nvidia, "Direct-mode evaluator fires 2-key Chord shortcut");
                        var fShiftCreate = fNeutral with { Bits = (1 << 10) | (1 << 8) };
                        dirMap.EvaluateShortcutsOnly(fShiftCreate, chProf, 0.016); // pressed short -> wait release or hold
                        var dirShiftTap = dirMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 10 }, chProf, 0.016);
                        Check(dirShiftTap.Count == 1 && dirShiftTap[0] == 123, "Direct-mode evaluator resolves Shift-layer tap shortcut");
                        IReadOnlyList<int> dirHold = Array.Empty<int>();
                        for (int step = 0; step < 9; step++)
                            dirHold = dirMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 8 }, chProf, 0.050);
                        Check(dirHold.Count == 1 && dirHold[0] == winShot, "Direct-mode evaluator fires Hold-layer combo shortcut");

                        // Phase 2: Xbox One GIP 15-byte state packing, GIP 0x09 rumble parsing & DualSense Pulse trigger translation
                        var gip15 = new byte[15];
                        XboxOneGip.PackState15(gip15, new Output(0x1010 | 0x0400 | 0x0100, 255, 128, 1234, -5678, 0, 0));
                        Check((gip15[0] & 0x14) == 0x14 && (gip15[1] & 0x10) == 0x10 &&
                              BinaryPrimitives.ReadUInt16LittleEndian(gip15.AsSpan(2, 2)) == 1023 &&
                              BinaryPrimitives.ReadInt16LittleEndian(gip15.AsSpan(6, 2)) == 1234 &&
                              BinaryPrimitives.ReadInt16LittleEndian(gip15.AsSpan(8, 2)) == -5678 &&
                              (gip15[14] & 0x02) == 0x02,
                              "XboxOneGip.PackState15 encodes buttons, 10-bit triggers, sticks, and Guide bit accurately");

                        // Actual 7-byte payload observed from live Windows 11 xboxgip.sys via HIDMaestro (ReportId=0x0F stripped from Data)
                        byte[] gipLive7 = [0x00, 0x00, 0x4B, 0x32, 0xFF, 0x00, 0xEB]; // lm=75, rm=50, dur=255, delay=0, repeat=235
                        byte[] gipImpulse7 = [60, 80, 40, 20, 50, 0, 0];
                        byte[] gipPrefixed8 = [0x0F, 60, 80, 40, 20, 50, 0, 0];
                        byte[] gipInvalidShort = [0x00, 0x00, 0x4B, 0x32, 0xFF, 0x00];
                        byte[] gipInvalidLong = [0x0F, 60, 80, 40, 20, 50, 0, 0, 0];
                        byte[] gipInvalidHighBits = [60, 80, 40, 20, 50, 0, 0];
                        byte[] gipInvalidLevel = [150, 0, 0, 0, 50, 0, 0];
                        byte[] gipMismatch8 = [0x03, 60, 80, 40, 20, 50, 0, 0];
                        Check(XboxOneGip.ParseGipRumble(0x0F, gipLive7, out byte bmLive, out byte llt, out byte lrt, out byte llm, out byte lrm, out byte ld, out byte ldel, out byte lrep) &&
                              bmLive == 0x0F && llt == 0 && lrt == 0 && llm == 75 && lrm == 50 && ld == 255 && ldel == 0 && lrep == 235 &&
                              XboxOneGip.ParseGipRumble(0x0F, gipImpulse7, out byte bm, out byte glt, out byte grt, out byte glm, out byte grm, out byte gd, out _, out _) &&
                              bm == 0x0F && glt == 60 && grt == 80 && glm == 40 && grm == 20 && gd == 50 &&
                              XboxOneGip.ParseGipRumble(0x0F, gipPrefixed8, out byte bm8, out byte lt8, out byte rt8, out _, out _, out _, out _, out _) &&
                              bm8 == 0x0F && lt8 == 60 && rt8 == 80 &&
                              !XboxOneGip.ParseGipRumble(0x0F, gipInvalidShort, out _, out _, out _, out _, out _, out _, out _, out _) &&
                              !XboxOneGip.ParseGipRumble(0x0F, gipInvalidLong, out _, out _, out _, out _, out _, out _, out _, out _) &&
                              !XboxOneGip.ParseGipRumble(0x1F, gipInvalidHighBits, out _, out _, out _, out _, out _, out _, out _, out _) &&
                              !XboxOneGip.ParseGipRumble(0x00, gipImpulse7, out _, out _, out _, out _, out _, out _, out _, out _) &&
                              !XboxOneGip.ParseGipRumble(0x0F, gipInvalidLevel, out _, out _, out _, out _, out _, out _, out _, out _) &&
                              !XboxOneGip.ParseGipRumble(0x0F, gipMismatch8, out _, out _, out _, out _, out _, out _, out _, out _),
                              "XboxOneGip.ParseGipRumble strictly validates live 7-byte and prefixed 8-byte GIP 0x09 payloads (M4)");

                        // M5: Independent motor deadlines & delay/repeat cadence
                        var chLong = XboxOneGip.MakeMotorChannel(80, duration: 50, delay: 0, repeat: 0, nowMs: 1000); // 500ms
                        var chPulse = XboxOneGip.MakeMotorChannel(60, duration: 10, delay: 10, repeat: 1, nowMs: 1000); // 100ms on, 100ms off, 100ms on
                        Check(XboxOneGip.EvaluateMotor(ref chPulse, 1050) == 60 &&
                              XboxOneGip.EvaluateMotor(ref chPulse, 1150) == 0 &&
                              XboxOneGip.EvaluateMotor(ref chPulse, 1250) == 60 &&
                              XboxOneGip.EvaluateMotor(ref chPulse, 1310) == 0 &&
                              XboxOneGip.EvaluateMotor(ref chLong, 1310) == 80,
                              "XboxOneGip motor channels track independent deadlines and delay/repeat pulses (M5)");

                        var impPair = XboxOneGip.BuildImpulseTriggerPair(60, 0, 80);
                        var impOff = XboxOneGip.BuildImpulseTriggerPair(0, 0, 80);
                        Check(impPair is { Enabled: true } && impPair.Left.Style == TriggerStyle.Pulse && impPair.Right.Style == TriggerStyle.Off && impOff == null,
                              "XboxOneGip.BuildImpulseTriggerPair maps active impulse triggers to Pulse and zero to Off");
                        Check(XboxOneGip.ParseGipRumble(0x0C, new byte[] { 85, 85, 0, 0, 100, 0, 0 },
                              out byte bmBoth, out byte ltBoth, out byte rtBoth, out _, out _, out _, out _, out _)
                              && bmBoth == 0x0C && ltBoth == 85 && rtBoth == 85,
                              "XboxOneGip.ParseGipRumble parses simultaneous L/R trigger-only GIP 0x09 (bitmap=0x0C)");

                        // P2 #9: Per-side nonzero, enabled, nonzero-duration receipt classification & sub-threshold strength check
                        Check(!XboxOneGip.ClassifyTriggerReceipt(0x08, 0, 85, 50, out bool lOff, out bool rOff) && !lOff && !rOff &&
                              !XboxOneGip.ClassifyTriggerReceipt(0x0C, 85, 85, 0, out bool lZeroDur, out bool rZeroDur) && !lZeroDur && !rZeroDur &&
                              XboxOneGip.ClassifyTriggerReceipt(0x08, 85, 0, 50, out bool lOnly, out bool rOnly) && lOnly && !rOnly &&
                              XboxOneGip.BuildImpulseTriggerPair(85, 85, 3) == null &&
                              XboxOneGip.BuildImpulseTriggerPair(85, 85, 4) != null,
                              "XboxOneGip.ClassifyTriggerReceipt enforces enabled side + nonzero level + nonzero duration and BuildImpulseTriggerPair rejects <=3%");

                        // P1 #3, P1 #4, P2 #12: Owner-bound request revisions, mode-switch isolation, and quiet-expiry retry on failed restore
                        var impReq1 = new Engine.ImpulseTestRequest(1, 85, 0, 100, 2000, OwnerGeneration: 7);
                        var impReq2 = new Engine.ImpulseTestRequest(2, 85, 0, 20, 2500, OwnerGeneration: 7);
                        var ev1 = Engine.EvaluateImpulseRequest(impReq1, allowXbox: true, loadTestActive: false, currentXboxGen: 7, wallNow: 1500, prevActive: false, prevRev: 0);
                        var ev2 = Engine.EvaluateImpulseRequest(impReq2, allowXbox: true, loadTestActive: false, currentXboxGen: 7, wallNow: 1600, prevActive: true, prevRev: ev1.nextRev);
                        var evWrongGen = Engine.EvaluateImpulseRequest(impReq2, allowXbox: true, loadTestActive: false, currentXboxGen: 8, wallNow: 1600, prevActive: false, prevRev: 0);
                        var evNonXbox = Engine.EvaluateImpulseRequest(impReq2, allowXbox: false, loadTestActive: false, currentXboxGen: 0, wallNow: 1600, prevActive: false, prevRev: 0);
                        Check(ev1.wantTest && ev1.changed && ev1.nextRev == 1 &&
                              ev2.wantTest && ev2.changed && ev2.nextRev == 2 &&
                              !evWrongGen.wantTest && !evNonXbox.wantTest && !evNonXbox.changed,
                              "ImpulseTestRequest revision triggers dirty write on strength change and isolates owner generation/non-Xbox modes");

                        bool qLoad = false, qTest = true, qHw = true, qPending = false;
                        long qRev = 2;
                        int writeTries = 0;
                        bool firstClear = Engine.TryClearExpiredPhysicalImpulse(false, true, false, false, () => (++writeTries) >= 2, ref qLoad, ref qTest, ref qRev, ref qHw, ref qPending);
                        bool retainedRetry = !firstClear && qTest && qHw && qPending && qRev == 2;
                        bool retryClear = Engine.TryClearExpiredPhysicalImpulse(false, true, false, qPending, () => (++writeTries) >= 2, ref qLoad, ref qTest, ref qRev, ref qHw, ref qPending);
                        Check(retainedRetry && retryClear && !qTest && !qHw && !qPending && qRev == 0,
                              "Quiet impulse expiry retains retry obligation after failed restore and clears cleanly on retry success");

                        // Phase 3: Touchpad 4-way Swipe gestures (including slot 2 sole contact M8) + AudioGuard M7 + BluetoothPacer soft limiter
                        var swProf = new Profile { Mode = OutputMode.XInput, TouchMouse = false, TouchSwipe = true };
                        swProf.TouchSwipeKeys[0] = nvidia;   // Swipe Up -> Alt+F10
                        swProf.TouchSwipeTargets[3] = 10;    // Swipe Right -> Start
                        var swMap = new Mapper();
                        swMap.Apply(fNeutral with { Finger = 5, TouchX = 960, TouchY = 700 }, swProf, 0.01);
                        swMap.Apply(fNeutral with { Finger = 5, TouchX = 970, TouchY = 360 }, swProf, 0.01); // dy = -340 -> Swipe Up
                        Check(swMap.ActiveKeyCodes.Count == 1 && swMap.ActiveKeyCodes[0] == nvidia, "Touchpad 4-way Swipe Up triggers shortcut");
                        swMap.Apply(fNeutral, swProf, 0.05); // release & expire
                        swMap.Apply(fNeutral with { Finger = -1, Finger2 = 6, TouchX2 = 500, TouchY2 = 540 }, swProf, 0.01);
                        var swRight = swMap.Apply(fNeutral with { Finger = -1, Finger2 = 6, TouchX2 = 860, TouchY2 = 550 }, swProf, 0.01); // slot 2 sole finger swipe right (M8)
                        Check((swRight.Buttons & 16) != 0, "Touchpad 4-way Swipe Right works on sole contact in Touch slot 2 (M8)");

                        // Touchpad swipe anti-retrigger regressions:
                        // 1) Pressing arbitrary buttons after swipe never re-triggers screenshot; 2) Stale >100ms gap expires pulse & origin;
                        // 3) Click / touchClickSuppressed / multi-touch / long rest (>450ms) locks swipe until physical lift-off;
                        // 4) Full lift-off allows fresh swipe; 5) Idle pulse expiration preserves concurrent held shortcuts/combos;
                        // 6) Single 50ms swipe frame still arms HasActiveTransientPulse until cleanly released.
                        {
                            var shotProf = new Profile { Mode = OutputMode.Direct, TouchMouse = false, TouchSwipe = true };
                            shotProf.TouchSwipeKeys[0] = winShot;
                            var shotMap = new Mapper();
                            int shotFires = 0;
                            var kbOut = new KeyboardOutput((vk, down) => { if (vk == 44 && down) shotFires++; return true; });
                            // Prime KeyboardOutput with initial neutral touch-down frame so neutral-rearm protection is armed
                            kbOut.SubmitCodes(shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 8, TouchX = 960, TouchY = 720 }, shotProf, 0.01), true, out _);
                            var cFire = shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 8, TouchX = 960, TouchY = 380 }, shotProf, 0.01);
                            kbOut.SubmitCodes(cFire, true, out _);
                            // Let initial 45ms pulse expire while finger remains on pad
                            for (int k = 0; k < 5; k++)
                                kbOut.SubmitCodes(shotMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 1, Finger = 8, TouchX = 960, TouchY = 380 }, shotProf, 0.012), true, out _);
                            // Physical click -> release click while finger stays down -> return to Y=720 -> slide up to Y=360: still 0 extra fires!
                            kbOut.SubmitCodes(shotMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 17, Finger = 8, TouchX = 960, TouchY = 720 }, shotProf, 0.01), true, out _);
                            kbOut.SubmitCodes(shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 8, TouchX = 960, TouchY = 720 }, shotProf, 0.01), true, out _);
                            kbOut.SubmitCodes(shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 8, TouchX = 960, TouchY = 360 }, shotProf, 0.01), true, out _);
                            // Stale 200ms gap + unrelated button press after lift must expire pulse and produce zero codes
                            var cAfterGap = shotMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 0 }, shotProf, 0.20);
                            kbOut.SubmitCodes(cAfterGap, true, out _);
                            Check(shotFires == 1 && cAfterGap.Count == 0,
                                  $"TouchSwipe fires exactly once and ignores unrelated buttons/click-reslide/stale gaps (fires={shotFires})");

                            // Unarmed KeyboardOutput MUST block a code already active on its very first SubmitCodes call
                            int blockedFires = 0;
                            var unarmedKb = new KeyboardOutput((vk, down) => { if (vk == 44 && down) blockedFires++; return true; });
                            unarmedKb.SubmitCodes(new[] { winShot }, true, out _);
                            Check(blockedFires == 0, "Unarmed KeyboardOutput blocks codes already present on its first SubmitCodes call");

                            // touchClickSuppressed=true (even when guarded Bits cleared bit 17) locks swipe until physical lift-off
                            shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 12, TouchX = 960, TouchY = 720 }, shotProf, 0.01, touchClickSuppressed: true);
                            var cSupClick = shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 12, TouchX = 960, TouchY = 360 }, shotProf, 0.01);
                            Check(cSupClick.Count == 0, "touchClickSuppressed locks swipe until full physical lift-off");
                            shotMap.EvaluateShortcutsOnly(fNeutral, shotProf, 0.01);

                            // Resting >450ms then slowly dragging >240 units does NOT trigger swipe
                            shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 9, TouchX = 960, TouchY = 720 }, shotProf, 0.01);
                            for (int k = 0; k < 10; k++)
                                shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 9, TouchX = 960, TouchY = 710 }, shotProf, 0.05);
                            var cSlowDrift = shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 9, TouchX = 960, TouchY = 360 }, shotProf, 0.01);
                            Check(cSlowDrift.Count == 0, "TouchSwipe rejects slow drift after >450ms rest until finger lifts");

                            // Full physical lift-off + fresh swipe DOES trigger a second screenshot
                            kbOut.SubmitCodes(shotMap.EvaluateShortcutsOnly(fNeutral, shotProf, 0.01), true, out _);
                            kbOut.SubmitCodes(shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 10, TouchX = 960, TouchY = 720 }, shotProf, 0.01), true, out _);
                            var cSecond = shotMap.EvaluateShortcutsOnly(fNeutral with { Finger = 10, TouchX = 960, TouchY = 380 }, shotProf, 0.01);
                            kbOut.SubmitCodes(cSecond, true, out _);
                            Check(shotFires == 2, "TouchSwipe triggers cleanly on second swipe after full lift-off");

                            // Stale >100ms gap clears pending short-tap accumulation on a shared tap/hold key both when released AND when still held across the gap,
                            // while NEVER swallowing a newly pressed normal key on the resumed frame! (Capture counts immediately because Mapper reuses activeKeyCodes.)
                            var holdTapProf = new Profile { Mode = OutputMode.Direct, HoldMs = 400 };
                            holdTapProf.HybridKeys[8] = winShot;     // Create short tap -> screenshot
                            holdTapProf.HoldHybridKeys[8] = nvidia;  // Create long hold -> replay
                            holdTapProf.HybridKeys[0] = 65;          // Square normal key -> 'A'
                            var htMap = new Mapper();
                            htMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 8 }, holdTapProf, 0.016); // pressed 16ms, then silence
                            var htAfterGapSnap = htMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 0 }, holdTapProf, 1.0).ToArray(); // 1s later, Square pressed
                            // Still-held Create across 1s gap + newly pressed Square -> Square fires, Create suppressed until physically released!
                            htMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 8 }, holdTapProf, 0.016);
                            var htStillHeldSnap = htMap.EvaluateShortcutsOnly(fNeutral with { Bits = (1 << 8) | (1 << 0) }, holdTapProf, 1.0).ToArray();
                            int htReleasedAfterGapCount = htMap.EvaluateShortcutsOnly(fNeutral, holdTapProf, 0.010).Count;
                            // Next fresh press & short release works normally again
                            htMap.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 8 }, holdTapProf, 0.016);
                            var htFreshTapSnap = htMap.EvaluateShortcutsOnly(fNeutral, holdTapProf, 0.010).ToArray();
                            // Virtual-mode single AND double silence resets (ResetTransientState(preserveFingerLock:true)) keep still-held dual key suppressed until release, then re-arm!
                            var vHtProf = new Profile { Mode = OutputMode.XInput, HoldMs = 400 };
                            vHtProf.HybridKeys[8] = winShot;
                            vHtProf.HoldHybridKeys[8] = nvidia;
                            var vHtMap = new Mapper();
                            vHtMap.Apply(fNeutral with { Bits = 1 << 8 }, vHtProf, 0.016);
                            vHtMap.ResetTransientState(preserveFingerLock: true);
                            vHtMap.Apply(fNeutral with { Bits = 1 << 8 }, vHtProf, 0.016);
                            int vStillHeldCount = vHtMap.ActiveKeyCodes.Count;
                            vHtMap.ResetTransientState(preserveFingerLock: true);
                            vHtMap.Apply(fNeutral with { Bits = 1 << 8 }, vHtProf, 0.016);
                            int vStillHeldAfter2ndResetCount = vHtMap.ActiveKeyCodes.Count;
                            vHtMap.Apply(fNeutral, vHtProf, 0.010);
                            int vReleasedAfterResetCount = vHtMap.ActiveKeyCodes.Count;
                            vHtMap.Apply(fNeutral with { Bits = 1 << 8 }, vHtProf, 0.016);
                            vHtMap.Apply(fNeutral, vHtProf, 0.010);
                            var vFreshAfterResetSnap = vHtMap.ActiveKeyCodes.ToArray();
                            Check(htAfterGapSnap.Length == 1 && htAfterGapSnap[0] == 65 &&
                                  htStillHeldSnap.Length == 1 && htStillHeldSnap[0] == 65 &&
                                  htReleasedAfterGapCount == 0 &&
                                  htFreshTapSnap.Length == 1 && htFreshTapSnap[0] == winShot &&
                                  vStillHeldCount == 0 && vStillHeldAfter2ndResetCount == 0 && vReleasedAfterResetCount == 0 &&
                                  vFreshAfterResetSnap.Length == 1 && vFreshAfterResetSnap[0] == winShot,
                                  "Stale gap & repeated silence resets suppress phantom tap/hold without swallowing newly pressed normal keys, then re-arm cleanly");

                            // Direct-mode bare-key F12 swipe on a 50ms frame + concurrent held Alt+F10 combo:
                            // AdvanceIdleShortcuts releases ONLY F12 while keeping Alt+F10 latched (zero duplicate combo fire on resume!).
                            var f12Prof = new Profile { Mode = OutputMode.Direct, TouchMouse = false, TouchSwipe = true };
                            f12Prof.TouchSwipeKeys[0] = KeyboardOutput.PresetSteamScreenshot;
                            f12Prof.HybridKeys[0] = nvidia; // Square held -> Alt+F10 combo
                            var f12Map = new Mapper();
                            int f12Down = 0, f12Up = 0, f10Down = 0;
                            var f12Out = new KeyboardOutput((vk, down) =>
                            {
                                if (vk == 123) { if (down) f12Down++; else f12Up++; }
                                if (vk == 121 && down) f10Down++;
                                return true;
                            });
                            f12Out.SubmitCodes(f12Map.EvaluateShortcutsOnly(fNeutral, f12Prof, 0.01), true, out _);
                            f12Out.SubmitCodes(f12Map.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 0, Finger = 11, TouchX = 960, TouchY = 720 }, f12Prof, 0.01), true, out _);
                            var f12Active = f12Map.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 0, Finger = 11, TouchX = 960, TouchY = 380 }, f12Prof, 0.05); // 50ms trigger frame!
                            f12Out.SubmitCodes(f12Active, true, out _);
                            Check(f12Map.HasActiveTransientPulse && f12Down == 1 && f10Down == 1,
                                  "50ms trigger frame keeps HasActiveTransientPulse armed for clean release");
                            var f12Idle = f12Map.AdvanceIdleShortcuts(0.06);
                            f12Out.SubmitCodes(f12Idle, true, out _);
                            // Next packet still holding Square must NOT re-fire Alt+F10!
                            f12Out.SubmitCodes(f12Map.EvaluateShortcutsOnly(fNeutral with { Bits = 1 << 0 }, f12Prof, 0.01), true, out _);
                            Check(f12Down == 1 && f12Up == 1 && f10Down == 1 && !f12Out.HasHeldKeys && !f12Map.HasActiveTransientPulse,
                                  "Direct-mode AdvanceIdleShortcuts releases bare-key F12 cleanly while preserving held Alt+F10 latch");
                        }

                        // HidHide structured probe classification (distinguishes installed-but-inverse/busy/stopped from not installed)
                        {
                            var pNotInst = Takeover.ClassifyProbe(scmInstalled: false, scmRunning: null, scmError: 1060, handleOpened: false, inverse: false, handleError: 2);
                            var pStopped = Takeover.ClassifyProbe(scmInstalled: true, scmRunning: false, scmError: 0, handleOpened: false, inverse: false, handleError: 0);
                            var pInverse = Takeover.ClassifyProbe(scmInstalled: true, scmRunning: true, scmError: 0, handleOpened: true, inverse: true, handleError: 0);
                            var pBusy = Takeover.ClassifyProbe(scmInstalled: true, scmRunning: true, scmError: 0, handleOpened: false, inverse: false, handleError: 32);
                            var pDenied = Takeover.ClassifyProbe(scmInstalled: true, scmRunning: true, scmError: 0, handleOpened: false, inverse: false, handleError: 5);
                            var pReady = Takeover.ClassifyProbe(scmInstalled: true, scmRunning: true, scmError: 0, handleOpened: true, inverse: false, handleError: 0);
                            Check(pNotInst.State == HidHideState.NotInstalled && !pNotInst.Installed && !pNotInst.Usable &&
                                  pStopped.State == HidHideState.Stopped && pStopped.Installed && !pStopped.Usable &&
                                  pInverse.State == HidHideState.InverseMode && pInverse.Installed && !pInverse.Usable &&
                                  pBusy.State == HidHideState.Busy && pBusy.Installed && !pBusy.Usable &&
                                  pDenied.State == HidHideState.AccessDenied && pDenied.Installed && !pDenied.Usable &&
                                  pReady.State == HidHideState.Ready && pReady.Installed && pReady.Usable &&
                                  Takeover.DescribeUnavailable(pInverse) != Takeover.DescribeUnavailable(pNotInst) &&
                                  Takeover.DescribeUnavailable(pBusy) != Takeover.DescribeUnavailable(pNotInst),
                                  "Takeover.ClassifyProbe separates NotInstalled/Stopped/InverseMode/Busy/AccessDenied/Ready accurately");
                        }

                        Check(!AudioGuard.ShouldCacheMeta(isDualSense: false, devNodeId: null) &&
                              !AudioGuard.ShouldCacheMeta(isDualSense: false, devNodeId: @"SWD\MMDEVAPI\{0.0.0.00000000}.{1234}") &&
                              !AudioGuard.ShouldCacheMeta(isDualSense: true, devNodeId: null) &&
                              AudioGuard.ShouldCacheMeta(isDualSense: true, devNodeId: null, isPhysical: true) &&
                              AudioGuard.ShouldCacheMeta(isDualSense: false, devNodeId: @"USB\VID_045E&PID_028E\1234"),
                              "AudioGuard.ShouldCacheMeta prevents hotplug, SWD-only & unresolved DualSense cache poisoning (M7)");

                        Check(BluetoothPacer.SoftLimitSample(12000) == 12000 &&
                              BluetoothPacer.SoftLimitSample(-20000) == -20000 &&
                              BluetoothPacer.SoftLimitSample(45000) is > 23170 and <= 32767 &&
                              BluetoothPacer.SoftLimitSample(-45000) is < -23170 and >= -32767,
                              "BluetoothPacer.SoftLimitSample is transparent below -3 dBFS and soft-limits peaks without hard clipping");

                        // Phase 4: Portable mode detection + Profile JSON/Draft round-trip for v0.4.3 fields
                        var portTmp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "df-port-" + Guid.NewGuid().ToString("N")));
                        try
                        {
                            Check(!Settings.ResolvePortable(portTmp.FullName, isPackaged: false, isStoreBuild: false), "ResolvePortable false without portable.flag");
                            File.WriteAllText(Path.Combine(portTmp.FullName, "portable.flag"), "");
                            Check(Settings.ResolvePortable(portTmp.FullName, isPackaged: false, isStoreBuild: false)
                                  && !Settings.ResolvePortable(portTmp.FullName, isPackaged: true, isStoreBuild: false)
                                  && !Settings.ResolvePortable(portTmp.FullName, isPackaged: false, isStoreBuild: true),
                                  "ResolvePortable enables portable folder strictly for non-packaged non-Store builds with portable.flag");
                        }
                        finally { try { portTmp.Delete(true); } catch { } }

                        Check(!new Profile().XboxImpulseTriggers, "XboxImpulseTriggers defaults to opt-in false (prevents unexpected experimental GIP Code 10)");
                        var legacyNoGip = Profile.FromSingleJson("""{"Mode":1}""");
                        Check(!legacyNoGip.XboxImpulseTriggers, "Legacy JSON omitting XboxImpulseTriggers defaults to false");

                        var rtProf = chProf with { TouchSwipe = true, XboxImpulseTriggers = true, ImpulseStrength = 65 };
                        rtProf.TouchSwipeKeys[2] = KeyboardOutput.PresetGameBarRecord;
                        var rtLoaded = Profile.FromSingleJson(rtProf.ToSingleJson());
                        Check(rtLoaded.ContentEquals(rtProf) && rtLoaded.Chords.Count == 2 &&
                              rtLoaded.AltHybridKeys[8] == 123 && rtLoaded.HoldHybridKeys[8] == winShot &&
                              rtLoaded.XboxImpulseTriggers && rtLoaded.ImpulseStrength == 65 &&
                              rtLoaded.TouchSwipe && rtLoaded.TouchSwipeKeys[2] == KeyboardOutput.PresetGameBarRecord,
                              "Profile JSON round-trips Chords, all-layer shortcuts, XboxOne Impulse (true), and TouchSwipe cleanly");

                        var dBase = new Profile { Mode = OutputMode.XInput, XboxImpulseTriggers = true };
                        var dSess = new ProfileDraftSession();
                        dSess.Bind(dBase);
                        dSess.Working.Chords.Add(new ChordBinding(12, 13, 0, nvidia));
                        dSess.Working.XboxImpulseTriggers = false;
                        dSess.Working.ImpulseStrength = 55;
                        dSess.Working.TouchSwipe = true;
                        dSess.Working.TouchSwipeKeys[0] = winShot;
                        Check(dSess.DirtyCount >= 5, $"ProfileDraftSession tracks all v0.4.3 fields (dirty={dSess.DirtyCount})");
                        dSess.MergeInto(dBase);
                        Check(!dSess.IsDirty && dBase.Chords.Count == 1 && !dBase.XboxImpulseTriggers && dBase.ImpulseStrength == 55 && dBase.TouchSwipe && dBase.TouchSwipeKeys[0] == winShot,
                              "ProfileDraftSession merges all v0.4.3 fields cleanly");
                        dSess.Working.XboxImpulseTriggers = true;
                        Check(dSess.IsDirty && dSess.DirtyCount == 1, "ProfileDraftSession tracks opt-in XboxImpulseTriggers false->true cleanly");
                        dSess.MergeInto(dBase);
                        Check(!dSess.IsDirty && dBase.XboxImpulseTriggers, "ProfileDraftSession merges XboxImpulseTriggers false->true cleanly");

                        // Hotfix batch: USB 0x02 audio-haptics restore, wired composite voice-coil guard, BT overrideTriggers/overrideLight,
                        // valid_flag2 (0x04/0x08) enhanced/V2 rumble suppression, UsbAudioBridge 4ch/2ch packing, Weapon (0x25) & Bow (0x22) exact bytes,
                        // TryClassifyInstanceId unknown-devnode safety, and default(DefaultAudioSnapshot) safety
                        var usbRestore = Reports.MakeUsbRestoreAudioHaptics();
                        Check(usbRestore.Length == 48 && usbRestore[0] == 0x02 && usbRestore[1] == 0x01 &&
                              usbRestore[2] == 0x40 && usbRestore[3] == 0x00 && usbRestore[4] == 0x00 &&
                              usbRestore[37] == 0x00 && usbRestore[39] == 0x00 &&
                              Reports.IsAudioHapticsRestore(usbRestore.AsSpan(1, 47)) &&
                              !Reports.IsClassicRumbleCommand(usbRestore.AsSpan(1, 47)) &&
                              !Reports.TryWriteUsbRestoreAudioHaptics("", isBluetooth: false) &&
                              !Reports.TryWriteUsbRestoreAudioHaptics(@"\\?\hid#vid_054c&pid_0ce6#test", isBluetooth: true),
                              "Reports.MakeUsbRestoreAudioHaptics emits explicit 0x01 audio-haptics restore (HAPTICS_SELECT=0, f2=0, power=100%) and TryWriteUsbRestoreAudioHaptics rejects BT/empty paths");

                        var wiredBody = new byte[47];
                        wiredBody[0] = 0xFD; // audio routing (0xF0) + triggers (0x0C) + explicit restore bit0 (0x01), bit1 HAPTICS_SELECT=0
                        wiredBody[1] = 0x05; // light + mic LED
                        wiredBody[2] = 0; wiredBody[3] = 0;
                        wiredBody[38] = 0x06; // valid_flag2: lightbar setup (0x02) + capability bit (0x04)
                        var wiredPrep = new byte[47];
                        var wiredPrepNoOv = new byte[47];
                        var wiredPrepSuppressed = new byte[47];
                        var classicZeroBody = new byte[47]; classicZeroBody[0] = 0xFF; classicZeroBody[1] = 0x05; classicZeroBody[38] = 0x06;
                        var wiredClassicZeroPrep = new byte[47];
                        var v2Flag08Body = new byte[47]; v2Flag08Body[0] = 0x01; v2Flag08Body[2] = 100; v2Flag08Body[3] = 200; v2Flag08Body[38] = 0x08;
                        var wiredFlag08Scaled = new byte[47];
                        var wiredFlag08Suppressed = new byte[47];
                        Check(Reports.TryPrepareUsbPassthroughBody47(wiredPrep, wiredBody, 80, overrideTriggers: true, overrideLight: true, suppressGameMicLed: true, voiceCoilActive: true) &&
                              (wiredPrep[0] & 0x0F) == 0x01 && (wiredPrep[0] & 0xF0) == 0xF0 &&
                              Reports.IsAudioHapticsRestore(wiredPrep) && !Reports.IsClassicRumbleCommand(wiredPrep) &&
                              (wiredPrep[1] & 0x0D) == 0 && (wiredPrep[38] & 0x03) == 0 &&
                              Reports.TryPrepareUsbPassthroughBody47(wiredPrepNoOv, wiredBody, 80, overrideTriggers: false, overrideLight: false, suppressGameMicLed: false, voiceCoilActive: true) &&
                              (wiredPrepNoOv[38] & 0x02) == 0x02 && Reports.IsAudioHapticsRestore(wiredPrepNoOv) &&
                              Reports.TryPrepareUsbPassthroughBody47(wiredPrepSuppressed, wiredBody, 80, overrideTriggers: true, overrideLight: true, suppressGameRumble: true, suppressGameMicLed: true, voiceCoilActive: true) &&
                              (wiredPrepSuppressed[0] & 0x03) == 0 && (wiredPrepSuppressed[38] & 0x04) == 0 &&
                              Reports.TryPrepareUsbPassthroughBody47(wiredClassicZeroPrep, classicZeroBody, 80, overrideTriggers: true, overrideLight: true, suppressGameMicLed: true, voiceCoilActive: true) &&
                              (wiredClassicZeroPrep[0] & 0x0F) == 0 && (wiredClassicZeroPrep[38] & 0x0F) == 0 &&
                              Reports.TryPrepareUsbPassthroughBody47(wiredFlag08Scaled, v2Flag08Body, 50) &&
                              wiredFlag08Scaled[2] == 50 && wiredFlag08Scaled[3] == 100 && Reports.IsClassicRumbleCommand(wiredFlag08Scaled) &&
                              !Reports.TryPrepareUsbPassthroughBody47(wiredFlag08Suppressed, v2Flag08Body, 50, suppressGameRumble: true),
                              "TryPrepareUsbPassthroughBody47 preserves FD/04 explicit HD haptics restore, strips classic 0xFF idle zero rumble & suppresses during test pulse, and handles valid_flag2 0x08");

                        var btPrep = new byte[47];
                        Reports.PreparePassthroughBody47(btPrep, wiredBody, 80, voiceCoilActive: true, preserveMic: true, overrideTriggers: true, overrideLight: true, suppressGameMicLed: true);
                        var btClassicZeroPrep = new byte[47];
                        Reports.PreparePassthroughBody47(btClassicZeroPrep, classicZeroBody, 80, voiceCoilActive: true, preserveMic: true, overrideTriggers: true, overrideLight: true, suppressGameMicLed: true);
                        Check((btPrep[0] & 0x0F) == 0x01 && (btPrep[1] & 0x0D) == 0 && (btPrep[1] & 0x40) != 0 && (btPrep[38] & 0x03) == 0 &&
                              Reports.IsAudioHapticsRestore(btPrep) && !Reports.IsClassicRumbleCommand(btPrep) &&
                              (btClassicZeroPrep[0] & 0x0F) == 0 && (btClassicZeroPrep[38] & 0x0F) == 0,
                              "PreparePassthroughBody47 preserves FD/04 explicit HD haptics restore while stripping triggers/light/micLed and classic 0xFF idle zero rumble");

                        // B1 + B2 + B3 + M4 regressions: Direct USB restore lifecycle tracking, strict BT/USB path & Raw.BT gating,
                        // Edge 64B zero-padded payload, timeout cleanup into UnsettledCleanupTracker, and Direct02 RELEASE_LEDS (0x08) + non-zero player LED (0x10) splitting
                        {
                            const string usbDs5Path = @"\\?\hid#vid_054c&pid_0ce6&mi_03#7&123456&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                            const string usbEdgePath = @"\\?\hid#vid_054c&pid_0df2&mi_03#7&abcdef&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                            const string btEnumPath = @"\\?\hid#bthenum&vid_054c&pid_0ce6#8&112233&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                            const string btUuidPath = @"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#8&445566&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                            const string nonSonyPath = @"\\?\hid#vid_045e&pid_028e&mi_00#7&000000&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

                            int btOpenCount = 0;
                            var btRes1 = Reports.TryWriteUsbRestoreAudioHapticsTracked(btEnumPath, isBluetooth: false, isPhysicalCheck: _ => true, openStreamOverride: _ => { btOpenCount++; return new DirectRestoreTestStream(); });
                            var btRes2 = Reports.TryWriteUsbRestoreAudioHapticsTracked(btUuidPath, isBluetooth: false, isPhysicalCheck: _ => true, openStreamOverride: _ => { btOpenCount++; return new DirectRestoreTestStream(); });
                            var nonSonyRes = Reports.TryWriteUsbRestoreAudioHapticsTracked(nonSonyPath, isBluetooth: false, isPhysicalCheck: _ => true, openStreamOverride: _ => { btOpenCount++; return new DirectRestoreTestStream(); });
                            var virtRes = Reports.TryWriteUsbRestoreAudioHapticsTracked(usbDs5Path, isBluetooth: false, isPhysicalCheck: _ => false, openStreamOverride: _ => { btOpenCount++; return new DirectRestoreTestStream(); });
                            Check(!btRes1.Succeeded && !btRes2.Succeeded && !nonSonyRes.Succeeded && !virtRes.Succeeded && btOpenCount == 0,
                                  "TryWriteUsbRestoreAudioHapticsTracked strictly rejects BTHENUM, BT HID UUID, non-Sony, and virtual paths with 0 handle opens even if isBluetooth=false");

                            // DualSense Edge 64B zero-tail padding & Standard DualSense 48B exact payload verification
                            DirectRestoreTestStream? edgeStream = null;
                            DirectRestoreTestStream? ds5Stream = null;
                            var edgeRes = Reports.TryWriteUsbRestoreAudioHapticsTracked(usbEdgePath, isBluetooth: false, isPhysicalCheck: _ => true, openStreamOverride: _ => edgeStream = new DirectRestoreTestStream());
                            var ds5Res = Reports.TryWriteUsbRestoreAudioHapticsTracked(usbDs5Path, isBluetooth: false, isPhysicalCheck: _ => true, openStreamOverride: _ => ds5Stream = new DirectRestoreTestStream());
                            bool edgeTailZero = edgeStream?.LastPacket is { Length: 64 } ep &&
                                ep[0] == 0x02 && ep[1] == 0x01 && ep[2] == 0x40 && ep[3] == 0 && ep[4] == 0 && ep[37] == 0 && ep[39] == 0 &&
                                ep.AsSpan(48, 16).IndexOfAnyExcept((byte)0) < 0;
                            bool ds5PktOk = ds5Stream?.LastPacket is { Length: 48 } dp &&
                                dp[0] == 0x02 && dp[1] == 0x01 && dp[2] == 0x40 && dp[37] == 0 && dp[39] == 0;
                            Check(edgeRes.Succeeded && edgeRes.IsSettled && edgeStream!.Disposed && edgeTailZero &&
                                  ds5Res.Succeeded && ds5Res.IsSettled && ds5Stream!.Disposed && ds5PktOk,
                                  "TryWriteUsbRestoreAudioHapticsTracked writes exact 48B DS5 and 64B zero-tailed Edge 0x01 restore packets and disposes cleanly");

                            // B2: Engine.CanWriteDirectUsbRestore rejects Raw.BT, ProbedBluetooth, gen mismatch, non-Direct, unreleased, and BT paths
                            var btRawFrame = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, Full: true, BT: true);
                            var goodDirectStatus = new Status("DualSense", "直连", null, default, Mode: OutputMode.Direct)
                            {
                                Released = true, ProbedConnected = true, ProbedBluetooth = false, DeviceGeneration = 77, DevicePath = usbDs5Path
                            };
                            Check(Engine.CanWriteDirectUsbRestore(goodDirectStatus, 77, out string okNorm, _ => true) && okNorm.Equals(usbDs5Path, StringComparison.OrdinalIgnoreCase) &&
                                  !Engine.CanWriteDirectUsbRestore(goodDirectStatus with { Raw = btRawFrame }, 77, out _, _ => true) &&
                                  !Engine.CanWriteDirectUsbRestore(goodDirectStatus with { ProbedBluetooth = true }, 77, out _, _ => true) &&
                                  !Engine.CanWriteDirectUsbRestore(goodDirectStatus, 78, out _, _ => true) &&
                                  !Engine.CanWriteDirectUsbRestore(goodDirectStatus with { Released = false }, 77, out _, _ => true) &&
                                  !Engine.CanWriteDirectUsbRestore(goodDirectStatus with { Mode = OutputMode.DS5 }, 77, out _, _ => true) &&
                                  !Engine.CanWriteDirectUsbRestore(goodDirectStatus with { DevicePath = btEnumPath }, 77, out _, _ => true),
                                  "Engine.CanWriteDirectUsbRestore strictly gates Released/ProbedConnected/Direct/!Raw.BT/!ProbedBluetooth/gen/physical USB path");

                            // B1 + M4: Timeout deferred handle teardown enters Engine.UnsettledCleanupTracker until close settles,
                            // and close failure keeps path unsettled until device unplug
                            using (var duEng = new Engine(autoStart: false))
                            {
                                duEng.Desired = new Profile { Mode = OutputMode.Direct };
                                duEng.Current = goodDirectStatus;
                                using var closeGate = new ManualResetEventSlim(false);
                                DirectRestoreTestStream? slowStream = null;
                                bool timeoutOk = duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 30,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => slowStream = new DirectRestoreTestStream(blockWriteUntilCancel: true, disposeGate: closeGate));
                                bool enteredDispose = slowStream != null && slowStream.DisposeEntered.Wait(1500);
                                bool unsettledWhileClosing = duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true);
                                closeGate.Set();
                                long settleDeadline = Environment.TickCount64 + 2000;
                                while (Environment.TickCount64 < settleDeadline && duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true))
                                    Thread.Sleep(15);
                                bool settledAfterClose = !duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true);

                                // Also verify a close failure stays unsettled while device is present and clears once unplugged
                                using var failGate = new ManualResetEventSlim(true);
                                bool failCloseWriteOk = duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 150,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => new DirectRestoreTestStream(blockWriteUntilCancel: false, disposeGate: failGate, throwOnDispose: true));
                                bool failStaysUnsettled = duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true);
                                bool failClearsOnUnplug = !duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => false);

                                Check(!timeoutOk && enteredDispose && unsettledWhileClosing && settledAfterClose &&
                                      failCloseWriteOk && failStaysUnsettled && failClearsOnUnplug,
                                      "Engine.TryWriteDirectUsbRestoreAudioHapticsCore tracks deferred timeout close and sync close failure in UnsettledCleanupTracker");

                                // B1-R2a + B2-R3: IRP ignoring cancellation completes AFTER Dispose() finishes -> stays unsettled AND keeps
                                // hardwareOpGate lease held (reclaim refused) until bgWrite truly completes!
                                var stubbornWriteTcs = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                DirectRestoreTestStream? stubbornStream = null;
                                bool stubbornWriteOk = duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 30,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => stubbornStream = new DirectRestoreTestStream(externalWriteTask: stubbornWriteTcs.Task));
                                bool stubbornDisposed = stubbornStream != null && stubbornStream.DisposeEntered.Wait(1500);
                                Thread.Sleep(40); // allow Dispose() to finish while stubbornWriteTcs is still pending
                                bool unsettledAfterDisposeBeforeIrp = duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true);
                                bool activeLeaseDuringDeferred = duEng.IsDirectUsbRestoreActive;
                                bool reclaimBlockedDuringDeferred = !duEng.TryAcquireReclaimReservation();
                                stubbornWriteTcs.TrySetResult();
                                long irpSettleDeadline = Environment.TickCount64 + 2000;
                                while (Environment.TickCount64 < irpSettleDeadline && (duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true) || duEng.IsDirectUsbRestoreActive))
                                    Thread.Sleep(15);
                                bool settledAfterIrpDone = !duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true) && !duEng.IsDirectUsbRestoreActive;
                                bool reclaimAllowedAfterDeferred = duEng.TryAcquireReclaimReservation();
                                if (reclaimAllowedAfterDeferred) duEng.ReleaseReclaimReservation();

                                // B1-R2b: Sync WriteAsync throw paired with Dispose() throw still records close failure in tracker
                                bool syncThrowCloseOk = duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 150,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => new DirectRestoreTestStream(throwOnWriteAsyncSync: true, throwOnDispose: true));
                                bool syncThrowStaysUnsettled = duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => true);
                                bool syncThrowClearsUnplug = !duEng.HasUnsettledCleanupForTesting(usbDs5Path, _ => false);

                                Check(!stubbornWriteOk && stubbornDisposed && unsettledAfterDisposeBeforeIrp &&
                                      activeLeaseDuringDeferred && reclaimBlockedDuringDeferred && settledAfterIrpDone && reclaimAllowedAfterDeferred &&
                                      !syncThrowCloseOk && syncThrowStaysUnsettled && syncThrowClearsUnplug,
                                      "B1-R2 & B2-R3: DeferredCleanupTask awaits full bgWrite & holds hardwareOpGate lease until completion, and sync WriteAsync+Dispose failures stay unsettled");

                                // B2-R2 + B2-R3: Mutual exclusion under hardwareOpGate between TryWriteDirectUsbRestoreAudioHapticsCore and reclaim / trim / BT disconnect
                                int reclaimBlockedOpens = 0;
                                bool reclaimAcquired = duEng.TryAcquireReclaimReservation();
                                bool blockedByReclaim = !duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 50,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => { reclaimBlockedOpens++; return new DirectRestoreTestStream(); });
                                duEng.ReleaseReclaimReservation();

                                bool trimAcquired = duEng.TryBeginMemoryTrimOp();
                                bool blockedByTrim = !duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 50,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => { reclaimBlockedOpens++; return new DirectRestoreTestStream(); });
                                duEng.EndMemoryTrimOp();

                                bool btDiscAcquired = duEng.TryBeginBtIdleDisconnectOp();
                                bool blockedByBtDisc = !duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 50,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => { reclaimBlockedOpens++; return new DirectRestoreTestStream(); });
                                duEng.EndBtIdleDisconnectOp();

                                var inFlightWriteTcs = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                var inFlightStream = new DirectRestoreTestStream(externalWriteTask: inFlightWriteTcs.Task);
                                var opTask = System.Threading.Tasks.Task.Run(() => duEng.TryWriteDirectUsbRestoreAudioHapticsCore(
                                    expectedDeviceGen: 77,
                                    timeoutMs: 2000,
                                    isPhysicalCheck: _ => true,
                                    openStreamOverride: _ => inFlightStream));
                                bool opEnteredWrite = inFlightStream.WriteEntered.Wait(1500);
                                bool activeFlagWhileInFlight = duEng.IsDirectUsbRestoreActive;
                                bool reclaimRefusedWhileInFlight = !duEng.TryAcquireReclaimReservation();
                                inFlightWriteTcs.TrySetResult();
                                bool opCompletedOk = opTask.Wait(2000) && opTask.Result;
                                bool reclaimAllowedAfterOp = duEng.TryAcquireReclaimReservation();
                                if (reclaimAllowedAfterOp) duEng.ReleaseReclaimReservation();

                                // M5-R3: UnsettledCleanupTracker delete+recreate ABA protection (stale present=false must not delete recreated Entry)
                                var abaTracker = new Engine.UnsettledCleanupTracker();
                                abaTracker.Record(usbDs5Path, () => false);
                                bool abaHasProtected = abaTracker.HasUnsettled(usbDs5Path, ignoredPath =>
                                {
                                    // Simulate concurrent delete of Entry #1 and recreation of Entry #2 on the exact same path
                                    abaTracker.HasUnsettled(usbDs5Path, innerPath => false);
                                    abaTracker.Record(usbDs5Path, () => false);
                                    return false; // stale outer probe reports not-present
                                });
                                bool abaEntrySurvivedHas = abaTracker.TrackedPathCount == 1 && abaTracker.HasUnsettled(usbDs5Path, _ => true);

                                bool abaPruneRan = false;
                                abaTracker.Prune(ignoredPath =>
                                {
                                    abaPruneRan = true;
                                    abaTracker.HasUnsettled(usbDs5Path, innerPath => false);
                                    abaTracker.Record(usbDs5Path, () => false);
                                    return false;
                                });
                                bool abaEntrySurvivedPrune = abaPruneRan && abaTracker.TrackedPathCount == 1 && abaTracker.HasUnsettled(usbDs5Path, _ => true);

                                // M6: Strict USB devnode classifier rejects BTH\ / BTHENUM\ / BTHLEDEVICE\ / ROOT\ and #bth paths
                                int bthOpenCount = 0;
                                bool m6Rejected = Reports.TryClassifyUsbPhysicalInstanceId(@"BTH\VID_054C&PID_0CE6\0001") == false &&
                                    Reports.TryClassifyUsbPhysicalInstanceId(@"BTHENUM\DEV_AABBCCDDEEFF\8&1122") == false &&
                                    Reports.TryClassifyUsbPhysicalInstanceId(@"BTHLEDEVICE\DEV_AABB\0001") == false &&
                                    Reports.TryClassifyUsbPhysicalInstanceId(@"ROOT\USB\0000") == false &&
                                    !Reports.TryWriteUsbRestoreAudioHapticsTracked(@"\\?\hid#bth_vid_054c&pid_0ce6#8&1111#{4d1e55b2-f16f-11cf-88cb-001111000030}", isBluetooth: false, isPhysicalCheck: _ => true, openStreamOverride: _ => { bthOpenCount++; return new DirectRestoreTestStream(); }).Succeeded &&
                                    bthOpenCount == 0;

                                Check(reclaimAcquired && blockedByReclaim && trimAcquired && blockedByTrim && btDiscAcquired && blockedByBtDisc &&
                                      reclaimBlockedOpens == 0 && opEnteredWrite && activeFlagWhileInFlight && reclaimRefusedWhileInFlight &&
                                      opCompletedOk && reclaimAllowedAfterOp &&
                                      abaHasProtected && abaEntrySurvivedHas && abaEntrySurvivedPrune && m6Rejected,
                                      "B2-R3, M5-R3 & M6: hardwareOpGate mutually excludes restore with reclaim/trim/BT-disconnect, tracker blocks delete+recreate ABA, and strict USB classifier rejects BTH/BTHENUM/ROOT");
                            }

                            // B3: Direct02 coalesced RELEASE_LEDS (0x08) + non-zero player LED (0x10) splits into ordered packets (0x08 first, then 0x10)
                            // and requeuing deferred 0x10 underneath a newer release-only 0x08 prevents stale resurrection
                            var d02SplitPending = new byte[47];
                            bool d02SplitHasPending = false;
                            var d02Release = new byte[47]; d02Release[1] = 0x08;
                            var d02Player = new byte[47]; d02Player[1] = 0x10; d02Player[43] = 0x0A;
                            BluetoothPacer.MergeStateBody47(d02SplitPending, d02Release);
                            BluetoothPacer.MergeStateBody47(d02SplitPending, d02Player);
                            d02SplitHasPending = true;

                            var d02Pkt1 = new byte[47];
                            var d02Deferred = new byte[47];
                            bool d02Ok1 = Engine.PrepareDirect02PacketForSend(
                                d02Pkt1, d02Deferred, d02SplitPending, rumblePct: 100,
                                overrideTriggers: false, overrideLight: false, suppressGameRumble: false,
                                suppressGameMicLed: false, voiceCoilActive: false, allowMotorStop: false,
                                overridePlayerLeds: false, out bool d02HasDef);
                            // Simulate packet 1 succeeding -> requeue deferred 0x10 into empty pending queue -> packet 2 sends 0x10 cleanly
                            Array.Clear(d02SplitPending); d02SplitHasPending = false;
                            if (d02HasDef) BluetoothPacer.RequeueFailedState47(d02SplitPending, ref d02SplitHasPending, d02Deferred);
                            var d02Pkt2 = new byte[47];
                            var d02Def2 = new byte[47];
                            bool d02Ok2 = Engine.PrepareDirect02PacketForSend(
                                d02Pkt2, d02Def2, d02SplitPending, rumblePct: 100,
                                overrideTriggers: false, overrideLight: false, suppressGameRumble: false,
                                suppressGameMicLed: false, voiceCoilActive: false, allowMotorStop: false,
                                overridePlayerLeds: false, out bool d02HasDef2);

                            // Also verify newer release-only 0x08 arriving while pkt 1 was in flight supersedes deferred 0x10
                            var d02PendingNewerRel = new byte[47];
                            d02PendingNewerRel[1] = 0x08;
                            bool d02HasNewerRel = true;
                            BluetoothPacer.RequeueFailedState47(d02PendingNewerRel, ref d02HasNewerRel, d02Deferred);

                            Check(d02Ok1 && d02HasDef &&
                                  (d02Pkt1[1] & 0x08) == 0x08 && (d02Pkt1[1] & 0x10) == 0 && d02Pkt1[43] == 0 &&
                                  d02Deferred[1] == 0x10 && d02Deferred[43] == 0x0A &&
                                  d02Ok2 && !d02HasDef2 && (d02Pkt2[1] & 0x10) == 0x10 && (d02Pkt2[1] & 0x08) == 0 && d02Pkt2[43] == 0x0A &&
                                  (d02PendingNewerRel[1] & 0x08) == 0x08 && (d02PendingNewerRel[1] & 0x10) == 0 && d02PendingNewerRel[43] == 0,
                                  "Direct02 splits merged RELEASE_LEDS (0x08) + non-zero player LED (0x10) into ordered packets and lets newer 0x08 supersede deferred 0x10");
                        }

                        byte[] srcStereo2 = [1, 2, 3, 4, 5, 6, 7, 8];
                        var dstQuad2 = new byte[16];
                        UsbAudioBridge.PackToQuad(srcStereo2, 2, 2, dstQuad2);
                        Check(dstQuad2[0] == 1 && dstQuad2[3] == 4 && dstQuad2[4] == 0 && dstQuad2[7] == 0 && dstQuad2[8] == 5 && dstQuad2[11] == 8 && dstQuad2[15] == 0,
                              "UsbAudioBridge.PackToQuad zero-pads ch2/ch3 when input is 2ch");

                        byte[] srcQuad2 = [10, 20, 30, 40, 50, 60, 70, 80, 11, 21, 31, 41, 51, 61, 71, 81];
                        var dstStereo2 = new byte[8];
                        UsbAudioBridge.PackToStereo(srcQuad2, 4, 2, dstStereo2);
                        Check(dstStereo2.SequenceEqual(new byte[] { 10, 20, 30, 40, 11, 21, 31, 41 }),
                              "UsbAudioBridge.PackToStereo extracts ch0/ch1 speaker channels cleanly for 2ch fallback");

                        // Exact Sony DualSense hardware bytes: Weapon (Start=20,Strength=75 -> 25 14 00 05 00...), Bow (Start=10,Strength=75 -> 22 22 00 25 00...)
                        var wEff = new byte[11];
                        new TriggerSetting(TriggerStyle.Weapon, Start: 20, Strength: 75).Encode(wEff);
                        var wMax = new byte[11];
                        new TriggerSetting(TriggerStyle.Weapon, Start: 90, Strength: 100).Encode(wMax);
                        var bEff = new byte[11];
                        new TriggerSetting(TriggerStyle.Bow, Start: 10, Strength: 75).Encode(bEff);
                        var bMax = new byte[11];
                        new TriggerSetting(TriggerStyle.Bow, Start: 90, Strength: 1).Encode(bMax);
                        Check(wEff.SequenceEqual(new byte[] { 0x25, 0x14, 0x00, 0x05, 0, 0, 0, 0, 0, 0, 0 }) &&
                              wMax.SequenceEqual(new byte[] { 0x25, 0x80, 0x01, 0x07, 0, 0, 0, 0, 0, 0, 0 }) &&
                              bEff.SequenceEqual(new byte[] { 0x22, 0x22, 0x00, 0x25, 0, 0, 0, 0, 0, 0, 0 }) &&
                              bMax.SequenceEqual(new byte[] { 0x22, 0x80, 0x01, 0x00, 0, 0, 0, 0, 0, 0, 0 }),
                              "TriggerSetting.Encode matches exact DualSense Weapon (0x25) & Bow (0x22) bytes including zone boundaries");

                        var wbPair = new TriggerPair(true, new TriggerSetting(TriggerStyle.Weapon, 20, 75), new TriggerSetting(TriggerStyle.Bow, 10, 80));
                        var wbProf = new Profile { Mode = OutputMode.DS5, OverrideNativeTriggers = true, TriggerEffects = wbPair };
                        var wbLoaded = Profile.FromSingleJson(wbProf.ToSingleJson());
                        Check(wbLoaded.TriggerEffects == wbPair && wbLoaded.OverrideNativeTriggers,
                              "Profile JSON round-trips Weapon and Bow trigger styles cleanly");

                        // Unresolved devnode must classify as null (unknown), NEVER false (virtual), while ROOT\ classifies as false
                        Check(Reports.TryClassifyInstanceId(@"ROOT\USB\0000") == false &&
                              Reports.TryClassifyInstanceId(@"USB\VID_054C&PID_0CE6\NONEXISTENT_DEVNODE_TEST") == null,
                              "Reports.TryClassifyInstanceId distinguishes confirmed virtual vs unknown devnodes");

                        var emptyRest = AudioGuard.RestoreHijackedDefaults(default);
                        var snapDef = AudioGuard.CaptureNonDualSenseDefaults();
                        Check(!emptyRest.RestoredRender && !emptyRest.RestoredCapture && snapDef.RenderConsole != null,
                              "AudioGuard default-audio snapshot & restore handle default/empty snapshots safely");

                        // 3.5mm jack status parsing (b[53] & 0x01 after report ID), HeadphonePlugDetector debounce, & baseline clamp
                        {
                            byte[] usbHpOn = new byte[64]; usbHpOn[0] = 0x01; usbHpOn[54] = 0x01;
                            byte[] usbHpOff = new byte[64]; usbHpOff[0] = 0x01; usbHpOff[54] = 0x08;
                            byte[] brief10 = new byte[10]; brief10[0] = 0x01;
                            byte[] btHpOn = new byte[78]; btHpOn[0] = 0x31; btHpOn[1] = 0x01; btHpOn[55] = 0x03;
                            BinaryPrimitives.WriteUInt32LittleEndian(btHpOn.AsSpan(74, 4), Reports.Crc(0xa1, btHpOn.AsSpan(0, 74)));
                            bool okUsbOn = Frame.Parse(usbHpOn, out var fUsbOn);
                            bool okUsbOff = Frame.Parse(usbHpOff, out var fUsbOff);
                            bool okBrief = Frame.Parse(brief10, out var fBrief);
                            bool okBtOn = Frame.Parse(btHpOn, out var fBtOn);
                            Check(okUsbOn && fUsbOn.HeadphonePlugged &&
                                  okUsbOff && !fUsbOff.HeadphonePlugged &&
                                  okBrief && !fBrief.HeadphonePlugged &&
                                  okBtOn && fBtOn.HeadphonePlugged,
                                  "Frame.Parse decodes DualSense 3.5mm headphone jack bit (0x01) across USB 0x01, BT 0x31, and brief reports");

                            var det = new HeadphonePlugDetector();
                            bool initFire = det.Update(fUsbOn, 1); // Already plugged on connect -> must NOT fire
                            bool gen2Init = det.Update(fUsbOff, 2); // Unplugged baseline on gen 2
                            bool g1 = det.Update(fUsbOn, 2);
                            bool g2 = det.Update(fUsbOn, 2);
                            bool resetBounce = det.Update(fUsbOff, 2); // Bounce back cancels debounce
                            bool p1 = det.Update(fUsbOn, 2);
                            bool p2 = det.Update(fUsbOn, 2);
                            bool p3 = det.Update(fUsbOn, 2); // 3rd consecutive true -> FIRES!
                            bool p4 = det.Update(fUsbOn, 2); // Stays plugged -> no duplicate fire
                            bool u1 = det.Update(fUsbOff, 2);
                            bool u2 = det.Update(fUsbOff, 2);
                            bool u3 = det.Update(fUsbOff, 2); // Unplugged settled
                            bool r1 = det.Update(fUsbOn, 2);
                            bool r2 = det.Update(fUsbOn, 2);
                            bool r3 = det.Update(fUsbOn, 2); // Second plug-in fires cleanly
                            bool gen3Plugged = det.Update(fUsbOn, 3); // New generation already plugged -> must NOT fire
                            Check(!initFire && !gen2Init && !g1 && !g2 && !resetBounce &&
                                  !p1 && !p2 && p3 && !p4 && !u1 && !u2 && !u3 &&
                                  !r1 && !r2 && r3 && !gen3Plugged,
                                  "HeadphonePlugDetector debounces live 3.5mm 0->1 insertions without false triggers on connect or bounce");

                            Check(AudioGuard.ComputeDirectSetupTargetVolume(100, headphonePlugged: false) == AudioGuard.OptimalDirectSpeakerPercent &&
                                  AudioGuard.ComputeDirectSetupTargetVolume(100, headphonePlugged: true) == AudioGuard.SafeHeadphoneMaxPercent &&
                                  AudioGuard.ComputeDirectSetupTargetVolume(0, headphonePlugged: true) == AudioGuard.SafeHeadphoneMaxPercent &&
                                  AudioGuard.ComputeDirectSetupTargetVolume(20, headphonePlugged: true) == 20 &&
                                  AudioGuard.ComputeDirectSetupTargetVolume(100, headphonePlugged: null) == AudioGuard.SafeHeadphoneMaxPercent &&
                                  AudioGuard.ComputeDirectSetupTargetVolume(20, headphonePlugged: null) == 20,
                                  "AudioGuard.ComputeDirectSetupTargetVolume picks 80% only when confirmed speaker, caps >35%/0% to 35% for headset or unknown jack state, and preserves quiet volume");

                            var agTest = new AudioGuard();
                            agTest.SeedOwnedRenderBaselineForTest(1.0f);
                            agTest.AdoptSavedRenderBaseline(35, clampOnly: true);
                            float afterClamp = agTest.SavedRenderBaselineForTest;
                            agTest.AdoptSavedRenderBaseline(80, clampOnly: true); // clampOnly must not raise baseline
                            float afterClampHigh = agTest.SavedRenderBaselineForTest;
                            agTest.AdoptSavedRenderBaseline(80, clampOnly: false); // explicit set updates baseline
                            float afterSet = agTest.SavedRenderBaselineForTest;
                            int prevSafetyState = AudioGuard.PhysicalHeadphoneSafetyState;
                            try
                            {
                                AudioGuard.SetPhysicalHeadphoneSafetyState(-1); // Unknown jack before first HID report -> must clamp restore!
                                bool unknownClamps = AudioGuard.IsPhysicalHeadphoneSafetyActive;
                                AudioGuard.SetPhysicalHeadphoneSafetyState(1); // Plugged -> must clamp restore!
                                bool pluggedClamps = AudioGuard.IsPhysicalHeadphoneSafetyActive;
                                AudioGuard.SetPhysicalHeadphoneSafetyState(0); // Confirmed unplugged -> safe to restore full baseline
                                bool unpluggedFree = !AudioGuard.IsPhysicalHeadphoneSafetyActive;
                                Check(unknownClamps && pluggedClamps && unpluggedFree,
                                      "AudioGuard tri-state PhysicalHeadphoneSafetyState clamps both unknown (-1) and plugged (1) states until confirmed unplugged (0)");
                            }
                            finally
                            {
                                AudioGuard.SetPhysicalHeadphoneSafetyState(prevSafetyState);
                            }

                            float safeReleaseHp = AudioGuard.ComputeSafeReleaseRestoreScalar(1.0f, headphoneSafetyActive: true);
                            float safeReleaseSpk = AudioGuard.ComputeSafeReleaseRestoreScalar(1.0f, headphoneSafetyActive: false);
                            Check(Math.Abs(afterClamp - 0.35f) < 0.001f &&
                                  Math.Abs(afterClampHigh - 0.35f) < 0.001f &&
                                  Math.Abs(afterSet - 0.80f) < 0.001f &&
                                  Math.Abs(safeReleaseHp - 0.35f) < 0.001f &&
                                  Math.Abs(safeReleaseSpk - 1.0f) < 0.001f,
                                  "AudioGuard.AdoptSavedRenderBaseline & ComputeSafeReleaseRestoreScalar prevent 100% restore into connected headphones");
                        }

                        // Exact 40-byte native WAVEFORMATEXTENSIBLE golden ABI buffers (48 kHz 4ch Quadraphonic 0x33, PCM16 & IEEE float32)
                        byte[] expectedQuadPcm =
                        [
                            0xFE, 0xFF, 0x04, 0x00, 0x80, 0xBB, 0x00, 0x00,
                            0x00, 0xDC, 0x05, 0x00, 0x08, 0x00, 0x10, 0x00,
                            0x16, 0x00, 0x10, 0x00, 0x33, 0x00, 0x00, 0x00,
                            0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
                            0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
                        ];
                        byte[] expectedQuadFloat =
                        [
                            0xFE, 0xFF, 0x04, 0x00, 0x80, 0xBB, 0x00, 0x00,
                            0x00, 0xB8, 0x0B, 0x00, 0x10, 0x00, 0x20, 0x00,
                            0x16, 0x00, 0x20, 0x00, 0x33, 0x00, 0x00, 0x00,
                            0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
                            0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
                        ];
                        var qPcm = AudioGuard.BuildQuadWaveFormatExtensibleBytes(48000, 16, ieeeFloat: false);
                        var qFlt = AudioGuard.BuildQuadWaveFormatExtensibleBytes(48000, 32, ieeeFloat: true);
                        var skippedQuad = AudioGuard.TryEnsureQuadraphonicById(null, allowSystemFormatChange: true);
                        var disabledQuad = AudioGuard.TryEnsureQuadraphonicById("dummy", allowSystemFormatChange: false);
                        Check(qPcm.SequenceEqual(expectedQuadPcm) && qFlt.SequenceEqual(expectedQuadFloat) &&
                              !skippedQuad.Changed && !disabledQuad.Changed,
                              "AudioGuard Quadraphonic 40B WAVEFORMATEXTENSIBLE golden ABI bytes & guard checks match exactly");

                        // Subtle micro-haptics (-47.4 dBFS @ 80% gain, sub-0.5 LSB where hard rounding output zero) survive 8-bit error diffusion,
                        // while constant DC bias (+32) is rejected by the 6 Hz DC blocker and zero drain decays cleanly without phantom replay.
                        {
                            var subtle512 = new short[BluetoothPacer.TickInputFrames * 2];
                            var out64 = new byte[64];
                            BluetoothPacer.BiquadState sL = default, sR = default;
                            int nonZeroSubtleL = 0, nonZeroSubtleR = 0;
                            for (int chunk = 0; chunk < 3; chunk++)
                            {
                                for (int i = 0; i < BluetoothPacer.TickInputFrames; i++)
                                {
                                    int sampleIdx = chunk * BluetoothPacer.TickInputFrames + i;
                                    short sampleVal = (short)Math.Round(Math.Sin(2.0 * Math.PI * 110.0 * sampleIdx / 48000.0) * 140.0);
                                    subtle512[i * 2] = sampleVal;
                                    subtle512[i * 2 + 1] = sampleVal;
                                }
                                if (BluetoothPacer.DownsampleHaptics512To32(subtle512, out64, 0.8, ref sL, ref sR))
                                {
                                    for (int k = 0; k < 64; k += 2)
                                    {
                                        if (out64[k] != 0) nonZeroSubtleL++;
                                        if (out64[k + 1] != 0) nonZeroSubtleR++;
                                    }
                                }
                            }
                            var silent512 = new short[BluetoothPacer.TickInputFrames * 2];
                            BluetoothPacer.BiquadState zL = default, zR = default;
                            bool silentActive = BluetoothPacer.DownsampleHaptics512To32(silent512, out64, 1.0, ref zL, ref zR);
                            bool allZero = true;
                            for (int k = 0; k < 64; k++) if (out64[k] != 0) { allZero = false; break; }

                            // DC bias (+32 counts sustained) must be rejected by DC blocker so it cannot hold BT traffic awake.
                            var dc512 = new short[BluetoothPacer.TickInputFrames * 2];
                            Array.Fill(dc512, (short)32);
                            BluetoothPacer.BiquadState dcL = default, dcR = default;
                            bool dcTailActive = false;
                            for (int chunk = 0; chunk < 40; chunk++)
                            {
                                bool act = BluetoothPacer.DownsampleHaptics512To32(dc512, out64, 0.8, ref dcL, ref dcR);
                                if (chunk >= 30 && act) dcTailActive = true;
                            }

                            Check(nonZeroSubtleL >= 4 && nonZeroSubtleR >= 4 && !silentActive && allZero && !dcTailActive,
                                  $"BluetoothPacer subtle micro-haptics survive error diffusion (L={nonZeroSubtleL}, R={nonZeroSubtleR}), DC bias blocked & silence bit-exact");
                        }

                        // Tray focus grace window, shell-transition allowlist & admin-only pipe ACL + peer path check
                        Check(TrayCoordinator.ShouldDeferDismissForGrace(1000, 1380, isPinned: false) &&
                              !TrayCoordinator.ShouldDeferDismissForGrace(1380, 1380, isPinned: false) &&
                              !TrayCoordinator.ShouldDeferDismissForGrace(1000, 1380, isPinned: true) &&
                              !TrayCoordinator.ShouldDeferDismissForGrace(1000, 0, isPinned: false) &&
                              TrayCoordinator.IsShellTransitionTarget("TopLevelWindowForOverflowXamlIsland", "") &&
                              TrayCoordinator.IsShellTransitionTarget("", @"C:\Windows\SystemApps\StartMenuExperienceHost.exe") &&
                              !TrayCoordinator.IsShellTransitionTarget("Chrome_WidgetWin_1", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
                              "TrayCoordinator grace & shell-transition allowlist protect tray/Start handoff without stealing focus from real apps");
                        {
                            var pipeAcl = Shell.CreateAdminOnlyPipeSecurity();
                            var rules = pipeAcl.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(System.Security.Principal.SecurityIdentifier));
                            var adminSid = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
                            Check(rules.Count == 1 &&
                                  rules[0] is System.IO.Pipes.PipeAccessRule par &&
                                  par.IdentityReference.Equals(adminSid) &&
                                  par.PipeAccessRights.HasFlag(System.IO.Pipes.PipeAccessRights.ReadWrite),
                                  "Shell.CreateAdminOnlyPipeSecurity grants pipe ReadWrite exclusively to BuiltinAdministrators");
                        }
                        Check(Shell.IsSameBinaryPeer(Environment.ProcessId + 1, @"C:\Apps\DualFusion.exe", @"c:\apps\dualfusion.exe") &&
                              !Shell.IsSameBinaryPeer(Environment.ProcessId, @"C:\Apps\DualFusion.exe", @"C:\Apps\DualFusion.exe") &&
                              !Shell.IsSameBinaryPeer(0, @"C:\Apps\DualFusion.exe", @"C:\Apps\DualFusion.exe") &&
                              !Shell.IsSameBinaryPeer(Environment.ProcessId + 1, @"C:\Apps\Other.exe", @"C:\Apps\DualFusion.exe") &&
                              !Shell.IsSameBinaryPeer(Environment.ProcessId + 1, "", @"C:\Apps\DualFusion.exe"),
                              "Shell.IsSameBinaryPeer strictly verifies peer PID and matching executable path");

                        // HeadlessHost admin takeover: STA-serialized decision, immediate cross-thread wake/quit, rollback & UI handoff rebind
                        {
                            // 1) Cross-thread takeover decision & PostDispatch(4) must marshal onto the STA pump, wake GetMessageW immediately (no timer), and never pollute STA or ThreadPool queues with WM_QUIT.
                            var gate = new HeadlessTakeoverGate();
                            using var staReady = new ManualResetEventSlim(false);
                            Shell? testShell = null;
                            int staThreadId = 0, decisionThreadId = 0, quitThreadId = 0;
                            bool paused = true, wantQuit = false, handoffBlockedWhileReserved = false, staQueuePolluted = false;
                            Exception? staErr = null;
                            var staThread = new Thread(() =>
                            {
                                staThreadId = Environment.CurrentManagedThreadId;
                                try
                                {
                                    Shell? localShell = null;
                                    using var s = localShell = new Shell(id =>
                                    {
                                        if (id == 4 && HeadlessHost.BeginQuitAndWakePump(gate, localShell, paused))
                                        {
                                            quitThreadId = Environment.CurrentManagedThreadId;
                                            wantQuit = true;
                                        }
                                    }, testing: true);
                                    s.AppWake += code =>
                                    {
                                        if (code == HeadlessHost.WakeAdminTakeover)
                                        {
                                            decisionThreadId = Environment.CurrentManagedThreadId;
                                            gate.ProcessPendingTakeoverOnSta(paused);
                                            handoffBlockedWhileReserved = !gate.TryBeginUiHandoffOnSta(() => s.BeginAdminTakeoverHandoff());
                                        }
                                    };
                                    s.BindAdminTakeoverHandler(() => gate.RequestTakeoverAsync(() => s.TryPostAppWake(HeadlessHost.WakeAdminTakeover)));
                                    testShell = s;
                                    staReady.Set();
                                    HeadlessHost.RunMessagePump(() => gate.IsExited);
                                    staQueuePolluted = HeadlessHost.DrainThreadQueueForTest().SawQuit;
                                    gate.CompleteLoopExitOnSta(wantQuit, paused, () => s.BeginAdminTakeoverHandoff());
                                }
                                catch (Exception ex) { staErr = ex; staReady.Set(); }
                            });
                            staThread.SetApartmentState(ApartmentState.STA);
                            staThread.IsBackground = true;
                            staThread.Start();
                            Check(staReady.Wait(3000) && staErr == null && testShell != null, "Headless takeover test STA host started");
                            var workerResult = System.Threading.Tasks.Task.Run(async () =>
                            {
                                int evalCallerTid = Environment.CurrentManagedThreadId;
                                var decision = await testShell!.EvaluateTakeoverDecisionAsync(CancellationToken.None);
                                int dispatchCallerTid = Environment.CurrentManagedThreadId;
                                var sw = Stopwatch.StartNew();
                                bool posted = testShell.PostDispatch(4);
                                bool workerQueuePolluted = HeadlessHost.DrainThreadQueueForTest().SawQuit;
                                bool exited = staThread.Join(1500);
                                long elapsedMs = sw.ElapsedMilliseconds;
                                return (evalCallerTid, dispatchCallerTid, decision, posted, exited, elapsedMs, workerQueuePolluted);
                            }).GetAwaiter().GetResult();
                            Check(staErr == null &&
                                  workerResult.decision.Accepted && workerResult.decision.Paused &&
                                  decisionThreadId == staThreadId && decisionThreadId != workerResult.evalCallerTid &&
                                  handoffBlockedWhileReserved &&
                                  workerResult.posted && workerResult.exited && workerResult.elapsedMs < 1000 &&
                                  quitThreadId == staThreadId && quitThreadId != workerResult.dispatchCallerTid &&
                                  wantQuit && gate.IsExited && !staQueuePolluted && !workerResult.workerQueuePolluted,
                                  $"HeadlessHost cross-thread takeover serializes decision & quit on STA ({workerResult.elapsedMs}ms) without polluting STA or ThreadPool queues");

                            // 2) Aborted takeover before ACK releases reservation cleanly and stale abort callbacks cannot cancel a newer reservation.
                            var abortGate = new HeadlessTakeoverGate();
                            var req1 = abortGate.RequestTakeoverAsync(() => true);
                            abortGate.ProcessPendingTakeoverOnSta(paused: false);
                            var dec1 = req1.GetAwaiter().GetResult();
                            Check(dec1.Accepted && !dec1.Paused && dec1.OnAborted != null &&
                                  abortGate.IsTakeoverReserved && !abortGate.CanRunHeadlessAction &&
                                  !abortGate.TryBeginUiHandoffOnSta(() => { }),
                                  "HeadlessTakeoverGate reserves takeover and blocks UI handoff & pause mutations until ACK or abort");
                            dec1.OnAborted!();
                            Check(!abortGate.IsTakeoverReserved && abortGate.CanRunHeadlessAction,
                                  "Aborted takeover before ACK rolls back reservation cleanly");
                            var req2 = abortGate.RequestTakeoverAsync(() => true);
                            abortGate.ProcessPendingTakeoverOnSta(paused: true);
                            var dec2 = req2.GetAwaiter().GetResult();
                            dec1.OnAborted!(); // stale abort from req1 must not cancel req2
                            Check(dec2.Accepted && dec2.Paused && abortGate.IsTakeoverReserved,
                                  "Stale takeover abort callback cannot cancel a newer reservation");
                            dec2.OnAborted!();
                            Check(abortGate.TryBeginUiHandoffOnSta(() => { }) && abortGate.IsExited,
                                  "UI handoff succeeds cleanly once takeover reservation is released");

                            // 3) Seamless takeover across HeadlessHost -> App handoff window (both direct rebind wait & displaced pending takeover) + Dispose unblock.
                            using var handoffShell = new Shell(_ => { }, testing: true);
                            handoffShell.BeginAdminTakeoverHandoff();
                            var waitRebindTask = System.Threading.Tasks.Task.Run(() => handoffShell.EvaluateTakeoverDecisionAsync(CancellationToken.None, handoffWaitMs: 2500));
                            Thread.Sleep(40);
                            Check(!waitRebindTask.IsCompleted, "Shell waits for App rebind during HeadlessHost -> App handoff instead of returning spurious BUSY");
                            handoffShell.RebindDispatch(_ => { });
                            handoffShell.BindAdminTakeoverHandler(() => System.Threading.Tasks.Task.FromResult(new TakeoverDecision(Accepted: true, Paused: true)));
                            Check(waitRebindTask.Wait(1500) && waitRebindTask.Result.Accepted && waitRebindTask.Result.Paused,
                                  "Shell completes takeover using newly rebound App handler once UI handoff finishes");

                            var raceGate = new HeadlessTakeoverGate();
                            using var queuedPending = new ManualResetEventSlim(false);
                            handoffShell.BindAdminTakeoverHandler(() => raceGate.RequestTakeoverAsync(() => { queuedPending.Set(); return true; }));
                            var displacedTask = System.Threading.Tasks.Task.Run(() => handoffShell.EvaluateTakeoverDecisionAsync(CancellationToken.None, handoffWaitMs: 2500));
                            Check(queuedPending.Wait(1500), "Concurrent takeover queued on headless gate");
                            Check(raceGate.TryBeginUiHandoffOnSta(() => handoffShell.BeginAdminTakeoverHandoff()),
                                  "UI handoff transitions Shell into handoff-rebind state atomically");
                            Thread.Sleep(40);
                            Check(!displacedTask.IsCompleted, "Displaced headless takeover automatically transitions to awaiting App rebind");
                            handoffShell.BindAdminTakeoverHandler(() => System.Threading.Tasks.Task.FromResult(new TakeoverDecision(Accepted: true, Paused: false)));
                            Check(displacedTask.Wait(1500) && displacedTask.Result.Accepted && !displacedTask.Result.Paused,
                                  "Displaced headless takeover succeeds via rebound App handler without losing request");

                            handoffShell.BeginAdminTakeoverHandoff();
                            var disposeWaitTask = System.Threading.Tasks.Task.Run(() => handoffShell.EvaluateTakeoverDecisionAsync(CancellationToken.None, handoffWaitMs: 5000));
                            Thread.Sleep(40);
                            handoffShell.Dispose();
                            Check(disposeWaitTask.Wait(1000) && !disposeWaitTask.Result.Accepted,
                                  "Shell.Dispose immediately unblocks in-flight handoff takeover evaluation");

                            // 4) Committed takeover quit fallback (consume-once) + bounded decision timeout auto-rollback on late completion.
                            {
                                using var fallbackShell = new Shell(_ => { }, testing: true);
                                var lateGate = new HeadlessTakeoverGate();
                                using var lateResync = new ManualResetEventSlim(false);
                                fallbackShell.BindAdminTakeoverHandler(() => lateGate.RequestTakeoverAsync(() => true));
                                var timedOutEval = System.Threading.Tasks.Task.Run(() => fallbackShell.EvaluateTakeoverDecisionAsync(CancellationToken.None, handoffWaitMs: 500, decisionTimeoutMs: 200));
                                Check(timedOutEval.Wait(1500) && !timedOutEval.Result.Accepted,
                                      "Shell.EvaluateTakeoverDecisionAsync enforces bounded per-request decision timeout");
                                // Late STA resolution after caller timeout must automatically trigger OnAborted and unfreeze gate!
                                lateGate.ProcessPendingTakeoverOnSta(paused: false, onReservationCanceled: () => lateResync.Set());
                                Check(lateResync.Wait(1500) && !lateGate.IsTakeoverReserved && lateGate.CanRunHeadlessAction,
                                      "Late takeover approval after timeout auto-rolls back reservation cleanly");
                                Check(fallbackShell.CommitAndPostTakeoverQuit() &&
                                      fallbackShell.HasPendingCommittedTakeover &&
                                      fallbackShell.TryConsumeCommittedTakeover() &&
                                      !fallbackShell.HasPendingCommittedTakeover &&
                                      !fallbackShell.TryConsumeCommittedTakeover(),
                                      "Shell committed takeover quit tracks consume-once state for STA/UI timer fallback");
                            }

                            // 5) Regression: UI handoff with another posted message already queued MUST NOT leak WM_QUIT (0x0012)
                            //    into the STA queue handed to WinUI Application.Start (Win32 NtUserPeekMessage(WM_QUIT, WM_QUIT)
                            //    does not synthesize/consume QS_QUIT while any posted message remains in the queue), AND out-of-band
                            //    sent-message handoff inside blocked GetMessageW must still wake immediately via WM_NULL.
                            {
                                const uint wmUserPlus1 = 0x0401;
                                var handoffGate = new HeadlessTakeoverGate();
                                bool handoffSawQuit = true, handoffSawUserMsg = false;
                                Exception? handoffErr = null;
                                var handoffSta = new Thread(() =>
                                {
                                    try
                                    {
                                        Shell? localShell = null;
                                        using var s = localShell = new Shell(_ => { }, testing: true);
                                        s.AppWake += code =>
                                        {
                                            if (code == 100)
                                            {
                                                // Queue an ordinary message right as handoff exits RunMessagePump (mirrors WM_MOUSEMOVE/WM_TIMER/WM_DEVICECHANGE on tray click).
                                                HeadlessHost.PostThreadMessageForTest(wmUserPlus1);
                                                HeadlessHost.BeginUiHandoffAndWakePump(handoffGate, localShell);
                                            }
                                        };
                                        s.TryPostAppWake(100);
                                        HeadlessHost.RunMessagePump(() => handoffGate.IsExited);
                                        (handoffSawQuit, handoffSawUserMsg) = HeadlessHost.DrainThreadQueueForTest(wmUserPlus1);
                                        handoffGate.CompleteLoopExitOnSta(wantQuit: false, paused: false, () => s.BeginAdminTakeoverHandoff());
                                    }
                                    catch (Exception ex) { handoffErr = ex; }
                                });
                                handoffSta.SetApartmentState(ApartmentState.STA);
                                handoffSta.IsBackground = true;
                                handoffSta.Start();
                                Check(handoffSta.Join(2000) && handoffErr == null &&
                                      handoffGate.IsExited && handoffSawUserMsg && !handoffSawQuit,
                                      "HeadlessHost UI handoff with non-empty STA queue leaves zero WM_QUIT (0x0012) and preserves unrelated queued messages");

                                var wakeGate = new HeadlessTakeoverGate();
                                using var wakeStaReady = new ManualResetEventSlim(false);
                                nint wakeHwnd = 0;
                                bool wakeSawQuit = true;
                                Exception? wakeErr = null;
                                var wakeSta = new Thread(() =>
                                {
                                    try
                                    {
                                        Shell? localShell = null;
                                        using var s = localShell = new Shell(_ => { }, testing: true);
                                        s.AppWake += code =>
                                        {
                                            if (code == 101)
                                                HeadlessHost.BeginUiHandoffAndWakePump(wakeGate, localShell);
                                        };
                                        wakeHwnd = s.Hwnd;
                                        wakeStaReady.Set();
                                        HeadlessHost.RunMessagePump(() => wakeGate.IsExited);
                                        wakeSawQuit = HeadlessHost.DrainThreadQueueForTest().SawQuit;
                                        wakeGate.CompleteLoopExitOnSta(wantQuit: false, paused: false, () => s.BeginAdminTakeoverHandoff());
                                    }
                                    catch (Exception ex) { wakeErr = ex; wakeStaReady.Set(); }
                                });
                                wakeSta.SetApartmentState(ApartmentState.STA);
                                wakeSta.IsBackground = true;
                                wakeSta.Start();
                                Check(wakeStaReady.Wait(2000) && wakeErr == null && wakeHwnd != 0, "HeadlessHost blocked-GetMessageW wake STA host started");
                                var wakeSw = Stopwatch.StartNew();
                                // Synchronous SendMessage executes WndProc inside GetMessageW (like SetWinEventHook); WM_NULL must wake GetMessageW immediately.
                                Shell.SendMessage(wakeHwnd, Shell.WmAppWake, 101, 0);
                                bool wakeExited = wakeSta.Join(1500);
                                long wakeElapsedMs = wakeSw.ElapsedMilliseconds;
                                Check(wakeExited && wakeErr == null && wakeGate.IsExited && wakeElapsedMs < 1000 && !wakeSawQuit,
                                      $"HeadlessHost WM_NULL wake immediately unblocks GetMessageW from sent-message handoff ({wakeElapsedMs}ms) with zero WM_QUIT");

                                // 6) External WM_QUIT exiting GetMessageW while !gate.IsExited must resolve to silent quit
                                //    (never cold-launching WinUI) and accept any displaced pending takeover.
                                const uint wmQuitMsg = 0x0012;
                                var extGate = new HeadlessTakeoverGate();
                                var extPendingTakeover = extGate.RequestTakeoverAsync(() => true);
                                bool extShouldQuit = false, extSawLeftoverQuit = true, extWasExitedBeforeComplete = true;
                                Exception? extErr = null;
                                var extSta = new Thread(() =>
                                {
                                    try
                                    {
                                        using var s = new Shell(_ => { }, testing: true);
                                        HeadlessHost.PostThreadMessageForTest(wmQuitMsg);
                                        HeadlessHost.RunMessagePump(() => extGate.IsExited);
                                        extWasExitedBeforeComplete = extGate.IsExited;
                                        extShouldQuit = HeadlessHost.ShouldQuitAfterPumpExit(wantQuit: false, extGate);
                                        extSawLeftoverQuit = HeadlessHost.DrainThreadQueueForTest().SawQuit;
                                        extGate.CompleteLoopExitOnSta(extShouldQuit, paused: false, () => s.BeginAdminTakeoverHandoff());
                                    }
                                    catch (Exception ex) { extErr = ex; }
                                });
                                extSta.SetApartmentState(ApartmentState.STA);
                                extSta.IsBackground = true;
                                extSta.Start();
                                Check(extSta.Join(2000) && extErr == null &&
                                      !extWasExitedBeforeComplete && extShouldQuit &&
                                      !HeadlessHost.ShouldQuitAfterPumpExit(wantQuit: false, handoffGate) &&
                                      !extSawLeftoverQuit &&
                                      extPendingTakeover.Wait(1000) && extPendingTakeover.Result.Accepted && !extPendingTakeover.Result.HandedOff,
                                      "HeadlessHost external WM_QUIT exits silently instead of cold-launching WinUI and accepts pending takeover");
                            }
                        }

                        // ProfileDraftSession.MergeInto must keep Working reference-stable & arrays disjoint so follow-up TouchSwipe/KeyPicker edits work immediately after Save
                        {
                            var committedProf = new Profile { Mode = OutputMode.XInput, TouchSwipe = true };
                            var draftSess = new ProfileDraftSession();
                            draftSess.Bind(committedProf);
                            var capturedWorking = draftSess.Working;
                            int altZ = KeyboardOutput.Pack(0x5A, alt: true);
                            capturedWorking.TouchSwipeKeys[0] = altZ;
                            Check(draftSess.IsDirty && draftSess.DirtyCount == 1, "TouchSwipe initial edit marks draft dirty");
                            draftSess.MergeInto(committedProf);
                            Check(ReferenceEquals(draftSess.Working, capturedWorking) && !draftSess.IsDirty &&
                                  committedProf.TouchSwipeKeys[0] == altZ,
                                  "ProfileDraftSession.MergeInto commits cleanly while preserving Working reference for open editor controls");
                            // Immediate second edit on the SAME captured Working reference (without reopening page) must track dirty & merge cleanly without aliasing Baseline/committed
                            capturedWorking.TouchSwipeKeys[0] = KeyboardOutput.PresetSteamScreenshot;
                            capturedWorking.TouchSwipeTargets[1] = 3;
                            Check(draftSess.IsDirty && draftSess.DirtyCount == 2 &&
                                  committedProf.TouchSwipeKeys[0] == altZ &&
                                  draftSess.Baseline.TouchSwipeKeys[0] == altZ,
                                  "Follow-up TouchSwipe edits on captured draft stay isolated from Baseline/committed and immediately re-enable Save");
                            draftSess.MergeInto(committedProf);
                            Check(ReferenceEquals(draftSess.Working, capturedWorking) && !draftSess.IsDirty &&
                                  committedProf.TouchSwipeKeys[0] == KeyboardOutput.PresetSteamScreenshot && committedProf.TouchSwipeTargets[1] == 3,
                                  "Second consecutive SaveDraft merges updated TouchSwipe bindings cleanly");
                        }
                        Check(GeneralOptions.CurrentOnboardingVersion == 2 &&
                              0 < GeneralOptions.CurrentOnboardingVersion &&
                              1 < GeneralOptions.CurrentOnboardingVersion,
                              "CurrentOnboardingVersion=2 triggers the new 3-step OOBE once for new, v0.4.1, and v0.4.2 users");

                        // UsbAudioBridge: stop/resume flag race & 600ms error cooldown isolation, <15ms short-pulse prefill flush & drain,
                        // ArrayPool zero-alloc chunk lifecycle balance, and PackToQuad/PackToStereo/LinearResampler/DetectContent regressions.
                        {
                            // 1. Stop -> fast resume must not trip 600ms error cooldown or cancel an active stream
                            var lc = new UsbAudioBridge.StreamLifecycle();
                            const int quadPrefillBytes = (UsbAudioBridge.TargetRate * UsbAudioBridge.PrefillMinMs / 1000) * 8; // 5760 B
                            Check(lc.CanAttemptOpen(1000), "UsbAudioBridge lifecycle allows initial open");
                            lc.OnOpenSucceeded();
                            Check(lc.OnSamplesAdded(quadPrefillBytes, quadPrefillBytes, 1000) && lc.PlaybackStarted,
                                  "UsbAudioBridge starts playback immediately once >=15ms prefill is reached");
                            var dIdleObs = lc.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 0, now: 1000);
                            var dIdleClose = lc.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 0, now: 1000 + UsbAudioBridge.DrainTailMs);
                            Check(dIdleObs.Action == UsbAudioBridge.IdleAction.Wait && dIdleObs.WaitMs == UsbAudioBridge.DrainTailMs &&
                                  dIdleClose.Action == UsbAudioBridge.IdleAction.CloseOutput,
                                  "UsbAudioBridge measures WASAPI DrainTailMs from first empty-buffer observation before CloseOutput");
                            lc.OnClosed(byError: false, now: 1035);
                            Check(lc.CanAttemptOpen(1036) && lc.CanAttemptOpen(1050),
                                  "UsbAudioBridge normal stop close does NOT trigger 600ms error retry cooldown");

                            // Resume while draining cancels pending close seamlessly
                            lc.OnOpenSucceeded();
                            lc.OnSamplesAdded(quadPrefillBytes, quadPrefillBytes, 2000);
                            var dStartDrain = lc.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 1920, now: 2005);
                            var dCancelDrain = lc.EvaluateIdle(closeRequested: false, queueEmpty: true, bufferedBytes: 1920, now: 2010);
                            Check(dStartDrain.Action == UsbAudioBridge.IdleAction.Wait &&
                                  dCancelDrain.Action == UsbAudioBridge.IdleAction.Wait && !lc.IsDraining,
                                  "UsbAudioBridge cancels close-drain seamlessly when streaming resumes");

                            // Error open/close DOES enforce 600ms backoff, and RequestReopen clears it immediately
                            lc.OnOpenFailed(3000);
                            Check(!lc.CanAttemptOpen(3000) && !lc.CanAttemptOpen(3599) && lc.CanAttemptOpen(3600),
                                  "UsbAudioBridge enforces 600ms backoff after open failure");
                            lc.OnOpenSucceeded();
                            lc.OnClosed(byError: true, now: 4000);
                            Check(!lc.CanAttemptOpen(4599) && lc.CanAttemptOpen(4600),
                                  "UsbAudioBridge enforces 600ms backoff after error close");
                            lc.OnClosed(byError: true, now: 5000);
                            Check(!lc.CanAttemptOpen(5010), "UsbAudioBridge backoff active immediately after error");
                            lc.OnReopenRequested();
                            Check(lc.CanAttemptOpen(5010), "UsbAudioBridge RequestReopen clears error backoff immediately");

                            // 2. Short <15ms haptic pulse: timeout flush (stream stays open) & immediate Play + WASAPI tail drain (stream stops)
                            var pulseOpen = new UsbAudioBridge.StreamLifecycle();
                            pulseOpen.OnOpenSucceeded();
                            bool startedEarly = pulseOpen.OnSamplesAdded(3072, quadPrefillBytes, 1000); // 8ms < 15ms
                            var w0 = pulseOpen.EvaluateIdle(closeRequested: false, queueEmpty: true, bufferedBytes: 3072, now: 1000);
                            var wMid = pulseOpen.EvaluateIdle(closeRequested: false, queueEmpty: true, bufferedBytes: 3072, now: 1010);
                            var wFlush = pulseOpen.EvaluateIdle(closeRequested: false, queueEmpty: true, bufferedBytes: 3072, now: 1000 + UsbAudioBridge.PrefillFlushTimeoutMs);
                            Check(!startedEarly &&
                                  w0.Action == UsbAudioBridge.IdleAction.Wait && w0.WaitMs == UsbAudioBridge.PrefillFlushTimeoutMs &&
                                  wMid.Action == UsbAudioBridge.IdleAction.Wait && wMid.WaitMs == UsbAudioBridge.PrefillFlushTimeoutMs - 10 &&
                                  wFlush.Action == UsbAudioBridge.IdleAction.StartPlayback && pulseOpen.PlaybackStarted,
                                  "UsbAudioBridge flushes <15ms short pulse via PrefillFlushTimeoutMs instead of stalling forever");

                            var pulseStop = new UsbAudioBridge.StreamLifecycle();
                            pulseStop.OnOpenSucceeded();
                            bool stopStartedEarly = pulseStop.OnSamplesAdded(1920, quadPrefillBytes, 3000); // 5ms < 15ms
                            var dKick = pulseStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 1920, now: 3002);
                            var dStillBuf = pulseStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 512, now: 3012);
                            var dTailWait = pulseStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 0, now: 3022);
                            var dTailMid = pulseStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 0, now: 3022 + 10);
                            var dDone = pulseStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 0, now: 3022 + UsbAudioBridge.DrainTailMs);
                            Check(!stopStartedEarly &&
                                  dKick.Action == UsbAudioBridge.IdleAction.StartPlayback && dKick.WaitMs == UsbAudioBridge.DrainPollMs && pulseStop.PlaybackStarted && pulseStop.IsDraining &&
                                  dStillBuf.Action == UsbAudioBridge.IdleAction.Wait &&
                                  dTailWait.Action == UsbAudioBridge.IdleAction.Wait && dTailWait.WaitMs == UsbAudioBridge.DrainTailMs &&
                                  dTailMid.Action == UsbAudioBridge.IdleAction.Wait && dTailMid.WaitMs == UsbAudioBridge.DrainTailMs - 10 &&
                                  dDone.Action == UsbAudioBridge.IdleAction.CloseOutput,
                                  "UsbAudioBridge plays <15ms pulse on stop and drains buffered samples + full WASAPI tail from empty observation");

                            var emptyStop = new UsbAudioBridge.StreamLifecycle();
                            emptyStop.OnOpenSucceeded();
                            Check(emptyStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 0, now: 4000).Action == UsbAudioBridge.IdleAction.CloseOutput,
                                  "UsbAudioBridge closes unstarted empty output immediately on stop");

                            var stallStop = new UsbAudioBridge.StreamLifecycle();
                            stallStop.OnOpenSucceeded();
                            stallStop.OnSamplesAdded(1920, quadPrefillBytes, 5000);
                            stallStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 1920, now: 5000);
                            var dBeforeCap = stallStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 1920, now: 5000 + UsbAudioBridge.MaxDrainMs - 1);
                            var dAtCap = stallStop.EvaluateIdle(closeRequested: true, queueEmpty: true, bufferedBytes: 1920, now: 5000 + UsbAudioBridge.MaxDrainMs);
                            Check(dBeforeCap.Action == UsbAudioBridge.IdleAction.Wait && dAtCap.Action == UsbAudioBridge.IdleAction.CloseOutput,
                                  "UsbAudioBridge bounds drain duration with MaxDrainMs if output stalls");

                            // 3. PooledChunkQueue zero-alloc rent/return/eviction/clear balance & oversized-tail canary isolation
                            var qPool = new TrackingByteArrayPool();
                            var chunkQ = new UsbAudioBridge.PooledChunkQueue(maxChunks: 4, pool: qPool);
                            const int chunkBytes = 3840; // 480 frames * 4ch * 2B
                            var payload = new byte[chunkBytes];
                            for (int chunkIdx = 0; chunkIdx < 10; chunkIdx++)
                            {
                                Array.Fill(payload, (byte)(chunkIdx + 1));
                                Check(chunkQ.EnqueueCopy(payload, 4, 48000, hasContent: true, hasHaptics: false), $"PooledChunkQueue enqueue #{chunkIdx}");
                            }
                            Check(chunkQ.Count == 4 && qPool.TotalRents == 10 && qPool.TotalReturns == 6 && qPool.ActiveCount == 4 &&
                                  qPool.DoubleReturns == 0 && qPool.UnknownReturns == 0,
                                  "PooledChunkQueue returns evicted buffers immediately on full-queue overflow without leaks");

                            bool okDeq1 = chunkQ.TryDequeue(out var c1);
                            bool okDeq2 = chunkQ.TryDequeue(out var c2);
                            var packedCheck = new byte[chunkBytes];
                            if (okDeq1) UsbAudioBridge.PackToQuad(c1.Buffer.AsSpan(0, c1.Length), 4, chunkBytes / 8, packedCheck);
                            bool canaryOk = okDeq1 && okDeq2 &&
                                            c1.Length == chunkBytes && c1.Buffer.Length > chunkBytes &&
                                            c1.Buffer[0] == 7 && c1.Buffer[chunkBytes - 1] == 7 && c1.Buffer[chunkBytes] == TrackingByteArrayPool.Canary &&
                                            packedCheck[0] == 7 && packedCheck[^1] == 7 &&
                                            c2.Length == chunkBytes && c2.Buffer[0] == 8;
                            if (okDeq1) chunkQ.Return(c1);
                            if (okDeq2) chunkQ.Return(c2);
                            int cleared = chunkQ.Clear();
                            Check(canaryOk && cleared == 2 && chunkQ.IsEmpty &&
                                  qPool.TotalRents == 10 && qPool.TotalReturns == 10 && qPool.ActiveCount == 0 &&
                                  qPool.DoubleReturns == 0 && qPool.UnknownReturns == 0,
                                  "PooledChunkQueue respects exact chunk.Length (never reads pooled tail) and balances all rent/return/clear counts to 0");

                            // Epoch-stamped chunks preserve order cleanly and OutputFaultBox isolates per-instance faults
                            var epPool = new TrackingByteArrayPool();
                            var epQ = new UsbAudioBridge.PooledChunkQueue(maxChunks: 8, pool: epPool);
                            epQ.EnqueueCopy(payload, 4, 48000, hasContent: true, hasHaptics: false, epoch: 1);
                            epQ.EnqueueCopy(payload, 4, 48000, hasContent: true, hasHaptics: false, epoch: 1);
                            epQ.EnqueueCopy(payload, 4, 48000, hasContent: true, hasHaptics: false, epoch: 2);
                            int skippedOld = 0, keptNew = 0;
                            while (epQ.TryDequeue(out var epChunk))
                            {
                                try
                                {
                                    if (epChunk.Epoch < 2) skippedOld++;
                                    else keptNew++;
                                }
                                finally { epQ.Return(epChunk); }
                            }
                            Check(skippedOld == 2 && keptNew == 1 && epQ.IsEmpty && epPool.ActiveCount == 0 && epPool.DoubleReturns == 0,
                                  "PooledChunkQueue epoch tags separate stale pre-reopen chunks from post-reopen chunks cleanly");

                            var oldFault = new UsbAudioBridge.OutputFaultBox();
                            var newFault = new UsbAudioBridge.OutputFaultBox();
                            oldFault.Faulted = true;
                            Check(oldFault.Faulted && !newFault.Faulted, "OutputFaultBox isolates late async PlaybackStopped faults per output instance");

                            // Deterministic UsbAudioBridge control-protocol assertions (no racing worker thread):
                            // stale observedSeq refusal, late trailing frame re-arming closeRequested after stop was consumed, and resume clearing.
                            var silent10ms = new byte[chunkBytes];
                            var ctrlPool = new TrackingByteArrayPool();
                            using (var ctrlBridge = new UsbAudioBridge(null, ctrlPool, startWorker: false))
                            {
                                long staleSeq = ctrlBridge.ControlSeq;
                                ctrlBridge.HandleStreamingChanged(false);
                                ctrlBridge.HandleStreamingChanged(true);
                                Check(!ctrlBridge.TryCommitIdleClose(staleSeq) && !ctrlBridge.IsCloseRequested,
                                      "UsbAudioBridge refuses stale observedSeq and clears closeRequested on StreamingChanged(true)");
                                ctrlBridge.HandleStreamingChanged(false);
                                long consumedSeq = ctrlBridge.ControlSeq;
                                Check(ctrlBridge.TryCommitIdleClose(consumedSeq) && !ctrlBridge.IsCloseRequested,
                                      "UsbAudioBridge commits idle close cleanly on matching observedSeq");
                                ctrlBridge.HandleFrames(silent10ms, 4, 48000, streamActiveOverride: false);
                                Check(ctrlBridge.IsCloseRequested,
                                      "UsbAudioBridge re-arms closeRequested when a late trailing frame arrives after stop was already consumed");
                                ctrlBridge.HandleStreamingChanged(true);
                                Check(!ctrlBridge.IsCloseRequested, "UsbAudioBridge clears closeRequested on StreamingChanged(true)");
                                ctrlBridge.HandleStreamingChanged(false);
                                ctrlBridge.HandleFrames(silent10ms, 4, 48000);
                                Check(!ctrlBridge.IsCloseRequested, "UsbAudioBridge clears stale closeRequested when new active frames arrive");
                            }
                            Check(ctrlPool.ActiveCount == 0 && ctrlPool.TotalRents == ctrlPool.TotalReturns && ctrlPool.DoubleReturns == 0,
                                  "UsbAudioBridge deterministic control test returns all pooled buffers on Dispose");

                            // Live UsbAudioBridge worker stress: stop/resume, reopen drain, overflow, and concurrent double Dispose
                            var livePool = new TrackingByteArrayPool();
                            var liveBridge = new UsbAudioBridge(null, livePool);
                            for (int burst = 0; burst < 48; burst++)
                            {
                                liveBridge.HandleFrames(silent10ms, 4, 48000);
                                if (burst == 20) liveBridge.RequestReopen();
                                if (burst == 32) liveBridge.HandleStreamingChanged(false);
                                if (burst == 33) liveBridge.HandleStreamingChanged(true);
                            }
                            int stopProducer = 0;
                            var tProd = new Thread(() =>
                            {
                                for (int iter = 0; iter < 50000 && Volatile.Read(ref stopProducer) == 0; iter++)
                                    liveBridge.HandleFrames(silent10ms, 4, 48000);
                            });
                            bool disposeJoined = false;
                            bool prodJoined = false;
                            tProd.Start();
                            try
                            {
                                Thread.Sleep(5);
                                using var ready = new ManualResetEventSlim(false);
                                var tDispose = new Thread(() => { ready.Wait(); liveBridge.Dispose(); });
                                tDispose.Start();
                                ready.Set();
                                liveBridge.Dispose();
                                disposeJoined = tDispose.Join(2000);
                            }
                            finally
                            {
                                Volatile.Write(ref stopProducer, 1);
                                prodJoined = tProd.Join(2000);
                            }
                            Check(disposeJoined && prodJoined && livePool.TotalRents > 0 && livePool.ActiveCount == 0 &&
                                  livePool.TotalRents == livePool.TotalReturns &&
                                  livePool.DoubleReturns == 0 && livePool.UnknownReturns == 0,
                                  $"UsbAudioBridge live worker + concurrent producer/Dispose returns all pooled buffers with zero leaks/double-returns (rents={livePool.TotalRents})");

                            // 4. PackToQuad / PackToStereo / LinearResampler / DetectContent regression
                            byte[] quadIn = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
                            var quadOut = new byte[16];
                            UsbAudioBridge.PackToQuad(quadIn, 4, 2, quadOut);
                            byte[] sixChIn = [1, 2, 3, 4, 5, 6, 7, 8, 99, 98, 97, 96];
                            var sixToQuad = new byte[8];
                            UsbAudioBridge.PackToQuad(sixChIn, 6, 1, sixToQuad);
                            byte[] stIn = [21, 22, 23, 24, 25, 26, 27, 28];
                            var stOut = new byte[8];
                            UsbAudioBridge.PackToStereo(stIn, 2, 2, stOut);
                            UsbAudioBridge.PackToQuad(ReadOnlySpan<byte>.Empty, 4, 0, Span<byte>.Empty);
                            UsbAudioBridge.PackToStereo(ReadOnlySpan<byte>.Empty, 2, 0, Span<byte>.Empty);
                            Check(quadOut.SequenceEqual(quadIn) &&
                                  sixToQuad.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }) &&
                                  stOut.SequenceEqual(stIn),
                                  "UsbAudioBridge PackToQuad (4ch/6ch/0-frame) and PackToStereo (2ch/0-frame) preserve exact channel layout");

                            // LinearResampler 44.1 kHz -> 48 kHz multi-chunk phase continuity & DC preservation
                            var resampler = new UsbAudioBridge.LinearResampler();
                            const int srcChunkFrames = 441; // 10ms @ 44.1 kHz
                            var dc44k = new byte[srcChunkFrames * 8];
                            short[] dcVals = [12345, -12345, 5000, -5000];
                            for (int fi = 0; fi < srcChunkFrames; fi++)
                                for (int ch = 0; ch < 4; ch++)
                                    BinaryPrimitives.WriteInt16LittleEndian(dc44k.AsSpan(fi * 8 + ch * 2, 2), dcVals[ch]);
                            var resDst = new byte[600 * 8];
                            int totalResFrames = 0;
                            bool dcExact = true;
                            for (int pass = 0; pass < 4; pass++)
                            {
                                int nOut = resampler.Resample(dc44k, 4, 44100, srcChunkFrames, 4, resDst);
                                totalResFrames += nOut;
                                for (int fi = 0; fi < nOut; fi++)
                                    for (int ch = 0; ch < 4; ch++)
                                        if (BinaryPrimitives.ReadInt16LittleEndian(resDst.AsSpan(fi * 8 + ch * 2, 2)) != dcVals[ch])
                                            dcExact = false;
                            }
                            // 2ch 44.1 kHz -> 4ch 48 kHz zero-pads ch2/ch3; 1-frame chunks + rate switch + Reset stay bounded
                            var st44k = new byte[2 * 4];
                            BinaryPrimitives.WriteInt16LittleEndian(st44k.AsSpan(0, 2), 1000);
                            BinaryPrimitives.WriteInt16LittleEndian(st44k.AsSpan(2, 2), -1000);
                            BinaryPrimitives.WriteInt16LittleEndian(st44k.AsSpan(4, 2), 1000);
                            BinaryPrimitives.WriteInt16LittleEndian(st44k.AsSpan(6, 2), -1000);
                            var upQuad = new byte[16 * 8];
                            int nUp = resampler.Resample(st44k, 2, 44100, 2, 4, upQuad);
                            bool upZeroPad = nUp > 0 &&
                                             BinaryPrimitives.ReadInt16LittleEndian(upQuad.AsSpan(0, 2)) == 1000 &&
                                             BinaryPrimitives.ReadInt16LittleEndian(upQuad.AsSpan(2, 2)) == -1000 &&
                                             BinaryPrimitives.ReadInt16LittleEndian(upQuad.AsSpan(4, 2)) == 0 &&
                                             BinaryPrimitives.ReadInt16LittleEndian(upQuad.AsSpan(6, 2)) == 0;
                            resampler.Reset();
                            int oneA = resampler.Resample(st44k.AsSpan(0, 4), 2, 32000, 1, 2, upQuad);
                            int oneB = resampler.Resample(st44k.AsSpan(4, 4), 2, 32000, 1, 2, upQuad);
                            Check(Math.Abs(totalResFrames - 1920) <= 2 && dcExact && upZeroPad && oneA == 0 && oneB >= 1,
                                  $"UsbAudioBridge.LinearResampler preserves 44.1->48 kHz continuity (frames={totalResFrames}), 2ch->4ch zero-pad, and 1-frame boundaries");

                            // DetectContent threshold & short.MinValue (-32768) overflow safety
                            var detBuf = new byte[8];
                            BinaryPrimitives.WriteInt16LittleEndian(detBuf.AsSpan(0, 2), 8);
                            BinaryPrimitives.WriteInt16LittleEndian(detBuf.AsSpan(4, 2), 16);
                            var detSilent = UsbAudioBridge.DetectContent(detBuf, 4, 1);
                            BinaryPrimitives.WriteInt16LittleEndian(detBuf.AsSpan(0, 2), short.MinValue);
                            var detMin = UsbAudioBridge.DetectContent(detBuf.AsSpan(0, 4), 2, 1);
                            BinaryPrimitives.WriteInt16LittleEndian(detBuf.AsSpan(0, 2), 0);
                            BinaryPrimitives.WriteInt16LittleEndian(detBuf.AsSpan(6, 2), -17);
                            var detHap = UsbAudioBridge.DetectContent(detBuf, 4, 1);
                            Check(!detSilent.HasContent && !detSilent.HasHaptics &&
                                  detMin.HasContent && !detMin.HasHaptics &&
                                  detHap.HasContent && detHap.HasHaptics,
                                  "UsbAudioBridge.DetectContent handles thresholds, short.MinValue safely, and 4ch haptics detection");

                            // Regression: Days Gone enhanced-only rumble (valid_flag2=0x04 with valid_flag0&0x03==0)
                            // must preserve motor bytes on both start and stop through MergeStateBody47.
                            var enhTarget = new byte[47];
                            var enhStart = new byte[47];
                            enhStart[0] = 0x0C; // R2 + L2 triggers only in f0
                            enhStart[2] = 180;
                            enhStart[3] = 220;
                            enhStart[38] = 0x04; // COMPATIBLE_VIBRATION2
                            BluetoothPacer.MergeStateBody47(enhTarget, enhStart);
                            bool enhStartOk = (enhTarget[38] & 0x04) != 0 && enhTarget[2] == 180 && enhTarget[3] == 220;
                            var enhStop = new byte[47];
                            enhStop[38] = 0x04;
                            enhStop[2] = 0;
                            enhStop[3] = 0;
                            BluetoothPacer.MergeStateBody47(enhTarget, enhStop);
                            bool enhStopOk = (enhTarget[38] & 0x04) != 0 && enhTarget[2] == 0 && enhTarget[3] == 0;
                            Check(enhStartOk && enhStopOk,
                                  "BluetoothPacer.MergeStateBody47 preserves valid_flag2=0x04 enhanced rumble start & stop");

                            // Regression: Riders Republic / ZZZ motor-stop coexistence under voiceCoilActive
                            var stopIn = new byte[47];
                            stopIn[0] = 0x03;
                            stopIn[2] = 0;
                            stopIn[3] = 0;
                            stopIn[38] = 0x04;
                            var stopAllowOut = new byte[47];
                            var stopStripOut = new byte[47];
                            Reports.PreparePassthroughBody47(stopAllowOut, stopIn, 100, voiceCoilActive: true, allowMotorStop: true);
                            Reports.PreparePassthroughBody47(stopStripOut, stopIn, 100, voiceCoilActive: true, allowMotorStop: false);
                            var usbStopAllowOut = new byte[47];
                            var usbStopStripOut = new byte[47];
                            bool usbAllowOk = Reports.TryPrepareUsbPassthroughBody47(usbStopAllowOut, stopIn, 100, voiceCoilActive: true, allowMotorStop: true);
                            bool usbStripOk = Reports.TryPrepareUsbPassthroughBody47(usbStopStripOut, stopIn, 100, voiceCoilActive: true, allowMotorStop: false);
                            Check((stopAllowOut[0] & 0x03) == 0x03 && (stopAllowOut[38] & 0x04) == 0x04 &&
                                  (stopStripOut[0] & 0x03) == 0 && (stopStripOut[38] & 0x04) == 0 &&
                                  usbAllowOk && (usbStopAllowOut[0] & 0x03) == 0x03 && !usbStripOk,
                                  "PreparePassthroughBody47 & TryPrepareUsbPassthroughBody47 keep motor-stop when allowMotorStop=true and strip idle zeros when false");

                            // Regression: Failed state requeue merges failed stop underneath newer state so newer fields win while stop survives
                            var reqPending = new byte[47];
                            bool reqHas = true;
                            reqPending[0] = 0x04; // newer R2 trigger update
                            reqPending[10] = 0x21;
                            var reqFailed = new byte[47];
                            reqFailed[0] = 0x03; // older failed motor stop
                            reqFailed[2] = 0;
                            reqFailed[3] = 0;
                            reqFailed[10] = 0x05; // older trigger must NOT overwrite newer R2 trigger
                            BluetoothPacer.RequeueFailedState47(reqPending, ref reqHas, reqFailed);
                            Check(reqHas && (reqPending[0] & 0x07) == 0x07 && reqPending[2] == 0 && reqPending[3] == 0 && reqPending[10] == 0x21,
                                  "BluetoothPacer.RequeueFailedState47 preserves failed motor-stop while keeping newer pending trigger fields");

                            // Regression: InputStream bounded write gate times out cleanly instead of deadlocking when held
                            var testGate = new object();
                            bool heldEntered = false;
                            using (var holdReady = new ManualResetEventSlim(false))
                            using (var holdRelease = new ManualResetEventSlim(false))
                            {
                                var holder = new Thread(() =>
                                {
                                    lock (testGate)
                                    {
                                        holdReady.Set();
                                        holdRelease.Wait(2000);
                                    }
                                }) { IsBackground = true };
                                holder.Start();
                                holdReady.Wait(1000);
                                var gateSw = Stopwatch.StartNew();
                                heldEntered = InputStream.RunUnderBoundedGate(testGate, 40, () => false, () => { });
                                gateSw.Stop();
                                holdRelease.Set();
                                holder.Join(1000);
                                bool disposedThrows = false;
                                try { InputStream.RunUnderBoundedGate(testGate, 40, () => true, () => { }); }
                                catch (ObjectDisposedException) { disposedThrows = true; }
                                Check(!heldEntered && gateSw.ElapsedMilliseconds < 500 && disposedThrows,
                                      $"InputStream.RunUnderBoundedGate fails bounded on contention ({gateSw.ElapsedMilliseconds}ms) and rejects disposed stream");
                            }

                            // Regression: AudioGuard.ShouldCacheMeta never caches unresolved DualSense physical/virtual identity
                            Check(!AudioGuard.ShouldCacheMeta(true, @"USB\VID_054C&PID_0CE6\1", isPhysical: null) &&
                                  AudioGuard.ShouldCacheMeta(true, @"USB\VID_054C&PID_0CE6\1", isPhysical: true) &&
                                  AudioGuard.ShouldCacheMeta(true, @"USB\VID_054C&PID_0CE6\1", isPhysical: false) &&
                                  !AudioGuard.ShouldCacheMeta(false, @"SWD\MMDEVAPI\pending", isPhysical: null),
                                  "AudioGuard.ShouldCacheMeta defers caching until DualSense physical/virtual classification resolves");

                            // Regression: UsbAudioBridge.PackToQuad & ScaleQuadHapticsInPlace scale rear haptics without altering speaker audio
                            var qSrc = new byte[8];
                            BinaryPrimitives.WriteInt16LittleEndian(qSrc.AsSpan(0, 2), 10000);
                            BinaryPrimitives.WriteInt16LittleEndian(qSrc.AsSpan(2, 2), -10000);
                            BinaryPrimitives.WriteInt16LittleEndian(qSrc.AsSpan(4, 2), 20000);
                            BinaryPrimitives.WriteInt16LittleEndian(qSrc.AsSpan(6, 2), -20000);
                            var qHalf = new byte[8];
                            var qZero = new byte[8];
                            UsbAudioBridge.PackToQuad(qSrc, 4, 1, qHalf, hapticPct: 50);
                            UsbAudioBridge.PackToQuad(qSrc, 4, 1, qZero, hapticPct: 0);
                            var qInPlace = (byte[])qSrc.Clone();
                            UsbAudioBridge.ScaleQuadHapticsInPlace(qInPlace, 1, 25);
                            Check(BinaryPrimitives.ReadInt16LittleEndian(qHalf.AsSpan(0, 2)) == 10000 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qHalf.AsSpan(4, 2)) == 10000 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qHalf.AsSpan(6, 2)) == -10000 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qZero.AsSpan(0, 2)) == 10000 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qZero.AsSpan(4, 2)) == 0 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qZero.AsSpan(6, 2)) == 0 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qInPlace.AsSpan(0, 2)) == 10000 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qInPlace.AsSpan(4, 2)) == 5000 &&
                                  BinaryPrimitives.ReadInt16LittleEndian(qInPlace.AsSpan(6, 2)) == -5000,
                                  "UsbAudioBridge scales wired 4ch rear haptic channels by Rumble slider while keeping speaker channels intact");

                            // Protocol compliance regressions (P1-1, P1-2, P2-1..P2-7):
                            // P1-1: DualSense Edge 63-byte body starting with valid_flag0=0x02 must NOT strip byte 0; 64-byte prefixed must strip ReportId=2.
                            var edgeBody63 = new byte[63];
                            edgeBody63[0] = 0x02; edgeBody63[2] = 0x88; edgeBody63[3] = 0x99;
                            var edgePrefixed64 = new byte[64];
                            edgePrefixed64[0] = 0x02; edgePrefixed64[1] = 0x03; edgePrefixed64[3] = 0xAA;
                            var ds5Prefixed48 = new byte[48];
                            ds5Prefixed48[0] = 0x02; ds5Prefixed48[1] = 0x03; ds5Prefixed48[3] = 0xBB;
                            var ext63 = VirtualSense.ExtractUsbOutputBody(edgeBody63, edge: true);
                            var ext64 = VirtualSense.ExtractUsbOutputBody(edgePrefixed64, edge: true);
                            var ext48 = VirtualSense.ExtractUsbOutputBody(ds5Prefixed48, edge: false);
                            Check(ext63.Length == 63 && ext63[0] == 0x02 && ext63[2] == 0x88 &&
                                  ext64.Length == 63 && ext64[0] == 0x03 && ext64[2] == 0xAA &&
                                  ext48.Length == 47 && ext48[0] == 0x03 && ext48[2] == 0xBB,
                                  "VirtualSense.ExtractUsbOutputBody preserves Edge 63B body[0]==0x02 and strips true report-ID prefix");

                            // P1-2: Edge USB 0x02 output padding to 64B while leaving BT 0x31 untouched.
                            Check(InputStream.EffectiveWriteLength(0x02, 48, 64) == 64 &&
                                  InputStream.EffectiveWriteLength(0x02, 48, 48) == 48 &&
                                  InputStream.EffectiveWriteLength(0x31, 78, 547) == 78,
                                  "InputStream.EffectiveWriteLength pads Edge USB 0x02 to 64B without altering BT reports");

                            // P2-1 + P2-3: Firmware 0x20 parsing (USB & BT 0xA3 CRC), V2 rumble (0x04, DS_FEATURE_VERSION(2,21)=0x0215), legacy half-amplitude, and LIGHT_OUT (0x02) init.
                            var fw20 = new byte[64];
                            fw20[0] = 0x20;
                            BinaryPrimitives.WriteUInt16LittleEndian(fw20.AsSpan(44, 2), 0x0215);
                            BinaryPrimitives.WriteUInt32LittleEndian(fw20.AsSpan(60, 4), Reports.Crc(0xa3, fw20.AsSpan(0, 60)));
                            var fw20BadCrc = (byte[])fw20.Clone(); fw20BadCrc[60] ^= 0xFF;
                            ushort parsedFw = Reports.ParseFirmwareUpdateVersion20(fw20, isBluetooth: true);
                            ushort parsedFwBad = Reports.ParseFirmwareUpdateVersion20(fw20BadCrc, isBluetooth: true);
                            var v2Pkt = Reports.Make(false, 0, new Profile { Rumble = 100 }, 0x8040, false, false, true, useVibrationV2: true);
                            var legHalfPkt = Reports.Make(false, 0, new Profile { Rumble = 100 }, 0x8040, false, false, true, useVibrationV2: false, legacyHalfAmplitude: true);
                            var lbInitPkt = Reports.MakeLightbarInit(true, 1);
                            Check(parsedFw == 0x0215 && parsedFwBad == 0 &&
                                  Reports.ResolveUseVibrationV2(false, false, 0x0215) &&
                                  !Reports.ResolveUseVibrationV2(false, false, 0x0214) &&
                                  Reports.ResolveUseVibrationV2(true, false, 0x0100) &&
                                  v2Pkt[1] == 0x02 && v2Pkt[39] == 0x04 && v2Pkt[3] == 0x40 && v2Pkt[4] == 0x80 &&
                                  legHalfPkt[1] == 0x03 && legHalfPkt[3] == 0x20 && legHalfPkt[4] == 0x40 &&
                                  lbInitPkt[3 + 38] == 0x02 && lbInitPkt[3 + 41] == 0x02,
                                  "Reports firmware 0x20 (BT 0xA3 CRC) V2 rumble (0x0215 / 0x04), legacy half-amplitude, and BT LIGHT_OUT (0x02) init");

                            // P2-2: Feature Report 0x05 factory IMU calibration parse (USB & BT 0xA3 CRC) + apply + truncated/corrupt rejection.
                            var cal05 = new byte[41];
                            cal05[0] = 0x05;
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(1, 2), 10);    // gpBias
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(3, 2), -20);   // gyBias
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(5, 2), 5);     // grBias
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(7, 2), 8650);  // gpPlus (+8640 from bias)
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(9, 2), -8630); // gpMinus (-8640 from bias)
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(11, 2), 8620);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(13, 2), -8660);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(15, 2), 8645);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(17, 2), -8635);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(19, 2), 540);  // speedPlus
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(21, 2), 540);  // speedMinus (2x=1080 -> 1080*16=17280 = denom -> scale=1.0)
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(23, 2), 8192);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(25, 2), -8192);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(27, 2), 8192);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(29, 2), -8192);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(31, 2), 8192);
                            BinaryPrimitives.WriteInt16LittleEndian(cal05.AsSpan(33, 2), -8192);
                            BinaryPrimitives.WriteUInt32LittleEndian(cal05.AsSpan(37, 4), Reports.Crc(0xa3, cal05.AsSpan(0, 37)));
                            var cal05BadCrc = (byte[])cal05.Clone(); cal05BadCrc[37] ^= 0xFF;
                            var parsedCal = ImuCalibration.ParseFeature05(cal05, isBluetooth: true);
                            var badCrcCal = ImuCalibration.ParseFeature05(cal05BadCrc, isBluetooth: true);
                            var shortCal = ImuCalibration.ParseFeature05(cal05.AsSpan(0, 35), isBluetooth: false);
                            var calFrame = parsedCal.Apply(new Frame(128, 128, 128, 128, 0, 0, 0, Pitch: 110, Yaw: -120, Battery: 80, Charging: false, Full: true, BT: false, Roll: 15));
                            var badCal = ImuCalibration.ParseFeature05(new byte[41]);
                            Check(parsedCal.Valid && !badCrcCal.Valid && !shortCal.Valid && !badCal.Valid &&
                                  calFrame.Pitch == 100 && calFrame.Yaw == -100 && calFrame.Roll == 10,
                                  "ImuCalibration.ParseFeature05 validates 41B/BT 0xA3 CRC, applies factory bias/scale, and rejects corrupt/truncated calibration");

                            // P2-4: LED brightness bit (f2 & 0x01) merges independently without setup-only overwrite, & overrideLight clears f2 & 0x03.
                            var ledMerge = new byte[47];
                            var ledBrightOnly = new byte[47];
                            ledBrightOnly[38] = 0x01; ledBrightOnly[42] = 0x02;
                            var ledSetupOnly = new byte[47];
                            ledSetupOnly[38] = 0x02; ledSetupOnly[41] = 0x02; ledSetupOnly[42] = 0x00;
                            BluetoothPacer.MergeStateBody47(ledMerge, ledBrightOnly);
                            BluetoothPacer.MergeStateBody47(ledMerge, ledSetupOnly);
                            var ledOvIn = new byte[47];
                            ledOvIn[1] = 0x04; ledOvIn[38] = 0x03; ledOvIn[41] = 0x02; ledOvIn[42] = 0x01;
                            var ledOvOut = new byte[47];
                            Reports.PreparePassthroughBody47(ledOvOut, ledOvIn, 100, overrideLight: true);
                            Check((ledMerge[38] & 0x03) == 0x03 && ledMerge[41] == 0x02 && ledMerge[42] == 0x02 && (ledOvOut[38] & 0x03) == 0,
                                  "MergeStateBody47 preserves f2&0x01 brightness across setup-only merges and overrideLight strips f2&0x03");

                            // P2-5: Digital L2/R2 fallback when analog axis == 0 but digital button bit asserted.
                            var digTrigUsb = new byte[64];
                            digTrigUsb[0] = 0x01; digTrigUsb[1] = digTrigUsb[2] = digTrigUsb[3] = digTrigUsb[4] = 128;
                            digTrigUsb[8] = 0x08; // neutral hat
                            digTrigUsb[9] = 0x0C; // digital L2 | R2 while analog LT/RT bytes [5],[6] stay 0
                            Check(Frame.Parse(digTrigUsb, out var digF) && digF.LT == 255 && digF.RT == 255 && digF.Held(14) && digF.Held(15),
                                  "Frame.Parse applies SDL3 digital L2/R2 fallback when analog bytes are zero");

                            // P2-6: DS4 Ex full battery maps DS5 status=2 (0x2A) -> DS4 0x1B (cable + FULL=11) on both USB and BT.
                            var ds5FullUsb = new byte[64]; ds5FullUsb[0] = 0x01; ds5FullUsb[53] = 0x2A;
                            var ds5FullBt = new byte[78]; ds5FullBt[0] = 0x31; ds5FullBt[1] = 0x01; ds5FullBt[54] = 0x2A;
                            var ds4FullUsb = new byte[63]; var ds4FullBt = new byte[63];
                            SonyReport.PackDs4Ex(ds4FullUsb, default, ds5FullUsb, 0, false);
                            SonyReport.PackDs4Ex(ds4FullBt, default, ds5FullBt, 0, false);
                            Check(ds4FullUsb[29] == 0x1B && ds4FullBt[29] == 0x1B,
                                  "SonyReport.PackDs4Ex maps DS5 full battery (0x2A) to DS4 0x1B (cable + FULL=11) over USB & BT");

                            // P2-7: GIP ParseGipRumble ignores unmasked channel padding >100 and continuous 0xEB survives >10s (up to 30s).
                            byte[] gipTrigOnlyWithPad = [80, 70, 0xFF, 0xFF, 255, 0, 0xEB];
                            var chCont = XboxOneGip.MakeMotorChannel(80, duration: 255, delay: 0, repeat: 0xEB, nowMs: 1000);
                            Check(XboxOneGip.ParseGipRumble(0x0C, gipTrigOnlyWithPad, out byte bmPad, out byte pLt, out byte pRt, out byte pLm, out byte pRm, out _, out _, out _) &&
                                  bmPad == 0x0C && pLt == 80 && pRt == 70 && pLm == 0 && pRm == 0 &&
                                  XboxOneGip.EvaluateMotor(ref chCont, 16_000) == 80 &&
                                  XboxOneGip.EvaluateMotor(ref chCont, 32_000) == 0,
                                  "XboxOneGip ignores unmasked >100 padding bytes and sustains continuous 0xEB rumble past 10s up to 30s watchdog");

                            // BT Audio Anti-Stutter: Ring-Cushion pre-buffer, proportional drift-trim (510/512/514), zero partial zero-pad,
                            // hard-trim preserving cushion, and cross-block C1 Catmull-Rom Hermite resampling.
                            {
                                var aRing = new short[8192 * 2];
                                var aDest = new short[BluetoothPacer.MaxDriftInputFrames * 2];
                                int aR = 0, aW = 0;
                                bool primed = false;
                                // Push 480 frames (10ms) and 960 frames (20ms): must wait for AudioPrebufFrames (1280) without stealing partial chunks.
                                aW += 480;
                                bool p1 = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int f1, out bool ur1, out bool tr1, out int rem1);
                                aW += 480;
                                bool p2 = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int f2, out bool ur2, out bool tr2, out int rem2);
                                int rBeforePrime = aR;
                                aW += 480; // 1440 >= 1280 -> primes and drains 512, leaving 928 cushion
                                bool p3 = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int f3, out bool ur3, out bool tr3, out int rem3);
                                Check(!p1 && !p2 && !ur1 && !ur2 && rBeforePrime == 0 && p3 && primed && f3 == 512 && aR == 512 && rem3 == 928 && !ur3 && !tr3,
                                      "PopAudioFrame pre-buffers to >=1280 frames before priming and never steals partial 480-frame chunks");

                                // Simulate 300 ticks of 10.0ms (480f) USB producer vs 10.6667ms (512f) BT consumer: 0 underruns, 0 hard trims!
                                double prodClock = 0;
                                int simUr = 0, simTr = 0, simMinRem = int.MaxValue;
                                for (int tick = 0; tick < 300; tick++)
                                {
                                    prodClock += 512.0; // exact 10.6667ms elapsed = 512 frames @ 48kHz
                                    while (prodClock >= 480.0) { aW += 480; prodClock -= 480.0; }
                                    bool ok = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int popped, out bool ur, out bool tr, out int rem);
                                    if (ur) simUr++;
                                    if (tr) simTr++;
                                    if (ok && rem < simMinRem) simMinRem = rem;
                                }
                                Check(simUr == 0 && simTr == 0 && simMinRem >= 300,
                                      $"PopAudioFrame 480f/10ms vs 512f/10.67ms steady simulation: 0 underruns, 0 trims (minRem={simMinRem})");

                                // Proportional drift-trim (low < 896 -> 510, high > 2048 -> 514), hard trim (> 3584 -> leaves 1024 cushion),
                                // underrun (< 510 -> preserves partial frames in ring), and post-stop residue clear when !streaming.
                                aR = 0; aW = 700; primed = true;
                                bool lowOk = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int fLow, out _, out _, out int remLow);
                                aR = 0; aW = 2400; primed = true;
                                bool hiOk = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int fHi, out _, out bool trHi, out _);
                                aR = 0; aW = 4000; primed = true;
                                bool hardOk = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int fHard, out _, out bool trHard, out int remHard);
                                aR = 0; aW = 400; primed = true;
                                bool urOk = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: true, ref primed, out int fUr, out bool didUr, out _, out int remUr);
                                int rAfterUr = aR;
                                bool stopResidue = BluetoothPacer.PopAudioFrame(aRing, ref aR, ref aW, aDest, streaming: false, ref primed, out _, out _, out _, out int remAfterStop);
                                Check(lowOk && fLow == 510 && remLow == 190 &&
                                      hiOk && fHi == 514 && !trHi &&
                                      hardOk && fHard == 512 && trHard && remHard == BluetoothPacer.AudioTargetCushionFrames &&
                                      !urOk && fUr == 0 && didUr && !primed && remUr == 400 && rAfterUr == 0 &&
                                      !stopResidue && remAfterStop == 0 && aR == aW,
                                      "PopAudioFrame drift-trim (510/514), cushion-preserving hard trim (1024), non-destructive underrun, and post-stop cleanup");

                                // Continuous cross-block 4-point Catmull-Rom Hermite resampler C1 continuity (amplitude + slope),
                                // 20ms fade-in ramp, short-output safety, and smooth underrun fade-to-zero.
                                var blockA = new short[512 * 2];
                                var blockB = new short[512 * 2];
                                for (int i = 0; i < 1024; i++)
                                {
                                    short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0) * 20000);
                                    if (i < 512) { blockA[i * 2] = sample; blockA[i * 2 + 1] = sample; }
                                    else { int j = i - 512; blockB[j * 2] = sample; blockB[j * 2 + 1] = sample; }
                                }
                                var outA = new short[480 * 2];
                                var outB = new short[480 * 2];
                                BluetoothPacer.ResamplerState rst = default;
                                bool actA = BluetoothPacer.ResampleContinuousTo480(blockA, 512, outA, 1.0, ref rst);
                                bool actB = BluetoothPacer.ResampleContinuousTo480(blockB, 512, outB, 1.0, ref rst);
                                int boundaryStep = Math.Abs(outB[0] - outA[479 * 2]);
                                int slopeA = outA[479 * 2] - outA[478 * 2];
                                int slopeB = outB[2] - outB[0];
                                int slopeJump = Math.Abs(slopeB - slopeA);
                                BluetoothPacer.ResamplerState fadeSt = new() { FadeInRemaining = BluetoothPacer.AudioUnderrunFadeSamples, FadeInTotal = BluetoothPacer.AudioUnderrunFadeSamples };
                                var outFade = new short[480 * 2];
                                BluetoothPacer.ResampleContinuousTo480(blockB, 512, outFade, 1.0, ref fadeSt);
                                var tinyOut = new short[16];
                                bool tinyRes = BluetoothPacer.ResampleContinuousTo480(blockA, 512, tinyOut, 1.0, ref fadeSt);
                                var fadeOutBuf = new short[480 * 2];
                                BluetoothPacer.EmitUnderrunFadeTo480(fadeOutBuf, ref rst);
                                Check(actA && actB && boundaryStep <= 1800 && slopeJump <= 250 &&
                                      outFade[0] == 0 && fadeSt.FadeInRemaining == 0 && !tinyRes &&
                                      fadeOutBuf[479 * 2] == 0 && rst.LastOutL == 0 && !rst.HasHistory,
                                      $"ResampleContinuousTo480 C1 continuity (step={boundaryStep}, slopeJump={slopeJump}), 0%->100% de-click fade, short-span guard, and underrun fade");

                                // Report 0x39 batched 2-frame wire layout & CRC verification (DS5_Bridge verified format).
                                var pkt39 = new byte[BluetoothPacer.Report39LogicalLen];
                                var h0 = new byte[64]; h0[0] = 0x11; h0[63] = 0x22;
                                var h1 = new byte[64]; h1[0] = 0x33; h1[63] = 0x44;
                                var o0 = new byte[200]; o0[0] = 0xEC; o0[199] = 0x55;
                                var o1 = new byte[200]; o1[0] = 0xFC; o1[199] = 0x66;
                                int seq39 = 5, cnt39 = 10;
                                BluetoothPacer.BuildReport39(pkt39, ref seq39, ref cnt39, h0, h1, o0, o1, headset: true, duplexMic: false);
                                uint crc39 = BinaryPrimitives.ReadUInt32LittleEndian(pkt39.AsSpan(543, 4));
                                uint expCrc39 = Reports.Crc(0xa2, pkt39.AsSpan(0, 543));
                                Check(pkt39[0] == 0x39 && pkt39[1] == 0x50 && pkt39[2] == 0x91 && pkt39[3] == 0x06 &&
                                      pkt39[4] == 0x7E && pkt39[5] == 0x40 && pkt39[8] == 0x40 && pkt39[9] == 12 &&
                                      pkt39[10] == 0xD2 && pkt39[11] == 0x40 && pkt39[12] == 0x11 && pkt39[75] == 0x22 &&
                                      pkt39[76] == 0x33 && pkt39[139] == 0x44 && pkt39[140] == 0xD6 && pkt39[141] == 0xC8 &&
                                      pkt39[142] == 0xEC && pkt39[341] == 0x55 && pkt39[342] == 0xFC && pkt39[541] == 0x66 &&
                                      pkt39[542] == 0x00 && crc39 == expCrc39 && seq39 == 6 && cnt39 == 12,
                                      "BuildReport39 matches DS5_Bridge 547B 2-frame batched wire layout (0x7E mask, 0xD2/0xD6, counter+=2, CRC@543)");

                                // Actuator ownership state machine: FillBtVoiceCoilInitBody emits 0xF1 explicit HD restore,
                                // MergeStateBody47 replaces stale classic selectors on restore (and vice versa), and
                                // RequeueFailedState47 never lets an older failed classic rumble overwrite a newer restore.
                                var vcInitBody = new byte[47];
                                Reports.FillBtVoiceCoilInitBody(vcInitBody, BtAudioRoute.Headphone, 85, micMuted: false);
                                bool vcOk = vcInitBody[0] == 0xF1 && Reports.IsAudioHapticsRestore(vcInitBody) && !Reports.IsClassicRumbleCommand(vcInitBody);
                                var mergeOwn = new byte[47];
                                var classicIn = new byte[47]; classicIn[0] = 0x03; classicIn[2] = 120; classicIn[3] = 90; classicIn[38] = 0x04;
                                var restoreIn = new byte[47]; restoreIn[0] = 0x0D; restoreIn[10] = 0x21;
                                BluetoothPacer.MergeStateBody47(mergeOwn, classicIn);
                                BluetoothPacer.MergeStateBody47(mergeOwn, restoreIn);
                                bool classicToRestore = (mergeOwn[0] & 0x0F) == 0x0D && (mergeOwn[38] & 0x0C) == 0 && mergeOwn[2] == 0 && mergeOwn[3] == 0 && mergeOwn[10] == 0x21;
                                BluetoothPacer.MergeStateBody47(mergeOwn, classicIn);
                                bool restoreToClassic = (mergeOwn[0] & 0x0F) == 0x0F && (mergeOwn[38] & 0x04) == 0x04 && mergeOwn[2] == 120 && mergeOwn[3] == 90 && mergeOwn[10] == 0x21;
                                var reqOwn = new byte[47]; restoreIn.CopyTo(reqOwn, 0); bool reqOwnHas = true;
                                BluetoothPacer.RequeueFailedState47(reqOwn, ref reqOwnHas, classicIn);
                                bool failedClassicUnderRestore = (reqOwn[0] & 0x0F) == 0x0D && (reqOwn[38] & 0x0C) == 0 && reqOwn[2] == 0 && reqOwn[3] == 0;
                                // DS5_Bridge / ds5_membrane_sink FD/04 snapshot: explicit 0x01 restore takes precedence over f2&0x04 capability bit,
                                // while f0=0x01 + f2=0x08 (USE_RUMBLE_NOT_HAPTICS2) is classic rumble.
                                var fd04 = new byte[47]; fd04[0] = 0xFD; fd04[38] = 0x04;
                                var f0108 = new byte[47]; f0108[0] = 0x01; f0108[38] = 0x08;
                                bool fd04Ok = Reports.IsAudioHapticsRestore(fd04) && !Reports.IsClassicRumbleCommand(fd04) &&
                                              !Reports.IsAudioHapticsRestore(f0108) && Reports.IsClassicRumbleCommand(f0108);
                                Check(vcOk && classicToRestore && restoreToClassic && failedClassicUnderRestore && fd04Ok,
                                      "Actuator ownership state machine: 0xF1 voice-coil restore + FD/04 precedence + replacement merge + failed-state requeue safety");

                                // BatteryStabilizer + TrayTipSyncState + FormatTrayTooltip consistency tests
                                {
                                    var stab = new BatteryStabilizer();
                                    // First valid reading locks in immediately (zero startup delay)
                                    var r0 = stab.Observe(deviceGeneration: 1, fullReport: true, rawBattery: 65, rawCharging: true, nowMs: 1000);
                                    // Adjacent 65% <-> 75% flicker (<4s) must NOT oscillate output
                                    var r1 = stab.Observe(1, true, 75, true, 2000);
                                    var r2 = stab.Observe(1, true, 75, true, 4500);
                                    var r3 = stab.Observe(1, true, 65, true, 4600); // dipped back -> resets debounce window
                                    var r4 = stab.Observe(1, true, 75, true, 5000);
                                    var r5 = stab.Observe(1, true, 75, true, 8999); // 3999ms < 4000ms -> still 65
                                    var r6 = stab.Observe(1, true, 75, true, 9000); // sustained 4000ms -> commits 75
                                    // Brief charging glitch (<1.5s) is rejected; sustained charging change (>=1.5s) commits
                                    var chg1 = stab.Observe(1, true, 75, false, 9500);
                                    var chg2 = stab.Observe(1, true, 75, false, 10999);
                                    var chg3 = stab.Observe(1, true, 75, false, 11000);
                                    // Reaching 100% Full commits immediately (battery=100, charging=false)
                                    var chgFull = stab.Observe(1, true, 100, false, 11200);
                                    // Basic non-full BT report & DeviceGeneration swap reset cleanly
                                    var chgBasic = stab.Observe(1, false, -1, false, 11500);
                                    var chgNewGen = stab.Observe(2, true, 45, false, 11600);
                                    // Clock jump / wake (>30s gap) re-anchors immediately to post-wake level
                                    var chgWake = stab.Observe(2, true, 85, true, 60_000);
                                    Check(r0 == (65, true) && r1 == (65, true) && r2 == (65, true) &&
                                          r3 == (65, true) && r4 == (65, true) && r5 == (65, true) &&
                                          r6 == (75, true) &&
                                          chg1 == (75, true) && chg2 == (75, true) && chg3 == (75, false) &&
                                          chgFull == (100, false) &&
                                          chgBasic == (-1, false) && chgNewGen == (45, false) &&
                                          chgWake == (85, true),
                                          "BatteryStabilizer debounces 10%-bucket oscillation (65%<->75%) & charging glitches, commits Full/wake/gen-change immediately");

                                    // TrayTipSyncState never latches AppliedTip when Shell_NotifyIcon fails transiently, and self-heals on retry/TaskbarCreated
                                    var tipSync = new TrayTipSyncState();
                                    tipSync.OnIconCreated(hasTray: true, "DualFusion");
                                    int ipcCalls = 0;
                                    bool ok75 = tipSync.Apply("DualSense (蓝牙 · 约 75%) → DS5", hasTray: true, _ => { ipcCalls++; return true; });
                                    bool ok75Dup = tipSync.Apply("DualSense (蓝牙 · 约 75%) → DS5", hasTray: true, _ => { ipcCalls++; return true; });
                                    bool fail65 = tipSync.Apply("DualSense (蓝牙 · 约 65% · 充电中) → DS5", hasTray: true, _ => { ipcCalls++; return false; });
                                    bool needsRetry = tipSync.NeedsApply && tipSync.AppliedTip!.Contains("75%") && tipSync.PendingTip.Contains("65%");
                                    bool retry65 = tipSync.RetryPending(hasTray: true, _ => { ipcCalls++; return true; });
                                    bool synced65 = !tipSync.NeedsApply && tipSync.AppliedTip!.Contains("65%");
                                    tipSync.OnTaskbarRecreated(hasTray: false);
                                    bool afterLostTray = tipSync.NeedsApply && tipSync.AppliedTip == null;
                                    tipSync.OnTaskbarRecreated(hasTray: true);
                                    bool afterRecreated = !tipSync.NeedsApply && tipSync.AppliedTip!.Contains("65%");
                                    Check(ok75 && ok75Dup && !fail65 && needsRetry && retry65 && synced65 && afterLostTray && afterRecreated && ipcCalls == 3,
                                          $"TrayTipSyncState retries failed NIF_TIP without latching stale state and preserves latest tip across TaskbarCreated (ipc={ipcCalls})");

                                    // B7 regression: A succeeds -> B fails (PendingTip=B) -> returns to A -> TrayTipHostSync must replace PendingTip back to A so WM_MOUSEMOVE never resurrects stale B
                                    {
                                        var b7Shell = new TrayTipSyncState();
                                        b7Shell.OnIconCreated(hasTray: true, "DualFusion");
                                        var b7Host = new TrayTipHostSync();
                                        int b7Ipc = 0;
                                        bool b7FailB = true;
                                        var profB7 = new Profile { Name = "全局默认" };
                                        var stA = new Status("DualSense", "DS5", new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 75, false, true, true), Mode: OutputMode.DS5, Managed: true) { StabilizedBattery = 75, StabilizedCharging = false };
                                        var stB = new Status("DualSense", "DS5", new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 65, true, true, true), Mode: OutputMode.DS5, Managed: true) { StabilizedBattery = 65, StabilizedCharging = true };
                                        var keyA = CoreRuntime.TrayTipKey.From(stA, profB7, paused: false);
                                        var keyB = CoreRuntime.TrayTipKey.From(stB, profB7, paused: false);
                                        string txtA = CoreRuntime.FormatTrayTooltip(stA, profB7, paused: false);
                                        string txtB = CoreRuntime.FormatTrayTooltip(stB, profB7, paused: false);

                                        bool step1 = b7Host.Sync(keyA, 1_000, false, b7Shell.NeedsApply, () => txtA, t => b7Shell.Apply(t, true, _ => { b7Ipc++; return true; }));
                                        bool step2 = b7Host.Sync(keyB, 1_100, false, b7Shell.NeedsApply, () => txtB, t => b7Shell.Apply(t, true, _ => { b7Ipc++; return !b7FailB; }));
                                        bool afterFail = !step2 && b7Host.HasPendingFailure && b7Shell.NeedsApply && b7Shell.PendingTip == TrayTipSyncState.Normalize(txtB) && b7Shell.AppliedTip == TrayTipSyncState.Normalize(txtA);
                                        // Return to A only 10ms later (well inside 500ms retry backoff for B): must clear PendingTip back to A immediately with 0 extra IPC
                                        bool step3 = b7Host.Sync(keyA, 1_110, false, b7Shell.NeedsApply, () => txtA, t => b7Shell.Apply(t, true, _ => { b7Ipc++; return true; }));
                                        bool hoverOk = b7Shell.RetryPending(true, _ => { b7Ipc++; return true; });
                                        Check(step1 && afterFail && step3 && !b7Host.HasPendingFailure && !b7Shell.NeedsApply &&
                                              hoverOk && b7Shell.AppliedTip == TrayTipSyncState.Normalize(txtA) && b7Shell.PendingTip == TrayTipSyncState.Normalize(txtA) && b7Ipc == 2,
                                              $"TrayTipHostSync clears PendingTip on A->B(fail)->A so WM_MOUSEMOVE never resurrects obsolete tooltip B (ipc={b7Ipc})");
                                    }

                                    // CoreRuntime.FormatTrayTooltip & TrayTipKey include stabilized battery, charging/ETA state, and language consistently within 120 chars
                                    var savedLang = L.Current;
                                    try
                                    {
                                        var profTip = new Profile { Name = "全局默认" };
                                        var btFrame = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 75, true, true, true);
                                        var stStab = new Status("DualSense", "DS5", btFrame, Mode: OutputMode.DS5, Managed: true)
                                        {
                                            StabilizedBattery = 65,
                                            StabilizedCharging = true
                                        };
                                        L.Set(AppLanguage.ZhCn);
                                        string zhTip = CoreRuntime.FormatTrayTooltip(stStab, profTip, paused: false);
                                        var kZh = CoreRuntime.TrayTipKey.From(stStab, profTip, paused: false);
                                        var kDis = CoreRuntime.TrayTipKey.From(stStab with { StabilizedCharging = false }, profTip, paused: false);
                                        L.Set(AppLanguage.EnUs);
                                        string enTip = CoreRuntime.FormatTrayTooltip(stStab, profTip, paused: false);
                                        var kEn = CoreRuntime.TrayTipKey.From(stStab, profTip, paused: false);
                                        Check(stStab.EffectiveBattery == 65 && stStab.EffectiveCharging &&
                                              zhTip.Contains("65%") && (zhTip.Contains("充满") || zhTip.Contains("充电中")) && zhTip.Length <= 120 &&
                                              enTip.Contains("65%") && (enTip.Contains("to full") || enTip.Contains("Charging")) && enTip.Length <= 120 &&
                                              kZh != kDis && kZh != kEn,
                                              "FormatTrayTooltip & TrayTipKey reflect stabilized battery, charging/ETA state, and language within 120 chars");
                                    }
                                    finally
                                    {
                                        L.Set(savedLang);
                                    }
                                }

                                // ChargeEtaEstimator: segmented CC/CV prior curves, EMA calibration, anomaly guards, & bilingual tray formatting
                                {
                                    // 1. Segmented CC/CV monotonicity, CV slower than CC (1.8-2.2x), & DualSense vs Edge prior curves
                                    double ds5Total = ChargeEtaEstimator.PriorRemainingMinutes(isEdge: false, 0);
                                    double edgeTotal = ChargeEtaEstimator.PriorRemainingMinutes(isEdge: true, 0);
                                    bool monoOk = true;
                                    bool edgeFasterOk = true;
                                    for (int pct = 5; pct < 100; pct += 5)
                                    {
                                        double ds5Cur = ChargeEtaEstimator.PriorRemainingMinutes(false, pct);
                                        double ds5Next = ChargeEtaEstimator.PriorRemainingMinutes(false, Math.Min(100, pct + 5));
                                        double edgeCur = ChargeEtaEstimator.PriorRemainingMinutes(true, pct);
                                        double edgeNext = ChargeEtaEstimator.PriorRemainingMinutes(true, Math.Min(100, pct + 5));
                                        if (!(ds5Cur > ds5Next && edgeCur > edgeNext)) monoOk = false;
                                        if (!(edgeCur < ds5Cur)) edgeFasterOk = false;
                                    }
                                    double ds5CcPerPct = ChargeEtaEstimator.PriorMinutesBetween(false, 20, 70) / 50.0;
                                    double ds5CvPerPct = ChargeEtaEstimator.PriorMinutesBetween(false, 80, 100) / 20.0;
                                    double cvCcRatio = ds5CvPerPct / ds5CcPerPct;
                                    double edgeCcPerPct = ChargeEtaEstimator.PriorMinutesBetween(true, 20, 70) / 50.0;
                                    double edgeCvPerPct = ChargeEtaEstimator.PriorMinutesBetween(true, 80, 100) / 20.0;
                                    double edgeCvCcRatio = edgeCvPerPct / edgeCcPerPct;
                                    Check(ds5Total is >= 120.0 and <= 160.0 &&
                                          edgeTotal is >= 90.0 and <= 120.0 &&
                                          monoOk && edgeFasterOk &&
                                          cvCcRatio is >= 1.8 and <= 2.2 &&
                                          edgeCvCcRatio is >= 1.8 and <= 2.2,
                                          $"ChargeEtaEstimator prior CC/CV curves valid (DS5={ds5Total:F1}m, Edge={edgeTotal:F1}m, CV/CC={cvCcRatio:F2}x)");

                                    // Helper to feed regular 10s samples so debounce & sleep-gap logic reflect real streaming
                                    static ChargeEtaEstimate StreamUntil(ChargeEtaEstimator est, long gen, bool isEdge, int bat, bool chg, bool full, ref long clockMs, long durationMs)
                                    {
                                        long target = clockMs + durationMs;
                                        ChargeEtaEstimate lastRes = est.Observe(gen, isEdge, true, true, bat, chg, full, clockMs);
                                        while (clockMs < target)
                                        {
                                            clockMs = Math.Min(target, clockMs + 10_000);
                                            lastRes = est.Observe(gen, isEdge, true, true, bat, chg, full, clockMs);
                                        }
                                        return lastRes;
                                    }

                                    // 2. Immediate prior on plug-in + ignore <1 min boundary jitter + fast USB-C PD convergence
                                    var fastEst = new ChargeEtaEstimator();
                                    long tFast = 10_000;
                                    var ePlug = fastEst.Observe(1, false, true, true, 25, true, false, tFast);
                                    bool initPriorOk = ePlug.IsCharging && !ePlug.IsCalibrated && Math.Abs(ePlug.RateScale - 1.0) < 1e-6 &&
                                                       ePlug.Phase == ChargePhase.ConstantCurrent && ePlug.RemainingMinutes > 90;
                                    // Boundary rise 25% -> 35% at +25s (< 60s ignore window) must anchor cleanly without calibrating RateScale
                                    tFast += 25_000;
                                    fastEst.Observe(1, false, true, true, 35, true, false, tFast);
                                    tFast += 4_000;
                                    var eBound = fastEst.Observe(1, false, true, true, 35, true, false, tFast);
                                    bool boundaryIgnored = !eBound.IsCalibrated && Math.Abs(eBound.RateScale - 1.0) < 1e-6 && eBound.BatteryPercent == 35;
                                    // Smooth minute countdown inside 35% bucket before step transition (at +3m, RemainingMinutes drops by ~3m)
                                    int remAt35Start = eBound.RemainingMinutes;
                                    var eMid35 = StreamUntil(fastEst, 1, false, 35, true, false, ref tFast, 3 * 60_000);
                                    bool smoothCountdown = eMid35.RemainingMinutes < remAt35Start && eMid35.RemainingMinutes >= remAt35Start - 4;
                                    // Fast USB-C PD: 35% -> 45% in ~5.75 min total (~0.5x nominal 11.5m), then 45% -> 55% in ~5.75 min
                                    StreamUntil(fastEst, 1, false, 35, true, false, ref tFast, 2 * 60_000 + 45_000);
                                    fastEst.Observe(1, false, true, true, 45, true, false, tFast);
                                    tFast += 4_000;
                                    var eFastStep1 = fastEst.Observe(1, false, true, true, 45, true, false, tFast);
                                    StreamUntil(fastEst, 1, false, 45, true, false, ref tFast, 5 * 60_000 + 45_000);
                                    fastEst.Observe(1, false, true, true, 55, true, false, tFast);
                                    tFast += 4_000;
                                    var eFastStep2 = fastEst.Observe(1, false, true, true, 55, true, false, tFast);
                                    Check(initPriorOk && boundaryIgnored && smoothCountdown &&
                                          eFastStep1.IsCalibrated && eFastStep1.RateScale < 0.85 &&
                                          eFastStep2.RateScale < 0.65 && eFastStep2.RateScale >= ChargeEtaEstimator.MinRateScale,
                                          $"ChargeEtaEstimator prior, <1m boundary guard, countdown, & fast USB-C EMA converge (scale={eFastStep2.RateScale:F2}x)");

                                    // 3. Slow USB 2.0 (500mA) convergence (~2.2x nominal) + brief loose-cable grace + full/unplug/gen reset
                                    var slowEst = new ChargeEtaEstimator();
                                    long tSlow = 50_000;
                                    slowEst.Observe(10, false, true, true, 35, true, false, tSlow);
                                    StreamUntil(slowEst, 10, false, 35, true, false, ref tSlow, 25 * 60_000);
                                    slowEst.Observe(10, false, true, true, 45, true, false, tSlow);
                                    tSlow += 4_000;
                                    var eSlow1 = slowEst.Observe(10, false, true, true, 45, true, false, tSlow);
                                    StreamUntil(slowEst, 10, false, 45, true, false, ref tSlow, 25 * 60_000);
                                    slowEst.Observe(10, false, true, true, 55, true, false, tSlow);
                                    tSlow += 4_000;
                                    var eSlow2 = slowEst.Observe(10, false, true, true, 55, true, false, tSlow);
                                    // Brief 3s loose-cable unplug immediately displays NotCharging, then preserves calibration upon reconnect
                                    tSlow += 1_000;
                                    var eWiggleOff = slowEst.Observe(10, false, true, true, 55, false, false, tSlow);
                                    tSlow += 3_000;
                                    var eWiggleBack = slowEst.Observe(10, false, true, true, 55, true, false, tSlow);
                                    // Sustained unplug (> 8s) resets calibration cleanly
                                    tSlow += 1_000;
                                    slowEst.Observe(10, false, true, true, 55, false, false, tSlow);
                                    tSlow += 9_000;
                                    slowEst.Observe(10, false, true, true, 55, false, false, tSlow);
                                    tSlow += 1_000;
                                    var eAfterUnplug = slowEst.Observe(10, false, true, true, 55, true, false, tSlow);
                                    // Entering status == 0x2 (Full) OR battery == 100 while charging immediately enters Charged
                                    tSlow += 2_000;
                                    var eFullFlag = slowEst.Observe(10, false, true, true, 100, false, true, tSlow);
                                    var eBat100Chg = slowEst.Observe(10, false, true, true, 100, true, false, tSlow + 2_000);
                                    // DeviceGeneration or model switch resets cleanly
                                    var eGenSwap = slowEst.Observe(11, true, true, true, 85, true, false, tSlow + 4_000);
                                    Check(eSlow1.RateScale > 1.4 && eSlow2.RateScale > 1.75 && eSlow2.RateScale <= ChargeEtaEstimator.MaxRateScale &&
                                          eWiggleOff.State == ChargeEtaState.NotCharging && eWiggleBack.IsCalibrated && Math.Abs(eWiggleBack.RateScale - eSlow2.RateScale) < 1e-6 &&
                                          !eAfterUnplug.IsCalibrated && Math.Abs(eAfterUnplug.RateScale - 1.0) < 1e-6 &&
                                          eFullFlag.IsCharged && eFullFlag.RemainingMinutes == 0 && eFullFlag.Phase == ChargePhase.Full &&
                                          eBat100Chg.IsCharged && eBat100Chg.RemainingMinutes == 0 &&
                                          eGenSwap.IsCharging && !eGenSwap.IsCalibrated && eGenSwap.Phase == ChargePhase.ConstantVoltage,
                                          $"ChargeEtaEstimator slow USB 2.0 EMA ({eSlow2.RateScale:F2}x), cable-wiggle grace, unplug/gen reset & Full/100% transition");

                                    // 4. Extreme clamping (0.35x .. 3.5x), sleep gap & backward clock jump protection, & Frame.Parse BatteryStatus
                                    var guardEst = new ChargeEtaEstimator();
                                    long tGuard = 100_000;
                                    guardEst.Observe(20, false, true, true, 35, true, false, tGuard);
                                    // Sleep jump (+3 hours in a single tick) must NOT blow up RateScale
                                    tGuard += 3 * 3600_000L;
                                    var eWake = guardEst.Observe(20, false, true, true, 45, true, false, tGuard);
                                    // Continuous 85-min stall for 10% step clamps safely <= MaxRateScale (3.5x)
                                    StreamUntil(guardEst, 20, false, 45, true, false, ref tGuard, 85 * 60_000);
                                    guardEst.Observe(20, false, true, true, 55, true, false, tGuard);
                                    tGuard += 4_000;
                                    var eClampHi = guardEst.Observe(20, false, true, true, 55, true, false, tGuard);
                                    // Ultra-fast 70s jump for 10% step clamps safely >= MinRateScale (0.35x)
                                    StreamUntil(guardEst, 20, false, 55, true, false, ref tGuard, 70_000);
                                    guardEst.Observe(20, false, true, true, 65, true, false, tGuard);
                                    tGuard += 4_000;
                                    var eClampLo = guardEst.Observe(20, false, true, true, 65, true, false, tGuard);
                                    // Backward clock jump resets session cleanly
                                    var eBackClock = guardEst.Observe(20, false, true, true, 65, true, false, 500);
                                    // Frame.Parse extracts BatteryStatus (0=discharging, 1=charging, 2=full, 0xA=fault)
                                    var pktChg = new byte[64]; pktChg[0] = 1; pktChg[8] = 8; pktChg[53] = 0x16; // charging 65%
                                    var pktFull = new byte[64]; pktFull[0] = 1; pktFull[8] = 8; pktFull[53] = 0x2A; // full 100%
                                    var pktErr = new byte[64]; pktErr[0] = 1; pktErr[8] = 8; pktErr[53] = 0xA0; // fault
                                    Check(!eWake.IsCalibrated && Math.Abs(eWake.RateScale - 1.0) < 1e-6 &&
                                          eClampHi.RateScale <= ChargeEtaEstimator.MaxRateScale && eClampHi.RateScale > 1.5 &&
                                          eClampLo.RateScale >= ChargeEtaEstimator.MinRateScale && eClampLo.RateScale < eClampHi.RateScale &&
                                          !eBackClock.IsCalibrated && Math.Abs(eBackClock.RateScale - 1.0) < 1e-6 &&
                                          Frame.Parse(pktChg, out var fChg) && fChg.Battery == 65 && fChg.Charging && fChg.BatteryStatus == 1 && !fChg.BatteryFull &&
                                          Frame.Parse(pktFull, out var fFull) && fFull.Battery == 100 && !fFull.Charging && fFull.BatteryStatus == 2 && fFull.BatteryFull &&
                                          Frame.Parse(pktErr, out var fErr) && fErr.Battery == -1 && !fErr.Charging && !fErr.BatteryFull,
                                          "ChargeEtaEstimator sleep/clock-jump/clamp guards & Frame.Parse BatteryStatus (charging/full/fault)");

                                    // 5. Bilingual formatting & 120-char tray tooltip truncation safety
                                    var etaSavedLang = L.Current;
                                    try
                                    {
                                        var longProf = new Profile { Name = "SuperLongProfileTitleFor120CharacterTrayTooltipSafetyCheck" };
                                        var stdProf = new Profile { Name = "全局默认" };
                                        var eta45 = new ChargeEtaEstimate(ChargeEtaState.Estimating, 45, ChargePhase.ConstantCurrent, IsCalibrated: true, RateScale: 0.72, BatteryPercent: 65);
                                        var eta85 = new ChargeEtaEstimate(ChargeEtaState.Estimating, 85, ChargePhase.ConstantCurrent, IsCalibrated: false, RateScale: 1.0, BatteryPercent: 35);
                                        var etaFull = new ChargeEtaEstimate(ChargeEtaState.Charged, 0, ChargePhase.Full, IsCalibrated: true, RateScale: 0.9, BatteryPercent: 100);
                                        var stChg45 = new Status("DualSense", "DS5", new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 65, true, true, false, BatteryStatus: 1), Mode: OutputMode.DS5, Managed: true) { ChargeEta = eta45 };
                                        var stChg85 = new Status("DualSense Edge", "DS5", new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 35, true, true, false, BatteryStatus: 1), Mode: OutputMode.Keyboard, Managed: true) { ChargeEta = eta85 };
                                        var stFull = new Status("DualSense", "DS5", new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 100, false, true, false, BatteryStatus: 2), Mode: OutputMode.DS5, Managed: true) { ChargeEta = etaFull };

                                        L.Set(AppLanguage.ZhCn);
                                        string zhTip45 = CoreRuntime.FormatTrayTooltip(stChg45, stdProf, paused: false);
                                        string zhTipFull = CoreRuntime.FormatTrayTooltip(stFull, stdProf, paused: false);
                                        string zhTipLong = CoreRuntime.FormatTrayTooltip(stChg85, longProf, paused: false);
                                        string zhOrb45 = ChargeEtaFormatter.FormatOrbSubLabel(eta45);
                                        string zhOrbFull = ChargeEtaFormatter.FormatOrbSubLabel(etaFull);
                                        string zhDet45 = ChargeEtaFormatter.FormatInputTooltipDetail(eta45);
                                        var kEta45 = CoreRuntime.TrayTipKey.From(stChg45, stdProf, paused: false);
                                        var kEta44 = CoreRuntime.TrayTipKey.From(stChg45 with { ChargeEta = eta45 with { RemainingMinutes = 44 } }, stdProf, paused: false);

                                        L.Set(AppLanguage.EnUs);
                                        string enTip45 = CoreRuntime.FormatTrayTooltip(stChg45, stdProf, paused: false);
                                        string enTipFull = CoreRuntime.FormatTrayTooltip(stFull, stdProf, paused: false);
                                        string enTipLong = CoreRuntime.FormatTrayTooltip(stChg85, longProf, paused: false);
                                        string enOrb85 = ChargeEtaFormatter.FormatOrbSubLabel(eta85);
                                        string enOrbFull = ChargeEtaFormatter.FormatOrbSubLabel(etaFull);
                                        string enDet45 = ChargeEtaFormatter.FormatInputTooltipDetail(eta45);

                                        Check(zhTip45.Contains("约 65%") && zhTip45.Contains("约 45 分钟充满") && zhTip45.Length <= 120 &&
                                              zhTipFull.Contains("已充满") && zhTipFull.Length <= 120 &&
                                              zhTipLong.Length <= 120 && zhTipLong.Contains("35%") &&
                                              zhOrb45 == "~45m" && zhOrbFull == "已充满" && zhDet45.Contains("实测校准") &&
                                              kEta45 != kEta44 &&
                                              enTip45.Contains("~65%") && enTip45.Contains("~45m to full") && enTip45.Length <= 120 &&
                                              enTipFull.Contains("Charged") && enTipFull.Length <= 120 &&
                                              enTipLong.Length <= 120 && enTipLong.Contains("35%") &&
                                              enOrb85 == "~1h25m" && enOrbFull == "Charged" && enDet45.Contains("calibrated"),
                                              $"ChargeEta bilingual formatting & 120-char tray tooltip cap verified (zhLong={zhTipLong.Length}, enLong={enTipLong.Length})");
                                    }
                                    finally
                                    {
                                        L.Set(etaSavedLang);
                                    }
                                }

                                // Bluetooth idle auto-disconnect: MAC parsers (BTHENUM DEV_, service instance, Feature 0x09 LE + BT 0xA3 CRC),
                                // invalid MAC safety guard, anti-drift BtIdleTracker state machine, and GeneralOptions backward compatibility.
                                {
                                    // 1. MAC extraction from PnP instance IDs / HID paths (and rejection of Base UUID / malformed strings)
                                    Check(BluetoothDisconnect.TryParseMacFromInstanceId(@"BTHENUM\DEV_AABBCCDDEEFF\8&12345678&0&BLUETOOTHDEVICE_AABBCCDDEEFF", out ulong mac1) &&
                                          mac1 == 0x0000AABBCCDDEEFFUL &&
                                          BluetoothDisconnect.TryParseMacFromInstanceId(@"\\?\bthenum#dev_a0ab51123456#8&1234&0&0000#{00001124-0000-1000-8000-00805f9b34fb}", out ulong mac2) &&
                                          mac2 == 0x0000A0AB51123456UL &&
                                          BluetoothDisconnect.TryParseMacFromInstanceId(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C_PID&0CE6\8&27996B2B&0&A0AB51123456_C00000000", out ulong mac3) &&
                                          mac3 == 0x0000A0AB51123456UL &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(@"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#9&2c3d4e5f&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(@"USB\VID_054C&PID_0CE6\6&1A2B3C4D&0&1", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(@"BTHENUM\DEV_000000000000\0", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(@"BTHENUM\DEV_FFFFFFFFFFFF\0", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(@"BTHENUM\DEV_AABBCCDDEEF\0", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(@"BTHENUM\DEV_AABBCCDDEEFF0\0", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(@"BTHENUM\DEV_AABBCCDDEEZZ\0", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId("", out _) &&
                                          !BluetoothDisconnect.TryParseMacFromInstanceId(null, out _),
                                          "BluetoothDisconnect.TryParseMacFromInstanceId parses DEV_ & BTHENUM service MACs while rejecting Base UUID and malformed IDs");

                                    // 2. DualSense Feature Report 0x09 little-endian MAC + Bluetooth 0xA3 CRC32 validation
                                    var feat09 = new byte[20];
                                    feat09[0] = 0x09;
                                    feat09[1] = 0xFF; feat09[2] = 0xEE; feat09[3] = 0xDD; feat09[4] = 0xCC; feat09[5] = 0xBB; feat09[6] = 0xAA;
                                    BinaryPrimitives.WriteUInt32LittleEndian(feat09.AsSpan(16, 4), Reports.Crc(0xa3, feat09.AsSpan(0, 16)));
                                    var feat09BadCrc = (byte[])feat09.Clone(); feat09BadCrc[16] ^= 0x01;
                                    var feat09WrongId = (byte[])feat09.Clone(); feat09WrongId[0] = 0x05;
                                    var feat09Zero = new byte[20]; feat09Zero[0] = 0x09;
                                    BinaryPrimitives.WriteUInt32LittleEndian(feat09Zero.AsSpan(16, 4), Reports.Crc(0xa3, feat09Zero.AsSpan(0, 16)));
                                    var feat09AllFF = new byte[20]; feat09AllFF[0] = 0x09;
                                    Array.Fill(feat09AllFF, (byte)0xFF, 1, 6);
                                    BinaryPrimitives.WriteUInt32LittleEndian(feat09AllFF.AsSpan(16, 4), Reports.Crc(0xa3, feat09AllFF.AsSpan(0, 16)));
                                    Check(BluetoothDisconnect.TryParseMacFromFeature09(feat09, out ulong mac09Bt, isBluetooth: true) &&
                                          mac09Bt == 0x0000AABBCCDDEEFFUL &&
                                          BluetoothDisconnect.TryParseMacFromFeature09(feat09.AsSpan(0, 7), out ulong mac09Usb, isBluetooth: false) &&
                                          mac09Usb == 0x0000AABBCCDDEEFFUL &&
                                          !BluetoothDisconnect.TryParseMacFromFeature09(feat09.AsSpan(0, 19), out _, isBluetooth: true) &&
                                          !BluetoothDisconnect.TryParseMacFromFeature09(feat09BadCrc, out _, isBluetooth: true) &&
                                          !BluetoothDisconnect.TryParseMacFromFeature09(feat09WrongId, out _, isBluetooth: false) &&
                                          !BluetoothDisconnect.TryParseMacFromFeature09(feat09Zero, out _, isBluetooth: true) &&
                                          !BluetoothDisconnect.TryParseMacFromFeature09(feat09AllFF, out _, isBluetooth: true),
                                          "BluetoothDisconnect.TryParseMacFromFeature09 decodes LE MAC bytes 1..6, verifies BT 0xA3 CRC, and rejects invalid frames");

                                    // Invalid MACs must short-circuit DisconnectByAddress with ERROR_INVALID_PARAMETER without touching any radio
                                    Check(!BluetoothDisconnect.DisconnectByAddress(0, out int invErr1) && invErr1 == 87 &&
                                          !BluetoothDisconnect.DisconnectByAddress(0xFFFFFFFFFFFFUL, out int invErr2) && invErr2 == 87 &&
                                          !BluetoothDisconnect.DisconnectByAddress(0x0100AABBCCDDEEFFUL, out int invErr3) && invErr3 == 87 &&
                                          BluetoothDisconnect.FormatMacMasked(0x0000AABBCCDDEEFFUL) == "**:**:**:DD:EE:FF",
                                          "BluetoothDisconnect.DisconnectByAddress rejects invalid addresses safely without touching radios");

                                    // 3. BtIdleTracker anti-drift activity classifier
                                    var btNeutral = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, true);
                                    var btDriftAndGyro = btNeutral with
                                    {
                                        LX = (byte)(128 + BtIdleTracker.StickDeltaThreshold),
                                        LY = (byte)(128 - BtIdleTracker.StickDeltaThreshold),
                                        RX = (byte)(128 + BtIdleTracker.StickDeltaThreshold),
                                        RY = (byte)(128 - BtIdleTracker.StickDeltaThreshold),
                                        LT = (byte)BtIdleTracker.TriggerThreshold,
                                        RT = (byte)BtIdleTracker.TriggerThreshold,
                                        Bits = (1 << 14) | (1 << 15), // trigger-derived bits from Frame.Parse must NOT bypass TriggerThreshold!
                                        Pitch = 450, Yaw = -380, Roll = 220, AccelX = 320, AccelY = -280, AccelZ = 8240
                                    };
                                    Check(!BtIdleTracker.HasUserActivity(btNeutral) &&
                                          !BtIdleTracker.HasUserActivity(btDriftAndGyro) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { Bits = 1 << 1 }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { Bits = 1 << 16 }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { Bits = 1 << 21 }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { LT = (byte)(BtIdleTracker.TriggerThreshold + 1) }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { RT = (byte)(BtIdleTracker.TriggerThreshold + 1) }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { LX = (byte)(128 + BtIdleTracker.StickDeltaThreshold + 1) }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { RY = (byte)(128 - BtIdleTracker.StickDeltaThreshold - 1) }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { Finger = 5, TouchX = 500, TouchY = 400 }) &&
                                          BtIdleTracker.HasUserActivity(btNeutral with { Finger2 = 9, TouchX2 = 900, TouchY2 = 500 }),
                                          "BtIdleTracker.HasUserActivity ignores minor stick drift/trigger noise/gyro noise and detects real inputs");

                                    // 4. BtIdleTracker state machine lifecycle (timeout, activity reset, USB guard, observation gap guard, debounce, disable, live shorten)
                                    const string btPathA = @"\\?\hid#bt_a#0#{guid}";
                                    const string btPathB = @"\\?\hid#bt_b#0#{guid}";
                                    var tracker = new BtIdleTracker();
                                    // 5 min idle with continuous drift+gyro noise frames every 1s -> fires once at exactly 300,000ms
                                    bool firedEarly = false;
                                    for (long ts = 0; ts < 300_000; ts += 1_000)
                                        if (tracker.OnFrameObserved(btDriftAndGyro, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts))
                                            firedEarly = true;
                                    bool firedAtExact = tracker.OnFrameObserved(btDriftAndGyro, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000);
                                    bool firedDuringCooldown = tracker.OnFrameObserved(btDriftAndGyro, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 301_000);
                                    Check(!firedEarly && firedAtExact && !firedDuringCooldown && tracker.CooldownUntilMs == 300_000 + BtIdleTracker.CooldownAfterTriggerMs,
                                          "BtIdleTracker triggers exactly once at configured timeout with drift/gyro noise and enforces cooldown");

                                    // Activity at t=250s resets timer so t=300s does NOT fire and t=550s fires
                                    var trAct = new BtIdleTracker();
                                    bool actPreFire = false;
                                    for (long ts = 0; ts <= 549_000; ts += 1_000)
                                    {
                                        var fr = ts == 250_000 ? (btNeutral with { Bits = 1 << 1 }) : btDriftAndGyro;
                                        if (trAct.OnFrameObserved(fr, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts))
                                            actPreFire = true;
                                    }
                                    bool actFireAt550 = trAct.OnFrameObserved(btDriftAndGyro, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 550_000);
                                    Check(!actPreFire && actFireAt550, "BtIdleTracker resets idle countdown on real user button press");

                                    // USB wired never tracks or triggers
                                    var trUsb = new BtIdleTracker();
                                    bool usbFired = false;
                                    for (long ts = 0; ts <= 600_000; ts += 1_000)
                                        if (trUsb.OnFrameObserved(btNeutral, btPathA, isBluetooth: false, timeoutMinutes: 5, nowMs: ts))
                                            usbFired = true;
                                    Check(!usbFired && !trUsb.IsTracking, "BtIdleTracker never tracks or triggers on USB wired controllers");

                                    // Unobservable input (Direct UIPI gap >2s or canObserveInput=false) resets cleanly and never false-disconnects
                                    var trGap = new BtIdleTracker();
                                    for (long ts = 0; ts <= 298_000; ts += 1_000)
                                        trGap.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                    bool gapTickBlocked = trGap.OnTick(true, true, btPathA, canObserveInput: false, timeoutMinutes: 5, nowMs: 300_000);
                                    Check(!gapTickBlocked && !trGap.IsTracking, "BtIdleTracker resets immediately when input cannot be observed");

                                    for (long ts = 0; ts <= 298_000; ts += 1_000)
                                        trGap.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                    bool gapStaleTick = trGap.OnTick(true, true, btPathA, canObserveInput: true, timeoutMinutes: 5, nowMs: 300_500);
                                    Check(!gapStaleTick && !trGap.IsTracking, "BtIdleTracker resets on >2s observation gap instead of falsely disconnecting");

                                    // Setting timeout back to 0 stops timer immediately; shortening 30 -> 5 restarts countdown instead of instant kill; switching device resets
                                    var trCfg = new BtIdleTracker();
                                    for (long ts = 0; ts <= 600_000; ts += 1_000)
                                        trCfg.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 30, nowMs: ts);
                                    bool shortenInstant = trCfg.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 601_000);
                                    bool switchPathInstant = trCfg.OnFrameObserved(btNeutral, btPathB, isBluetooth: true, timeoutMinutes: 5, nowMs: 602_000);
                                    bool disableResets = !trCfg.OnFrameObserved(btNeutral, btPathB, isBluetooth: true, timeoutMinutes: 0, nowMs: 603_000) && !trCfg.IsTracking;
                                    trCfg.NoteDisconnectFailed(700_000);
                                    Check(!shortenInstant && !switchPathInstant && disableResets && trCfg.CooldownUntilMs >= 700_000 + BtIdleTracker.FailureBackoffMs,
                                          "BtIdleTracker handles live timeout changes, device swaps, disable=0 reset, and failure backoff cleanly");

                                    // B1 regression: TryResolveBluetoothAddress never falls back to unverified global Bluetooth enumeration
                                    bool rejectEmptyResolve = !BluetoothDisconnect.TryResolveBluetoothAddress("", null, out _, out _);
                                    bool rejectUsbResolve = !BluetoothDisconnect.TryResolveBluetoothAddress(@"\\?\usb#vid_054c&pid_0ce6#0000#{4d1e55b2-f16f-11cf-88cb-001111000030}", null, out _, out _);
                                    Check(rejectEmptyResolve && rejectUsbResolve,
                                          "BluetoothDisconnect.TryResolveBluetoothAddress refuses empty or unbound non-BT HID paths without global radio fallback");

                                    // B2 regression: same-batch button press cancels earlier neutral frame at timeout; OnTick requires fresh observable frame
                                    var trBatch = new BtIdleTracker();
                                    for (long ts = 0; ts < 300_000; ts += 1_000)
                                        trBatch.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                    trBatch.ObserveBatchFrame(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000);
                                    trBatch.ObserveBatchFrame(btNeutral with { Bits = 1 << 1 }, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000);
                                    trBatch.ObserveBatchFrame(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000);
                                    bool batchCanceled = !trBatch.CompleteBatch(btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000) && trBatch.IdleSinceMs == 300_000;
                                    for (long ts = 301_000; ts < 600_000; ts += 1_000)
                                        trBatch.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                    trBatch.ObserveBatchFrame(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 600_000);
                                    trBatch.ObserveBatchFrame(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 600_000);
                                    bool batchNeutralFired = trBatch.CompleteBatch(btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 600_000);
                                    var trTickFresh = new BtIdleTracker();
                                    for (long ts = 0; ts <= 298_500; ts += 500)
                                        trTickFresh.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                    // 1500ms silent window (> FreshObservationWindowMs=250ms, <= ObservationStaleMs=2000ms): must NOT false-disconnect on UIPI silence
                                    bool silentTickBlocked = !trTickFresh.OnTick(true, true, btPathA, canObserveInput: true, timeoutMinutes: 5, nowMs: 300_000);
                                    // Fresh neutral frame at 299,800ms (200ms <= 250ms): OnTick at 300,000ms fires cleanly
                                    trTickFresh.ObserveBatchFrame(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 299_800);
                                    bool freshTickFired = trTickFresh.OnTick(true, true, btPathA, canObserveInput: true, timeoutMinutes: 5, nowMs: 300_000);
                                    Check(batchCanceled && batchNeutralFired && silentTickBlocked && freshTickFired,
                                          "BtIdleTracker cancels timeout on same-batch activity and gates OnTick on fresh observable frames");

                                    // B4 regression: device-bound reclaim idle seed preserves elapsed time on same device and resets on swap/activity
                                    var trSeedMatch = new BtIdleTracker();
                                    trSeedMatch.SeedIdleElapsed(btPathA, 240_000);
                                    bool seedPre = trSeedMatch.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 10_000);
                                    bool seedCaptured = trSeedMatch.TryCaptureIdleElapsed(11_000, out string capPath, out long capElapsed);
                                    for (long ts = 11_000; ts < 70_000; ts += 1_000)
                                        trSeedMatch.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                    bool seedFiredAt60s = trSeedMatch.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 70_000);
                                    var trSeedSwap = new BtIdleTracker();
                                    trSeedSwap.SeedIdleElapsed(btPathA, 240_000);
                                    trSeedSwap.OnFrameObserved(btNeutral, btPathB, isBluetooth: true, timeoutMinutes: 5, nowMs: 10_000);
                                    bool swapDiscardedSeed = trSeedSwap.IdleSinceMs == 10_000;
                                    var trSeedAct = new BtIdleTracker();
                                    trSeedAct.SeedIdleElapsed(btPathA, 240_000);
                                    trSeedAct.OnFrameObserved(btNeutral with { Bits = 1 << 2 }, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 10_000);
                                    bool actDiscardedSeed = trSeedAct.IdleSinceMs == 10_000;
                                    Check(!seedPre && seedCaptured && capPath == btPathA && capElapsed == 241_000 && seedFiredAt60s && swapDiscardedSeed && actDiscardedSeed,
                                          "BtIdleTracker transfers device-bound idle elapsed across reclaim and discards seed on device swap or activity");

                                    // B2 multi-report RAWHID regression: intermediate press-and-release inside a single RAWHID packet must cancel idle timeout
                                    {
                                        var rawHid = new byte[8 + 10 * 2];
                                        BinaryPrimitives.WriteUInt32LittleEndian(rawHid.AsSpan(0, 4), 10); // dwSizeHid = 10 (BT simple report)
                                        BinaryPrimitives.WriteUInt32LittleEndian(rawHid.AsSpan(4, 4), 2);  // dwCount = 2
                                        // Report 0: Cross pressed (0x28 = Cross + neutral hat 8)
                                        rawHid[8 + 0] = 1; rawHid[8 + 1] = 128; rawHid[8 + 2] = 128; rawHid[8 + 3] = 128; rawHid[8 + 4] = 128; rawHid[8 + 5] = 0x28;
                                        // Report 1: Neutral released (0x08 = neutral hat 8)
                                        rawHid[18 + 0] = 1; rawHid[18 + 1] = 128; rawHid[18 + 2] = 128; rawHid[18 + 3] = 128; rawHid[18 + 4] = 128; rawHid[18 + 5] = 0x08;
                                        var latestBuf = new byte[78];
                                        var extractedBatch = new List<Frame>(4);
                                        int latestLen = GameBarInput.CopyLatestReportAndExtractBatch(rawHid, latestBuf, extractedBatch);
                                        var trOverlay = new BtIdleTracker();
                                        for (long ts = 0; ts < 300_000; ts += 1_000)
                                            trOverlay.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                        long epochBeforePress = trOverlay.ActivityEpoch;
                                        for (int bi = 0; bi < extractedBatch.Count; bi++)
                                            trOverlay.ObserveBatchFrame(extractedBatch[bi], btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000);
                                        bool overlayCanceled = !trOverlay.CompleteBatch(btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000);
                                        bool latestIsNeutral = Frame.Parse(latestBuf.AsSpan(0, latestLen), out var latestF) && !BtIdleTracker.HasUserActivity(latestF);
                                        // Also verify DeferTriggerOnContention retries after 250ms instead of resetting full 5min window
                                        var trDefer = new BtIdleTracker();
                                        for (long ts = 0; ts < 300_000; ts += 1_000)
                                            trDefer.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: ts);
                                        bool firstFire = trDefer.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_000);
                                        trDefer.DeferTriggerOnContention(5, 300_000);
                                        bool blockedAt100 = !trDefer.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_100);
                                        bool retriedAt250 = trDefer.OnFrameObserved(btNeutral, btPathA, isBluetooth: true, timeoutMinutes: 5, nowMs: 300_250);
                                        Check(latestLen == 10 && extractedBatch.Count == 2 && latestIsNeutral &&
                                              overlayCanceled && trOverlay.IdleSinceMs == 300_000 && trOverlay.ActivityEpoch > epochBeforePress &&
                                              firstFire && blockedAt100 && retriedAt250,
                                              "GameBarInput.CopyLatestReportAndExtractBatch preserves intermediate press-and-release activity and BtIdleTracker handles ActivityEpoch + contention deferral");
                                    }

                                    // 5. GeneralOptions BtIdleDisconnectMinutes legacy compatibility & validation (Source Generator)
                                    var legacyGen = GeneralOptions.Parse("{\"Silent\":false,\"Bindings\":[{\"Modifiers\":3,\"Key\":123},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0}]}");
                                    bool allAllowedOk = true;
                                    foreach (int mins in BtIdleTracker.AllowedMinutes)
                                    {
                                        var rt = GeneralOptions.Parse(System.Text.Json.JsonSerializer.Serialize(new GeneralOptions { BtIdleDisconnectMinutes = mins }, AppJsonContext.Default.GeneralOptions));
                                        if (rt.BtIdleDisconnectMinutes != mins) allAllowedOk = false;
                                    }
                                    bool invalidRejected = true;
                                    foreach (int bad in new[] { -5, 1, 12, 60 })
                                    {
                                        bool threw = false;
                                        try { GeneralOptions.Parse(System.Text.Json.JsonSerializer.Serialize(new GeneralOptions { BtIdleDisconnectMinutes = bad }, AppJsonContext.Default.GeneralOptions)); }
                                        catch (InvalidDataException) { threw = true; }
                                        if (!threw) invalidRejected = false;
                                    }
                                    Check(legacyGen.BtIdleDisconnectMinutes == 0 && allAllowedOk && invalidRejected,
                                          "GeneralOptions defaults missing BtIdleDisconnectMinutes to 0 and validates allowed timeout presets");
                                }
                            }

                            // InputStream async lifecycle hardening: retiring drain merge, deferred CTS disposal,
                            // unobserved fault prevention, and concurrent Read() + Dispose() race safety on async OVERLAPPED FileStream.
                            {
                                int unobservedCount = 0;
                                EventHandler<System.Threading.Tasks.UnobservedTaskExceptionEventArgs> onUnobserved = (_, e) =>
                                {
                                    Interlocked.Increment(ref unobservedCount);
                                    e.SetObserved();
                                };
                                System.Threading.Tasks.TaskScheduler.UnobservedTaskException += onUnobserved;
                                try
                                {
                                    static bool IsCtsDisposed(CancellationTokenSource cts)
                                    {
                                        try { _ = cts.Token; return false; }
                                        catch (ObjectDisposedException) { return true; }
                                    }

                                    // 1) CombineRetiringDrain preserves earlier pending drain alongside new pending tasks.
                                    var drain1 = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                    var drain2 = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                    var merged = InputStream.CombineRetiringDrain(drain1.Task, drain2.Task);
                                    var retainExisting = InputStream.CombineRetiringDrain(drain2.Task, null);
                                    drain1.SetException(new IOException("retiring drain 1 fault"));
                                    bool stillPendingAfterFirst = merged != null && !merged.IsCompleted;
                                    drain2.SetException(new IOException("retiring drain 2 fault"));
                                    bool mergedWaitThrew = false;
                                    try { merged?.Wait(1000); }
                                    catch (AggregateException) { mergedWaitThrew = true; }
                                    bool completedAfterSecond = merged != null && merged.IsCompleted && mergedWaitThrew;
                                    InputStream.ObserveTask(merged);

                                    var doneFaulted = System.Threading.Tasks.Task.FromException(new IOException("old done fault"));
                                    var nextPending = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                    var replaced = InputStream.CombineRetiringDrain(doneFaulted, nextPending.Task);
                                    nextPending.SetResult();
                                    Check(stillPendingAfterFirst && completedAfterSecond &&
                                          ReferenceEquals(retainExisting, drain2.Task) &&
                                          ReferenceEquals(replaced, nextPending.Task),
                                          "InputStream.CombineRetiringDrain merges concurrent retiring drains without dropping older pending tasks");

                                    // 2) ObserveAndDisposeCts defers CTS disposal until in-flight task finishes and observes faults.
                                    var ioTcs = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                    var deferredCts = new CancellationTokenSource();
                                    InputStream.ObserveAndDisposeCts(ioTcs.Task, deferredCts);
                                    bool liveWhilePending = !IsCtsDisposed(deferredCts);
                                    ioTcs.SetException(new IOException("in-flight async fault"));
                                    bool disposedAfterComplete = SpinWait.SpinUntil(() => IsCtsDisposed(deferredCts), 1500);
                                    var immediateCts = new CancellationTokenSource();
                                    InputStream.ObserveAndDisposeCts(System.Threading.Tasks.Task.FromException(new IOException("done fault")), immediateCts);
                                    bool disposedImmediately = IsCtsDisposed(immediateCts);
                                    Check(liveWhilePending && disposedAfterComplete && disposedImmediately,
                                          "InputStream.ObserveAndDisposeCts defers CTS disposal until task completion and observes faulted tasks");

                                    // 3) Real concurrent Read() + Dispose() stress across async OVERLAPPED FileStream (named pipe, no hardware required).
                                    bool concurrentOk = true;
                                    string concurrentErr = "";
                                    for (int iter = 0; iter < 12 && concurrentOk; iter++)
                                    {
                                        string pipeName = "DualFusion-IS-Test-" + Guid.NewGuid().ToString("N");
                                        using var server = new System.IO.Pipes.NamedPipeServerStream(
                                            pipeName,
                                            System.IO.Pipes.PipeDirection.InOut,
                                            1,
                                            System.IO.Pipes.PipeTransmissionMode.Byte,
                                            System.IO.Pipes.PipeOptions.Asynchronous);
                                        var waitConn = server.WaitForConnectionAsync();
                                        var clientFs = new FileStream(@"\\.\pipe\" + pipeName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                                        if (!waitConn.Wait(1000)) { clientFs.Dispose(); concurrentOk = false; concurrentErr = "pipe connect timeout"; break; }
                                        var stream = new InputStream(clientFs);
                                        using var readEntered = new ManualResetEventSlim(false);
                                        Exception? readEx = null;
                                        var reader = new Thread(() =>
                                        {
                                            var buf = new byte[64];
                                            readEntered.Set();
                                            try { stream.Read(buf, wait: iter % 3 == 0 ? 25 : 1500); }
                                            catch (Exception ex) { readEx = ex; }
                                        }) { IsBackground = true };
                                        reader.Start();
                                        readEntered.Wait(1000);
                                        if (iter % 4 != 0) Thread.Sleep(iter % 4);
                                        var disposeSw = Stopwatch.StartNew();
                                        stream.Dispose();
                                        disposeSw.Stop();
                                        bool readerExited = reader.Join(1500);
                                        if (disposeSw.ElapsedMilliseconds >= 500 || !readerExited)
                                        {
                                            concurrentOk = false;
                                            concurrentErr = $"iter={iter} disposeMs={disposeSw.ElapsedMilliseconds} joined={readerExited}";
                                        }
                                        else if (readEx is ObjectDisposedException ode &&
                                                 (ode.ObjectName?.Contains("CancellationTokenSource", StringComparison.OrdinalIgnoreCase) == true))
                                        {
                                            concurrentOk = false;
                                            concurrentErr = $"iter={iter} CTS ObjectDisposedException race: {ode}";
                                        }
                                        else if (readEx != null && readEx is not (ObjectDisposedException or TimeoutException or IOException or OperationCanceledException))
                                        {
                                            concurrentOk = false;
                                            concurrentErr = $"iter={iter} unexpected ex: {readEx.GetType().Name}: {readEx.Message}";
                                        }
                                    }
                                    GC.Collect();
                                    GC.WaitForPendingFinalizers();
                                    GC.Collect();
                                    Check(concurrentOk && Volatile.Read(ref unobservedCount) == 0,
                                          $"InputStream concurrent Read() + Dispose() stays deadlock-free with zero CTS races or UnobservedTaskException ({concurrentErr}, unobserved={Volatile.Read(ref unobservedCount)})");

                                    // 4) Two concurrent Read() callers + Dispose(): second reader rejects with TimeoutException immediately while first reader unwinds cleanly.
                                    {
                                        string pipeName = "DualFusion-IS-2R-" + Guid.NewGuid().ToString("N");
                                        using var server = new System.IO.Pipes.NamedPipeServerStream(
                                            pipeName,
                                            System.IO.Pipes.PipeDirection.InOut,
                                            1,
                                            System.IO.Pipes.PipeTransmissionMode.Byte,
                                            System.IO.Pipes.PipeOptions.Asynchronous);
                                        var waitConn = server.WaitForConnectionAsync();
                                        var clientFs = new FileStream(@"\\.\pipe\" + pipeName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                                        Check(waitConn.Wait(1000), "InputStream two-reader pipe connected");
                                        var stream = new InputStream(clientFs);
                                        using var r1Entered = new ManualResetEventSlim(false);
                                        Exception? r1Ex = null;
                                        var r1 = new Thread(() =>
                                        {
                                            var buf = new byte[64];
                                            r1Entered.Set();
                                            try { stream.Read(buf, wait: 1500); }
                                            catch (Exception ex) { r1Ex = ex; }
                                        }) { IsBackground = true };
                                        r1.Start();
                                        r1Entered.Wait(1000);
                                        Thread.Sleep(20);
                                        bool secondRejected = false;
                                        var r2Sw = Stopwatch.StartNew();
                                        try { stream.Read(new byte[64], wait: 500); }
                                        catch (TimeoutException) { secondRejected = true; }
                                        r2Sw.Stop();
                                        var dSw = Stopwatch.StartNew();
                                        stream.Dispose();
                                        dSw.Stop();
                                        bool r1Joined = r1.Join(1500);
                                        GC.Collect();
                                        GC.WaitForPendingFinalizers();
                                        GC.Collect();
                                        Check(secondRejected && r2Sw.ElapsedMilliseconds < 200 && dSw.ElapsedMilliseconds < 500 && r1Joined &&
                                              r1Ex is ObjectDisposedException or TimeoutException or IOException or OperationCanceledException &&
                                              Volatile.Read(ref unobservedCount) == 0,
                                              $"InputStream enforces single active reader without CTS leak or Dispose deadlock (rejected={secondRejected}, r2Ms={r2Sw.ElapsedMilliseconds}, disposeMs={dSw.ElapsedMilliseconds}, joined={r1Joined}, unobserved={Volatile.Read(ref unobservedCount)})");
                                    }
                                }
                                finally
                                {
                                    System.Threading.Tasks.TaskScheduler.UnobservedTaskException -= onUnobserved;
                                }
                            }
                        }
                    }
                }
            }
            // Source Generator JSON round-trip, backward compatibility, unescaped CJK, and DebugReport DTO contract tests
            {
                static bool HasExactKeys(System.Text.Json.JsonElement obj, params string[] expected)
                {
                    var actual = new List<string>();
                    foreach (var prop in obj.EnumerateObject()) actual.Add(prop.Name);
                    return actual.SequenceEqual(expected);
                }

                // 1) Legacy profiles.json with "Xbox": true, missing newer fields, and CJK names/paths
                string tmpProfiles = Path.Combine(Path.GetTempPath(), $"dualfusion-sg-profiles-{Guid.NewGuid():N}.json");
                try
                {
                    const string legacyProfilesJson = """
                    {
                      "KeepRunning": true,
                      "Auto": true,
                      "Profiles": [
                        { "Exe": "", "Mode": 0, "Name": "全局默认" },
                        { "Exe": "D:\\游戏\\黑神话\\b1.exe", "Xbox": true, "Name": "黑神话：悟空", "Left": 12 }
                      ]
                    }
                    """;
                    File.WriteAllText(tmpProfiles, legacyProfilesJson);
                    var loadedLegacy = Settings.Load(tmpProfiles);
                    Check(loadedLegacy.KeepRunning && loadedLegacy.Auto &&
                          loadedLegacy.Profiles.Count == 2 &&
                          loadedLegacy.Profiles[0].Mode == OutputMode.Direct &&
                          loadedLegacy.Profiles[1].Mode == OutputMode.XInput &&
                          loadedLegacy.Profiles[1].BluetoothMode == null &&
                          loadedLegacy.Profiles[1].Name == "黑神话：悟空" &&
                          loadedLegacy.Profiles[1].Left == 12 &&
                          loadedLegacy.Profiles[1].LeftOuter == 100 &&
                          loadedLegacy.Profiles[1].Chords.Count == 0,
                          "SourceGen Settings.Load migrates legacy profiles.json with Xbox:true, missing fields, and CJK names");

                    // Legacy "Xbox": false also migrates to Direct
                    var legacyXboxFalse = System.Text.Json.JsonSerializer.Deserialize("{\"Xbox\":false}", CoreJsonContext.Default.Profile)!;
                    Check(legacyXboxFalse.Mode == OutputMode.Direct, "SourceGen Profile migrates legacy Xbox:false to Direct");

                    // Save with ProfilesJsonContext.Relaxed: indented, unescaped CJK, no "Xbox", no null "BluetoothMode", no read-only properties, numeric enums
                    loadedLegacy.Save(tmpProfiles);
                    string savedJson = File.ReadAllText(tmpProfiles);
                    Check(savedJson.Contains("\n  \"Profiles\":", StringComparison.Ordinal) &&
                          savedJson.Contains("\"黑神话：悟空\"", StringComparison.Ordinal) &&
                          !savedJson.Contains("\\u9ED1", StringComparison.OrdinalIgnoreCase) &&
                          !savedJson.Contains("\"Xbox\"", StringComparison.Ordinal) &&
                          !savedJson.Contains("\"BluetoothMode\"", StringComparison.Ordinal) &&
                          !savedJson.Contains("\"Virtual\"", StringComparison.Ordinal) &&
                          !savedJson.Contains("\"ModeName\"", StringComparison.Ordinal) &&
                          !savedJson.Contains("\"DefaultTitle\"", StringComparison.Ordinal) &&
                          !savedJson.Contains("\"HasAnyKeyboardControl\"", StringComparison.Ordinal) &&
                          savedJson.Contains("\"Mode\": 1", StringComparison.Ordinal),
                          "SourceGen Settings.Save writes indented unescaped CJK JSON, omits LegacyXbox/null BluetoothMode/read-only properties, and preserves numeric enums");

                    // Non-null BluetoothMode, Chords list, and TriggerEffects round-trip cleanly
                    var richProfile = loadedLegacy.Profiles[1].Copy() with
                    {
                        BluetoothMode = OutputMode.DS5,
                        Chords = [new ChordBinding(10, 11, 17, KeyboardOutput.Pack(0x7B, ctrl: true))],
                        TriggerEffects = new TriggerPair(true, new TriggerSetting(TriggerStyle.Weapon, 20, 80), new TriggerSetting(TriggerStyle.Bow, 10, 70))
                    };
                    loadedLegacy.Profiles[1] = richProfile;
                    loadedLegacy.Save(tmpProfiles);
                    string richJson = File.ReadAllText(tmpProfiles);
                    var reloadedRich = Settings.Load(tmpProfiles);
                    Check(richJson.Contains("\"BluetoothMode\": 3", StringComparison.Ordinal) &&
                          !richJson.Contains("\"Valid\"", StringComparison.Ordinal) &&
                          reloadedRich.Profiles[1].ContentEquals(richProfile) &&
                          reloadedRich.Profiles[1].BluetoothMode == OutputMode.DS5 &&
                          reloadedRich.Profiles[1].Chords.SequenceEqual(richProfile.Chords) &&
                          reloadedRich.Profiles[1].TriggerEffects == richProfile.TriggerEffects,
                          "SourceGen Settings round-trip preserves non-null BluetoothMode, Chords, and TriggerEffects while omitting read-only Valid");
                }
                finally
                {
                    try { File.Delete(tmpProfiles); } catch { }
                    try { File.Delete(tmpProfiles + ".bak"); } catch { }
                }

                // 2) GeneralOptions legacy partial JSON, 4-slot bindings migration, and full compact round-trip
                {
                    var emptyGeneral = GeneralOptions.Parse("{}");
                    Check(!emptyGeneral.Silent && emptyGeneral.HudEnabled &&
                          emptyGeneral.TrayScroll && emptyGeneral.LaunchAnimation &&
                          emptyGeneral.Language == AppLanguage.System &&
                          emptyGeneral.RadialTrigger == RadialTrigger.MuteHold &&
                          emptyGeneral.HudPosition == OverlayPosition.BottomCenter &&
                          emptyGeneral.RadialPosition == OverlayPosition.Center &&
                          emptyGeneral.BtAntiSniff &&
                          emptyGeneral.OnboardingVersion == 0 &&
                          emptyGeneral.HeadphoneSafeCap == null &&
                          emptyGeneral.EffectiveHeadphoneSafeCap == !StoreEnv.IsStoreBuild &&
                          emptyGeneral.Bindings.Length == Shortcut.Count &&
                          emptyGeneral.Bindings[0] == new Shortcut(3, 123),
                          "SourceGen GeneralOptions.Parse({}) preserves all non-default property initializers");
                    var optInGen = GeneralOptions.Parse("{\"HeadphoneSafeCap\":true}");
                    var optOutGen = GeneralOptions.Parse("{\"HeadphoneSafeCap\":false}");
                    string defaultGenJson = System.Text.Json.JsonSerializer.Serialize(emptyGeneral, AppJsonContext.Default.GeneralOptions);
                    Check(optInGen.EffectiveHeadphoneSafeCap && !optOutGen.EffectiveHeadphoneSafeCap &&
                          !defaultGenJson.Contains("HeadphoneSafeCap", StringComparison.Ordinal),
                          "SourceGen GeneralOptions.HeadphoneSafeCap omits null default and round-trips explicit opt-in/opt-out");

                    bool nullBindingsRejected = false;
                    try { GeneralOptions.Parse("{\"Bindings\":null}"); }
                    catch (InvalidDataException) { nullBindingsRejected = true; }
                    Check(nullBindingsRejected, "SourceGen GeneralOptions.Parse rejects explicit null Bindings");

                    var oldGeneral = GeneralOptions.Parse("{\"Silent\":true,\"HudEnabled\":false}");
                    Check(oldGeneral.Silent && !oldGeneral.HudEnabled &&
                          oldGeneral.TrayScroll && oldGeneral.LaunchAnimation &&
                          oldGeneral.Language == AppLanguage.System &&
                          oldGeneral.RadialTrigger == RadialTrigger.MuteHold &&
                          oldGeneral.HudPosition == OverlayPosition.BottomCenter &&
                          oldGeneral.RadialPosition == OverlayPosition.Center &&
                          oldGeneral.BtAntiSniff &&
                          oldGeneral.OnboardingVersion == 0 &&
                          oldGeneral.Bindings.Length == Shortcut.Count &&
                          oldGeneral.Bindings[0] == new Shortcut(3, 123),
                          "SourceGen GeneralOptions.Parse fills all missing fields from legacy JSON with exact defaults");

                    var old4Slot = GeneralOptions.Parse("{\"Bindings\":[{\"Modifiers\":3,\"Key\":123},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0},{\"Modifiers\":0,\"Key\":0}]}");
                    Check(old4Slot.Bindings.Length == 5 && old4Slot.Bindings[4] == default,
                          "SourceGen GeneralOptions.Parse migrates legacy 4-slot Bindings array to 5 slots");

                    var customGeneral = new GeneralOptions
                    {
                        Silent = true,
                        HudEnabled = false,
                        TrayScroll = false,
                        LaunchAnimation = false,
                        Language = AppLanguage.ZhCn,
                        RadialTrigger = RadialTrigger.L1R1Options,
                        HudPosition = OverlayPosition.TopLeft,
                        RadialPosition = OverlayPosition.BottomRight,
                        OnboardingVersion = GeneralOptions.CurrentOnboardingVersion,
                        Bindings = [new(3, 123), new(6, 65), default, default, new(5, 112)]
                    };
                    string genJson = System.Text.Json.JsonSerializer.Serialize(customGeneral, AppJsonContext.Default.GeneralOptions);
                    var genRt = GeneralOptions.Parse(genJson);
                    Check(!genJson.Contains('\n') && genJson.Contains("\"Language\":1", StringComparison.Ordinal) &&
                          genRt.Silent == customGeneral.Silent &&
                          genRt.HudEnabled == customGeneral.HudEnabled &&
                          genRt.TrayScroll == customGeneral.TrayScroll &&
                          genRt.LaunchAnimation == customGeneral.LaunchAnimation &&
                          genRt.Language == customGeneral.Language &&
                          genRt.RadialTrigger == customGeneral.RadialTrigger &&
                          genRt.HudPosition == customGeneral.HudPosition &&
                          genRt.RadialPosition == customGeneral.RadialPosition &&
                          genRt.OnboardingVersion == customGeneral.OnboardingVersion &&
                          genRt.Bindings.SequenceEqual(customGeneral.Bindings),
                          "SourceGen GeneralOptions compact round-trip preserves all fields, numeric enums, and Shortcut[]");
                }

                // 3) Appearance & UpdateOptions legacy partial JSON and full round-trip
                {
                    var oldTheme = Appearance.Parse("{\"Layout\":1,\"PointerLight\":true,\"Glass\":1,\"Picture\":\"D:\\\\背景.png\"}");
                    Check(oldTheme.Glass == GlassLevel.High && oldTheme.Layout == PanelLayout.Standard &&
                          !oldTheme.PointerLight && oldTheme.FollowSystem && oldTheme.Picture == @"D:\背景.png",
                          "SourceGen Appearance.Parse preserves legacy compatibility and defaults");
                    string themeJson = System.Text.Json.JsonSerializer.Serialize(oldTheme, AppJsonContext.Default.Appearance);
                    var themeRt = Appearance.Parse(themeJson);
                    Check(!themeJson.Contains('\n') && themeRt.Glass == GlassLevel.High && themeRt.Picture == @"D:\背景.png" && themeRt.Custom == 0x2882ed,
                          "SourceGen Appearance compact round-trip preserves all fields");

                    var emptyUpdates = UpdateOptions.Parse("{}");
                    var partialUpdates = UpdateOptions.Parse("{\"Automatic\":true}");
                    Check(emptyUpdates.Startup && !emptyUpdates.Automatic && !emptyUpdates.Preview &&
                          emptyUpdates.Mirror == MirrorMode.Default && emptyUpdates.CustomMirror == "" &&
                          partialUpdates.Startup && partialUpdates.Automatic && partialUpdates.Mirror == MirrorMode.Default,
                          "SourceGen UpdateOptions.Parse preserves positional record default parameters for legacy/partial JSON");
                    var customUpdates = new UpdateOptions(Startup: false, Automatic: true, Preview: true, Mirror: MirrorMode.Custom, CustomMirror: "https://my.proxy.dev/");
                    string updJson = System.Text.Json.JsonSerializer.Serialize(customUpdates, AppJsonContext.Default.UpdateOptions);
                    Check(!updJson.Contains('\n') && UpdateOptions.Parse(updJson) == customUpdates,
                          "SourceGen UpdateOptions compact round-trip preserves all fields");
                }

                // 4) TriggerPair, TriggerSetting, ChordBinding partial JSON & HideChange stream round-trip
                {
                    var partialPair = TriggerPair.Parse("{\"Enabled\":true,\"Left\":{\"Style\":1},\"Right\":{\"Style\":2}}");
                    Check(partialPair.Enabled && !partialPair.Synchronized &&
                          partialPair.Left == new TriggerSetting(TriggerStyle.Constant, 20, 35, 15) &&
                          partialPair.Right == new TriggerSetting(TriggerStyle.Progressive, 20, 35, 15),
                          "SourceGen TriggerPair/TriggerSetting partial JSON preserves positional defaults and omitted Synchronized=false");

                    var partialChordProf = Profile.FromSingleJson("{\"Chords\":[{\"KeyA\":10,\"KeyB\":11}]}");
                    Check(partialChordProf.Chords.Count == 1 && partialChordProf.Chords[0] == new ChordBinding(10, 11, 0, 0),
                          "SourceGen ChordBinding partial JSON preserves positional default TargetGamepad=0 and TargetKey=0");

                    var tp = new TriggerPair(true, new TriggerSetting(TriggerStyle.Weapon, 30, 85, 20), new TriggerSetting(TriggerStyle.Weapon, 30, 85, 20)) { Synchronized = true };
                    string tpJson = System.Text.Json.JsonSerializer.Serialize(tp, CoreJsonContext.Default.TriggerPair);
                    var tpRt = TriggerPair.Parse(tpJson);
                    Check(!tpJson.Contains('\n') && tpJson.Contains("\"Style\":4", StringComparison.Ordinal) &&
                          tpJson.Contains("\"Valid\":true", StringComparison.Ordinal) && tpRt == tp,
                          "SourceGen TriggerPair compact round-trip preserves Synchronized, styles, and default Valid serialization");

                    var hc = new HideChange(@"HID\VID_054C&PID_0CE6\7&1234", @"C:\Program Files\DualFusion\DualFusion.exe", true, false, 4242);
                    using var hcStream = new MemoryStream();
                    System.Text.Json.JsonSerializer.Serialize(hcStream, hc, CoreJsonContext.Default.HideChange);
                    string hcJson = System.Text.Encoding.UTF8.GetString(hcStream.ToArray());
                    var hcRt = System.Text.Json.JsonSerializer.Deserialize(hcJson, CoreJsonContext.Default.HideChange);
                    using var hcDoc = System.Text.Json.JsonDocument.Parse(hcJson);
                    Check(hcRt == hc && HasExactKeys(hcDoc.RootElement, "Device", "Image", "AddApp", "Activate", "Owner"),
                          "SourceGen HideChange stream round-trip preserves exact JSON keys and values");
                }

                // 5) DebugReport DTO serialization: exact key names/order, string enums, read-only properties, unescaped CJK, and JSONL single-line format
                {
                    var dbgProfile = new Profile { Mode = OutputMode.XInput, BluetoothMode = OutputMode.DS5, Name = "中文测试方案" };
                    var dbgSettings = new DebugSettingsSnapshot(
                        Auto: true,
                        KeepRunning: false,
                        General: new GeneralOptions { Language = AppLanguage.ZhCn, RadialTrigger = RadialTrigger.MuteHold },
                        StartAtLogin: true,
                        Updates: new UpdateOptions(Mirror: MirrorMode.Default),
                        AlwaysAdmin: null,
                        Manage: true,
                        Triggers: new TriggerPair(true, new TriggerSetting(TriggerStyle.Weapon, 20, 75), new TriggerSetting(TriggerStyle.Bow, 10, 60)),
                        Theme: new DebugThemeSnapshot("微软雅黑", 1, 0x2882ed, true, 32, 25, false, true, 42, false),
                        Profiles: [new DebugProfileSnapshot(0, dbgProfile with { Exe = "", Name = "" })],
                        Sources: ["□ 方块", "× 叉"],
                        Targets: ["不输出", "A"],
                        Keyboard: new Dictionary<int, string> { [0] = "不输出", [32] = "Space" });
                    string settingsJson = System.Text.Json.JsonSerializer.Serialize(dbgSettings, DebugJsonContext.Relaxed.DebugSettingsSnapshot);
                    using var settingsDoc = System.Text.Json.JsonDocument.Parse(settingsJson);
                    var sRoot = settingsDoc.RootElement;
                    var p0 = sRoot.GetProperty("Profiles")[0];
                    var p0Opts = p0.GetProperty("Options");
                    Check(HasExactKeys(sRoot, "Auto", "KeepRunning", "General", "StartAtLogin", "Updates", "AlwaysAdmin", "Manage", "Triggers", "Theme", "Profiles", "Sources", "Targets", "Keyboard") &&
                          HasExactKeys(sRoot.GetProperty("Theme"), "Font", "Palette", "Custom", "FollowSystem", "Transparency", "Frost", "PointerLight", "AutoDim", "Dim", "HasPicture") &&
                          HasExactKeys(p0, "Index", "Options") &&
                          p0Opts.GetProperty("Mode").GetString() == "XInput" &&
                          p0Opts.GetProperty("BluetoothMode").GetString() == "DS5" &&
                          p0Opts.TryGetProperty("Virtual", out _) &&
                          p0Opts.TryGetProperty("ModeName", out _) &&
                          sRoot.GetProperty("General").GetProperty("Language").GetString() == "ZhCn" &&
                          sRoot.GetProperty("Triggers").GetProperty("Left").GetProperty("Style").GetString() == "Weapon" &&
                          settingsJson.Contains("\"微软雅黑\"", StringComparison.Ordinal) &&
                          settingsJson.Contains("\"不输出\"", StringComparison.Ordinal) &&
                          !settingsJson.Contains("\\u5FAE", StringComparison.OrdinalIgnoreCase),
                          "SourceGen DebugSettingsSnapshot preserves exact keys, read-only properties, string enums, and unescaped CJK");

                    var dbgSys = new DebugSystemInfo("0.4.2", "Windows 11", System.Runtime.InteropServices.Architecture.X64, System.Runtime.InteropServices.Architecture.X64,
                        ".NET 10", "zh-CN", "zh-CN", 16, 1000, 200, 300, 400, 50, 4500, false, true,
                        ThreadCount: 18, GcGen0: 120, GcGen1: 12, GcGen2: 2, TotalProcessorTimeMs: 3450, ForegroundTrackedHandles: 1);
                    string sysJson = System.Text.Json.JsonSerializer.Serialize(dbgSys, DebugJsonContext.Relaxed.DebugSystemInfo);
                    using var sysDoc = System.Text.Json.JsonDocument.Parse(sysJson);
                    Check(HasExactKeys(sysDoc.RootElement, "Version", "Windows", "OS", "Process", "Runtime", "Language", "Culture", "LogicalProcessors",
                              "MemoryAvailableToGC", "ManagedBytes", "WorkingSet64", "PrivateMemorySize64", "HandleCount", "UptimeSeconds", "Elevated", "GuideButton",
                              "ThreadCount", "GcGen0", "GcGen1", "GcGen2", "TotalProcessorTimeMs", "ForegroundTrackedHandles") &&
                          sysDoc.RootElement.GetProperty("OS").GetString() == "X64" &&
                          sysDoc.RootElement.GetProperty("ThreadCount").GetInt32() == 18 &&
                          sysDoc.RootElement.GetProperty("ForegroundTrackedHandles").GetInt32() == 1,
                          "SourceGen DebugSystemInfo preserves exact keys, long-run health fields, and string Architecture enum");

                    var dbgComp = new[] { new DebugComponentState("HidHide", "独占接管", "就绪") };
                    string compJson = System.Text.Json.JsonSerializer.Serialize(dbgComp, DebugJsonContext.Relaxed.DebugComponentStateArray);
                    using var compDoc = System.Text.Json.JsonDocument.Parse(compJson);
                    Check(HasExactKeys(compDoc.RootElement[0], "Name", "Feature", "State") && compJson.Contains("\"独占接管\"", StringComparison.Ordinal),
                          "SourceGen DebugComponentState[] preserves exact keys and unescaped CJK");

                    var dbgDev = new DebugDevicesInfo(
                        [new DebugSonyInterface("054C", "0CE6", 64, 48, true, true, "C1")],
                        1, "4ch",
                        [new AudioEndpointDiagnostic("Render", "Active", "DualSense", "DualSense (Physical)", true, 4, "0x33", true, 80, false, "C1")],
                        []);
                    string devJson = System.Text.Json.JsonSerializer.Serialize(dbgDev, DebugJsonContext.Relaxed.DebugDevicesInfo);
                    using var devDoc = System.Text.Json.JsonDocument.Parse(devJson);
                    Check(HasExactKeys(devDoc.RootElement, "SonyInterfaces", "XInputSlotsUsed", "ControllerAudio", "AudioEndpoints", "Errors") &&
                          HasExactKeys(devDoc.RootElement.GetProperty("SonyInterfaces")[0], "Vendor", "Product", "InputBytes", "OutputBytes", "PhysicalBusDetected", "HidHideAttached", "ContainerAlias") &&
                          HasExactKeys(devDoc.RootElement.GetProperty("AudioEndpoints")[0], "Flow", "State", "Model", "Name", "IsPhysical", "Channels", "ChannelMask", "Quadraphonic", "VolumePercent", "Muted", "ContainerAlias"),
                          "SourceGen DebugDevicesInfo & AudioEndpointDiagnostic preserve exact keys");

                    var dbgStatus = new DebugStatusSnapshot(
                        "DualSense", "蓝牙", 500, true, 90, false, false, true, true, false,
                        OutputMode.DS5, OutputMode.XInput, null, "DS5", 0, 0,
                        false, false, false, BtAudioRoute.Headphone, true, "Intel BT",
                        true, 12, 1, "None",
                        "Registered", "250Hz",
                        new DebugBtSnapshot(true, "Opus 1.5", true, true, true, false, 10, 20, 30, 12, 0, 0, 0, 0, ""),
                        false, true, false, false, "Dark", 1.25, "正常", "");
                    string statusJson = System.Text.Json.JsonSerializer.Serialize(dbgStatus, DebugJsonContext.Relaxed.DebugStatusSnapshot);
                    using var statusDoc = System.Text.Json.JsonDocument.Parse(statusJson);
                    var stRoot = statusDoc.RootElement;
                    Check(HasExactKeys(stRoot, "Model", "Connection", "Rate", "FullReport", "Battery", "Charging", "Paused", "Manage", "Managed", "Released",
                              "Requested", "UsbMode", "BluetoothMode", "Actual", "ActiveIndex", "EditingIndex", "XboxOneGipActive", "XboxOneGipFallback",
                              "UsbAudioBridgeActive", "BtAudioRoute", "AllowBtMic", "BtRadio",
                              "BtAntiSniffEnabled", "BtKeepAliveSent", "BtEnhancedRetries", "BtPollingIssue",
                              "UsbipFilter", "Overclock", "BtDebug",
                              "GameBar", "Auto", "KeepRunning", "AlwaysAdmin", "Theme", "Scale", "Note", "Warning") &&
                          HasExactKeys(stRoot.GetProperty("BtDebug"), "IsOpusAvailable", "OpusVersion", "AsyncWritePoolActive", "VoiceCoilActive",
                              "AudioStreaming", "MicDuplexActive", "Packets31", "Packets32", "Packets39", "RingLevelMs",
                              "AudioUnderruns", "AudioTrims", "WriteDrops", "WriteErrors", "LastWriteError") &&
                          stRoot.GetProperty("Requested").GetString() == "DS5" &&
                          stRoot.GetProperty("UsbMode").GetString() == "XInput" &&
                          stRoot.GetProperty("BluetoothMode").ValueKind == System.Text.Json.JsonValueKind.Null &&
                          stRoot.GetProperty("BtAudioRoute").GetString() == "Headphone" &&
                          stRoot.GetProperty("BtAntiSniffEnabled").GetBoolean() &&
                          stRoot.GetProperty("BtKeepAliveSent").GetInt64() == 12 &&
                          stRoot.GetProperty("BtEnhancedRetries").GetInt64() == 1 &&
                          stRoot.GetProperty("BtPollingIssue").GetString() == "None" &&
                          statusJson.Contains("\"蓝牙\"", StringComparison.Ordinal),
                          "SourceGen DebugStatusSnapshot preserves all 37 keys, BtDebug 15 keys, explicit null BluetoothMode, string enums, and unescaped CJK");

                    var dbgManifest = new DebugManifest(1, "0.4.2", DateTimeOffset.UtcNow, false, new Dictionary<string, string> { ["helper.log"] = "included" }, 3, 0);
                    string manJson = System.Text.Json.JsonSerializer.Serialize(dbgManifest, DebugJsonContext.Relaxed.DebugManifest);
                    using var manDoc = System.Text.Json.JsonDocument.Parse(manJson);
                    Check(HasExactKeys(manDoc.RootElement, "Format", "Version", "Created", "OriginalLogs", "Logs", "OperationCount", "Discarded"),
                          "SourceGen DebugManifest preserves exact keys");

                    var opRow = new DebugOperationRow(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, OutputMode.XInput, "× 叉 按下", "A 按下");
                    string opLine = System.Text.Json.JsonSerializer.Serialize(opRow, DebugLineJsonContext.Relaxed.DebugOperationRow);
                    using var opDoc = System.Text.Json.JsonDocument.Parse(opLine);
                    Check(!opLine.Contains('\n') && !opLine.Contains('\r') &&
                          HasExactKeys(opDoc.RootElement, "At", "Received", "Submitted", "Mode", "Raw", "Mapped") &&
                          opDoc.RootElement.GetProperty("Mode").GetString() == "XInput" &&
                          opLine.Contains("\"× 叉 按下\"", StringComparison.Ordinal) &&
                          !opLine.Contains("\\u53C9", StringComparison.OrdinalIgnoreCase),
                          "SourceGen DebugOperationRow writes single-line JSONL with exact key order, string enum, and unescaped CJK");
                }

                // Two-tier idle memory reclaim policy, exponential backoff controller, --reclaim-headless argument & peer security verification, and 3-event handshake
                {
                    var idleBase = new IdleReclaimInput(
                        Testing: false, Quitting: false, ReclaimInProgress: false, TakeoverReserved: false,
                        AnyWindowVisible: false, WindowPinned: false, Busy: false, HardwareOpBusy: false,
                        ConfigDirty: false, DraftDirty: false, AppearanceSavePending: false,
                        ModeCandidateActive: false, PermissionPending: false,
                        Updating: false, UpdateInstalling: false, PendingAutoUpdate: false, LoggingActive: false,
                        HasTray: true, NeedsOnboarding: false, IsPackagedOrStore: false,
                        Connected: false, Paused: false, Released: false, LiveMode: OutputMode.Direct,
                        VirtualOutputActive: false, HidHideActive: false, UsbAudioBridgeActive: false,
                        BtAudioActive: false, KeyboardSessionActive: false, RadialActiveOrOpening: false,
                        HasDanglingInputs: false, GyroCalibrating: false, ImpulseOrLoadTestActive: false,
                        GuideOpening: false, HasGameBoundProfileActive: false);

                    Check(IdleReclaimPolicy.CanReclaimToHeadless(in idleBase) &&
                          IdleReclaimPolicy.CanTrimInProcess(in idleBase) &&
                          IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Connected = true, Released = true, LiveMode = OutputMode.Direct }) &&
                          IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Connected = true, Paused = true, Released = false }),
                          "IdleReclaimPolicy permits headless reclaim when idle disconnected, Direct released, or Paused");

                    bool blockedHardware =
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { VirtualOutputActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { HidHideActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { UsbAudioBridgeActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { BtAudioActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { KeyboardSessionActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { LiveMode = OutputMode.XInput }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { LiveMode = OutputMode.DS5 }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { LiveMode = OutputMode.DS4 }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { LiveMode = OutputMode.DSE }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Connected = true, Paused = false, Released = false }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Connected = true, Released = true, HasGameBoundProfileActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { HasDanglingInputs = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { GyroCalibrating = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { ImpulseOrLoadTestActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { GuideOpening = true });
                    Check(blockedHardware &&
                          IdleReclaimPolicy.CanTrimInProcess(idleBase with { VirtualOutputActive = true, HidHideActive = true }),
                          "IdleReclaimPolicy strictly blocks headless reclaim during active virtual/HidHide/audio/keyboard/game sessions while still permitting Tier 2 in-process trim");

                    bool blockedUiAndEnv =
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { AnyWindowVisible = true }) &&
                        !IdleReclaimPolicy.CanTrimInProcess(idleBase with { AnyWindowVisible = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { WindowPinned = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Busy = true }) &&
                        !IdleReclaimPolicy.CanTrimInProcess(idleBase with { Busy = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { HardwareOpBusy = true }) &&
                        !IdleReclaimPolicy.CanTrimInProcess(idleBase with { HardwareOpBusy = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { ConfigDirty = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { DraftDirty = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { AppearanceSavePending = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { ModeCandidateActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { RadialActiveOrOpening = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { LoggingActive = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { PermissionPending = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Updating = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { UpdateInstalling = true }) &&
                        !IdleReclaimPolicy.CanTrimInProcess(idleBase with { UpdateInstalling = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { PendingAutoUpdate = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { HasTray = false }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { NeedsOnboarding = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { IsPackagedOrStore = true }) &&
                        IdleReclaimPolicy.CanTrimInProcess(idleBase with { IsPackagedOrStore = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Testing = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { Quitting = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { ReclaimInProgress = true }) &&
                        !IdleReclaimPolicy.CanReclaimToHeadless(idleBase with { TakeoverReserved = true });
                    Check(blockedUiAndEnv,
                          "IdleReclaimPolicy strictly guards dirty drafts, Busy, visible UI, updates, missing tray, onboarding, Testing, and Store MSIX");

                    var ctrl = new IdleReclaimController(trimDelayMs: 15_000, reclaimDelayMs: 45_000);
                    var a0 = ctrl.Evaluate(1_000, in idleBase);
                    var a14 = ctrl.Evaluate(15_999, in idleBase);
                    var a15 = ctrl.Evaluate(16_000, in idleBase);
                    var a20 = ctrl.Evaluate(21_000, in idleBase);
                    var a44 = ctrl.Evaluate(45_999, in idleBase);
                    var a45 = ctrl.Evaluate(46_000, in idleBase);
                    Check(a0 == IdleReclaimAction.None && a14 == IdleReclaimAction.None &&
                          a15 == IdleReclaimAction.TrimInProcess && a20 == IdleReclaimAction.None &&
                          a44 == IdleReclaimAction.None && a45 == IdleReclaimAction.ReclaimToHeadless,
                          "IdleReclaimController fires Tier 2 trim once at 15s and Tier 1 headless reclaim at 45s");

                    var gameCtrl = new IdleReclaimController(trimDelayMs: 15_000, reclaimDelayMs: 45_000);
                    var gaming = idleBase with { Connected = true, VirtualOutputActive = true, HidHideActive = true, LiveMode = OutputMode.XInput };
                    gameCtrl.Evaluate(1_000, in gaming);
                    var gTrim = gameCtrl.Evaluate(16_000, in gaming);
                    var gNoReclaim = gameCtrl.Evaluate(120_000, in gaming);
                    var gJustDisconnected = gameCtrl.Evaluate(121_000, in idleBase);
                    var gCableSwap = gameCtrl.Evaluate(150_000, in idleBase);
                    var gAfterFresh45s = gameCtrl.Evaluate(166_000, in idleBase);
                    Check(gTrim == IdleReclaimAction.TrimInProcess && gNoReclaim == IdleReclaimAction.None &&
                          gJustDisconnected == IdleReclaimAction.None && gCableSwap == IdleReclaimAction.None &&
                          gAfterFresh45s == IdleReclaimAction.ReclaimToHeadless,
                          "IdleReclaimController requires a fresh continuous 45s idle window after virtual gaming ends");

                    var bk = new IdleReclaimController(trimDelayMs: 15_000, reclaimDelayMs: 45_000);
                    bk.RecordReclaimAborted();
                    long b1 = bk.RecordReclaimFailure(100_000);
                    var blockedDuringBackoff = bk.Evaluate(150_000, in idleBase);
                    long b2 = bk.RecordReclaimFailure(200_000);
                    long b3 = bk.RecordReclaimFailure(600_000);
                    long b4 = bk.RecordReclaimFailure(2_000_000);
                    long b5 = bk.RecordReclaimFailure(6_000_000);
                    var bkRetry = new IdleReclaimController(trimDelayMs: 15_000, reclaimDelayMs: 45_000);
                    bkRetry.RecordReclaimFailure(10_000); // next allowed at 70_000
                    bkRetry.Evaluate(20_000, in idleBase);
                    var trimDuringBackoff = bkRetry.Evaluate(35_000, in idleBase);
                    var stillCooling = bkRetry.Evaluate(69_999, in idleBase);
                    var readyAfterCooldown = bkRetry.Evaluate(70_000, in idleBase);
                    Check(b1 == 60_000 && b2 == 300_000 && b3 == 900_000 && b4 == 3_600_000 && b5 == 3_600_000 &&
                          bk.ConsecutiveFailures == 5 && blockedDuringBackoff == IdleReclaimAction.None &&
                          trimDuringBackoff == IdleReclaimAction.TrimInProcess &&
                          stillCooling == IdleReclaimAction.None && readyAfterCooldown == IdleReclaimAction.ReclaimToHeadless,
                          "IdleReclaimController enforces exponential failure backoff (60s->5m->15m->60m cap) while still allowing Tier 2 trim");

                    var tk = Guid.NewGuid();
                    string sid = "S-1-5-21-1000-2000-3000-1001";
                    const string reclaimDevPath = @"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#9&2c3d4e5f&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                    string[] validNormal = CoreRuntime.FormatReclaimArgs(tk, 4242, sid, paused: false).Split(' ');
                    string[] validPaused = CoreRuntime.FormatReclaimArgs(tk, 4242, sid, paused: true).Split(' ');
                    string[] validTransfer = CoreRuntime.FormatReclaimArgs(tk, 4242, sid, paused: true, lowBatteryNotified: true, lowBatteryDevicePath: reclaimDevPath, btIdleDevicePath: reclaimDevPath, btIdleElapsedMs: 125_000).Split(' ');
                    bool pNorm = CoreRuntime.TryParseReclaimArgs(validNormal, out var tk1, out int pid1, out string sid1, out bool paused1);
                    bool pPaus = CoreRuntime.TryParseReclaimArgs(validPaused, out var tk2, out int pid2, out string sid2, out bool paused2);
                    bool pXfer = CoreRuntime.TryParseReclaimArgs(validTransfer, out var tk3, out int pid3, out string sid3, out bool paused3, out var xfer3);
                    bool rejectBad =
                        !CoreRuntime.TryParseReclaimArgs(["--restart-admin", tk.ToString("N"), "4242", sid], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, Guid.Empty.ToString("N"), "4242", sid], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "0", sid], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "-5", sid], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "4242", ""], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "4242", sid, "--paused", "--paused"], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "4242", sid, "--low-bat", "ZZZ"], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "4242", sid, "--bt-idle", "0", "4142"], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "4242", sid, "--bt-idle", "999999999", "4142"], out _, out _, out _, out _) &&
                        !CoreRuntime.TryParseReclaimArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "4242", sid, "--setup-usbip"], out _, out _, out _, out _);
                    Check(pNorm && tk1 == tk && pid1 == 4242 && sid1 == sid && !paused1 &&
                          pPaus && tk2 == tk && pid2 == 4242 && sid2 == sid && paused2 &&
                          pXfer && tk3 == tk && pid3 == 4242 && sid3 == sid && paused3 &&
                          xfer3.LowBatteryNotified && xfer3.LowBatteryDevicePath == reclaimDevPath &&
                          xfer3.BtIdleDevicePath == reclaimDevPath && xfer3.BtIdleElapsedMs == 125_000 &&
                          rejectBad,
                          "CoreRuntime.TryParseReclaimArgs validates --reclaim-headless ticket, PID, SID, hex transfer state, and strict flag allowlist");

                    // B5 regression: VerifyReclaimPeer requires actual parent TokenUser SID match (spoofed CLI claim fails closed)
                    using var curWinId = System.Security.Principal.WindowsIdentity.GetCurrent();
                    string myActualSid = curWinId.User?.Value ?? "";
                    bool selfSidOk = Native.TryGetProcessUserSid(Environment.ProcessId, out string queriedSelfSid) && queriedSelfSid == myActualSid && !Native.TryGetProcessUserSid(0, out _);
                    bool peerOk =
                        CoreRuntime.VerifyReclaimPeer(100, 200, sid, sid, sid, 1, 1, @"C:\App\DualFusion.exe", @"c:\app\dualfusion.exe") &&
                        !CoreRuntime.VerifyReclaimPeer(200, 200, sid, sid, sid, 1, 1, @"C:\App\DualFusion.exe", @"C:\App\DualFusion.exe") &&
                        !CoreRuntime.VerifyReclaimPeer(100, 200, sid, "S-1-5-21-other", sid, 1, 1, @"C:\App\DualFusion.exe", @"C:\App\DualFusion.exe") &&
                        !CoreRuntime.VerifyReclaimPeer(100, 200, sid, "", sid, 1, 1, @"C:\App\DualFusion.exe", @"C:\App\DualFusion.exe") &&
                        !CoreRuntime.VerifyReclaimPeer(100, 200, sid, sid, "S-1-5-21-other", 1, 1, @"C:\App\DualFusion.exe", @"C:\App\DualFusion.exe") &&
                        !CoreRuntime.VerifyReclaimPeer(100, 200, sid, sid, sid, 1, 2, @"C:\App\DualFusion.exe", @"C:\App\DualFusion.exe") &&
                        !CoreRuntime.VerifyReclaimPeer(100, 200, sid, sid, sid, 1, 1, @"C:\Evil\DualFusion.exe", @"C:\App\DualFusion.exe") &&
                        !CoreRuntime.VerifyReclaimPeer(0, 200, sid, sid, sid, 1, 1, @"C:\App\DualFusion.exe", @"C:\App\DualFusion.exe");
                    Check(selfSidOk && peerOk,
                          "CoreRuntime.VerifyReclaimPeer and Native.TryGetProcessUserSid enforce actual parent TokenUser SID, same-session, same-binary contract");

                    // B4a regression: unprobed startup Status must preserve transferred lowBatteryNotified until authoritative engine probe completes
                    {
                        bool lbFlag = true;
                        string lbPath = reclaimDevPath;
                        bool notify1 = CoreRuntime.ReconcileLowBatteryNotification(new Status(), effBt: null, ref lbFlag, ref lbPath);
                        bool preservedBeforeProbe = !notify1 && lbFlag && lbPath == reclaimDevPath;
                        var sameLowSt = new Status("DualSense", "Direct", Mode: OutputMode.Direct)
                        {
                            Authoritative = true,
                            ProbedConnected = true,
                            ProbedBluetooth = true,
                            DevicePath = reclaimDevPath,
                            StabilizedBattery = 12,
                            StabilizedCharging = false
                        };
                        bool notify2 = CoreRuntime.ReconcileLowBatteryNotification(sameLowSt, effBt: true, ref lbFlag, ref lbPath);
                        bool suppressedOnSameDevice = !notify2 && lbFlag && lbPath == reclaimDevPath;
                        var authDisconn = new Status(Note: "Waiting") { Authoritative = true };
                        bool notify3 = CoreRuntime.ReconcileLowBatteryNotification(authDisconn, effBt: null, ref lbFlag, ref lbPath);
                        bool clearedOnAuthDisconnect = !notify3 && !lbFlag && lbPath == "";
                        Check(preservedBeforeProbe && suppressedOnSameDevice && clearedOnAuthDisconnect,
                              "CoreRuntime.ReconcileLowBatteryNotification preserves transferred low-battery state until first authoritative probe and resets on authoritative disconnect");
                    }

                    // B6 regression: Engine hardwareOpGate strictly excludes BT idle disconnect, async memory trim, and reclaim reservation + DeferTrim re-arms Tier 2
                    using (var engGate = new Engine(autoStart: false))
                    {
                        bool op1 = engGate.TryBeginBtIdleDisconnectOp();
                        bool reclaimBlockedDuringOp = !engGate.TryAcquireReclaimReservation();
                        bool trimBlockedDuringOp = !engGate.TryBeginMemoryTrimOp();
                        bool busyFlagSet = engGate.IsBtIdleDisconnecting;
                        engGate.EndBtIdleDisconnectOp();
                        bool busyFlagCleared = !engGate.IsBtIdleDisconnecting;
                        bool trim1 = engGate.TryBeginMemoryTrimOp();
                        bool trimActive = engGate.IsMemoryTrimActive;
                        bool opBlockedDuringTrim = !engGate.TryBeginBtIdleDisconnectOp();
                        bool reclaimBlockedDuringTrim = !engGate.TryAcquireReclaimReservation();
                        engGate.EndMemoryTrimOp();
                        bool trimCleared = !engGate.IsMemoryTrimActive;
                        bool rec1 = engGate.TryQuiesceForReclaim(100);
                        bool opBlockedDuringReclaim = !engGate.TryBeginBtIdleDisconnectOp();
                        bool trimBlockedDuringReclaim = !engGate.TryBeginMemoryTrimOp();
                        engGate.ReleaseReclaimReservation();
                        bool op2 = engGate.TryBeginBtIdleDisconnectOp();
                        engGate.EndBtIdleDisconnectOp();
                        var deferCtrl = new IdleReclaimController(trimDelayMs: 15_000, reclaimDelayMs: 45_000);
                        deferCtrl.Evaluate(1_000, in idleBase);
                        var dTrim1 = deferCtrl.Evaluate(16_000, in idleBase);
                        deferCtrl.DeferTrim();
                        var dTrim2 = deferCtrl.Evaluate(17_000, in idleBase);
                        Check(op1 && reclaimBlockedDuringOp && trimBlockedDuringOp && busyFlagSet && busyFlagCleared &&
                              trim1 && trimActive && opBlockedDuringTrim && reclaimBlockedDuringTrim && trimCleared &&
                              rec1 && opBlockedDuringReclaim && trimBlockedDuringReclaim && op2 && !engGate.IsBtIdleDisconnecting &&
                              dTrim1 == IdleReclaimAction.TrimInProcess && dTrim2 == IdleReclaimAction.TrimInProcess,
                              "Engine hardwareOpGate enforces strict mutual exclusion across BT disconnect, async memory trim, and reclaim reservation, and DeferTrim re-arms Tier 2");
                    }

                    // Multi-threaded worker quiescence barrier test: timeout release, worker park/ack/resume, and concurrent Dispose safety
                    {
                        using var liveEng = new Engine(autoStart: false);
                        liveEng.SetWorkerStartedForTesting(true);
                        // 1. Timeout with no acknowledging worker returns false and releases reservation cleanly
                        bool timedOut = !liveEng.TryQuiesceForReclaim(60);
                        bool opAfterTimeout = liveEng.TryBeginBtIdleDisconnectOp();
                        if (opAfterTimeout) liveEng.EndBtIdleDisconnectOp();

                        // 2. Worker reaches barrier, runs beforeAcknowledge, parks until ReleaseReclaimReservation()
                        int ackCount = 0;
                        using var workerStartedEv = new ManualResetEventSlim(false);
                        var workerTask = System.Threading.Tasks.Task.Run(() =>
                        {
                            workerStartedEv.Set();
                            long end = Environment.TickCount64 + 2_000;
                            while (Environment.TickCount64 < end)
                            {
                                if (liveEng.WaitAtReclaimBarrier(() => Volatile.Write(ref ackCount, 1)))
                                    return true;
                                Thread.Sleep(5);
                            }
                            return false;
                        });
                        workerStartedEv.Wait(500);
                        bool quiesced = liveEng.TryQuiesceForReclaim(1_000);
                        bool acked = Volatile.Read(ref ackCount) == 1;
                        bool parkedStillWaiting = !workerTask.IsCompleted;
                        bool blockedWhileParked = !liveEng.TryBeginBtIdleDisconnectOp() && !liveEng.TryBeginMemoryTrimOp();
                        liveEng.ReleaseReclaimReservation();
                        bool resumedCleanly = workerTask.Wait(1_000) && workerTask.Result;

                        // 3. Concurrent Dispose while TryQuiesceForReclaim is waiting aborts cleanly with zero ObjectDisposedException
                        var dispEng = new Engine(autoStart: false);
                        dispEng.SetWorkerStartedForTesting(true);
                        var waitTask = System.Threading.Tasks.Task.Run(() => dispEng.TryQuiesceForReclaim(2_000));
                        long waitPollEnd = Environment.TickCount64 + 1_000;
                        while (!dispEng.IsReclaimQuiescePending && Environment.TickCount64 < waitPollEnd)
                            Thread.Sleep(5);
                        bool enteredPending = dispEng.IsReclaimQuiescePending;
                        dispEng.Dispose();
                        bool abortedOnDispose = waitTask.Wait(1_000) && !waitTask.Result;
                        bool rejectedPostDispose = !dispEng.TryQuiesceForReclaim(100);

                        Check(timedOut && opAfterTimeout && quiesced && acked && parkedStillWaiting && blockedWhileParked &&
                              resumedCleanly && enteredPending && abortedOnDispose && rejectedPostDispose,
                              "Engine.TryQuiesceForReclaim enforces multi-threaded worker acknowledgement, timeout auto-release, resume, and concurrent Dispose safety");
                    }

                    var hTicket = Guid.NewGuid();
                    using (var hReady = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimReadyName(hTicket)))
                    using (var hCommit = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimCommitName(hTicket)))
                    using (var hAbort = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimAbortName(hTicket)))
                    using (var hAck = new EventWaitHandle(false, EventResetMode.ManualReset, CoreRuntime.ReclaimCommitAckName(hTicket)))
                    {
                        // 1. Committed with positive CommitAck acknowledgement
                        bool readySeen, parentCommitted;
                        CoreRuntime.ReclaimChildWaitOutcome commitRes;
                        using (var slot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(Guid.NewGuid())))
                        {
                            var commitTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.RunReclaimChildHandshake(hReady, hCommit, hAbort, hAck, slot, commitWaitMs: 2000));
                            readySeen = hReady.WaitOne(1000);
                            long readyAt = Environment.TickCount64;
                            parentCommitted = CoreRuntime.TryCommitHandoff(hCommit, hAbort, hAck, slot, readyAt, readyAt + 50);
                            commitRes = commitTask.GetAwaiter().GetResult();
                        }

                        // 2. Explicit Abort
                        hReady.Reset(); hCommit.Reset(); hAbort.Reset(); hAck.Reset();
                        bool readySeen2;
                        CoreRuntime.ReclaimChildWaitOutcome abortRes;
                        using (var slot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(Guid.NewGuid())))
                        {
                            var abortTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.RunReclaimChildHandshake(hReady, hCommit, hAbort, hAck, slot, commitWaitMs: 2000));
                            readySeen2 = hReady.WaitOne(1000);
                            CoreRuntime.SignalAbortHandoff(hAbort, slot);
                            abortRes = abortTask.GetAwaiter().GetResult();
                        }

                        // 3. Child times out BEFORE delayed parent tries to commit -> child sets Abort,
                        //    parent TryCommitHandoff MUST return false (prevents lost handoff!).
                        hReady.Reset(); hCommit.Reset(); hAbort.Reset(); hAck.Reset();
                        CoreRuntime.ReclaimChildWaitOutcome timeoutRes;
                        bool delayedParentRejected;
                        using (var slot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(Guid.NewGuid())))
                        {
                            long readyAt = Environment.TickCount64;
                            timeoutRes = CoreRuntime.RunReclaimChildHandshake(hReady, hCommit, hAbort, hAck, slot, commitWaitMs: 80);
                            delayedParentRejected = !CoreRuntime.TryCommitHandoff(hCommit, hAbort, hAck, slot, readyAt, readyAt + 100);
                        }

                        // 4. Parent exceeds shared deadline (maxCommitAgeMs) -> aborts child cleanly without quitting
                        hReady.Reset(); hCommit.Reset(); hAbort.Reset(); hAck.Reset();
                        bool readySeen4, expiredRejected;
                        CoreRuntime.ReclaimChildWaitOutcome expiredRes;
                        using (var slot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(Guid.NewGuid())))
                        {
                            var expiredTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.RunReclaimChildHandshake(hReady, hCommit, hAbort, hAck, slot, commitWaitMs: 2000));
                            readySeen4 = hReady.WaitOne(1000);
                            long readyAt = Environment.TickCount64;
                            expiredRejected = !CoreRuntime.TryCommitHandoff(hCommit, hAbort, hAck, slot, readyAt, readyAt + CoreRuntime.HandoffParentMaxCommitAgeMs + 1);
                            expiredRes = expiredTask.GetAwaiter().GetResult();
                        }

                        // 5. beforeAckCommit failure (e.g. failed HandoffLock acquisition) -> child aborts and never sets CommitAck
                        hReady.Reset(); hCommit.Reset(); hAbort.Reset(); hAck.Reset();
                        bool readySeen5, failAckParentRejected;
                        CoreRuntime.ReclaimChildWaitOutcome failAckRes;
                        using (var slot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(Guid.NewGuid())))
                        {
                            var failAckTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.RunReclaimChildHandshake(hReady, hCommit, hAbort, hAck, slot, beforeAckCommit: () => false, commitWaitMs: 2000));
                            readySeen5 = hReady.WaitOne(1000);
                            long readyAt = Environment.TickCount64;
                            failAckParentRejected = !CoreRuntime.TryCommitHandoff(hCommit, hAbort, hAck, slot, readyAt, readyAt + 10, ackWaitMs: 500);
                            failAckRes = failAckTask.GetAwaiter().GetResult();
                        }

                        // 6. Deterministic barrier test (R2-5 + NIT 2): child pauses in beforeAckCommit (BEFORE atomic decisionSlot claim)
                        //    until parent exhausts ackWaitMs -> parent atomically claims decisionSlot (Abort), child fails claim and releases HandoffLock.
                        hReady.Reset(); hCommit.Reset(); hAbort.Reset(); hAck.Reset();
                        int releasedSlowPrep = 0;
                        bool readySeen6, slowParentRejected, slowNoAck;
                        CoreRuntime.ReclaimChildWaitOutcome slowPrepRes;
                        using (var slot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(Guid.NewGuid())))
                        using (var prepEntered = new ManualResetEventSlim(false))
                        using (var allowPrepExit = new ManualResetEventSlim(false))
                        {
                            var slowPrepTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.RunReclaimChildHandshake(
                                    hReady, hCommit, hAbort, hAck, slot,
                                    beforeAckCommit: () =>
                                    {
                                        prepEntered.Set();
                                        allowPrepExit.Wait(5_000);
                                        return true;
                                    },
                                    releaseBeforeAck: () => Interlocked.Exchange(ref releasedSlowPrep, 1),
                                    commitWaitMs: 2000));
                            readySeen6 = hReady.WaitOne(1000);
                            long slowReadyAt = Environment.TickCount64;
                            var slowParentTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.TryCommitHandoff(hCommit, hAbort, hAck, slot, slowReadyAt, slowReadyAt + 5, ackWaitMs: 120));
                            bool didEnterPrep = prepEntered.Wait(2000);
                            slowParentRejected = !slowParentTask.GetAwaiter().GetResult();
                            allowPrepExit.Set();
                            slowPrepRes = slowPrepTask.GetAwaiter().GetResult();
                            slowNoAck = didEnterPrep && !hAck.WaitOne(0) && Volatile.Read(ref releasedSlowPrep) == 1;
                        }

                        // 7. Deterministic barrier test (R3-1 regression): child claims decisionSlot (Committed) and is suspended
                        //    BEFORE publishing CommitAck until parent exhausts ackWaitMs -> parent observes unclaimed slot == false,
                        //    both sides deterministically agree on Committed (zero contradiction, zero orphan HandoffLock).
                        hReady.Reset(); hCommit.Reset(); hAbort.Reset(); hAck.Reset();
                        int releasedPostClaim = 0;
                        bool readySeen7, postClaimParentAgreed, postClaimAckSet;
                        CoreRuntime.ReclaimChildWaitOutcome postClaimChildRes;
                        using (var slot = new Semaphore(1, 1, CoreRuntime.ReclaimDecisionSlotName(Guid.NewGuid())))
                        using (var claimedEntered = new ManualResetEventSlim(false))
                        using (var allowAckPublish = new ManualResetEventSlim(false))
                        {
                            var postClaimTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.RunReclaimChildHandshake(
                                    hReady, hCommit, hAbort, hAck, slot,
                                    beforeAckCommit: () => true,
                                    releaseBeforeAck: () => Interlocked.Exchange(ref releasedPostClaim, 1),
                                    commitWaitMs: 2000,
                                    afterClaimCommitForTesting: () =>
                                    {
                                        claimedEntered.Set();
                                        allowAckPublish.Wait(5_000);
                                    }));
                            readySeen7 = hReady.WaitOne(1000);
                            long claimReadyAt = Environment.TickCount64;
                            var postClaimParentTask = System.Threading.Tasks.Task.Run(() =>
                                CoreRuntime.TryCommitHandoff(hCommit, hAbort, hAck, slot, claimReadyAt, claimReadyAt + 5, ackWaitMs: 120));
                            bool didClaim = claimedEntered.Wait(2000);
                            postClaimParentAgreed = postClaimParentTask.GetAwaiter().GetResult();
                            allowAckPublish.Set();
                            postClaimChildRes = postClaimTask.GetAwaiter().GetResult();
                            postClaimAckSet = didClaim && hAck.WaitOne(500) && Volatile.Read(ref releasedPostClaim) == 0;
                        }

                        Check(readySeen && parentCommitted && commitRes == CoreRuntime.ReclaimChildWaitOutcome.Committed &&
                              readySeen2 && abortRes == CoreRuntime.ReclaimChildWaitOutcome.Aborted &&
                              timeoutRes == CoreRuntime.ReclaimChildWaitOutcome.TimedOut && delayedParentRejected &&
                              readySeen4 && expiredRejected && expiredRes == CoreRuntime.ReclaimChildWaitOutcome.Aborted &&
                              readySeen5 && failAckParentRejected && failAckRes == CoreRuntime.ReclaimChildWaitOutcome.Aborted &&
                              readySeen6 && slowParentRejected && slowPrepRes == CoreRuntime.ReclaimChildWaitOutcome.Aborted && slowNoAck &&
                              readySeen7 && postClaimParentAgreed && postClaimChildRes == CoreRuntime.ReclaimChildWaitOutcome.Committed && postClaimAckSet,
                              "Lock-free single-token Semaphore handoff guarantees linearizable agreement across commit, abort, timeout, deadline, slow pre-ack, and post-claim suspension");
                    }

                    // HandoffLock fail-closed TryWithNamedMutex serialization test (R2-3 regression)
                    {
                        string testLockName = @"Local\DualFusion.HandoffLock.Test." + Guid.NewGuid().ToString("N");
                        bool acquired1 = CoreRuntime.TryAcquireNamedMutex(testLockName, 500, out var lock1);
                        int callbackInvokedWhileLocked = 0;
                        bool failClosedWhileHeld = !System.Threading.Tasks.Task.Run(() =>
                            CoreRuntime.TryWithNamedMutex(testLockName, 80, () =>
                            {
                                Interlocked.Increment(ref callbackInvokedWhileLocked);
                                return true;
                            })).GetAwaiter().GetResult();
                        CoreRuntime.ReleaseHandoffLock(ref lock1);
                        int callbackInvokedAfterRelease = 0;
                        bool succeededAfterRelease = System.Threading.Tasks.Task.Run(() =>
                            CoreRuntime.TryWithNamedMutex(testLockName, 500, () =>
                            {
                                Interlocked.Increment(ref callbackInvokedAfterRelease);
                                return true;
                            })).GetAwaiter().GetResult();
                        Check(acquired1 && failClosedWhileHeld && Volatile.Read(ref callbackInvokedWhileLocked) == 0 &&
                              succeededAfterRelease && Volatile.Read(ref callbackInvokedAfterRelease) == 1,
                              "CoreRuntime.TryWithNamedMutex fails closed when handoff lock is held and runs serialized acquisition after release");
                    }

                    // UI recovery CLI protocol (--recover-ui) + zero-disconnect restart policy + UiHealthMonitor liveness state machine
                    {
                        string[] recNone = CoreRuntime.FormatRecoverArgs(tk, 4242, sid, paused: false, CoreRuntime.RecoverOpenTarget.None).Split(' ');
                        string[] recQuick = CoreRuntime.FormatRecoverArgs(tk, 4242, sid, paused: true, CoreRuntime.RecoverOpenTarget.Quick,
                            lowBatteryNotified: true, lowBatteryDevicePath: reclaimDevPath, btIdleDevicePath: reclaimDevPath, btIdleElapsedMs: 95_000).Split(' ');
                        string[] recSettings = CoreRuntime.FormatRecoverArgs(tk, 4242, sid, paused: false, CoreRuntime.RecoverOpenTarget.Settings).Split(' ');
                        bool pRecNone = CoreRuntime.TryParseRecoverArgs(recNone, out var rtk1, out int rpid1, out string rsid1, out bool rp1, out var ro1, out var rx1);
                        bool pRecQuick = CoreRuntime.TryParseRecoverArgs(recQuick, out var rtk2, out int rpid2, out string rsid2, out bool rp2, out var ro2, out var rx2);
                        bool pRecSettings = CoreRuntime.TryParseRecoverArgs(recSettings, out var rtk3, out int rpid3, out string rsid3, out bool rp3, out var ro3, out _);
                        bool recRejectBad =
                            !CoreRuntime.TryParseRecoverArgs([CoreRuntime.ReclaimHeadlessFlag, tk.ToString("N"), "4242", sid, "--open", "none"], out _, out _, out _, out _, out _, out _) &&
                            !CoreRuntime.TryParseRecoverArgs([CoreRuntime.RecoverUiFlag, tk.ToString("N"), "4242", sid], out _, out _, out _, out _, out _, out _) &&
                            !CoreRuntime.TryParseRecoverArgs([CoreRuntime.RecoverUiFlag, Guid.Empty.ToString("N"), "4242", sid, "--open", "none"], out _, out _, out _, out _, out _, out _) &&
                            !CoreRuntime.TryParseRecoverArgs([CoreRuntime.RecoverUiFlag, tk.ToString("N"), "4242", sid, "--open", "unknown"], out _, out _, out _, out _, out _, out _) &&
                            !CoreRuntime.TryParseRecoverArgs([CoreRuntime.RecoverUiFlag, tk.ToString("N"), "4242", sid, "--open", "quick", "--open", "settings"], out _, out _, out _, out _, out _, out _) &&
                            !CoreRuntime.TryParseRecoverArgs([CoreRuntime.RecoverUiFlag, tk.ToString("N"), "4242", sid, "--paused", "--paused", "--open", "quick"], out _, out _, out _, out _, out _, out _) &&
                            !CoreRuntime.TryParseRecoverArgs([CoreRuntime.RecoverUiFlag, tk.ToString("N"), "4242", sid, "--open", "quick", "--setup-usbip"], out _, out _, out _, out _, out _, out _);
                        Check(pRecNone && rtk1 == tk && rpid1 == 4242 && rsid1 == sid && !rp1 && ro1 == CoreRuntime.RecoverOpenTarget.None && !rx1.LowBatteryNotified &&
                              pRecQuick && rtk2 == tk && rpid2 == 4242 && rsid2 == sid && rp2 && ro2 == CoreRuntime.RecoverOpenTarget.Quick &&
                              rx2.LowBatteryNotified && rx2.LowBatteryDevicePath == reclaimDevPath && rx2.BtIdleDevicePath == reclaimDevPath && rx2.BtIdleElapsedMs == 95_000 &&
                              pRecSettings && rtk3 == tk && rpid3 == 4242 && rsid3 == sid && !rp3 && ro3 == CoreRuntime.RecoverOpenTarget.Settings &&
                              recRejectBad,
                              "CoreRuntime.FormatRecoverArgs / TryParseRecoverArgs requires --open, round-trips targets & transfer state, and rejects malformed flags");

                        // CanRestartZeroDisconnect allows recovery while frozen window is visible or pinned in idle/Direct Global/Paused state,
                        // while strictly blocking virtual output, HidHide, audio, keyboard, profile preview, connected game-bound profiles, or dirty edits.
                        var visibleDirectGlobal = idleBase with
                        {
                            AnyWindowVisible = true,
                            WindowPinned = true,
                            Connected = true,
                            Released = true,
                            LiveMode = OutputMode.Direct,
                            HasGameBoundProfileActive = false
                        };
                        var visiblePausedGame = idleBase with
                        {
                            AnyWindowVisible = true,
                            Connected = true,
                            Paused = true,
                            Released = false,
                            HasGameBoundProfileActive = true
                        };
                        bool zeroDisconnectAllow =
                            IdleReclaimPolicy.CanRestartZeroDisconnect(in idleBase) &&
                            IdleReclaimPolicy.CanRestartZeroDisconnect(in visibleDirectGlobal) &&
                            IdleReclaimPolicy.CanRestartZeroDisconnect(in visiblePausedGame);
                        bool zeroDisconnectBlock =
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { VirtualOutputActive = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { HidHideActive = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { UsbAudioBridgeActive = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { BtAudioActive = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { KeyboardSessionActive = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { LiveMode = OutputMode.XInput }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { Connected = true, Paused = false, Released = false }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(visibleDirectGlobal with { HasGameBoundProfileActive = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(visibleDirectGlobal with { PreviewingProfile = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { RadialActiveOrOpening = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { ModeCandidateActive = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { Busy = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { ConfigDirty = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { DraftDirty = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { UpdateInstalling = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { IsPackagedOrStore = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { Testing = true }) &&
                            !IdleReclaimPolicy.CanRestartZeroDisconnect(idleBase with { Quitting = true });
                        Check(zeroDisconnectAllow && zeroDisconnectBlock,
                              "IdleReclaimPolicy.CanRestartZeroDisconnect permits safe Direct-Global/Paused/visible recovery while blocking game-bound/preview/virtual/HidHide/audio/dirty/Store restarts");

                        // 1. Healthy window-open probe passes on first rendered frame, then a later guarded UI exception re-arms post-exception probe (B8)
                        var mon1 = new UiHealthMonitor(postExceptionStallMs: 2_500, silentOpenStallMs: 4_500, autoRecoverCooldownMs: 300_000, failureBackoffMs: 60_000);
                        mon1.OnWindowShown(1_000);
                        bool probe1Wanted = mon1.WantsRenderHeartbeat && mon1.State == UiHealthState.ProbingWindowOpen;
                        var pass1 = mon1.OnRenderFrameObserved(1_016);
                        bool probe1Done = pass1 == UiHealthAction.PassedProbe && mon1.State == UiHealthState.Healthy && !mon1.WantsRenderHeartbeat;
                        mon1.OnUnhandledUiException(5_000, "SafeUi: COMException 0x80070490");
                        bool postPassReArmed = mon1.WantsRenderHeartbeat && mon1.State == UiHealthState.ProbingPostException;
                        _ = mon1.Evaluate(5_100, anyVisibleWindow: true, canRestartZeroDisconnect: true);
                        var postPassConfirmed = mon1.Evaluate(7_600, anyVisibleWindow: true, canRestartZeroDisconnect: true);

                        // 2. Silent white-window stall -> SuspectedStall permits UserSeamless (R2-8) while blocking Auto,
                        //    and SuspectedStall -> exception -> late frame MUST still return RecoveredHealthy (B9)
                        var mon2 = new UiHealthMonitor(postExceptionStallMs: 2_500, silentOpenStallMs: 4_500);
                        mon2.OnWindowShown(1_000);
                        var sWaitHidden = mon2.Evaluate(10_000, anyVisibleWindow: false, canRestartZeroDisconnect: true);
                        var sVisStart = mon2.Evaluate(20_000, anyVisibleWindow: true, canRestartZeroDisconnect: true);
                        var sVisMid = mon2.Evaluate(24_499, anyVisibleWindow: true, canRestartZeroDisconnect: true);
                        var sVisStall = mon2.Evaluate(24_500, anyVisibleWindow: true, canRestartZeroDisconnect: true);
                        long sGen = mon2.Generation;
                        bool sUserAllowedAutoBlocked = mon2.IsUserRecoveryStillValid(sGen) && !mon2.IsRecoveryStillValid(sGen);
                        var sNoAuto = mon2.Evaluate(30_000, anyVisibleWindow: true, canRestartZeroDisconnect: true);
                        bool sDegraded = mon2.IsDegraded && !mon2.IsCorrupted && !mon2.CanAutoRecoverNow(30_000, true);
                        mon2.OnUnhandledUiException(30_500, "follow-up COMException");
                        bool stillDegradedInProbe = mon2.State == UiHealthState.ProbingPostException && mon2.IsDegraded;
                        var sRecovered = mon2.OnRenderFrameObserved(31_000);
                        bool sGenInvalidated = !mon2.IsUserRecoveryStillValid(sGen);
                        bool silentStallOk = sWaitHidden == UiHealthAction.None && sVisStart == UiHealthAction.None &&
                                             sVisMid == UiHealthAction.None && sVisStall == UiHealthAction.EnteredSuspectedStall &&
                                             sUserAllowedAutoBlocked && sNoAuto == UiHealthAction.None && sDegraded && stillDegradedInProbe &&
                                             sRecovered == UiHealthAction.RecoveredHealthy && sGenInvalidated && mon2.State == UiHealthState.Healthy && !mon2.IsDegraded;

                        // 3. Repeated periodic exceptions (<2.5s apart) must NOT postpone confirmation (B9),
                        //    holds off auto-recover while virtual controller is active, then auto-recovers once zero-disconnect safe,
                        //    enforces single-dispatch + failure backoff.
                        var mon3 = new UiHealthMonitor(postExceptionStallMs: 2_500, silentOpenStallMs: 4_500, autoRecoverCooldownMs: 300_000, failureBackoffMs: 60_000);
                        mon3.OnUnhandledUiException(1_000, "COMException 0x80070490");
                        var eHidden = mon3.Evaluate(50_000, anyVisibleWindow: false, canRestartZeroDisconnect: false);
                        var eOpen = mon3.Evaluate(60_000, anyVisibleWindow: true, canRestartZeroDisconnect: false);
                        mon3.OnUnhandledUiException(61_000, "periodic COMException 2");
                        mon3.OnUnhandledUiException(62_000, "periodic COMException 3");
                        var eBefore = mon3.Evaluate(62_499, anyVisibleWindow: true, canRestartZeroDisconnect: false);
                        var eConfirm = mon3.Evaluate(62_500, anyVisibleWindow: true, canRestartZeroDisconnect: false);
                        var eBlockedInGame = mon3.Evaluate(63_000, anyVisibleWindow: true, canRestartZeroDisconnect: false);
                        var eTriggerAfterGame = mon3.Evaluate(70_000, anyVisibleWindow: false, canRestartZeroDisconnect: true);
                        var eNoDoubleDispatch = mon3.Evaluate(71_000, anyVisibleWindow: false, canRestartZeroDisconnect: true);
                        mon3.RecordAutoRecoverOutcome(71_500, succeeded: false);
                        var eDuringFailBackoff = mon3.Evaluate(131_499, anyVisibleWindow: false, canRestartZeroDisconnect: true);
                        var eRetryAfterBackoff = mon3.Evaluate(131_500, anyVisibleWindow: false, canRestartZeroDisconnect: true);

                        // 4. Anti-loop cooldown + MarkCorruptedImmediately + late-frame invalidates in-flight recovery generation (B3)
                        var mon4 = new UiHealthMonitor(postExceptionStallMs: 2_500, silentOpenStallMs: 4_500, autoRecoverCooldownMs: 300_000, failureBackoffMs: 60_000);
                        mon4.NotifyRecentlyRecovered(10_000);
                        var mImm = mon4.MarkCorruptedImmediately(20_000, "CompositionTarget subscribe fault");
                        long genBeforeLateFrame = mon4.Generation;
                        bool genValidBefore = mon4.IsRecoveryStillValid(genBeforeLateFrame);
                        var mCooled = mon4.Evaluate(309_999, anyVisibleWindow: true, canRestartZeroDisconnect: true);
                        var mAllowed = mon4.Evaluate(310_000, anyVisibleWindow: true, canRestartZeroDisconnect: true);
                        var mLateFrame = mon4.OnRenderFrameObserved(311_000);
                        bool genInvalidatedAfterLateFrame = !mon4.IsRecoveryStillValid(genBeforeLateFrame) && mon4.Generation != genBeforeLateFrame;

                        Check(probe1Wanted && probe1Done && postPassReArmed && postPassConfirmed == UiHealthAction.ConfirmedCorrupted &&
                              silentStallOk &&
                              eHidden == UiHealthAction.None && eOpen == UiHealthAction.None && eBefore == UiHealthAction.None &&
                              eConfirm == UiHealthAction.ConfirmedCorrupted && mon3.IsCorrupted && mon3.LastReason.Contains("periodic COMException 3") &&
                              eBlockedInGame == UiHealthAction.None && eTriggerAfterGame == UiHealthAction.TriggerAutoRecover &&
                              eNoDoubleDispatch == UiHealthAction.None && eDuringFailBackoff == UiHealthAction.None &&
                              eRetryAfterBackoff == UiHealthAction.TriggerAutoRecover &&
                              mImm == UiHealthAction.ConfirmedCorrupted && genValidBefore && mCooled == UiHealthAction.None &&
                              mAllowed == UiHealthAction.TriggerAutoRecover && mLateFrame == UiHealthAction.RecoveredHealthy &&
                              genInvalidatedAfterLateFrame && mon4.State == UiHealthState.Healthy,
                              "UiHealthMonitor verifies post-probe re-arm, degraded-recovery preservation, periodic-exception non-starvation, generation cancellation, backoff, and cooldown");
                    }
                }
            }
            {
                // Framework-dependent Slim build: missing Windows App Runtime prompt & WinUI version detection helpers
                string zhTitle = WindowsAppRuntimeGuard.FormatMissingRuntimeTitle(isEnglish: false, "1.8");
                string enTitle = WindowsAppRuntimeGuard.FormatMissingRuntimeTitle(isEnglish: true, "1.8");
                string zhMsg = WindowsAppRuntimeGuard.FormatMissingRuntimeMessage(isEnglish: false, "1.8", "8000.994.2142.0", unchecked((int)0x80040010));
                string enMsg = WindowsAppRuntimeGuard.FormatMissingRuntimeMessage(isEnglish: true, "1.8", "8000.994.2142.0", unchecked((int)0x80070490));
                Check(zhTitle.Contains("Windows App Runtime 1.8") && enTitle.Contains("Windows App Runtime 1.8"),
                      "WindowsAppRuntimeGuard missing-runtime titles include channel 1.8 in zh-CN and en-US");
                Check(zhMsg.Contains("0x80040010") && zhMsg.Contains("8000.994.2142.0") && zhMsg.Contains(WindowsAppRuntimeGuard.WingetInstallCommand) &&
                      enMsg.Contains("0x80070490") && enMsg.Contains("8000.994.2142.0") && enMsg.Contains(WindowsAppRuntimeGuard.WingetInstallCommand),
                      "WindowsAppRuntimeGuard missing-runtime messages include hex HRESULT, min version, and winget command");

                // WinUI 3 version display: framework-dependent strips verbose build metadata, prefers loaded system runtime, and never shows Missing/缺失
                Check(WindowsAppRuntimeGuard.FormatWinUiVersion("3.0.0.2608", "3.1.8.2503 (C42BDAF2A0A4(ContainerAdministrator).260803-1700)", "3.0.0.0", isFrameworkDependent: true, isEnglish: false) == "3.1.8.2503 (系统)" &&
                      WindowsAppRuntimeGuard.FormatWinUiVersion("3.0.0.2608", "3.1.8.2503 (C42BDAF2A0A4(ContainerAdministrator).260803-1700)", "3.0.0.0", isFrameworkDependent: true, isEnglish: true) == "3.1.8.2503 (System)" &&
                      WindowsAppRuntimeGuard.FormatWinUiVersion(null, null, "3.0.0.2608+b497e5", isFrameworkDependent: true, isEnglish: false) == "3.0.0.2608 (系统)" &&
                      WindowsAppRuntimeGuard.FormatWinUiVersion(null, null, null, isFrameworkDependent: true, isEnglish: false) == "系统运行时" &&
                      WindowsAppRuntimeGuard.FormatWinUiVersion(null, null, null, isFrameworkDependent: true, isEnglish: true) == "System runtime",
                      "WindowsAppRuntimeGuard.FormatWinUiVersion strips build suffixes, prefers loaded system runtime, and never shows Missing in framework-dependent builds");

                // Self-contained mode preserves existing local-first behavior with clean fallback
                Check(WindowsAppRuntimeGuard.FormatWinUiVersion("3.0.0.2608", "3.1.8.0", "3.0.0.0", isFrameworkDependent: false, isEnglish: false) == "3.0.0.2608" &&
                      WindowsAppRuntimeGuard.FormatWinUiVersion(null, "3.1.8.0", "3.0.0.0", isFrameworkDependent: false, isEnglish: true) == "3.1.8.0" &&
                      WindowsAppRuntimeGuard.FormatWinUiVersion(null, null, null, isFrameworkDependent: false, isEnglish: false) == "缺失" &&
                      WindowsAppRuntimeGuard.FormatWinUiVersion(null, null, null, isFrameworkDependent: false, isEnglish: true) == "Missing",
                      "WindowsAppRuntimeGuard.FormatWinUiVersion preserves self-contained local file priority and fallback");

                // Loaded Win32 module probe (never calls LoadLibrary)
                string? k32Ver = WindowsAppRuntimeGuard.TryGetLoadedModuleFileVersion("kernel32.dll");
                string? bogusVer = WindowsAppRuntimeGuard.TryGetLoadedModuleFileVersion("__dualfusion_nonexistent_module__.dll");
                Check(!string.IsNullOrWhiteSpace(k32Ver) && bogusVer == null,
                      $"WindowsAppRuntimeGuard.TryGetLoadedModuleFileVersion reads loaded module ({k32Ver}) and returns null for absent modules");

#if DUALFUSION_FRAMEWORK_DEPENDENT
                Check(WindowsAppRuntimeGuard.IsFrameworkDependentBuild, "DUALFUSION_FRAMEWORK_DEPENDENT flag matches IsFrameworkDependentBuild");
                // Avoid ulong.MaxValue: MddBootstrapInitialize2 treats 0xFFFF_FFFF_FFFF_FFFF (-1) as a wildcard match when Runtime 1.8 is installed.
                // 0x7FFF_0000_0000_0000UL (32767.0.0.0) is a valid positive 64-bit PackageVersion strictly above any real Runtime 1.8 release.
                bool impossibleOk = WindowsAppRuntimeGuard.TryInitializeBootstrap(0x00010008, "", 0x7FFF_0000_0000_0000UL, out int impossibleHr);
                Check(!impossibleOk && impossibleHr != 0,
                      $"Framework-dependent Bootstrap.TryInitialize cleanly reports missing runtime without UI popup (hr=0x{unchecked((uint)impossibleHr):X8})");
#else
                Check(!WindowsAppRuntimeGuard.IsFrameworkDependentBuild && WindowsAppRuntimeGuard.EnsureInitialized(testing: true),
                      "Self-contained build keeps WindowsAppRuntimeGuard.EnsureInitialized as a zero-overhead no-op");
#endif
            }
            {
                // Regression: wired USB DS5/DSE never falls back to XInput, device/generation-scoped WiredSonyFailureLatch,
                // HidHide release hot-reload policy (including handlesSettled gating & CR=0x17 retry),
                // InputStream retiring close bounded wait, per-slot async completion attribution, live 1500 ms BT terminal
                // breaker (including overdue ordinary slots, exclusive cancel, pending exclusive write, and gate contention),
                // and BluetoothPacer.BtStreamBackoffPolicy (including B3 async fault streak & B5 continuous stability window).

                static (System.IO.Pipes.NamedPipeServerStream Server, InputStream Stream) MakeTestPipeInputStream(string tag, bool isBt = true)
                {
                    string name = $"DualFusion-{tag}-{Guid.NewGuid():N}";
                    var srv = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                    var conn = srv.WaitForConnectionAsync();
                    var fs = new FileStream(@"\\.\pipe\" + name, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                    if (!conn.Wait(1500)) { fs.Dispose(); srv.Dispose(); throw new TimeoutException("pipe connect timeout: " + tag); }
                    return (srv, new InputStream(fs, isBt: isBt, maxOutputReportLength: isBt ? 547 : 64));
                }

                // 1) Engine.ShouldFallbackSonyToXInput matrix
                bool wiredNeverFallback =
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.DS5, isBluetooth: false, managed: true, vigemAvailable: true, filterActive: true) &&
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.DSE, isBluetooth: false, managed: true, vigemAvailable: true, filterActive: true);
                bool btSonyPreserved =
                    Engine.ShouldFallbackSonyToXInput(OutputMode.DS5, isBluetooth: true, managed: true, vigemAvailable: true, filterActive: true) &&
                    Engine.ShouldFallbackSonyToXInput(OutputMode.DSE, isBluetooth: true, managed: true, vigemAvailable: true, filterActive: true) &&
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.DS5, isBluetooth: true, managed: false, vigemAvailable: true, filterActive: true) &&
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.DS5, isBluetooth: true, managed: true, vigemAvailable: false, filterActive: true) &&
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.DS5, isBluetooth: true, managed: true, vigemAvailable: true, filterActive: false);
                bool ds4Preserved =
                    Engine.ShouldFallbackSonyToXInput(OutputMode.DS4, isBluetooth: false, managed: true, vigemAvailable: true, filterActive: true) &&
                    Engine.ShouldFallbackSonyToXInput(OutputMode.DS4, isBluetooth: true, managed: true, vigemAvailable: true, filterActive: true) &&
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.DS4, isBluetooth: false, managed: true, vigemAvailable: true, filterActive: false);
                bool nonSonyNever =
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.Direct, isBluetooth: true, managed: true, vigemAvailable: true, filterActive: true) &&
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.XInput, isBluetooth: true, managed: true, vigemAvailable: true, filterActive: true) &&
                    !Engine.ShouldFallbackSonyToXInput(OutputMode.Keyboard, isBluetooth: true, managed: true, vigemAvailable: true, filterActive: true);
                Check(wiredNeverFallback && btSonyPreserved && ds4Preserved && nonSonyNever,
                      "Engine.ShouldFallbackSonyToXInput forbids wired USB DS5/DSE XInput fallback while preserving BT DS5/DSE and DS4 fallback");

                // 2) Engine.ShouldCycleHidOnRelease matrix (including B1 handlesSettled gate)
                Check(Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.Direct, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: false, wiredSonyRelease: false, handlesSettled: true) &&
                      Engine.ShouldCycleHidOnRelease(isBluetooth: true, OutputMode.Direct, btIdleDisconnectRequested: false, hasPhysicalUsb: false, devicePresent: true, stopping: false, wiredSonyRelease: false, handlesSettled: true) &&
                      Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.DS5, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: false, wiredSonyRelease: true, handlesSettled: true) &&
                      Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.DSE, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: false, wiredSonyRelease: true, handlesSettled: true) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.Direct, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: false, wiredSonyRelease: false, handlesSettled: false) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.DS5, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: false, wiredSonyRelease: true, handlesSettled: false) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: true, OutputMode.Direct, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: false) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: true, OutputMode.Direct, btIdleDisconnectRequested: true, hasPhysicalUsb: false, devicePresent: true, stopping: false) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.Direct, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: false, stopping: false) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.Direct, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: true) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: true, OutputMode.DS5, btIdleDisconnectRequested: false, hasPhysicalUsb: false, devicePresent: true, stopping: false, wiredSonyRelease: true) &&
                      !Engine.ShouldCycleHidOnRelease(isBluetooth: false, OutputMode.Keyboard, btIdleDisconnectRequested: false, hasPhysicalUsb: true, devicePresent: true, stopping: false, wiredSonyRelease: false),
                      "Engine.ShouldCycleHidOnRelease gates cycling on confirmed handle closure and skips BT->USB preemption, BT idle, unplug, and shutdown");

                // 2b) Engine.UnsettledCleanupTracker (B1-R3: per-path isolation, late close failure retention, clean task/pacer settlement)
                {
                    const string pA = @"\\?\hid#vid_054c&pid_0ce6&mi_03#ctrl-a#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                    const string pB = @"\\?\hid#vid_054c&pid_0ce6&mi_03#ctrl-b#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                    const string pC = @"\\?\hid#vid_054c&pid_0ce6&mi_03#ctrl-c#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                    var tracker = new Engine.UnsettledCleanupTracker();

                    bool settledA = false, failedA = false, presentA = true;
                    bool settledB = false, presentB = true;
                    bool pacerExitedC = false;

                    tracker.Record(pA, isSettled: () => settledA, hasFailure: () => failedA);
                    tracker.Record(pB, isSettled: () => settledB);
                    tracker.Record(pC, isSettled: () => pacerExitedC);

                    // Recording Controller B MUST NOT overwrite Controller A's pending cleanup!
                    bool bothUnsettled = tracker.HasUnsettled(pA, _ => presentA) &&
                                         tracker.HasUnsettled(pB, _ => presentB) &&
                                         tracker.HasUnsettled(pC, _ => true);

                    // Controller B settling cleanly clears B while leaving A and C untouched
                    settledB = true;
                    bool bClearedAStillPending = !tracker.HasUnsettled(pB, _ => presentB) &&
                                                 tracker.HasUnsettled(pA, _ => presentA) &&
                                                 tracker.HasUnsettled(pC, _ => true);

                    // Unjoined pacer worker exiting restores cycling eligibility for C
                    pacerExitedC = true;
                    bool cClearedOnExit = !tracker.HasUnsettled(pC, _ => true);

                    // Late retiring close exception flips failedA BEFORE/WHEN task completes -> A MUST stay unsettled while present!
                    failedA = true;
                    settledA = true;
                    bool lateFailRetainedWhilePresent = tracker.HasUnsettled(pA, _ => presentA);
                    // Unplugging Controller A clears the sticky close-failure record
                    presentA = false;
                    bool lateFailClearedOnUnplug = !tracker.HasUnsettled(pA, _ => presentA);

                    // B1-R4: Deterministic late-failure interleaving test (no timing-dependent threads):
                    // Initial FailureChecks sees raceFail==false, then PendingChecks publishes raceFail=true right before
                    // returning true (task completed). Post-completion FailureChecks MUST catch raceFail and retain the entry!
                    const string pRace = @"\\?\hid#vid_054c&pid_0ce6&mi_03#ctrl-race#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                    bool raceFail = false, racePresent = true;
                    tracker.Record(
                        pRace,
                        isSettled: () => { raceFail = true; return true; },
                        hasFailure: () => raceFail);
                    bool raceCaughtWhilePresent = tracker.HasUnsettled(pRace, _ => racePresent) &&
                                                  tracker.HasUnsettled(pRace, _ => racePresent);
                    // Prune retains failed live entry and removes absent/settled abandoned entries without leaking references
                    const string pAbandoned = @"\\?\hid#vid_054c&pid_0ce6&mi_03#ctrl-gone#{4d1e55b2-f16f-11cf-88cb-001111000030}";
                    tracker.Record(pAbandoned, isSettled: static () => false);
                    tracker.Prune(path => path.Equals(pRace, StringComparison.OrdinalIgnoreCase) && racePresent);
                    bool pruneKeptRaceRemovedGone = tracker.TrackedPathCount == 1 && tracker.HasUnsettled(pRace, _ => racePresent);
                    racePresent = false;
                    tracker.Prune(_ => false);
                    bool pruneClearedAll = tracker.TrackedPathCount == 0;

                    // Real InputStream integration via RecordStream: wedged retiring close settles cleanly once task finishes
                    bool realStreamSettled;
                    {
                        var (srvT, isT) = MakeTestPipeInputStream("TrackerStream");
                        using (srvT)
                        {
                            var tcsT = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                            isT.TrackRetiringCloseForTesting(tcsT.Task);
                            isT.Dispose();
                            tracker.RecordStream(pB, isT);
                            bool beforeDone = tracker.HasUnsettled(pB, _ => true);
                            tcsT.SetResult();
                            bool afterDone = !tracker.HasUnsettled(pB, _ => true);
                            realStreamSettled = beforeDone && afterDone;
                        }
                    }

                    Check(bothUnsettled && bClearedAStillPending && cClearedOnExit &&
                          lateFailRetainedWhilePresent && lateFailClearedOnUnplug &&
                          raceCaughtWhilePresent && pruneKeptRaceRemovedGone && pruneClearedAll && realStreamSettled,
                          "Engine.UnsettledCleanupTracker isolates per-device paths, closes the B1-R4 late-failure/completion race, prunes abandoned paths, and restores cycling on clean task/worker settlement");
                }

                // 3) Engine.WiredSonyFailureLatch (B2-R2 arrival timestamp + single-step grace fallback + controller swap/replug,
                //    B6-R2 persistent pre-session startup failures & immediate ClearPreSessionFailures)
                {
                    var profA = new Profile { Mode = OutputMode.DS5 };
                    var profB = new Profile { Mode = OutputMode.DS5 };
                    const string pathA = @"\\?\hid#vid_054c&pid_0ce6&mi_03#a";
                    const string pathB = @"\\?\hid#vid_054c&pid_0ce6&mi_03#b";

                    Engine.WiredSonyFailureLatch latch = default;
                    // Primary path: DEVPKEY_Device_LastArrivalDate (arrivalFileTime != 0)
                    latch.Arm(profA, pathA, devGen: 1, "HIDMaestro error", arrivalFileTime: 100_000, deviceChangeEpoch: 10, nowMs: 1_000, actuallyCycled: true);
                    bool matchSame = latch.MatchesOrInvalidate(false, profA, pathA, 1, currentArrivalFileTime: 100_000, currentEpoch: 10, nowMs: 1_100);
                    // Unrelated USB WM_DEVICECHANGE or delayed self-cycle with unchanged arrivalFileTime stays latched!
                    bool unrelatedEpochIgnored = latch.MatchesOrInvalidate(false, profA, pathA, 1, currentArrivalFileTime: 100_000, currentEpoch: 15, nowMs: 9_000) && latch.IsLatched;
                    // Quick same-port replug EVEN INSIDE 1500ms self-cycle grace advances arrivalFileTime -> clears immediately!
                    latch.Arm(profA, pathA, devGen: 1, "HIDMaestro error", arrivalFileTime: 100_000, deviceChangeEpoch: 10, nowMs: 1_000, actuallyCycled: true);
                    bool quickSamePortReplugClears = !latch.MatchesOrInvalidate(false, profA, pathA, 1, currentArrivalFileTime: 100_500, currentEpoch: 12, nowMs: 1_500) && !latch.IsLatched;

                    // Controller A -> Controller B swap immediately invalidates latch even within grace
                    latch.Arm(profA, pathA, devGen: 1, "HIDMaestro error", arrivalFileTime: 100_000, deviceChangeEpoch: 10, nowMs: 1_000, actuallyCycled: true);
                    bool swapClears = !latch.MatchesOrInvalidate(false, profA, pathB, 1, currentArrivalFileTime: 100_000, currentEpoch: 11, nowMs: 1_600) && !latch.IsLatched;

                    // Fallback path (arrivalFileTime == 0): absorbs at most ONE single-step (+1) trailing self-cycle bump during grace,
                    // while delta >= 2 (quick unplug+replug during grace!) or a second bump or post-grace bump immediately clears!
                    latch.Arm(profA, pathA, devGen: 2, "HIDMaestro error", arrivalFileTime: 0, deviceChangeEpoch: 20, nowMs: 5_000, actuallyCycled: true);
                    bool fallbackAbsorbOnce = latch.MatchesOrInvalidate(false, profA, pathA, 2, currentArrivalFileTime: 0, currentEpoch: 21, nowMs: 5_200) && latch.IsLatched;
                    bool fallbackSecondBumpClears = !latch.MatchesOrInvalidate(false, profA, pathA, 2, currentArrivalFileTime: 0, currentEpoch: 22, nowMs: 5_400) && !latch.IsLatched;

                    latch.Arm(profA, pathA, devGen: 3, "HIDMaestro error", arrivalFileTime: 0, deviceChangeEpoch: 30, nowMs: 10_000, actuallyCycled: true);
                    bool fallbackDelta2DuringGraceClears = !latch.MatchesOrInvalidate(false, profA, pathA, 3, currentArrivalFileTime: 0, currentEpoch: 32, nowMs: 10_500) && !latch.IsLatched;

                    latch.Arm(profA, pathA, devGen: 4, "HIDMaestro error", arrivalFileTime: 0, deviceChangeEpoch: 40, nowMs: 20_000, actuallyCycled: false);
                    bool noCycleClearsImmediately = !latch.MatchesOrInvalidate(false, profA, pathA, 4, currentArrivalFileTime: 0, currentEpoch: 41, nowMs: 20_050) && !latch.IsLatched;

                    latch.Arm(profA, pathA, devGen: 5, "HIDMaestro error", arrivalFileTime: 100_000, deviceChangeEpoch: 50, nowMs: 30_000, actuallyCycled: true);
                    bool genProfileBtClear = !latch.MatchesOrInvalidate(false, profA, pathA, 6, currentArrivalFileTime: 100_000, currentEpoch: 50, nowMs: 30_100) && !latch.IsLatched;
                    latch.Arm(profA, pathA, devGen: 5, "HIDMaestro error", arrivalFileTime: 100_000, deviceChangeEpoch: 50, nowMs: 30_000, actuallyCycled: true);
                    genProfileBtClear &= !latch.MatchesOrInvalidate(false, profB, pathA, 5, currentArrivalFileTime: 100_000, currentEpoch: 50, nowMs: 30_100) && !latch.IsLatched;
                    latch.Arm(profA, pathA, devGen: 5, "HIDMaestro error", arrivalFileTime: 100_000, deviceChangeEpoch: 50, nowMs: 30_000, actuallyCycled: true);
                    genProfileBtClear &= !latch.MatchesOrInvalidate(true, profA, pathA, 5, currentArrivalFileTime: 100_000, currentEpoch: 50, nowMs: 30_100) && !latch.IsLatched;

                    // B6-R2: Persistent pre-session failures (1 transient allowed, 2nd consecutive latches; ClearPreSessionFailures & unplug clear).
                    bool pre1Transient = !latch.RecordPreSessionFailure(profA, pathA, 6, deviceStillPresent: true);
                    latch.ClearPreSessionFailures(); // simulates target established before a later runtime exception
                    bool preIsolatedAfterEstablish = !latch.RecordPreSessionFailure(profA, pathA, 6, deviceStillPresent: true);
                    bool pre2Persistent = latch.RecordPreSessionFailure(profA, pathA, 6, deviceStillPresent: true);
                    bool preUnplugClears = !latch.RecordPreSessionFailure(profA, pathA, 6, deviceStillPresent: false);
                    bool preFreshAfterUnplug = !latch.RecordPreSessionFailure(profA, pathA, 6, deviceStillPresent: true);

                    Check(matchSame && unrelatedEpochIgnored && quickSamePortReplugClears && swapClears &&
                          fallbackAbsorbOnce && fallbackSecondBumpClears && fallbackDelta2DuringGraceClears &&
                          noCycleClearsImmediately && genProfileBtClear &&
                          pre1Transient && preIsolatedAfterEstablish && pre2Persistent && preUnplugClears && preFreshAfterUnplug,
                          "Engine.WiredSonyFailureLatch uses LastArrivalDate + bounded fallback grace to catch quick same-port replugs, ignores unrelated USB events, and resets pre-session failures on establishment");
                }

                // 4) Reports.DisableDevNodeWithVetoRetry (CR_REMOVE_VETOED = 0x17 bounded single 120ms retry)
                {
                    int callsOk = 0, sleepsOk = 0;
                    int crOk = Reports.DisableDevNodeWithVetoRetry(() => { callsOk++; return Reports.CrSuccess; }, _ => sleepsOk++);

                    int callsRecover = 0, sleepMsRecover = 0, sleepsRecover = 0;
                    int crRecover = Reports.DisableDevNodeWithVetoRetry(
                        () => ++callsRecover == 1 ? Reports.CrRemoveVetoed : Reports.CrSuccess,
                        ms => { sleepsRecover++; sleepMsRecover = ms; });

                    int callsStillVeto = 0, sleepsStillVeto = 0;
                    int crStillVeto = Reports.DisableDevNodeWithVetoRetry(
                        () => { callsStillVeto++; return Reports.CrRemoveVetoed; },
                        _ => sleepsStillVeto++);

                    int callsOther = 0, sleepsOther = 0;
                    int crOther = Reports.DisableDevNodeWithVetoRetry(
                        () => { callsOther++; return 0x0D; },
                        _ => sleepsOther++);

                    Check(crOk == Reports.CrSuccess && callsOk == 1 && sleepsOk == 0 &&
                          crRecover == Reports.CrSuccess && callsRecover == 2 && sleepsRecover == 1 && sleepMsRecover == Reports.CycleVetoRetryDelayMs &&
                          crStillVeto == Reports.CrRemoveVetoed && callsStillVeto == 2 && sleepsStillVeto == 1 &&
                          crOther == 0x0D && callsOther == 1 && sleepsOther == 0,
                          "Reports.DisableDevNodeWithVetoRetry retries CR_REMOVE_VETOED (0x17) at most once after 120ms and skips retry on other CR codes");
                }

                // 5) InputStream retiring close settlement (B1-R2), ordered per-slot async completion attribution (B3-R2a/b/c),
                //    shared-handle retirement path, and live 1500ms BT terminal breaker across all fault sources (B4)
                {
                    string faultMarker = "DualFusion-RetireBreaker-" + Guid.NewGuid().ToString("N");
                    int unobserved = 0;
                    EventHandler<System.Threading.Tasks.UnobservedTaskExceptionEventArgs> onUnobserved = (_, e) =>
                    {
                        if (e.Exception.ToString().Contains(faultMarker, StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref unobserved);
                            e.SetObserved();
                        }
                    };
                    System.Threading.Tasks.TaskScheduler.UnobservedTaskException += onUnobserved;
                    try
                    {
                        // 5a) Dispose() deterministically awaits retiring close BEFORE returning (sampled immediately after Dispose!)
                        bool closedBeforeReturn, settledOnClean;
                        {
                            var (srv1, is1) = MakeTestPipeInputStream("RetireClean");
                            using (srv1)
                            {
                                using var workerStarted = new ManualResetEventSlim(false);
                                using var allowFinish = new ManualResetEventSlim(false);
                                int closeDoneFlag = 0;
                                var retiringTask = System.Threading.Tasks.Task.Run(() =>
                                {
                                    workerStarted.Set();
                                    allowFinish.Wait(1500);
                                    Volatile.Write(ref closeDoneFlag, 1);
                                });
                                Check(workerStarted.Wait(1500), "InputStream retiring-close worker started");
                                is1.TrackRetiringCloseForTesting(retiringTask);
                                var releaseThread = new Thread(() => { Thread.Sleep(25); allowFinish.Set(); }) { IsBackground = true };
                                releaseThread.Start();
                                is1.Dispose();
                                // Sample immediately on Dispose() return (BEFORE joining releaseThread!)
                                closedBeforeReturn = Volatile.Read(ref closeDoneFlag) == 1;
                                settledOnClean = is1.DisposeHandlesSettled && is1.UnsettledCleanupTask == null;
                                Check(releaseThread.Join(1500), "InputStream retiring-close release thread joined");
                            }
                        }

                        // 5b) Dispose() stays bounded on wedged retiring close, marks unsettled, and exposes UnsettledCleanupTask (B1-R2)
                        bool stuckBounded, unsettledOnWedged, unsettledTaskExposed;
                        {
                            var (srv2, is2) = MakeTestPipeInputStream("RetireWedged");
                            using (srv2)
                            {
                                var stuckCloseTcs = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is2.TrackRetiringCloseForTesting(stuckCloseTcs.Task);
                                var stuckSw = Stopwatch.StartNew();
                                is2.Dispose();
                                stuckSw.Stop();
                                stuckBounded = stuckSw.ElapsedMilliseconds < 2000;
                                unsettledOnWedged = !is2.DisposeHandlesSettled;
                                unsettledTaskExposed = is2.UnsettledCleanupTask != null && !is2.UnsettledCleanupTask.IsCompleted;
                                stuckCloseTcs.SetException(new IOException(faultMarker + " late close fault"));
                            }
                        }

                        // 5c) Shared-handle CancelStuckBtAsyncPoolLocked() retirement path over a real pipe (B1-R2 + B4 + B3-R3c)
                        bool sharedRetireFlowOk;
                        {
                            string spName = $"DualFusion-SharedRetire-{Guid.NewGuid():N}";
                            using var spSrv = new System.IO.Pipes.NamedPipeServerStream(spName, System.IO.Pipes.PipeDirection.InOut, 1,
                                System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                            var spConn = spSrv.WaitForConnectionAsync();
                            var spFs = new FileStream(@"\\.\pipe\" + spName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                            Check(spConn.Wait(1500), "InputStream shared-retire pipe connected");
                            var sharedIs = InputStream.CreateSharedAsyncForTesting(spFs, maxOutputReportLength: 547);
                            bool activeBeforeRetire = sharedIs.IsBtAsyncPoolActive;
                            var stuckSharedSlot = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                            var siblingLinked = System.Threading.Tasks.Task.Delay(Timeout.Infinite, sharedIs.GetActiveBtAsyncTokenForTesting());
                            // Slot 0: overdue 0x39; Slot 1: CTS-linked sibling 0x39 (must be cancelled intentionally without charging a 2nd failure!);
                            // Slot 2: already-completed 0x39 Ok prior to cancel (must be preserved in submission order!).
                            sharedIs.SetActiveSlotForTesting(0, 0x39, stuckSharedSlot.Task, submitTick: 1_000);
                            sharedIs.SetActiveSlotForTesting(1, 0x39, siblingLinked, submitTick: 1_020);
                            sharedIs.SetActiveSlotForTesting(2, 0x39, System.Threading.Tasks.Task.CompletedTask, submitTick: 1_040);
                            // At +250ms, live evaluator initiates shared retirement (closes oldStream off-thread, populates btRetiringDrain, records ONE 0x39 failure)
                            bool cancelGraceOk = !sharedIs.EvaluateBtWriteTerminalFault(1_000 + InputStream.BtAsyncSlotStuckMs);
                            bool hasExactOrderedOutcomes = sharedIs.TryDrainBtStreamingCompletions(out var shBatch, out _) &&
                                                           shBatch.Count == 2 &&
                                                           shBatch[0] == InputStream.BtCompletionKind.Audio39Failed &&
                                                           shBatch[1] == InputStream.BtCompletionKind.Audio39Ok &&
                                                           shBatch.CountOf(InputStream.BtCompletionKind.Audio39Failed) == 1;
                            // Reading IsBtAsyncPoolActive stays pure read-only (now false because btAsyncStream retired) and does NOT trip fault before 1500ms grace
                            bool inactiveAfterRetire = !sharedIs.IsBtAsyncPoolActive;
                            bool stillBefore1500 = !sharedIs.EvaluateBtWriteTerminalFault(1_000 + InputStream.BtAsyncSlotStuckMs + InputStream.BtWriteTerminalStuckMs - 1);
                            bool tripsAt1500 = sharedIs.EvaluateBtWriteTerminalFault(1_000 + InputStream.BtAsyncSlotStuckMs + InputStream.BtWriteTerminalStuckMs);
                            stuckSharedSlot.SetResult();
                            sharedIs.Dispose();
                            sharedRetireFlowOk = activeBeforeRetire && cancelGraceOk && hasExactOrderedOutcomes &&
                                                 inactiveAfterRetire && stillBefore1500 && tripsAt1500 && sharedIs.DisposeHandlesSettled;
                        }

                        // 5d) Live 1500ms BT terminal breaker: retiring drain, exclusive cancel, pending exclusive write,
                        //     overdue ordinary active slot (B4 with full cancel grace), and non-blocking writeGate contention
                        bool retiringReapedOk, retiringTripsAt1500, retiringSticky;
                        bool exclCancelReapedOk, exclCancelTripsAt1500;
                        bool pendingExclReapedOk, pendingExclTripsAt1500;
                        bool ordinaryCompletedNoCancel, ordinaryGracePreserved, ordinaryTripsAfterGrace, ordinaryNoDoubleCount;
                        bool contendedNonBlocking;
                        {
                            var (srv3, is3) = MakeTestPipeInputStream("BreakerRetiring");
                            using (srv3)
                            using (is3)
                            {
                                is3.SetRetiringDrainForTesting(System.Threading.Tasks.Task.CompletedTask, sinceTick: 1_000);
                                retiringReapedOk = !is3.EvaluateBtWriteTerminalFault(5_000);

                                var stuckDrain = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is3.SetRetiringDrainForTesting(stuckDrain.Task, sinceTick: 10_000);
                                retiringTripsAt1500 = !is3.EvaluateBtWriteTerminalFault(10_000 + InputStream.BtWriteTerminalStuckMs - 1) &&
                                                      is3.EvaluateBtWriteTerminalFault(10_000 + InputStream.BtWriteTerminalStuckMs);
                                retiringSticky = is3.EvaluateBtWriteTerminalFault(10_000);
                                stuckDrain.SetResult();
                            }

                            var (srv4, is4) = MakeTestPipeInputStream("BreakerExclCancel");
                            using (srv4)
                            using (is4)
                            {
                                is4.SetActiveSlotForTesting(0, 0x39, System.Threading.Tasks.Task.CompletedTask, submitTick: 1_000, cancelling: true, cancelSinceTick: 1_000);
                                exclCancelReapedOk = !is4.EvaluateBtWriteTerminalFault(5_000);

                                var stuckCancel = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is4.SetActiveSlotForTesting(0, 0x39, stuckCancel.Task, submitTick: 10_000, cancelling: true, cancelSinceTick: 10_000);
                                exclCancelTripsAt1500 = !is4.EvaluateBtWriteTerminalFault(10_000 + InputStream.BtWriteTerminalStuckMs - 1) &&
                                                        is4.EvaluateBtWriteTerminalFault(10_000 + InputStream.BtWriteTerminalStuckMs);
                                stuckCancel.SetResult();
                            }

                            var (srv5, is5) = MakeTestPipeInputStream("BreakerPendingExcl");
                            using (srv5)
                            using (is5)
                            {
                                is5.SetPendingExclusiveWriteForTesting(System.Threading.Tasks.Task.CompletedTask, sinceTick: 1_000);
                                pendingExclReapedOk = !is5.EvaluateBtWriteTerminalFault(5_000);

                                var stuckExcl = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is5.SetPendingExclusiveWriteForTesting(stuckExcl.Task, sinceTick: 20_000);
                                pendingExclTripsAt1500 = !is5.EvaluateBtWriteTerminalFault(20_000 + InputStream.BtWriteTerminalStuckMs - 1) &&
                                                         is5.EvaluateBtWriteTerminalFault(20_000 + InputStream.BtWriteTerminalStuckMs);
                                stuckExcl.SetResult();
                            }

                            // B4 + B3-R2c: Ordinary outstanding streaming slot + zero double-counting when cancelled slot later faults!
                            var (srv6, is6) = MakeTestPipeInputStream("BreakerOrdinarySlot");
                            using (srv6)
                            using (is6)
                            {
                                is6.SetActiveSlotForTesting(0, 0x32, System.Threading.Tasks.Task.CompletedTask, submitTick: 1_000);
                                ordinaryCompletedNoCancel = !is6.EvaluateBtWriteTerminalFault(5_000) && !is6.HasPendingBtAsyncWrites;
                                is6.TryDrainBtStreamingCompletions(out _, out _);

                                // First verify cancelled overdue slot that subsequently faults contributes AT MOST ONE failure (B3-R2c)
                                var cancelThenFault = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is6.SetActiveSlotForTesting(0, 0x39, cancelThenFault.Task, submitTick: 20_000);
                                bool startedCancel = !is6.EvaluateBtWriteTerminalFault(20_000 + InputStream.BtAsyncSlotStuckMs);
                                // While cancelling, submitting 0x39 must NOT fabricate synthetic Audio39Failed entries!
                                var pkt39Probe = new byte[547]; pkt39Probe[0] = 0x39;
                                var whileCancellingRes = is6.TrySubmitBtStreamingWrite(pkt39Probe, pkt39Probe.Length, out _, out var cDuringCancel, nowTickOverride: 20_000 + InputStream.BtAsyncSlotStuckMs + 10);
                                cancelThenFault.SetException(new IOException(faultMarker + " cancel-fault"));
                                is6.TryDrainBtStreamingCompletions(out var cAfterFault, out _);
                                ordinaryNoDoubleCount = startedCancel &&
                                                        whileCancellingRes == InputStream.BtStreamWriteResult.Failed &&
                                                        cDuringCancel.CountOf(InputStream.BtCompletionKind.Audio39Failed) == 1 &&
                                                        cAfterFault.CountOf(InputStream.BtCompletionKind.Audio39Failed) == 0;

                                // Now verify full 250ms -> 1500ms cancel grace -> terminal trip
                                var wedgedSlot = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is6.SetActiveSlotForTesting(0, 0x32, wedgedSlot.Task, submitTick: 30_000);
                                bool before250 = !is6.EvaluateBtWriteTerminalFault(30_000 + InputStream.BtAsyncSlotStuckMs - 1);
                                bool at250StartsCancelOnly = !is6.EvaluateBtWriteTerminalFault(30_000 + InputStream.BtAsyncSlotStuckMs);
                                bool beforeGraceEnd = !is6.EvaluateBtWriteTerminalFault(30_000 + InputStream.BtAsyncSlotStuckMs + InputStream.BtWriteTerminalStuckMs - 1);
                                ordinaryGracePreserved = before250 && at250StartsCancelOnly && beforeGraceEnd;
                                ordinaryTripsAfterGrace = is6.EvaluateBtWriteTerminalFault(30_000 + InputStream.BtAsyncSlotStuckMs + InputStream.BtWriteTerminalStuckMs);
                                wedgedSlot.SetResult();
                            }

                            // Non-blocking behavior under writeGate contention
                            var (srv7, is7) = MakeTestPipeInputStream("BreakerContention");
                            using (srv7)
                            using (is7)
                            {
                                var wedged = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is7.SetRetiringDrainForTesting(wedged.Task, sinceTick: 1_000);
                                using var gateHeld = new ManualResetEventSlim(false);
                                using var releaseGate = new ManualResetEventSlim(false);
                                var holder = new Thread(() => is7.RunWithWriteGateHeldForTesting(() => { gateHeld.Set(); releaseGate.Wait(1500); })) { IsBackground = true };
                                holder.Start();
                                Check(gateHeld.Wait(1500), "InputStream writeGate holder acquired gate");
                                bool duringHold = is7.EvaluateBtWriteTerminalFault(10_000);
                                releaseGate.Set();
                                bool holderJoined = holder.Join(1500);
                                bool afterRelease = is7.EvaluateBtWriteTerminalFault(10_000);
                                contendedNonBlocking = !duringHold && holderJoined && afterRelease;
                                wedged.SetResult();
                            }
                        }

                        // 5e) B3-R2a/b/c + B3-R3a/b: Ordered mixed batches, cross-poll submission ordering,
                        //     sync 0x33 after earlier async 0x32, cross-report & previous exclusive write isolation,
                        //     and alternating Queue -> async fault -> Reap reaching 4s backoff
                        bool b3CrossReportClean, b3MixedOrderExact, b3CrossPollOrderExact, b3Sync33AfterAsync32Ok, b3PrevExclIsolated, b3AlternatingTriggersBackoff;
                        {
                            var (srv8, is8) = MakeTestPipeInputStream("AsyncAttr");
                            using (srv8)
                            using (is8)
                            {
                                // Faulted 0x39 reaped while submitting 0x32 -> attributed strictly to Audio39Failed (NOT Haptics32Failed!)
                                is8.SetActiveSlotForTesting(0, 0x39, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " 0x39 fault")), submitTick: 1_000);
                                var pkt32 = new byte[547]; pkt32[0] = 0x32;
                                var r32 = is8.TrySubmitBtStreamingWrite(pkt32, pkt32.Length, out _, out var c32, nowTickOverride: 1_020);
                                b3CrossReportClean = r32 == InputStream.BtStreamWriteResult.Failed &&
                                                     c32.CountOf(InputStream.BtCompletionKind.Audio39Failed) == 1 &&
                                                     c32.CountOf(InputStream.BtCompletionKind.Haptics32Failed) == 0 &&
                                                     c32.CountOf(InputStream.BtCompletionKind.Audio39Ok) == 0;

                                // B3-R2a: Exact submission order preserved even when slot indices are reversed!
                                // Submit seq order: slot 2 (Failed), slot 0 (Failed), slot 3 (Ok), slot 1 (Failed) -> streak MUST be 1, NOT 3!
                                is8.SetActiveSlotForTesting(2, 0x39, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " m1")), submitTick: 2_000);
                                is8.SetActiveSlotForTesting(0, 0x39, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " m2")), submitTick: 2_020);
                                is8.SetActiveSlotForTesting(3, 0x39, System.Threading.Tasks.Task.CompletedTask, submitTick: 2_040);
                                is8.SetActiveSlotForTesting(1, 0x39, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " m4")), submitTick: 2_060);
                                bool drainedMixed = is8.TryDrainBtStreamingCompletions(out var cMixed, out _);
                                BluetoothPacer.BtStreamBackoffPolicy mixPol = default;
                                mixPol.ApplyCompletions(in cMixed, 2_100, out long mixEntered, out _);
                                int streakAfterMixed = mixPol.AudioConsecutiveFails;
                                // Next 2 failures -> streak 3 (still NO backoff!)
                                bool noEarlyBackoff = !mixPol.RecordAudio39Failed(2_120, out _) && !mixPol.RecordAudio39Failed(2_140, out _) &&
                                                      mixPol.AudioConsecutiveFails == 3 && !mixPol.IsAudioSuppressed(2_140);
                                // Inverse B3-R2a + B3-R2b: 3 prior fails + ordered batch [Failed, Ok] -> enters 4s backoff on #4 AND trailing Ok does NOT cancel it!
                                is8.SetActiveSlotForTesting(1, 0x39, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " m5")), submitTick: 2_160);
                                is8.SetActiveSlotForTesting(0, 0x39, System.Threading.Tasks.Task.CompletedTask, submitTick: 2_180);
                                is8.TryDrainBtStreamingCompletions(out var cInv, out _);
                                mixPol.ApplyCompletions(in cInv, 2_200, out long invEntered, out _);
                                b3MixedOrderExact = drainedMixed && cMixed.Count == 4 &&
                                                    cMixed[0] == InputStream.BtCompletionKind.Audio39Failed &&
                                                    cMixed[1] == InputStream.BtCompletionKind.Audio39Failed &&
                                                    cMixed[2] == InputStream.BtCompletionKind.Audio39Ok &&
                                                    cMixed[3] == InputStream.BtCompletionKind.Audio39Failed &&
                                                    mixEntered == 0 && streakAfterMixed == 1 && noEarlyBackoff &&
                                                    invEntered == 4_000 && mixPol.IsAudioSuppressed(2_200) && !mixPol.IsAudioStableTracking;

                                // B3-R3a: Cross-poll submission ordering (newer slot finishes before older slot across separate polls!)
                                // Case 1: 3 prior fails, Seq 4 (slot 0) pending, Seq 5 (slot 1) finishes Ok -> Poll 1 holds Seq 5;
                                //         Seq 4 then faults -> Poll 2 flushes [Audio39Failed, Audio39Ok] -> enters 4s backoff!
                                BluetoothPacer.BtStreamBackoffPolicy cpPol1 = default;
                                for (int i = 0; i < 3; i++) cpPol1.RecordAudio39Failed(2_300 + i * 10, out _);
                                var tcsSeq4Fail = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is8.SetActiveSlotForTesting(0, 0x39, tcsSeq4Fail.Task, submitTick: 2_330);
                                is8.SetActiveSlotForTesting(1, 0x39, System.Threading.Tasks.Task.CompletedTask, submitTick: 2_340);
                                bool poll1Held = !is8.TryDrainBtStreamingCompletions(out var cpB1, out _) && !cpB1.HasAny;
                                cpPol1.ApplyCompletions(in cpB1, 2_350, out _, out _);
                                bool streakPreserved = cpPol1.AudioConsecutiveFails == 3;
                                tcsSeq4Fail.SetException(new IOException(faultMarker + " cp-seq4-fail"));
                                bool poll2Flushed = is8.TryDrainBtStreamingCompletions(out var cpB2, out _) &&
                                                    cpB2.Count == 2 &&
                                                    cpB2[0] == InputStream.BtCompletionKind.Audio39Failed &&
                                                    cpB2[1] == InputStream.BtCompletionKind.Audio39Ok;
                                cpPol1.ApplyCompletions(in cpB2, 2_360, out long cp1Backoff, out _);
                                bool cpCase1Ok = poll1Held && streakPreserved && poll2Flushed &&
                                                 cp1Backoff == 4_000 && cpPol1.IsAudioSuppressed(2_360) && !cpPol1.IsAudioStableTracking;

                                // Case 2 (reverse): 3 prior fails, older Seq N (slot 0) pending Ok, newer Seq N+1 (slot 1) already faulted ->
                                //         Poll 1 holds Seq N+1 Failed (empty completions batch -> NO premature backoff);
                                //         older Seq N completes Ok -> Poll 2 flushes [Audio39Ok, Audio39Failed] -> streak 1, NO false backoff!
                                BluetoothPacer.BtStreamBackoffPolicy cpPol2 = default;
                                for (int i = 0; i < 3; i++) cpPol2.RecordAudio39Failed(2_400 + i * 10, out _);
                                var tcsOlderOk = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                is8.SetActiveSlotForTesting(0, 0x39, tcsOlderOk.Task, submitTick: 2_430);
                                is8.SetActiveSlotForTesting(1, 0x39, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " cp-newer-fail")), submitTick: 2_440);
                                is8.TryDrainBtStreamingCompletions(out var cpRev1, out _);
                                cpPol2.ApplyCompletions(in cpRev1, 2_450, out long cpRev1Backoff, out _);
                                bool cpRev1Held = !cpRev1.HasAny && cpRev1Backoff == 0 && !cpPol2.IsAudioSuppressed(2_450) && cpPol2.AudioConsecutiveFails == 3;
                                tcsOlderOk.SetResult();
                                bool cpRev2Flushed = is8.TryDrainBtStreamingCompletions(out var cpRev2, out _) &&
                                                     cpRev2.Count == 2 &&
                                                     cpRev2[0] == InputStream.BtCompletionKind.Audio39Ok &&
                                                     cpRev2[1] == InputStream.BtCompletionKind.Audio39Failed;
                                cpPol2.ApplyCompletions(in cpRev2, 2_460, out long cpRev2Backoff, out _);
                                bool cpCase2Ok = cpRev1Held && cpRev2Flushed && cpRev2Backoff == 0 &&
                                                 !cpPol2.IsAudioSuppressed(2_460) && cpPol2.AudioConsecutiveFails == 1;
                                b3CrossPollOrderExact = cpCase1Ok && cpCase2Ok;

                                // B3-R4: 17-event delayed-head regression (3 prior 0x32 fails + 1 pending older 0x32 + 16 newer Ok 0x32s,
                                // then older 0x32 faults -> ALL 17 outcomes flush losslessly with Failed at index 0, entering 1000ms cooldown!)
                                // AND exact BtReorderCapacity (28) bounded backpressure test (PoolFull even with free pool slots, zero eviction!).
                                bool b3DelayedHead17Ok, b3CapacityBackpressureOk;
                                {
                                    BluetoothPacer.BtStreamBackoffPolicy h17Pol = default;
                                    for (int i = 0; i < 3; i++) h17Pol.RecordHaptics32Failed(5_000 + i * 10, out _);
                                    var tcsHead17 = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                    is8.SetActiveSlotForTesting(0, 0x32, tcsHead17.Task, submitTick: 5_030);
                                    bool all16Held = true;
                                    for (int k = 0; k < 16; k++)
                                    {
                                        is8.SetActiveSlotForTesting(1, 0x32, System.Threading.Tasks.Task.CompletedTask, submitTick: 5_040 + k * 10);
                                        all16Held &= !is8.TryDrainBtStreamingCompletions(out var heldB, out _) && !heldB.HasAny;
                                    }
                                    tcsHead17.SetException(new IOException(faultMarker + " head17-fail"));
                                    bool flushed17 = is8.TryDrainBtStreamingCompletions(out var b17, out _) &&
                                                     b17.Count == 17 &&
                                                     b17[0] == InputStream.BtCompletionKind.Haptics32Failed;
                                    for (int k = 1; k < 17 && flushed17; k++)
                                        flushed17 &= b17[k] == InputStream.BtCompletionKind.Haptics32Ok;
                                    h17Pol.ApplyCompletions(in b17, 5_220, out _, out long h17Backoff);
                                    b3DelayedHead17Ok = all16Held && flushed17 &&
                                                        h17Backoff == BluetoothPacer.BtStreamBackoffPolicy.HapticsBackoffMs &&
                                                        h17Pol.IsHaptics32Suppressed(5_220);

                                    // Capacity-boundary backpressure: 1 pending head + (BtReorderCapacity - 1) buffered newer completions ->
                                    // next TrySubmitBtStreamingWrite MUST return PoolFull (even with 3 free pool slots!), preserving all 28 outcomes losslessly.
                                    var (srvCap, isCap) = MakeTestPipeInputStream("ReorderCap");
                                    using (srvCap)
                                    using (isCap)
                                    {
                                        var pkt39Cap = new byte[547]; pkt39Cap[0] = 0x39;
                                        var tcsCapHead = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
                                        isCap.SetActiveSlotForTesting(0, 0x39, tcsCapHead.Task, submitTick: 10_000);
                                        bool allCapHeld = true;
                                        for (int k = 0; k < InputStream.BtReorderCapacity - 1; k++)
                                        {
                                            isCap.SetActiveSlotForTesting(1, 0x39, System.Threading.Tasks.Task.CompletedTask, submitTick: 10_001 + k);
                                            allCapHeld &= !isCap.TryDrainBtStreamingCompletions(out var hb, out _) && !hb.HasAny;
                                        }
                                        // Still <250ms, slots 1..3 are free, yet reorderCount + undecidedSlots + 1 > BtReorderCapacity -> PoolFull!
                                        var bpRes = isCap.TrySubmitBtStreamingWrite(pkt39Cap, pkt39Cap.Length, out _, out var bpBatch, nowTickOverride: 10_100);
                                        tcsCapHead.SetException(new IOException(faultMarker + " cap-head-fail"));
                                        bool capFlushed = isCap.TryDrainBtStreamingCompletions(out var capBatch, out _) &&
                                                          capBatch.Count == InputStream.BtReorderCapacity &&
                                                          capBatch[0] == InputStream.BtCompletionKind.Audio39Failed;
                                        for (int k = 1; k < InputStream.BtReorderCapacity && capFlushed; k++)
                                            capFlushed &= capBatch[k] == InputStream.BtCompletionKind.Audio39Ok;
                                        // Once drained, backpressure lifts cleanly and a new submission queues normally.
                                        var afterDrainRes = isCap.TrySubmitBtStreamingWrite(pkt39Cap, pkt39Cap.Length, out _, out _, nowTickOverride: 10_120);
                                        b3CapacityBackpressureOk = allCapHeld &&
                                                                   bpRes == InputStream.BtStreamWriteResult.PoolFull && !bpBatch.HasAny &&
                                                                   capFlushed && afterDrainRes == InputStream.BtStreamWriteResult.Queued;
                                    }
                                }
                                b3CrossPollOrderExact &= b3DelayedHead17Ok && b3CapacityBackpressureOk;

                                // B3-R3b: Real InputStream.Write(pkt33, len, out drained) surfaces earlier async 0x32 completions
                                // strictly BEFORE applying the newer synchronous 0x33 outcome (both on Ok AND on thrown IOException!).
                                {
                                    var pkt33 = new byte[547]; pkt33[0] = 0x33;

                                    // Case A: 3 prior 0x32 fails + earlier faulted async 0x32 + sync 0x33 succeeds on live pipe ->
                                    //         drained [Haptics32Failed] enters 1000ms cooldown; trailing sync Ok ignored during cooldown!
                                    var (srvSyncA, isSyncA) = MakeTestPipeInputStream("Sync33AfterFail32");
                                    bool syncCaseA;
                                    using (srvSyncA)
                                    using (isSyncA)
                                    {
                                        BluetoothPacer.BtStreamBackoffPolicy sPolA = default;
                                        for (int i = 0; i < 3; i++) sPolA.RecordHaptics32Failed(1_000 + i * 10, out _);
                                        isSyncA.SetActiveSlotForTesting(0, 0x32, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " async32-fail")), submitTick: 1_030);
                                        var drainReadA = srvSyncA.ReadAsync(new byte[547], 0, 547);
                                        isSyncA.Write(pkt33, pkt33.Length, out var drainedA);
                                        Check(drainReadA.Wait(1500), "Sync33AfterFail32 pipe server drained 0x33 packet");
                                        sPolA.ApplyCompletions(in drainedA, 1_040, out _, out long hapBackoffA);
                                        sPolA.RecordHaptics32Ok(1_040);
                                        syncCaseA = drainedA.Count == 1 && drainedA[0] == InputStream.BtCompletionKind.Haptics32Failed &&
                                                    hapBackoffA == BluetoothPacer.BtStreamBackoffPolicy.HapticsBackoffMs &&
                                                    sPolA.IsHaptics32Suppressed(1_040);
                                    }

                                    // Case B: 3 prior 0x32 fails + earlier succeeded async 0x32 + sync 0x33 throws IOException (broken pipe) ->
                                    //         finally still outputs drained [Haptics32Ok] resetting streak to 0; sync Failed sets streak to 1 (NO false 1000ms backoff!).
                                    var (srvSyncB, isSyncB) = MakeTestPipeInputStream("Sync33FailAfterOk32");
                                    bool syncCaseB;
                                    using (srvSyncB)
                                    using (isSyncB)
                                    {
                                        BluetoothPacer.BtStreamBackoffPolicy sPolB = default;
                                        for (int i = 0; i < 3; i++) sPolB.RecordHaptics32Failed(2_000 + i * 10, out _);
                                        isSyncB.SetActiveSlotForTesting(0, 0x32, System.Threading.Tasks.Task.CompletedTask, submitTick: 2_030);
                                        srvSyncB.Dispose(); // Force real IOException on sync 0x33 WriteAsync
                                        bool threwIo = false;
                                        InputStream.BtStreamCompletionBatch drainedB = default;
                                        try { isSyncB.Write(pkt33, pkt33.Length, out drainedB); }
                                        catch (IOException) { threwIo = true; }
                                        sPolB.ApplyCompletions(in drainedB, 2_040, out _, out long drainedBackoffB);
                                        bool syncFailedHitBackoff = sPolB.RecordHaptics32Failed(2_040, out _);
                                        syncCaseB = threwIo && drainedB.Count == 1 && drainedB[0] == InputStream.BtCompletionKind.Haptics32Ok &&
                                                    drainedBackoffB == 0 && !syncFailedHitBackoff &&
                                                    !sPolB.IsHaptics32Suppressed(2_040) && sPolB.HapticsConsecutiveFails == 1;
                                    }
                                    b3Sync33AfterAsync32Ok = syncCaseA && syncCaseB;
                                }

                                // B3-R2c: Previous faulted exclusive sync write MUST NOT charge reqReportId (0x39)
                                var pkt39 = new byte[547]; pkt39[0] = 0x39;
                                is8.SetPendingExclusiveWriteForTesting(System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " prev-excl")), sinceTick: 2_500);
                                var rPrev = is8.TrySubmitBtStreamingWrite(pkt39, pkt39.Length, out _, out var cPrev, nowTickOverride: 2_520);
                                b3PrevExclIsolated = rPrev == InputStream.BtStreamWriteResult.Failed && !cPrev.HasAny;

                                // Alternating Queue (Queued must NOT emit Audio39Ok or reset streak) -> async fault -> Reap 4 times reaches 4s backoff
                                BluetoothPacer.BtStreamBackoffPolicy asyncPol = default;
                                long enteredBackoff = 0;
                                bool queuedNeverResetStreak = true;
                                for (int attempt = 0; attempt < 4; attempt++)
                                {
                                    long submitT = 3_000 + attempt * 50;
                                    int streakBefore = asyncPol.AudioConsecutiveFails;
                                    var qRes = is8.TrySubmitBtStreamingWrite(pkt39, pkt39.Length, out _, out var qBatch, nowTickOverride: submitT);
                                    asyncPol.ApplyCompletions(in qBatch, submitT, out _, out _);
                                    queuedNeverResetStreak &= qRes == InputStream.BtStreamWriteResult.Queued &&
                                                              qBatch.CountOf(InputStream.BtCompletionKind.Audio39Ok) == 0 &&
                                                              asyncPol.AudioConsecutiveFails == streakBefore;
                                    is8.SetActiveSlotForTesting(0, 0x39, System.Threading.Tasks.Task.FromException(new IOException(faultMarker + " repeat")), submitTick: submitT);
                                    var rRes = is8.TrySubmitBtStreamingWrite(pkt39, pkt39.Length, out _, out var rBatch, nowTickOverride: submitT + 20);
                                    if (rRes == InputStream.BtStreamWriteResult.Failed)
                                        asyncPol.ApplyCompletions(in rBatch, submitT + 20, out enteredBackoff, out _);
                                }
                                b3AlternatingTriggersBackoff = queuedNeverResetStreak &&
                                                               enteredBackoff == BluetoothPacer.BtStreamBackoffPolicy.AudioBackoffInitialMs &&
                                                               asyncPol.IsAudioSuppressed(3_200);
                            }
                        }

                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                        Check(closedBeforeReturn && settledOnClean && stuckBounded && unsettledOnWedged && unsettledTaskExposed &&
                              sharedRetireFlowOk &&
                              retiringReapedOk && retiringTripsAt1500 && retiringSticky &&
                              exclCancelReapedOk && exclCancelTripsAt1500 &&
                              pendingExclReapedOk && pendingExclTripsAt1500 &&
                              ordinaryCompletedNoCancel && ordinaryGracePreserved && ordinaryTripsAfterGrace && ordinaryNoDoubleCount &&
                              contendedNonBlocking &&
                              b3CrossReportClean && b3MixedOrderExact && b3CrossPollOrderExact && b3Sync33AfterAsync32Ok &&
                              b3PrevExclIsolated && b3AlternatingTriggersBackoff &&
                              Volatile.Read(ref unobserved) == 0,
                              $"InputStream retiring close settlement ({closedBeforeReturn}/{settledOnClean}/{unsettledOnWedged}), shared retire ({sharedRetireFlowOk}), live 1500ms breaker across all paths, and ordered per-slot async attribution ({b3CrossPollOrderExact}/{b3Sync33AfterAsync32Ok}) verified (unobserved={Volatile.Read(ref unobserved)})");
                    }
                    finally
                    {
                        System.Threading.Tasks.TaskScheduler.UnobservedTaskException -= onUnobserved;
                    }
                }

                // 6) BluetoothPacer.BtStreamBackoffPolicy state machine (B3-R2b authoritative cooldowns + B5 continuous stability & Busy neutrality)
                {
                    BluetoothPacer.BtStreamBackoffPolicy pol = default;
                    bool initClean = !pol.IsAudioSuppressed(0) && !pol.IsHaptics32Suppressed(0) && pol.AudioBackoffLevel == 0;

                    // 3 fails + 1 ok + 3 fails -> never suppresses 0x39
                    bool subThreshold = true;
                    for (int i = 0; i < 3; i++) subThreshold &= !pol.RecordAudio39Failed(100 + i * 20, out _);
                    pol.RecordAudio39Ok(200);
                    for (int i = 0; i < 3; i++) subThreshold &= !pol.RecordAudio39Failed(220 + i * 20, out _);
                    subThreshold &= !pol.IsAudioSuppressed(280);

                    // Busy is neutral on failure streak -> next fail is #4 -> 4s backoff!
                    pol.RecordAudio39Busy();
                    bool hit4sAfterBusy = pol.RecordAudio39Failed(1_000, out long b1) && b1 == 4_000 &&
                                          pol.IsAudioSuppressed(1_000) && pol.IsAudioSuppressed(4_999) && !pol.IsAudioSuppressed(5_000) &&
                                          pol.AudioBackoffLevel == 1;

                    // B3-R2b: Late in-flight 0x39 Ok OR Failed during active 4s cooldown MUST NOT cancel suppression, start stability, or advance streak/level!
                    pol.RecordAudio39Ok(1_050);
                    pol.RecordAudio39Failed(1_070, out long lateFailDuringCooldown);
                    bool audioCooldownAuthoritative = pol.IsAudioSuppressed(4_999) && !pol.IsAudioStableTracking &&
                                                      pol.AudioConsecutiveFails == 0 && pol.AudioBackoffLevel == 1 && lateFailDuringCooldown == 0;

                    // B5: 1 Ok after cooldown followed by 10s silence gap (>1000ms) + 1 Ok does NOT reset backoff level!
                    pol.RecordAudio39Ok(5_000);
                    pol.RecordAudio39Ok(15_500);
                    bool silenceGapNoReset = pol.AudioBackoffLevel == 1;

                    // B5: Busy interrupts active stability window without resetting or triggering failures
                    for (long t = 16_000; t <= 24_000; t += 500) pol.RecordAudio39Ok(t);
                    bool stillBefore10s = pol.AudioBackoffLevel == 1;
                    pol.RecordAudio39Busy();
                    bool busyInterrupted = !pol.IsAudioStableTracking && pol.AudioConsecutiveFails == 0;
                    pol.RecordAudio39Ok(24_500);
                    pol.RecordAudio39Ok(25_500);
                    bool busyPreventedReset = pol.AudioBackoffLevel == 1;

                    // Escalation: 4 fails from level 1 -> 8s (level 2), then 4 fails -> 15s cap, then 4 fails -> still 15s cap
                    bool hit8s = false, hit15s = false, hit15sCap = false;
                    long b2 = 0, b3 = 0, b4 = 0;
                    for (int i = 0; i < 4; i++) hit8s = pol.RecordAudio39Failed(26_000 + i * 20, out b2);
                    for (int i = 0; i < 4; i++) hit15s = pol.RecordAudio39Failed(40_000 + i * 20, out b3);
                    for (int i = 0; i < 4; i++) hit15sCap = pol.RecordAudio39Failed(60_000 + i * 20, out b4);
                    bool escalationOk = hit8s && b2 == 8_000 &&
                                        hit15s && b3 == 15_000 &&
                                        hit15sCap && b4 == 15_000 &&
                                        pol.IsAudioSuppressed(75_059) && !pol.IsAudioSuppressed(75_060) &&
                                        pol.AudioBackoffLevel == 2;

                    // Continuous uninterrupted 10s Ok (every 500ms <= 1000ms) resets level back to 0 (4s next)
                    pol.RecordAudio39Ok(80_000);
                    for (long t = 80_500; t <= 89_500; t += 500) pol.RecordAudio39Ok(t);
                    bool notResetAt9500 = pol.AudioBackoffLevel == 2;
                    pol.RecordAudio39Ok(90_000);
                    bool resetAt10000 = pol.AudioBackoffLevel == 0;
                    bool backTo4s = false;
                    long b5 = 0;
                    for (int i = 0; i < 4; i++) backTo4s = pol.RecordAudio39Failed(92_000 + i * 20, out b5);
                    backTo4s = backTo4s && b5 == 4_000;

                    // 0x32 haptics short backoff (4 consecutive fails -> 1000ms), authoritative until deadline (B3-R2b), independent from 0x39
                    bool hapIndependent = !pol.IsHaptics32Suppressed(92_100) && pol.IsAudioSuppressed(92_100);
                    bool hapSub3 = !pol.RecordHaptics32Failed(93_000, out _) &&
                                   !pol.RecordHaptics32Failed(93_010, out _) &&
                                   !pol.RecordHaptics32Failed(93_020, out _) &&
                                   !pol.IsHaptics32Suppressed(93_020);
                    bool hapHit1s = pol.RecordHaptics32Failed(93_030, out long bh) && bh == 1_000 &&
                                    pol.IsHaptics32Suppressed(93_030) && pol.IsHaptics32Suppressed(94_029) &&
                                    !pol.IsHaptics32Suppressed(94_030);
                    // Late 0x32 Ok during active 1000ms cooldown MUST NOT cancel suppression!
                    pol.RecordHaptics32Ok(93_500);
                    bool hapCooldownAuthoritative = pol.IsHaptics32Suppressed(93_500) && pol.IsHaptics32Suppressed(94_029);
                    // Ok after cooldown expiry clears cleanly without affecting active 0x39 backoff!
                    pol.RecordHaptics32Ok(94_030);
                    bool hapClearedAfterDeadline = !pol.IsHaptics32Suppressed(94_030) && pol.HapticsConsecutiveFails == 0 && pol.IsAudioSuppressed(94_030);

                    Check(initClean && subThreshold && hit4sAfterBusy && audioCooldownAuthoritative &&
                          silenceGapNoReset && stillBefore10s && busyInterrupted && busyPreventedReset && escalationOk &&
                          notResetAt9500 && resetAt10000 && backTo4s &&
                          hapIndependent && hapSub3 && hapHit1s && hapCooldownAuthoritative && hapClearedAfterDeadline,
                          "BluetoothPacer.BtStreamBackoffPolicy enforces authoritative cooldowns (late Ok/Failed ignored during suppression), 4s->8s->15s escalation, uninterrupted 10s reset, Busy neutrality, and independent 1000ms 0x32 backoff");
                }

                // Player LED (5 white LEDs) Battery indicator: mapping, BatteryStabilizer debounce, charging pulse,
                // USB & BT report encoding, game passthrough priority, JSON source-gen backward compat, and C-tier draft sync
                {
                    // 1) Exact 1..5 LED bucket mapping (5-bit mask 0x01..0x1F)
                    bool mapOk = PlayerLedBatteryController.LevelForBattery(-1) == 0 &&
                                 PlayerLedBatteryController.ComputeMask(-1, false, false, true) == -1 &&
                                 PlayerLedBatteryController.ComputeMask(0, false, false, true) == 0x01 &&
                                 PlayerLedBatteryController.ComputeMask(5, false, false, true) == 0x01 &&
                                 PlayerLedBatteryController.ComputeMask(15, false, false, true) == 0x01 &&
                                 PlayerLedBatteryController.ComputeMask(20, false, false, true) == 0x01 &&
                                 PlayerLedBatteryController.ComputeMask(21, false, false, true) == 0x03 &&
                                 PlayerLedBatteryController.ComputeMask(35, false, false, true) == 0x03 &&
                                 PlayerLedBatteryController.ComputeMask(40, false, false, true) == 0x03 &&
                                 PlayerLedBatteryController.ComputeMask(41, false, false, true) == 0x07 &&
                                 PlayerLedBatteryController.ComputeMask(55, false, false, true) == 0x07 &&
                                 PlayerLedBatteryController.ComputeMask(60, false, false, true) == 0x07 &&
                                 PlayerLedBatteryController.ComputeMask(61, false, false, true) == 0x0F &&
                                 PlayerLedBatteryController.ComputeMask(75, false, false, true) == 0x0F &&
                                 PlayerLedBatteryController.ComputeMask(80, false, false, true) == 0x0F &&
                                 PlayerLedBatteryController.ComputeMask(81, false, false, true) == 0x1F &&
                                 PlayerLedBatteryController.ComputeMask(85, false, false, true) == 0x1F &&
                                 PlayerLedBatteryController.ComputeMask(95, false, false, true) == 0x1F &&
                                 PlayerLedBatteryController.ComputeMask(100, false, true, true) == 0x1F &&
                                 // Charging pulses top LED (level-1 solid + level blinking); Full locks solid 0x1F
                                 PlayerLedBatteryController.ComputeMask(5, true, false, true) == 0x01 &&
                                 PlayerLedBatteryController.ComputeMask(5, true, false, false) == 0x00 &&
                                 PlayerLedBatteryController.ComputeMask(65, true, false, true) == 0x0F &&
                                 PlayerLedBatteryController.ComputeMask(65, true, false, false) == 0x07 &&
                                 PlayerLedBatteryController.ComputeMask(85, true, false, true) == 0x1F &&
                                 PlayerLedBatteryController.ComputeMask(85, true, false, false) == 0x0F &&
                                 PlayerLedBatteryController.ComputeMask(100, true, true, false) == 0x1F;
                    Check(mapOk, "PlayerLedBatteryController maps stabilized battery 0..100% cleanly to 1..5 LEDs (0x01..0x1F) with top-bar charging pulse and steady Full");

                    // 2) End-to-end BatteryStabilizer + PlayerLedBatteryController state machine
                    var stabLed = new BatteryStabilizer();
                    var ledCtrl = new PlayerLedBatteryController();
                    // Disabled by default -> no writes
                    bool offNoop = ledCtrl.Evaluate(false, 1, 75, false, false, 1000) == -1 && !ledCtrl.OwnsHardware;
                    // First valid reading at 75% discharging -> 0x0F immediately; duplicate ticks emit nothing
                    var (b0, c0) = stabLed.Observe(1, true, 75, false, 1000);
                    int m0 = ledCtrl.Evaluate(true, 1, b0, c0, false, 1000);
                    ledCtrl.MarkWritten(m0, true);
                    int mDup = ledCtrl.Evaluate(true, 1, b0, c0, false, 1200);
                    // Transient 75% -> 85% flicker (<4s) is debounced by BatteryStabilizer -> zero LED flicker
                    var (bJit, cJit) = stabLed.Observe(1, true, 85, false, 3000);
                    int mJit = ledCtrl.Evaluate(true, 1, bJit, cJit, false, 3000);
                    // Sustained 85% (>=4s) commits -> 5 LEDs (0x1F)
                    var (b5, c5) = stabLed.Observe(1, true, 85, false, 7000);
                    int m5 = ledCtrl.Evaluate(true, 1, b5, c5, false, 7000);
                    ledCtrl.MarkWritten(m5, true);
                    // Plugging in charger while steady 0x1F -> starts on low half-cycle (0x0F) immediately, then toggles 0x1F at +900ms
                    int mChg0 = ledCtrl.Evaluate(true, 1, 85, true, false, 8000);
                    ledCtrl.MarkWritten(mChg0, true);
                    int mChgMid = ledCtrl.Evaluate(true, 1, 85, true, false, 8899);
                    int mChg1 = ledCtrl.Evaluate(true, 1, 85, true, false, 8900);
                    ledCtrl.MarkWritten(mChg1, true);
                    int mChg2 = ledCtrl.Evaluate(true, 1, 85, true, false, 9800);
                    ledCtrl.MarkWritten(mChg2, true);
                    // BatteryFull locks solid 0x1F immediately and stops pulsing
                    int mFull = ledCtrl.Evaluate(true, 1, 100, false, true, 9900);
                    ledCtrl.MarkWritten(mFull, true);
                    int mFullSteady = ledCtrl.Evaluate(true, 1, 100, false, true, 12000);
                    // Write failure backs off 1000ms, then retries cleanly; InvalidateAfterLedReset waits 40ms then re-applies
                    ledCtrl.InvalidateAfterLedReset(12000);
                    int mWaitReset = ledCtrl.Evaluate(true, 1, 100, false, true, 12039);
                    int mAfterReset = ledCtrl.Evaluate(true, 1, 100, false, true, 12040);
                    ledCtrl.MarkWriteFailed(12040);
                    int mDuringBackoff = ledCtrl.Evaluate(true, 1, 100, false, true, 13039);
                    int mAfterBackoff = ledCtrl.Evaluate(true, 1, 100, false, true, 13040);
                    ledCtrl.MarkWritten(mAfterBackoff, true);
                    // Brief invalid (-1) reading preserves charging animation phase without flipping/resetting phase on recovery
                    var phaseCtrl = new PlayerLedBatteryController();
                    int ph0 = phaseCtrl.Evaluate(true, 1, 65, true, false, 1000); // high = 0x0F
                    phaseCtrl.MarkWritten(ph0, true);
                    int phDrop = phaseCtrl.Evaluate(true, 1, -1, false, false, 1400); // brief -1 -> no write, keep phase
                    int phRecoverSameHalf = phaseCtrl.Evaluate(true, 1, 65, true, false, 1500); // still in [1000,1900) high half -> no flip!
                    int phNextHalf = phaseCtrl.Evaluate(true, 1, 65, true, false, 1900); // crosses 900ms -> low = 0x07
                    // DeviceGeneration change resets controller state cleanly and re-emits immediately
                    int phNewGen = phaseCtrl.Evaluate(true, 2, 65, false, false, 1950);
                    // Delivery drop re-arms disable restore after 1000ms cooldown
                    var dropCtrl = new PlayerLedBatteryController();
                    int d0 = dropCtrl.Evaluate(true, 1, 75, false, false, 1000);
                    dropCtrl.MarkWritten(d0, true);
                    dropCtrl.MarkWritten(0x04, whileEnabled: false);
                    dropCtrl.InvalidateOnDeliveryDrop(2000, enabled: false, rearmDisableRestore: true);
                    bool dropRearmedWithCooldown = dropCtrl.OwnsHardware && dropCtrl.IsInCooldown(2500) &&
                                                   dropCtrl.Evaluate(false, 1, 75, false, false, 2999, restoreMaskOnDisable: 0x04) == -1 &&
                                                   !dropCtrl.IsInCooldown(3000) &&
                                                   dropCtrl.Evaluate(false, 1, 75, false, false, 3000, restoreMaskOnDisable: 0x04) == 0x04;
                    // Missing reading (-1) does not clobber LEDs; disabling restores game mask (0x04) even if battery is -1
                    int mUnknown = ledCtrl.Evaluate(true, 1, -1, false, false, 13100);
                    int mDisableRestore = ledCtrl.Evaluate(false, 1, -1, false, false, 13200, restoreMaskOnDisable: 0x04);
                    ledCtrl.MarkWritten(mDisableRestore, false);
                    int mAfterDisable = ledCtrl.Evaluate(false, 1, 85, false, false, 13300, restoreMaskOnDisable: 0x04);
                    Check(offNoop && m0 == 0x0F && mDup == -1 && mJit == -1 && m5 == 0x1F &&
                          mChg0 == 0x0F && mChgMid == -1 && mChg1 == 0x1F && mChg2 == 0x0F &&
                          mFull == 0x1F && mFullSteady == -1 &&
                          mWaitReset == -1 && mAfterReset == 0x1F &&
                          mDuringBackoff == -1 && mAfterBackoff == 0x1F &&
                          ph0 == 0x0F && phDrop == -1 && phRecoverSameHalf == -1 && phNextHalf == 0x07 && phNewGen == 0x0F &&
                          dropRearmedWithCooldown &&
                          mUnknown == -1 && mDisableRestore == 0x04 && !ledCtrl.OwnsHardware && mAfterDisable == -1,
                          "PlayerLedBatteryController debounces via BatteryStabilizer, pulses charging cleanly, preserves phase across brief -1, resets on devGen, backs off on write fail/drop/RELEASE_LEDS, and restores game mask on disable");

                    // 3) USB (48B) & BT (78B + CRC32) HID output report encoding
                    var usbLedPkt = Reports.Make(bt: false, seq: 0, new Profile(), 0, light: false, triggers: false, vibration: false, playerLeds: 0x1F);
                    var btLedPkt = Reports.Make(bt: true, seq: 3, new Profile { Light = 1 }, 0, light: true, triggers: false, vibration: false, playerLeds: 0x0F);
                    var defLedPkt = Reports.Make(bt: false, seq: 0, new Profile(), 0, light: false, triggers: false, vibration: false);
                    uint btLedCrc = BinaryPrimitives.ReadUInt32LittleEndian(btLedPkt.AsSpan(74, 4));
                    bool pktOk = usbLedPkt.Length == 48 && usbLedPkt[0] == 0x02 && usbLedPkt[2] == 0x10 && usbLedPkt[44] == 0x1F &&
                                 btLedPkt.Length == 78 && btLedPkt[0] == 0x31 && btLedPkt[1] == 0x30 && btLedPkt[4] == 0x14 && btLedPkt[46] == 0x0F &&
                                 btLedPkt[47] == 26 && btLedPkt[48] == 110 && btLedPkt[49] == 255 &&
                                 btLedCrc == Reports.Crc(0xa2, btLedPkt.AsSpan(0, 74)) &&
                                 defLedPkt[2] == 0x00 && defLedPkt[44] == 0x00;
                    Check(pktOk, "Reports.Make encodes 5-bit player LED mask in USB 0x02 (body[43], valid_flag1=0x10) and BT 0x31 with valid 0xA2 CRC32 while leaving default packets untouched");

                    // 4) Game passthrough priority (USB & BT): overridePlayerLeds strips game 0x10 & 0x08 while preserving game RGB lightbar
                    var gameMixed = new byte[47];
                    gameMixed[0] = 0x0C; // triggers
                    gameMixed[1] = 0x1C; // RGB (0x04) + RELEASE_LEDS (0x08) + player LEDs (0x10)
                    gameMixed[10] = 0x21; gameMixed[21] = 0x21;
                    gameMixed[43] = 0x04; // Player 1 center LED
                    gameMixed[44] = 0xAA; gameMixed[45] = 0x55; gameMixed[46] = 0xCC; // Game RGB
                    var gameOnlyPlayer = new byte[47];
                    gameOnlyPlayer[1] = 0x10;
                    gameOnlyPlayer[43] = 0x0A;

                    var usbOv = new byte[47];
                    var btOv = new byte[47];
                    var btOnlyPlayerOv = new byte[47];
                    bool usbKeepRgb = Reports.TryPrepareUsbPassthroughBody47(usbOv, gameMixed, 100, overrideLight: false, overridePlayerLeds: true) &&
                                      usbOv[0] == 0x0C && usbOv[1] == 0x04 && usbOv[43] == 0x00 &&
                                      usbOv[44] == 0xAA && usbOv[45] == 0x55 && usbOv[46] == 0xCC;
                    bool usbDropOnlyPlayer = !Reports.TryPrepareUsbPassthroughBody47(usbOv, gameOnlyPlayer, 100, overridePlayerLeds: true);
                    Reports.PreparePassthroughBody47(btOv, gameMixed, 100, voiceCoilActive: true, overrideLight: false, overridePlayerLeds: true);
                    bool btKeepRgb = btOv[0] == 0x0C && (btOv[1] & 0x1C) == 0x04 && (btOv[1] & 0x40) != 0 &&
                                     btOv[43] == 0x00 && btOv[44] == 0xAA && btOv[45] == 0x55 && btOv[46] == 0xCC;
                    Reports.PreparePassthroughBody47(btOnlyPlayerOv, gameOnlyPlayer, 100, voiceCoilActive: true, overridePlayerLeds: true);
                    bool btDropOnlyPlayer = btOnlyPlayerOv[0] == 0 && btOnlyPlayerOv[1] == 0 && btOnlyPlayerOv[38] == 0 && btOnlyPlayerOv[43] == 0;
                    Check(usbKeepRgb && usbDropOnlyPlayer && btKeepRgb && btDropOnlyPlayer,
                          "USB & BT passthrough overridePlayerLeds strips game 0x10/0x08 without clobbering game RGB lightbar or resurrecting empty packets");

                    // 4b) BT delivery sync classification, RELEASE_LEDS/player-LED structural split, atomic disable handoff,
                    //     standalone BT init failure isolation, and restore-then-Reset cleanup invariants
                    var rgbOnly47 = new byte[47]; rgbOnly47[1] = 0x44; rgbOnly47[44] = 0x11;
                    var plOnly47 = new byte[47]; plOnly47[1] = 0x10; plOnly47[43] = 0x0F;
                    var relAndPl47 = new byte[47]; relAndPl47[1] = 0x18; relAndPl47[38] = 0x02; relAndPl47[41] = 0x02; relAndPl47[43] = 0x0F;
                    var relAndZeroPl47 = new byte[47]; relAndZeroPl47[1] = 0x18; relAndZeroPl47[43] = 0x00;
                    var defSplit47 = new byte[47];
                    bool syncClassOk = BluetoothPacer.IsCosmeticRgbOnlyState47(rgbOnly47) &&
                                       BluetoothPacer.ShouldDeferToOddTick47(rgbOnly47) &&
                                       !BluetoothPacer.IsCosmeticRgbOnlyState47(plOnly47) &&
                                       BluetoothPacer.ShouldDeferToOddTick47(plOnly47) &&
                                       !BluetoothPacer.IsCosmeticRgbOnlyState47(relAndPl47) &&
                                       !BluetoothPacer.ShouldDeferToOddTick47(relAndPl47);
                    bool splitNonZero = BluetoothPacer.SplitReleaseLedsAndNonZeroPlayerLed(relAndPl47, defSplit47) &&
                                        relAndPl47[1] == 0x08 && relAndPl47[43] == 0x00 &&
                                        defSplit47[1] == 0x10 && defSplit47[43] == 0x0F;
                    // B1: Newer RELEASE_LEDS (0x08) without 0x10 MUST supersede older pending OR deferred player LED mask (no resurrection!),
                    //     while older 0x08 -> newer 0x10 preserves both so SplitReleaseLedsAndNonZeroPlayerLed orders 0x08 then 0x10.
                    var olderPl47 = new byte[47]; olderPl47[1] = 0x10; olderPl47[43] = 0x04;
                    var newerRelOnly47 = new byte[47]; newerRelOnly47[1] = 0x08;
                    BluetoothPacer.MergeStateBody47(olderPl47, newerRelOnly47);
                    bool newerRelSupersedesOlderPl = olderPl47[1] == 0x08 && olderPl47[43] == 0x00;
                    var olderRel47 = new byte[47]; olderRel47[1] = 0x08;
                    var newerPl47 = new byte[47]; newerPl47[1] = 0x10; newerPl47[43] = 0x0F;
                    BluetoothPacer.MergeStateBody47(olderRel47, newerPl47);
                    bool olderRelThenNewerPlKept = olderRel47[1] == 0x18 && olderRel47[43] == 0x0F;
                    var pendingRel47 = new byte[47]; pendingRel47[1] = 0x08;
                    bool hasPendingRel = true;
                    BluetoothPacer.RequeueFailedState47(pendingRel47, ref hasPendingRel, defSplit47);
                    bool deferredSupersededByNewerRel = hasPendingRel && pendingRel47[1] == 0x08 && pendingRel47[43] == 0x00;
                    // Requeue deferred underneath a newer player LED mask -> newer mask wins!
                    var newerPending47 = new byte[47]; newerPending47[1] = 0x10; newerPending47[43] = 0x1F;
                    bool hasNewerPending = true;
                    BluetoothPacer.RequeueFailedState47(newerPending47, ref hasNewerPending, defSplit47);
                    bool newerWinsAfterSplit = hasNewerPending && newerPending47[1] == 0x10 && newerPending47[43] == 0x1F;
                    bool noSplitZero = !BluetoothPacer.SplitReleaseLedsAndNonZeroPlayerLed(relAndZeroPl47, defSplit47) &&
                                       relAndZeroPl47[1] == 0x18;
                    // Atomic direct02 restore handoff: never overwrites a newer pending game 0x10, restores cached 0x04 when empty,
                    // and revalidates allowNonZeroRestore under direct02Gate so a 0x00 -> 0x04 race before BT LIGHT_OUT defers cleanly!
                    var d02Pending = new byte[47];
                    bool d02Has = false;
                    bool d02DeferredPreInit = !Engine.TryQueueDirect02PlayerLedRestoreLocked(d02Pending, ref d02Has, lastGamePlayerLeds: 0x04, allowNonZeroRestore: false, out int rDef, out bool injDef) &&
                                              !injDef && !d02Has && rDef == 0x04;
                    bool d02ZeroAllowedPreInit = Engine.TryQueueDirect02PlayerLedRestoreLocked(d02Pending, ref d02Has, lastGamePlayerLeds: 0x00, allowNonZeroRestore: false, out int rZero, out bool injZero) &&
                                                 injZero && d02Has && rZero == 0x00;
                    Array.Clear(d02Pending); d02Has = false;
                    bool d02CommittedEmpty = Engine.TryQueueDirect02PlayerLedRestoreLocked(d02Pending, ref d02Has, lastGamePlayerLeds: 0x04, allowNonZeroRestore: true, out int rEmpty, out bool inj1);
                    bool restoreIntoEmptyOk = d02DeferredPreInit && d02ZeroAllowedPreInit && d02CommittedEmpty &&
                                              inj1 && d02Has && rEmpty == 0x04 && d02Pending[1] == 0x10 && d02Pending[43] == 0x04;
                    // Newer game 0x0A arrives before flush -> overwrites injected 0x04 via MergeStateBody47
                    var newerGame02 = new byte[47]; newerGame02[1] = 0x10; newerGame02[43] = 0x0A;
                    BluetoothPacer.MergeStateBody47(d02Pending, newerGame02);
                    bool d02PendingPreInitDefer = !Engine.TryQueueDirect02PlayerLedRestoreLocked(d02Pending, ref d02Has, lastGamePlayerLeds: 0x04, allowNonZeroRestore: false, out int rPendDef, out bool injPendDef) &&
                                                  !injPendDef && rPendDef == 0x0A;
                    bool d02NewerOk = Engine.TryQueueDirect02PlayerLedRestoreLocked(d02Pending, ref d02Has, lastGamePlayerLeds: 0x04, allowNonZeroRestore: true, out int rNewerAlready, out bool inj2);
                    bool newerGamePreserved = d02PendingPreInitDefer && d02NewerOk && !inj2 && rNewerAlready == 0x0A && d02Pending[43] == 0x0A;
                    // Round 4 B1: Default-off BT passthrough with cached non-zero game mask MUST NOT repeatedly refresh UpdateConfig
                    bool btRefreshClean = !Engine.ShouldRefreshBtPacerConfig(false, false, false, holdPlayerLedOverride: false, prevPlayerLedOverrideActive: false) &&
                                          Engine.ShouldRefreshBtPacerConfig(false, false, false, holdPlayerLedOverride: false, prevPlayerLedOverrideActive: true) &&
                                          Engine.ShouldRefreshBtPacerConfig(false, false, false, holdPlayerLedOverride: true, prevPlayerLedOverrideActive: false);
                    // Standalone BT LIGHT_OUT init decision helper (zero-alloc, independent of shared feedbackError/feedback)
                    bool initGateOk =
                        !Engine.ShouldAttemptBtStartupLightbarInit(false, false, true, startupReady: false, 1000, 0) &&
                        Engine.ShouldAttemptBtStartupLightbarInit(false, false, true, startupReady: true, 4000, 0) &&
                        !Engine.ShouldAttemptBtStartupLightbarInit(false, false, true, startupReady: true, 4500, 5000) &&
                        Engine.ShouldAttemptBtStartupLightbarInit(false, false, true, startupReady: true, 5000, 5000) &&
                        !Engine.ShouldAttemptBtStartupLightbarInit(true, true, true, startupReady: true, 5000, 0);
                    // B2 & B3 + Round 3 B1/B2:
                    // - Failed direct release during a non-live profile switch keeps NeedsLightbarReleaseForHandoff armed
                    //   so RELEASE_LEDS retries after 1000ms backoff and then hands off the restored game mask cleanly.
                    // - Pre-init Bluetooth disable with a suppressed non-zero game mask defers handoff until LIGHT_OUT succeeds,
                    //   and a newer game release-only 0x08 arriving during startup wait cancels the pending restoration!
                    bool b2b3PolicyOk =
                        Engine.ShouldDeferPlayerLedDisableHandoff(lit: true, lightSetting: 0) &&
                        !Engine.ShouldDeferPlayerLedDisableHandoff(lit: false, lightSetting: 0) &&
                        !Engine.ShouldDeferPlayerLedDisableHandoff(lit: true, lightSetting: 1) &&
                        Engine.ShouldDeferPlayerLedDisableHandoff(lit: false, lightSetting: 0, btLightbarInitDone: false, hasPendingNonZeroRestore: true) &&
                        !Engine.ShouldDeferPlayerLedDisableHandoff(lit: false, lightSetting: 0, btLightbarInitDone: false, hasPendingNonZeroRestore: false) &&
                        !Engine.ShouldDeferPlayerLedDisableHandoff(lit: false, lightSetting: 0, btLightbarInitDone: true, hasPendingNonZeroRestore: true) &&
                        Engine.NeedsPlayerLedDisableHandoff(enabled: false, ownsHardware: false, suppressedGamePlayerLed: true) &&
                        Engine.NeedsPlayerLedDisableHandoff(enabled: false, ownsHardware: true, suppressedGamePlayerLed: false) &&
                        !Engine.NeedsPlayerLedDisableHandoff(enabled: false, ownsHardware: false, suppressedGamePlayerLed: false) &&
                        !Engine.NeedsPlayerLedDisableHandoff(enabled: true, ownsHardware: true, suppressedGamePlayerLed: true);

                    // Multi-tick state-transition verification for Round 3 B1 (failed direct release -> backoff -> retry -> handoff)
                    bool simLit = true, simOwns = true, simFbErr = false, simPendingFb = false;
                    long simLastFb = -100;
                    int simReleaseTries = 0;
                    var simD02 = new byte[47];
                    bool simD02Has = false;
                    bool simHandoffDone = false;
                    foreach (var (tickMs, isChange) in new (long, bool)[] { (0, true), (16, false), (500, false), (1001, false), (1017, false) })
                    {
                        bool deferNow = Engine.ShouldDeferPlayerLedDisableHandoff(simLit, 0, btLightbarInitDone: true, hasPendingNonZeroRestore: true);
                        if (!simHandoffDone && Engine.NeedsPlayerLedDisableHandoff(false, simOwns, false) && !deferNow &&
                            Engine.TryQueueDirect02PlayerLedRestoreLocked(simD02, ref simD02Has, 0x04, allowNonZeroRestore: true, out _, out _))
                        {
                            simOwns = false;
                            simHandoffDone = true;
                        }
                        bool needRel = Engine.NeedsLightbarReleaseForHandoff(simLit, 0, false, simOwns, false);
                        bool ledNow = (isChange || simPendingFb || needRel) && simLit;
                        if (ledNow && (!simFbErr || tickMs - simLastFb > 1000))
                        {
                            simReleaseTries++;
                            bool writeOk = simReleaseTries >= 2; // first release fails transiently, second succeeds after 1000ms
                            simLastFb = tickMs;
                            if (writeOk) { simLit = false; simFbErr = false; simPendingFb = true; }
                            else { simFbErr = true; if (needRel) simPendingFb = true; }
                        }
                        else if (needRel)
                        {
                            simPendingFb = true;
                        }
                    }
                    bool failedReleaseRecoveryOk = simReleaseTries == 2 && !simLit && simHandoffDone && simD02Has && simD02[1] == 0x10 && simD02[43] == 0x04;

                    // Multi-tick state-transition verification for Round 3 B2 (BT startup disable -> defer until LIGHT_OUT -> restore, + cancel on game 0x08)
                    bool btInitDone = false;
                    long btRetry = 0;
                    int btInitCount = 0;
                    bool btSuppressed = true;
                    int btCachedMask = 0x04;
                    bool btDeferBeforeReady = Engine.ShouldDeferPlayerLedDisableHandoff(false, 0, btInitDone, btCachedMask > 0);
                    bool btAttemptBeforeReady = Engine.ShouldAttemptBtStartupLightbarInit(btInitDone, false, btSuppressed && btCachedMask > 0, startupReady: false, 1500, btRetry);
                    bool btAttemptAtReady = Engine.ShouldAttemptBtStartupLightbarInit(btInitDone, false, btSuppressed && btCachedMask > 0, startupReady: true, 3600, btRetry);
                    if (btAttemptAtReady) { btInitCount++; btInitDone = true; }
                    bool btCanRestoreAfterInit = !Engine.ShouldDeferPlayerLedDisableHandoff(false, 0, btInitDone, btCachedMask > 0) &&
                                                 Engine.NeedsPlayerLedDisableHandoff(false, false, btSuppressed);
                    // If game sends release-only 0x08 while still waiting for startup, pending restoration is cancelled
                    bool btCancelOnGameRel = !Engine.NeedsPlayerLedDisableHandoff(false, false, suppressedGamePlayerLed: false) &&
                                             !Engine.ShouldDeferPlayerLedDisableHandoff(false, 0, btLightbarInitDone: false, hasPendingNonZeroRestore: false);
                    bool btPreInitRestoreOk = btDeferBeforeReady && !btAttemptBeforeReady && btAttemptAtReady && btInitCount == 1 && btCanRestoreAfterInit && btCancelOnGameRel;

                    // Restore-then-Reset cleanup: even after OwnsHardware=false and direct02TouchedLight=false, playerLedTouched=true forces 0x00 clear on Reset
                    bool resetCleanupOk = Engine.ResolveResetPlayerLeds(false, false, false, false) == -1 &&
                                          Engine.ResolveResetPlayerLeds(false, true, false, false) == 0 &&
                                          Engine.ResolveResetPlayerLeds(true, false, false, false) == 0 &&
                                          Engine.ResolveResetPlayerLeds(false, false, true, false) == 0;
                    Check(syncClassOk && splitNonZero && newerRelSupersedesOlderPl && olderRelThenNewerPlKept &&
                          deferredSupersededByNewerRel && newerWinsAfterSplit && noSplitZero &&
                          restoreIntoEmptyOk && newerGamePreserved && btRefreshClean && initGateOk && b2b3PolicyOk &&
                          failedReleaseRecoveryOk && btPreInitRestoreOk && resetCleanupOk,
                          "BT player LED sync policy, RELEASE_LEDS/0x10 precedence & split, atomic direct02 restore handoff, failed-release retry, pre-init BT LIGHT_OUT restore gate, and restore-then-Reset cleanup invariants hold");

                    // 4c) Live BluetoothPacer named-pipe integration test:
                    //     (a) combined RELEASE_LEDS (0x08) + non-zero player LEDs (0x10, 0x0F) emits 2 ordered packets on the wire (0x08 first, then 0x10=0x0F)
                    //     (b) startup disable before any battery write restores suppressed game 0x04; back-to-back concurrent handoff + newer game 0x0A ends at 0x0A;
                    //         newer game release-only 0x08 supersedes older 0x10 without resurrection
                    //     (c) broken-pipe retry exhaustion on a 0x10 update increments PlayerLedDropGen
                    {
                        string pipeName = $"DualFusion-BtPacerPlayerLed-{Guid.NewGuid():N}";
                        using var srv = new System.IO.Pipes.NamedPipeServerStream(pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
                        var connTask = srv.WaitForConnectionAsync();
                        using var cli = new FileStream(@"\\.\pipe\" + pipeName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                        Check(connTask.Wait(1500), "BtPacerPlayerLed pipe connected");
                        using var btIs = new InputStream(cli, isBt: true, maxOutputReportLength: 547);
                        using var pacer = new BluetoothPacer(btIs, null, new NoopOpusEncoder(), new NoopOpusDecoder());

                        static bool ReadExactPacket(Stream s, byte[] buf, int count, int timeoutMs = 2000)
                        {
                            int off = 0;
                            var deadline = Environment.TickCount64 + timeoutMs;
                            while (off < count)
                            {
                                int rem = (int)Math.Max(1, deadline - Environment.TickCount64);
                                var t = s.ReadAsync(buf, off, count - off);
                                if (!t.Wait(rem))
                                {
                                    _ = t.ContinueWith(static x => _ = x.Exception, System.Threading.Tasks.TaskScheduler.Default);
                                    return false;
                                }
                                int got = t.Result;
                                if (got <= 0) return false;
                                off += got;
                            }
                            return true;
                        }

                        // (a) Enqueue a combined 0x08 | 0x10 (0x0F) custom 0x31 -> must split on wire: pkt1=0x08(0x00), pkt2=0x10(0x0F)
                        // Note: InputStream pads BT exclusive writes to MaxOutputReportLength (547 bytes).
                        var combined31 = Reports.Make(bt: true, seq: 0, new Profile { Light = 0 }, 0, light: true, triggers: false, vibration: false, playerLeds: 0x0F);
                        var rx1 = new byte[547];
                        var rx2 = new byte[547];
                        pacer.EnqueueCustomState31(combined31);
                        bool gotSplit1 = ReadExactPacket(srv, rx1, 547);
                        bool gotSplit2 = ReadExactPacket(srv, rx2, 547);
                        bool wireSplitOk = gotSplit1 && gotSplit2 &&
                                           rx1[0] == 0x31 && rx1[4] == 0x08 && rx1[46] == 0x00 &&
                                           rx2[0] == 0x31 && rx2[4] == 0x10 && rx2[46] == 0x0F;

                        // (b1) Disable during startup before any battery write + atomic TOCTOU revalidation under stateGate:
                        //      overridePlayerLeds=true suppresses game 0x00 then game 0x04; calling TryDisable with
                        //      allowNonZeroRestore=false MUST return false (preserving override & suppression, emitting nothing);
                        //      once allowNonZeroRestore=true (after LIGHT_OUT), emits 0x04 and clears suppression!
                        pacer.UpdateConfig(new Profile { PlayerLedBattery = true }, hidHideActive: true, micMuted: false, overridePlayerLeds: true);
                        var game00 = new byte[47]; game00[1] = 0x10; game00[43] = 0x00;
                        pacer.EnqueueStatePassthrough(game00);
                        var game04 = new byte[47]; game04[1] = 0x10; game04[43] = 0x04;
                        pacer.EnqueueStatePassthrough(game04);
                        bool suppressed04 = pacer.HasSuppressedGamePlayerLed && pacer.LastGamePlayerLeds == 0x04;
                        bool blockedPreInit = !pacer.TryDisablePlayerLedOverrideAndRestore(allowNonZeroRestore: false, out int preInitMask) &&
                                              preInitMask == 0x04 && pacer.HasSuppressedGamePlayerLed;
                        bool committedAfterInit = pacer.TryDisablePlayerLedOverrideAndRestore(allowNonZeroRestore: true, out int restoredMask);
                        bool clearedSuppressed = !pacer.HasSuppressedGamePlayerLed;
                        var rxRestore = new byte[547];
                        bool gotRestore = ReadExactPacket(srv, rxRestore, 547);
                        bool startupRestoreOk = suppressed04 && blockedPreInit && committedAfterInit && restoredMask == 0x04 && clearedSuppressed &&
                                                gotRestore && rxRestore[0] == 0x31 && rxRestore[4] == 0x10 && rxRestore[46] == 0x04;

                        // (b2) Back-to-back concurrent handoff race: override=true caches 0x04, disable+restore AND immediately submit
                        //      newer game 0x0A WITHOUT waiting to read pipe -> either coalesced [0x0A] or ordered [0x04, 0x0A], final MUST be 0x0A!
                        pacer.UpdateConfig(new Profile { PlayerLedBattery = true }, hidHideActive: true, micMuted: false, overridePlayerLeds: true);
                        pacer.EnqueueStatePassthrough(game04);
                        pacer.TryDisablePlayerLedOverrideAndRestore(allowNonZeroRestore: true, out _);
                        var game0A = new byte[47]; game0A[1] = 0x10; game0A[43] = 0x0A;
                        pacer.EnqueueStatePassthrough(game0A);
                        var rxRace = new byte[547];
                        bool raceFinal0A = false;
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            if (!ReadExactPacket(srv, rxRace, 547, timeoutMs: 1200)) break;
                            if (rxRace[0] == 0x31 && rxRace[4] == 0x10 && rxRace[46] == 0x0A) { raceFinal0A = true; break; }
                        }

                        // (b3) Newer game release-only (0x08) arrives right after 0x10 -> emits 0x08 (b[43]==0x00) and never resurrects 0x0A
                        var gameRel08 = new byte[47]; gameRel08[1] = 0x08;
                        pacer.EnqueueStatePassthrough(gameRel08);
                        var rxRel = new byte[547];
                        bool gotRel = ReadExactPacket(srv, rxRel, 547);
                        bool noExtraResurrect = !ReadExactPacket(srv, new byte[547], 547, timeoutMs: 80);
                        bool gameRelOk = gotRel && rxRel[0] == 0x31 && rxRel[4] == 0x08 && rxRel[46] == 0x00 &&
                                         pacer.LastGamePlayerLeds == -1 && noExtraResurrect;

                        // (c) Break pipe -> enqueue 0x10 player LED update -> 5 retries exhaust -> PlayerLedDropGen increments
                        int dropBefore = pacer.PlayerLedDropGen;
                        srv.Disconnect();
                        var drop31 = Reports.Make(bt: true, seq: 1, new Profile(), 0, light: false, triggers: false, vibration: false, playerLeds: 0x1F);
                        pacer.EnqueueCustomState31(drop31);
                        bool dropSignaled = SpinWait.SpinUntil(() => pacer.PlayerLedDropGen > dropBefore, 3000);
                        Check(wireSplitOk && startupRestoreOk && raceFinal0A && gameRelOk && dropSignaled,
                              $"Live BluetoothPacer pipe test verifies wire-ordered RELEASE_LEDS->0x10 split ({wireSplitOk}), startup suppressed restore ({startupRestoreOk}), concurrent newer-game race ({raceFinal0A}), game release no-resurrection ({gameRelOk}), and PlayerLedDropGen ({dropSignaled})");
                    }

                    // 5) JSON Source Generation backward compatibility (single profile + whole profiles.json) + C-tier live ProfileDraftSession sync
                    var legacyProfile = Profile.FromSingleJson("{\"Mode\":1,\"Rumble\":75,\"Light\":2}");
                    string tempProfilesJson = Path.Combine(Path.GetTempPath(), $"dualfusion-legacy-profiles-{Guid.NewGuid():N}.json");
                    bool legacyFileOk = false;
                    try
                    {
                        File.WriteAllText(tempProfilesJson, "{\"Auto\":true,\"KeepRunning\":false,\"Profiles\":[{\"Exe\":\"\",\"Mode\":1,\"Rumble\":80,\"Light\":1}]}");
                        var loadedLegacy = Settings.Load(tempProfilesJson);
                        legacyFileOk = loadedLegacy.Profiles.Count == 1 && !loadedLegacy.Profiles[0].PlayerLedBattery && loadedLegacy.Profiles[0].Light == 1;
                        loadedLegacy.Profiles[0].PlayerLedBattery = true;
                        loadedLegacy.Save(tempProfilesJson);
                        var reloaded = Settings.Load(tempProfilesJson);
                        legacyFileOk = legacyFileOk && reloaded.Profiles[0].PlayerLedBattery;
                    }
                    finally
                    {
                        try { File.Delete(tempProfilesJson); } catch { }
                        try { File.Delete(tempProfilesJson + ".bak"); } catch { }
                    }
                    var ledProfile = new Profile { Mode = OutputMode.DS5, Light = 1, PlayerLedBattery = true };
                    var rtProfile = Profile.FromSingleJson(ledProfile.ToSingleJson());
                    var baseProf = new Profile { Mode = OutputMode.XInput, Left = 8, PlayerLedBattery = false };
                    var ledOnlyDelta = baseProf.Copy() with { PlayerLedBattery = true };
                    bool sameMapDiffContent = baseProf.SameMappingAs(ledOnlyDelta) && !baseProf.ContentEquals(ledOnlyDelta);
                    var ledDraft = new ProfileDraftSession();
                    ledDraft.Bind(baseProf);
                    ledDraft.Working.Left = 14; // dirty B-tier edit
                    baseProf.PlayerLedBattery = true; // C-tier live toggle
                    ledDraft.SyncLiveFieldsFrom(baseProf);
                    bool draftSyncOk = ledDraft.IsDirty && ledDraft.DirtyCount == 1 &&
                                       ledDraft.Working.Left == 14 && ledDraft.Working.PlayerLedBattery && ledDraft.Baseline.PlayerLedBattery;
                    ledDraft.Discard();
                    bool discardPreservedLive = !ledDraft.IsDirty && ledDraft.Working.Left == 8 && ledDraft.Working.PlayerLedBattery;
                    Check(!legacyProfile.PlayerLedBattery && legacyFileOk && rtProfile.PlayerLedBattery &&
                          sameMapDiffContent && draftSyncOk && discardPreservedLive,
                          "Profile.PlayerLedBattery defaults false for legacy single & whole-file profiles.json, round-trips via CoreJsonContext/ProfilesJsonContext, and syncs as a C-tier live field without dirtying drafts");

                    {
                        // 6) DS5 -> XInput fallback trigger preservation + FooterNotice classification, startupWarning clearing, & dismissal state machine
                    var fbTrig = new TriggerPair(true, new TriggerSetting(TriggerStyle.Weapon, 20, 75, 15), new TriggerSetting(TriggerStyle.Weapon, 20, 75, 15));
                    var ds5NativeEff = new Profile { Mode = OutputMode.DS5, TriggerEffects = fbTrig, Resistance = 2, OverrideNativeTriggers = false }.Effective(true, false, fbTrig);
                    var ds5FallbackXbox = ds5NativeEff.WithFallbackMode(OutputMode.XInput);
                    var ds5OverrideEff = new Profile { Mode = OutputMode.DS5, TriggerEffects = fbTrig, OverrideNativeTriggers = true }.Effective(true, false, fbTrig);
                    var ds5OverrideFb = ds5OverrideEff.WithFallbackMode(OutputMode.XInput);
                    var splitBtDs5 = new Profile { Mode = OutputMode.Direct, BluetoothMode = OutputMode.DS5 };
                    Check(ds5NativeEff.Adaptive == null && ds5NativeEff.Resistance == 0 &&
                          ds5FallbackXbox.Mode == OutputMode.XInput && ds5FallbackXbox.Adaptive == fbTrig && ds5FallbackXbox.Resistance == 2 &&
                          ds5OverrideFb.Mode == OutputMode.XInput && ds5OverrideFb.Adaptive == fbTrig &&
                          !splitBtDs5.VirtualFor(false) && splitBtDs5.VirtualFor(true),
                          "WithFallbackMode restores manual Adaptive/Resistance when DS5 falls back to XInput, and VirtualFor resolves per-transport virtuality");

                    // Pure-HID DS5 without optional USB/IP -> OptionalFeature (never "功能未就绪"),
                    // while arbitrary USB/IP faults & compound pure-HID+audio faults MUST stay real faults (M1)
                    var pureHidBtZh = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: FooterNoticeEvaluator.PureHidBtZh,
                        CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    var pureHidUsbEn = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: FooterNoticeEvaluator.PureHidUsbEn,
                        CommittedMode: OutputMode.DS5, IsBluetooth: false, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    var genericUsbipFault = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "USB/IP 驱动安装后未就绪，请检查设备管理器",
                        CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    var compoundPureHidAudioFault = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: FooterNoticeEvaluator.PureHidUsbZh + " 音频：实体声卡不可用",
                        CommittedMode: OutputMode.DS5, IsBluetooth: false, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    // HidHide Steam allowlist / busy -> Generic (never "功能未就绪")
                    var steamAllowZh = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "HidHide 白名单包含 Steam，请在 HidHide 中移除 Steam 避免双输入。",
                        CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    var hidBusyEn = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "HidHide is busy; re-verifying soon.",
                        CommittedMode: OutputMode.DS5, IsBluetooth: false, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    // Paused or already-active DS5 with empty warning -> None (never false "功能未就绪")
                    var pausedDs5 = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "", CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: false, IsStoreBuild: false,
                        IsPaused: true, OutputActive: false, ActiveMode: OutputMode.Direct));
                    var activeDs5 = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "", CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: false, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    // Genuine DS5 admin prerequisite / fallback / missing HidHide -> StoreDs5Admin or DriverSetup
                    var storeAdmin = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "", CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: false, IsStoreBuild: true,
                        IsPaused: false, OutputActive: false, ActiveMode: OutputMode.Direct));
                    var desktopAdmin = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "", CommittedMode: OutputMode.DSE, IsBluetooth: false, IsElevated: false, IsStoreBuild: false,
                        IsPaused: false, OutputActive: false, ActiveMode: OutputMode.Direct));
                    var storeFallback = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "DS5 不可用，已切至 XInput。请检查驱动与管理员权限。",
                        CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: false, IsStoreBuild: true,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.XInput));
                    var desktopFallback = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "DS5 不可用，已切至 XInput。请检查驱动与管理员权限。",
                        CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: false, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.XInput));
                    var missingHidHide = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "未接管 · HidHide 未加载，请安装后重新插拔手柄。",
                        CommittedMode: OutputMode.DS5, IsBluetooth: false, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    var audioNotice = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "虚拟手柄声卡当前为 2 声道，请在声音控制面板改为四声道以启用完整触觉",
                        CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    var saveNotice = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(
                        Warning: "保存配置失败：磁盘已满",
                        CommittedMode: OutputMode.DS5, IsBluetooth: true, IsElevated: true, IsStoreBuild: false,
                        IsPaused: false, OutputActive: true, ActiveMode: OutputMode.DS5));
                    Check(pureHidBtZh.Kind == FooterNoticeKind.OptionalFeature && pureHidUsbEn.Kind == FooterNoticeKind.OptionalFeature &&
                          genericUsbipFault.Kind == FooterNoticeKind.DriverSetup &&
                          compoundPureHidAudioFault.Kind != FooterNoticeKind.OptionalFeature &&
                          steamAllowZh.Kind == FooterNoticeKind.Generic && hidBusyEn.Kind == FooterNoticeKind.Generic &&
                          pausedDs5.Kind == FooterNoticeKind.None && activeDs5.Kind == FooterNoticeKind.None &&
                          storeAdmin.Kind == FooterNoticeKind.StoreDs5Admin && desktopAdmin.Kind == FooterNoticeKind.DriverSetup &&
                          storeFallback.Kind == FooterNoticeKind.StoreDs5Admin && desktopFallback.Kind == FooterNoticeKind.DriverSetup &&
                          missingHidHide.Kind == FooterNoticeKind.DriverSetup &&
                          audioNotice.Kind == FooterNoticeKind.Audio && saveNotice.Kind == FooterNoticeKind.SaveError,
                          "FooterNoticeEvaluator strictly classifies exact pure-HID advisories vs real USB/IP & compound faults, HidHide advisories, paused/active DS5, Store/Desktop admin prerequisites, audio, and save errors");

                    // B2: Never clear unrecovered HidHide startup warning when Manage is disabled or takeover is unverified;
                    // clear ONLY on verified Takeover.Recover() or verified active cloaked session with empty FilterWarning.
                    Check(!FooterNoticeEvaluator.ShouldClearStartupWarning("无法恢复 HidHide 规则", recoveredByTakeover: false, managedActive: false, outputActive: false, filterWarningEmpty: true) &&
                          !FooterNoticeEvaluator.ShouldClearStartupWarning("无法恢复 HidHide 规则", recoveredByTakeover: false, managedActive: true, outputActive: false, filterWarningEmpty: true) &&
                          !FooterNoticeEvaluator.ShouldClearStartupWarning("无法恢复 HidHide 规则", recoveredByTakeover: false, managedActive: true, outputActive: true, filterWarningEmpty: false) &&
                          FooterNoticeEvaluator.ShouldClearStartupWarning("无法恢复 HidHide 规则", recoveredByTakeover: false, managedActive: true, outputActive: true, filterWarningEmpty: true) &&
                          FooterNoticeEvaluator.ShouldClearStartupWarning("无法恢复 HidHide 规则", recoveredByTakeover: true, managedActive: false, outputActive: false, filterWarningEmpty: false) &&
                          !FooterNoticeEvaluator.ShouldClearStartupWarning("", recoveredByTakeover: true, managedActive: true, outputActive: true, filterWarningEmpty: true),
                          "ShouldClearStartupWarning preserves unrecovered startup warning when cloaking is off or unverified, clearing only after explicit Takeover.Recover() or verified active cloaking");

                    // B2-R2: Engine-serialized takeover recovery boundary refuses execution while filter is active,
                    // stopping, or quiescing (preserving the pending request without racing), consumes on failed attempt
                    // without clearing startupWarning, and sets monotonic recoveredFlag only after verified recovery.
                    int recReq = 1, recDone = 0, recCalls = 0;
                    bool blockedActive = Engine.TryServiceTakeoverRecovery(ref recReq, ref recDone, filterActive: true, stopping: false, quiescing: false, () => { recCalls++; return true; });
                    bool blockedStopping = Engine.TryServiceTakeoverRecovery(ref recReq, ref recDone, filterActive: false, stopping: true, quiescing: false, () => { recCalls++; return true; });
                    bool blockedQuiescing = Engine.TryServiceTakeoverRecovery(ref recReq, ref recDone, filterActive: false, stopping: false, quiescing: true, () => { recCalls++; return true; });
                    bool stillPendingAfterGates = recReq == 1 && recDone == 0 && recCalls == 0;
                    bool failedAttempt = Engine.TryServiceTakeoverRecovery(ref recReq, ref recDone, filterActive: false, stopping: false, quiescing: false, () => { recCalls++; return false; });
                    bool staysUncleanAfterFail = !failedAttempt && recReq == 0 && recDone == 0 && recCalls == 1 &&
                        !FooterNoticeEvaluator.ShouldClearStartupWarning("无法恢复 HidHide 规则", recoveredByTakeover: recDone != 0, managedActive: false, outputActive: false, filterWarningEmpty: true);
                    recReq = 1;
                    bool okAttempt = Engine.TryServiceTakeoverRecovery(ref recReq, ref recDone, filterActive: false, stopping: false, quiescing: false, () => { recCalls++; return true; });
                    bool clearedAfterSuccess = okAttempt && recReq == 0 && recDone == 1 && recCalls == 2 &&
                        FooterNoticeEvaluator.ShouldClearStartupWarning("无法恢复 HidHide 规则", recoveredByTakeover: recDone != 0, managedActive: false, outputActive: false, filterWarningEmpty: false);
                    bool idleNoop = !Engine.TryServiceTakeoverRecovery(ref recReq, ref recDone, filterActive: false, stopping: false, quiescing: false, () => { recCalls++; return true; }) && recCalls == 2;
                    Check(!blockedActive && !blockedStopping && !blockedQuiescing && stillPendingAfterGates &&
                          staysUncleanAfterFail && clearedAfterSuccess && idleNoop,
                          "Engine.TryServiceTakeoverRecovery enforces serialized non-active/non-stopping/non-quiescing boundary and only marks recovery after Takeover.Recover() succeeds");

                    // B1: Real warning / filterWarning / btAudioWarning ALWAYS outrank pure-HID optional advisory,
                    // and dismissing pure-HID optional advisory MUST NOT suppress a subsequent HidHide failure.
                    string pureOpt = FooterNoticeEvaluator.PureHidBtZh;
                    string hidFailMsg = "未接管 · HidHide 规则发生变化，请重新连接。";
                    string audioFailMsg = "音频：实体声卡不可用";
                    var b1State = new FooterNoticeDismissState();
                    string effStep1 = FooterNoticeEvaluator.ResolveEffectiveWarning("", "", "", pureOpt);
                    var decStep1 = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(effStep1, OutputMode.DS5, true, true, false, false, true, OutputMode.DS5));
                    b1State.Dismiss(new FooterNoticeDismissKey(decStep1.Kind, decStep1.Message, OutputMode.DS5, true, 7));
                    bool optDismissed = b1State.ReconcileAndCheckSuppressed(decStep1.Kind, decStep1.Message, OutputMode.DS5, true, 7);
                    string effStep2 = FooterNoticeEvaluator.ResolveEffectiveWarning("", hidFailMsg, "", pureOpt);
                    var decStep2 = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(effStep2, OutputMode.DS5, true, true, false, false, true, OutputMode.DS5));
                    bool hidFailVisible = !b1State.ReconcileAndCheckSuppressed(decStep2.Kind, decStep2.Message, OutputMode.DS5, true, 7);
                    string effStep3 = FooterNoticeEvaluator.ResolveEffectiveWarning(audioFailMsg, hidFailMsg, "", pureOpt);
                    var decStep3 = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(effStep3, OutputMode.DS5, true, true, false, false, true, OutputMode.DS5));
                    string effStep4 = FooterNoticeEvaluator.ResolveEffectiveWarning("", "", "", pureOpt);
                    var decStep4 = FooterNoticeEvaluator.Evaluate(new FooterNoticeInput(effStep4, OutputMode.DS5, true, true, false, false, true, OutputMode.DS5));
                    bool optReappearedAfterRecovery = !b1State.ReconcileAndCheckSuppressed(decStep4.Kind, decStep4.Message, OutputMode.DS5, true, 7);
                    Check(effStep1 == pureOpt && decStep1.Kind == FooterNoticeKind.OptionalFeature && optDismissed &&
                          effStep2 == hidFailMsg && decStep2.Kind == FooterNoticeKind.DriverSetup && hidFailVisible &&
                          effStep3 == audioFailMsg && decStep3.Kind == FooterNoticeKind.Audio &&
                          effStep4 == pureOpt && decStep4.Kind == FooterNoticeKind.OptionalFeature && optReappearedAfterRecovery,
                          "Pure-HID optional advisory yields to real HidHide/audio faults and never masks real failures even after user dismissal");

                    var dismissState = new FooterNoticeDismissState();
                    var key1 = new FooterNoticeDismissKey(FooterNoticeKind.DriverSetup, "DS5 不可用，已切至 XInput。", OutputMode.DS5, true, 1);
                    dismissState.Dismiss(key1);
                    bool staysSuppressed = dismissState.ReconcileAndCheckSuppressed(key1.Kind, key1.Message, key1.CommittedMode, key1.IsBluetooth, key1.DeviceGeneration);
                    bool rearmsOnNewMsg = !dismissState.ReconcileAndCheckSuppressed(FooterNoticeKind.DriverSetup, "未接管 · HidHide 未加载", OutputMode.DS5, true, 1);
                    dismissState.Dismiss(key1);
                    bool rearmsOnMode = !dismissState.ReconcileAndCheckSuppressed(key1.Kind, key1.Message, OutputMode.DSE, true, 1);
                    dismissState.Dismiss(key1);
                    bool rearmsOnReplug = !dismissState.ReconcileAndCheckSuppressed(key1.Kind, key1.Message, OutputMode.DS5, true, 2);
                    dismissState.Dismiss(key1);
                    bool clearsOnHealthy = !dismissState.ReconcileAndCheckSuppressed(FooterNoticeKind.None, "", OutputMode.DS5, true, 1) && !dismissState.HasDismissed;
                    bool rearmsAfterHealthy = !dismissState.ReconcileAndCheckSuppressed(key1.Kind, key1.Message, key1.CommittedMode, key1.IsBluetooth, key1.DeviceGeneration);
                    dismissState.Dismiss(key1);
                    dismissState.Reset();
                    bool rearmsOnReset = !dismissState.ReconcileAndCheckSuppressed(key1.Kind, key1.Message, key1.CommittedMode, key1.IsBluetooth, key1.DeviceGeneration);
                    Check(staysSuppressed && rearmsOnNewMsg && rearmsOnMode && rearmsOnReplug && clearsOnHealthy && rearmsAfterHealthy && rearmsOnReset,
                          "FooterNoticeDismissState suppresses identical notices and cleanly re-arms on new message, mode switch, device replug, recovery, or explicit reset");
                    }

                    // ---- Single-Key -> Multi-Button Gamepad Combo (e.g. R1 -> ↓+X Hollow Knight down-slash) ----
                    {
                        // 1) Encoding, deduplication, canonicalization, negative sentinel (-1) safety, opposing-direction & max-4 validation, ToggleMask, and bilingual formatting
                        int downX = GamepadCombo.Pack(GamepadCombo.TargetDpadDown, GamepadCombo.TargetX);
                        int downXDup = GamepadCombo.Pack(GamepadCombo.TargetX, GamepadCombo.TargetDpadDown, GamepadCombo.TargetDpadDown);
                        int stickDownX = GamepadCombo.Pack(GamepadCombo.TargetStickDown, GamepadCombo.TargetX);
                        int fourKey = GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetLB, GamepadCombo.TargetDpadDown, GamepadCombo.TargetA);
                        bool okSingle = GamepadCombo.TryPack([GamepadCombo.TargetX], out int canonicalSingle);
                        bool okEmpty = GamepadCombo.TryPack([], out int canonicalEmpty);
                        bool badSingleExt = GamepadCombo.TryPack([GamepadCombo.TargetStickDown], out _);
                        bool badOppDpadV = GamepadCombo.TryPack([GamepadCombo.TargetDpadUp, GamepadCombo.TargetDpadDown], out _);
                        bool badOppDpadH = GamepadCombo.TryPack([GamepadCombo.TargetDpadLeft, GamepadCombo.TargetDpadRight], out _);
                        bool badOppStickV = GamepadCombo.TryPack([GamepadCombo.TargetStickUp, GamepadCombo.TargetStickDown], out _);
                        bool badOppStickH = GamepadCombo.TryPack([GamepadCombo.TargetStickLeft, GamepadCombo.TargetStickRight], out _);
                        bool badFiveKeys = GamepadCombo.TryPack([1, 2, 3, 4, 5], out _);
                        bool badNegative = GamepadCombo.IsValid(-1, allowInherit: false);
                        bool okInherit = GamepadCombo.IsValid(-1, allowInherit: true);
                        bool inheritNotCombo = !GamepadCombo.IsCombo(-1) && GamepadCombo.MaskOf(-1) == 0 && GamepadCombo.Count(-1) == 0 &&
                                               !GamepadCombo.IsCombo(int.MinValue) && GamepadCombo.MaskOf(int.MinValue) == 0;
                        bool badOneBitCombo = GamepadCombo.IsValid(GamepadCombo.ComboFlag | (1 << 3));
                        bool badBit0Combo = GamepadCombo.IsValid(GamepadCombo.ComboFlag | 1 | (1 << 3));
                        bool badOutOfRangeBit = GamepadCombo.IsValid(GamepadCombo.ComboFlag | (1 << 23) | (1 << 3));
                        bool badSignBitCombo = GamepadCombo.IsValid(unchecked((int)0x8100_0048));

                        // ToggleMask: opposing direction auto-swaps cleanly & max-4 cap rejects 5th button
                        int comboToggleMask = 0;
                        bool ct1 = GamepadCombo.ToggleMask(comboToggleMask, GamepadCombo.TargetDpadUp, out comboToggleMask);
                        bool ct2 = GamepadCombo.ToggleMask(comboToggleMask, GamepadCombo.TargetDpadDown, out comboToggleMask); // replaces Up with Down
                        bool ct3 = GamepadCombo.ToggleMask(comboToggleMask, GamepadCombo.TargetX, out comboToggleMask);
                        bool ct4 = GamepadCombo.ToggleMask(comboToggleMask, GamepadCombo.TargetLT, out comboToggleMask);
                        bool ct5 = GamepadCombo.ToggleMask(comboToggleMask, GamepadCombo.TargetRB, out comboToggleMask);
                        bool ct6 = GamepadCombo.ToggleMask(comboToggleMask, GamepadCombo.TargetY, out int comboToggleAfter5); // 5th key rejected
                        bool toggleSwapOk = ct1 && ct2 && ct3 && ct4 && ct5 && !ct6 && comboToggleAfter5 == comboToggleMask
                            && (comboToggleMask & (1 << GamepadCombo.TargetDpadUp)) == 0
                            && (comboToggleMask & (1 << GamepadCombo.TargetDpadDown)) != 0
                            && GamepadCombo.FromMask(comboToggleMask) == GamepadCombo.Pack(15, 12, 6, 3);

                        var prevComboLang = L.Current;
                        L.Set(AppLanguage.ZhCn);
                        string zhXboxFmt = GamepadCombo.Format(downX, OutputMode.XInput);
                        string zhXboxShort = GamepadCombo.ShortFormat(downX, OutputMode.XInput);
                        string zhDs5Fmt = GamepadCombo.Format(downX, OutputMode.DS5);
                        string zhStickShort = GamepadCombo.ShortFormat(stickDownX, OutputMode.XInput);
                        string zhNegShort = GamepadCombo.ShortFormat(-1, OutputMode.XInput);
                        L.Set(AppLanguage.EnUs);
                        string enDs5Fmt = GamepadCombo.Format(GamepadCombo.Pack(GamepadCombo.TargetDpadDown, GamepadCombo.TargetA), OutputMode.DS5);
                        L.Set(prevComboLang);

                        Check(GamepadCombo.IsCombo(downX) && downX == downXDup && GamepadCombo.Count(downX) == 2 &&
                              GamepadCombo.IsValid(fourKey) && GamepadCombo.Count(fourKey) == 4 &&
                              okSingle && canonicalSingle == GamepadCombo.TargetX && !GamepadCombo.IsCombo(canonicalSingle) &&
                              okEmpty && canonicalEmpty == 0 &&
                              !badSingleExt && !badOppDpadV && !badOppDpadH && !badOppStickV && !badOppStickH && !badFiveKeys &&
                              !badNegative && okInherit && inheritNotCombo && !badOneBitCombo && !badBit0Combo && !badOutOfRangeBit && !badSignBitCombo &&
                              toggleSwapOk &&
                              zhXboxFmt == "↓ + X" && zhXboxShort == "↓+X" && zhDs5Fmt == "↓ + □" &&
                              zhStickShort == "L↓+X" && zhNegShort == "不输出" && enDs5Fmt == "↓ + ×",
                              "GamepadCombo validates encoding, deduplication, canonicalization, -1 sentinel safety, opposing-direction & max-4 guards, ToggleMask, and Xbox/Sony formatting");

                        // 2) JSON SourceGen round-trip (single profile + full Settings.Load/Save profiles.json) + backward compatibility + corrupt combo rejection + ProfileDraftSession merge/discard
                        var comboProf = new Profile { Mode = OutputMode.XInput, Shift = 11, HoldMs = 300, TouchSwipe = true };
                        comboProf.Keys[11] = downX;          // R1 -> ↓ + X
                        comboProf.Keys[21] = stickDownX;     // DSE L Paddle -> L↓ + X
                        comboProf.Alternate[11] = fourKey;   // Shift(L1)+R1 -> LT + LB + ↓ + A
                        comboProf.Hold[11] = GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetB);
                        comboProf.Chords.Add(new ChordBinding(12, 13, GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetRT), 0));
                        comboProf.TouchSwipeTargets[1] = downX;
                        string comboJson = comboProf.ToSingleJson();
                        var comboLoaded = Profile.FromSingleJson(comboJson);
                        var legacyNoCombo = Profile.FromSingleJson("{\"Mode\":1,\"Keys\":[3,1,2,4,5,6,7,8,9,10,11,12,13,14,15,16,17,9,0,0,0,0,0,0,0]}");
                        bool corruptSingleThrew = false;
                        try
                        {
                            int badCombo = GamepadCombo.ComboFlag | (1 << GamepadCombo.TargetDpadUp) | (1 << GamepadCombo.TargetDpadDown);
                            Profile.FromSingleJson($"{{\"Keys\":[{badCombo},1,2,4,5,6,7,8,9,10,11,12,13,14,15,16,17,9,0,0,0,0,0,0,0]}}");
                        }
                        catch (InvalidDataException) { corruptSingleThrew = true; }

                        // Full Settings.Load / Settings.Save profiles.json round-trip + corrupt combo file rejection
                        string comboSettingsPath = Path.Combine(Path.GetTempPath(), $"dualfusion-combo-settings-{Guid.NewGuid():N}.json");
                        bool fullSettingsRoundTripOk = false;
                        bool corruptFileRejected = false;
                        try
                        {
                            var comboSettings = new Settings { Profiles = [comboProf.Copy()] };
                            comboSettings.Save(comboSettingsPath);
                            var loadedComboSettings = Settings.Load(comboSettingsPath);
                            fullSettingsRoundTripOk = loadedComboSettings.Profiles.Count == 1
                                && loadedComboSettings.Profiles[0].ContentEquals(comboProf)
                                && loadedComboSettings.Profiles[0].Keys[11] == downX
                                && loadedComboSettings.Profiles[0].Alternate[11] == fourKey
                                && loadedComboSettings.Profiles[0].TouchSwipeTargets[1] == downX;

                            int badFiveCombo = GamepadCombo.ComboFlag | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5);
                            File.WriteAllText(comboSettingsPath,
                                $"{{\"Auto\":true,\"KeepRunning\":false,\"Profiles\":[{{\"Exe\":\"\",\"Mode\":1,\"Keys\":[{badFiveCombo},1,2,4,5,6,7,8,9,10,11,12,13,14,15,16,17,9,0,0,0,0,0,0,0]}}]}}");
                            try { Settings.Load(comboSettingsPath); }
                            catch (InvalidDataException) { corruptFileRejected = true; }
                        }
                        finally
                        {
                            try { File.Delete(comboSettingsPath); } catch { }
                            try { File.Delete(comboSettingsPath + ".bak"); } catch { }
                        }

                        var cBase = new Profile { Mode = OutputMode.XInput };
                        var cDraft = new ProfileDraftSession();
                        cDraft.Bind(cBase);
                        cDraft.Working.Keys[11] = downX;
                        cDraft.Working.Alternate[11] = stickDownX;
                        cDraft.Working.Hold[11] = fourKey;
                        cDraft.Working.Chords.Add(new ChordBinding(12, 13, downX, 0));
                        cDraft.Working.TouchSwipeTargets[0] = downX;
                        int dirtyComboCount = cDraft.DirtyCount;
                        cDraft.MergeInto(cBase);
                        bool draftComboMerged = dirtyComboCount >= 3 && !cDraft.IsDirty &&
                                                cBase.Keys[11] == downX && cBase.Alternate[11] == stickDownX &&
                                                cBase.Hold[11] == fourKey && cBase.Chords.Count == 1 &&
                                                cBase.Chords[0].TargetGamepad == downX && cBase.TouchSwipeTargets[0] == downX;
                        // Draft Discard reverts dirty combo edits while preserving committed baseline combos
                        cDraft.Working.Keys[11] = GamepadCombo.TargetRB;
                        cDraft.Working.Alternate[11] = -1;
                        bool draftDirtyBeforeDiscard = cDraft.IsDirty;
                        cDraft.Discard();
                        bool draftComboDiscarded = draftDirtyBeforeDiscard && !cDraft.IsDirty &&
                                                   cDraft.Working.Keys[11] == downX && cDraft.Working.Alternate[11] == stickDownX;
                        Check(comboLoaded.ContentEquals(comboProf) && comboLoaded.Keys[11] == downX &&
                              comboLoaded.Alternate[11] == fourKey && comboLoaded.Chords[0].TargetGamepad == GamepadCombo.Pack(15, 16) &&
                              legacyNoCombo.Keys[11] == 12 && corruptSingleThrew &&
                              fullSettingsRoundTripOk && corruptFileRejected &&
                              draftComboMerged && draftComboDiscarded,
                              "GamepadCombo round-trips via single JSON & full Settings.Load/Save, preserves legacy JSON, rejects corrupt combos, and supports ProfileDraftSession merge/discard");

                        // 3) Hollow Knight R1 -> ↓+X & DSE Paddle -> L↓+X across Xbox / XboxOneGip / DS5 / DS4 + TouchpadClick + radial stick normalization
                        var neutralF = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false);
                        var hkProf = new Profile { Mode = OutputMode.XInput };
                        hkProf.Keys[11] = downX;      // R1 -> D-Pad ↓ + X (0x0002 | 0x4000 = 0x4002)
                        hkProf.Keys[21] = stickDownX; // DSE Left Paddle -> L-Stick ↓ + X
                        var hkMap = new Mapper();
                        var hkOut = hkMap.Apply(neutralF with { Bits = 1 << 11 }, hkProf, 0.004);
                        var hkRel = hkMap.Apply(neutralF, hkProf, 0.004);
                        Span<byte> gip15 = stackalloc byte[15];
                        XboxOneGip.PackState15(gip15, hkOut);
                        bool gipOk = gip15[0] == 0x40 && gip15[1] == 0x02; // X + D-Pad Down

                        // DS5 & DS4 Sony report bit verification (including TouchpadClick in combo)
                        var ds5Prof = new Profile { Mode = OutputMode.DS5 };
                        ds5Prof.Keys[11] = GamepadCombo.Pack(GamepadCombo.TargetDpadDown, GamepadCombo.TargetX, GamepadCombo.TargetLT, GamepadCombo.TargetTouchClick);
                        var ds5Out = hkMap.Apply(neutralF with { Bits = 1 << 11 }, ds5Prof, 0.004);
                        Span<byte> ds5Rpt = stackalloc byte[63];
                        Span<byte> ds4Rpt = stackalloc byte[63];
                        SonyReport.Pack(ds5Rpt, ds5Out, ReadOnlySpan<byte>.Empty, edge: false, sequence: 1, touch: ds5Out.TouchClick);
                        SonyReport.PackDs4Ex(ds4Rpt, ds5Out, ReadOnlySpan<byte>.Empty, counter: 1, touch: ds5Out.TouchClick);
                        bool ds5Ok = ds5Out.TouchClick && ds5Out.LT == 255 &&
                                     ds5Rpt[4] == 255 && (ds5Rpt[7] & 0x0F) == 4 && (ds5Rpt[7] & 0x10) != 0 && (ds5Rpt[8] & 0x04) != 0 && (ds5Rpt[9] & 0x02) != 0;
                        bool ds4Ok = ds4Rpt[7] == 255 && (ds4Rpt[4] & 0x0F) == 4 && (ds4Rpt[4] & 0x10) != 0 && (ds4Rpt[5] & 0x04) != 0 && (ds4Rpt[6] & 0x02) != 0;

                        // Compare physical-stick baseline vs blended DSE Paddle (L↓+X) + physical LX=230 & LX=255 (unit-circle normalized) and exact baseline restoration on release
                        var physStickBase = hkMap.Apply(neutralF with { LX = 230 }, hkProf, 0.004);
                        var paddleOut = hkMap.Apply(neutralF with { Bits = 1 << 21, LX = 230 }, hkProf, 0.004);
                        var paddleMaxX = hkMap.Apply(neutralF with { Bits = 1 << 21, LX = 255 }, hkProf, 0.004);
                        var paddleRel = hkMap.Apply(neutralF with { LX = 230 }, hkProf, 0.004);
                        double blendMag = Math.Sqrt((double)paddleOut.LX * paddleOut.LX + (double)paddleOut.LY * paddleOut.LY);
                        bool blendNormOk = paddleOut.Buttons == 0x4000 && paddleOut.LX > 15000 && paddleOut.LY < -22000 && blendMag <= 32768.0 &&
                                           Math.Abs(paddleMaxX.LX - 23170) <= 2 && Math.Abs(paddleMaxX.LY + 23170) <= 2 &&
                                           paddleRel.Buttons == 0 && paddleRel.LX == physStickBase.LX && paddleRel.LY == physStickBase.LY;
                        Check(hkOut.Buttons == 0x4002 && hkRel.Buttons == 0 && gipOk && ds5Ok && ds4Ok && blendNormOk,
                              "GamepadCombo R1 -> ↓+X and DSE Paddle -> L↓+X emit exact bits on Xbox, XboxOneGip, DS5, and DS4 with radial normalization and exact physical stick baseline restoration");

                        // 4) Multi-source shared targets, cross-source opposing D-Pad SOCD consistency & opposing-stick cancellation: ZERO premature release, ZERO stuck keys
                        var shareProf = new Profile { Mode = OutputMode.XInput };
                        shareProf.Keys[11] = downX;                                                        // R1 -> ↓ + X
                        shareProf.Keys[10] = GamepadCombo.Pack(GamepadCombo.TargetDpadDown, GamepadCombo.TargetB); // L1 -> ↓ + B
                        shareProf.Keys[13] = GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetX);       // R3 -> LT + X
                        shareProf.Keys[19] = GamepadCombo.Pack(GamepadCombo.TargetStickDown, GamepadCombo.TargetX);// FnL -> L↓ + X
                        shareProf.Keys[20] = GamepadCombo.Pack(GamepadCombo.TargetStickUp, GamepadCombo.TargetY);  // FnR -> L↑ + Y
                        shareProf.Keys[22] = GamepadCombo.Pack(GamepadCombo.TargetStickDown, GamepadCombo.TargetStickRight, GamepadCombo.TargetA); // R Paddle -> diag L↓+L→+A
                        var shareMap = new Mapper();
                        // Hold D-Pad ↓ (5) + R1 (11) -> release R1 -> ↓ must remain held -> release ↓ -> 0
                        var s1 = shareMap.Apply(neutralF with { Bits = (1 << 5) | (1 << 11) }, shareProf, 0.004);
                        var s2 = shareMap.Apply(neutralF with { Bits = 1 << 5 }, shareProf, 0.004);
                        var s3 = shareMap.Apply(neutralF, shareProf, 0.004);
                        // Hold R1 (↓+X) + L1 (↓+B) -> release R1 -> ↓+B stays -> release L1 -> 0
                        var s4 = shareMap.Apply(neutralF with { Bits = (1 << 11) | (1 << 10) }, shareProf, 0.004);
                        var s5 = shareMap.Apply(neutralF with { Bits = 1 << 10 }, shareProf, 0.004);
                        var s6 = shareMap.Apply(neutralF, shareProf, 0.004);
                        // Cross-source opposing D-Pad SOCD: physical ↑ (4) + R1 (↓+X) cancels ↑+↓ to neutral while keeping X identically on Xbox/GIP/Sony
                        var socdBoth = shareMap.Apply(neutralF with { Bits = (1 << 4) | (1 << 11) }, shareProf, 0.004);
                        Span<byte> socdGip = stackalloc byte[15];
                        XboxOneGip.PackState15(socdGip, socdBoth);
                        ushort socdSonyBtn = SonyReport.Buttons(socdBoth);
                        var socdOnlyR1 = shareMap.Apply(neutralF with { Bits = 1 << 11 }, shareProf, 0.004);
                        var socdOnlyUp = shareMap.Apply(neutralF with { Bits = 1 << 4 }, shareProf, 0.004);
                        bool socdOk = socdBoth.Buttons == 0x4000 && socdGip[0] == 0x40 && socdGip[1] == 0x00 &&
                                      (socdSonyBtn & 0x0F) == 8 && (socdSonyBtn & 0x10) != 0 &&
                                      socdOnlyR1.Buttons == 0x4002 && socdOnlyUp.Buttons == 0x0001;
                        // Shared trigger: physical L2 half-pull (140) + R3 (LT+X) -> LT=255 -> release R3 -> LT follows L2 -> release L2 -> 0
                        var s7 = shareMap.Apply(neutralF with { Bits = (1 << 14) | (1 << 13), LT = 140 }, shareProf, 0.004);
                        var s8 = shareMap.Apply(neutralF with { Bits = 1 << 14, LT = 140 }, shareProf, 0.004);
                        var s9 = shareMap.Apply(neutralF, shareProf, 0.004);
                        // Opposing Left Stick combos (FnL=L↓+X + FnR=L↑+Y) cancel Y axis cleanly to 0 while keeping X+Y; releasing FnR restores L↓
                        var s10 = shareMap.Apply(neutralF with { Bits = (1 << 19) | (1 << 20) }, shareProf, 0.004);
                        var s11 = shareMap.Apply(neutralF with { Bits = 1 << 19 }, shareProf, 0.004);
                        var s12 = shareMap.Apply(neutralF, shareProf, 0.004);
                        // Diagonal Left Stick combo normalizes cleanly onto unit circle
                        var s13 = shareMap.Apply(neutralF with { Bits = 1 << 22 }, shareProf, 0.004);
                        Check(s1.Buttons == 0x4002 && s2.Buttons == 0x0002 && s3.Buttons == 0 &&
                              s4.Buttons == 0x6002 && s5.Buttons == 0x2002 && s6.Buttons == 0 &&
                              socdOk &&
                              s7.LT == 255 && s7.Buttons == 0x4000 && s8.LT > 100 && s8.LT < 200 && s8.Buttons == 0 && s9.LT == 0 &&
                              s10.LY == 0 && s10.Buttons == 0xC000 && s11.LY == -32767 && s11.Buttons == 0x4000 && s12.LY == 0 && s12.Buttons == 0 &&
                              s13.Buttons == 0x1000 && Math.Abs(s13.LX - 23170) <= 2 && Math.Abs(s13.LY + 23170) <= 2,
                              "Multi-source shared targets, overlapping combos, cross-source D-Pad SOCD, analog trigger sharing, opposing stick cancellation, and diagonal normalization never drop active keys or stick");

                        // 5) Exact analog trigger threshold boundary, Turbo + combo, Shift layer switch, Hold/Tap + combo, Chords + TouchSwipe + ResetTransientState(preserveFingerLock, suppressHeldOnResume)
                        var advProf = new Profile { Mode = OutputMode.XInput, Shift = 11, HoldMs = 300, TurboMask = 1 << 10, TurboHz = 10, TouchSwipe = true };
                        advProf.Keys[14] = downX;          // L2 analog trigger -> ↓+X (deadzone 3%: LT=131 -> v=127 OFF; LT=132 -> v=128 ON)
                        advProf.Keys[10] = downX;
                        advProf.Keys[11] = 12;             // R1 normal -> RB
                        advProf.Alternate[11] = downX;     // Shift(L1)+R1 -> ↓+X
                        advProf.Hold[11] = GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetB); // R1 hold -> LT+B
                        advProf.Chords.Add(new ChordBinding(12, 13, GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetRT), 0));
                        advProf.TouchSwipeTargets[1] = downX; // Swipe Down -> ↓+X

                        // Exact analog trigger threshold boundary check (TriggerValue(131,3)=127 < 128 vs TriggerValue(132,3)=128 >= 128)
                        var advMap = new Mapper();
                        var ltJustBelow = advMap.Apply(neutralF with { Bits = 1 << 14, LT = 131 }, advProf, 0.004);
                        var ltExactOn = advMap.Apply(neutralF with { Bits = 1 << 14, LT = 132 }, advProf, 0.004);
                        var ltOff = advMap.Apply(neutralF, advProf, 0.004);

                        // Turbo + combo lockstep pulsing + shared physical ↓ stays solid during Turbo OFF phase
                        var turboProf = new Profile { Mode = OutputMode.XInput, TurboMask = 1 << 11, TurboHz = 10 };
                        turboProf.Keys[11] = downX;
                        var turboMap = new Mapper();
                        var tOn = turboMap.Apply(neutralF with { Bits = 1 << 11 }, turboProf, 0.060);              // phase 0.000 < 0.050 -> ON
                        var tOff = turboMap.Apply(neutralF with { Bits = 1 << 11 }, turboProf, 0.020);             // phase 0.060 >= 0.050 -> OFF
                        var tOffShared = turboMap.Apply(neutralF with { Bits = (1 << 11) | (1 << 5) }, turboProf, 0.005); // phase 0.080 OFF, physical ↓ still held
                        var tRel = turboMap.Apply(neutralF, turboProf, 0.004);

                        // Shift layer combo release order (release Shift while still holding R1 -> clean transition to normal RB, no stuck ↓+X)
                        var shiftProf = new Profile { Mode = OutputMode.XInput, Shift = 11 }; // Shift = L1 (bit 10)
                        shiftProf.Keys[11] = 12;          // R1 normal = RB (0x0200)
                        shiftProf.Alternate[11] = downX;  // Shift+R1 = ↓+X (0x4002)
                        var shiftMap = new Mapper();
                        var shCombo = shiftMap.Apply(neutralF with { Bits = (1 << 10) | (1 << 11) }, shiftProf, 0.004);
                        var shDropShift = shiftMap.Apply(neutralF with { Bits = 1 << 11 }, shiftProf, 0.004);
                        var shDropAll = shiftMap.Apply(neutralF, shiftProf, 0.004);

                        // Hold/Tap with combo on BOTH normal tap (↓+X) and hold (LT+B) + ResetTransientState(preserveFingerLock, suppressHeldOnResume)
                        var htProf = new Profile { Mode = OutputMode.XInput, HoldMs = 300 };
                        htProf.Keys[11] = downX;
                        htProf.Hold[11] = GamepadCombo.Pack(GamepadCombo.TargetLT, GamepadCombo.TargetB);
                        var htMap = new Mapper();
                        var htPend = htMap.Apply(neutralF with { Bits = 1 << 11 }, htProf, 0.100);      // 100ms < 300ms
                        var htTap1 = htMap.Apply(neutralF, htProf, 0.010);                              // release -> tapFor=0.045->0.035, emits ↓+X
                        var htTapDrain = htMap.Apply(neutralF, htProf, 0.050);                          // final active pulse frame drains tapFor<=0
                        var htTapEnd = htMap.Apply(neutralF, htProf, 0.004);                            // next frame -> tapFor<=0, cleanly released to 0
                        var htHold1 = htMap.Apply(neutralF with { Bits = 1 << 11 }, htProf, 0.150);     // 150ms
                        var htHold2 = htMap.Apply(neutralF with { Bits = 1 << 11 }, htProf, 0.200);     // 350ms >= 300ms -> HoldStarted + LT+B
                        bool htStarted = (htMap.HoldStarted & (1 << 11)) != 0;
                        var htHoldRel = htMap.Apply(neutralF, htProf, 0.010);                           // release -> 0 (no tap)
                        // Focus-loss / radial interruption mid-hold with ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true)
                        // must latch pending hold key until physical release so resuming while still held does NOT fire stale tap/hold combos
                        htMap.Apply(neutralF with { Bits = 1 << 11 }, htProf, 0.100); // pending hold
                        htMap.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                        var htResumeHeld = htMap.Apply(neutralF with { Bits = 1 << 11 }, htProf, 0.350); // still held across resume -> suppressed
                        var htResumeRel = htMap.Apply(neutralF, htProf, 0.004);                          // physical release -> clears latch, no stray tap
                        var htResumeFresh1 = htMap.Apply(neutralF with { Bits = 1 << 11 }, htProf, 0.100);
                        var htResumeFreshTap = htMap.Apply(neutralF, htProf, 0.010);                     // fresh press after neutral works again

                        // 2-key Chord -> LT+RT combo & TouchSwipe Down -> ↓+X combo (+ ResetTransientState mid-swipe)
                        var chordOut = advMap.Apply(neutralF with { Bits = (1 << 12) | (1 << 13) }, advProf, 0.004);
                        var chordRel = advMap.Apply(neutralF, advProf, 0.004);
                        var swMap = new Mapper();
                        swMap.Apply(neutralF with { Finger = 5, TouchX = 960, TouchY = 200 }, advProf, 0.010);
                        var swFire = swMap.Apply(neutralF with { Finger = 5, TouchX = 960, TouchY = 520 }, advProf, 0.040);
                        swMap.ResetTransientState(preserveFingerLock: true, suppressHeldOnResume: true);
                        var swAfterReset = swMap.Apply(neutralF with { Finger = 5, TouchX = 960, TouchY = 520 }, advProf, 0.004);
                        var swDone = swMap.Apply(neutralF, advProf, 0.010);

                        Check(ltJustBelow.Buttons == 0 && ltExactOn.Buttons == 0x4002 && ltOff.Buttons == 0 &&
                              tOn.Buttons == 0x4002 && tOff.Buttons == 0 && tOffShared.Buttons == 0x0002 && tRel.Buttons == 0 &&
                              (shCombo.Buttons & 0x4202) == 0x4002 && shDropShift.Buttons == 0x0200 && shDropAll.Buttons == 0 &&
                              htPend.Buttons == 0 && htTap1.Buttons == 0x4002 && htTapDrain.Buttons == 0x4002 && htTapEnd.Buttons == 0 &&
                              htHold1.Buttons == 0 && htHold2.LT == 255 && htHold2.Buttons == 0x2000 && htStarted && htHoldRel.LT == 0 && htHoldRel.Buttons == 0 &&
                              htResumeHeld.Buttons == 0 && htResumeHeld.LT == 0 && htResumeRel.Buttons == 0 && htResumeFresh1.Buttons == 0 && htResumeFreshTap.Buttons == 0x4002 &&
                              chordOut.LT == 255 && chordOut.RT == 255 && chordOut.Buttons == 0 && chordRel.LT == 0 && chordRel.RT == 0 &&
                              swFire.Buttons == 0x4002 && swAfterReset.Buttons == 0 && swDone.Buttons == 0,
                              "GamepadCombo integrates cleanly with exact analog trigger threshold, Turbo, Shift layer release, Hold/Tap, ResetTransientState resume recovery, 2-key Chords, and 4-way TouchSwipes");
                    }
                }
                {
                    // Regression (c_qpiry4): Non-gamepad BT 0x31 sub-frames with byte 1 low-nibble tag != 0x01
                    // (per Linux HID 0x31 tag 1=gamepad / tag 2=mic spec, e.g. 0x31 0x10 0x47 <non-0xD4> silent/DTX/DSP
                    // sub-frames with byte[9]==0x00) must NEVER be parsed as gamepad reports (where hat==0 decodes as
                    // phantom D-Pad Up), including through RAWHID batches.
                    byte[] nonGamepadHeaders = [0x00, 0x10, 0x20, 0xF0, 0x02, 0x12];
                    bool allNonGamepadRejected = true;
                    foreach (byte hdr in nonGamepadHeaders)
                    {
                        var sub = new byte[78];
                        sub[0] = 0x31;
                        sub[1] = hdr;
                        sub[2] = 0x47;
                        sub[3] = 0x00; // non-0xD4 payload; sub[9] == 0x00 would decode as D-Pad hat 0 (Up) if parsed!
                        BinaryPrimitives.WriteUInt32LittleEndian(sub.AsSpan(74, 4), Reports.Crc(0xa1, sub.AsSpan(0, 74)));
                        if (!Frame.IsNonGamepadBt31(sub) || Frame.Parse(sub, out _))
                            allNonGamepadRejected = false;
                    }
                    Check(allNonGamepadRejected,
                          "Frame.Parse and IsNonGamepadBt31 reject all BT 0x31 non-gamepad sub-frames (tag != 0x01, non-0xD4) to prevent phantom D-Pad Up");

                    // Legitimate BT 0x31 gamepad reports with rolling high-nibble sequence and low nibble 0x01 parse cleanly as neutral.
                    byte[] validGamepadHeaders = [0x01, 0x11, 0x71, 0xF1];
                    var neutralMapper = new Mapper();
                    var neutralProfile = new Profile { Mode = OutputMode.DS5 };
                    bool allValidNeutral = true;
                    foreach (byte hdr in validGamepadHeaders)
                    {
                        var gp = new byte[78];
                        gp[0] = 0x31;
                        gp[1] = hdr;
                        gp[2] = gp[3] = gp[4] = gp[5] = 128;
                        gp[9] = 0x08; // neutral hat
                        gp[34] = gp[38] = 0x80; // touch inactive
                        BinaryPrimitives.WriteUInt32LittleEndian(gp.AsSpan(74, 4), Reports.Crc(0xa1, gp.AsSpan(0, 74)));
                        if (Frame.IsNonGamepadBt31(gp) || !Frame.Parse(gp, out var parsed) || parsed.Held(4) || parsed.Bits != 0)
                            allValidNeutral = false;
                        else
                        {
                            var mappedOut = neutralMapper.Apply(parsed, neutralProfile, 0.004);
                            if (mappedOut.Buttons != 0) allValidNeutral = false;
                        }
                    }
                    Check(allValidNeutral,
                          "BT 0x31 gamepad reports across rolling high-nibble sequences (tag == 0x01) parse as neutral without D-Pad Up");

                    // Positive D-Pad Up press & release on a legitimate BT 0x31 gamepad report (tag 0xF1):
                    // hat 0x00 -> Held(4), default mapping Buttons bit 0 set, DS5/DS4 hat == 0x00; hat 0x08 -> clean release.
                    var gpUp = new byte[78];
                    gpUp[0] = 0x31; gpUp[1] = 0xF1;
                    gpUp[2] = gpUp[3] = gpUp[4] = gpUp[5] = 128;
                    gpUp[9] = 0x00; // genuine D-Pad Up (hat 0)
                    gpUp[34] = gpUp[38] = 0x80; // touch inactive
                    BinaryPrimitives.WriteUInt32LittleEndian(gpUp.AsSpan(74, 4), Reports.Crc(0xa1, gpUp.AsSpan(0, 74)));
                    Frame upFrame = default;
                    bool upParsedOk = !Frame.IsNonGamepadBt31(gpUp) && Frame.Parse(gpUp, out upFrame) &&
                                      upFrame.Held(4) && upFrame.Bits == (1 << 4);
                    var upMapped = upParsedOk ? neutralMapper.Apply(upFrame, neutralProfile, 0.004) : default;
                    var upDs5 = new byte[63];
                    var upDs4 = new byte[63];
                    SonyReport.Pack(upDs5, upMapped, gpUp, edge: false, sequence: 1, touch: false);
                    SonyReport.PackDs4Ex(upDs4, upMapped, gpUp, counter: 1, touch: false);

                    gpUp[9] = 0x08; // release back to neutral hat
                    BinaryPrimitives.WriteUInt32LittleEndian(gpUp.AsSpan(74, 4), Reports.Crc(0xa1, gpUp.AsSpan(0, 74)));
                    bool relParsedOk = Frame.Parse(gpUp, out var relFrame) && !relFrame.Held(4) && relFrame.Bits == 0;
                    var relMapped = relParsedOk ? neutralMapper.Apply(relFrame, neutralProfile, 0.004) : new Output(1, 0, 0, 0, 0, 0, 0);
                    var relDs5 = new byte[63];
                    var relDs4 = new byte[63];
                    SonyReport.Pack(relDs5, relMapped, gpUp, edge: false, sequence: 2, touch: false);
                    SonyReport.PackDs4Ex(relDs4, relMapped, gpUp, counter: 2, touch: false);
                    Check(upParsedOk && (upMapped.Buttons & 1) == 1 &&
                          (upDs5[7] & 0x0F) == 0x00 && (upDs4[4] & 0x0F) == 0x00 &&
                          relParsedOk && relMapped.Buttons == 0 &&
                          (relDs5[7] & 0x0F) == 0x08 && (relDs4[4] & 0x0F) == 0x08,
                          "Legitimate BT 0x31 (0xF1) D-Pad Up press (hat 0x00) and release (hat 0x08) round-trip cleanly across Mapper, DS5, and DS4");

                    // Mixed RAWHID batch: valid neutral BT 0x31 followed by non-gamepad BT 0x31 0x10 (non-0xD4, byte[9]=0x00)
                    // must ignore the trailing non-gamepad sub-frame and keep only the neutral gamepad frame.
                    var validBt = new byte[78];
                    validBt[0] = 0x31; validBt[1] = 0x11;
                    validBt[2] = validBt[3] = validBt[4] = validBt[5] = 128;
                    validBt[9] = 0x08; validBt[34] = validBt[38] = 0x80;
                    BinaryPrimitives.WriteUInt32LittleEndian(validBt.AsSpan(74, 4), Reports.Crc(0xa1, validBt.AsSpan(0, 74)));

                    var bogusBt = new byte[78];
                    bogusBt[0] = 0x31; bogusBt[1] = 0x10; bogusBt[2] = 0x47; bogusBt[3] = 0xF8;
                    bogusBt[9] = 0x00; bogusBt[54] = 0x05; // would trigger D-Pad Up if misparsed, and 0x05 battery byte would diverge from fallback 0x1B if copied
                    BinaryPrimitives.WriteUInt32LittleEndian(bogusBt.AsSpan(74, 4), Reports.Crc(0xa1, bogusBt.AsSpan(0, 74)));

                    var rawHidBatch = new byte[8 + 78 * 2];
                    BinaryPrimitives.WriteUInt32LittleEndian(rawHidBatch.AsSpan(0, 4), 78u);
                    BinaryPrimitives.WriteUInt32LittleEndian(rawHidBatch.AsSpan(4, 4), 2u);
                    validBt.CopyTo(rawHidBatch.AsSpan(8, 78));
                    bogusBt.CopyTo(rawHidBatch.AsSpan(8 + 78, 78));
                    var latestOut = new byte[78];
                    var extractedFrames = new List<Frame>();
                    int latestLen = GameBarInput.CopyLatestReportAndExtractBatch(rawHidBatch, latestOut, extractedFrames);
                    var directExtracted = new List<Frame>();
                    int directCount = GameBarInput.ExtractFrames(rawHidBatch, directExtracted);
                    Check(latestLen == 78 && latestOut[1] == 0x11 && latestOut[9] == 0x08 &&
                          extractedFrames.Count == 1 && !extractedFrames[0].Held(4) && extractedFrames[0].Bits == 0 &&
                          directCount == 1 && directExtracted.Count == 1 && !directExtracted[0].Held(4),
                          "RAWHID batch helpers ignore trailing non-gamepad BT 0x31 (0x10) sub-frame and preserve neutral gamepad frame");

                    // SonyReport.Pack and PackDs4Ex with neutral Output always emit neutral hat (0x08) and ignore non-gamepad 0x31 raw body.
                    var packedDs5 = new byte[63];
                    var packedDs4 = new byte[63];
                    SonyReport.Pack(packedDs5, default, bogusBt, edge: false, sequence: 1, touch: false);
                    SonyReport.PackDs4Ex(packedDs4, default, bogusBt, counter: 1, touch: false);
                    Check((packedDs5[7] & 0x0F) == 0x08 && packedDs5[52] == 0x20 &&
                          (packedDs5[32] & 0x80) != 0 && (packedDs5[36] & 0x80) != 0 &&
                          (packedDs4[4] & 0x0F) == 0x08 && packedDs4[29] == 0x1B &&
                          packedDs4[34] == 0x80 && packedDs4[38] == 0x80,
                          "SonyReport.Pack and PackDs4Ex keep neutral hat (0x08), inactive touch slots, and fallback battery while ignoring non-gamepad BT 0x31 (0x10) raw body");
                }

                // BT DS5 Speaker Audio Conditioning, Hardware DAC/Route Decoupling, Game Preamp Sanitization,
                // DC-Plateau Underrun Pop Guard, 0x39/0xD3 Framing & Graceful Downgrade, Continuous Audio Counter,
                // Phase-Lock & Post-Submit Spacing, Two-Tier Drift-Trim, 44.1kHz Cross-Chunk/Restart Ingest, and Per-Role Anti-Hijack
                {
                    // 1) FillBtVoiceCoilInitBody & decoupled audio-only FillBtAudioRouteAndVolumeBody (Blocker 1)
                    var spkVc = new byte[47];
                    Reports.FillBtVoiceCoilInitBody(spkVc, BtAudioRoute.Speaker, 100, micMuted: false);
                    var hpVc = new byte[47];
                    Reports.FillBtVoiceCoilInitBody(hpVc, BtAudioRoute.Headphone, 80, micMuted: true);
                    var hpVolOnly = new byte[47];
                    Reports.FillBtAudioRouteAndVolumeBody(hpVolOnly, BtAudioRoute.Headphone, 10, micMuted: false, includeVoiceCoilRestore: false);
                    var mergedOverRumble = new byte[47];
                    mergedOverRumble[0] = 0x03; mergedOverRumble[2] = 180; mergedOverRumble[3] = 140; mergedOverRumble[38] = 0x04;
                    BluetoothPacer.MergeStateBody47(mergedOverRumble, hpVolOnly);
                    bool extractedHp10 = BluetoothPacer.TryExtractConfirmedAudioState(hpVolOnly, out var exRoute, out int exVol, out byte exDac, out bool exMicMuted, out byte exMicVol);
                    Check(spkVc[0] == 0xF1 && (spkVc[1] & 0x80) != 0 && spkVc[4] == 0 && spkVc[5] == 0x64 && spkVc[7] == 0x39 && spkVc[37] == 0x00 &&
                          hpVc[0] == 0xF1 && hpVc[4] == (byte)(80 * 0x7F / 100) && hpVc[5] == 0 && hpVc[7] == 0x08 && hpVc[37] == 0x00 &&
                          hpVolOnly[0] == 0xF0 && !Reports.IsClassicRumbleCommand(hpVolOnly) && !Reports.IsAudioHapticsRestore(hpVolOnly) &&
                          mergedOverRumble[0] == 0xF3 && mergedOverRumble[2] == 180 && mergedOverRumble[3] == 140 && mergedOverRumble[38] == 0x04 &&
                          mergedOverRumble[4] == (byte)(10 * 0x7F / 100) && mergedOverRumble[7] == 0x08 && mergedOverRumble[37] == 0x00 &&
                          extractedHp10 && exRoute == BtAudioRoute.Headphone && exVol == 10 && exDac == (byte)(10 * 0x7F / 100) &&
                          !exMicMuted && exMicVol == BluetoothPacer.EncodeMicVolumeByte(false, 100),
                          "FillBtAudioRouteAndVolumeBody uses 0 dB preamp, decouples audio DAC/route from classic rumble, and round-trips confirmed hardware state");

                    // 1b) Atomic stateGate audio config snapshot (no Headphone 10% -> Speaker 100% tearing),
                    //     mid-send UAC mic-mute generation convergence, & idle sleep eligibility (Round 2 B1 + M2)
                    {
                        object cfgGate = new();
                        var cfgState = BluetoothPacer.BtAudioConfigState.CreateDefault();
                        cfgState.UpdateProfile(BtAudioRoute.Headphone, 10, micMuted: false, allowBtMic: false);
                        bool sawTornPair = false;
                        bool sawNonMonotonicGen = false;
                        using var startBarrier = new ManualResetEventSlim(false);
                        var writerThread = new Thread(() =>
                        {
                            startBarrier.Wait();
                            for (int iter = 0; iter < 20000; iter++)
                            {
                                bool toSpeaker = (iter & 1) == 0;
                                lock (cfgGate)
                                {
                                    cfgState.UpdateProfile(
                                        toSpeaker ? BtAudioRoute.Speaker : BtAudioRoute.Headphone,
                                        toSpeaker ? 100 : 10,
                                        micMuted: false,
                                        allowBtMic: false);
                                }
                            }
                        }) { IsBackground = true };
                        writerThread.Start();
                        startBarrier.Set();
                        long prevSnapGen = 0;
                        for (int iter = 0; iter < 20000; iter++)
                        {
                            BluetoothPacer.BtAudioConfigSnapshot snapNow;
                            lock (cfgGate) snapNow = cfgState.CaptureSnapshot();
                            bool validPair = (snapNow.Route == BtAudioRoute.Headphone && snapNow.SpeakerVolPct == 10) ||
                                             (snapNow.Route == BtAudioRoute.Speaker && snapNow.SpeakerVolPct == 100);
                            if (!validPair) sawTornPair = true;
                            if (snapNow.Gen < prevSnapGen) sawNonMonotonicGen = true;
                            prevSnapGen = snapNow.Gen;
                        }
                        writerThread.Join(3000);

                        // Mid-flight UAC mic-mute bumps ConfigGen so WriteOutcome.Ok of old gen cannot swallow the mute
                        var cfgUac = BluetoothPacer.BtAudioConfigState.CreateDefault();
                        cfgUac.UpdateProfile(BtAudioRoute.Headphone, 50, micMuted: false, allowBtMic: true);
                        var snapSent = cfgUac.CaptureSnapshot();
                        var sentBody = new byte[47];
                        Reports.FillBtAudioRouteAndVolumeBody(sentBody, snapSent.Route, snapSent.SpeakerVolPct, snapSent.MicMuted, snapSent.MicVolPct, includeVoiceCoilRestore: false);
                        bool uacMuteChanged = cfgUac.UpdateHostControl("microphone", isMute: true, muteValue: true, volumeDb: 0);
                        var snapAfterUac = cfgUac.CaptureSnapshot();
                        BluetoothPacer.BtAudioHardwareState hwGenSt = default;
                        bool exOldOk = BluetoothPacer.TryExtractConfirmedAudioState(sentBody, out var rOld, out int vOld, out byte dOld, out bool mOld, out byte mvOld);
                        hwGenSt.OnConfirmed(rOld, vOld, dOld, mOld, mvOld, snapSent.Gen);
                        bool oldMatchesAfterUac = hwGenSt.Matches(snapAfterUac.Route, snapAfterUac.SpeakerVolPct, snapAfterUac.MicMuted, snapAfterUac.MicVolPct, snapAfterUac.Gen);
                        var resendBody = new byte[47];
                        Reports.FillBtAudioRouteAndVolumeBody(resendBody, snapAfterUac.Route, snapAfterUac.SpeakerVolPct, snapAfterUac.MicMuted, snapAfterUac.MicVolPct, includeVoiceCoilRestore: false);
                        bool exNewOk = BluetoothPacer.TryExtractConfirmedAudioState(resendBody, out var rNew, out int vNew, out byte dNew, out bool mNew, out byte mvNew);
                        hwGenSt.OnConfirmed(rNew, vNew, dNew, mNew, mvNew, snapAfterUac.Gen);
                        bool convergedAfterResend = hwGenSt.Matches(snapAfterUac.Route, snapAfterUac.SpeakerVolPct, snapAfterUac.MicMuted, snapAfterUac.MicVolPct, snapAfterUac.Gen);

                        // Idle pacer must sleep when audio/haptics/mic are inactive even if config gen is pending (M2)
                        bool idleAllowsSleep = !BluetoothPacer.ShouldBlockIdleForAudioConfig(audioActiveOrConfigured: false, hasPendingAudioSync: true, retryReady: true);
                        bool activeBlocksSleep = BluetoothPacer.ShouldBlockIdleForAudioConfig(audioActiveOrConfigured: true, hasPendingAudioSync: true, retryReady: true);
                        bool convergedAllowsSleep = !BluetoothPacer.ShouldBlockIdleForAudioConfig(audioActiveOrConfigured: true, hasPendingAudioSync: false, retryReady: true);
                        bool backoffAllowsSleep = !BluetoothPacer.ShouldBlockIdleForAudioConfig(audioActiveOrConfigured: true, hasPendingAudioSync: true, retryReady: false);

                        Check(!sawTornPair && !sawNonMonotonicGen &&
                              uacMuteChanged && snapAfterUac.Gen == snapSent.Gen + 1 &&
                              exOldOk && !oldMatchesAfterUac &&
                              exNewOk && convergedAfterResend && hwGenSt.ConfirmedMicMuted && hwGenSt.ConfirmedMicVolByte == 0 &&
                              idleAllowsSleep && activeBlocksSleep && convergedAllowsSleep && backoffAllowsSleep,
                              "Atomic BtAudioConfigState prevents route/volume tearing, preserves mid-send UAC mic-mute updates via ConfigGen, and allows idle pacer sleep when inactive");
                    }

                    // 2) ComputePcmStreamGain, hardware-aware ComputeSafePcmStreamGain (Blocker 1), & SoftLimitSpeakerSample
                    double gHp0 = BluetoothPacer.ComputePcmStreamGain(0, BtAudioRoute.Headphone);
                    double gHp50 = BluetoothPacer.ComputePcmStreamGain(50, BtAudioRoute.Headphone);
                    double gHp100 = BluetoothPacer.ComputePcmStreamGain(100, BtAudioRoute.Headphone);
                    double gSpk0 = BluetoothPacer.ComputePcmStreamGain(0, BtAudioRoute.Speaker);
                    double gSpk10 = BluetoothPacer.ComputePcmStreamGain(10, BtAudioRoute.Speaker);
                    double gSpk25 = BluetoothPacer.ComputePcmStreamGain(25, BtAudioRoute.Speaker);
                    double gSpk100 = BluetoothPacer.ComputePcmStreamGain(100, BtAudioRoute.Speaker);
                    BluetoothPacer.BtAudioHardwareState hwSt = default;
                    double unconfHp10 = BluetoothPacer.ComputeSafePcmStreamGain(10, BtAudioRoute.Headphone, in hwSt);
                    double unconfSpk100 = BluetoothPacer.ComputeSafePcmStreamGain(100, BtAudioRoute.Speaker, in hwSt);
                    hwSt.OnConfirmed(BtAudioRoute.Headphone, 100, 0x7F);
                    double pendingHpDrop = BluetoothPacer.ComputeSafePcmStreamGain(10, BtAudioRoute.Headphone, in hwSt);
                    double pendingRouteMismatch = BluetoothPacer.ComputeSafePcmStreamGain(80, BtAudioRoute.Speaker, in hwSt);
                    hwSt.OnConfirmed(exRoute, exVol, exDac);
                    bool hwMatchesHp10 = hwSt.Matches(BtAudioRoute.Headphone, 10);
                    double confirmedHp10 = BluetoothPacer.ComputeSafePcmStreamGain(10, BtAudioRoute.Headphone, in hwSt);
                    hwSt.OnConfirmed(BtAudioRoute.Speaker, 100, 0x64);
                    double pendingSpkDrop = BluetoothPacer.ComputeSafePcmStreamGain(20, BtAudioRoute.Speaker, in hwSt);
                    Check(gHp0 == 0.0 && gHp50 == 1.0 && gHp100 == 1.0 &&
                          gSpk0 == 0.0 && gSpk10 > 0.25 && gSpk10 < 0.35 &&
                          gSpk25 == BluetoothPacer.SpeakerHeadroomGain && gSpk100 == BluetoothPacer.SpeakerHeadroomGain &&
                          Math.Abs(unconfHp10 - 0.10) < 1e-6 && Math.Abs(unconfSpk100 - BluetoothPacer.SpeakerHeadroomGain) < 1e-6 &&
                          Math.Abs(pendingHpDrop - 0.10) < 1e-6 && pendingRouteMismatch == 0.0 &&
                          hwMatchesHp10 && confirmedHp10 == 1.0 &&
                          Math.Abs(pendingSpkDrop - 0.15) < 1e-6 &&
                          BluetoothPacer.SoftLimitSpeakerSample(12000) == 12000 &&
                          BluetoothPacer.SoftLimitSpeakerSample(-17500) == -17500 &&
                          BluetoothPacer.SoftLimitSpeakerSample(32767) is > 18000 and <= 26500 &&
                          BluetoothPacer.SoftLimitSpeakerSample(-50000) is < -18000 and >= -26500,
                          "ComputeSafePcmStreamGain conservatively attenuates unconfirmed volume drops, mutes route mismatches, and SoftLimitSpeakerSample caps peaks within -1.8 dBFS");

                    // 2b) Game 0x02 passthrough must NEVER re-enable +6 dB speaker preamp (valid_flag1 0x80 / body[37] bits 0..2)
                    //     or overwrite BT audio routing/DAC even while classic rumble is active (Blocker 2)
                    var gamePreampRumble = new byte[47];
                    gamePreampRumble[0] = 0xF3; gamePreampRumble[1] = 0x84; gamePreampRumble[2] = 100; gamePreampRumble[3] = 80;
                    gamePreampRumble[5] = 0x64; gamePreampRumble[7] = 0x39; gamePreampRumble[37] = 0x02; gamePreampRumble[44] = 0xAA;
                    var sanRumble = new byte[47];
                    Reports.PreparePassthroughBody47(sanRumble, gamePreampRumble, rumblePct: 100, voiceCoilActive: false, ownBtAudio: true);
                    var gameBeamPreamp = new byte[47];
                    gameBeamPreamp[1] = 0x80; gameBeamPreamp[37] = 0x12; // bit 4 beamforming + +6 dB preamp
                    var sanBeam = new byte[47];
                    Reports.PreparePassthroughBody47(sanBeam, gameBeamPreamp, rumblePct: 100, voiceCoilActive: true, ownBtAudio: true);
                    Check((sanRumble[0] & 0xF0) == 0 && (sanRumble[0] & 0x03) == 0x03 && sanRumble[2] == 100 && sanRumble[3] == 80 &&
                          sanRumble[5] == 0 && sanRumble[7] == 0 && (sanRumble[1] & 0x80) == 0 && sanRumble[37] == 0 && sanRumble[44] == 0xAA &&
                          (sanBeam[1] & 0x80) != 0 && sanBeam[37] == 0x10,
                          "PreparePassthroughBody47 blocks game 0x02 audio_control2 speaker preamp (+6 dB) and audio routing overrides even during classic rumble while preserving non-preamp bits");

                    // 3) Speaker conditioning: stereo->mono (L+R)*0.5 downmix, ~140 Hz sub-bass HPF, peak cap <= 26500,
                    //    untouched Headphone stereo, AND zero-pop DC-plateau -> underrun -> silence recovery (Blocker 3)
                    var leftOnly1k = new short[BluetoothPacer.TickInputFrames * 2];
                    for (int i = 0; i < BluetoothPacer.TickInputFrames; i++)
                        leftOnly1k[i * 2] = (short)(Math.Sin(2.0 * Math.PI * 1000.0 * i / 48000.0) * 24000);
                    var spkOut = new short[BluetoothPacer.OpusInputFrames * 2];
                    BluetoothPacer.ResamplerState spkSt = default;
                    BluetoothPacer.ResampleContinuousTo480(leftOnly1k, BluetoothPacer.TickInputFrames, spkOut, BluetoothPacer.SpeakerHeadroomGain, ref spkSt, speakerConditioning: true);
                    bool exactMono = true;
                    int monoPeakR = 0;
                    for (int i = 0; i < BluetoothPacer.OpusInputFrames; i++)
                    {
                        if (spkOut[i * 2] != spkOut[i * 2 + 1]) exactMono = false;
                        int absR = Math.Abs((int)spkOut[i * 2 + 1]);
                        if (absR > monoPeakR) monoPeakR = absR;
                    }

                    static int MeasureSpeakerSteadyPeak(double freqHz, double amp, double gain)
                    {
                        var blk = new short[BluetoothPacer.TickInputFrames * 2];
                        var outB = new short[BluetoothPacer.OpusInputFrames * 2];
                        BluetoothPacer.ResamplerState st = default;
                        int peak = 0;
                        int sampleIdx = 0;
                        for (int blkIdx = 0; blkIdx < 5; blkIdx++)
                        {
                            for (int j = 0; j < BluetoothPacer.TickInputFrames; j++, sampleIdx++)
                            {
                                short smp = (short)Math.Clamp((int)Math.Round(Math.Sin(2.0 * Math.PI * freqHz * sampleIdx / 48000.0) * amp), -32768, 32767);
                                blk[j * 2] = smp;
                                blk[j * 2 + 1] = smp;
                            }
                            BluetoothPacer.ResampleContinuousTo480(blk, BluetoothPacer.TickInputFrames, outB, gain, ref st, speakerConditioning: true);
                            if (blkIdx == 4)
                            {
                                for (int j = 0; j < BluetoothPacer.OpusInputFrames; j++)
                                    peak = Math.Max(peak, Math.Abs((int)outB[j * 2]));
                            }
                        }
                        return peak;
                    }
                    int peak40 = MeasureSpeakerSteadyPeak(40.0, 28000.0, BluetoothPacer.SpeakerHeadroomGain);
                    int peak1k = MeasureSpeakerSteadyPeak(1000.0, 28000.0, BluetoothPacer.SpeakerHeadroomGain);
                    int peakFullBurst = MeasureSpeakerSteadyPeak(1000.0, 32767.0, 1.0);

                    var leftOnly40 = new short[BluetoothPacer.TickInputFrames * 2];
                    for (int i = 0; i < BluetoothPacer.TickInputFrames; i++)
                        leftOnly40[i * 2] = (short)(Math.Sin(2.0 * Math.PI * 40.0 * i / 48000.0) * 20000);
                    var hpOut = new short[BluetoothPacer.OpusInputFrames * 2];
                    BluetoothPacer.ResamplerState hpSt = default;
                    BluetoothPacer.ResampleContinuousTo480(leftOnly40, BluetoothPacer.TickInputFrames, hpOut, 1.0, ref hpSt, speakerConditioning: false);
                    int hpPeakL = 0, hpPeakR = 0;
                    for (int i = 0; i < BluetoothPacer.OpusInputFrames; i++)
                    {
                        hpPeakL = Math.Max(hpPeakL, Math.Abs((int)hpOut[i * 2]));
                        hpPeakR = Math.Max(hpPeakR, Math.Abs((int)hpOut[i * 2 + 1]));
                    }

                    // Blocker 3 regression: DC plateau decays HPF output to 0 while SpkHpX stays ~21000;
                    // underrun MUST unconditionally clear SpkHpX/SpkHpY so silence recovery emits 0 (not -21787 pop).
                    var dcPlateau = new short[BluetoothPacer.TickInputFrames * 2];
                    Array.Fill(dcPlateau, (short)28000);
                    var dcOut = new short[BluetoothPacer.OpusInputFrames * 2];
                    BluetoothPacer.ResamplerState dcSt = default;
                    for (int blkIdx = 0; blkIdx < 4; blkIdx++)
                        BluetoothPacer.ResampleContinuousTo480(dcPlateau, BluetoothPacer.TickInputFrames, dcOut, BluetoothPacer.SpeakerHeadroomGain, ref dcSt, speakerConditioning: true);
                    bool decayedDcWithResidualHpf = dcSt.LastOutL == 0 && dcSt.LastOutR == 0 && Math.Abs(dcSt.SpkHpX) > 15000;
                    BluetoothPacer.HandleAudioGapOrUnderrun(dcOut, ref dcSt);
                    bool hpfClearedOnZeroLastOut = dcSt.SpkHpX == 0 && dcSt.SpkHpY == 0 && !dcSt.HasHistory;
                    var zeroBlock = new short[BluetoothPacer.TickInputFrames * 2];
                    BluetoothPacer.ResampleContinuousTo480(zeroBlock, BluetoothPacer.TickInputFrames, dcOut, BluetoothPacer.SpeakerHeadroomGain, ref dcSt, speakerConditioning: true);
                    int recoveryMaxAbs = 0;
                    for (int i = 0; i < dcOut.Length; i++) recoveryMaxAbs = Math.Max(recoveryMaxAbs, Math.Abs((int)dcOut[i]));

                    Check(exactMono && monoPeakR > 6000 &&
                          peak40 < peak1k / 2 && peak1k > 16000 && peakFullBurst <= 26500 &&
                          hpPeakL > 17000 && hpPeakR == 0 &&
                          decayedDcWithResidualHpf && hpfClearedOnZeroLastOut && recoveryMaxAbs == 0,
                          $"Speaker DSP mono-downmix (R={monoPeakR}), 140Hz HPF (40Hz={peak40} vs 1kHz={peak1k}), burst cap={peakFullBurst}, Headphone stereo (L={hpPeakL}, R={hpPeakR}), and DC-underrun zero-pop recovery (max={recoveryMaxAbs})");

                    // 4) BuildReport39 speaker tag (0xD3), continuous audioPacketCounter, & graceful 0x39->0x32 half-batch completion (Blocker 4)
                    var p32a = new byte[BluetoothPacer.WindowsBtOutputPadLen];
                    var p33 = new byte[BluetoothPacer.WindowsBtOutputPadLen];
                    var p39Spk = new byte[BluetoothPacer.Report39LogicalLen];
                    var p32b = new byte[BluetoothPacer.WindowsBtOutputPadLen];
                    var hapZero = new byte[64]; hapZero[0] = 0x0A; hapZero[63] = 0x0B;
                    var st47 = new byte[47]; st47[1] = 0x04; st47[44] = 0x22;
                    var opA = new byte[200]; opA[0] = 0xFC; opA[199] = 0x11;
                    var opB = new byte[200]; opB[0] = 0xFC; opB[199] = 0x22;
                    int cSeq = 0, cAud = 0;
                    BluetoothPacer.BuildReport32(p32a, ref cSeq, ref cAud, hapZero, duplexMic: false);
                    BluetoothPacer.BuildReport33WithState(p33, ref cSeq, ref cAud, st47, hapZero, duplexMic: false);
                    BluetoothPacer.BuildReport39(p39Spk, ref cSeq, ref cAud, hapZero, hapZero, opA, opB, headset: false, duplexMic: true);
                    BluetoothPacer.BuildReport32(p32b, ref cSeq, ref cAud, hapZero, duplexMic: false);
                    uint spk39Crc = BinaryPrimitives.ReadUInt32LittleEndian(p39Spk.AsSpan(543, 4));
                    bool downgradeOdd = BluetoothPacer.ShouldUseReport39ForTick(wantAudioPath: true, wantAudio: true, audioHoldTicks: 0, duplexMic: false, audioSuppressed: false, hasBatchFrame0: false, batchFrame0Headset: false, currentHeadset: false);
                    bool downgradeEvenCompletes = BluetoothPacer.ShouldUseReport39ForTick(wantAudioPath: true, wantAudio: true, audioHoldTicks: 0, duplexMic: false, audioSuppressed: false, hasBatchFrame0: true, batchFrame0Headset: false, currentHeadset: false);
                    bool downgradeRouteChanged = BluetoothPacer.ShouldUseReport39ForTick(wantAudioPath: true, wantAudio: true, audioHoldTicks: 0, duplexMic: false, audioSuppressed: false, hasBatchFrame0: true, batchFrame0Headset: false, currentHeadset: true);
                    bool downgradeSuppressed = BluetoothPacer.ShouldUseReport39ForTick(wantAudioPath: true, wantAudio: true, audioHoldTicks: 0, duplexMic: false, audioSuppressed: true, hasBatchFrame0: true, batchFrame0Headset: false, currentHeadset: false);
                    bool downgradeMuted = BluetoothPacer.ShouldUseReport39ForTick(wantAudioPath: false, wantAudio: false, audioHoldTicks: 0, duplexMic: false, audioSuppressed: false, hasBatchFrame0: true, batchFrame0Headset: false, currentHeadset: false);
                    Check(cSeq == 4 && cAud == 5 &&
                          p32a[10] == 1 && p33[10] == 2 && p39Spk[9] == 4 && p32b[10] == 5 &&
                          p39Spk[0] == 0x39 && p39Spk[4] == 0x7F && p39Spk[10] == 0xD2 && p39Spk[11] == 0x40 &&
                          p39Spk[140] == 0xD3 && p39Spk[141] == 0xC8 &&
                          p39Spk[142] == 0xFC && p39Spk[341] == 0x11 && p39Spk[342] == 0xFC && p39Spk[541] == 0x22 &&
                          p39Spk[542] == 0x00 && spk39Crc == Reports.Crc(0xa2, p39Spk.AsSpan(0, 543)) &&
                          !downgradeOdd && downgradeEvenCompletes && !downgradeRouteChanged && !downgradeSuppressed && !downgradeMuted,
                          "BuildReport39 speaker 0xD3 + continuous audioPacketCounter and graceful 0x39->0x32 half-batch completion preserve staged HD haptics");

                    // 5) AdvanceTickDeadline + ComputePostSubmitNextTick (Major 3) + PopAudioFrame two-tier drift-trim (Major 4 dtPrimed fix)
                    long dlStep = 10667, minGap = 5867, min39Gap = 14400, maxBehind = dlStep * 3;
                    long dNormal = BluetoothPacer.AdvanceTickDeadline(100_000, 103_000, dlStep, minGap, maxBehind);
                    long dCatchUp = BluetoothPacer.AdvanceTickDeadline(100_000, 112_000, dlStep, minGap, maxBehind);
                    long dReanchor = BluetoothPacer.AdvanceTickDeadline(100_000, 200_000, dlStep, minGap, maxBehind);
                    long postSubmitNormal = BluetoothPacer.ComputePostSubmitNextTick(110_000, 120_000, dlStep, minGap, min39Gap, prevSubmitTs: 100_000);
                    long postSubmitClose = BluetoothPacer.ComputePostSubmitNextTick(110_000, 110_000, dlStep, minGap, min39Gap, prevSubmitTs: 100_000);
                    var dtRing = new short[8192 * 2];
                    var dtDest = new short[BluetoothPacer.MaxDriftInputFrames * 2];
                    int dtR = 0, dtW = 508; bool dtPrimed = true;
                    bool ok508 = BluetoothPacer.PopAudioFrame(dtRing, ref dtR, ref dtW, dtDest, streaming: true, ref dtPrimed, out int f508, out bool ur508, out _, out int rem508);
                    bool primedAfter508 = dtPrimed;
                    dtR = 0; dtW = 2800; dtPrimed = true;
                    bool ok2800 = BluetoothPacer.PopAudioFrame(dtRing, ref dtR, ref dtW, dtDest, streaming: true, ref dtPrimed, out int f2800, out _, out bool tr2800, out int rem2800);
                    Check(dNormal == 110_667 && dCatchUp == 117_867 && dReanchor == 210_667 &&
                          postSubmitNormal == 125_867 && postSubmitClose == 120_667 &&
                          ok508 && f508 == 506 && !ur508 && primedAfter508 && rem508 == 2 &&
                          ok2800 && f2800 == 518 && !tr2800 && dtPrimed && rem2800 == 2282,
                          "AdvanceTickDeadline + ComputePostSubmitNextTick prevent 0x39 bursting after long sync writes, and PopAudioFrame two-tier drift-trim (506/518) preserves primed state");

                    // 6) IngestAudioChunkToRings: 48 kHz direct + 44.1 kHz->48 kHz per-sample/cross-chunk phase accuracy + cross-stream reset (Major 2 & 4)
                    var inAudRing = new short[8192 * 2];
                    var inHapRing = new short[8192 * 2];
                    int inAw = 0, inHw = 0;
                    BluetoothPacer.IngestResamplerState inSt = default;
                    var chunk48 = new byte[100 * 8];
                    for (int i = 0; i < 100; i++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(chunk48.AsSpan(i * 8, 2), (short)(1000 + i));
                        BinaryPrimitives.WriteInt16LittleEndian(chunk48.AsSpan(i * 8 + 2, 2), (short)(-1000 - i));
                        BinaryPrimitives.WriteInt16LittleEndian(chunk48.AsSpan(i * 8 + 4, 2), (short)(2000 + i));
                        BinaryPrimitives.WriteInt16LittleEndian(chunk48.AsSpan(i * 8 + 6, 2), (short)(-2000 - i));
                    }
                    BluetoothPacer.IngestAudioChunkToRings(chunk48, 4, 48000, inAudRing, 0, ref inAw, inHapRing, 0, ref inHw, ref inSt, out int pA48, out int pH48, streamGen: 1);
                    bool direct48Ok = inAw == 100 && inHw == 100 && inAudRing[0] == 1000 && inAudRing[1] == -1000 && inHapRing[0] == 2000 && pA48 == 1099 && pH48 == 2099;

                    inAw = 0; inHw = 0; inSt = default;
                    var chunk44 = new byte[441 * 8];
                    for (int chkIdx = 0; chkIdx < 10; chkIdx++)
                    {
                        for (int i = 0; i < 441; i++)
                        {
                            int sampleN = chkIdx * 441 + i;
                            short smp44 = (short)Math.Round(Math.Sin(2.0 * Math.PI * 440.0 * sampleN / 44100.0) * 16000.0);
                            BinaryPrimitives.WriteInt16LittleEndian(chunk44.AsSpan(i * 8, 2), smp44);
                            BinaryPrimitives.WriteInt16LittleEndian(chunk44.AsSpan(i * 8 + 2, 2), smp44);
                            BinaryPrimitives.WriteInt16LittleEndian(chunk44.AsSpan(i * 8 + 4, 2), smp44);
                            BinaryPrimitives.WriteInt16LittleEndian(chunk44.AsSpan(i * 8 + 6, 2), smp44);
                        }
                        BluetoothPacer.IngestAudioChunkToRings(chunk44, 4, 44100, inAudRing, 0, ref inAw, inHapRing, 0, ref inHw, ref inSt, out _, out _, streamGen: 1);
                    }
                    int maxWaveErr = 0;
                    for (int k = 0; k < inAw; k++)
                    {
                        int expected = (int)Math.Round(Math.Sin(2.0 * Math.PI * 440.0 * k / 48000.0) * 16000.0);
                        int err = Math.Abs(inAudRing[(k & 8191) * 2] - expected);
                        if (err > maxWaveErr) maxWaveErr = err;
                    }
                    // Stream-generation restart: stream 1 ends on +25000 DC, stream 2 (streamGen=2) begins with silence -> zero tail bleed!
                    var chunk44Dc = new byte[64 * 8];
                    for (int i = 0; i < 64; i++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(chunk44Dc.AsSpan(i * 8, 2), 25000);
                        BinaryPrimitives.WriteInt16LittleEndian(chunk44Dc.AsSpan(i * 8 + 2, 2), 25000);
                        BinaryPrimitives.WriteInt16LittleEndian(chunk44Dc.AsSpan(i * 8 + 4, 2), 25000);
                        BinaryPrimitives.WriteInt16LittleEndian(chunk44Dc.AsSpan(i * 8 + 6, 2), 25000);
                    }
                    int rsAw = 0, rsHw = 0;
                    BluetoothPacer.IngestResamplerState rsSt = default;
                    BluetoothPacer.IngestAudioChunkToRings(chunk44Dc, 4, 44100, inAudRing, 0, ref rsAw, inHapRing, 0, ref rsHw, ref rsSt, out _, out _, streamGen: 1);
                    int stream2Start = rsAw;
                    var chunk44Zero = new byte[64 * 8];
                    BluetoothPacer.IngestAudioChunkToRings(chunk44Zero, 4, 44100, inAudRing, 0, ref rsAw, inHapRing, 0, ref rsHw, ref rsSt, out _, out _, streamGen: 2);
                    int stream2Bleed = 0;
                    for (int k = stream2Start; k < rsAw; k++)
                        stream2Bleed = Math.Max(stream2Bleed, Math.Abs((int)inAudRing[(k & 8191) * 2]));
                    Check(direct48Ok && inAw is >= 4790 and <= 4805 && inHw == inAw && maxWaveErr <= 100 && rsAw > stream2Start && stream2Bleed == 0,
                          $"IngestAudioChunkToRings 48kHz direct + 44.1kHz->48kHz per-sample accuracy (maxErr={maxWaveErr}) + clean streamGen reset (bleed={stream2Bleed})");

                    // 6b) Zero-allocation hot-path DSP & 0x39 framing assertion after warmup (Round 2 M3)
                    {
                        var zaAudRing = new short[8192 * 2];
                        var zaHapRing = new short[8192 * 2];
                        var zaChunk48 = new byte[512 * 8];
                        var zaChunk44 = new byte[441 * 8];
                        var zaAudIn = new short[BluetoothPacer.MaxDriftInputFrames * 2];
                        var zaHapIn = new short[BluetoothPacer.MaxDriftInputFrames * 2];
                        var zaAud480 = new short[BluetoothPacer.OpusInputFrames * 2];
                        var zaHap64 = new byte[64];
                        var zaOpusA = new byte[200];
                        var zaOpusB = new byte[200];
                        var zaPkt39 = new byte[BluetoothPacer.Report39LogicalLen];
                        for (int i = 0; i < 512; i++)
                        {
                            short smpZ = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0) * 18000);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk48.AsSpan(i * 8, 2), smpZ);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk48.AsSpan(i * 8 + 2, 2), smpZ);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk48.AsSpan(i * 8 + 4, 2), smpZ);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk48.AsSpan(i * 8 + 6, 2), smpZ);
                        }
                        for (int i = 0; i < 441; i++)
                        {
                            short smpZ44 = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 44100.0) * 18000);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk44.AsSpan(i * 8, 2), smpZ44);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk44.AsSpan(i * 8 + 2, 2), smpZ44);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk44.AsSpan(i * 8 + 4, 2), smpZ44);
                            BinaryPrimitives.WriteInt16LittleEndian(zaChunk44.AsSpan(i * 8 + 6, 2), smpZ44);
                        }
                        int zaAw = 0, zaAr = 0, zaHw = 0, zaHr = 0, zaSeq = 0, zaAudCnt = 0;
                        bool zaPrimed = false;
                        BluetoothPacer.IngestResamplerState zaInSt = default;
                        BluetoothPacer.ResamplerState zaResSt = default;
                        BluetoothPacer.BiquadState zaLpfL = default, zaLpfR = default;
                        long allocBefore = 0;
                        int zaPopHits = 0;
                        for (int pass = 0; pass < 26; pass++)
                        {
                            // Warm up JIT & static initializers for 6 passes, then measure 20 hot-path passes.
                            if (pass == 6) allocBefore = GC.GetAllocatedBytesForCurrentThread();
                            int rateHz = pass < 3 ? 48000 : ((pass & 1) == 0 ? 48000 : 44100);
                            var srcChunk = rateHz == 48000 ? zaChunk48 : zaChunk44;
                            BluetoothPacer.IngestAudioChunkToRings(srcChunk, 4, rateHz, zaAudRing, zaAr, ref zaAw, zaHapRing, zaHr, ref zaHw, ref zaInSt, out _, out _, streamGen: 1);
                            if (BluetoothPacer.PopAudioFrame(zaAudRing, ref zaAr, ref zaAw, zaAudIn, streaming: true, ref zaPrimed, out int zaF, out _, out _, out int zaRem))
                            {
                                if (pass >= 6) zaPopHits++;
                                BluetoothPacer.PopHapticsAligned(zaHapRing, ref zaHr, ref zaHw, zaHapIn, zaF, realignToTarget: false, targetRemainAfterPop: zaRem, hardTrimLimit: BluetoothPacer.AudioHardTrimFrames);
                                BluetoothPacer.ResampleContinuousTo480(zaAudIn, zaF, zaAud480, BluetoothPacer.SpeakerHeadroomGain, ref zaResSt, speakerConditioning: true);
                                BluetoothPacer.DownsampleHaptics512To32(zaHapIn, zaHap64, 0.8, ref zaLpfL, ref zaLpfR);
                            }
                            else
                            {
                                BluetoothPacer.HandleAudioGapOrUnderrun(zaAud480, ref zaResSt);
                            }
                            BluetoothPacer.BuildReport39(zaPkt39, ref zaSeq, ref zaAudCnt, zaHap64, zaHap64, zaOpusA, zaOpusB, headset: false, duplexMic: false);
                        }
                        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                        Check(allocDelta == 0 && zaPopHits > 0 && zaSeq > 0 && zaPkt39[0] == 0x39,
                              $"BT DSP hot path (48k/44.1k ingest, pop={zaPopHits}, speaker conditioning, haptics decimation, 0x39 build) allocates 0 bytes after warmup (delta={allocDelta}B)");
                    }

                    // 7) AudioGuard.MergeDefaultSnapshots, per-role MountAntiHijackGuard (Render + Capture + delayed Quad write), & session-cancel guard (Blocker 5 + Major 1 & 4)
                    var fallbackSnap = new DefaultAudioSnapshot("pc-con", "pc-mm", "pc-comm", "mic-con", "mic-mm", "mic-comm");
                    var partialLive = new DefaultAudioSnapshot("", "pc-mm-new", "", "mic-con-new", "", "");
                    var mergedSnap = AudioGuard.MergeDefaultSnapshots(partialLive, fallbackSnap);
                    bool mergeOk = mergedSnap.RenderConsole == "pc-con" && mergedSnap.RenderMultimedia == "pc-mm-new" &&
                                   mergedSnap.RenderCommunications == "pc-comm" && mergedSnap.CaptureConsole == "mic-con-new" &&
                                   mergedSnap.CaptureMultimedia == "mic-mm" && mergedSnap.CaptureCommunications == "mic-comm";

                    AudioGuard.MountAntiHijackGuard guard1 = default;
                    var rRoles0 = guard1.GetRenderRolesToCheck(true, "vds-1", 500);
                    guard1.RecordRenderAttempt(AudioGuard.AudioRoleMask.None); // Nothing hijacked yet at 500ms
                    var rRoles1 = guard1.GetRenderRolesToCheck(true, "vds-1", 1500); // Still all 3 render roles
                    guard1.RecordRenderAttempt(AudioGuard.AudioRoleMask.RenderConsole); // Only Console restored!
                    var rRolesAfterCon = guard1.GetRenderRolesToCheck(true, "vds-1", 2000); // Multimedia & Communications MUST stay armed!
                    guard1.RecordRenderAttempt(AudioGuard.AudioRoleMask.RenderMultimedia);
                    var rRolesAfterMm = guard1.GetRenderRolesToCheck(true, "vds-1", 2500); // Communications still armed!
                    // SetDeviceFormat accepted (even if immediate readback didn't confirm 4ch) -> re-arms AllRender for 2.5s post-Quad grace!
                    guard1.OnQuadFormatWriteAccepted(3000);
                    var rRolesPostQuad = guard1.GetRenderRolesToCheck(true, "vds-1", 3100);
                    bool activePostQuad = guard1.IsAnyWindowActive(5500);
                    var rRolesAfterQuadGrace = guard1.GetRenderRolesToCheck(true, "vds-1", 5501); // Only unrestored Communications remains until 8500
                    var rRolesAfterSettle = guard1.GetRenderRolesToCheck(true, "vds-1", 8501); // Fully disarmed past 8s settle

                    // Capture per-role tracking
                    var cRoles0 = guard1.GetCaptureRolesToCheck(true, "vds-mic-1", 600);
                    guard1.RecordCaptureAttempt(AudioGuard.AudioRoleMask.CaptureConsole);
                    var cRolesAfterCon = guard1.GetCaptureRolesToCheck(true, "vds-mic-1", 3000);
                    var cRolesExpired = guard1.GetCaptureRolesToCheck(true, "vds-mic-1", 8601);

                    // Session cancellation re-check must abort RestoreHijackedDefaultsDetailed immediately
                    var cancelledRestore = AudioGuard.RestoreHijackedDefaultsDetailed(
                        fallbackSnap, AudioGuard.AudioRoleMask.All, virtualOnly: true, shouldContinue: () => false);

                    Check(mergeOk &&
                          rRoles0 == AudioGuard.AudioRoleMask.AllRender &&
                          rRoles1 == AudioGuard.AudioRoleMask.AllRender &&
                          rRolesAfterCon == (AudioGuard.AudioRoleMask.RenderMultimedia | AudioGuard.AudioRoleMask.RenderCommunications) &&
                          rRolesAfterMm == AudioGuard.AudioRoleMask.RenderCommunications &&
                          rRolesPostQuad == AudioGuard.AudioRoleMask.AllRender &&
                          activePostQuad &&
                          rRolesAfterQuadGrace == AudioGuard.AudioRoleMask.RenderCommunications &&
                          rRolesAfterSettle == AudioGuard.AudioRoleMask.None &&
                          cRoles0 == AudioGuard.AudioRoleMask.AllCapture &&
                          cRolesAfterCon == (AudioGuard.AudioRoleMask.CaptureMultimedia | AudioGuard.AudioRoleMask.CaptureCommunications) &&
                          cRolesExpired == AudioGuard.AudioRoleMask.None &&
                          !guard1.IsAnyWindowActive(8601) &&
                          cancelledRestore == AudioGuard.AudioRoleMask.None,
                          "Per-role MountAntiHijackGuard catches staggered Console/Multimedia/Capture & post-Quad hijacks without fighting user overrides and respects session cancellation");

                    // 8) BT DS5 speaker physical mute (b[7]=0x09), Windows UAC mute/scaling with explicit Profile.Speaker>=0,
                    //    game 0x02 audio_control/speaker_volume routing (0x00/0x10 off, 0x20/0x30 right-only, per-field expiry),
                    //    HPF transient reset on speakerRightOnly switch, and UsbAudioBridge UAC speaker isolation
                    {
                        // 8a) 0% speaker physically clears audio_control speaker route bits (0x09, not 0x39), round-trips
                        //     Speaker 0% vs Headphone 0%, and rejects non-standard 0x01 / 0x29 / non-zero HP DAC signatures (M5)
                        var spkMuteBody = new byte[47];
                        Reports.FillBtAudioRouteAndVolumeBody(spkMuteBody, BtAudioRoute.Speaker, 0, micMuted: false, includeVoiceCoilRestore: false);
                        bool exMuteOk = BluetoothPacer.TryExtractConfirmedAudioState(spkMuteBody, out var mRoute, out int mVol, out byte mDac, out bool mMicMuted, out byte mMicVol);
                        BluetoothPacer.BtAudioHardwareState hwMuteSt = default;
                        hwMuteSt.OnConfirmed(mRoute, mVol, mDac, mMicMuted, mMicVol, configGen: 4);
                        bool muteMatches = hwMuteSt.Matches(BtAudioRoute.Speaker, 0, false, 100, 4);

                        var hpMuteBody = new byte[47];
                        Reports.FillBtAudioRouteAndVolumeBody(hpMuteBody, BtAudioRoute.Headphone, 0, micMuted: false, includeVoiceCoilRestore: false);
                        bool exHpMuteOk = BluetoothPacer.TryExtractConfirmedAudioState(hpMuteBody, out var hmRoute, out int hmVol, out byte hmDac, out bool hmMicMuted, out byte hmMicVol);
                        BluetoothPacer.BtAudioHardwareState hwHpMuteSt = default;
                        hwHpMuteSt.OnConfirmed(hmRoute, hmVol, hmDac, hmMicMuted, hmMicVol, configGen: 5);
                        bool hpMuteMatches = hwHpMuteSt.Matches(BtAudioRoute.Headphone, 0, false, 100, 5);

                        // Non-standard b[7] signatures must NOT falsely match Speaker 0% mute (0x09)
                        var nonStd01 = new byte[47]; nonStd01[0] = 0xF0; nonStd01[7] = 0x01; // missing 0x08 noise-cancel bit
                        bool exNonStd01 = BluetoothPacer.TryExtractConfirmedAudioState(nonStd01, out var ns01Route, out _, out _, out _, out _);
                        var nonStd29 = new byte[47]; nonStd29[0] = 0xF0; nonStd29[7] = 0x29; // 0x20 bit set
                        bool exNonStd29 = BluetoothPacer.TryExtractConfirmedAudioState(nonStd29, out var ns29Route, out _, out _, out _, out _);
                        var nonStdHpDac = new byte[47]; nonStdHpDac[0] = 0xF0; nonStdHpDac[4] = 0x10; nonStdHpDac[7] = 0x09; // non-zero HP DAC
                        bool exNonStdHpDac = BluetoothPacer.TryExtractConfirmedAudioState(nonStdHpDac, out var nsHpRoute, out _, out byte nsHpDac, out _, out _);

                        Check(spkMuteBody[4] == 0 && spkMuteBody[5] == 0 && spkMuteBody[7] == 0x09 &&
                              exMuteOk && mRoute == BtAudioRoute.Speaker && mVol == 0 && mDac == 0 && !mMicMuted && muteMatches &&
                              hpMuteBody[4] == 0 && hpMuteBody[5] == 0 && hpMuteBody[7] == 0x08 &&
                              exHpMuteOk && hmRoute == BtAudioRoute.Headphone && hmVol == 0 && hmDac == 0 && !hmMicMuted && hpMuteMatches &&
                              exNonStd01 && ns01Route == BtAudioRoute.Headphone &&
                              exNonStd29 && ns29Route == BtAudioRoute.Headphone &&
                              exNonStdHpDac && nsHpRoute == BtAudioRoute.Headphone && nsHpDac == 0x10,
                              "FillBtAudioRouteAndVolumeBody & TryExtractConfirmedAudioState isolate Speaker 0% (0x09) from Headphone 0% (0x08) and non-standard routes");

                        // 8b) Windows UAC speaker mute & volume scaling work even when Profile.Speaker >= 0 (no dead Windows Volume Mixer!)
                        var cfgMix = BluetoothPacer.BtAudioConfigState.CreateDefault();
                        cfgMix.UpdateProfile(BtAudioRoute.Speaker, 80, micMuted: false, allowBtMic: false);
                        int beforeUac = cfgMix.CaptureSnapshot().SpeakerVolPct; // 80 (backward-compatible before UAC arrives)
                        cfgMix.UpdateHostControl("speaker", isMute: false, muteValue: false, volumeDb: 0.0); // 100%
                        int atHost100 = cfgMix.CaptureSnapshot().SpeakerVolPct; // 80
                        cfgMix.UpdateHostControl("speaker", isMute: false, muteValue: false, volumeDb: -12.0); // ~50%
                        int atHost50 = cfgMix.CaptureSnapshot().SpeakerVolPct; // ~40
                        cfgMix.UpdateHostControl("speaker", isMute: true, muteValue: true, volumeDb: 0.0); // OS Mute!
                        int atHostMute = cfgMix.CaptureSnapshot().SpeakerVolPct; // 0
                        cfgMix.UpdateHostControl("speaker", isMute: true, muteValue: false, volumeDb: 0.0); // Unmute
                        cfgMix.UpdateHostControl("speaker", isMute: false, muteValue: false, volumeDb: 0.0); // 100%
                        cfgMix.UpdateProfile(BtAudioRoute.Speaker, 0, micMuted: false, allowBtMic: false); // DualFusion 0% Haptics-only
                        int atProfile0 = cfgMix.CaptureSnapshot().SpeakerVolPct; // 0
                        Check(beforeUac == 80 && atHost100 == 80 && atHost50 is >= 38 and <= 42 && atHostMute == 0 && atProfile0 == 0,
                              $"BtAudioConfigState honors Windows UAC mute and volume scaling alongside explicit Profile.Speaker>=0 (before={beforeUac}, 100%={atHost100}, 50%={atHost50}, mute={atHostMute}, prof0={atProfile0})");

                        // 8c) Game 0x02 audio_control output_path (unset=-1 stereo fallback, 0x00/0x10 mute, 0x20 L_L_R & 0x30 X_X_R right-only)
                        //     + speaker_volume scaling + real BluetoothPacer callback per-field expiry across Game A exit RGB 0x02 -> Game B (B1 + B2)
                        var cfgGame = BluetoothPacer.BtAudioConfigState.CreateDefault();
                        cfgGame.UpdateProfile(BtAudioRoute.Speaker, 100, micMuted: false, allowBtMic: false);
                        var sUnset = cfgGame.CaptureSnapshot();
                        var gOff00 = new byte[47]; gOff00[0] = 0x80; gOff00[7] = 0x00; // L_R_X (headphone only, speaker off)
                        bool chOff00 = cfgGame.UpdateGameAudioControl(gOff00, nowMs: 1_000);
                        var sOff00 = cfgGame.CaptureSnapshot();
                        var gOff10 = new byte[47]; gOff10[0] = 0x80; gOff10[7] = 0x10; // L_L_X (speaker off)
                        cfgGame.UpdateGameAudioControl(gOff10, nowMs: 1_100);
                        var sOff10 = cfgGame.CaptureSnapshot();
                        // Headphone route selected by user must NOT be silenced by game speaker-off
                        cfgGame.UpdateProfile(BtAudioRoute.Headphone, 100, micMuted: false, allowBtMic: false);
                        var sHpNotMuted = cfgGame.CaptureSnapshot();
                        cfgGame.UpdateProfile(BtAudioRoute.Speaker, 100, micMuted: false, allowBtMic: false);
                        // L_L_R (0x20): Left->Headphone, Right->Speaker + 50% game speaker volume (0x50)
                        var gSplit = new byte[47]; gSplit[0] = 0xA0; gSplit[5] = 0x50; gSplit[7] = 0x20;
                        cfgGame.UpdateGameAudioControl(gSplit, nowMs: 1_200);
                        var sSplit = cfgGame.CaptureSnapshot();
                        // X_X_R (0x30): Right->Speaker with non-zero volume (0x64) MUST also set SpeakerRightChannelOnly (B2)
                        var g30On = new byte[47]; g30On[0] = 0xA0; g30On[5] = 0x64; g30On[7] = 0x30;
                        cfgGame.UpdateGameAudioControl(g30On, nowMs: 1_300);
                        var s30On = cfgGame.CaptureSnapshot();
                        // Game speaker_volume = 0x00 explicitly mutes speaker even with output_path=0x30
                        var gVol0 = new byte[47]; gVol0[0] = 0xA0; gVol0[5] = 0x00; gVol0[7] = 0x30;
                        cfgGame.UpdateGameAudioControl(gVol0, nowMs: 1_400);
                        var sVol0 = cfgGame.CaptureSnapshot();
                        Check(!sUnset.SpeakerRightChannelOnly && sUnset.SpeakerVolPct == 100 &&
                              chOff00 && sOff00.SpeakerVolPct == 0 && sOff10.SpeakerVolPct == 0 &&
                              sHpNotMuted.SpeakerVolPct == 100 &&
                              sSplit.SpeakerRightChannelOnly && sSplit.SpeakerVolPct is >= 45 and <= 60 &&
                              s30On.SpeakerRightChannelOnly && s30On.SpeakerVolPct == 100 &&
                              sVol0.SpeakerVolPct == 0 && sVol0.SpeakerRightChannelOnly,
                              "BtAudioConfigState honors unset downmix, 0x00/0x10 speaker mute, 0x20/0x30 right-only routing, speaker_volume scaling, and Headphone isolation");

                        // Live BluetoothPacer callback test for B1:
                        // Game A mutes -> stops stream -> sends exit RGB/trigger 0x02 (must NOT renew audio timestamps!) -> Game B opens stream -> mute expires cleanly;
                        // and Game B partial 0x80-only update survives while Game A's stale 0x20 speaker_volume=0 independently expires.
                        {
                            string gaPipe = $"DualFusion-BtPacerGameAudio-{Guid.NewGuid():N}";
                            using var gaSrv = new System.IO.Pipes.NamedPipeServerStream(
                                gaPipe, System.IO.Pipes.PipeDirection.InOut, 1,
                                System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous,
                                inBufferSize: 4096, outBufferSize: 4096);
                            var gaConn = gaSrv.WaitForConnectionAsync();
                            using var gaCli = new FileStream(@"\\.\pipe\" + gaPipe, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                            Check(gaConn.Wait(1500), "BtPacerGameAudio pipe connected");
                            using var gaDrainCts = new CancellationTokenSource();
                            var gaDrainTask = System.Threading.Tasks.Task.Run(async () =>
                            {
                                var drainBuf = new byte[1024];
                                try
                                {
                                    while (!gaDrainCts.IsCancellationRequested)
                                    {
                                        int n = await gaSrv.ReadAsync(drainBuf, 0, drainBuf.Length, gaDrainCts.Token).ConfigureAwait(false);
                                        if (n <= 0) break;
                                    }
                                }
                                catch { }
                            });
                            try
                            {
                                using var gaStream = new InputStream(gaCli, isBt: true, maxOutputReportLength: 547);
                                using var gaPacer = new BluetoothPacer(gaStream, null, new NoopOpusEncoder(), new NoopOpusDecoder());
                                gaPacer.UpdateConfig(new Profile { Speaker = 100, BtAudio = BtAudioRoute.Speaker }, hidHideActive: true, micMuted: false);

                                // 1) Game A opens audio, mutes via 0x02 (0xA0: route=0x00, vol=0x00)
                                gaPacer.HandleOutputStreamingChangedForTesting(true, nowMs: 1_000);
                                var gaMute = new byte[47]; gaMute[0] = 0xA0; gaMute[5] = 0x00; gaMute[7] = 0x00;
                                gaPacer.EnqueueStatePassthroughForTesting(gaMute, nowMs: 1_100);
                                var snapGaMuted = gaPacer.CaptureAudioConfigForTesting();

                                // 2) Game A stops stream at 20s, then sends exit RGB + trigger reset 0x02 at 20.5s (NO 0x80/0x20 bits!)
                                gaPacer.HandleOutputStreamingChangedForTesting(false, nowMs: 20_000);
                                var gaExitRgb = new byte[47]; gaExitRgb[0] = 0x0C; gaExitRgb[1] = 0x04; gaExitRgb[10] = 0x05; gaExitRgb[21] = 0x05; gaExitRgb[44] = 0x20;
                                gaPacer.EnqueueStatePassthroughForTesting(gaExitRgb, nowMs: 20_500);
                                // Brief <3s reopen must NOT expire Game A's mute
                                gaPacer.HandleOutputStreamingChangedForTesting(true, nowMs: 22_000);
                                var snapBriefReopen = gaPacer.CaptureAudioConfigForTesting();
                                // Proper Game A exit + >=3s gap before Game B opens stream MUST expire stale mute despite exit RGB 0x02
                                gaPacer.HandleOutputStreamingChangedForTesting(false, nowMs: 22_500);
                                gaPacer.EnqueueStatePassthroughForTesting(gaExitRgb, nowMs: 23_000);
                                gaPacer.HandleOutputStreamingChangedForTesting(true, nowMs: 26_000);
                                var snapGameB = gaPacer.CaptureAudioConfigForTesting();

                                // 3) Partial-field update: Game A sets both 0x80=0x00 & 0x20=0x00 -> stops -> Game B sends ONLY 0x80=0x30 -> opens stream >=3s later
                                gaPacer.EnqueueStatePassthroughForTesting(gaMute, nowMs: 30_000);
                                gaPacer.HandleOutputStreamingChangedForTesting(false, nowMs: 31_000);
                                var gbRouteOnly = new byte[47]; gbRouteOnly[0] = 0x80; gbRouteOnly[7] = 0x30;
                                gaPacer.EnqueueStatePassthroughForTesting(gbRouteOnly, nowMs: 32_000);
                                gaPacer.HandleOutputStreamingChangedForTesting(true, nowMs: 35_000);
                                var snapPartial = gaPacer.CaptureAudioConfigForTesting();

                                Check(snapGaMuted.SpeakerVolPct == 0 &&
                                      snapBriefReopen.SpeakerVolPct == 0 &&
                                      snapGameB.SpeakerVolPct == 100 && !snapGameB.SpeakerRightChannelOnly &&
                                      snapPartial.SpeakerVolPct == 100 && snapPartial.SpeakerRightChannelOnly,
                                      $"BluetoothPacer real callbacks expire stale Game A mute despite exit RGB/trigger 0x02 and handle partial 0x80/0x20 updates independently (ga={snapGaMuted.SpeakerVolPct}, brief={snapBriefReopen.SpeakerVolPct}, gb={snapGameB.SpeakerVolPct}, partial={snapPartial.SpeakerVolPct}/{snapPartial.SpeakerRightChannelOnly})");
                            }
                            finally
                            {
                                gaDrainCts.Cancel();
                                try { gaDrainTask.Wait(300); } catch { }
                            }
                        }

                        // 8d) ResampleContinuousTo480 speakerRightOnly=true (0x20 L_L_R & 0x30 X_X_R) blocks ch0 Left bleed,
                        //     plays ch1 Right cleanly, AND clears HPF history on false->true transition (M1 zero transient bleed!)
                        var splitPcm = new short[BluetoothPacer.TickInputFrames * 2];
                        for (int i = 0; i < BluetoothPacer.TickInputFrames; i++)
                        {
                            splitPcm[i * 2] = (short)(Math.Sin(2.0 * Math.PI * 1000.0 * i / 48000.0) * 24000); // ch0 Left (headphone only)
                            splitPcm[i * 2 + 1] = 0; // ch1 Right (silent speaker)
                        }
                        var splitOutSilent = new short[BluetoothPacer.OpusInputFrames * 2];
                        BluetoothPacer.ResamplerState splitSt1 = default;
                        // Prime HPF strongly with Left-only signal in stereo-downmix mode (speakerRightOnly: false)
                        BluetoothPacer.ResampleContinuousTo480(splitPcm, BluetoothPacer.TickInputFrames, splitOutSilent, BluetoothPacer.SpeakerHeadroomGain, ref splitSt1, speakerConditioning: true, speakerRightOnly: false);
                        bool hpfPrimed = Math.Abs(splitSt1.SpkHpX) > 1.0 || Math.Abs(splitSt1.SpkHpY) > 1.0;
                        // Immediately transition to speakerRightOnly: true (e.g. game sent 0x20/0x30) with ch1=0 -> HPF reset yields 0 bleed!
                        bool rightSilentAfterSwitch = BluetoothPacer.ResampleContinuousTo480(splitPcm, BluetoothPacer.TickInputFrames, splitOutSilent, BluetoothPacer.SpeakerHeadroomGain, ref splitSt1, speakerConditioning: true, speakerRightOnly: true);
                        int maxLeftBleed = 0;
                        for (int i = 0; i < splitOutSilent.Length; i++) maxLeftBleed = Math.Max(maxLeftBleed, Math.Abs((int)splitOutSilent[i]));
                        for (int i = 0; i < BluetoothPacer.TickInputFrames; i++)
                            splitPcm[i * 2 + 1] = (short)(Math.Sin(2.0 * Math.PI * 1000.0 * i / 48000.0) * 20000); // ch1 Right speaker signal
                        var splitOutAudible = new short[BluetoothPacer.OpusInputFrames * 2];
                        BluetoothPacer.ResamplerState splitSt2 = default;
                        bool rightAudibleActive = BluetoothPacer.ResampleContinuousTo480(splitPcm, BluetoothPacer.TickInputFrames, splitOutAudible, BluetoothPacer.SpeakerHeadroomGain, ref splitSt2, speakerConditioning: true, speakerRightOnly: true);
                        int maxRightSignal = 0;
                        for (int i = 0; i < splitOutAudible.Length; i++) maxRightSignal = Math.Max(maxRightSignal, Math.Abs((int)splitOutAudible[i]));
                        Check(hpfPrimed && !rightSilentAfterSwitch && maxLeftBleed == 0 && rightAudibleActive && maxRightSignal > 5000,
                              $"speakerRightOnly (0x20/0x30) resets HPF on switch (primed={hpfPrimed}) to eliminate transient Left bleed (bleed={maxLeftBleed}) while playing Right speaker audio (peak={maxRightSignal})");

                        // 8e) UsbAudioBridge honors virtual UAC speaker mute/volume strictly on ch0/ch1 while preserving ch2/ch3 HD haptics
                        using var usbBridgeUac = new UsbAudioBridge(null, bufferPool: null, startWorker: false);
                        usbBridgeUac.HandleAudioControlChanged("speaker", isMute: true, muteValue: true, volumeDb: 0);
                        int uacMutedPct = usbBridgeUac.EffectiveSpeakerPctForTesting;
                        usbBridgeUac.HandleAudioControlChanged("speaker", isMute: true, muteValue: false, volumeDb: 0);
                        usbBridgeUac.HandleAudioControlChanged("speaker", isMute: false, muteValue: false, volumeDb: -12.0);
                        int uacHalfPct = usbBridgeUac.EffectiveSpeakerPctForTesting;
                        var quadSrc = new byte[4 * 8]; // 4 frames, 4ch
                        for (int i = 0; i < 4; i++)
                        {
                            BinaryPrimitives.WriteInt16LittleEndian(quadSrc.AsSpan(i * 8 + 0, 2), 20000);
                            BinaryPrimitives.WriteInt16LittleEndian(quadSrc.AsSpan(i * 8 + 2), -20000);
                            BinaryPrimitives.WriteInt16LittleEndian(quadSrc.AsSpan(i * 8 + 4, 2), 16000);
                            BinaryPrimitives.WriteInt16LittleEndian(quadSrc.AsSpan(i * 8 + 6, 2), -16000);
                        }
                        var quadMuted = new byte[4 * 8];
                        UsbAudioBridge.PackToQuad(quadSrc, 4, 4, quadMuted, hapticPct: 100, speakerPct: 0);
                        short mSpkL = BinaryPrimitives.ReadInt16LittleEndian(quadMuted.AsSpan(0, 2));
                        short mSpkR = BinaryPrimitives.ReadInt16LittleEndian(quadMuted.AsSpan(2, 2));
                        short mHapL = BinaryPrimitives.ReadInt16LittleEndian(quadMuted.AsSpan(4, 2));
                        short mHapR = BinaryPrimitives.ReadInt16LittleEndian(quadMuted.AsSpan(6, 2));
                        var quadHalf = new byte[4 * 8];
                        UsbAudioBridge.PackToQuad(quadSrc, 4, 4, quadHalf, hapticPct: 100, speakerPct: 50);
                        short hSpkL = BinaryPrimitives.ReadInt16LittleEndian(quadHalf.AsSpan(0, 2));
                        short hHapL = BinaryPrimitives.ReadInt16LittleEndian(quadHalf.AsSpan(4, 2));
                        var stereoMuted = new byte[4 * 4];
                        UsbAudioBridge.PackToStereo(quadSrc, 4, 4, stereoMuted, speakerPct: 0);
                        short stSpkL = BinaryPrimitives.ReadInt16LittleEndian(stereoMuted.AsSpan(0, 2));
                        var scaleBuf = (byte[])quadSrc.Clone();
                        UsbAudioBridge.ScaleSpeakerInPlace(scaleBuf, 4, 4, 25);
                        short scSpkL = BinaryPrimitives.ReadInt16LittleEndian(scaleBuf.AsSpan(0, 2));
                        short scHapL = BinaryPrimitives.ReadInt16LittleEndian(scaleBuf.AsSpan(4, 2));
                        Check(uacMutedPct == 0 && uacHalfPct is >= 48 and <= 52 &&
                              mSpkL == 0 && mSpkR == 0 && mHapL == 16000 && mHapR == -16000 &&
                              hSpkL == 10000 && hHapL == 16000 &&
                              stSpkL == 0 && scSpkL == 5000 && scHapL == 16000,
                              "UsbAudioBridge honors virtual UAC speaker mute/volume on ch0/ch1 while preserving ch2/ch3 HD haptics");
                    }
                }

                // === Long-Run (70-80 min) Latency/Stutter & Wraparound Regression Suite ===
                {
                    // 1) TrayScrollHookPolicy + Win32 RECT exclusive bounds (B1, B4, M1, M2):
                    // WH_MOUSE_LL stays strictly unhooked during 80 min gameplay, arms only on tray hover,
                    // stays armed while hovering/scrolling, retries unhook on transient failure, suspends cleanly
                    // for Headless->WinUI handoff while preserving Enabled, and honors Win32 exclusive Right/Bottom.
                    var hookPol = new TrayScrollHookPolicy();
                    bool unhookOnEnable = hookPol.SetEnabled(true);
                    bool idleDuring80MinGameplay = !hookPol.HookActive &&
                        !hookPol.ShouldUnhookOnIdleCheck(4_800_000, cursorInsideTrayRect: false);
                    bool armedOnHover = hookPol.OnTrayHover(4_800_100) && hookPol.HookActive;
                    bool secondHoverNoop = !hookPol.OnTrayHover(4_800_150) && hookPol.HookActive;
                    bool staysWhileInside = !hookPol.ShouldUnhookOnIdleCheck(4_820_000, cursorInsideTrayRect: true) && hookPol.HookActive;
                    hookPol.OnTrayWheel(4_821_000);
                    bool staysBeforeIdleCutoff = !hookPol.ShouldUnhookOnIdleCheck(4_821_000 + TrayScrollHookPolicy.IdleUnhookMs - 1, cursorInsideTrayRect: false) && hookPol.HookActive;
                    bool unhooksAfterIdle = hookPol.ShouldUnhookOnIdleCheck(4_821_000 + TrayScrollHookPolicy.IdleUnhookMs, cursorInsideTrayRect: false) && !hookPol.HookActive;
                    bool rearmsOnNextHover = hookPol.OnTrayHover(4_900_000) && hookPol.HookActive;
                    // M2: Headless->WinUI handoff suspends hook while preserving Enabled so WinUI re-arms on hover.
                    bool handoffSuspends = hookPol.SuspendForHandoff() && !hookPol.HookActive && hookPol.Enabled;
                    bool rearmsAfterHandoff = hookPol.OnTrayHover(4_900_200) && hookPol.HookActive;
                    // B1: Transient UnhookWindowsHookEx failure marks retry needed so next idle check retries unhook.
                    bool unhooksOnDisable = hookPol.SetEnabled(false) && !hookPol.HookActive;
                    hookPol.MarkUnhookRetryNeeded();
                    bool retryUnhookOnNextTick = hookPol.HookActive &&
                        hookPol.ShouldUnhookOnIdleCheck(4_900_300, cursorInsideTrayRect: true) && !hookPol.HookActive;
                    bool blockedWhenDisabled = !hookPol.OnTrayHover(4_900_500) && !hookPol.HookActive;
                    // M1: Re-enabling after Explorer/TaskbarCreated restores hover arming cleanly.
                    hookPol.SetEnabled(true);
                    bool failRetryOk = hookPol.OnTrayHover(4_901_000) && hookPol.HookActive;
                    hookPol.MarkHookInstallFailed();
                    failRetryOk &= !hookPol.HookActive && hookPol.OnTrayHover(4_901_100) && hookPol.HookActive;
                    bool taskbarResetUnhooks = hookPol.ResetForTaskbarRecreate() && !hookPol.HookActive && hookPol.Enabled;
                    // B4: Win32 PtInRect exclusive right/bottom boundary check + M2 handoff taskbar-class validation.
                    bool rectBoundsOk = Shell.PointInWinRect(100, 200, 100, 200, 124, 224) &&
                                        Shell.PointInWinRect(123, 223, 100, 200, 124, 224) &&
                                        !Shell.PointInWinRect(124, 200, 100, 200, 124, 224) &&
                                        !Shell.PointInWinRect(100, 224, 100, 200, 124, 224);
                    bool handoffClassGateOk =
                        Shell.ShouldRearmAfterHandoff(true, new nint(1), "Shell_TrayWnd") &&
                        Shell.ShouldRearmAfterHandoff(true, new nint(1), "Shell_SecondaryTrayWnd") &&
                        Shell.ShouldRearmAfterHandoff(true, new nint(1), "NotifyIconOverflowWindow") &&
                        Shell.ShouldRearmAfterHandoff(true, new nint(1), "TopLevelWindowForOverflowXamlIsland") &&
                        !Shell.ShouldRearmAfterHandoff(true, new nint(1), "UnrealWindow") &&
                        !Shell.ShouldRearmAfterHandoff(true, new nint(1), "Chrome_WidgetWin_1") &&
                        !Shell.ShouldRearmAfterHandoff(true, new nint(1), "Progman") &&
                        !Shell.ShouldRearmAfterHandoff(true, new nint(1), "") &&
                        !Shell.ShouldRearmAfterHandoff(true, 0, "Shell_TrayWnd") &&
                        !Shell.ShouldRearmAfterHandoff(false, new nint(1), "Shell_TrayWnd");
                    Check(!unhookOnEnable && idleDuring80MinGameplay && armedOnHover && secondHoverNoop &&
                          staysWhileInside && staysBeforeIdleCutoff && unhooksAfterIdle && rearmsOnNextHover &&
                          handoffSuspends && rearmsAfterHandoff && unhooksOnDisable && retryUnhookOnNextTick &&
                          blockedWhenDisabled && failRetryOk && taskbarResetUnhooks && rectBoundsOk && handoffClassGateOk,
                          "TrayScrollHookPolicy, PointInWinRect & handoff tray-class gate enforce on-demand WH_MOUSE_LL, reject non-taskbar occlusion, and honor exclusive RECT bounds");

                    // 2) ForegroundMonitor (B2, B3, M4):
                    // (a) Real Win32 single-handle verification: 1,200 unrelated transitions leak 0 handles;
                    //     PID with mismatched exe path is rejected (PID-reuse proof); real self exe path succeeds and cleans up on unbind.
                    {
                        var fgCfg = new Settings();
                        using var fgMon = new ForegroundMonitor(fgCfg, installHook: false);
                        int selfPid = Environment.ProcessId;
                        string selfExe = Native.ImagePath(selfPid);
                        for (int k = 0; k < 1200; k++)
                            fgMon.ObservePathCore($@"C:\Apps\UnrelatedApp_{k % 250}.exe", selfPid, notify: false);
                        bool zeroLeakUnwatched = fgMon.TrackedCount == 0 && !fgMon.HasAnyRunning && fgMon.WatchedCount == 0;

                        // B2 live Win32 check: watched fake path != selfExe -> rejected by QueryFullProcessImageNameW on opened handle!
                        string mismatchedGame = @"C:\Games\MismatchedPidReuse.exe";
                        fgCfg.Bind(mismatchedGame);
                        fgMon.SyncWatchPaths(fgCfg);
                        fgMon.ObservePathCore(mismatchedGame, selfPid, notify: false);
                        bool pidReuseRejectedLive = fgMon.TrackedCount == 0 && !fgMon.IsRunning(mismatchedGame);

                        // Real self exe matches QueryFullProcessImageNameW on the opened handle -> tracked & cleaned up on unbind.
                        fgCfg.Profiles.RemoveAt(1);
                        bool realSelfOk = true;
                        if (!string.IsNullOrEmpty(selfExe))
                        {
                            fgCfg.Bind(selfExe);
                            fgMon.SyncWatchPaths(fgCfg);
                            fgMon.ObservePathCore(selfExe, selfPid, notify: false);
                            bool trackedSelf = fgMon.WatchedCount == 1 && fgMon.TrackedCount == 1 &&
                                               fgMon.IsRunning(selfExe) && fgMon.HasAnyRunning;
                            fgCfg.Profiles.RemoveAt(1);
                            bool removedChanged = fgMon.SyncWatchPaths(fgCfg);
                            realSelfOk = trackedSelf && removedChanged && fgMon.TrackedCount == 0 && !fgMon.HasAnyRunning && fgMon.WatchedCount == 0;
                        }
                        Check(zeroLeakUnwatched && pidReuseRejectedLive && realSelfOk,
                              $"ForegroundMonitor live Win32 handle scoping & single-handle PID-reuse rejection (zeroLeak={zeroLeakUnwatched}, pidReuseRejected={pidReuseRejectedLive}, realSelf={realSelfOk})");
                    }

                    // (b) Deterministic B2/B3/M4 checks: TryVerifyOpenedProcessHandle disposal, Toolhelp unopenable first PID
                    //     not dropping bucket, multi-instance A1+A2 survival, background A3 urgent replacement bypassing 5s throttle, and post-Dispose fail-closed.
                    {
                        using var hMismatch = new Microsoft.Win32.SafeHandles.SafeProcessHandle(new nint(1001), ownsHandle: false);
                        var resMismatch = ForegroundMonitor.TryVerifyOpenedProcessHandle(hMismatch, @"C:\Games\GameA.exe", _ => @"C:\Windows\notepad.exe", _ => true);
                        using var hDead = new Microsoft.Win32.SafeHandles.SafeProcessHandle(new nint(1002), ownsHandle: false);
                        var resDead = ForegroundMonitor.TryVerifyOpenedProcessHandle(hDead, @"C:\Games\GameA.exe", _ => @"C:\Games\GameA.exe", _ => false);
                        using var hGood = new Microsoft.Win32.SafeHandles.SafeProcessHandle(new nint(1003), ownsHandle: false);
                        var resGood = ForegroundMonitor.TryVerifyOpenedProcessHandle(hGood, @"C:\Games\GameA.exe", _ => @"C:\Games\GameA.exe", _ => true);
                        bool verifyHelperOk = resMismatch == null && hMismatch.IsClosed &&
                                              resDead == null && hDead.IsClosed &&
                                              ReferenceEquals(resGood, hGood) && !hGood.IsClosed;

                        string gameA = @"C:\Games\MultiGame.exe";
                        var alive = new Dictionary<int, bool> { [2001] = false, [2002] = true, [2003] = true, [2004] = true, [2005] = true };
                        var openable = new HashSet<int> { 2002, 2003, 2004, 2005 }; // 2001 cannot be opened (e.g. exiting/protected)
                        var handlesByPid = new Dictionary<int, Microsoft.Win32.SafeHandles.SafeProcessHandle>();
                        var pidByHandle = new Dictionary<Microsoft.Win32.SafeHandles.SafeProcessHandle, int>(ReferenceEqualityComparer.Instance);
                        var procTable = new List<(int Pid, string ExeName, string FullPath)>
                        {
                            (2001, "MultiGame.exe", gameA),
                            (2002, "MultiGame.exe", gameA),
                        };

                        Microsoft.Win32.SafeHandles.SafeProcessHandle? FakeOpen(string expected, int pid)
                        {
                            if (!openable.Contains(pid) || !alive.TryGetValue(pid, out bool isAlive) || !isAlive) return null;
                            var h = new Microsoft.Win32.SafeHandles.SafeProcessHandle(new nint(3000 + pid), ownsHandle: false);
                            handlesByPid[pid] = h;
                            pidByHandle[h] = pid;
                            return h;
                        }
                        bool FakeAlive(Microsoft.Win32.SafeHandles.SafeProcessHandle h) =>
                            pidByHandle.TryGetValue(h, out int pid) && alive.TryGetValue(pid, out bool isLive) && isLive;

                        var multiCfg = new Settings();
                        int boundGameIdx = multiCfg.Bind(gameA);
                        var boundGameProf = multiCfg.Profiles[boundGameIdx];
                        int fgEvents = 0;
                        var fgMulti = new ForegroundMonitor(multiCfg, installHook: false, FakeOpen, FakeAlive, () => procTable);
                        fgMulti.ForegroundChanged += _ => fgEvents++;

                        // B3a: First PID (2001) fails to open -> bucket must NOT be dropped; sibling PID 2002 gets tracked!
                        bool sweep1 = fgMulti.SweepMissingWatchPaths(multiCfg, nowTick: 10_000, force: true);
                        bool b3aOk = sweep1 && fgMulti.TrackedCount == 1 && fgMulti.IsRunning(gameA);

                        // B3b-1: Second instance (2003) observed -> both 2002 & 2003 tracked; 2002 exits -> 2003 keeps gameA running!
                        fgMulti.ObservePathCore(gameA, 2003, notify: true);
                        bool bothTracked = fgMulti.TrackedCount == 2 && fgEvents == 1;
                        alive[2002] = false;
                        bool prunedChangedPathSet = fgMulti.PruneExitedTracked();
                        bool survivorOk = !prunedChangedPathSet && fgMulti.TrackedCount == 1 &&
                                          handlesByPid[2002].IsClosed && !handlesByPid[2003].IsClosed &&
                                          fgMulti.IsRunning(gameA) && fgMulti.HasAnyRunning;

                        // B3b-2: Remaining tracked instance (2003) exits while background sibling (2004) exists;
                        // SweepMissingWatchPaths at +100ms (inside 5000ms throttle!) MUST run urgent replacement scan and track 2004.
                        procTable.Clear();
                        procTable.Add((2004, "MultiGame.exe", gameA));
                        alive[2003] = false;
                        bool urgentReplaced = fgMulti.SweepMissingWatchPaths(multiCfg, nowTick: 10_100, force: false);
                        bool urgentOk = urgentReplaced && handlesByPid[2003].IsClosed &&
                                        fgMulti.TrackedCount == 1 && fgMulti.IsRunning(gameA) && !handlesByPid[2004].IsClosed;

                        // B3b-3: Event-first race — foreground switches to Explorer BEFORE SweepMissingWatchPaths runs,
                        // right as tracked 2004 exits while background sibling 2005 is alive: Settings.Resolve() calling
                        // IsRunning(gameA) MUST perform targeted replacement and keep boundGameProf active (zero fallback)!
                        procTable.Clear();
                        procTable.Add((2005, "MultiGame.exe", gameA));
                        alive[2004] = false;
                        var resolvedEventFirst = multiCfg.Resolve(@"C:\Windows\explorer.exe", boundGameProf, fgMulti.IsRunning);
                        bool eventFirstOk = ReferenceEquals(resolvedEventFirst, boundGameProf) &&
                                            handlesByPid[2004].IsClosed &&
                                            fgMulti.TrackedCount == 1 &&
                                            !handlesByPid[2005].IsClosed &&
                                            fgMulti.HasAnyRunning;

                        // M4: Dispose closes all handles, clears state/events, and subsequent calls fail closed.
                        fgMulti.Dispose();
                        bool disposedClean = handlesByPid[2005].IsClosed && fgMulti.TrackedCount == 0 &&
                                             fgMulti.WatchedCount == 0 && fgMulti.CurrentPath == "" && !fgMulti.HasAnyRunning;
                        fgMulti.ObservePathCore(gameA, 2005, notify: true);
                        bool postDisposeBlocked = !fgMulti.SyncWatchPaths(multiCfg) &&
                                                  !fgMulti.SweepMissingWatchPaths(multiCfg, nowTick: 20_000, force: true) &&
                                                  !fgMulti.PruneExitedTracked() &&
                                                  !fgMulti.IsRunning(gameA) &&
                                                  fgMulti.TrackedCount == 0 && fgEvents == 1;

                        Check(verifyHelperOk && b3aOk && bothTracked && survivorOk && urgentOk && eventFirstOk && disposedClean && postDisposeBlocked,
                              $"ForegroundMonitor B2/B3/M4 verified (verify={verifyHelperOk}, b3a={b3aOk}, multi={bothTracked}/{survivorOk}, urgent={urgentOk}, eventFirst={eventFirstOk}, dispose={disposedClean}/{postDisposeBlocked})");
                    }

                    // 3) InputStream exclusive Read() buffer reuse (zero per-report alloc on normal path) + safe detach on timeout
                    {
                        string pipeName = "DualFusion-ReadReuse-" + Guid.NewGuid().ToString("N");
                        using var server = new System.IO.Pipes.NamedPipeServerStream(
                            pipeName,
                            System.IO.Pipes.PipeDirection.InOut,
                            1,
                            System.IO.Pipes.PipeTransmissionMode.Byte,
                            System.IO.Pipes.PipeOptions.Asynchronous,
                            inBufferSize: 4096,
                            outBufferSize: 4096);
                        var waitConn = server.WaitForConnectionAsync();
                        using var clientFs = new FileStream(@"\\.\pipe\" + pipeName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                        Check(waitConn.Wait(1000), "InputStream ReadReuse pipe connected");
                        using var stream = new InputStream(clientFs);
                        var tx = new byte[64];
                        var rx = new byte[64];
                        bool allMatched = true;
                        for (int k = 0; k < 200; k++)
                        {
                            tx[0] = 0x01;
                            tx[1] = (byte)(k & 0xFF);
                            tx[63] = (byte)((k * 7) & 0xFF);
                            server.Write(tx, 0, tx.Length);
                            int got = stream.Read(rx, wait: 500);
                            if (got != 64 || rx[0] != tx[0] || rx[1] != tx[1] || rx[63] != tx[63])
                            {
                                allMatched = false;
                                break;
                            }
                        }
                        int allocsAfter200 = stream.ExclusiveReadBufAllocCountForTesting;

                        // Timeout must never recycle the timed-out buffer into the next read:
                        // whether the async FileStream cancels cleanly (OperationCanceledException) or detaches,
                        // completedCleanly stays false so the next read allocates a fresh buffer (and steady-state reuse resumes after).
                        bool timedOut = false;
                        try { stream.Read(rx, wait: 25); }
                        catch (TimeoutException) { timedOut = true; }
                        tx[1] = 0xAB;
                        tx[63] = 0xCD;
                        server.Write(tx, 0, tx.Length);
                        int gotAfterTimeout = 0;
                        int recoveryRetries = 0;
                        try
                        {
                            gotAfterTimeout = stream.Read(rx, wait: 500);
                        }
                        catch (TimeoutException)
                        {
                            // If the previous read detached and consumed the first write, send one more frame.
                            recoveryRetries = 1;
                            server.Write(tx, 0, tx.Length);
                            gotAfterTimeout = stream.Read(rx, wait: 500);
                        }
                        int allocsAfterDetach = stream.ExclusiveReadBufAllocCountForTesting;
                        bool firstRecoveryPayloadOk = gotAfterTimeout == 64 && rx[1] == 0xAB && rx[63] == 0xCD;
                        // Subsequent steady-state read after recovery must reuse the fresh buffer with zero new allocations.
                        tx[1] = 0xEF;
                        tx[63] = 0x12;
                        server.Write(tx, 0, tx.Length);
                        int gotAfterRecovery = stream.Read(rx, wait: 500);
                        int allocsAfterSteady = stream.ExclusiveReadBufAllocCountForTesting;
                        bool detachFreshOk = timedOut && firstRecoveryPayloadOk && gotAfterRecovery == 64 &&
                                             rx[1] == 0xEF && rx[63] == 0x12 &&
                                             allocsAfterDetach >= 2 && allocsAfterDetach <= 2 + recoveryRetries &&
                                             allocsAfterSteady == allocsAfterDetach;
                        Check(allMatched && allocsAfter200 == 1 && detachFreshOk,
                              $"InputStream exclusive Read() reuses buffer across 200 reads (allocs={allocsAfter200}) and detaches safely on timeout (allocsAfterDetach={allocsAfterDetach}, retries={recoveryRetries}, steady={allocsAfterSteady})");
                    }

                    // 4) Engine.ComputeCompositeAudioPollMs (M5): exact boundaries 19_999 / 20_000 / 59_999 / 60_000 & mounting without warning
                    Check(Engine.ComputeCompositeAudioPollMs(stillMounting: true, elapsedSinceMountMs: 19_999, hasWarning: false) == 1500 &&
                          Engine.ComputeCompositeAudioPollMs(stillMounting: true, elapsedSinceMountMs: 20_000, hasWarning: false) == 5000 &&
                          Engine.ComputeCompositeAudioPollMs(stillMounting: true, elapsedSinceMountMs: 59_999, hasWarning: false) == 5000 &&
                          Engine.ComputeCompositeAudioPollMs(stillMounting: true, elapsedSinceMountMs: 60_000, hasWarning: false) == 15000 &&
                          Engine.ComputeCompositeAudioPollMs(stillMounting: false, elapsedSinceMountMs: 59_999, hasWarning: true) == 5000 &&
                          Engine.ComputeCompositeAudioPollMs(stillMounting: false, elapsedSinceMountMs: 60_000, hasWarning: true) == 15000 &&
                          Engine.ComputeCompositeAudioPollMs(stillMounting: false, elapsedSinceMountMs: 4_500_000, hasWarning: true) == 15000 &&
                          Engine.ComputeCompositeAudioPollMs(stillMounting: false, elapsedSinceMountMs: 4_500_000, hasWarning: false) == 60000,
                          "Engine.ComputeCompositeAudioPollMs enforces exact 20s/60s boundaries for mounting (with or without warning) and steady-state backoff");

                    // 5) M8: Production-path wraparound tests — QPC crossing 2^32 & SensorTimestamp crossing EXACT 0u,
                    //    real BluetoothPacer.PopAudioFrame / PopHapticsFrame across int.MaxValue -> int.MinValue with
                    //    per-sample monotonic sequence continuity (prebuf, steady read, hard trim, underrun), and IIR denormal flush.
                    {
                        var wrapCol = new TelemetryCollector();
                        var wrapSnap = new TelemetrySnapshot();
                        const double fakeFreq = 1_000_000.0;
                        long qpc = (long)uint.MaxValue - 1000L; // crosses exact 2^32 us (71.58 min) during loop!
                        bool qpcCrossed2p32 = false;
                        uint ts = unchecked(0u - 30_000u); // 10 frames @ 3000 ticks -> hits EXACT 0u on k=9!
                        bool hitExactZero = false;
                        for (int k = 0; k < 200; k++)
                        {
                            long prevQ = qpc;
                            qpc += 1000;
                            if (prevQ <= uint.MaxValue && qpc > uint.MaxValue) qpcCrossed2p32 = true;
                            ts = unchecked(ts + 3000u);
                            if (ts == 0u) hitExactZero = true;
                            var rf = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, false, SensorTimestamp: ts);
                            wrapCol.Record(rf, qpc, pipelineUs: 30.0, tickFrequency: fakeFreq);
                        }
                        wrapCol.CopyTo(wrapSnap);
                        bool telemetryWrapOk = qpcCrossed2p32 && hitExactZero && wrapSnap.HasSensorClock && wrapSnap.DroppedFrames == 0 &&
                                               wrapSnap.MeasuredHz is >= 950 and <= 1050;

                        var ds4Wrap = new byte[63];
                        var rawDs5 = new byte[64];
                        rawDs5[0] = 0x01;
                        BinaryPrimitives.WriteUInt32LittleEndian(rawDs5.AsSpan(28, 4), 0xFFFF_FFF0u);
                        SonyReport.PackDs4Ex(ds4Wrap, default, rawDs5, counter: 1, touch: false);
                        ushort ds4Ts1 = BinaryPrimitives.ReadUInt16LittleEndian(ds4Wrap.AsSpan(9, 2));
                        BinaryPrimitives.WriteUInt32LittleEndian(rawDs5.AsSpan(28, 4), 0u);
                        SonyReport.PackDs4Ex(ds4Wrap, default, rawDs5, counter: 2, touch: false);
                        ushort ds4TsZero = BinaryPrimitives.ReadUInt16LittleEndian(ds4Wrap.AsSpan(9, 2));
                        BinaryPrimitives.WriteUInt32LittleEndian(rawDs5.AsSpan(28, 4), 0x0000_0010u);
                        SonyReport.PackDs4Ex(ds4Wrap, default, rawDs5, counter: 3, touch: false);
                        ushort ds4Ts2 = BinaryPrimitives.ReadUInt16LittleEndian(ds4Wrap.AsSpan(9, 2));
                        bool ds4WrapOk = ds4Ts1 == 0xFFFF && ds4TsZero == 0x0000 && ds4Ts2 == 0x0001;

                        // Real BluetoothPacer.PopAudioFrame across int.MaxValue -> int.MinValue:
                        // (a) pre-buffer wait (<AudioPrebufFrames) -> primed -> sample-by-sample monotonic continuity across wrap
                        const int ringFrames = 8192;
                        const int ringMask = ringFrames - 1;
                        static short SeqSampleL(int seq) => (short)(((seq * 37 + 13) & 0x3FFF) + 1);
                        static short SeqSampleR(int seq) => (short)-SeqSampleL(seq);
                        var audRing = new short[ringFrames * 2];
                        var audDest = new short[BluetoothPacer.MaxDriftInputFrames * 2];
                        int audR = int.MaxValue - 600;
                        int audW = audR;
                        int audWriteSeq = 0;
                        void WriteAudioSeqFrames(int count)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                int idx = (unchecked(audW + i) & ringMask) * 2;
                                int seqId = audWriteSeq++;
                                audRing[idx] = SeqSampleL(seqId);
                                audRing[idx + 1] = SeqSampleR(seqId);
                            }
                            audW = unchecked(audW + count);
                        }
                        static bool VerifySeqSlice(short[] dest, int startSeq, int count)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                if (dest[i * 2] != SeqSampleL(startSeq + i) || dest[i * 2 + 1] != SeqSampleR(startSeq + i))
                                    return false;
                            }
                            return true;
                        }

                        bool primed = false;
                        WriteAudioSeqFrames(BluetoothPacer.AudioPrebufFrames - 100); // spans across int.MaxValue -> int.MinValue!
                        bool prebufHeld = !BluetoothPacer.PopAudioFrame(audRing, ref audR, ref audW, audDest, streaming: true, ref primed,
                            out int popped0, out bool ur0, out bool tr0, out int rem0) &&
                            !primed && popped0 == 0 && !ur0 && !tr0 && rem0 == BluetoothPacer.AudioPrebufFrames - 100;

                        WriteAudioSeqFrames(100); // now avail == AudioPrebufFrames (1280), audW < 0 < audR
                        bool popWrapOk = BluetoothPacer.PopAudioFrame(audRing, ref audR, ref audW, audDest, streaming: true, ref primed,
                            out int popped1, out bool ur1, out bool tr1, out int rem1) &&
                            primed && popped1 == BluetoothPacer.TickInputFrames && !ur1 && !tr1 &&
                            rem1 == BluetoothPacer.AudioPrebufFrames - BluetoothPacer.TickInputFrames &&
                            VerifySeqSlice(audDest, 0, popped1);

                        // Pop once more so audR itself crosses int.MaxValue -> int.MinValue, verifying every single sample, then underrun (<512 left)
                        bool popCrossR = BluetoothPacer.PopAudioFrame(audRing, ref audR, ref audW, audDest, streaming: true, ref primed,
                            out int popped2, out bool ur2, out bool tr2, out int rem2) &&
                            primed && audR < 0 && popped2 >= 510 && !ur2 && !tr2 && rem2 < BluetoothPacer.TickInputFrames &&
                            VerifySeqSlice(audDest, popped1, popped2);
                        int audRBeforeUr = audR;
                        bool urCrossOk = !BluetoothPacer.PopAudioFrame(audRing, ref audR, ref audW, audDest, streaming: true, ref primed,
                            out int popped3, out bool ur3, out bool tr3, out int rem3) &&
                            !primed && ur3 && !tr3 && popped3 == 0 && audR == audRBeforeUr && rem3 == rem2;

                        // (b) Hard trim across int.MaxValue -> int.MinValue in PopAudioFrame & PopHapticsFrame with per-sample verification
                        int trimR = int.MaxValue - 1000;
                        int trimTotal = BluetoothPacer.AudioHardTrimFrames + 500;
                        int trimW = unchecked(trimR + trimTotal); // audW < 0 < audR, avail > 3584
                        for (int i = 0; i < trimTotal; i++)
                        {
                            int idx = (unchecked(trimR + i) & ringMask) * 2;
                            audRing[idx] = SeqSampleL(i);
                            audRing[idx + 1] = SeqSampleR(i);
                        }
                        int expectedTrimStartSeq = trimTotal - (BluetoothPacer.TickInputFrames + BluetoothPacer.AudioTargetCushionFrames);
                        bool trimPrimed = true;
                        bool audTrimWrapOk = BluetoothPacer.PopAudioFrame(audRing, ref trimR, ref trimW, audDest, streaming: true, ref trimPrimed,
                            out int trimPopped, out bool trimUr, out bool trimDid, out int trimRem) &&
                            trimDid && !trimUr && trimPopped == BluetoothPacer.TickInputFrames &&
                            trimRem == BluetoothPacer.AudioTargetCushionFrames && trimR < 0 &&
                            VerifySeqSlice(audDest, expectedTrimStartSeq, trimPopped);

                        var hapRing = new short[ringFrames * 2];
                        var hapDest = new short[BluetoothPacer.TickInputFrames * 2];
                        int hapR = int.MaxValue - 300;
                        int hapTotal = BluetoothPacer.TickInputFrames * 7;
                        int hapW = unchecked(hapR + hapTotal); // exceeds hardTrimLimit (5x) across wrap
                        for (int i = 0; i < hapTotal; i++)
                        {
                            int idx = (unchecked(hapR + i) & ringMask) * 2;
                            hapRing[idx] = SeqSampleL(i);
                            hapRing[idx + 1] = SeqSampleR(i);
                        }
                        int expectedHapTrimSeq = hapTotal - (BluetoothPacer.TickInputFrames * 2);
                        bool hapTrimWrapOk = BluetoothPacer.PopHapticsFrame(hapRing, ref hapR, ref hapW, hapDest,
                            needed: BluetoothPacer.TickInputFrames,
                            targetCushion: BluetoothPacer.TickInputFrames,
                            hardTrimLimit: BluetoothPacer.TickInputFrames * 5) &&
                            unchecked(hapW - hapR) == BluetoothPacer.TickInputFrames &&
                            VerifySeqSlice(hapDest, expectedHapTrimSeq, BluetoothPacer.TickInputFrames) && hapR < 0;

                        // DownsampleHaptics512To32 IIR denormal flush-to-zero after impulse -> long silence
                        var imp512 = new short[BluetoothPacer.TickInputFrames * 2];
                        imp512[0] = 28000; imp512[1] = -28000;
                        var zero512 = new short[BluetoothPacer.TickInputFrames * 2];
                        var out64 = new byte[64];
                        BluetoothPacer.BiquadState bqL = default, bqR = default;
                        BluetoothPacer.DownsampleHaptics512To32(imp512, out64, 1.0, ref bqL, ref bqR);
                        for (int blk = 0; blk < 200; blk++)
                            BluetoothPacer.DownsampleHaptics512To32(zero512, out64, 1.0, ref bqL, ref bqR);
                        bool denormalFlushed = bqL.HpY == 0.0 && bqL.Y1 == 0.0 && bqL.Y2 == 0.0 &&
                                               bqR.HpY == 0.0 && bqR.Y1 == 0.0 && bqR.Y2 == 0.0;

                        Check(telemetryWrapOk && ds4WrapOk && prebufHeld && popWrapOk && popCrossR && urCrossOk &&
                              audTrimWrapOk && hapTrimWrapOk && denormalFlushed,
                              $"70+ min production wraparound & DSP invariants verified (telemetryZeroWrap={telemetryWrapOk}, ds4Wrap={ds4WrapOk}, audRing={prebufHeld}/{popWrapOk}/{popCrossR}/{urCrossOk}/{audTrimWrapOk}, hapTrim={hapTrimWrapOk}, denormal={denormalFlushed})");
                    }
                }

                // ---- Bluetooth 30-33Hz Sniff Investigation & Anti-Sniff Regression Suite (c_shll82) ----
                {
                    // 1) Zero-flag 0x31 BT keepalive packet: valid CRC32(0xA2), rolling seq, zero flag bytes
                    var kaBuf = new byte[78];
                    int kaLen = Reports.WriteBtKeepAlive31(kaBuf, 5);
                    bool kaBodyZero = true;
                    for (int kaByteIdx = 3; kaByteIdx < 50; kaByteIdx++) if (kaBuf[kaByteIdx] != 0) { kaBodyZero = false; break; }
                    uint kaExpectedCrc = Reports.Crc(0xa2, kaBuf.AsSpan(0, 74));
                    uint kaActualCrc = BinaryPrimitives.ReadUInt32LittleEndian(kaBuf.AsSpan(74, 4));
                    Check(kaLen == 78 && kaBuf[0] == 0x31 && kaBuf[1] == 0x50 && kaBuf[2] == 0x10 &&
                          kaBodyZero && kaActualCrc == kaExpectedCrc,
                          "WriteBtKeepAlive31 emits 78B zero-flag 0x31 packet with rolling seq and valid 0xA2 CRC32");

                    // 2) Feature Report buffer sizing for Windows HidD_GetFeature (FeatureReportByteLength = 64B)
                    Check(InputStream.EffectiveFeatureLength(41, 64) == 64 &&
                          InputStream.EffectiveFeatureLength(20, 64) == 64 &&
                          InputStream.EffectiveFeatureLength(64, 64) == 64 &&
                          InputStream.EffectiveFeatureLength(41, 0) == 41 &&
                          InputStream.EffectiveFeatureLength(41, 41) == 41 &&
                          InputStream.EffectiveFeatureLength(41, 1024) == 41,
                          "InputStream.EffectiveFeatureLength pads 0x05/0x09 feature buffers to MaxFeatureReportLength (64B) with safe bounds");

                    // 3) Bounded BT 0x05 enhanced-report retry state machine (budget consumed ONLY when retry actually starts)
                    BtEnhancedReportRetry enhRetry = default;
                    Check(!enhRetry.ShouldRetry(isBluetooth: false, frameFull: false, nowMs: 1000) &&
                          !enhRetry.ShouldRetry(isBluetooth: true, frameFull: true, nowMs: 1000),
                          "BtEnhancedReportRetry ignores USB and already-full 0x31 frames");
                    Check(!enhRetry.IsRetryDue(true, false, 1000) && !enhRetry.IsRetryDue(true, false, 1499) &&
                          enhRetry.IsRetryDue(true, false, 1500) && enhRetry.Attempts == 0 && enhRetry.TotalRetries == 0,
                          "BtEnhancedReportRetry waits 500ms and does not consume retry budget before RecordRetryStarted");
                    enhRetry.RecordRetryStarted(1500);
                    Check(enhRetry.Attempts == 1 &&
                          !enhRetry.ShouldRetry(true, false, 2999) &&
                          enhRetry.ShouldRetry(true, false, 3000) && enhRetry.Attempts == 2 &&
                          !enhRetry.ShouldRetry(true, false, 5999) &&
                          enhRetry.ShouldRetry(true, false, 6000) && enhRetry.Attempts == 3 &&
                          !enhRetry.ShouldRetry(true, false, 20_000) && enhRetry.TotalRetries == 3,
                          "BtEnhancedReportRetry backs off 500ms -> 1500ms -> 3000ms and caps at 3 retries");
                    enhRetry.OnFullReportObserved();
                    Check(enhRetry.Attempts == 0 && !enhRetry.ShouldRetry(true, false, 25_000) &&
                          enhRetry.ShouldRetry(true, false, 25_500) && enhRetry.TotalRetries == 4,
                          "BtEnhancedReportRetry resets retry budget after observing a full 0x31 frame");

                    // 4) Activity-gated BT Anti-Sniff keepalive policy (B3 classic rumble gate, B4 bounded probe & expiry, B5 completion backoff)
                    BtAntiSniffPolicy kaPol = default;
                    kaPol.RecordUserActivity(1000);
                    long kaUntilActive = kaPol.ComputeActiveUntilMs(enabled: true, diagnosticsActive: false, nowMs: 1000);
                    Check(kaUntilActive == 6000 &&
                          !kaPol.ShouldSend(enabled: false, true, true, true, false, kaUntilActive, 250, 1000) &&
                          !kaPol.ShouldSend(true, isBluetooth: false, true, true, false, kaUntilActive, 250, 1000) &&
                          !kaPol.ShouldSend(true, true, frameFull: false, true, false, kaUntilActive, 250, 1000) &&
                          !kaPol.ShouldSend(true, true, true, startupReady: false, false, kaUntilActive, 250, 1000) &&
                          !kaPol.ShouldSend(true, true, true, true, classicRumbleActive: true, kaUntilActive, 250, 1000),
                          "BtAntiSniffPolicy respects enabled, Bluetooth, full 0x31, startup-grace, and classic-rumble inhibition gates");
                    Check(kaPol.ShouldSend(true, true, true, true, false, kaUntilActive, 250, 1000),
                          "BtAntiSniffPolicy fires on active user input when no recent outbound write occurred");
                    kaPol.RecordOutboundWrite(1000);
                    Check(!kaPol.ShouldSend(true, true, true, true, false, kaUntilActive, 250, 1249) &&
                          kaPol.ShouldSend(true, true, true, true, false, kaUntilActive, 250, 1250),
                          "BtAntiSniffPolicy suppresses keepalive when real outbound traffic occurred within 250ms");
                    Check(!kaPol.ShouldSend(true, true, true, true, false, kaUntilActive, 33, 1099) &&
                          kaPol.ShouldSend(true, true, true, true, false, kaUntilActive, 33, 1100),
                          "BtAntiSniffPolicy steps up to 100ms wake cadence when measured BT rate is < 80Hz");
                    Check(!kaPol.ShouldSend(true, true, true, true, false, kaUntilActive, 33, 6000) &&
                          kaPol.NextWakeDelayMs(true, true, true, true, false, kaUntilActive, 33, 6000, 5000) == 5000,
                          "BtAntiSniffPolicy stops sending once absolute activeUntilMs (5s holdover) expires");
                    // Bounded one-shot QuickFlyout low-rate probe budget (3s max, NEVER self-renews while open)
                    kaPol.UpdateTelemetryProbe(telemetryRequested: true, lowRate: true, nowMs: 10_000);
                    long probeUntil1 = kaPol.ComputeActiveUntilMs(true, diagnosticsActive: false, nowMs: 10_000);
                    kaPol.UpdateTelemetryProbe(telemetryRequested: true, lowRate: true, nowMs: 13_000);
                    long probeUntilExpired = kaPol.ComputeActiveUntilMs(true, diagnosticsActive: false, nowMs: 13_000);
                    kaPol.UpdateTelemetryProbe(telemetryRequested: false, lowRate: false, nowMs: 13_500);
                    kaPol.UpdateTelemetryProbe(telemetryRequested: true, lowRate: true, nowMs: 14_000);
                    long probeUntilReopened = kaPol.ComputeActiveUntilMs(true, diagnosticsActive: false, nowMs: 14_000);
                    Check(probeUntil1 == 13_000 && probeUntilExpired == 0 && probeUntilReopened == 17_000,
                          "BtAntiSniffPolicy caps QuickFlyout low-rate probe to one-shot 3s budget without self-renewal");
                    // Bounded renewable Hardware Test diagnostics lease (now + 2500ms > 2000ms backoff, never long.MaxValue; immediately reverts on close)
                    kaPol.RecordUserActivity(19_000); // normal activity holdover until 24_000
                    long diagUntilWithActivity = kaPol.ComputeActiveUntilMs(true, diagnosticsActive: true, nowMs: 20_000);
                    long diagUntilIdle = kaPol.ComputeActiveUntilMs(true, diagnosticsActive: true, nowMs: 25_000);
                    long diagRevokedIdle = kaPol.ComputeActiveUntilMs(true, diagnosticsActive: false, nowMs: 25_100);
                    Check(BtAntiSniffPolicy.DiagnosticsLeaseMs == 2_500 &&
                          BtAntiSniffPolicy.DiagnosticsLeaseMs > BtAntiSniffPolicy.FailureBackoffMs &&
                          diagUntilWithActivity == 24_000 &&
                          diagUntilIdle == 25_000 + BtAntiSniffPolicy.DiagnosticsLeaseMs &&
                          diagUntilIdle != long.MaxValue &&
                          diagRevokedIdle == 0 &&
                          kaPol.ShouldSend(true, true, true, true, false, diagUntilIdle, 33, 25_000) &&
                          !kaPol.ShouldSend(true, true, true, true, false, diagUntilIdle, 33, 25_000 + BtAntiSniffPolicy.DiagnosticsLeaseMs),
                          "BtAntiSniffPolicy grants bounded 2500ms (>2000ms backoff) renewable Hardware Test lease and reverts immediately on close");
                    // Async completion attribution: KeepAliveFailed -> 2000ms backoff, KeepAliveOk -> SentCount++, and NextWakeDelayMs wakes at backoff expiry (not 5s maxWaitMs)
                    InputStream.BtStreamCompletionBatch kaBatch = default;
                    kaBatch.Add(InputStream.BtCompletionKind.KeepAliveOk);
                    kaBatch.Add(InputStream.BtCompletionKind.KeepAliveFailed);
                    kaPol.ApplyCompletions(in kaBatch, 25_000, out int kaApplyOk, out int kaApplyFail);
                    int wakeDiagBackoff = kaPol.NextWakeDelayMs(true, true, true, true, false, diagUntilIdle, 33, 25_000, 5000);
                    int wakeBoundaryBackoff = kaPol.NextWakeDelayMs(true, true, true, true, false, 27_000, 33, 25_000, 5000);
                    long diagRenewed = kaPol.ComputeActiveUntilMs(true, diagnosticsActive: true, nowMs: 27_000);
                    Check(kaApplyOk == 1 && kaApplyFail == 1 && kaPol.SentCount == 1 &&
                          wakeDiagBackoff == 2000 && wakeBoundaryBackoff == 2000 &&
                          !kaPol.ShouldSend(true, true, true, true, false, diagRenewed, 33, 26_999) &&
                          kaPol.ShouldSend(true, true, true, true, false, diagRenewed, 33, 27_000),
                          $"BtAntiSniffPolicy attributes KeepAliveOk, wakes at 2000ms backoff expiry (wake={wakeDiagBackoff},{wakeBoundaryBackoff}), and resumes cleanly");

                    // 5) InputStream KeepAliveOk / KeepAliveFailed / PoolFull attribution & live BluetoothPacer integration (PipeDirection.InOut, bounded async reads)
                    {
                        static (System.IO.Pipes.NamedPipeServerStream Srv, InputStream Stream) MakeKaPipe(string tag)
                        {
                            string pipeName = $"DualFusion-{tag}-{Guid.NewGuid():N}";
                            var kaSrv = new System.IO.Pipes.NamedPipeServerStream(
                                pipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                                System.IO.Pipes.PipeTransmissionMode.Byte,
                                System.IO.Pipes.PipeOptions.Asynchronous);
                            var kaConn = kaSrv.WaitForConnectionAsync();
                            var kaCli = new FileStream(@"\\.\pipe\" + pipeName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                            if (!kaConn.Wait(2000)) { kaCli.Dispose(); kaSrv.Dispose(); throw new TimeoutException("BT keepalive pipe timeout: " + tag); }
                            return (kaSrv, new InputStream(kaCli, isBt: true, maxOutputReportLength: 547));
                        }

                        // 5a) InputStream: KeepAliveFailed does NOT emit slotError (zero error pollution), while OtherFailed DOES; PoolFull skips immediately under gate contention
                        {
                            var (kaAttrSrv, kaAttrStream) = MakeKaPipe("BtKaAttr");
                            using (kaAttrSrv)
                            using (kaAttrStream)
                            {
                                kaAttrStream.SetActiveSlotForTesting(0, 0x31, System.Threading.Tasks.Task.FromException(new IOException("ka fault")), Environment.TickCount64, isKeepAlive: true);
                                kaAttrStream.SetActiveSlotForTesting(1, 0x31, System.Threading.Tasks.Task.CompletedTask, Environment.TickCount64, isKeepAlive: true);
                                bool drainedKaAttr = kaAttrStream.TryDrainBtStreamingCompletions(out var kaAttrComp, out string? kaAttrErr);
                                Check(drainedKaAttr && kaAttrErr == null && kaAttrComp.Count == 2 &&
                                      kaAttrComp[0] == InputStream.BtCompletionKind.KeepAliveFailed &&
                                      kaAttrComp[1] == InputStream.BtCompletionKind.KeepAliveOk,
                                      "InputStream attributes KeepAliveFailed/KeepAliveOk in submission order without polluting slotError");

                                kaAttrStream.SetActiveSlotForTesting(0, 0x31, System.Threading.Tasks.Task.FromException(new IOException("other fault")), Environment.TickCount64, isKeepAlive: false);
                                bool drainedOtherAttr = kaAttrStream.TryDrainBtStreamingCompletions(out var otherAttrComp, out string? otherAttrErr);
                                Check(drainedOtherAttr && otherAttrErr != null && otherAttrComp.Count == 1 &&
                                      otherAttrComp[0] == InputStream.BtCompletionKind.OtherFailed,
                                      "InputStream preserves slotError and OtherFailed for non-keepalive 0x31 faults");

                                // PoolFull check when writeGate is contended (non-blocking 0ms tryEnter)
                                InputStream.BtStreamWriteResult busyRes = InputStream.BtStreamWriteResult.Queued;
                                using var heldGateEvt = new ManualResetEventSlim(false);
                                using var releaseGateEvt = new ManualResetEventSlim(false);
                                var gateHolder = System.Threading.Tasks.Task.Run(() =>
                                {
                                    kaAttrStream.RunWithWriteGateHeldForTesting(() =>
                                    {
                                        heldGateEvt.Set();
                                        releaseGateEvt.Wait(1000);
                                    });
                                });
                                Check(heldGateEvt.Wait(1000), "writeGate holder acquired lock for PoolFull check");
                                busyRes = kaAttrStream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out _);
                                releaseGateEvt.Set();
                                gateHolder.Wait(1000);
                                Check(busyRes == InputStream.BtStreamWriteResult.PoolFull,
                                      "TryWriteBtKeepAliveNonBlocking returns PoolFull immediately without blocking when writeGate is busy");

                                // R2-B3: Unprimed non-blocking keepalive returns FallbackSync (no lazy open/alloc on HID hot path),
                                // then queues cleanly once PrewarmBtAsyncPool() runs at session setup.
                                var unprimedRes = kaAttrStream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out _);
                                kaAttrStream.PrewarmBtAsyncPool();
                                var primedPipeDrain = System.Threading.Tasks.Task.Run(() =>
                                {
                                    var drainBuf = new byte[547];
                                    int drainedTotal = 0;
                                    while (drainedTotal < drainBuf.Length)
                                    {
                                        int gotByte = kaAttrSrv.Read(drainBuf, drainedTotal, drainBuf.Length - drainedTotal);
                                        if (gotByte <= 0) break;
                                        drainedTotal += gotByte;
                                    }
                                });
                                var primedRes = kaAttrStream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out _);
                                primedPipeDrain.Wait(1000);
                                InputStream.BtStreamCompletionBatch primedComp = default;
                                bool primedDrained = SpinWait.SpinUntil(() => kaAttrStream.TryDrainBtStreamingCompletions(out primedComp, out _), 1000);
                                Check(unprimedRes == InputStream.BtStreamWriteResult.FallbackSync &&
                                      primedRes == InputStream.BtStreamWriteResult.Queued &&
                                      primedDrained && primedComp.Count == 1 && primedComp[0] == InputStream.BtCompletionKind.KeepAliveOk,
                                      $"TryWriteBtKeepAliveNonBlocking avoids lazy alloc until PrewarmBtAsyncPool (unprimed={unprimedRes}, primed={primedRes})");

                                // R2-B1: Sync player-LED stream.Write(..., out drained) interleaving drains prior async KeepAliveFailed
                                // so non-pacer Keyboard/Virtual paths trigger the 2000ms backoff instead of swallowing completions!
                                kaAttrStream.SetActiveSlotForTesting(0, 0x31, System.Threading.Tasks.Task.FromException(new IOException("interleaved ka fault")), Environment.TickCount64, isKeepAlive: true);
                                var playerLedSyncBuf = Reports.Make(bt: true, 3, new Profile(), 0, light: false, triggers: false, vibration: false, playerLeds: 0x04);
                                var syncDrainTask = System.Threading.Tasks.Task.Run(() =>
                                {
                                    var drainSyncBuf = new byte[547];
                                    int gotSync = 0;
                                    while (gotSync < drainSyncBuf.Length)
                                    {
                                        int rd = kaAttrSrv.Read(drainSyncBuf, gotSync, drainSyncBuf.Length - gotSync);
                                        if (rd <= 0) break;
                                        gotSync += rd;
                                    }
                                });
                                kaAttrStream.Write(playerLedSyncBuf, playerLedSyncBuf.Length, out var interleavedDrained);
                                syncDrainTask.Wait(1000);
                                BtAntiSniffPolicy interleavedPol = default;
                                long interNow = 50_000;
                                interleavedPol.RecordUserActivity(interNow);
                                long interUntil = interleavedPol.ComputeActiveUntilMs(true, false, interNow);
                                interleavedPol.ApplyCompletions(in interleavedDrained, interNow, out int interOk, out int interFail);
                                interleavedPol.RecordOutboundWrite(interNow);
                                Check(interleavedDrained.Count == 1 &&
                                      interleavedDrained[0] == InputStream.BtCompletionKind.KeepAliveFailed &&
                                      interOk == 0 && interFail == 1 &&
                                      !interleavedPol.ShouldSend(true, true, true, true, false, interUntil, 33, interNow + 1999) &&
                                      interleavedPol.ShouldSend(true, true, true, true, false, interUntil, 33, interNow + 2000),
                                      "Sync player-LED Write(..., out drained) propagates prior async KeepAliveFailed into 2000ms backoff");

                                // R2-B4: Stuck keepalive IRP trips 250ms cancel + 1500ms terminal fault even after keepalive demand expires
                                var stuckKaTcs = new System.Threading.Tasks.TaskCompletionSource<int>();
                                long stuckT0 = 80_000;
                                kaAttrStream.SetActiveSlotForTesting(0, 0x31, stuckKaTcs.Task, stuckT0, isKeepAlive: true);
                                bool faultBeforeCancel = kaAttrStream.EvaluateBtWriteTerminalFault(stuckT0 + 249);
                                bool faultAtCancel = kaAttrStream.EvaluateBtWriteTerminalFault(stuckT0 + 250);
                                bool faultBeforeTerminal = kaAttrStream.EvaluateBtWriteTerminalFault(stuckT0 + 250 + 1499);
                                bool faultAtTerminal = kaAttrStream.EvaluateBtWriteTerminalFault(stuckT0 + 250 + 1500);
                                kaAttrStream.TryDrainBtStreamingCompletions(out var stuckComp, out _);
                                stuckKaTcs.TrySetResult(0);
                                Check(!faultBeforeCancel && !faultAtCancel && !faultBeforeTerminal && faultAtTerminal &&
                                      kaAttrStream.IsBtWriteTransportFaulted &&
                                      stuckComp.Count == 1 && stuckComp[0] == InputStream.BtCompletionKind.KeepAliveFailed,
                                      "Stuck BT keepalive IRP cancels at 250ms (KeepAliveFailed) and trips terminal fault at +1500ms even when idle");
                            }
                        }

                        // 5a2) R2-B2 + R2-M4: Actual TryStartEnableMotionAsync() unified single-flight, atomic Calibration publish, and Dispose() tracking
                        {
                            var (emSrv, emStream) = MakeKaPipe("BtEnableMotion05");
                            using (emSrv)
                            using (emStream)
                            {
                                using var emStarted = new ManualResetEventSlim(false);
                                using var emRelease = new ManualResetEventSlim(false);
                                int emCalls = 0;
                                emStream.Feature05OverrideForTesting = f05Buf =>
                                {
                                    Interlocked.Increment(ref emCalls);
                                    emStarted.Set();
                                    emRelease.Wait(2000);
                                    // Populate a valid synthetic BT Feature 0x05 calibration payload (41B + 0xA3 CRC32)
                                    f05Buf[0] = 0x05;
                                    for (int axis = 0; axis < 3; axis++)
                                    {
                                        BinaryPrimitives.WriteInt16LittleEndian(f05Buf.AsSpan(1 + axis * 2, 2), 0); // gyro bias
                                        BinaryPrimitives.WriteInt16LittleEndian(f05Buf.AsSpan(7 + axis * 4, 2), 10000); // gyro plus
                                        BinaryPrimitives.WriteInt16LittleEndian(f05Buf.AsSpan(9 + axis * 4, 2), -10000); // gyro minus
                                        BinaryPrimitives.WriteInt16LittleEndian(f05Buf.AsSpan(23 + axis * 4, 2), 8192); // accel plus
                                        BinaryPrimitives.WriteInt16LittleEndian(f05Buf.AsSpan(25 + axis * 4, 2), -8192); // accel minus
                                    }
                                    BinaryPrimitives.WriteInt16LittleEndian(f05Buf.AsSpan(19, 2), 625); // speed plus (speed2x=1250 -> scale=1.0)
                                    BinaryPrimitives.WriteInt16LittleEndian(f05Buf.AsSpan(21, 2), 625); // speed minus
                                    BinaryPrimitives.WriteUInt32LittleEndian(f05Buf.AsSpan(37, 4), Reports.Crc(0xa3, f05Buf.AsSpan(0, 37)));
                                    return true;
                                };
                                bool emStart1 = emStream.TryStartEnableMotionAsync();
                                Check(emStart1 && emStarted.Wait(1000) && emStream.IsFeature05InFlightForTesting,
                                      "TryStartEnableMotionAsync launches off-thread Feature 0x05 op");
                                bool emStart2 = emStream.TryStartEnableMotionAsync();
                                bool emSyncWhileAsync = emStream.EnableMotion();
                                emRelease.Set();
                                bool emDone = SpinWait.SpinUntil(() => !emStream.IsFeature05InFlightForTesting, 1500);
                                var emCalSnap = emStream.Calibration;
                                Check(!emStart2 && !emSyncWhileAsync && emDone && Volatile.Read(ref emCalls) == 1 && emCalSnap.Valid,
                                      $"EnableMotion() and TryStartEnableMotionAsync() share strict single-flight gate and publish atomic Calibration (calls={emCalls}, valid={emCalSnap.Valid})");
                            }

                            // Verify Dispose() tracks still-running TryStartEnableMotionAsync() via unsettled cleanup task
                            var (emDispSrv, emDispStream) = MakeKaPipe("BtEnableMotionDispose");
                            using var emDispStarted = new ManualResetEventSlim(false);
                            using var emDispRelease = new ManualResetEventSlim(false);
                            emDispStream.Feature05OverrideForTesting = _ =>
                            {
                                emDispStarted.Set();
                                emDispRelease.Wait(3000);
                                return false;
                            };
                            bool emDispStart = emDispStream.TryStartEnableMotionAsync();
                            Check(emDispStart && emDispStarted.Wait(1000), "TryStartEnableMotionAsync active prior to Dispose()");
                            emDispStream.Dispose();
                            bool unsettledDuringBlock = !emDispStream.DisposeHandlesSettled && emDispStream.UnsettledCleanupTask != null;
                            emDispRelease.Set();
                            bool settledAfterRelease = emDispStream.UnsettledCleanupTask == null || emDispStream.UnsettledCleanupTask.Wait(1500);
                            emDispSrv.Dispose();
                            Check(unsettledDuringBlock && settledAfterRelease,
                                  "InputStream.Dispose() tracks in-flight TryStartEnableMotionAsync() in UnsettledCleanupTask until settled");

                            // R3-M3: Reverse single-flight — synchronous EnableMotion() timeout keeps gate held until
                            // background ioctl completes, rejecting async retry during timeout and re-allowing after completion.
                            var (emRevSrv, emRevStream) = MakeKaPipe("BtEnableMotionSyncTimeout");
                            using (emRevSrv)
                            using (emRevStream)
                            {
                                using var revStarted = new ManualResetEventSlim(false);
                                using var revRelease = new ManualResetEventSlim(false);
                                int revCalls = 0;
                                emRevStream.Feature05OverrideForTesting = _ =>
                                {
                                    int callNum = Interlocked.Increment(ref revCalls);
                                    if (callNum == 1)
                                    {
                                        revStarted.Set();
                                        revRelease.Wait(3000);
                                    }
                                    return false;
                                };
                                bool revSyncOk = emRevStream.EnableMotion(); // times out after 400ms while call #1 still blocked
                                bool revInFlightAfterTimeout = emRevStream.IsFeature05InFlightForTesting;
                                bool revAsyncRejected = !emRevStream.TryStartEnableMotionAsync();
                                int revCallsWhileBlocked = Volatile.Read(ref revCalls);
                                revRelease.Set();
                                bool revCleared = SpinWait.SpinUntil(() => !emRevStream.IsFeature05InFlightForTesting, 1500);
                                bool revAsyncAllowedAfter = emRevStream.TryStartEnableMotionAsync();
                                bool revCall2Done = SpinWait.SpinUntil(() => Volatile.Read(ref revCalls) == 2 && !emRevStream.IsFeature05InFlightForTesting, 1500);
                                Check(!revSyncOk && revStarted.IsSet && revInFlightAfterTimeout && revAsyncRejected &&
                                      revCallsWhileBlocked == 1 && revCleared && revAsyncAllowedAfter && revCall2Done,
                                      $"Sync EnableMotion() timeout blocks concurrent TryStartEnableMotionAsync() until ioctl finishes, then re-allows (calls={revCalls})");
                            }
                        }

                        // 5a3) R3-B1: Recoverable 250ms cancel (non-terminal) -> off-thread TryScheduleBtAsyncPoolRecovery() -> Queued -> KeepAliveOk
                        {
                            static System.Threading.Tasks.Task DrainOnePacket547Async(System.IO.Pipes.NamedPipeServerStream srv) =>
                                System.Threading.Tasks.Task.Run(() =>
                                {
                                    var pbuf = new byte[547];
                                    int gotTotal = 0;
                                    while (gotTotal < pbuf.Length)
                                    {
                                        int nRd = srv.Read(pbuf, gotTotal, pbuf.Length - gotTotal);
                                        if (nRd <= 0) break;
                                        gotTotal += nRd;
                                    }
                                });

                            // Exclusive recoverable 250ms cancel -> IRP unwinds -> FallbackSync -> TryScheduleBtAsyncPoolRecovery -> Queued -> KeepAliveOk
                            {
                                var (recSrv, recStream) = MakeKaPipe("BtKaRecoverExcl");
                                using (recSrv)
                                using (recStream)
                                {
                                    recStream.PrewarmBtAsyncPool();
                                    var recDrain1 = DrainOnePacket547Async(recSrv);
                                    var recRes1 = recStream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out _);
                                    recDrain1.Wait(1000);
                                    InputStream.BtStreamCompletionBatch recComp1 = default;
                                    bool recOk1 = SpinWait.SpinUntil(() => recStream.TryDrainBtStreamingCompletions(out recComp1, out _), 1000);

                                    // Simulate 250ms recoverable stall, then let IRP unwind cleanly before 1500ms terminal fault
                                    var recCancelTcs = new System.Threading.Tasks.TaskCompletionSource<int>();
                                    long recT0 = 100_000;
                                    recStream.SetActiveSlotForTesting(0, 0x31, recCancelTcs.Task, recT0, isKeepAlive: true);
                                    bool recNotTerminal = !recStream.EvaluateBtWriteTerminalFault(recT0 + 250);
                                    recCancelTcs.TrySetCanceled();
                                    recStream.TryDrainBtStreamingCompletions(out var recCancelComp, out _);
                                    // Unprimed after CancelStuckBtAsyncPoolLocked detached btAsyncBufs: non-blocking returns FallbackSync
                                    var recBeforeRecover = recStream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out _);
                                    BtAntiSniffPolicy recPol = default;
                                    recPol.RecordUserActivity(recT0 + 250);
                                    long recActiveUntil = recPol.ComputeActiveUntilMs(true, false, recT0 + 250);
                                    recPol.ApplyCompletions(in recCancelComp, recT0 + 250, out _, out int recFailCnt);
                                    bool recScheduled = recStream.TryScheduleBtAsyncPoolRecovery();
                                    bool recRecovered = SpinWait.SpinUntil(() => !recStream.IsBtAsyncPoolRecoveringForTesting, 1500);
                                    bool recBackoffSuppressed = !recPol.ShouldSend(true, true, true, true, false, recActiveUntil, 33, recT0 + 250 + 1999);
                                    bool recBackoffExpired = recPol.ShouldSend(true, true, true, true, false, recActiveUntil, 33, recT0 + 250 + 2000);
                                    var recDrain2 = DrainOnePacket547Async(recSrv);
                                    var recRes2 = recStream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out _);
                                    recDrain2.Wait(1000);
                                    InputStream.BtStreamCompletionBatch recComp2 = default;
                                    bool recOk2 = SpinWait.SpinUntil(() => recStream.TryDrainBtStreamingCompletions(out recComp2, out _), 1000);

                                    Check(recRes1 == InputStream.BtStreamWriteResult.Queued && recOk1 && recComp1[0] == InputStream.BtCompletionKind.KeepAliveOk &&
                                          recNotTerminal && !recStream.IsBtWriteTransportFaulted && recFailCnt == 1 &&
                                          recBeforeRecover == InputStream.BtStreamWriteResult.FallbackSync &&
                                          recScheduled && recRecovered && recBackoffSuppressed && recBackoffExpired &&
                                          recRes2 == InputStream.BtStreamWriteResult.Queued && recOk2 && recComp2[0] == InputStream.BtCompletionKind.KeepAliveOk,
                                          $"Exclusive BT async pool recovers off-thread after 250ms cancel and resumes Queued->KeepAliveOk (before={recBeforeRecover}, after={recRes2})");
                                }
                            }

                            // Shared-handle recoverable 250ms cancel -> retiring drain unwinds -> off-thread reopen -> Queued -> KeepAliveOk
                            {
                                static (System.IO.Pipes.NamedPipeServerStream Srv, FileStream Cli) MakeRawPipePair(string tag)
                                {
                                    string pipeNm = $"DualFusion-{tag}-{Guid.NewGuid():N}";
                                    var srvPipe = new System.IO.Pipes.NamedPipeServerStream(
                                        pipeNm, System.IO.Pipes.PipeDirection.InOut, 1,
                                        System.IO.Pipes.PipeTransmissionMode.Byte,
                                        System.IO.Pipes.PipeOptions.Asynchronous);
                                    var connT = srvPipe.WaitForConnectionAsync();
                                    var cliPipe = new FileStream(@"\\.\pipe\" + pipeNm, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                                    if (!connT.Wait(2000)) { cliPipe.Dispose(); srvPipe.Dispose(); throw new TimeoutException("shared pipe timeout: " + tag); }
                                    return (srvPipe, cliPipe);
                                }
                                var (shSrv1, shCli1) = MakeRawPipePair("BtKaRecoverSh1");
                                var (shSrv2, shCli2) = MakeRawPipePair("BtKaRecoverSh2");
                                using (shSrv1)
                                using (shSrv2)
                                using (var shStream = InputStream.CreateSharedAsyncForTesting(shCli1, 547))
                                {
                                    shStream.PrewarmBtAsyncPool();
                                    shStream.BtAsyncRecoveryOpenOverrideForTesting = () => shCli2;
                                    var shCancelTcs = new System.Threading.Tasks.TaskCompletionSource<int>();
                                    long shT0 = 120_000;
                                    shStream.SetActiveSlotForTesting(0, 0x31, shCancelTcs.Task, shT0, isKeepAlive: true);
                                    bool shNotTerminal = !shStream.EvaluateBtWriteTerminalFault(shT0 + 250);
                                    bool shSchedWhileRetiring = shStream.TryScheduleBtAsyncPoolRecovery();
                                    shCancelTcs.TrySetCanceled();
                                    bool shRecovered = SpinWait.SpinUntil(() => !shStream.IsBtAsyncPoolRecoveringForTesting, 1500);
                                    shStream.TryDrainBtStreamingCompletions(out var shCancelComp, out _);
                                    var shDrain2 = DrainOnePacket547Async(shSrv2);
                                    var shRes2 = shStream.TryWriteBtKeepAliveNonBlocking(kaBuf, kaLen, out _);
                                    shDrain2.Wait(1000);
                                    InputStream.BtStreamCompletionBatch shComp2 = default;
                                    bool shOk2 = SpinWait.SpinUntil(() => shStream.TryDrainBtStreamingCompletions(out shComp2, out _), 1000);
                                    Check(shNotTerminal && !shStream.IsBtWriteTransportFaulted && shSchedWhileRetiring && shRecovered &&
                                          shCancelComp.Count >= 1 && shCancelComp[0] == InputStream.BtCompletionKind.KeepAliveFailed &&
                                          shRes2 == InputStream.BtStreamWriteResult.Queued && shOk2 && shComp2[0] == InputStream.BtCompletionKind.KeepAliveOk,
                                          $"Shared BT async pool waits for retiring drain, reopens off-thread, and resumes Queued->KeepAliveOk (res={shRes2})");
                                }

                                // R4-B1 + R4-M2: When inside-writeGate secondary validation fails during recovery (e.g. concurrent retiring drain),
                                // the replacement handle must be disposed exactly once strictly AFTER writeGate is released.
                                var (raceSrv1, raceCli1) = MakeRawPipePair("BtKaRaceSh1");
                                string racePipe2Name = $"DualFusion-BtKaRaceSh2-{Guid.NewGuid():N}";
                                var raceSrv2 = new System.IO.Pipes.NamedPipeServerStream(
                                    racePipe2Name, System.IO.Pipes.PipeDirection.InOut, 1,
                                    System.IO.Pipes.PipeTransmissionMode.Byte,
                                    System.IO.Pipes.PipeOptions.Asynchronous);
                                var raceConn2 = raceSrv2.WaitForConnectionAsync();
                                int raceDisposeCount = 0;
                                bool raceDisposedUnderGate = false;
                                InputStream? raceStreamRef = null;
                                var raceCli2 = new TrackingRecoveryFileStream(
                                    @"\\.\pipe\" + racePipe2Name,
                                    () =>
                                    {
                                        Interlocked.Increment(ref raceDisposeCount);
                                        if (raceStreamRef?.IsWriteGateHeldByCurrentThreadForTesting == true)
                                            Volatile.Write(ref raceDisposedUnderGate, true);
                                    });
                                Check(raceConn2.Wait(2000), "shared race recovery pipe #2 connected");
                                var raceHandle = raceCli2.SafeFileHandle;
                                using (raceSrv1)
                                using (raceSrv2)
                                using (var raceStream = InputStream.CreateSharedAsyncForTesting(raceCli1, 547))
                                {
                                    raceStreamRef = raceStream;
                                    raceStream.PrewarmBtAsyncPool();
                                    using var raceOpenEntered = new ManualResetEventSlim(false);
                                    using var raceOpenRelease = new ManualResetEventSlim(false);
                                    raceStream.BtAsyncRecoveryOpenOverrideForTesting = () =>
                                    {
                                        raceOpenEntered.Set();
                                        raceOpenRelease.Wait(2000);
                                        return raceCli2;
                                    };
                                    var raceCancelTcs = new System.Threading.Tasks.TaskCompletionSource<int>();
                                    long raceT0 = 140_000;
                                    raceStream.SetActiveSlotForTesting(0, 0x31, raceCancelTcs.Task, raceT0, isKeepAlive: true);
                                    raceStream.EvaluateBtWriteTerminalFault(raceT0 + 250);
                                    raceCancelTcs.TrySetCanceled();
                                    bool raceSched = raceStream.TryScheduleBtAsyncPoolRecovery();
                                    Check(raceSched && raceOpenEntered.Wait(1500), "Recovery thread reached off-lock handle open");
                                    // Trigger the inside-writeGate secondary validation failure before releasing the reopened handle
                                    var raceConcurrentDrain = new System.Threading.Tasks.TaskCompletionSource<int>();
                                    raceStream.SetRetiringDrainForTesting(raceConcurrentDrain.Task, Environment.TickCount64);
                                    raceOpenRelease.Set();
                                    bool raceFinished = SpinWait.SpinUntil(() => !raceStream.IsBtAsyncPoolRecoveringForTesting, 1500);
                                    raceConcurrentDrain.TrySetResult(0);
                                    Check(raceFinished &&
                                          Volatile.Read(ref raceDisposeCount) == 1 &&
                                          !Volatile.Read(ref raceDisposedUnderGate) &&
                                          raceHandle.IsClosed,
                                          $"Failed recovery race disposes replacement handle once strictly outside writeGate (disposes={raceDisposeCount}, underGate={raceDisposedUnderGate}, closed={raceHandle.IsClosed})");
                                }
                            }
                        }

                        // 5b) Live BluetoothPacer: bounded pipe reader — verifies idle=0, demand->KeepAliveOk, expiry->stops, classic rumble->inhibited, async fault->backoff w/ 0 WriteErrors
                        {
                            var (kaSrv, kaStream) = MakeKaPipe("BtKaPacer");
                            var kaReceived = new List<byte[]>();
                            using var kaPacketSignal = new SemaphoreSlim(0, 64);
                            using var kaReaderCts = new CancellationTokenSource();
                            var kaReader = System.Threading.Tasks.Task.Run(async () =>
                            {
                                var rbuf = new byte[547];
                                try
                                {
                                    while (!kaReaderCts.IsCancellationRequested)
                                    {
                                        int got = 0;
                                        while (got < rbuf.Length)
                                        {
                                            int nRead = await kaSrv.ReadAsync(rbuf, got, rbuf.Length - got, kaReaderCts.Token);
                                            if (nRead <= 0) return;
                                            got += nRead;
                                        }
                                        var packetCopy = new byte[rbuf.Length];
                                        Buffer.BlockCopy(rbuf, 0, packetCopy, 0, rbuf.Length);
                                        lock (kaReceived) kaReceived.Add(packetCopy);
                                        kaPacketSignal.Release();
                                    }
                                }
                                catch (OperationCanceledException) { }
                            });
                            using (kaSrv)
                            using (kaStream)
                            using (var kaPacer = new BluetoothPacer(kaStream, null, new NoopOpusEncoder(), new NoopOpusDecoder()))
                            {
                                // Idle: must emit 0 packets
                                bool unexpectedIdle = kaPacketSignal.Wait(180);
                                Check(!unexpectedIdle && kaPacer.PacketsKeepAliveSent == 0,
                                      "BluetoothPacer emits zero keepalives while controller is idle");

                                // Bounded absolute deadline: emits keepalives, confirms KeepAliveOk, then self-expires even without another hint!
                                long kaWindowUntil = Environment.TickCount64 + 260;
                                kaPacer.NotifyAntiSniffHint(enabled: true, activeUntilMs: kaWindowUntil, startupReady: true, measuredHz: 33);
                                bool gotFirstKa = kaPacketSignal.Wait(1000);
                                bool gotConfirmed = SpinWait.SpinUntil(() => kaPacer.PacketsKeepAliveSent >= 1, 1000);
                                byte[]? firstKa = null;
                                lock (kaReceived) if (kaReceived.Count > 0) firstKa = kaReceived[0];
                                bool kaBodyClean = firstKa != null && firstKa[0] == 0x31 && firstKa[2] == 0x10;
                                if (kaBodyClean)
                                {
                                    for (int kaIdx = 3; kaIdx < 50; kaIdx++) if (firstKa![kaIdx] != 0) { kaBodyClean = false; break; }
                                    kaBodyClean = kaBodyClean && BinaryPrimitives.ReadUInt32LittleEndian(firstKa!.AsSpan(74, 4)) == Reports.Crc(0xa2, firstKa.AsSpan(0, 74));
                                }
                                // Wait past kaWindowUntil + drain any already-queued packet, then verify pacer self-stops
                                SpinWait.SpinUntil(() => Environment.TickCount64 >= kaWindowUntil + 120, 1000);
                                while (kaPacketSignal.Wait(0)) { }
                                bool emittedAfterExpiry = kaPacketSignal.Wait(280);
                                var snapKa = kaPacer.GetDebugSnapshot();
                                Check(gotFirstKa && gotConfirmed && kaBodyClean && !emittedAfterExpiry &&
                                      snapKa.WriteErrors == 0 && snapKa.PacketsKeepAlive >= 1 &&
                                      !kaPacer.HasActiveClassicRumble && !kaPacer.HasTouchedTriggers && !kaPacer.HasTouchedLight,
                                      $"BluetoothPacer confirms KeepAliveOk, stays clean, and self-stops on absolute expiry (sent={snapKa.PacketsKeepAlive}, err={snapKa.WriteErrors})");

                                // Classic rumble latched: must inhibit zero-flag keepalives (B3)
                                var rumblePkt = Reports.Make(bt: true, 1, new Profile { Rumble = 100 }, 0x6060, light: false, triggers: false, vibration: true);
                                kaPacer.EnqueueCustomState31(rumblePkt);
                                bool gotRumblePkt = kaPacketSignal.Wait(1000);
                                while (kaPacketSignal.Wait(0)) { }
                                kaPacer.NotifyAntiSniffHint(enabled: true, activeUntilMs: Environment.TickCount64 + 2000, startupReady: true, measuredHz: 33);
                                bool emittedDuringRumble = kaPacketSignal.Wait(280);
                                Check(gotRumblePkt && kaPacer.HasActiveClassicRumble && !emittedDuringRumble,
                                      "BluetoothPacer suppresses zero-flag 0x31 keepalives while classic rumble is latched");

                                // Release classic rumble + inject faulted async keepalive slot -> enters 2000ms backoff with 0 WriteErrors (B5)
                                // and resumes automatically after 2000ms backoff expires (R2-M4)!
                                var stopRumblePkt = Reports.Make(bt: true, 2, new Profile { Rumble = 100 }, 0, light: false, triggers: false, vibration: true);
                                kaPacer.EnqueueCustomState31(stopRumblePkt);
                                Check(kaPacketSignal.Wait(1000) && SpinWait.SpinUntil(() => !kaPacer.HasActiveClassicRumble, 1000), "BluetoothPacer flushed classic rumble stop");
                                while (kaPacketSignal.Wait(0)) { }
                                long failCountBefore = kaPacer.PacketsKeepAliveSent;
                                kaStream.SetActiveSlotForTesting(0, 0x31, System.Threading.Tasks.Task.FromException(new IOException("injected ka fail")), Environment.TickCount64, isKeepAlive: true);
                                long backoffTestUntil = Environment.TickCount64 + 4500;
                                kaPacer.NotifyAntiSniffHint(enabled: true, activeUntilMs: backoffTestUntil, startupReady: true, measuredHz: 33, baseUntilMs: 0);
                                bool emittedDuringBackoff = kaPacketSignal.Wait(320);
                                var snapAfterFail = kaPacer.GetDebugSnapshot();
                                Check(!emittedDuringBackoff && snapAfterFail.WriteErrors == 0,
                                      $"BluetoothPacer backs off cleanly on async KeepAliveFailed without incrementing WriteErrors (err={snapAfterFail.WriteErrors})");

                                // Wait past 2000ms backoff and confirm keepalive automatically resumes, then verify linearized diagnosticsGen revocation (R2-M1 + R2-M4 + R3-M2)
                                bool resumedAfterBackoff = kaPacketSignal.Wait(2400);
                                bool confirmedResumed = SpinWait.SpinUntil(() => kaPacer.PacketsKeepAliveSent > failCountBefore, 1000);
                                kaPacer.NotifyAntiSniffHint(enabled: true, activeUntilMs: Environment.TickCount64 + 2500, startupReady: true, measuredHz: 33, baseUntilMs: 0, diagnosticsGen: 5);
                                kaPacer.RevokeDiagnosticsAntiSniffLease(revokedDiagGen: 6);
                                // Replay a stale hint captured under diagnosticsGen=5 BEFORE revoke(6): must be rejected!
                                kaPacer.NotifyAntiSniffHint(enabled: true, activeUntilMs: Environment.TickCount64 + 2500, startupReady: true, measuredHz: 33, baseUntilMs: 0, diagnosticsGen: 5);
                                while (kaPacketSignal.Wait(0)) { }
                                bool emittedAfterStaleReplay = kaPacketSignal.Wait(260);
                                // Fresh diagnosticsGen=7 after revoke(6): must resume cleanly!
                                kaPacer.NotifyAntiSniffHint(enabled: true, activeUntilMs: Environment.TickCount64 + 2500, startupReady: true, measuredHz: 33, baseUntilMs: 0, diagnosticsGen: 7);
                                bool emittedAfterFreshGen = kaPacketSignal.Wait(1000);
                                kaPacer.RevokeDiagnosticsAntiSniffLease(revokedDiagGen: 8);
                                Check(resumedAfterBackoff && confirmedResumed && !emittedAfterStaleReplay && emittedAfterFreshGen,
                                      $"BluetoothPacer resumes after 2000ms backoff, rejects stale diagnosticsGen after revoke, and accepts newer gen (before={failCountBefore}, after={kaPacer.PacketsKeepAliveSent})");
                            }
                            kaReaderCts.Cancel();
                            try { kaReader.Wait(500); } catch { }
                        }
                    }

                    // 6) TelemetryCollector.RecordBatch separates effective windowed 250Hz from real arrival jitter (M2 + M3)
                    //    and BindDeviceGeneration isolates BT -> disconnect -> BT reconnect (R2-M3)
                    {
                        var batchTelem = new TelemetryCollector();
                        var batchSnap = new TelemetrySnapshot();
                        const double fakeFreq = 10_000_000.0; // 10 MHz QPC
                        long curBatchQpc = 100_000_000;
                        var f250 = new Frame(128, 128, 128, 128, 0, 0, 0, 0, 0, 80, false, true, true);
                        var batchFrames = new Frame[] { f250, f250, f250, f250 };
                        batchTelem.BindDeviceGeneration(201);
                        for (int batchIndex = 0; batchIndex < 20; batchIndex++)
                        {
                            // Alternate 14ms and 18ms arrival gaps (true mean = 16ms -> 4 frames / 16ms = 250Hz, real jitter sigma ~= 2.0ms)
                            if (batchIndex > 0)
                                curBatchQpc += (batchIndex % 2 == 1) ? 140_000 : 180_000;
                            batchTelem.RecordBatch(batchFrames, curBatchQpc, 0, fakeFreq, deviceGeneration: 201);
                        }
                        batchTelem.CopyTo(batchSnap);
                        Check(batchSnap.DeviceGeneration == 201 &&
                              batchSnap.MeasuredHz is >= 245 and <= 255 &&
                              batchSnap.IntervalCount == 19 &&
                              batchSnap.JitterSigmaMs >= 1.5 && batchSnap.JitterSigmaMs <= 2.5,
                              $"TelemetryCollector.RecordBatch preserves true 250Hz AND real ~2.0ms arrival jitter without synthetic interpolation (hz={batchSnap.MeasuredHz}, intervals={batchSnap.IntervalCount}, sigma={batchSnap.JitterSigmaMs:F2}ms)");

                        // Reconnect as a new BT DeviceGeneration -> stale MeasuredHz/TotalSamples must clear immediately
                        batchTelem.BindDeviceGeneration(202);
                        batchTelem.CopyTo(batchSnap);
                        Check(batchSnap.DeviceGeneration == 202 && !batchSnap.HasFrame &&
                              batchSnap.TotalSamples == 0 && batchSnap.MeasuredHz == 0,
                              "TelemetryCollector.BindDeviceGeneration clears stale BT MeasuredHz across device generation change");
                    }

                    // 7) BtPollingAdvisor classification (incl. nullable report format) & Store-aware bilingual guidance (M5 + M9)
                    {
                        Check(BtPollingAdvisor.Evaluate(true, isBluetooth: false, 33, true, false) == BtPollingIssue.None &&
                              BtPollingAdvisor.Evaluate(true, true, 250, true, false) == BtPollingIssue.None &&
                              BtPollingAdvisor.Evaluate(true, true, 0, true, false) == BtPollingIssue.None &&
                              BtPollingAdvisor.Evaluate(true, true, 33, isFullReport: false, isDirectMode: true) == BtPollingIssue.DirectBasicReport &&
                              BtPollingAdvisor.Evaluate(true, true, 33, isFullReport: null, isDirectMode: true) == BtPollingIssue.SuspectedSniff &&
                              BtPollingAdvisor.Evaluate(true, true, 33, isFullReport: true, isDirectMode: false) == BtPollingIssue.SuspectedSniff &&
                              BtPollingAdvisor.Evaluate(true, true, 30, isFullReport: true, isDirectMode: true) == BtPollingIssue.SuspectedSniff,
                              "BtPollingAdvisor accurately distinguishes Direct 0x01 basic report vs unknown/0x31 Suspected Sniff vs normal/USB");

                        var savedLang = L.Current;
                        try
                        {
                            L.Set(AppLanguage.ZhCn);
                            string zhBody = BtPollingAdvisor.BuildTroubleshootingBody(BtPollingIssue.SuspectedSniff, 33, true, true, 12, "Intel Wireless Bluetooth", isStoreBuild: false);
                            string zhStore = BtPollingAdvisor.BuildTroubleshootingBody(BtPollingIssue.SuspectedSniff, 33, null, false, 0, "", isStoreBuild: true);
                            string zhDirect = BtPollingAdvisor.BuildTroubleshootingBody(BtPollingIssue.DirectBasicReport, 33, false, true, 0, "", isStoreBuild: false);
                            L.Set(AppLanguage.EnUs);
                            string enBody = BtPollingAdvisor.BuildTroubleshootingBody(BtPollingIssue.SuspectedSniff, 33, true, true, 12, "Intel Wireless Bluetooth", isStoreBuild: false);
                            string enStore = BtPollingAdvisor.BuildTroubleshootingBody(BtPollingIssue.SuspectedSniff, 33, null, false, 0, "", isStoreBuild: true);
                            string enDirect = BtPollingAdvisor.BuildTroubleshootingBody(BtPollingIssue.DirectBasicReport, 33, false, true, 0, "", isStoreBuild: false);
                            Check(zhBody.Contains("Sniff") && zhBody.Contains("电源管理") && zhBody.Contains("Swift Pair") && !zhBody.Contains("http", StringComparison.OrdinalIgnoreCase) &&
                                  zhStore.Contains("Windows 更新") && !zhStore.Contains("官网") &&
                                  zhDirect.Contains("0x01") && zhDirect.Contains("0x31") &&
                                  enBody.Contains("Sniff") && enBody.Contains("Power Management") && enBody.Contains("Swift Pair") && !enBody.Contains("http", StringComparison.OrdinalIgnoreCase) &&
                                  enStore.Contains("Windows Update") && !enStore.Contains("vendor") &&
                                  enDirect.Contains("0x01") && enDirect.Contains("0x31"),
                                  "BtPollingAdvisor produces probabilistic Store-safe zh-CN & en-US guidance (with Windows Update priority on Store)");
                        }
                        finally { L.Set(savedLang); }
                    }

                    // 8) RE4R DualSense Trigger/Rumble MOD regression suite (c_at1g34):
                    //    - Non-zero f0=0x01 / f0=0x0D (COMPATIBLE_VIBRATION without HAPTICS_SELECT 0x02) & f2=0x04/0x08 rumble classification
                    //    - BT PreparePassthroughBody47 & USB TryPrepareUsbPassthroughBody47 assert 0x02 on non-zero rumble and preserve triggers
                    //    - VirtualSense.ExtractUsbOutputBody handles 64B prefixed reports on non-Edge DS5 & 48B prefixed on Edge without shifting
                    //    - Live BluetoothPacer pipe test: repeated MOD trigger+rumble bursts interleaved with voice-coil init & trigger self-test
                    {
                        // 8a) Non-zero COMPATIBLE_VIBRATION (0x01) + adaptive triggers (0x0C) must NOT be misclassified as audio-haptics restore
                        var modRumble01 = new byte[47];
                        modRumble01[0] = 0x0D; // 0x01 (COMPATIBLE_VIBRATION) | 0x04 (R2) | 0x08 (L2), NO 0x02 HAPTICS_SELECT
                        modRumble01[2] = 200;  // motor_right
                        modRumble01[3] = 160;  // motor_left
                        modRumble01[10] = 0x26; modRumble01[11] = 0xFF; modRumble01[19] = 25; // R2 vibration trigger
                        modRumble01[21] = 0x21; modRumble01[22] = 0x3F; // L2 resistance trigger
                        Check(!Reports.IsAudioHapticsRestore(modRumble01) && Reports.IsClassicRumbleCommand(modRumble01),
                              "Non-zero f0=0x0D (0x01|0x0C) MOD packet classifies as classic rumble, not audio-haptics restore");

                        var btModOut = new byte[47];
                        Reports.PreparePassthroughBody47(btModOut, modRumble01, rumblePct: 50, voiceCoilActive: true, ownBtAudio: true);
                        var usbModOut = new byte[47];
                        bool usbModOk = Reports.TryPrepareUsbPassthroughBody47(usbModOut, modRumble01, rumblePct: 50, voiceCoilActive: true);
                        Check((btModOut[0] & 0x0F) == 0x0F && btModOut[2] == 100 && btModOut[3] == 80 &&
                              btModOut[10] == 0x26 && btModOut[19] == 25 && btModOut[21] == 0x21 &&
                              usbModOk && (usbModOut[0] & 0x0F) == 0x0F && usbModOut[2] == 100 && usbModOut[3] == 80 &&
                              usbModOut[10] == 0x26 && usbModOut[21] == 0x21,
                              "PreparePassthroughBody47 & TryPrepareUsbPassthroughBody47 preserve & scale f0=0x0D non-zero rumble, assert 0x02 HAPTICS_SELECT, and keep L2/R2 triggers");

                        // 8b) Enhanced-only f2=0x04 with non-zero motors & f2=0x08 (USE_RUMBLE_NOT_HAPTICS2) handling on both BT & USB
                        var v2Only = new byte[47];
                        v2Only[0] = 0x0C; v2Only[2] = 180; v2Only[3] = 120; v2Only[10] = 0x25; v2Only[38] = 0x04;
                        var v2Bt = new byte[47];
                        var v2Usb = new byte[47];
                        Reports.PreparePassthroughBody47(v2Bt, v2Only, 100, voiceCoilActive: true, ownBtAudio: true);
                        bool v2UsbOk = Reports.TryPrepareUsbPassthroughBody47(v2Usb, v2Only, 100, voiceCoilActive: true);
                        var f208Idle = new byte[47];
                        f208Idle[0] = 0x00; f208Idle[2] = 0; f208Idle[3] = 0; f208Idle[38] = 0x08;
                        var f208Active = new byte[47];
                        f208Active[0] = 0x00; f208Active[2] = 200; f208Active[3] = 100; f208Active[38] = 0x08;
                        var f208UsbOut = new byte[47];
                        bool f208IdleKept = Reports.TryPrepareUsbPassthroughBody47(f208UsbOut, f208Idle, 100, voiceCoilActive: true, allowMotorStop: false);
                        bool f208ScaledOk = Reports.TryPrepareUsbPassthroughBody47(f208UsbOut, f208Active, 50, voiceCoilActive: true) &&
                                            f208UsbOut[2] == 100 && f208UsbOut[3] == 50 && (f208UsbOut[38] & 0x08) == 0x08;
                        bool f208Suppressed = Reports.TryPrepareUsbPassthroughBody47(f208UsbOut, f208Active, 100, suppressGameRumble: true);
                        Check((v2Bt[0] & 0x0E) == 0x0E && (v2Bt[38] & 0x04) == 0x04 && v2Bt[2] == 180 && v2Bt[10] == 0x25 &&
                              v2UsbOk && (v2Usb[0] & 0x0E) == 0x0E && (v2Usb[38] & 0x04) == 0x04 && v2Usb[2] == 180 &&
                              !f208IdleKept && f208ScaledOk && !f208Suppressed,
                              "Enhanced f2=0x04 non-zero asserts 0x02 and f2=0x08 (USE_RUMBLE_NOT_HAPTICS2) scales, suppresses, and strips idle zeros cleanly on USB & BT");

                        // 8b2) UI rumble test pulse (suppressGameRumble: true) must strip explicit 0x01 audio-haptics restore (FD/04)
                        //      so game restore frames cannot cancel an active test vibration while keeping triggers, lightbar, and USB audio intact
                        var fd04DuringTest = new byte[47];
                        fd04DuringTest[0] = 0xFD; // 0xF0 audio + 0x0C triggers + 0x01 explicit restore (motors = 0,0)
                        fd04DuringTest[1] = 0x04; // lightbar
                        fd04DuringTest[10] = 0x25; fd04DuringTest[21] = 0x21;
                        fd04DuringTest[38] = 0x06; // 0x02 lightbar setup + 0x04 capability
                        fd04DuringTest[44] = 0x10; fd04DuringTest[45] = 0x80; fd04DuringTest[46] = 0xFF;
                        var usbSuppRestore = new byte[47];
                        var btSuppRestore = new byte[47];
                        bool usbSuppRestoreOk = Reports.TryPrepareUsbPassthroughBody47(usbSuppRestore, fd04DuringTest, 100, suppressGameRumble: true, voiceCoilActive: true);
                        Reports.PreparePassthroughBody47(btSuppRestore, fd04DuringTest, 100, voiceCoilActive: true, suppressGameRumble: true, ownBtAudio: true);
                        Check(usbSuppRestoreOk &&
                              (usbSuppRestore[0] & 0x03) == 0 && (usbSuppRestore[0] & 0xFC) == 0xFC &&
                              (usbSuppRestore[1] & 0x04) == 0x04 && (usbSuppRestore[38] & 0x0F) == 0x02 &&
                              usbSuppRestore[10] == 0x25 && usbSuppRestore[21] == 0x21 &&
                              !Reports.IsAudioHapticsRestore(usbSuppRestore) && !Reports.IsClassicRumbleCommand(usbSuppRestore) &&
                              (btSuppRestore[0] & 0x0F) == 0x0C && (btSuppRestore[1] & 0x04) == 0x04 &&
                              (btSuppRestore[38] & 0x0F) == 0x02 && btSuppRestore[10] == 0x25 &&
                              !Reports.IsAudioHapticsRestore(btSuppRestore) && !Reports.IsClassicRumbleCommand(btSuppRestore),
                              "suppressGameRumble=true strips FD/04 explicit 0x01 restore during UI rumble tests while preserving triggers, lightbar, and USB audio");

                        // 8c) ExtractUsbOutputBody handles 64B prefixed reports on non-Edge DS5 and 48B prefixed on Edge without byte-shifting
                        var ds5Prefixed64 = new byte[64];
                        ds5Prefixed64[0] = 0x02; ds5Prefixed64[1] = 0x0F; ds5Prefixed64[3] = 0xC8; ds5Prefixed64[11] = 0x26;
                        var ds5Unprefixed47 = new byte[47];
                        ds5Unprefixed47[0] = 0x02; ds5Unprefixed47[2] = 0x99; ds5Unprefixed47[10] = 0x25;
                        var edgePrefixed48 = new byte[48];
                        edgePrefixed48[0] = 0x02; edgePrefixed48[1] = 0x0D; edgePrefixed48[3] = 0xAA;
                        var eDs5_64 = VirtualSense.ExtractUsbOutputBody(ds5Prefixed64, edge: false);
                        var eDs5_47 = VirtualSense.ExtractUsbOutputBody(ds5Unprefixed47, edge: false);
                        var eEdge_48 = VirtualSense.ExtractUsbOutputBody(edgePrefixed48, edge: true);
                        Check(eDs5_64.Length == 63 && eDs5_64[0] == 0x0F && eDs5_64[2] == 0xC8 && eDs5_64[10] == 0x26 &&
                              eDs5_47.Length == 47 && eDs5_47[0] == 0x02 && eDs5_47[2] == 0x99 && eDs5_47[10] == 0x25 &&
                              eEdge_48.Length == 47 && eEdge_48[0] == 0x0D && eEdge_48[2] == 0xAA,
                              "VirtualSense.ExtractUsbOutputBody strips 48B/64B report-ID prefix on both DS5 & Edge while preserving 47B/63B unprefixed f0=0x02");

                        // 8d) End-to-end live BluetoothPacer pipe test: repeated RE4R MOD trigger + rumble bursts interleaved with voice-coil init
                        {
                            string modPipeName = "DualFusion_Re4Mod_" + Guid.NewGuid().ToString("N");
                            var modSrv = new System.IO.Pipes.NamedPipeServerStream(
                                modPipeName, System.IO.Pipes.PipeDirection.InOut, 1,
                                System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous, 4096, 4096);
                            var modConn = modSrv.WaitForConnectionAsync();
                            var modCli = new FileStream(@"\\.\pipe\" + modPipeName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous);
                            Check(modConn.Wait(2000), "RE4R MOD BluetoothPacer test pipe connected");
                            var modStream = new InputStream(modCli, isBt: true, maxOutputReportLength: 547);
                            var modRxQueue = new Queue<byte[]>();
                            using var modSig = new SemaphoreSlim(0, 128);
                            using var modCts = new CancellationTokenSource();
                            var modReader = System.Threading.Tasks.Task.Run(async () =>
                            {
                                var modBuf = new byte[547];
                                try
                                {
                                    while (!modCts.IsCancellationRequested)
                                    {
                                        int modGot = 0;
                                        while (modGot < modBuf.Length)
                                        {
                                            int modRead = await modSrv.ReadAsync(modBuf, modGot, modBuf.Length - modGot, modCts.Token);
                                            if (modRead <= 0) return;
                                            modGot += modRead;
                                        }
                                        var modCopy = new byte[modBuf.Length];
                                        Buffer.BlockCopy(modBuf, 0, modCopy, 0, modBuf.Length);
                                        lock (modRxQueue) modRxQueue.Enqueue(modCopy);
                                        modSig.Release();
                                    }
                                }
                                catch (OperationCanceledException) { }
                            });
                            bool TryTakeModPacket(int modTimeoutMs, out byte[] modPkt)
                            {
                                if (!modSig.Wait(modTimeoutMs)) { modPkt = Array.Empty<byte>(); return false; }
                                lock (modRxQueue)
                                {
                                    if (modRxQueue.Count > 0) { modPkt = modRxQueue.Dequeue(); return true; }
                                }
                                modPkt = Array.Empty<byte>();
                                return false;
                            }
                            using (modSrv)
                            using (modStream)
                            {
                                try
                                {
                                    using var modPacer = new BluetoothPacer(modStream, null, new NoopOpusEncoder(), new NoopOpusDecoder());
                                    modPacer.UpdateConfig(new Profile { Mode = OutputMode.DS5, Rumble = 100 }, hidHideActive: true, micMuted: false);

                                    // 1. Initial voice-coil / speaker audio init (0xF1)
                                    modPacer.ForceVoiceCoilInit();
                                    Check(TryTakeModPacket(1000, out var initVcPkt) &&
                                          initVcPkt[0] == 0x31 && initVcPkt[3] == 0xF1 &&
                                          Reports.IsAudioHapticsRestore(initVcPkt.AsSpan(3, 47)) &&
                                          !Reports.IsClassicRumbleCommand(initVcPkt.AsSpan(3, 47)),
                                          $"RE4R MOD pipe received initial 0xF1 voice-coil restore (id=0x{(initVcPkt.Length > 0 ? initVcPkt[0] : 0):X2}, f0=0x{(initVcPkt.Length > 3 ? initVcPkt[3] : 0):X2})");

                                    // 2. Idle trigger-only MOD packet that includes f0=0x0F with motors=(0,0) while in voice-coil mode:
                                    //    must strip idle 0x03 so triggers (0x0C) arrive WITHOUT knocking controller out of voice-coil mode!
                                    var idleTrig = new byte[47];
                                    idleTrig[0] = 0x0F; idleTrig[10] = 0x25; idleTrig[11] = 0x14; idleTrig[21] = 0x21;
                                    modPacer.EnqueueStatePassthrough(idleTrig);
                                    Check(TryTakeModPacket(1000, out var idlePkt) &&
                                          idlePkt[0] == 0x31 && (idlePkt[3] & 0x0F) == 0x0C && idlePkt[13] == 0x25 && idlePkt[24] == 0x21 &&
                                          !modPacer.HasActiveClassicRumble && modPacer.GetDebugSnapshot().VoiceCoilActive,
                                          $"RE4R MOD idle f0=0x0F (0,0) delivers triggers without exiting voice-coil mode (f0=0x{(idlePkt.Length > 3 ? idlePkt[3] : 0):X2}, R2=0x{(idlePkt.Length > 13 ? idlePkt[13] : 0):X2})");

                                    // 3. Trigger self-test must invalidate lastPassthrough47 so re-sending identical idleTrig afterwards is NOT dropped!
                                    modPacer.InjectTriggerTest(durationMs: 400);
                                    Check(TryTakeModPacket(1000, out var trigStartPkt) &&
                                          trigStartPkt[0] == 0x31 && (trigStartPkt[3] & 0x0C) == 0x0C &&
                                          trigStartPkt[13] == 0x21 && trigStartPkt[24] == 0x21 &&
                                          TryTakeModPacket(1500, out var trigStopPkt) &&
                                          trigStopPkt[0] == 0x31 && (trigStopPkt[3] & 0x0C) == 0x0C &&
                                          trigStopPkt[13] == 0x05 && trigStopPkt[24] == 0x05,
                                          "RE4R MOD pipe verified trigger self-test start (0x21) and release (0x05) packets in order");
                                    modPacer.EnqueueStatePassthrough(idleTrig);
                                    Check(TryTakeModPacket(1000, out var resentTrigPkt) &&
                                          resentTrigPkt[0] == 0x31 && (resentTrigPkt[3] & 0x0F) == 0x0C &&
                                          resentTrigPkt[13] == 0x25 && resentTrigPkt[24] == 0x21,
                                          "RE4R MOD re-sent identical trigger packet after InjectTriggerTest is delivered intact (not swallowed by dedup)");

                                    // 4. Four consecutive MOD shot bursts (f0=0x0D non-zero WITHOUT 0x02 + R2=0x26), interleaved with stop + voice-coil init!
                                    int burstsDelivered = 0;
                                    for (int shot = 0; shot < 4; shot++)
                                    {
                                        var shotOn = new byte[47];
                                        shotOn[0] = 0x0D; // bit 0 + triggers, NO bit 1 (0x02)
                                        shotOn[2] = (byte)(180 + shot * 10);
                                        shotOn[3] = (byte)(140 + shot * 10);
                                        shotOn[10] = 0x26; shotOn[11] = 0xFF; shotOn[19] = (byte)(20 + shot);
                                        shotOn[21] = 0x21; shotOn[22] = 0x3F;
                                        modPacer.EnqueueStatePassthrough(shotOn);
                                        if (!TryTakeModPacket(1000, out var onPkt)) break;
                                        if (onPkt[0] == 0x31 && (onPkt[3] & 0x0F) == 0x0F &&
                                            onPkt[5] == shotOn[2] && onPkt[6] == shotOn[3] &&
                                            onPkt[13] == 0x26 && onPkt[22] == (byte)(20 + shot) && onPkt[24] == 0x21 &&
                                            modPacer.HasActiveClassicRumble)
                                        {
                                            burstsDelivered++;
                                        }

                                        // Stop burst + interleave voice-coil audio init before next shot
                                        var shotOff = new byte[47];
                                        shotOff[0] = 0x0F; shotOff[2] = 0; shotOff[3] = 0; shotOff[10] = 0x25; shotOff[21] = 0x21;
                                        modPacer.EnqueueStatePassthrough(shotOff);
                                        Check(TryTakeModPacket(1000, out var offPkt) &&
                                              offPkt[0] == 0x31 && (offPkt[3] & 0x0F) == 0x0F &&
                                              offPkt[5] == 0 && offPkt[6] == 0 && offPkt[13] == 0x25 && offPkt[24] == 0x21 &&
                                              SpinWait.SpinUntil(() => !modPacer.HasActiveClassicRumble, 1000),
                                              $"RE4R MOD shot #{shot + 1} stop flushed cleanly with zero motors and preserved triggers");
                                        modPacer.ForceVoiceCoilInit();
                                        Check(TryTakeModPacket(1000, out var vcAfterPkt) &&
                                              vcAfterPkt[0] == 0x31 && vcAfterPkt[3] == 0xF1 &&
                                              Reports.IsAudioHapticsRestore(vcAfterPkt.AsSpan(3, 47)),
                                              $"RE4R MOD voice-coil 0xF1 restore after shot #{shot + 1} flushed cleanly");
                                    }
                                    var modSnap = modPacer.GetDebugSnapshot();
                                    int leftoverRx;
                                    lock (modRxQueue) leftoverRx = modRxQueue.Count;
                                    Check(burstsDelivered == 4 && modSnap.WriteErrors == 0 && leftoverRx == 0,
                                          $"RE4R MOD delivered all 4 consecutive trigger+rumble bursts with 0 WriteErrors and exact packet order (bursts={burstsDelivered}/4, err={modSnap.WriteErrors}, leftover={leftoverRx})");
                                }
                                finally
                                {
                                    modCts.Cancel();
                                    try { modReader.Wait(500); } catch { }
                                }
                            }
                        }
                    }
                }
            }
            {
                // ---- TrayRecreatePolicy, TrayCoordinator auto-dismiss guard, HideQuick resolution & PR #36 on-demand scroll hook alignment ----
                // 1) TrayRecreatePolicy progressive backoff, bounded exhaustion, TaskbarCreated reset, and recovery reset
                var trayPol = new TrayRecreatePolicy();
                trayPol.OnTrayState(hasTray: true, nowMs: 1_000);
                Check(!trayPol.IsRetryArmed && !trayPol.ShouldRetryNow(hasTray: true, nowMs: 5_000) && !trayPol.ShouldRetryNow(hasTray: false, nowMs: 5_000),
                      "TrayRecreatePolicy stays idle when initial tray creation succeeds");

                trayPol.OnTrayState(hasTray: false, nowMs: 1_000);
                Check(trayPol.IsRetryArmed && !trayPol.ShouldRetryNow(hasTray: false, nowMs: 1_999) && trayPol.ShouldRetryNow(hasTray: false, nowMs: 2_000),
                      "TrayRecreatePolicy arms 1s initial retry when cold-start NIM_ADD fails");

                long[] trayExpectedDelays = [2_000, 4_000, 8_000, 15_000, 30_000, 30_000, 30_000, 30_000, 30_000, 30_000, 30_000];
                long trayNow = 2_000;
                for (int stepIdx = 0; stepIdx < trayExpectedDelays.Length; stepIdx++)
                {
                    Check(!trayPol.RecordAttemptResult(succeeded: false, nowMs: trayNow), "TrayRecreatePolicy records failed attempt");
                    Check(trayPol.Attempts == stepIdx + 1 && trayPol.IsRetryArmed &&
                          !trayPol.ShouldRetryNow(hasTray: false, nowMs: trayNow + trayExpectedDelays[stepIdx] - 1) &&
                          trayPol.ShouldRetryNow(hasTray: false, nowMs: trayNow + trayExpectedDelays[stepIdx]),
                          $"TrayRecreatePolicy schedules bounded backoff step {stepIdx + 1} ({trayExpectedDelays[stepIdx]}ms)");
                    trayNow += trayExpectedDelays[stepIdx];
                }
                // 12th failure exhausts automatic background budget
                Check(!trayPol.RecordAttemptResult(succeeded: false, nowMs: trayNow) &&
                      trayPol.Attempts == TrayRecreatePolicy.MaxAttempts && trayPol.IsExhausted &&
                      !trayPol.IsRetryArmed && !trayPol.ShouldRetryNow(hasTray: false, nowMs: trayNow + 1_000_000),
                      "TrayRecreatePolicy stops automatic retries cleanly after MaxAttempts");

                // Explorer TaskbarCreated failure re-arms a fresh retry budget; success resets completely
                trayPol.OnTaskbarCreatedFailed(nowMs: trayNow + 5_000);
                Check(trayPol.Attempts == 0 && trayPol.IsRetryArmed && !trayPol.IsExhausted &&
                      !trayPol.ShouldRetryNow(hasTray: false, nowMs: trayNow + 5_999) &&
                      trayPol.ShouldRetryNow(hasTray: false, nowMs: trayNow + 6_000),
                      "TrayRecreatePolicy resets and re-arms on TaskbarCreated failure");
                Check(trayPol.RecordAttemptResult(succeeded: true, nowMs: trayNow + 6_000) &&
                      trayPol.Attempts == 0 && !trayPol.IsRetryArmed && !trayPol.IsExhausted,
                      "TrayRecreatePolicy clears retry state completely once tray creation succeeds");

                // 2) TrayCoordinator.ShouldAutoDismissOnDeactivate: never hides when pinned or without tray icon
                Check(TrayCoordinator.ShouldAutoDismissOnDeactivate(pinned: false, canAutoDismiss: true) &&
                      !TrayCoordinator.ShouldAutoDismissOnDeactivate(pinned: false, canAutoDismiss: false) &&
                      !TrayCoordinator.ShouldAutoDismissOnDeactivate(pinned: true, canAutoDismiss: true) &&
                      !TrayCoordinator.ShouldAutoDismissOnDeactivate(pinned: true, canAutoDismiss: false),
                      "TrayCoordinator.ShouldAutoDismissOnDeactivate blocks blur-hide when pinned or when tray icon is unavailable");

                // 3) App.ResolveHideQuickOutcome & ShouldHideMinimizedOnTrayRecovered
                int trayRestoreCalls = 0;
                Check(App.ResolveHideQuickOutcome(hasTray: true, () => { trayRestoreCalls++; return true; }) == App.HideQuickOutcome.HideToTray && trayRestoreCalls == 0,
                      "ResolveHideQuickOutcome hides directly to tray without invoking restore when HasTray is true");
                Check(App.ResolveHideQuickOutcome(hasTray: false, () => { trayRestoreCalls++; return true; }) == App.HideQuickOutcome.HideToTray && trayRestoreCalls == 1,
                      "ResolveHideQuickOutcome retries tray restore and hides to tray when restore succeeds");
                Check(App.ResolveHideQuickOutcome(hasTray: false, () => { trayRestoreCalls++; return false; }) == App.HideQuickOutcome.MinimizeToTaskbar && trayRestoreCalls == 2,
                      "ResolveHideQuickOutcome falls back to taskbar minimize when HasTray is false and restore fails");
                Check(App.ShouldHideMinimizedOnTrayRecovered(liveHasTray: true, isPrimaryMinimized: true, isBusy: false) &&
                      !App.ShouldHideMinimizedOnTrayRecovered(liveHasTray: false, isPrimaryMinimized: true, isBusy: false) &&
                      !App.ShouldHideMinimizedOnTrayRecovered(liveHasTray: true, isPrimaryMinimized: false, isBusy: false) &&
                      !App.ShouldHideMinimizedOnTrayRecovered(liveHasTray: true, isPrimaryMinimized: true, isBusy: true) &&
                      App.ResolveTrayAvailabilityAction(liveHasTray: true, isPrimaryMinimized: true, isBusy: true) == App.TrayAvailabilityAction.DeferWhileMinimizedBusy &&
                      App.ResolveTrayAvailabilityAction(liveHasTray: true, isPrimaryMinimized: true, isBusy: false) == App.TrayAvailabilityAction.HideMinimizedAndSyncChrome &&
                      App.ResolveTrayAvailabilityAction(liveHasTray: true, isPrimaryMinimized: false, isBusy: true) == App.TrayAvailabilityAction.SyncChromeOnly &&
                      App.ResolveTrayAvailabilityAction(liveHasTray: false, isPrimaryMinimized: true, isBusy: true) == App.TrayAvailabilityAction.SyncChromeOnly &&
                      App.ResolveTrayAvailabilityAction(liveHasTray: false, isPrimaryMinimized: true, isBusy: false) == App.TrayAvailabilityAction.SyncChromeOnly,
                      "ResolveTrayAvailabilityAction defers chrome/hide while minimized+Busy, tucks when Busy clears, and syncs live state otherwise");

                // 4) PR #36 on-demand WH_MOUSE_LL hook alignment across HasTray false -> true -> false transitions
                var trayScrollPol = new TrayScrollHookPolicy();
                bool effNoTray = Shell.ComputeEffectiveTrayScrollEnabled(requested: true, handoffSuspended: false, testingMode: false, hasTray: false, disposed: false);
                bool effHandoff = Shell.ComputeEffectiveTrayScrollEnabled(requested: true, handoffSuspended: true, testingMode: false, hasTray: true, disposed: false);
                bool effRecovered = Shell.ComputeEffectiveTrayScrollEnabled(requested: true, handoffSuspended: false, testingMode: false, hasTray: true, disposed: false);
                bool effDisposed = Shell.ComputeEffectiveTrayScrollEnabled(requested: true, handoffSuspended: false, testingMode: false, hasTray: true, disposed: true);
                trayScrollPol.SetEnabled(effNoTray);
                bool blockedWithoutTray = !trayScrollPol.Enabled && !trayScrollPol.OnTrayHover(10_000) && !trayScrollPol.HookActive;
                bool recoverDoesNotEagerHook = !trayScrollPol.SetEnabled(effRecovered) && trayScrollPol.Enabled && !trayScrollPol.HookActive;
                bool hoverArmsAfterRecover = trayScrollPol.OnTrayHover(10_500) && trayScrollPol.HookActive;
                bool lossUnhooksImmediately = trayScrollPol.SetEnabled(effNoTray) && !trayScrollPol.Enabled && !trayScrollPol.HookActive;
                Check(!effNoTray && !effHandoff && effRecovered && !effDisposed &&
                      blockedWithoutTray && recoverDoesNotEagerHook && hoverArmsAfterRecover && lossUnhooksImmediately,
                      "Tray icon recovery re-enables TrayScrollHookPolicy on demand without eager WH_MOUSE_LL installation and unhooks immediately on tray loss");
            }
            if(mode=="--gip-test"){
                Check(VirtualSense.Elevated && VirtualSense.IsUsbipAvailable(), $"GIP prerequisites ready (elev={VirtualSense.Elevated}, usbip={VirtualSense.IsUsbipAvailable()})");
                int before = Native.Count();
                int beforeMask = 0;
                for (int i = 0; i < 4; i++) if (Native.XInputGetState(i, out _) == 0) beforeMask |= (1 << i);
                int rxCount = 0;
                using (var gip = new XboxOneGip())
                {
                    gip.RawOutputObserver = _ => Interlocked.Increment(ref rxCount);
                    gip.Submit(default);
                    bool mounted = SpinWait.SpinUntil(() => Native.Count() > before, 5500);
                    Check(mounted, $"XboxOneGip mounted live XInput device (before={before}, after={Native.Count()})");
                    Thread.Sleep(500);
                    int slot = -1;
                    for (int i = 0; i < 4; i++) if ((beforeMask & (1 << i)) == 0 && Native.XInputGetState(i, out _) == 0) { slot = i; break; }
                    Check(slot >= 0, $"XboxOneGip assigned fresh XInput slot {slot}");

                    var testOut = new Output(0x1000, 180, 90, 12345, -13456, 0, 0);
                    bool inputOk = false;
                    string inputDetail = "no report";
                    for (int k = 0; k < 20; k++)
                    {
                        gip.Submit(testOut);
                        Thread.Sleep(50);
                        if (slot >= 0 && Native.XInputGetState(slot, out var st) == 0 &&
                            st.Buttons == 0x1000 && Math.Abs(st.LT - 180) <= 2 && Math.Abs(st.RT - 90) <= 2 &&
                            st.LX == 12345 && st.LY == -13456)
                        {
                            inputOk = true;
                            inputDetail = $"k={k} btn=0x{st.Buttons:X4} LT={st.LT} RT={st.RT} LX={st.LX} LY={st.LY}";
                            break;
                        }
                    }
                    Check(inputOk, $"XboxOneGip live input matches XInputGetState ({inputDetail})");

                    if (slot >= 0)
                    {
                        uint motors = 0x8000C000; // Left=75%, Right=50%
                        int parsedMotors = 0;
                        int stoppedMotors = -1;
                        try
                        {
                            uint rrc = Native.XInputSetState(slot, ref motors);
                            Check(rrc == 0, $"XInputSetState succeeded on GIP slot {slot} (rc={rrc})");
                            SpinWait.SpinUntil(() => gip.Motors != 0, 1500);
                            parsedMotors = gip.Motors;
                        }
                        finally
                        {
                            motors = 0;
                            Native.XInputSetState(slot, ref motors);
                        }
                        SpinWait.SpinUntil(() => gip.Motors == 0, 1500);
                        stoppedMotors = gip.Motors;
                        int big = (parsedMotors >> 8) & 0xFF;
                        int small = parsedMotors & 0xFF;
                        Check(big is >= 180 and <= 200 && small is >= 120 and <= 135 && stoppedMotors == 0,
                              $"XboxOneGip live rumble parsed & stopped cleanly (rx={rxCount}, on=0x{parsedMotors:X4} [L={big},R={small}], off=0x{stoppedMotors:X4})");
                    }
                    gip.Submit(default);
                }
                Check(SpinWait.SpinUntil(() => Native.Count() == before, 5500), "XboxOneGip cleanly unplugged");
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

    sealed class TrackingRecoveryFileStream(string path, Action onDispose)
        : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.Asynchronous)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) onDispose();
            base.Dispose(disposing);
        }
    }

    sealed class NoopOpusEncoder : IOpusFrameEncoder
    {
        public bool IsAvailable => false;
        public string Version => "noop";
        public int Encode48kStereo10ms(ReadOnlySpan<short> pcm480Stereo, Span<byte> out200) => 0;
        public void Dispose() { }
    }

    sealed class NoopOpusDecoder : IOpusFrameDecoder
    {
        public bool IsAvailable => false;
        public int Decode48kMono10ms(ReadOnlySpan<byte> opusPacket, Span<short> out480Mono) => 0;
        public void Dispose() { }
    }

    sealed class TrackingByteArrayPool : ArrayPool<byte>
    {
        public const byte Canary = 0xA5;
        readonly object gate = new();
        readonly HashSet<byte[]> active = new(ReferenceEqualityComparer.Instance);
        readonly HashSet<byte[]> everRented = new(ReferenceEqualityComparer.Instance);
        public int TotalRents { get; private set; }
        public int TotalReturns { get; private set; }
        public int DoubleReturns { get; private set; }
        public int UnknownReturns { get; private set; }
        public int ActiveCount { get { lock (gate) return active.Count; } }

        public override byte[] Rent(int minimumLength)
        {
            var arr = new byte[minimumLength + 257];
            arr.AsSpan(minimumLength).Fill(Canary);
            lock (gate)
            {
                active.Add(arr);
                everRented.Add(arr);
                TotalRents++;
            }
            return arr;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            lock (gate)
            {
                TotalReturns++;
                if (!active.Remove(array))
                {
                    if (everRented.Contains(array)) DoubleReturns++;
                    else UnknownReturns++;
                }
            }
        }
    }
}