#!/usr/bin/env python3
"""Doorbell camera player test on the TV (separately approved).

  python3 tools/camera_test.py run --approved [--entity camera.x] [--seconds 20]
  python3 tools/camera_test.py run --approved --entity reference   (public H.264 HLS test stream)
  python3 tools/camera_test.py cleanup

run: stages EchoProbe under sdk_tools/camtest/ (the running voice service keeps its own copy), records the
foreground processes, starts `EchoProbe.dll --camera-test <entity> <seconds>` in the background, waits, prints the
log and the processes afterwards, then removes the staged files. EchoProbe fetches the tokenised HLS URL from Home
Assistant on the TV itself; the stream is played muted in a 640x360 area top right. No video reaches the computer.
"""
import sys,time,json,hashlib,re
from common import ROOT
from tv import api,upload
R='/home/owner/share/tmp/sdk_tools/';D=R+'camtest/';NAMES=['EchoProbe.dll','EchoProbe.deps.json','EchoProbe.runtimeconfig.json']
def sdk(c):return api('sdk-exec',{'command':c})['output']
def processes():return sdk('ps -eo pid,args | grep -E "cobalt|netflix|tv-viewer|EchoProbe|WakeNative" | grep -v grep | cut -c1-90')
def cleanup():print(sdk('rm -rf '+D+'; ls '+R+' | grep -c camtest'))
def main():
 if len(sys.argv)<2 or sys.argv[1] not in('run','cleanup'):sys.exit(__doc__)
 if sys.argv[1]=='cleanup':cleanup();return
 if '--approved' not in sys.argv:sys.exit('run requires --approved (user consent for this test)')
 entity=sys.argv[sys.argv.index('--entity')+1] if '--entity' in sys.argv else 'camera.haustur_entry_medium_resolution_channel'
 seconds=int(sys.argv[sys.argv.index('--seconds')+1]) if '--seconds' in sys.argv else 20
 if not (entity=='reference' or re.fullmatch(r'camera\.[a-z0-9_]{1,100}',entity)) or not 5<=seconds<=60:sys.exit('invalid entity or seconds')
 d=ROOT/'.private/backups'/time.strftime('camera-test-%Y%m%d-%H%M%S');d.mkdir(parents=True)
 before=processes();(d/'before.txt').write_text(before);print('BEFORE\n'+before.strip())
 # Uploads land in sdk_tools under their file name, where the running voice service has its own EchoProbe.dll:
 # upload prefixed copies and move them into camtest/ so the service's files are never touched.
 out=ROOT/'.local/build/echo';tmp=ROOT/'.local/build/camtest';tmp.mkdir(parents=True,exist_ok=True)
 for n in NAMES:
  copy=tmp/('camtest-'+n);copy.write_bytes((out/n).read_bytes());r=upload(copy)
  if r.get('sha256')!=hashlib.sha256(copy.read_bytes()).hexdigest():raise RuntimeError('upload not confirmed '+n)
  print(sdk('mkdir -p '+D+' && mv '+R+'camtest-'+n+' '+D+n+' && echo STAGED '+n).strip())
 meta=json.loads(sdk('cat '+R+'ht-assistant-meta.json') or '{}')
 host=re.sub(r'^https?://','',meta.get('ha_url','')).split(':')[0]
 address='HT_HA_ADDRESS=$(getent hosts '+host+' | cut -d" " -f1) ' if re.fullmatch(r'[A-Za-z0-9.-]{1,253}',host) else ''
 print(sdk('('+address+'/usr/bin/dotnet '+D+'EchoProbe.dll --camera-test '+entity+' '+str(seconds)+'; echo CAM_EXIT=$?) </dev/null >'+D+'cam.log 2>&1 & echo CAM_PID=$!').strip())
 time.sleep(seconds+25)
 log=sdk('grep -v -i -E "warn|ERR<" '+D+'cam.log | tail -40');after=processes()
 (d/'log.txt').write_text(log);(d/'after.txt').write_text(after)
 print('LOG\n'+log.strip());print('AFTER\n'+after.strip())
 cleanup()
if __name__=='__main__':main()
