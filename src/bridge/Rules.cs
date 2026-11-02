using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
// Notification rules of the homeassistant plugin (formerly in the voice service): a rule turns a state transition,
// an attribute change, a new event or a dated attribute (e.g. waste collection) into an overlay card.
sealed class Rule{public string Entity,To,Title,Text,Icon;public int Seconds;}
static class Rules {
 public static List<Rule> Parse(JsonElement list){
  var rules=new List<Rule>();if(list.ValueKind!=JsonValueKind.Array)return rules;
  foreach(var r in list.EnumerateArray()){
   string S(string k)=>r.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():"";
   var rule=new Rule{Entity=S("entity"),To=S("to"),Title=S("title"),Text=S("text"),Icon=S("icon"),Seconds=r.TryGetProperty("seconds",out var sec)&&sec.TryGetInt32(out int n)?n:8};
   if(!Regex.IsMatch(rule.Entity,@"^[a-z_]{1,32}\.[a-z0-9_]{1,100}$")||!Regex.IsMatch(rule.To,@"^(attr:[a-z0-9_]{1,64}|[A-Za-z0-9_ .:-]{1,64})$")||rule.Title.Length==0||rule.Title.Length>60||rule.Text.Length>100)continue;
   rule.Seconds=Math.Clamp(rule.Seconds,3,60);rules.Add(rule);if(rules.Count==30)break;
  }
  return rules;
 }
 // Fires once per transition; the first state, unavailable and unknown never fire. Attributes are merged, since HA
 // only sends changed ones.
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
   }else if(newState!=null){
    fire=started&&newState==rule.To&&Known(state)&&state!=rule.To;
   }
   if(changed!=null)foreach(var kv in changed)attributes[kv.Key]=kv.Value;
   if(newState!=null)state=newState;started=true;return fire;
  }
 }
 // Doorbell: an event entity rings with each new event time, a binary sensor on "on".
 public sealed class RingFilter{
  string last;bool started;
  public bool Observe(string state){
   if(string.IsNullOrEmpty(state)||state=="unavailable"||state=="unknown")return false;
   bool binary=state=="on"||state=="off";bool ring=started&&state!=last&&(binary?state=="on":true);last=state;started=true;return ring;
  }
 }
 // "date:today" / "date:tomorrow" with optional hour window "date:tomorrow:15-24": value of the attribute named
 // after that date (yyyy-MM-dd).
 public static string DueValue(Rule rule,IReadOnlyDictionary<string,string> attributes,DateTime now){
  var m=Regex.Match(rule.To,@"^date:(today|tomorrow)(?::([0-9]{1,2})-([0-9]{1,2}))?$");if(!m.Success||attributes==null)return null;
  if(m.Groups[2].Success&&(now.Hour<int.Parse(m.Groups[2].Value)||now.Hour>=int.Parse(m.Groups[3].Value)))return null;
  var day=now.Date.AddDays(m.Groups[1].Value=="tomorrow"?1:0).ToString("yyyy-MM-dd");
  return attributes.TryGetValue(day,out var value)&&!string.IsNullOrWhiteSpace(value)?value:null;
 }
 public static string Fill(string text,string state,IReadOnlyDictionary<string,string> attributes,string value){
  var t=Regex.Replace((text??"").Replace("{state}",state??"").Replace("{value}",value??""),@"\{attr:([a-z0-9_]{1,64})\}",m=>attributes!=null&&attributes.TryGetValue(m.Groups[1].Value,out var v)?v:"");
  return t.Length>100?t.Substring(0,100):t;
 }
 public static void SelfTest(){
  var lockOpen=new Rule{Entity="lock.haustur",To="unlocked",Title="t"};var m=new Matcher();
  bool ok=!m.Observe(lockOpen,"locked",null)&&!m.Observe(lockOpen,"unlocking",null)&&m.Observe(lockOpen,"unlocked",null)&&!m.Observe(lockOpen,"unlocked",null)&&!m.Observe(lockOpen,"unavailable",null)&&!m.Observe(lockOpen,"unlocked",null);
  var fed=new Rule{Entity="automation.f",To="attr:last_triggered",Title="t"};var f=new Matcher();
  ok&=!f.Observe(fed,"on",new Dictionary<string,string>{{"last_triggered","1"}})&&f.Observe(fed,null,new Dictionary<string,string>{{"last_triggered","2"}});
  var person=new Rule{Entity="event.x",To="event:person",Title="t"};var q=new Matcher();
  ok&=!q.Observe(person,"10:00",new Dictionary<string,string>{{"event_type","person"}})&&!q.Observe(person,"10:05",new Dictionary<string,string>{{"event_type","vehicle"}})&&q.Observe(person,"10:06",new Dictionary<string,string>{{"event_type","person"}});
  var waste=new Dictionary<string,string>{{"2026-11-05","Biomüll"}};
  ok&=DueValue(new Rule{To="date:tomorrow:15-24"},waste,new DateTime(2026,11,4,19,0,0))=="Biomüll"&&DueValue(new Rule{To="date:tomorrow:15-24"},waste,new DateTime(2026,11,4,9,0,0))==null;
  var b=new RingFilter();ok&=!b.Observe("t1")&&b.Observe("t2")&&!b.Observe("unavailable")&&!b.Observe("t2");
  ok&=Fill("{value} – {attr:art}",null,new Dictionary<string,string>{{"art","x"}},"Bio")=="Bio – x";
  if(!ok)throw new Exception("rules selftest");Console.WriteLine("PASS homeassistant rules: transitions, attributes, events, dates, doorbell, placeholders");
 }
}
