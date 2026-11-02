using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
// hack-my-tizen plugin "homeassistant": holds the Home Assistant connection (URL setting, token secret), watches
// the entities of the notification rules and the doorbell over one websocket and shows cards and the doorbell
// picture through the server's overlay API. Settings or secret changes reconnect.
static class Bridge {
 static HmtClient hmt;static JsonElement settings=>hmt.Settings;
 static volatile bool reconnect;static string haState="starting";static long notified;static string lastError="";
 static string S(string k,string d="")=>hmt.S(k,d);static int I(string k,int d)=>hmt.I(k,d);static bool B(string k)=>hmt.B(k);
 static readonly object Ui=new{sections=new object[]{
  new{title="Verbindung",fields=new[]{"ha_url","token"},hint="Adresse von Home Assistant und ein langlebiger Zugriffstoken (Profil → Sicherheit)."},
  new{title="Benachrichtigungen",fields=new[]{"notifications"},widget="rules",hint="Karten oben rechts auf dem TV, wenn sich eine Entität ändert."},
  new{title="Klingel",fields=new[]{"doorbell_enabled","doorbell_event","doorbell_camera","doorbell_seconds","doorbell_mjpeg","go2rtc_user","go2rtc_password"},hint="Livebild über go2rtc (MJPEG) oder ersatzweise langsam über Home Assistant."}}};
 // Secrets come from the server's secret broker (only in this process's memory); refreshed on secrets.changed.
 static readonly Dictionary<string,string> secrets=new Dictionary<string,string>();
 static string Secret(string name){lock(secrets){if(secrets.TryGetValue(name,out var v))return v;}
  try{var value=hmt.Secret(hmt.Plugin,name);if(value!=null)lock(secrets)secrets[name]=value;return value;}
  catch(Exception e){Console.WriteLine("SECRET_ERROR "+name+" "+e.Message);return null;}}
 // One-time import into the server's secret broker: from this plugin's earlier secret files, else from the former
 // voice service files (same SDK user). Imported files of this plugin are deleted afterwards.
 static void ImportLegacy(){
  const string Stage="/home/owner/share/tmp/sdk_tools/";
  void Store(string name,Func<string> legacy){
   if(Secret(name)!=null)return;var own=Path.Combine(hmt.Root,"secrets",hmt.Plugin,name);string value=null;
   try{value=File.Exists(own)?File.ReadAllText(own).Trim():legacy();}catch(Exception){}
   if(string.IsNullOrEmpty(value))return;
   try{hmt.StoreSecret(name,value);lock(secrets)secrets[name]=value;Console.WriteLine("HA_IMPORTED "+name);try{File.Delete(own);}catch(Exception){}}
   catch(Exception e){Console.WriteLine("HA_IMPORT_ERROR "+name+" "+e.Message);}
  }
  Store("token",()=>{using var d=JsonDocument.Parse(File.ReadAllText(Stage+"ht-assistant.json"));return d.RootElement.GetProperty("token").GetString();});
  Store("go2rtc_password",()=>{using var d=JsonDocument.Parse(File.ReadAllText(Stage+"ht-go2rtc.json"));return d.RootElement.GetProperty("password").GetString();});
 }
 static void Overlay(string kind,object body){try{hmt.Call(HttpMethod.Post,"/hmt/v1/overlay/"+kind,body);Interlocked.Increment(ref notified);}catch(Exception e){Console.WriteLine("OVERLAY_ERROR "+kind+" "+e.Message);}}
 static void Card(Rule r,string state,IReadOnlyDictionary<string,string> attributes,string value=null)=>Overlay("card",new{title=r.Title,text=Rules.Fill(r.Text,state,attributes,value),icon=string.IsNullOrEmpty(r.Icon)?"info":r.Icon,seconds=r.Seconds});
 // Doorbell picture: go2rtc MJPEG with basic auth when configured, otherwise HA's own (slow) MJPEG with the token.
 static void Doorbell(string baseUrl){
  string mjpeg=S("doorbell_mjpeg"),password=Secret("go2rtc_password");object auth;string url;
  if(mjpeg.Length>0&&password!=null){url=mjpeg;auth=new{type="basic",user=S("go2rtc_user","tv"),secret=password};}
  else{url=baseUrl+"/api/camera_proxy_stream/"+S("doorbell_camera");auth=new{type="bearer",secret=Secret("token")};}
  Overlay("panel",new{id="doorbell",title="Es klingelt",subtitle="Haustür · live",icon="bell",seconds=I("doorbell_seconds",60),mjpeg=new{url,auth}});
 }
 // Address for the websocket: .local names cannot be resolved by dotnet on the TV, getent can.
 static string Resolve(string url){
  var u=new Uri(url);if(System.Net.IPAddress.TryParse(u.Host,out _))return url.TrimEnd('/');
  try{var ip=System.Net.Dns.GetHostAddresses(u.Host).First(a=>a.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork);return u.Scheme+"://"+ip+":"+u.Port;}catch(Exception){}
  var p=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/getent",new[]{"hosts",u.Host}.Aggregate((a,b)=>a+" "+b)){RedirectStandardOutput=true,UseShellExecute=false});
  var line=p.StandardOutput.ReadLine()??"";p.WaitForExit(3000);var addr=line.Split(' ',StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
  if(addr==null||!System.Net.IPAddress.TryParse(addr,out _))throw new Exception("cannot resolve "+u.Host);return u.Scheme+"://"+addr+":"+u.Port;
 }
 static async Task Watch(CancellationToken cancel){
  string ha=S("ha_url"),haToken=Secret("token");
  if(ha.Length==0||haToken==null){haState="not configured";await Task.Delay(Timeout.Infinite,cancel);}
  var rules=Rules.Parse(settings.TryGetProperty("notifications",out var n)?n:default);
  bool bell=B("doorbell_enabled")&&Regex.IsMatch(S("doorbell_event"),@"^(event|binary_sensor)\.[a-z0-9_]{1,100}$")&&Regex.IsMatch(S("doorbell_camera"),@"^camera\.[a-z0-9_]{1,100}$");
  var entities=new SortedSet<string>(rules.Select(r=>r.Entity));if(bell)entities.Add(S("doorbell_event"));
  if(entities.Count==0){haState="no entities";await Task.Delay(Timeout.Infinite,cancel);}
  string baseUrl=Resolve(ha);var matchers=rules.ToDictionary(r=>r,r=>new Rules.Matcher());var ring=new Rules.RingFilter();var shown=new HashSet<string>();
  using var ws=new ClientWebSocket();await ws.ConnectAsync(new Uri(Regex.Replace(baseUrl,"^http","ws")+"/api/websocket"),cancel);
  async Task Send(object o)=>await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o)),WebSocketMessageType.Text,true,cancel);
  async Task<JsonElement> Receive(){var buffer=new byte[65536];using var ms=new MemoryStream();WebSocketReceiveResult r;do{r=await ws.ReceiveAsync(buffer,cancel);if(r.MessageType==WebSocketMessageType.Close)throw new Exception("HA closed connection");ms.Write(buffer,0,r.Count);if(ms.Length>4<<20)throw new Exception("HA message too large");}while(!r.EndOfMessage);return JsonDocument.Parse(ms.ToArray()).RootElement.Clone();}
  if((await Receive()).GetProperty("type").GetString()!="auth_required")throw new Exception("HA handshake");
  await Send(new{type="auth",access_token=haToken});if((await Receive()).GetProperty("type").GetString()!="auth_ok")throw new Exception("HA authentication failed");
  await Send(new{id=1,type="subscribe_entities",entity_ids=entities.ToList()});
  haState="connected";Console.WriteLine("HA_WATCH entities="+entities.Count+" rules="+rules.Count+" doorbell="+bell);
  var gate=new object();
  // Date reminders: shortly after connecting (TV switched on) and every 30 s, once per rule and day.
  _=Task.Run(async()=>{try{await Task.Delay(5000,cancel);while(!cancel.IsCancellationRequested){lock(gate)foreach(var r in rules.Where(r=>r.To.StartsWith("date:"))){var v=Rules.DueValue(r,matchers[r].Attributes,DateTime.Now);var key=r.Entity+"|"+r.To+"|"+r.Title+"|"+DateTime.Now.ToString("yyyy-MM-dd");if(v!=null&&shown.Add(key)){Console.WriteLine("HA_DATE "+r.Entity);Card(r,null,matchers[r].Attributes,v);}}await Task.Delay(30000,cancel);}}catch(OperationCanceledException){}});
  static Dictionary<string,string> Attrs(JsonElement e){if(!e.TryGetProperty("a",out var a)||a.ValueKind!=JsonValueKind.Object)return null;var d=new Dictionary<string,string>();foreach(var p in a.EnumerateObject())d[p.Name]=p.Value.ValueKind==JsonValueKind.String?p.Value.GetString():p.Value.GetRawText();return d;}
  static string State(JsonElement e)=>e.TryGetProperty("s",out var s)&&s.ValueKind==JsonValueKind.String?s.GetString():null;
  void Changed(string entity,string state,Dictionary<string,string> attrs){lock(gate){
   if(bell&&entity==S("doorbell_event")&&state!=null&&ring.Observe(state)){Console.WriteLine("HA_DOORBELL");Doorbell(baseUrl);}
   foreach(var r in rules)if(r.Entity==entity&&matchers[r].Observe(r,state,attrs)){Console.WriteLine("HA_NOTIFY "+r.Entity+" "+r.To);Card(r,state,matchers[r].Attributes);}
  }}
  while(!cancel.IsCancellationRequested){
   var m=await Receive();
   if(m.TryGetProperty("type",out var t)&&t.GetString()=="result"){if(!m.GetProperty("success").GetBoolean())throw new Exception("subscribe failed");continue;}
   if(!m.TryGetProperty("event",out var ev))continue;
   if(ev.TryGetProperty("a",out var add))foreach(var p in add.EnumerateObject())Changed(p.Name,State(p.Value),Attrs(p.Value));
   if(ev.TryGetProperty("c",out var change))foreach(var p in change.EnumerateObject())if(p.Value.TryGetProperty("+",out var plus))Changed(p.Name,State(plus),Attrs(plus));
  }
 }
 static int Run(){
  hmt=new HmtClient("homeassistant","bridge");hmt.Register("1.2.0",new[]{"notifications","doorbell"},Ui);
  ImportLegacy();
  hmt.StartHeartbeat(()=>new{ha=haState,notified=Interlocked.Read(ref notified),error=lastError},30,()=>Environment.Exit(0));
  // Settings/secrets changed → reconnect with the new configuration; actions are tests from the setup page.
  hmt.StartEvents((type,source,data)=>{
   if(type=="settings.changed"){hmt.Settings=data.Clone();reconnect=true;}
   else if(type=="secrets.changed"){lock(secrets)secrets.Clear();reconnect=true;}
   else if(type=="action"){var name=data.GetProperty("name").GetString();
    if(name=="test-card")Overlay("card",new{title="Home Assistant",text="Testkarte vom Plugin homeassistant",icon="info",seconds=8});
    else if(name=="test-doorbell"){try{Doorbell(Resolve(S("ha_url")));}catch(Exception x){Console.WriteLine("DOORBELL_TEST_ERROR "+x.Message);}}}
  },()=>Environment.Exit(0));
  int failures=0;
  while(true){
   using var session=new CancellationTokenSource();reconnect=false;
   var watcher=Task.Run(()=>Watch(session.Token));
   while(!watcher.IsCompleted&&!reconnect)Thread.Sleep(500);
   session.Cancel();
   try{watcher.GetAwaiter().GetResult();failures=0;}
   catch(Exception e)when(!(e is OperationCanceledException)&&!reconnect){failures++;haState="error";lastError=e.Message;Console.WriteLine("HA_WATCH_ERROR "+e.GetType().Name+" "+e.Message);Thread.Sleep(Math.Min(60000,3000*failures));}
   catch(Exception){}
  }
 }
 static int Main(string[] args){
  if(args.Length==1&&args[0]=="--selftest"){Rules.SelfTest();return 0;}
  try{return Run();}catch(Exception e){Console.WriteLine("BRIDGE_ERROR "+e.GetType().Name+" "+e.Message);return 1;}
 }
}
