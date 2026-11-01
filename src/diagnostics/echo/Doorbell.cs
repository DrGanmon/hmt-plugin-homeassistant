using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
// Doorbell: watches the configured HA event entity and, on a ring, shows a live camera picture top right in the
// overlay for a limited time. Home Assistant offers no video for the TV's player next to the foreground app (the
// hardware decoder belongs to it), so the picture is a sequence of snapshots (camera_proxy) decoded by Evas.
// Frames only live in RAM. "Okay Nabu, stopp" or the time limit hides it; a new ring restarts the time.
static class Doorbell {
 const string Lib="libevas.so.1";
 [DllImport(Lib)] static extern IntPtr evas_object_evas_get(IntPtr obj);
 [DllImport(Lib)] static extern IntPtr evas_object_image_filled_add(IntPtr evas);
 [DllImport(Lib)] static extern void evas_object_image_load_size_set(IntPtr obj,int w,int h);
 [DllImport(Lib)] static extern void evas_object_image_memfile_set(IntPtr obj,byte[] data,int size,string format,string key);
 [DllImport(Lib)] static extern int evas_object_image_load_error_get(IntPtr obj);
 [DllImport(Lib)] static extern IntPtr evas_object_rectangle_add(IntPtr evas);
 [DllImport(Lib)] static extern IntPtr evas_object_text_add(IntPtr evas);
 [DllImport(Lib)] static extern void evas_object_text_font_set(IntPtr obj,string font,int size);
 [DllImport(Lib)] static extern void evas_object_text_text_set(IntPtr obj,string text);
 [DllImport(Lib)] static extern void evas_object_color_set(IntPtr obj,int r,int g,int b,int a);
 [DllImport(Lib)] static extern void evas_object_move(IntPtr obj,int x,int y);
 [DllImport(Lib)] static extern void evas_object_resize(IntPtr obj,int w,int h);
 [DllImport(Lib)] static extern void evas_object_show(IntPtr obj);
 [DllImport(Lib)] static extern void evas_object_hide(IntPtr obj);
 [DllImport(Lib)] static extern void evas_object_pass_events_set(IntPtr obj,int pass);
 const int X=1240,Y=60,W=640,H=360;
 public const string TestTrigger=ServicePaths.Stage+"ht-doorbell.test";
 public sealed class Config{public bool Enabled;public string Event,Camera;public int Seconds;}
 public static Config Read(){
  var c=new Config{Seconds=60};
  try{
   using var doc=JsonDocument.Parse(File.ReadAllText(ServicePaths.Settings));var r=doc.RootElement;
   c.Enabled=r.TryGetProperty("doorbell_enabled",out var e)&&e.ValueKind==JsonValueKind.True;
   c.Event=r.TryGetProperty("doorbell_event",out var ev)?ev.GetString():null;c.Camera=r.TryGetProperty("doorbell_camera",out var cam)?cam.GetString():null;
   if(r.TryGetProperty("doorbell_seconds",out var s)&&s.TryGetInt32(out int sec)&&sec>=15&&sec<=300)c.Seconds=sec;
  }catch(Exception){}
  if(!System.Text.RegularExpressions.Regex.IsMatch(c.Event??"",@"^(event|binary_sensor)\.[a-z0-9_]{1,100}$")||!System.Text.RegularExpressions.Regex.IsMatch(c.Camera??"",@"^camera\.[a-z0-9_]{1,100}$"))c.Enabled=false;
  return c;
 }
 // Ring detection from successive states: an event entity's state is the time of its last event; a binary
 // sensor rings on "on". The first state, unavailable/unknown and a restored old timestamp never ring.
 public sealed class RingFilter{
  string last;bool started;
  public bool Observe(string state){
   if(string.IsNullOrEmpty(state)||state=="unavailable"||state=="unknown")return false;
   bool binary=state=="on"||state=="off";bool ring=started&&state!=last&&(binary?state=="on":true);
   last=state;started=true;return ring;
  }
 }
 static CancellationTokenSource showing;static readonly object gate=new object();
 public static bool Visible{get{lock(gate)return showing!=null;}}
 public static void Hide(){lock(gate)showing?.Cancel();}
 // Watch loop for the service lifetime: reconnects with backoff and follows setting changes.
 public static void Start(HaAssistant assistant){
  if(assistant==null)return;
  // Test trigger (staged by tools/doorbell_test.py with the user's approval): behaves like a ring.
  Task.Run(async()=>{while(true){await Task.Delay(1000);if(File.Exists(TestTrigger)){try{File.Delete(TestTrigger);}catch(Exception){}Console.WriteLine("DOORBELL_TEST");Show(assistant);}}});
  Task.Run(async()=>{
   int failures=0;
   while(true){
    var config=Read();if(!config.Enabled){await Task.Delay(10000);continue;}
    using var session=new CancellationTokenSource();
    // Re-subscribe when the entity or the switch changes on the setup page.
    var watchSettings=Task.Run(async()=>{while(!session.IsCancellationRequested){await Task.Delay(10000);var now=Read();if(now.Enabled!=config.Enabled||now.Event!=config.Event)session.Cancel();}});
    try{
     var filter=new RingFilter();Console.WriteLine("DOORBELL_WATCH "+config.Event);
     await assistant.WatchState(config.Event,state=>{if(filter.Observe(state)){Console.WriteLine("DOORBELL_RING");Show(assistant);}},session.Token);
     failures=0;
    }catch(Exception e){if(!session.IsCancellationRequested){failures++;Console.WriteLine("DOORBELL_WATCH_ERROR "+e.GetType().Name+" "+e.Message);}}
    session.Cancel();await Task.Delay(Math.Min(60000,5000*Math.Max(1,failures)));
   }
  });
 }
 static IntPtr frame,image,caption;
 static void EnsureObjects(){
  if(image!=IntPtr.Zero)return;var canvas=evas_object_evas_get(GuidedOverlay.Window);
  frame=evas_object_rectangle_add(canvas);evas_object_color_set(frame,10,10,10,235);evas_object_move(frame,X-6,Y-6);evas_object_resize(frame,W+12,H+50);evas_object_pass_events_set(frame,1);
  image=evas_object_image_filled_add(canvas);evas_object_image_load_size_set(image,W,H);evas_object_move(image,X,Y);evas_object_resize(image,W,H);evas_object_pass_events_set(image,1);
  caption=evas_object_text_add(canvas);evas_object_text_font_set(caption,"Sans",24);evas_object_color_set(caption,255,255,255,255);evas_object_move(caption,X+4,Y+H+8);evas_object_pass_events_set(caption,1);
 }
 static void Show(HaAssistant assistant){
  var config=Read();if(!config.Enabled)return;
  CancellationTokenSource cts;
  lock(gate){showing?.Cancel();cts=showing=new CancellationTokenSource(config.Seconds*1000);}
  Task.Run(async()=>{
   int shown=0;var clock=System.Diagnostics.Stopwatch.StartNew();
   try{
    using var http=assistant.CameraClient();string label="Es klingelt – Haustür";
    // Two requests in flight: a snapshot takes a few hundred milliseconds, so this roughly doubles the rate.
    async Task Worker(int offset){
     await Task.Delay(offset,cts.Token);
     while(!cts.IsCancellationRequested){
      byte[] jpeg;
      try{jpeg=await assistant.CameraSnapshot(http,config.Camera,cts.Token);}
      catch(Exception e)when(!cts.IsCancellationRequested&&(e is HttpRequestException||e is TaskCanceledException)){await Task.Delay(500,cts.Token);continue;}
      if(jpeg==null||cts.IsCancellationRequested)continue;
      var done=new TaskCompletionSource<bool>();
      GuidedOverlay.Invoke(()=>{
       EnsureObjects();evas_object_image_memfile_set(image,jpeg,jpeg.Length,null,null);
       if(evas_object_image_load_error_get(image)==0){evas_object_text_text_set(caption,label);evas_object_show(frame);evas_object_show(image);evas_object_show(caption);shown++;}
       done.TrySetResult(true);
      });
      await done.Task;
     }
    }
    await Task.WhenAll(Worker(0),Worker(250));
   }catch(OperationCanceledException){}
   catch(Exception e){Console.WriteLine("DOORBELL_ERROR "+e.GetType().Name+" "+e.Message);}
   finally{
    bool current;lock(gate){current=showing==cts;if(current)showing=null;}
    if(current)GuidedOverlay.Invoke(()=>{if(image!=IntPtr.Zero){evas_object_hide(image);evas_object_hide(frame);evas_object_hide(caption);}});
    Console.WriteLine("DOORBELL_SHOWN frames="+shown+" fps="+(shown/Math.Max(1,clock.Elapsed.TotalSeconds)).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture));
   }
  });
 }
 public static void SelfTest(){
  var f=new RingFilter();bool ok=!f.Observe("2026-10-30T17:40:55+00:00")&&!f.Observe("2026-10-30T17:40:55+00:00")&&f.Observe("2026-11-01T12:00:00+00:00")
   &&!f.Observe("unavailable")&&!f.Observe("2026-11-01T12:00:00+00:00")&&f.Observe("2026-11-01T12:05:00+00:00");
  var b=new RingFilter();ok&=!b.Observe("off")&&b.Observe("on")&&!b.Observe("off")&&b.Observe("on")&&!new RingFilter().Observe("on");
  if(!ok)throw new Exception("doorbell ring filter");Console.WriteLine("PASS doorbell ring filter: first state, unavailable and restored timestamp do not ring");
 }
}
