using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
// Home Assistant notifications on the TV: user-defined rules (setup page, "notifications" in the voice settings)
// turn state or attribute changes of entities into cards bottom right, e.g. a lock that opens, an appliance
// whose program ended or an automation that ran. One websocket subscription covers all rule entities and the
// doorbell. Cards slide in, stack (newest at the bottom, at most three) and fade out after their time.
static class Notifications {
 public sealed class Rule{public string Entity,To,Title,Text,Icon;public int Seconds;}
 // Accent colours per symbol; the symbol itself is always the Home Assistant house with the info badge.
 static readonly Dictionary<string,CardArt.Rgb> Accents=new Dictionary<string,CardArt.Rgb>{
  {"info",new CardArt.Rgb(3,169,244)},{"lock",new CardArt.Rgb(67,160,71)},{"unlock",new CardArt.Rgb(251,140,0)},
  {"fish",new CardArt.Rgb(0,172,193)},{"washer",new CardArt.Rgb(57,73,171)},{"dryer",new CardArt.Rgb(142,36,170)},
  {"dishwasher",new CardArt.Rgb(30,136,229)},{"oven",new CardArt.Rgb(229,57,53)},{"bell",new CardArt.Rgb(255,179,0)},
  {"alarm",new CardArt.Rgb(213,0,0)},{"warning",new CardArt.Rgb(244,81,30)},{"water",new CardArt.Rgb(2,136,209)},{"package",new CardArt.Rgb(141,110,99)},
  {"vacuum",new CardArt.Rgb(0,137,123)},{"door",new CardArt.Rgb(124,179,66)},{"trash",new CardArt.Rgb(104,159,56)}};
 public static List<Rule> ReadRules(){
  var rules=new List<Rule>();
  try{
   using var doc=JsonDocument.Parse(File.ReadAllText(ServicePaths.Settings));
   if(!doc.RootElement.TryGetProperty("notifications",out var list)||list.ValueKind!=JsonValueKind.Array)return rules;
   foreach(var r in list.EnumerateArray()){
    string S(string k)=>r.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():"";
    var rule=new Rule{Entity=S("entity"),To=S("to"),Title=S("title"),Text=S("text"),Icon=S("icon"),Seconds=r.TryGetProperty("seconds",out var sec)&&sec.TryGetInt32(out int n)?n:8};
    if(!Regex.IsMatch(rule.Entity,@"^[a-z_]{1,32}\.[a-z0-9_]{1,100}$")||!Regex.IsMatch(rule.To,@"^(attr:[a-z0-9_]{1,64}|[A-Za-z0-9_ .:-]{1,64})$")||rule.Title.Length==0||rule.Title.Length>60||rule.Text.Length>100)continue;
    if(!Accents.ContainsKey(rule.Icon))rule.Icon="info";rule.Seconds=Math.Clamp(rule.Seconds,3,60);rules.Add(rule);if(rules.Count==30)break;
   }
  }catch(Exception){}
  return rules;
 }
 // Fires a rule once per transition: a state rule when the state becomes "To" from another known state, an
 // "attr:<name>" rule when that attribute changes, an "event" rule for each new event of an event entity (its
 // state is the event time), "event:<type>" only for that event_type. The first state, unavailable and unknown
 // never fire. Attributes are merged, since HA only sends changed ones.
 public sealed class Matcher{
  string state;readonly Dictionary<string,string> attributes=new Dictionary<string,string>();bool started;
  public IReadOnlyDictionary<string,string> Attributes=>attributes;
  static bool Known(string s)=>!string.IsNullOrEmpty(s)&&s!="unavailable"&&s!="unknown";
  public bool Observe(Rule rule,string newState,IReadOnlyDictionary<string,string> changed){
   bool fire=false;
   if(rule.To.StartsWith("attr:")){
    string name=rule.To.Substring(5);
    if(changed!=null&&changed.TryGetValue(name,out var value))fire=started&&attributes.TryGetValue(name,out var old)&&old!=value&&!string.IsNullOrEmpty(value);
   }else if(rule.To=="event"||rule.To.StartsWith("event:")){
    if(newState!=null)fire=started&&Known(newState)&&Known(state)&&newState!=state;
    if(fire&&rule.To.StartsWith("event:")){string type=null;if(changed==null||!changed.TryGetValue("event_type",out type))attributes.TryGetValue("event_type",out type);fire=type==rule.To.Substring(6);}
   }else if(rule.To.StartsWith("date:")){
    // Date reminders are evaluated by the reminder loop, not on state changes.
   }else if(newState!=null){
    fire=started&&newState==rule.To&&Known(state)&&state!=rule.To;
   }
   if(changed!=null)foreach(var kv in changed)attributes[kv.Key]=kv.Value;
   if(newState!=null)state=newState;started=true;return fire;
  }
 }
 // One subscription for the life of the service; resubscribes when the set of entities changes.
 public static void Start(HaAssistant assistant){
  if(assistant==null)return;
  Task.Run(async()=>{
   int failures=0;
   while(true){
    var rules=ReadRules();var bell=Doorbell.Read();var entities=new SortedSet<string>();
    foreach(var r in rules)entities.Add(r.Entity);if(bell.Enabled)entities.Add(bell.Event);
    if(entities.Count==0){await Task.Delay(10000);continue;}
    string key=string.Join(",",entities)+"|"+JsonSerializer.Serialize(rules);
    using var session=new CancellationTokenSource();
    var watchSettings=Task.Run(async()=>{while(!session.IsCancellationRequested){await Task.Delay(10000);var now=ReadRules();var b=Doorbell.Read();var e=new SortedSet<string>();foreach(var r in now)e.Add(r.Entity);if(b.Enabled)e.Add(b.Event);if(string.Join(",",e)+"|"+JsonSerializer.Serialize(now)!=key)session.Cancel();}});
    try{
     var matchers=new Dictionary<Rule,Matcher>();foreach(var r in rules)matchers[r]=new Matcher();
     var bellFilter=new Doorbell.RingFilter();
     Console.WriteLine("NOTIFY_WATCH entities="+entities.Count+" rules="+rules.Count);
     // Date reminders: checked shortly after the initial states arrive (i.e. when the TV is switched on) and then
     // every 30 s, so a time window that opens later in the day is also caught.
     var reminders=Task.Run(async()=>{try{await Task.Delay(5000,session.Token);while(!session.IsCancellationRequested){lock(matchers)foreach(var r in rules)if(r.To.StartsWith("date:")){var value=DueValue(r,matchers[r].Attributes,DateTime.Now);string key=r.Entity+"|"+r.To+"|"+r.Title+"|"+DateTime.Now.ToString("yyyy-MM-dd");if(value!=null&&shownToday.Add(key)){Console.WriteLine("NOTIFY_DATE "+r.Entity+" "+r.To);Show(r,null,matchers[r].Attributes,value);}}await Task.Delay(30000,session.Token);}}catch(OperationCanceledException){}});
     // The reminder loop reads the merged attributes, so updates and reads share one lock.
     await assistant.WatchStates(new List<string>(entities),(entity,state,attrs)=>{lock(matchers){
      if(bell.Enabled&&entity==bell.Event&&state!=null&&bellFilter.Observe(state)){Console.WriteLine("DOORBELL_RING");Doorbell.Ring(assistant);}
      foreach(var r in rules)if(r.Entity==entity&&matchers[r].Observe(r,state,attrs)){Console.WriteLine("NOTIFY "+r.Entity+" "+r.To);Show(r,state,matchers[r].Attributes);}
     }},session.Token);
     failures=0;
    }catch(Exception e){if(!session.IsCancellationRequested){failures++;Console.WriteLine("NOTIFY_WATCH_ERROR "+e.GetType().Name+" "+e.Message);}}
    session.Cancel();await Task.Delay(Math.Min(60000,3000*Math.Max(1,failures)));
   }
  });
  // Test trigger (staged with the user's approval): shows one card per line "title|text|icon".
  Task.Run(async()=>{while(true){await Task.Delay(1000);if(!File.Exists(TestTrigger))continue;string[] lines;try{lines=File.ReadAllLines(TestTrigger);File.Delete(TestTrigger);}catch(Exception){continue;}
   foreach(var line in lines){var p=line.Split('|');if(p.Length<3||p[0].Length==0||p[0].Length>60)continue;Show(new Rule{Title=p[0],Text=p[1].Length>100?p[1].Substring(0,100):p[1],Icon=Accents.ContainsKey(p[2])?p[2]:"info",Seconds=8},null);await Task.Delay(700);}}});
 }
 public const string TestTrigger=ServicePaths.Stage+"ht-notify.test";
 // Reminders already shown since the service started (i.e. since the TV was switched on), per rule and day.
 static readonly HashSet<string> shownToday=new HashSet<string>();
 // "date:today" / "date:tomorrow", optionally with an hour window "date:tomorrow:15-24": due when the entity has an
 // attribute named after that date (yyyy-MM-dd, as the waste collection schedule provides); returns its value.
 public static string DueValue(Rule rule,IReadOnlyDictionary<string,string> attributes,DateTime now){
  var m=Regex.Match(rule.To,@"^date:(today|tomorrow)(?::([0-9]{1,2})-([0-9]{1,2}))?$");if(!m.Success||attributes==null)return null;
  if(m.Groups[2].Success&&(now.Hour<int.Parse(m.Groups[2].Value)||now.Hour>=int.Parse(m.Groups[3].Value)))return null;
  var day=now.Date.AddDays(m.Groups[1].Value=="tomorrow"?1:0).ToString("yyyy-MM-dd");
  return attributes.TryGetValue(day,out var value)&&!string.IsNullOrWhiteSpace(value)?value:null;
 }
 // ---- Cards (all EFL calls on the overlay main loop) ----
 const string Lib="libevas.so.1";
 [DllImport(Lib)] static extern IntPtr evas_object_evas_get(IntPtr obj);
 [DllImport(Lib)] static extern IntPtr evas_object_image_filled_add(IntPtr evas);
 [DllImport(Lib)] static extern void evas_object_image_size_set(IntPtr obj,int w,int h);
 [DllImport(Lib)] static extern void evas_object_image_alpha_set(IntPtr obj,byte alpha);
 [DllImport(Lib)] static extern void evas_object_image_data_copy_set(IntPtr obj,uint[] data);
 [DllImport(Lib)] static extern void evas_object_image_data_update_add(IntPtr obj,int x,int y,int w,int h);
 [DllImport(Lib)] static extern IntPtr evas_object_text_add(IntPtr evas);
 [DllImport(Lib)] static extern void evas_object_text_font_set(IntPtr obj,string font,int size);
 [DllImport(Lib)] static extern void evas_object_text_text_set(IntPtr obj,string text);
 [DllImport(Lib)] static extern void evas_object_color_set(IntPtr obj,int r,int g,int b,int a);
 [DllImport(Lib)] static extern void evas_object_move(IntPtr obj,int x,int y);
 [DllImport(Lib)] static extern void evas_object_resize(IntPtr obj,int w,int h);
 [DllImport(Lib)] static extern void evas_object_show(IntPtr obj);
 [DllImport(Lib)] static extern void evas_object_del(IntPtr obj);
 [DllImport(Lib)] static extern void evas_object_pass_events_set(IntPtr obj,int pass);
 // Top right, left of the assistant symbol in the corner; below the doorbell picture while it is shown.
 const int CardW=640,CardH=140,Right=1770,Top=30,Gap=4,MaxCards=3;
 sealed class Card{public IntPtr Image,Title,Text;public int X,Y;public float Alpha;}
 static readonly List<Card> cards=new List<Card>();
 static readonly Dictionary<string,uint[]> art=new Dictionary<string,uint[]>();
 public static void Show(Rule rule,string state,IReadOnlyDictionary<string,string> attributes=null,string value=null){
  // {state} and {attr:name} placeholders (e.g. the waste type of a reminder sensor).
  string text=Regex.Replace((rule.Text??"").Replace("{state}",state??"").Replace("{value}",value??""),@"\{attr:([a-z0-9_]{1,64})\}",m=>attributes!=null&&attributes.TryGetValue(m.Groups[1].Value,out var v)?v:"");if(text.Length>100)text=text.Substring(0,100);
  var accent=Accents.TryGetValue(rule.Icon??"info",out var c)?c:Accents["info"];
  uint[] pixels;lock(art){if(!art.TryGetValue(rule.Icon??"info",out pixels))art[rule.Icon??"info"]=pixels=CardArt.Card(CardW,CardH,accent);}
  Card card=null;
  GuidedOverlay.Invoke(()=>{
   var canvas=evas_object_evas_get(GuidedOverlay.Window);
   card=new Card{Image=evas_object_image_filled_add(canvas),Title=evas_object_text_add(canvas),Text=evas_object_text_add(canvas),Alpha=0};
   evas_object_image_size_set(card.Image,CardW,CardH);evas_object_image_alpha_set(card.Image,1);evas_object_image_data_copy_set(card.Image,pixels);
   evas_object_image_data_update_add(card.Image,0,0,CardW,CardH);evas_object_resize(card.Image,CardW,CardH);
   evas_object_text_font_set(card.Title,"Sans:style=Bold",30);evas_object_text_text_set(card.Title,rule.Title);
   evas_object_text_font_set(card.Text,"Sans",22);evas_object_text_text_set(card.Text,text);
   foreach(var o in new[]{card.Image,card.Title,card.Text}){evas_object_pass_events_set(o,1);evas_object_show(o);}
   if(cards.Count>=MaxCards)Remove(cards[0]);cards.Add(card);Place(card,1920);Restack();
  });
  // Slide in (300 ms), stay, fade out (400 ms); 30 steps per second on the main loop.
  Task.Run(async()=>{
   for(int i=1;i<=10;i++){await Task.Delay(30);float t=i/10f,e=1-(1-t)*(1-t)*(1-t);GuidedOverlay.Invoke(()=>{if(card==null||!cards.Contains(card))return;card.Alpha=t;Place(card,(int)(1920+(card.X-1920)*e));});}
   await Task.Delay(rule.Seconds*1000);
   for(int i=9;i>=0;i--){await Task.Delay(40);float a=i/10f;GuidedOverlay.Invoke(()=>{if(card==null||!cards.Contains(card))return;card.Alpha=a;Place(card,card.X);if(a==0){Remove(card);Restack();}});}
  });
 }
 static void Place(Card c,int x){
  int a=(int)(255*c.Alpha);evas_object_color_set(c.Image,a,a,a,a);evas_object_move(c.Image,x,c.Y);
  evas_object_color_set(c.Title,a,a,a,a);evas_object_move(c.Title,x+CardArt.Margin+124,c.Y+CardArt.Margin+20);
  int g=(int)(200*c.Alpha);evas_object_color_set(c.Text,g,g,g,a);evas_object_move(c.Text,x+CardArt.Margin+124,c.Y+CardArt.Margin+64);
 }
 // Newest card on top, older ones below it. Called on the main loop (also by the doorbell when it shows or hides).
 public static void Restack(){int top=Doorbell.Bottom>0?Doorbell.Bottom+Gap:Top;for(int i=0;i<cards.Count;i++){var c=cards[i];c.X=Right-CardW+CardArt.Margin;c.Y=top-CardArt.Margin+(cards.Count-1-i)*(CardH-2*CardArt.Margin+Gap);Place(c,c.X);}}
 static void Remove(Card c){cards.Remove(c);evas_object_del(c.Image);evas_object_del(c.Title);evas_object_del(c.Text);}
 public static void SelfTest(){
  var lockOpen=new Rule{Entity="lock.haustur",To="unlocked",Title="t"};var m=new Matcher();
  bool ok=!m.Observe(lockOpen,"locked",null)&&!m.Observe(lockOpen,"unlocking",null)&&m.Observe(lockOpen,"unlocked",null)&&!m.Observe(lockOpen,"unlocked",null)
   &&!m.Observe(lockOpen,"unavailable",null)&&!m.Observe(lockOpen,"unlocked",null)&&!m.Observe(lockOpen,"locked",null)&&m.Observe(lockOpen,"unlocked",null);
  var fed=new Rule{Entity="automation.fische_futtern",To="attr:last_triggered",Title="t"};var f=new Matcher();
  ok&=!f.Observe(fed,"on",new Dictionary<string,string>{{"last_triggered","2026-11-01T08:00:00"}})&&!f.Observe(fed,null,new Dictionary<string,string>{{"other","x"}})
   &&f.Observe(fed,null,new Dictionary<string,string>{{"last_triggered","2026-11-01T18:00:00"}})&&!f.Observe(fed,"on",null);
  var done=new Rule{Entity="sensor.trockner_programm_beendet",To="present",Title="t"};var d=new Matcher();
  ok&=!d.Observe(done,"present",null)&&!d.Observe(done,"off",null)&&d.Observe(done,"present",null)&&!d.Observe(done,"confirmed",null);
  var pkg=new Rule{Entity="event.haustur_entry_paket",To="event",Title="t"};var p=new Matcher();
  ok&=!p.Observe(pkg,"unknown",null)&&!p.Observe(pkg,"2026-11-01T10:00:00",new Dictionary<string,string>{{"event_type","detected"}})&&p.Observe(pkg,"2026-11-01T11:00:00",null);
  var person=new Rule{Entity="event.x",To="event:person",Title="t"};var q=new Matcher();
  ok&=!q.Observe(person,"2026-11-01T10:00:00",new Dictionary<string,string>{{"event_type","person"}})&&!q.Observe(person,"2026-11-01T10:05:00",new Dictionary<string,string>{{"event_type","vehicle"}})
   &&q.Observe(person,"2026-11-01T10:06:00",new Dictionary<string,string>{{"event_type","person"}})&&q.Observe(person,"2026-11-01T10:07:00",null);
  var waste=new Dictionary<string,string>{{"2026-11-05","Biomüll"},{"2026-11-07","Giftmobil"}};
  ok&=DueValue(new Rule{To="date:tomorrow"},waste,new DateTime(2026,11,4,19,0,0))=="Biomüll"&&DueValue(new Rule{To="date:today"},waste,new DateTime(2026,11,4,19,0,0))==null
   &&DueValue(new Rule{To="date:tomorrow:15-24"},waste,new DateTime(2026,11,4,9,0,0))==null&&DueValue(new Rule{To="date:today:0-12"},waste,new DateTime(2026,11,5,7,0,0))=="Biomüll"
   &&DueValue(new Rule{To="date:today:0-12"},waste,new DateTime(2026,11,5,13,0,0))==null;
  var px=CardArt.Card(CardW,CardH,Accents["info"]);ok&=px.Length==CardW*CardH&&(px[0]>>24)<40&&(px[(CardH/2)*CardW+CardW/2]>>24)>200;
  if(!ok)throw new Exception("notification rules");
  Console.WriteLine("PASS notification rules: state transitions (unavailable gap ignored), attribute changes, events and event types, date reminders with hour windows, first state silent; card art");
 }
}
