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
 [DllImport(Lib)] static extern void evas_object_image_size_get(IntPtr obj,out int w,out int h);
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
 // Card top right: header (logo, "Es klingelt", place) above the picture, which keeps its aspect ratio (the G6
 // Entry films portrait, 3:4) within 640x560.
 const int Right=1770,Y=30,MaxW=640,MaxH=560,Header=96,Pad=12;
 // Lower edge of the visible doorbell card (0 when hidden); notification cards stack below it.
 public static int Bottom;
 public const string TestTrigger=ServicePaths.Stage+"ht-doorbell.test";
 public sealed class Config{public bool Enabled;public string Event,Camera,Mjpeg;public int Seconds;}
 const string CredentialsPath=ServicePaths.Stage+"ht-go2rtc.json";
 public static Config Read(){
  var c=new Config{Seconds=60};
  try{
   using var doc=JsonDocument.Parse(File.ReadAllText(ServicePaths.Settings));var r=doc.RootElement;
   c.Enabled=r.TryGetProperty("doorbell_enabled",out var e)&&e.ValueKind==JsonValueKind.True;
   c.Event=r.TryGetProperty("doorbell_event",out var ev)?ev.GetString():null;c.Camera=r.TryGetProperty("doorbell_camera",out var cam)?cam.GetString():null;
   if(r.TryGetProperty("doorbell_seconds",out var s)&&s.TryGetInt32(out int sec)&&sec>=15&&sec<=300)c.Seconds=sec;
   c.Mjpeg=r.TryGetProperty("doorbell_mjpeg",out var mj)?mj.GetString():null;
   if(!System.Text.RegularExpressions.Regex.IsMatch(c.Mjpeg??"",@"^http://[A-Za-z0-9.-]{1,253}:[0-9]{1,5}/api/stream\.mjpeg\?src=[A-Za-z0-9_]{1,64}$"))c.Mjpeg=null;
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
  // The doorbell entity is watched together with the notification rules (Notifications.Start). The card for the
  // G6 Entry's portrait picture is drawn ahead of time so the first ring shows it at once.
  Task.Run(()=>{var (w,h)=Fit(640,853);CardPixels(w,h);});
 }
 public static void Ring(HaAssistant assistant)=>Show(assistant);
 [DllImport(Lib)] static extern void evas_object_image_size_set(IntPtr obj,int w,int h);
 [DllImport(Lib)] static extern void evas_object_image_alpha_set(IntPtr obj,byte alpha);
 [DllImport(Lib)] static extern void evas_object_image_data_copy_set(IntPtr obj,uint[] data);
 [DllImport(Lib)] static extern void evas_object_image_data_update_add(IntPtr obj,int x,int y,int w,int h);
 static IntPtr frame,image,title,caption;
 static void EnsureObjects(){
  if(image!=IntPtr.Zero)return;var canvas=evas_object_evas_get(GuidedOverlay.Window);
  frame=evas_object_image_filled_add(canvas);evas_object_image_alpha_set(frame,1);evas_object_pass_events_set(frame,1);
  image=evas_object_image_filled_add(canvas);evas_object_pass_events_set(image,1);
  title=evas_object_text_add(canvas);evas_object_text_font_set(title,"Sans:style=Bold",30);evas_object_color_set(title,255,255,255,255);evas_object_pass_events_set(title,1);
  caption=evas_object_text_add(canvas);evas_object_text_font_set(caption,"Sans",22);evas_object_color_set(caption,200,200,200,255);evas_object_pass_events_set(caption,1);
 }
 static int laidW,laidH;
 static readonly System.Collections.Generic.Dictionary<(int,int),uint[]> cardCache=new System.Collections.Generic.Dictionary<(int,int),uint[]>();
 static (int w,int h) Fit(int iw,int ih){double scale=Math.Min((double)MaxW/iw,(double)MaxH/ih);return ((int)(iw*scale),(int)(ih*scale));}
 static (int cw,int ch) CardSize(int w,int h)=>(w+2*Pad+2*CardArt.Margin,Header+h+Pad+2*CardArt.Margin);
 // Card art is drawn off the main loop (it takes a moment on the TV) and cached per size.
 static uint[] CardPixels(int w,int h){var (cw,ch)=CardSize(w,h);lock(cardCache){if(cardCache.TryGetValue((cw,ch),out var p))return p;}var px=CardArt.Card(cw,ch,new CardArt.Rgb(255,179,0),true,Header/2f);lock(cardCache)cardCache[(cw,ch)]=px;return px;}
 // Fits the picture keeping its aspect ratio; only re-lays out when the source size changes.
 static void Layout(){
  evas_object_image_size_get(image,out int iw,out int ih);if(iw<=0||ih<=0||iw==laidW&&ih==laidH)return;laidW=iw;laidH=ih;
  var (w,h)=Fit(iw,ih);var (cw,ch)=CardSize(w,h);int bx=Right-(w+2*Pad),by=Y;
  evas_object_move(image,bx+Pad,by+Header);evas_object_resize(image,w,h);
  evas_object_move(frame,bx-CardArt.Margin,by-CardArt.Margin);evas_object_resize(frame,cw,ch);
  evas_object_move(title,bx+124,by+16);evas_object_move(caption,bx+124,by+56);Bottom=by+Header+h+Pad;Notifications.Restack();
  Task.Run(()=>{var px=CardPixels(w,h);GuidedOverlay.Invoke(()=>{if(laidW!=iw||laidH!=ih)return;evas_object_image_size_set(frame,cw,ch);evas_object_image_data_copy_set(frame,px);evas_object_image_data_update_add(frame,0,0,cw,ch);evas_object_show(frame);});});
 }
 static void Show(HaAssistant assistant){
  var config=Read();if(!config.Enabled)return;
  CancellationTokenSource cts;
  lock(gate){showing?.Cancel();cts=showing=new CancellationTokenSource(config.Seconds*1000);}
  Task.Run(async()=>{
   int shown=0;var clock=System.Diagnostics.Stopwatch.StartNew();
   try{
    string label="Es klingelt";bool busy=false;long lastShownMs=-1000;
    // Shows the newest frame; frames arriving while one is still being decoded are dropped (at most 10/s).
    void Display(byte[] jpeg){
     long now=clock.ElapsedMilliseconds;if(Volatile.Read(ref busy)||now-lastShownMs<100||cts.IsCancellationRequested)return;
     Volatile.Write(ref busy,true);lastShownMs=now;
     GuidedOverlay.Invoke(()=>{
      try{EnsureObjects();evas_object_image_memfile_set(image,jpeg,jpeg.Length,null,null);
       if(evas_object_image_load_error_get(image)==0){Layout();evas_object_text_text_set(title,label);evas_object_text_text_set(caption,"Haust\u00fcr \u00b7 live");evas_object_show(image);evas_object_show(title);evas_object_show(caption);shown++;}}
      finally{Volatile.Write(ref busy,false);}
     });
    }
    if(config.Mjpeg!=null&&File.Exists(CredentialsPath)){
     // Live picture from go2rtc (MJPEG over HTTP with basic auth); falls back to snapshots if it fails.
     try{
      string user,password;using(var doc=JsonDocument.Parse(File.ReadAllText(CredentialsPath))){user=doc.RootElement.GetProperty("user").GetString();password=doc.RootElement.GetProperty("password").GetString();}
      Console.WriteLine("DOORBELL_MJPEG");await Mjpeg(config.Mjpeg,user,password,Display,cts.Token);
     }catch(Exception e)when(!(e is OperationCanceledException)){Console.WriteLine("DOORBELL_MJPEG_ERROR "+e.GetType().Name+" "+e.Message);}
    }
    using var http=assistant.CameraClient();
    // Snapshots: two requests in flight, since each one takes a while.
    async Task Worker(int offset){
     await Task.Delay(offset,cts.Token);
     while(!cts.IsCancellationRequested){
      byte[] jpeg;
      try{jpeg=await assistant.CameraSnapshot(http,config.Camera,cts.Token);}
      catch(Exception e)when(!cts.IsCancellationRequested&&(e is HttpRequestException||e is TaskCanceledException)){await Task.Delay(500,cts.Token);continue;}
      if(jpeg!=null)Display(jpeg);
     }
    }
    await Task.WhenAll(Worker(0),Worker(250));
   }catch(OperationCanceledException){}
   catch(Exception e){Console.WriteLine("DOORBELL_ERROR "+e.GetType().Name+" "+e.Message);}
   finally{
    bool current;lock(gate){current=showing==cts;if(current)showing=null;}
    if(current)GuidedOverlay.Invoke(()=>{if(image!=IntPtr.Zero){laidW=laidH=0;Bottom=0;Notifications.Restack();evas_object_hide(image);evas_object_hide(frame);evas_object_hide(title);evas_object_hide(caption);}});
    Console.WriteLine("DOORBELL_SHOWN frames="+shown+" fps="+(shown/Math.Max(1,clock.Elapsed.TotalSeconds)).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture));
   }
  });
 }
 // Reads a multipart MJPEG stream and hands over each JPEG (SOI..EOI); the buffer is bounded to 2 MB.
 public static async Task Mjpeg(string url,string user,string password,Action<byte[]> frame,CancellationToken cancel){
  using var http=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=Timeout.InfiniteTimeSpan};
  http.DefaultRequestHeaders.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(user+":"+password)));
  using var connect=CancellationTokenSource.CreateLinkedTokenSource(cancel);connect.CancelAfter(10000);
  using var response=await http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,connect.Token);response.EnsureSuccessStatusCode();
  using var stream=await response.Content.ReadAsStreamAsync();
  await Frames(stream,frame,cancel);
 }
 public static async Task Frames(Stream stream,Action<byte[]> frame,CancellationToken cancel){
  var buffer=new byte[2<<20];int length=0;
  while(!cancel.IsCancellationRequested){
   int n=await stream.ReadAsync(buffer,length,buffer.Length-length,cancel);if(n==0)throw new IOException("MJPEG stream ended");length+=n;
   int start=Find(buffer,0,length,0xD8);
   while(start>=0){
    int end=Find(buffer,start+2,length,0xD9);if(end<0)break;
    var jpeg=new byte[end+2-start];Buffer.BlockCopy(buffer,start,jpeg,0,jpeg.Length);frame(jpeg);
    length-=end+2;Buffer.BlockCopy(buffer,end+2,buffer,0,length);start=Find(buffer,0,length,0xD8);
   }
   if(start<0){if(length>0){buffer[0]=buffer[length-1];length=1;}}
   else if(start>0){length-=start;Buffer.BlockCopy(buffer,start,buffer,0,length);}
   if(length==buffer.Length)length=0;
  }
 }
 static int Find(byte[] b,int from,int length,byte marker){for(int i=from;i+1<length;i++)if(b[i]==0xFF&&b[i+1]==marker)return i;return -1;}
 public static void SelfTest(){
  var f=new RingFilter();bool ok=!f.Observe("2026-10-30T17:40:55+00:00")&&!f.Observe("2026-10-30T17:40:55+00:00")&&f.Observe("2026-11-01T12:00:00+00:00")
   &&!f.Observe("unavailable")&&!f.Observe("2026-11-01T12:00:00+00:00")&&f.Observe("2026-11-01T12:05:00+00:00");
  var b=new RingFilter();ok&=!b.Observe("off")&&b.Observe("on")&&!b.Observe("off")&&b.Observe("on")&&!new RingFilter().Observe("on");
  // Two frames split across reads, with multipart headers in between.
  var parts=new System.Collections.Generic.List<byte[]>();byte[] Bytes(string t)=>System.Text.Encoding.ASCII.GetBytes(t);
  var data=new System.Collections.Generic.List<byte>();data.AddRange(Bytes("--frame\r\nContent-Type: image/jpeg\r\n\r\n"));data.AddRange(new byte[]{0xFF,0xD8,1,2,0xFF,0x00,3,0xFF,0xD9});
  data.AddRange(Bytes("\r\n--frame\r\n\r\n"));data.AddRange(new byte[]{0xFF,0xD8,4,5,0xFF,0xD9});
  try{Frames(new SlowStream(data.ToArray(),3),parts.Add,CancellationToken.None).GetAwaiter().GetResult();}catch(IOException){}
  ok&=parts.Count==2&&parts[0].Length==9&&parts[1].Length==6&&parts[1][2]==4;
  if(!ok)throw new Exception("doorbell ring filter / MJPEG frames");Console.WriteLine("PASS doorbell ring filter (first state, unavailable and restored timestamp do not ring); MJPEG frames across reads");
 }
}
// Test stream that returns at most n bytes per read.
sealed class SlowStream:MemoryStream{readonly int n;public SlowStream(byte[] d,int n):base(d){this.n=n;}public override System.Threading.Tasks.Task<int> ReadAsync(byte[] b,int o,int c,CancellationToken t)=>base.ReadAsync(b,o,Math.Min(c,n),t);}
