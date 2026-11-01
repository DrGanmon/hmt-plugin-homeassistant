using System;
using System.Runtime.InteropServices;
using System.Threading;
// Doorbell camera test: plays the HA live stream (HLS) muted with the TV's hardware player in a 640x360 area of the
// overlay window, logs player state, errors, interruptions and buffering, and stops after the given seconds.
// Run only with the user's approval: a second player may conflict with the playback of the foreground app.
static class CameraProbe {
 const string Lib="libcapi-media-player.so.0";
 [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void IntCallback(int value,IntPtr user);
 [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void VoidCallback(IntPtr user);
 [DllImport(Lib)] static extern int player_create(out IntPtr player);
 [DllImport(Lib)] static extern int player_destroy(IntPtr player);
 [DllImport(Lib)] static extern int player_set_uri(IntPtr player,string uri);
 [DllImport(Lib)] static extern int player_set_mute(IntPtr player,[MarshalAs(UnmanagedType.I1)] bool muted);
 [DllImport(Lib)] static extern int player_set_display(IntPtr player,int type,IntPtr display);
 [DllImport(Lib)] static extern int player_set_display_mode(IntPtr player,int mode);
 [DllImport(Lib)] static extern int player_set_display_roi_area(IntPtr player,int x,int y,int width,int height);
 [DllImport(Lib)] static extern int player_set_error_cb(IntPtr player,IntCallback callback,IntPtr user);
 [DllImport(Lib)] static extern int player_set_interrupted_cb(IntPtr player,IntCallback callback,IntPtr user);
 [DllImport(Lib)] static extern int player_set_buffering_cb(IntPtr player,IntCallback callback,IntPtr user);
 [DllImport(Lib)] static extern int player_prepare_async(IntPtr player,VoidCallback callback,IntPtr user);
 [DllImport(Lib)] static extern int player_start(IntPtr player);
 [DllImport(Lib)] static extern int player_stop(IntPtr player);
 [DllImport(Lib)] static extern int player_unprepare(IntPtr player);
 [DllImport(Lib)] static extern int player_get_state(IntPtr player,out int state);
 [DllImport(Lib)] static extern int player_get_video_size(IntPtr player,out int width,out int height);
 // Kept alive for the native callbacks.
 static readonly IntCallback OnError=(e,_)=>Console.WriteLine("CAM_ERROR 0x"+e.ToString("x8"));
 static readonly IntCallback OnInterrupted=(c,_)=>Console.WriteLine("CAM_INTERRUPTED code="+c);
 static readonly IntCallback OnBuffering=(p,_)=>{if(p==0||p==100)Console.WriteLine("CAM_BUFFERING "+p);};
 static readonly ManualResetEventSlim prepared=new ManualResetEventSlim();
 static readonly VoidCallback OnPrepared=_=>{Console.WriteLine("CAM_PREPARED");prepared.Set();};
 const int DisplayOverlay=0,ModeDstRoi=5;
 static void Log(string step,int rc){Console.WriteLine("CAM_"+step+" rc=0x"+rc.ToString("x8"));if(rc!=0)throw new Exception(step+" failed 0x"+rc.ToString("x8"));}
 // Public H.264 reference stream for the counter-check (is the player usable at all from this context?).
 public const string ReferenceStream="https://devstreaming-cdn.apple.com/videos/streaming/examples/bipbop_4x3/bipbop_4x3_variant.m3u8";
 public static int Run(string entity,int seconds){
  if(seconds<5||seconds>60)throw new Exception("seconds out of range");
  GuidedOverlay.Quiet=true;
  return GuidedOverlay.Run(_=>{
   string url=entity=="reference"?ReferenceStream:HaAssistant.CameraStream(entity);Console.WriteLine("CAM_URL ok "+(entity=="reference"?"reference":"camera"));
   IntPtr player=IntPtr.Zero;
   try{
    Log("CREATE",player_create(out player));
    player_set_error_cb(player,OnError,IntPtr.Zero);player_set_interrupted_cb(player,OnInterrupted,IntPtr.Zero);player_set_buffering_cb(player,OnBuffering,IntPtr.Zero);
    Log("URI",player_set_uri(player,url));Log("MUTE",player_set_mute(player,true));
    // Display calls on the EFL main loop, where the overlay window lives.
    var displayed=new ManualResetEventSlim();int displayRc=-1;
    GuidedOverlay.Invoke(()=>{displayRc=player_set_display(player,DisplayOverlay,GuidedOverlay.Window);if(displayRc==0){player_set_display_mode(player,ModeDstRoi);displayRc=player_set_display_roi_area(player,1240,60,640,360);}displayed.Set();});
    if(!displayed.Wait(5000))throw new Exception("display timeout");Log("DISPLAY",displayRc);
    Log("PREPARE_ASYNC",player_prepare_async(player,OnPrepared,IntPtr.Zero));
    if(!prepared.Wait(20000))throw new Exception("prepare timeout");
    if(player_get_video_size(player,out int w,out int h)==0)Console.WriteLine("CAM_VIDEO "+w+"x"+h);
    var clock=System.Diagnostics.Stopwatch.StartNew();Log("START",player_start(player));
    while(clock.ElapsedMilliseconds<seconds*1000L){Thread.Sleep(2000);player_get_state(player,out int state);Console.WriteLine("CAM_STATE "+state+" at_s="+clock.ElapsedMilliseconds/1000);}
    return 0;
   }finally{
    if(player!=IntPtr.Zero){Console.WriteLine("CAM_STOP rc=0x"+player_stop(player).ToString("x8"));player_unprepare(player);player_destroy(player);Console.WriteLine("CAM_DESTROYED");}
   }
  });
 }
}
